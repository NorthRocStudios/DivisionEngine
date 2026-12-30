//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Unified Crest Foam persistent history host.
//
// A bounded, camera-following, world-anchored R32F foam source history field is
// advanced at 30 Hz by OceanFoamStateShader: High 2048^2 / 512 m (0.25 m/texel),
// Medium 512^2 / 256 m, Low 256^2 / 128 m (0.5 m/texel). There is no longer a
// separate opt-in state switch: the history is part of the main Crest Foam path
// whenever the foam master and coverage gate are non-zero. The surface shader
// samples the latest target as oceanFoamState and uses it as lingering/old foam
// alongside the crest-specific all-band surface source; the surface source remains
// the fallback outside the window or after a failure.
//
// The source comes from every resolved wave band (per-band local crest peaks,
// combined big-crest fold/height/steepness, c3-c5 micro slopes, plus unresolved
// variance), gated by the same
// coverage target as the surface, then advected by a wind-drift flow and faded
// at oceanFoamFadePerS. Reset writes the current injection only, so a first
// frame is deterministic and never a blank pop. The old runtime CPU lace tile
// is retired: the surface procedural lace now renders every scale, including far
// water, directly from the history/source fields.
//
using System;
using DivisionEngine.Components;
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering.Ocean;

namespace DivisionEngine.Rendering
{
    public partial class RenderPipeline
    {
        /// <summary>Foam history window side at High quality (1024^2 => 0.5 m/texel).</summary>
        private const float OceanFoamHistoryDomainHighM = 512f;
        /// <summary>Foam history window side at Medium quality (512^2 => 0.5 m/texel).</summary>
        private const float OceanFoamHistoryDomainMediumM = 256f;
        /// <summary>Foam history window side at Low quality (256^2 => 0.5 m/texel).</summary>
        private const float OceanFoamHistoryDomainLowM = 128f;
        /// <summary>Fixed foam history update rate in Hz.</summary>
        private const float OceanFoamStateTickHz = 30f;
        /// <summary>Wind-drift fraction of U10 used by history advection (m/s per m/s).</summary>
        private const float OceanFoamHistoryWindDrift = 0.06f;
        /// <summary>Maximum history advection speed in m/s (keeps the backtrace bounded).</summary>
        private const float OceanFoamHistoryMaxSpeedMps = 4f;
        /// <summary>Camera translation threshold that resets the camera-following window (turns do not; the field is world-anchored).</summary>
        private const float OceanFoamHistoryJumpDomainFraction = 0.25f;
        /// <summary>Unresolved slope-variance RMS normalisation (matches the surface foamVarComp).</summary>
        private const float OceanFoamHistoryFoamBaseNorm = 0.30f;
        /// <summary>Crest _WaveFoamStrength-like injection gain; calibrated 1.3.</summary>
        private const float OceanFoamHistoryStrength = 1.3f;

        private RWTexture2D<float>? oceanFoamStateA;
        private RWTexture2D<float>? oceanFoamStateB;
        private int oceanFoamStateResolution;
        private int oceanFoamFlip;
        private int oceanFoamStateSignature;
        private bool oceanFoamStateSignatureSet;
        private bool oceanFoamStateHasHistory;
        private int oceanFoamStateLastFrameIndex = int.MinValue;
        private long oceanFoamStateLastTick = long.MinValue;
        private float oceanFoamStatePrevCamX, oceanFoamStatePrevCamY, oceanFoamStatePrevCamZ;
        /// <summary>Current history window origin (the origin the last-written texture maps to), world metres.</summary>
        private float oceanFoamOriginX;
        private float oceanFoamOriginZ;
        /// <summary>Current history window side in metres (0 when history is off).</summary>
        private float oceanFoamDomainM;
        private float oceanFoamStatePrevOriginX;
        private float oceanFoamStatePrevOriginZ;
        private Texture2D<float>? oceanFoamDummyTex;
        private bool oceanFoamStateFailureLogged;
        private readonly float[] oceanFoamStateLodWeights = new float[6];

        /// <summary>Foam history grid resolution by tier: High 2048 (0.25 m/texel), Medium 512, Low 256 (0.5 m/texel).</summary>
        private static int OceanFoamStateResolutionFor(OceanSettings.OceanQuality quality) => quality switch
        {
            OceanSettings.OceanQuality.High => 2048,
            OceanSettings.OceanQuality.Medium => 512,
            _ => 256,
        };

