//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Ocean rebuild: world-space Seascape surface pass and dispersive residual layer.
//
// The sea is treated as a deformed implicit plane in world space:
//     F(p, t) = p.y - oceanLevel - H(p.xz, t) = 0
// where H is the Seascape octave field (TDM Ms2SD1, CC BY-NC-SA 3.0, adapted at
// the project owner's request) plus an optional additive residual from the
// dispersive Airy/eWave layer (Jeschke & Wojtan 2023, surface branch only).
//
// One full-screen pass after the SDF G-buffer block enters this world:
//   * reconstruct the jittered camera ray exactly like the SDF shader;
//   * slab-bracket the implicit plane and solve a heightfield root;
//   * depth-test against the pre-water snapshot;
//   * write the same G-buffer handoff the SDF writes (renderTex, depthNormals,
//     materialBuffer, reflection/refraction clear, entity id, primary position).
// SkyDetail then applies aerial perspective and cloud clipping; DenoiseResolve
// applies ACES. SDFShader3D.cs is not touched and its compile time is unchanged.
//
using DivisionEngine.Components;
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering.Ocean;
using DivisionEngine.Systems;

namespace DivisionEngine.Rendering
{
    /// <summary>
    /// Ocean rebuild orchestration: Seascape surface dispatch plus the world-space
    /// dispersive residual simulation. The old Phase-2 pipeline in
    /// RenderPipeline.Ocean.cs is left in place but is no longer called.
    /// </summary>
    public partial class RenderPipeline
    {
        private OceanDispersiveSimulation? oceanSeascapeSim;
        private StructuredBuffer<float4>? oceanSeascapeSimBuffer;
        private StructuredBuffer<float4>? oceanSeascapeDummySimBuffer;
        private int oceanSeascapeSimSignature;
        private bool oceanSeascapeSimSignatureSet;
        private float oceanSeascapeSimLastTime;
        private bool oceanSeascapeSimReady;
        private int oceanSeascapeSimLastFrame = int.MinValue;
        private bool oceanSeascapeSimLogged;
        private bool oceanSeascapePassLogged;

        /// <summary>Simulation resolution by quality tier; always a power of two.</summary>
        private static int OceanSeascapeSimResolution(OceanSettings.OceanQuality quality) => quality switch
        {
            OceanSettings.OceanQuality.Low => 64,
            OceanSettings.OceanQuality.High => 256,
            _ => 128,
        };

        /// <summary>State reset signature. Camera/time must never enter this.</summary>
        private static int OceanSeascapeSimSignatureFor(OceanSettings o, int resolution)
        {
            HashCode h = new HashCode();
            h.Add(resolution);
            h.Add(o.oceanSeed);
            h.Add(o.oceanSimDomainM);
            h.Add(o.oceanSimDepthM);
            h.Add(o.oceanSimAmplitudeM);
            h.Add(o.oceanWaveScale);
            h.Add(o.oceanWindDirectionDeg);
            return h.ToHashCode();
        }

        private void ReleaseOceanSeascapeSimulation()
        {
            SafeDispose(oceanSeascapeSimBuffer, nameof(oceanSeascapeSimBuffer));
            oceanSeascapeSimBuffer = null;
            oceanSeascapeSim = null;
            oceanSeascapeSimReady = false;
            oceanSeascapeSimSignatureSet = false;
            oceanSeascapeSimLastTime = 0f;
            oceanSeascapeSimLastFrame = int.MinValue;
        }

        /// <summary>Releases targets owned only by the rebuilt ocean path.</summary>
        private void DisposeOceanSeascapeResources()
        {
            ReleaseOceanSeascapeSimulation();
            SafeDispose(oceanSeascapeDummySimBuffer, nameof(oceanSeascapeDummySimBuffer));
            oceanSeascapeDummySimBuffer = null;
            oceanSeascapePassLogged = false;
            oceanSeascapeSimLogged = false;
        }

