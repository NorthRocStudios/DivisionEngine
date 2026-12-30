//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Plan A opt-in persistent foam state host (handoff 10; foam-recon memo).
//
// A bounded, camera-following, world-anchored 1024^2 (High) / 512^2 (Medium)
// R32F coverage field. The compute pass is OceanFoamStateShader; the surface
// shader samples the latest target as oceanFoamState and blends it with the
// existing stateless foam source over the window's 15% edge fade. The state is
// advanced at a fixed 30 Hz derived from worldData.time (NOT oceanTime: fixed
// captures pin --ocean-time 8 while world time still steps). Reset writes the
// current source injection only, so the first frame is deterministic and never
// a blank pop. State off (default) allocates/dispatches nothing and the old
// stateless foam path stays byte-exact.
//
// Orbit/slopes, shore deposit and FLIP simSample.w injection are deliberately
// deferred (phase 2): the first pass is raw Jacobian + unresolved variance
// source, wind-drift advection, fade and reset.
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
        /// <summary>Foam state window side at High quality in metres (1024^2 => 0.25 m/texel).</summary>
        private const float OceanFoamStateDomainHighM = 256f;
        /// <summary>Foam state window side at Medium quality in metres (512^2 => 0.25 m/texel).</summary>
        private const float OceanFoamStateDomainMediumM = 128f;
        /// <summary>Fixed foam state update rate in Hz.</summary>
        private const float OceanFoamStateTickHz = 30f;
        /// <summary>Wind-drift fraction of U10 used by the state advection (m/s per m/s).</summary>
        private const float OceanFoamStateWindDrift = 0.03f;
        /// <summary>Maximum advection speed in m/s (old state cap; keeps backtrace bounded).</summary>
        private const float OceanFoamStateMaxSpeedMps = 4f;
        /// <summary>Camera jump thresholds that reset the camera-following window (old state).</summary>
        private const float OceanFoamStateJumpDomainFraction = 0.25f;
        private const float OceanFoamStateTurnDotMin = 0.90f;
        /// <summary>Unresolved slope-variance RMS normalisation (matches the stateless foamVarComp).</summary>
        private const float OceanFoamStateFoamBaseNorm = 0.30f;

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
        private float oceanFoamStatePrevFwdX, oceanFoamStatePrevFwdY, oceanFoamStatePrevFwdZ;
        /// <summary>Current state window origin (the origin the last-written texture maps to), world metres.</summary>
        private float oceanFoamOriginX;
        private float oceanFoamOriginZ;
        /// <summary>Current state window side in metres (0 when state is off).</summary>
        private float oceanFoamDomainM;
        private float oceanFoamStatePrevOriginX;
        private float oceanFoamStatePrevOriginZ;
        private Texture2D<float>? oceanFoamLaceTexture;
        private int oceanFoamLaceSeed;
        private Texture2D<float>? oceanFoamDummyTex;
        private bool oceanFoamStateFailureLogged;
        private bool oceanFoamStateTierLogged;

        /// <summary>Foam state grid resolution by tier: High 1024, Medium 512, Low 0 (stateless fallback).</summary>
        private static int OceanFoamStateResolutionFor(OceanSettings.OceanQuality quality) => quality switch
        {
            OceanSettings.OceanQuality.High => 1024,
            OceanSettings.OceanQuality.Medium => 512,
            _ => 0,
        };

        /// <summary>Foam state window side by tier (High 256 m, Medium 128 m; both 0.25 m/texel).</summary>
        private static float OceanFoamStateDomainFor(OceanSettings.OceanQuality quality) => quality switch
        {
            OceanSettings.OceanQuality.High => OceanFoamStateDomainHighM,
            OceanSettings.OceanQuality.Medium => OceanFoamStateDomainMediumM,
            _ => 0f,
        };

        /// <summary>Last-written foam state target (read as an SRV by the surface), or null before any step.</summary>
        private RWTexture2D<float>? OceanFoamStateCurrent =>
            oceanFoamFlip != 0 ? oceanFoamStateB : oceanFoamStateA;

        /// <summary>Runtime lace tile (null when state has never been enabled).</summary>
        private Texture2D<float>? OceanFoamLaceTexture => oceanFoamLaceTexture;

        /// <summary>Shared 1x1 zero SRV used for unbound state/lace slots (kept across state off).</summary>
        private Texture2D<float> EnsureOceanFoamDummy()
        {
            if (oceanFoamDummyTex is null)
            {
                oceanFoamDummyTex = Context!.CreateTexture2D<float>(1, 1);
                oceanFoamDummyTex.SetData([0f]);
            }
            return oceanFoamDummyTex;
        }

        /// <summary>Drops targets, lace and validity state; the 1x1 dummy survives for state-off binding.</summary>
        private void ReleaseOceanFoamState()
        {
            SafeDispose(oceanFoamStateA, nameof(oceanFoamStateA));
            oceanFoamStateA = null;
            SafeDispose(oceanFoamStateB, nameof(oceanFoamStateB));
            oceanFoamStateB = null;
            SafeDispose(oceanFoamLaceTexture, nameof(oceanFoamLaceTexture));
            oceanFoamLaceTexture = null;
            oceanFoamLaceSeed = 0;
            oceanFoamStateResolution = 0;
            oceanFoamFlip = 0;
            oceanFoamStateSignatureSet = false;
            oceanFoamStateHasHistory = false;
            oceanFoamStateLastFrameIndex = int.MinValue;
            oceanFoamStateLastTick = long.MinValue;
            oceanFoamStatePrevCamX = 0f; oceanFoamStatePrevCamY = 0f; oceanFoamStatePrevCamZ = 0f;
            oceanFoamStatePrevFwdX = 0f; oceanFoamStatePrevFwdY = 0f; oceanFoamStatePrevFwdZ = 0f;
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
            oceanFoamStateTierLogged = false;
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
                    Debug.Error("Renderer: persistent foam state target allocation failed; using stateless foam", ex);
                }
                oceanFoamStateA?.Dispose(); oceanFoamStateA = null;
                oceanFoamStateB?.Dispose(); oceanFoamStateB = null;
                oceanFoamStateResolution = 0;
                return false;
            }
        }

        /// <summary>Lazily generates and uploads the 1024^2 R32F runtime lace tile for the current seed.</summary>
        private bool EnsureOceanFoamLaceTexture(int seed)
        {
            if (Context is null) return false;
            if (oceanFoamLaceTexture is not null && oceanFoamLaceSeed == seed) return true;
            try
            {
                System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
                float[] data = OceanFoamLace.Generate(seed);
                Texture2D<float> texture = Context.CreateTexture2D<float>(OceanFoamLace.Size, OceanFoamLace.Size);
                texture.SetData(data);
                watch.Stop();
                oceanFoamLaceTexture?.Dispose();
                oceanFoamLaceTexture = texture;
                oceanFoamLaceSeed = seed;
                Debug.Info($"Renderer: foam lace tile generated ({OceanFoamLace.Size}x{OceanFoamLace.Size} R32F, seed={seed}) in {watch.ElapsedMilliseconds} ms");
                return true;
            }
            catch (Exception ex)
            {
                if (!oceanFoamStateFailureLogged)
                {
                    oceanFoamStateFailureLogged = true;
                    Debug.Error("Renderer: foam lace generation failed; using stateless foam", ex);
                }
                oceanFoamLaceTexture?.Dispose(); oceanFoamLaceTexture = null;
                return false;
            }
        }

        /// <summary>CPU source LOD weights and unresolved-variance foamBase for the state shader.</summary>
        private static void OceanFoamStateSourceLod(OceanSpectrumSetup setup, float stateTexel, float normalGain,
            out float w0, out float w1, out float w2, out float foamBase)
        {
            w0 = FootprintFade(setup.EffectiveLambdaMinM(0), stateTexel);
            w1 = FootprintFade(setup.EffectiveLambdaMinM(1), stateTexel);
            w2 = FootprintFade(setup.EffectiveLambdaMinM(2), stateTexel);
            float ng = MathF.Max(normalGain, 0f);
            float sum = 0f;
            for (int c = 0; c < OceanSpectrumCascades.Count; c++)
            {
                float w = c == 0 ? w0 : c == 1 ? w1 : c == 2 ? w2 : 0f;
                float missing = 1f - w;
                sum += missing * missing * MathF.Max(setup.SlopeVariance[c], 0f);
            }
            foamBase = Math.Clamp(ng * MathF.Sqrt(MathF.Max(sum, 0f)) / OceanFoamStateFoamBaseNorm, 0f, 1f);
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
            h.Add(ocean.oceanFoamStateCoverage);
            h.Add(ocean.oceanFoamStateFadePerS);
            h.Add(ocean.oceanFoamStateStrength);
            h.Add(ocean.oceanFoamStateFlow);
            h.Add(seaState.WindDir.x);
            h.Add(seaState.WindDir.y);
            return h.ToHashCode();
        }

        /// <summary>
        /// Advances the opt-in foam state for this frame when due and returns true only when
        /// the latest target is ready to sample by the surface pass. State off, Low tier,
        /// foam master 0, coverage gate 0 or any failure return false (stateless fallback) and
        /// allocate/dispatch nothing while off.
        /// </summary>
        private bool PrepareOceanFoamState(SDFWorldDTO worldData, OceanSettings ocean, OceanSpectrumSetup setup,
            OceanSeaState seaState, float foamCoverageGate, int frameIndex, GpuTimingCapture? timedCapture)
        {
            int resolution = OceanFoamStateResolutionFor(ocean.oceanQuality);
            float domain = OceanFoamStateDomainFor(ocean.oceanQuality);
            bool wanted = ocean.oceanFoamState && ocean.oceanFoam > 0f && foamCoverageGate > 0f && resolution > 0;
            if (!wanted)
            {
                if (ocean.oceanFoamState && resolution <= 0 && !oceanFoamStateTierLogged)
                {
                    oceanFoamStateTierLogged = true;
                    Debug.Info("Renderer: persistent foam state is High/Medium only; Low uses the stateless foam path");
                }
                ReleaseOceanFoamState();
                return false;
            }
            if (!EnsureOceanFoamStateTargets(resolution)) return false;
            if (!EnsureOceanFoamLaceTexture(ocean.oceanSeed))
            {
                oceanFoamStateHasHistory = false;
                return false;
            }

            float originX = worldData.cameraOrigin.x - 0.5f * domain;
            float originZ = worldData.cameraOrigin.z - 0.5f * domain;
            int signature = OceanFoamStateSignatureFor(ocean, setup, seaState, resolution, domain);
            long tick = (long)Math.Floor((double)worldData.time * Math.Max(ocean.oceanTimeScale, 0.0) * OceanFoamStateTickHz + 1e-6);
            bool consecutive = oceanFoamStateHasHistory &&
                oceanFoamStateLastFrameIndex != int.MinValue && frameIndex == oceanFoamStateLastFrameIndex + 1;
            bool cameraJump = oceanFoamStateHasHistory &&
                (math.length(worldData.cameraOrigin - new float3(oceanFoamStatePrevCamX, oceanFoamStatePrevCamY, oceanFoamStatePrevCamZ))
                    > OceanFoamStateJumpDomainFraction * domain ||
                 (worldData.camForward.x * oceanFoamStatePrevFwdX + worldData.camForward.y * oceanFoamStatePrevFwdY +
                  worldData.camForward.z * oceanFoamStatePrevFwdZ) < OceanFoamStateTurnDotMin);
            bool reset = !oceanFoamStateHasHistory || !oceanFoamStateSignatureSet ||
                oceanFoamStateSignature != signature || !consecutive || tick < oceanFoamStateLastTick ||
                tick - oceanFoamStateLastTick > 6L || cameraJump;
            int steps;
            if (reset) steps = 1;
            else
            {
                long due = tick - oceanFoamStateLastTick;
                steps = due <= 0 ? 0 : (int)Math.Min(due, 2L);
            }

            if (steps > 0)
            {
                OceanFoamStateSourceLod(setup, domain / resolution, ocean.oceanSpectrumNormalGain,
                    out float w0, out float w1, out float w2, out float foamBase);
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
                foamShader.SetFloat("oceanFoamStateCoverage", ocean.oceanFoamStateCoverage);
                foamShader.SetFloat("oceanFoamStateStrength", ocean.oceanFoamStateStrength);
                foamShader.SetFloat("oceanFoamStateFadePerS", ocean.oceanFoamStateFadePerS);
                foamShader.SetFloat("oceanFoamStateFlow", ocean.oceanFoamStateFlow);
                foamShader.SetFloat("oceanFoamStateFoamBase", foamBase);
                foamShader.SetFloat("oceanFoamStateWeight0", w0);
                foamShader.SetFloat("oceanFoamStateWeight1", w1);
                foamShader.SetFloat("oceanFoamStateWeight2", w2);
                foamShader.SetFloat("oceanFoamStateU10", seaState.U10);
                foamShader.SetVector("oceanGlitterWindDir", seaState.WindDir);
                for (int c = 0; c < 3; c++)
                {
                    foamShader.SetFloat($"oceanSpectrumTile{c}", OceanSpectrumCascades.TileM(c, ocean.oceanQuality));
                    foamShader.SetFloat($"oceanSpectrumHalfTexel{c}", 0.5f / MathF.Max(resolution, 1));
                    foamShader.SetVector($"oceanSpectrumXform{c}", new float4(
                        setup.AxisCos[c], setup.AxisSin[c], setup.AlongScale[c], setup.WidthScale[c]));
                }
                foamShader.SetTexture2D("oceanSpectrumDisp0", oceanSpectrumDisp[0]!);
                foamShader.SetTexture2D("oceanSpectrumDisp1", oceanSpectrumDisp[1]!);
                foamShader.SetTexture2D("oceanSpectrumDisp2", oceanSpectrumDisp[2]!);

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
                        Debug.Error("Renderer: persistent foam state dispatch failed; using stateless foam", ex);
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
            oceanFoamStatePrevFwdX = worldData.camForward.x;
            oceanFoamStatePrevFwdY = worldData.camForward.y;
            oceanFoamStatePrevFwdZ = worldData.camForward.z;
            return oceanFoamStateHasHistory && OceanFoamStateCurrent is not null;
        }
    }
}