        /// <summary>Foam history window side by tier (High 512 m, Medium 256 m, Low 128 m).</summary>
        private static float OceanFoamStateDomainFor(OceanSettings.OceanQuality quality) => quality switch
        {
            OceanSettings.OceanQuality.High => OceanFoamHistoryDomainHighM,
            OceanSettings.OceanQuality.Medium => OceanFoamHistoryDomainMediumM,
            _ => OceanFoamHistoryDomainLowM,
        };

        /// <summary>Last-written foam history target (read as an SRV by the surface), or null before any step.</summary>
        private RWTexture2D<float>? OceanFoamStateCurrent =>
            oceanFoamFlip != 0 ? oceanFoamStateB : oceanFoamStateA;

        /// <summary>Shared 1x1 zero SRV used for unbound history slots (kept across foam off).</summary>
        private Texture2D<float> EnsureOceanFoamDummy()
        {
            if (oceanFoamDummyTex is null)
            {
                oceanFoamDummyTex = Context!.CreateTexture2D<float>(1, 1);
                oceanFoamDummyTex.SetData([0f]);
            }
            return oceanFoamDummyTex;
        }

        /// <summary>Drops targets and validity state; the 1x1 dummy survives for state-off binding.</summary>
        private void ReleaseOceanFoamState()
        {
            SafeDispose(oceanFoamStateA, nameof(oceanFoamStateA));
            oceanFoamStateA = null;
            SafeDispose(oceanFoamStateB, nameof(oceanFoamStateB));
            oceanFoamStateB = null;
            oceanFoamStateResolution = 0;
            oceanFoamFlip = 0;
            oceanFoamStateSignatureSet = false;
            oceanFoamStateHasHistory = false;
            oceanFoamStateLastFrameIndex = int.MinValue;
            oceanFoamStateLastTick = long.MinValue;
            oceanFoamStatePrevCamX = 0f; oceanFoamStatePrevCamY = 0f; oceanFoamStatePrevCamZ = 0f;
            oceanFoamOriginX = 0f; oceanFoamOriginZ = 0f; oceanFoamDomainM = 0f;
            oceanFoamStatePrevOriginX = 0f; oceanFoamStatePrevOriginZ = 0f;
        }

        /// <summary>Full disposal (called from DisposeOceanSeascapeResources): also frees the 1x1 dummy.</summary>
        private void DisposeOceanFoamState()
        {
            ReleaseOceanFoamState();
            SafeDispose(oceanFoamDummyTex, nameof(oceanFoamDummyTex));
            oceanFoamDummyTex = null;
            oceanFoamStateFailureLogged = false;
        }

        /// <summary>Allocates/reallocates both R32F ping-pong targets for a resolution; resets history on change.</summary>
        private bool EnsureOceanFoamStateTargets(int resolution)
        {
            if (Context is null || resolution <= 0) return false;
            if (oceanFoamStateA is not null && oceanFoamStateB is not null &&
                oceanFoamStateResolution == resolution) return true;
            oceanFoamStateA?.Dispose(); oceanFoamStateA = null;
            oceanFoamStateB?.Dispose(); oceanFoamStateB = null;
            oceanFoamStateResolution = 0;
            oceanFoamFlip = 0;
            oceanFoamStateHasHistory = false;
            oceanFoamStateSignatureSet = false;
            oceanFoamStateLastFrameIndex = int.MinValue;
            oceanFoamStateLastTick = long.MinValue;
            try
            {
                RWTexture2D<float> a = Context.CreateRWTexture2D<float>(resolution, resolution);
                RWTexture2D<float> b = Context.CreateRWTexture2D<float>(resolution, resolution);
                oceanFoamStateA = a;
                oceanFoamStateB = b;
                oceanFoamStateResolution = resolution;
                return true;
            }
            catch (Exception ex)
            {
                if (!oceanFoamStateFailureLogged)
                {
                    oceanFoamStateFailureLogged = true;
                    Debug.Error("Renderer: persistent foam history target allocation failed; using stateless foam", ex);
                }
                oceanFoamStateA?.Dispose(); oceanFoamStateA = null;
                oceanFoamStateB?.Dispose(); oceanFoamStateB = null;
                oceanFoamStateResolution = 0;
                return false;
            }
        }