        /// <summary>
        /// Runs the rebuilt world-space Seascape ocean surface pass. Called once per
        /// frame from RenderFrame immediately after the SDF dispatch block and before
        /// SkyDetail, i.e. at the existing ocean hook.
        /// </summary>
        private bool RunOceanSeascapeSurface(SDFWorldDTO worldData, int texWidth, int texHeight,
            float2 cameraJitter, int frameIndex, GpuTimingCapture? timedCapture)
        {
            // The old gate is a pure eligibility check (procedural sky, active camera,
            // ocean enabled, not orbital/debug). Reuse it; the old passes themselves are
            // not run any more.
            if (!OceanPassEnabled(worldData)) return false;

            OceanSettings? ocean = GetActiveOceanSettings();
            if (ocean is null || Context is null) return false;

            float oceanTime = OceanTimeOverride ?? worldData.time * ocean.oceanTimeScale;

            // ---- pre-water snapshots (SRV copies before the live targets become UAVs) ----
            if (oceanDepthBeforeTex is null || oceanDepthBeforeTex.Width != texWidth ||
                oceanDepthBeforeTex.Height != texHeight)
            {
                oceanDepthBeforeTex?.Dispose();
                oceanDepthBeforeTex = Context.CreateRWTexture2D<float4>(texWidth, texHeight);
            }
            depthNormalsTex!.CopyTo(oceanDepthBeforeTex);

            EnsureOceanShoreSnapshots(texWidth, texHeight);
            materialTex!.CopyTo(oceanMaterialBeforeTex!);
            renderTex!.CopyTo(oceanColorBeforeTex!);

            // ---- world-space dispersive Airy/eWave residual layer ----
            int simResolution = OceanSeascapeSimResolution(ocean.oceanQuality);
            // --ocean-wave-scale 0 is the mirror-calm path: the residual is part of the wave
            // field, so it scales with the same amplitude knob (the Seascape field scales too).
            float simAmplitude = ocean.oceanSimAmplitudeM * MathF.Max(ocean.oceanWaveScale, 0f);
            bool simWanted = ocean.oceanSimEnabled && simAmplitude > 1e-5f;
            float simBound = 0f;

            if (simWanted)
            {
                int signature = OceanSeascapeSimSignatureFor(ocean, simResolution);
                bool consecutive = oceanSeascapeSimLastFrame != int.MinValue &&
                    frameIndex == oceanSeascapeSimLastFrame + 1;
                bool reset = !oceanSeascapeSimReady || !oceanSeascapeSimSignatureSet ||
                    oceanSeascapeSimSignature != signature || !consecutive;
                if (reset)
                {
                    oceanSeascapeSim ??= new OceanDispersiveSimulation();
                    oceanSeascapeSim.Reset(simResolution, ocean.oceanSimDomainM, ocean.oceanSimDepthM,
                        simAmplitude, ocean.oceanSeed, ocean.oceanWindDirectionDeg);
                    oceanSeascapeSimReady = oceanSeascapeSim.Initialized;
                    oceanSeascapeSimSignature = signature;
                    oceanSeascapeSimSignatureSet = true;
                    oceanSeascapeSimLastTime = oceanTime;
                    // A validation time pin (--ocean-time N) should seek the residual to the
                    // same time as the Seascape field. Pre-roll from t=0 in fixed 1/60 s
                    // steps (the same step count the normal fixed-frame loop would have
                    // produced), capped so a huge wall-clock time cannot stall a reset.
                    if (oceanSeascapeSimReady && oceanTime > 0f)
                    {
                        float warm = MathF.Min(oceanTime, 4f);
                        int warmSteps = Math.Clamp((int)MathF.Ceiling(warm / (1f / 60f)), 1, 240);
                        float warmDt = warm / (float)warmSteps;
                        for (int w = 0; w < warmSteps; w++) oceanSeascapeSim.Advance(warmDt);
                    }
                }

                if (oceanSeascapeSimReady)
                {
                    float dt = oceanTime - oceanSeascapeSimLastTime;
                    // The sim is driven by the same clock as the Seascape field. A deliberate
                    // time pin (--ocean-time) therefore holds it at that pre-rolled time too.
                    // Cap the catch-up so a stall cannot jump the linear solver by a long step.
                    if (dt > 0f)
                    {
                        dt = MathF.Min(dt, 0.1f);
                        int substeps = Math.Clamp((int)MathF.Ceiling(dt / (1f / 60f)), 1, 4);
                        float subDt = dt / (float)substeps;
                        for (int s = 0; s < substeps; s++) oceanSeascapeSim.Advance(subDt);
                    }
                    oceanSeascapeSimLastTime = oceanTime;

                    simBound = oceanSeascapeSim.HeightBound;
                    float4[] field = oceanSeascapeSim.Field;
                    if (field.Length > 0)
                    {
                        if (oceanSeascapeSimBuffer is null || oceanSeascapeSimBuffer.Length != field.Length)
                        {
                            SafeDispose(oceanSeascapeSimBuffer, nameof(oceanSeascapeSimBuffer));
                            oceanSeascapeSimBuffer = Context.CreateStructuredBuffer(field);
                        }
                        else
                        {
                            oceanSeascapeSimBuffer.SetData(field);
                        }
                    }

                    if (!oceanSeascapeSimLogged)
                    {
                        oceanSeascapeSimLogged = true;
                        Debug.Info($"Renderer: ocean dispersive layer N={simResolution} " +
                            $"domain={ocean.oceanSimDomainM:F0}m depth={ocean.oceanSimDepthM:F1}m " +
                            $"amplitude={simAmplitude:F2}m bound={simBound:F2}m " +
                            "(linear Airy eWave branch; not the split bulk-SWE model)");
                    }
                }
            }
            else
            {
                ReleaseOceanSeascapeSimulation();
            }

            if (oceanSeascapeSimBuffer is null)
            {
                // The shader always declares the sim SRV. Bind a one-element park buffer;
                // oceanSimEnabled == 0 makes every sample return exactly zero.
                oceanSeascapeDummySimBuffer ??= Context.CreateStructuredBuffer(new float4[1]);
            }

            oceanSeascapeSimLastFrame = frameIndex;

            // ---- Seascape parameters ----
            // A0 = 0.6 * (Hs / 1.2) * waveScale, so the default 1.2 m / 1.0 scale is the
            // original TDM amplitude ladder. hMean = 0.6875 * scale is its mean.
            float ampScale = ocean.oceanWaveScale * (ocean.oceanWaveHeight / 1.2f);
            if (!float.IsFinite(ampScale) || ampScale < 0f) ampScale = 0f;
            float seaAmp0 = 0.6f * ampScale;
            float seaMean = 0.6875f * ampScale;
            float seaHeightMin = -seaMean;
            float seaHeightMax = 1.5221f * ampScale - seaMean;
            // A tiny slab pad keeps the bracket non-degenerate for the flat mirror-calm path
            // (waveScale 0 -> H is identically 0) and absorbs float/calibration rounding.
            const float boundPad = 0.01f;
            float totalHeightMin = seaHeightMin - simBound - boundPad;
            float totalHeightMax = seaHeightMax + simBound + boundPad;

            DivisionShader shader = GetShader(typeof(OceanSeascapeShader));
            shader.SetFloat("width", texWidth);
            shader.SetFloat("height", texHeight);
            shader.SetFloat("aspect", texWidth / (float)texHeight);
            shader.SetVector("jitter", cameraJitter);
            shader.SetFloat("oceanTime", oceanTime);
            shader.SetFloat("oceanLevel", ocean.oceanLevel);
            shader.SetFloat("oceanSeaAmp0", seaAmp0);
            shader.SetFloat("oceanSeaMean", seaMean);
            shader.SetFloat("oceanSeaK0", 0.16f);
            // Default oceanChop .65 maps to the source Seascape chop 4.0; 0..1 spans 2.2..5.0.
            shader.SetFloat("oceanSeaChop", 2.2f + 2.8f * ocean.oceanChop);
            shader.SetFloat("oceanWindDirectionDeg", ocean.oceanWindDirectionDeg);
            shader.SetInt("oceanSeed", ocean.oceanSeed);
            shader.SetInt("oceanQuality", (int)ocean.oceanQuality);
            shader.SetInt("oceanDebug", OceanDebugView);
            shader.SetFloat("oceanHeightMin", totalHeightMin);
            shader.SetFloat("oceanHeightMax", totalHeightMax);
            shader.SetInt("oceanReflectionEnabled", ocean.oceanReflectionEnabled ? 1 : 0);
            shader.SetFloat("oceanReflectionGain", ocean.oceanReflectionGain);
            shader.SetVector("oceanDeepColor", ocean.oceanDeepColor);
            shader.SetFloat("oceanSunHighlightStrength", ocean.oceanSunHighlightStrength);
            shader.SetInt("oceanShoreDepth", ocean.oceanShoreDepth ? 1 : 0);
            shader.SetFloat("oceanShallowTint", ocean.oceanShallowTint);
            shader.SetFloat("oceanShallowDepthM", ocean.oceanShallowDepthM);
            shader.SetVector("oceanShallowColor", ocean.oceanShallowColor);
            shader.SetFloat("oceanShoreFadeM", ocean.oceanShoreFadeM);
            shader.SetFloat("oceanFoam", ocean.oceanFoam);
            shader.SetFloat("oceanHorizonBlend", ocean.oceanHorizonBlend);
            shader.SetFloat("oceanHorizonBlendStartM", ocean.oceanHorizonBlendStartM);
            shader.SetFloat("oceanHorizonBlendEndM", ocean.oceanHorizonBlendEndM);
            shader.SetFloat("oceanSss", ocean.oceanSss);
            shader.SetFloat("oceanSssGain", ocean.oceanSssGain);
            shader.SetInt("oceanSimEnabled", simWanted && oceanSeascapeSimReady ? 1 : 0);
            shader.SetFloat("oceanSimDomainM", ocean.oceanSimDomainM);
            shader.SetInt("oceanSimResolution", simResolution);
            shader.SetFloat("oceanSimBound", simBound);

            shader.SetStructuredBuffer("worldData", SDFRenderSystem.WorldDataBuffer!);
            shader.SetTexture2D("atmosphereSkyView", atmosphereSkyViewLut!);
            shader.SetTexture2D("oceanDepthBeforeTex", oceanDepthBeforeTex);
            shader.SetTexture2D("oceanMaterialBeforeTex", oceanMaterialBeforeTex!);
            shader.SetTexture2D("oceanColorBeforeTex", oceanColorBeforeTex!);
            shader.SetStructuredBuffer("oceanSimField", oceanSeascapeSimBuffer ?? oceanSeascapeDummySimBuffer!);
            shader.SetRWTexture2D("outputTexture", renderTex!);
            shader.SetRWTexture2D("depthNormals", depthNormalsTex!);
            shader.SetRWTexture2D("materialBuffer", materialTex!);
            shader.SetRWTexture2D("reflectionTexture", reflectionTex!);
            shader.SetRWTexture2D("refractionTexture", refractionTex!);
            shader.SetRWBuffer("entityIdBuffer", objectIdBuffer!);
            shader.SetRWTexture2D("primaryPosition", primaryPositionTex!);

            shader.Dispatch2D(shader.FindKernel("Execute"), texWidth, texHeight);

            if (!oceanSeascapePassLogged)
            {
                oceanSeascapePassLogged = true;
                Debug.Info($"Renderer: ocean seascape pass dispatched ({texWidth}x{texHeight}, " +
                    $"quality={ocean.oceanQuality})");
            }

            return true;
        }
    }
}