        /// <summary>Per-cascade source LOD weights and unresolved-variance foamBase for the history shader.</summary>
        private void OceanFoamStateSourceLod(OceanSpectrumSetup setup, float stateTexel, float normalGain,
            out float foamBase)
        {
            int cascadeCount = oceanFoamStateLodWeights.Length;
            for (int c = 0; c < cascadeCount; c++)
                oceanFoamStateLodWeights[c] = FootprintFade(setup.EffectiveLambdaMinM(c), stateTexel);
            // At the 0.5 m history texel the strict min-wavelength fade would drop c2 and c3
            // entirely, leaving only long swell/wind-sea folds. Keep a partial weight on those
            // bands so local ripple crests still deposit history (their shortest wavelengths
            // are smoothed by fade/advection; the surface shader resolves them fresh).
            oceanFoamStateLodWeights[2] = MathF.Max(oceanFoamStateLodWeights[2], 0.50f);
            oceanFoamStateLodWeights[3] = MathF.Max(oceanFoamStateLodWeights[3], 0.25f);
            float ng = MathF.Max(normalGain, 0f);
            float sum = 0f;
            for (int c = 0; c < cascadeCount; c++)
            {
                float missing = 1f - oceanFoamStateLodWeights[c];
                float variance = c < setup.SlopeVariance.Length ? setup.SlopeVariance[c] : 0f;
                sum += missing * missing * MathF.Max(variance, 0f);
            }
            foamBase = Math.Clamp(ng * MathF.Sqrt(MathF.Max(sum, 0f)) / OceanFoamHistoryFoamBaseNorm, 0f, 1f);
        }

        /// <summary>1 - smoothstep(0.25*lambdaMin, 0.50*lambdaMin, footprint) (CPU parity with OceanSpectrumCpuReference).</summary>
        private static float FootprintFade(float lambdaMin, float footprintM)
        {
            if (footprintM <= 0f) return 1f;
            float a = 0.25f * lambdaMin;
            float b = 0.50f * lambdaMin;
            float t = Math.Clamp((footprintM - a) / MathF.Max(b - a, 1e-6f), 0f, 1f);
            return 1f - t * t * (3f - 2f * t);
        }

        private int OceanFoamStateSignatureFor(OceanSettings ocean, OceanSpectrumSetup setup, OceanSeaState seaState,
            int resolution, float domain)
        {
            HashCode h = new();
            h.Add(setup.Signature);
            h.Add(resolution);
            h.Add(domain);
            h.Add(ocean.oceanSeed);
            h.Add((int)ocean.oceanQuality);
            h.Add(ocean.oceanFoam);
            h.Add(ocean.oceanFoamCoverage);
            h.Add(OceanCurves.CoverageSignature(ocean.oceanFoamCoverageCurve));
            h.Add(ocean.oceanFoamFadePerS);
            h.Add(ocean.oceanFoamDrift);
            h.Add(ocean.oceanFoamCrestStart);
            h.Add(ocean.oceanFoamCrestSpan);
            h.Add(ocean.oceanFoamSlopeStart);
            h.Add(ocean.oceanFoamSlopeFull);
            h.Add(ocean.oceanFoamThreshold);
            h.Add(ocean.oceanFoamSoftness);
            h.Add(ocean.oceanSpectrumFoldFoam);
            h.Add(seaState.WindDir.x);
            h.Add(seaState.WindDir.y);
            return h.ToHashCode();
        }

        /// <summary>
        /// Advances the unified Crest Foam history field for this frame when due and returns true
        /// only when the latest target is ready to sample by the surface pass. Foam master 0,
        /// coverage gate 0, Low-tier failure or any error return false (stateless fallback) and
        /// allocate/dispatch nothing while foam is off.
        /// </summary>
        private bool PrepareOceanFoamState(SDFWorldDTO worldData, OceanSettings ocean, OceanSpectrumSetup setup,
            OceanSeaState seaState, float foamCoverageGate, float seaAmp, int frameIndex, GpuTimingCapture? timedCapture)
        {
            int resolution = OceanFoamStateResolutionFor(ocean.oceanQuality);
            float domain = OceanFoamStateDomainFor(ocean.oceanQuality);
            bool wanted = ocean.oceanFoam > 0f && foamCoverageGate > 0f && resolution > 0;
            if (!wanted)
            {
                ReleaseOceanFoamState();
                return false;
            }
            if (!EnsureOceanFoamStateTargets(resolution)) return false;

            float originX = worldData.cameraOrigin.x - 0.5f * domain;
            float originZ = worldData.cameraOrigin.z - 0.5f * domain;
            int signature = OceanFoamStateSignatureFor(ocean, setup, seaState, resolution, domain);
            long tick = (long)Math.Floor((double)worldData.time * Math.Max(ocean.oceanTimeScale, 0.0) * OceanFoamStateTickHz + 1e-6);
            bool consecutive = oceanFoamStateHasHistory &&
                oceanFoamStateLastFrameIndex != int.MinValue && frameIndex == oceanFoamStateLastFrameIndex + 1;
            // World-anchored history only needs a reset when the camera teleports far enough
            // that the old window no longer covers the view. Turning the camera keeps the same
            // world window, so trails must survive it (Crest only resets on a LOD/scale jump).
            bool cameraJump = oceanFoamStateHasHistory &&
                math.length(worldData.cameraOrigin - new float3(oceanFoamStatePrevCamX, oceanFoamStatePrevCamY, oceanFoamStatePrevCamZ))
                    > OceanFoamHistoryJumpDomainFraction * domain;
            bool reset = !oceanFoamStateHasHistory || !oceanFoamStateSignatureSet ||
                oceanFoamStateSignature != signature || !consecutive || tick < oceanFoamStateLastTick ||
                tick - oceanFoamStateLastTick > 6L || cameraJump;
            int steps;
            if (reset) steps = 1;
            else
            {
                long due = tick - oceanFoamStateLastTick;
                // Run all due 30 Hz substeps up to the reset gap so low frame rates keep the
                // full injection/fade history instead of dropping time after two ticks.
                steps = due <= 0 ? 0 : (int)Math.Min(due, 6L);
            }

            if (steps > 0)
            {
                OceanFoamStateSourceLod(setup, domain / resolution, ocean.oceanSpectrumNormalGain, out float foamBase);
                // Low tier has no c3..c5 detail cascades; keep their weights zero so the fallback
                // c2 surface is never read as micro detail in the history source.
                for (int c = 3; c < 6; c++)
                {
                    if (c >= oceanSpectrumSurf.Length || oceanSpectrumSurf[c] is null)
                        oceanFoamStateLodWeights[c] = 0f;
                }
                float prevOriginX = oceanFoamStateHasHistory ? oceanFoamOriginX : originX;
                float prevOriginZ = oceanFoamStateHasHistory ? oceanFoamOriginZ : originZ;
                float dt = 1f / OceanFoamStateTickHz;
                // Compiled on a background worker by the first-frame preflight; if a reload
                // removed it, fall back to the stateless foam path instead of compiling here.
                DivisionShader? foamShader = GetCachedShader(typeof(OceanFoamStateShader));
                if (foamShader is null)
                {
                    oceanFoamStateHasHistory = false;
                    return false;
                }
                int kernel = foamShader.FindKernel("Execute");
                foamShader.SetInt("oceanFoamResolution", resolution);
                foamShader.SetFloat("oceanFoamDomainM", domain);
                foamShader.SetFloat("oceanFoamOriginX", originX);
                foamShader.SetFloat("oceanFoamOriginZ", originZ);
                foamShader.SetFloat("oceanFoamDt", dt);
                foamShader.SetFloat("oceanFoamCoverage", foamCoverageGate);
                foamShader.SetFloat("oceanFoamFadePerS", ocean.oceanFoamFadePerS);
                foamShader.SetFloat("oceanFoamDrift", ocean.oceanFoamDrift);
                foamShader.SetFloat("oceanFoamStrength", OceanFoamHistoryStrength);
                foamShader.SetFloat("oceanFoamSeaAmp", seaAmp);
                foamShader.SetFloat("oceanFoamCrestStart", ocean.oceanFoamCrestStart);
                foamShader.SetFloat("oceanFoamCrestSpan", ocean.oceanFoamCrestSpan);
                foamShader.SetFloat("oceanFoamSlopeStart", ocean.oceanFoamSlopeStart);
                foamShader.SetFloat("oceanFoamSlopeFull", ocean.oceanFoamSlopeFull);
                foamShader.SetFloat("oceanFoamThreshold", ocean.oceanFoamThreshold);
                foamShader.SetFloat("oceanFoamSoftness", ocean.oceanFoamSoftness);
                foamShader.SetFloat("oceanFoamFoamBase", foamBase);
                foamShader.SetFloat("oceanSpectrumFoldFoam", ocean.oceanSpectrumFoldFoam);
                foamShader.SetFloat("oceanFoamU10", seaState.U10);
                foamShader.SetVector("oceanGlitterWindDir", seaState.WindDir);
                for (int c = 0; c < 3; c++)
                {
                    float heightVar = c < setup.TargetVariance.Length ? setup.TargetVariance[c] : 0f;
                    float slopeVar = c < setup.SlopeVariance.Length ? setup.SlopeVariance[c] : 0f;
                    foamShader.SetFloat($"oceanFoamHeightSigma{c}", MathF.Sqrt(MathF.Max(heightVar, 0f)));
                    foamShader.SetFloat($"oceanFoamSlopeRms{c}", MathF.Sqrt(MathF.Max(slopeVar, 0f)));
                }
                int geometricResolution = OceanSpectrumCascades.ResolutionFor(ocean.oceanQuality);
                for (int c = 0; c < 6; c++)
                {
                    int cascadeResolution = c < oceanSpectrumResolutions.Length && oceanSpectrumResolutions[c] > 0
                        ? oceanSpectrumResolutions[c] : geometricResolution;
                    foamShader.SetFloat($"oceanFoamWeight{c}", oceanFoamStateLodWeights[c]);
                    foamShader.SetFloat($"oceanSpectrumTile{c}", OceanSpectrumCascades.TileM(c, ocean.oceanQuality));
                    foamShader.SetFloat($"oceanSpectrumHalfTexel{c}", 0.5f / MathF.Max(cascadeResolution, 1));
                    foamShader.SetVector($"oceanSpectrumXform{c}", new float4(
                        setup.AxisCos[c], setup.AxisSin[c], setup.AlongScale[c], setup.WidthScale[c]));
                }
                RWTexture2D<float4> spectrumFallback = oceanDepthBeforeTex!;
                RWTexture2D<float4> lastGeometricSurf = oceanSpectrumSurf.Length > 2 && oceanSpectrumSurf[2] is { } s2
                    ? s2 : spectrumFallback;
                for (int c = 0; c < 6; c++)
                {
                    bool has = c < oceanSpectrumSurf.Length && oceanSpectrumSurf[c] is not null;
                    RWTexture2D<float4> surf = has ? oceanSpectrumSurf[c]! : (c >= 3 ? lastGeometricSurf : spectrumFallback);
                    foamShader.SetTexture2D($"oceanSpectrumSurf{c}", surf);
                }

                bool sectionOpen = false;
                try
                {
                    TimedSectionBegin(timedCapture, GpuTimingCapture.SlotOceanFoam);
                    sectionOpen = true;
                    for (int step = 0; step < steps; step++)
                    {
                        RWTexture2D<float> readState = oceanFoamFlip != 0 ? oceanFoamStateB! : oceanFoamStateA!;
                        RWTexture2D<float> writeState = oceanFoamFlip != 0 ? oceanFoamStateA! : oceanFoamStateB!;
                        foamShader.SetInt("oceanFoamReset", reset && step == 0 ? 1 : 0);
                        foamShader.SetFloat("oceanFoamPrevOriginX", step == 0 ? prevOriginX : originX);
                        foamShader.SetFloat("oceanFoamPrevOriginZ", step == 0 ? prevOriginZ : originZ);
                        foamShader.SetTexture2D("oceanFoamStatePrev", readState);
                        foamShader.SetRWTexture2D("oceanFoamStateNext", writeState);
                        foamShader.Dispatch2D(kernel, resolution, resolution);
                        oceanFoamFlip ^= 1;
                    }
                }
                catch (Exception ex)
                {
                    if (!oceanFoamStateFailureLogged)
                    {
                        oceanFoamStateFailureLogged = true;
                        Debug.Error("Renderer: persistent foam history dispatch failed; using stateless foam", ex);
                    }
                    oceanFoamStateHasHistory = false;
                    return false;
                }
                finally
                {
                    if (sectionOpen) TimedSectionEnd(timedCapture, GpuTimingCapture.SlotOceanFoam);
                }
                oceanFoamStatePrevOriginX = prevOriginX;
                oceanFoamStatePrevOriginZ = prevOriginZ;
                oceanFoamOriginX = originX;
                oceanFoamOriginZ = originZ;
                oceanFoamDomainM = domain;
                oceanFoamStateHasHistory = true;
            }
            else
            {
                // No tick this frame: keep sampling the last-written window (origin fields unchanged).
                oceanFoamDomainM = domain;
            }

            oceanFoamStateSignature = signature;
            oceanFoamStateSignatureSet = true;
            oceanFoamStateLastFrameIndex = frameIndex;
            oceanFoamStateLastTick = tick;
            oceanFoamStatePrevCamX = worldData.cameraOrigin.x;
            oceanFoamStatePrevCamY = worldData.cameraOrigin.y;
            oceanFoamStatePrevCamZ = worldData.cameraOrigin.z;
            return oceanFoamStateHasHistory && OceanFoamStateCurrent is not null;
        }
    }
}
