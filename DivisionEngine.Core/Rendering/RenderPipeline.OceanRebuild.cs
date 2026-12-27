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
        private RWTexture2D<float4>? oceanSeascapeDummyCurrentTex;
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
        private static int OceanSeascapeSimSignatureFor(OceanSettings o, int resolution,
            Components.Environment env)
        {
            HashCode h = new HashCode();
            h.Add(resolution);
            h.Add(o.oceanSeed);
            h.Add(o.oceanSimDomainM);
            h.Add(o.oceanSimDepthM);
            h.Add(o.oceanSimAmplitudeM);
            h.Add(o.oceanWaveScale);
            h.Add(o.oceanWaveHeight);
            h.Add(o.oceanChop);
            h.Add(o.oceanTimeScale);
            h.Add(o.oceanWindDirectionDeg);
            // Doc 09 config (never its derived per-frame U10/gust/chop: those would reset
            // the sim every frame). Off-mode manual values above also remain in the hash.
            h.Add((int)o.oceanSeaState);
            h.Add(o.oceanWindSpeed);
            h.Add(o.oceanGustStrength);
            h.Add(o.oceanGustRate);
            h.Add(o.oceanFoamCoverage);
            // Auto derives heading/U10 from Environment wind; include its static inputs.
            h.Add(env.windDirection.x); h.Add(env.windDirection.y); h.Add(env.windStrength);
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
            oceanSeascapeDummyCurrentTex?.Dispose();
            oceanSeascapeDummyCurrentTex = null;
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
            // not run any more. A gated-off frame without a frame-index advance must not
            // leave history 'consecutive' for the next enabled frame, so reset it here.
            if (!OceanPassEnabled(worldData))
            {
                ResetOceanHistoryState();
                return false;
            }

            OceanSettings? ocean = GetActiveOceanSettings();
            if (ocean is null || Context is null) return false;

            float oceanTime = OceanTimeOverride ?? worldData.time * ocean.oceanTimeScale;
            // Doc 09: one sea-state block per frame. Off returns the manual wave fields
            // (amplitude scale 1, chop/wind direction exactly the pre-09 values); Auto
            // adds Environment wind + the deterministic seeded gust. The derived values
            // drive amplitude (Seascape + sim), chop, heading, foam coverage and roughness.
            Components.Environment environment = GetActiveAtmosphereEnvironment()
                ?? new Components.Environment();
            OceanSeaState seaState = OceanSeaState.Evaluate(ocean, environment, oceanTime);
            bool seaStateAuto = ocean.oceanSeaState == OceanSeaStateMode.Auto;
            float seaStateAmpScale = seaState.AmplitudeScale;
            float effectiveWindDirDeg = seaState.WindDirDeg;
            float effectiveChop = seaState.Chop;
            float foamCoverageGate = -1f;
            if (seaStateAuto) foamCoverageGate = seaState.FoamCoverage;
            if (ocean.oceanFoamCoverage >= 0f) foamCoverageGate = ocean.oceanFoamCoverage;
            // C1 world-origin sim anchor: cameraOrigin mod the periodic domain, in double.
            // qSim = rayDir.xz*t + anchor is congruent to the world hit modulo D, so the
            // tile stays world-anchored while avoiding large-|worldXZ| fraction loss.
            double simDomainD = ocean.oceanSimDomainM > 1e-3f ? ocean.oceanSimDomainM : 1.0;
            float simAnchorX = (float)(worldData.cameraOrigin.x -
                System.Math.Floor(worldData.cameraOrigin.x / simDomainD) * simDomainD);
            float simAnchorZ = (float)(worldData.cameraOrigin.z -
                System.Math.Floor(worldData.cameraOrigin.z / simDomainD) * simDomainD);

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
            // Doc 09 gust gain is applied at sample time (oceanSimGain), never baked into
            // Reset: the derived U10/gust changes every frame and must not reset/desync the
            // closed-form phase. Off has gain 1.0, so the baseline sample arithmetic is exact.
            float simGain = seaStateAmpScale;
            float simBaseBound = 0f;
            float simBound = 0f;

            if (simWanted)
            {
                int signature = OceanSeascapeSimSignatureFor(ocean, simResolution, environment);
                // C2: the linear Airy state is closed-form in oceanTime. Reset only on an
                // initial frame / config change; a frame-index gap or a frozen FrameCount
                // must not invalidate an exact phase state. Time jumps are set exactly below.
                bool reset = !oceanSeascapeSimReady || !oceanSeascapeSimSignatureSet ||
                    oceanSeascapeSimSignature != signature;
                if (reset)
                {
                    oceanSeascapeSim ??= new OceanDispersiveSimulation();
                    oceanSeascapeSim.Reset(simResolution, ocean.oceanSimDomainM, ocean.oceanSimDepthM,
                        simAmplitude, ocean.oceanSeed, effectiveWindDirDeg);
                    oceanSeascapeSimReady = oceanSeascapeSim.Initialized;
                    oceanSeascapeSimSignature = signature;
                    oceanSeascapeSimSignatureSet = true;
                    oceanSeascapeSimLastTime = oceanTime;
                    // Exact phase seek to the Seascape clock (--ocean-time N included):
                    // closed-form, no capped pre-roll and no dependence on prior frame gaps.
                    if (oceanSeascapeSimReady && oceanTime > 0f)
                        oceanSeascapeSim.SetElapsedSeconds(oceanTime);
                }

                if (oceanSeascapeSimReady)
                {
                    float dt = oceanTime - oceanSeascapeSimLastTime;
                    // Continuous small steps use Advance; a time jump or a backwards pin
                    // seeks the exact phase directly instead of clamping and desynchronising.
                    if (dt > 0.1f || dt < 0f)
                        oceanSeascapeSim.SetElapsedSeconds(oceanTime);
                    else if (dt > 0f)
                        oceanSeascapeSim.Advance(dt);
                    oceanSeascapeSimLastTime = oceanTime;

                    simBaseBound = oceanSeascapeSim.HeightBound;
                    simBound = simBaseBound * simGain;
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
            float ampScale = ocean.oceanWaveScale * (ocean.oceanWaveHeight / 1.2f) * seaStateAmpScale;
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

            // Doc 15 state: the rebuilt Seascape foam mask feeds a world-space ping-pong
            // field. Off (default) allocates/dispatches nothing; the surface keeps its
            // stateless mask exactly. Call after the sim upload so source and orbital slope
            // see this frame's Airy field.
            float foamOriginX = worldData.cameraOrigin.x - 0.5f * ocean.oceanFoamDomainM;
            float foamOriginZ = worldData.cameraOrigin.z - 0.5f * ocean.oceanFoamDomainM;
            bool foamStateValid = PrepareOceanSeascapeFoamState(worldData, ocean, seaState,
                environment, oceanTime, seaAmp0, seaMean, 2.2f + 2.8f * effectiveChop, foamCoverageGate,
                frameIndex, simWanted && oceanSeascapeSimReady, simBaseBound, simGain,
                simAnchorX, simAnchorZ);

            // Doc 19 (opt-in): validate the previous camera/history before the surface pass
            // decides whether to route water radiance to oceanCurrentTex. History is never
            // routed for debug views. The old temporal shader is reused verbatim.
            bool temporalWanted = ocean.oceanTemporalStrength > 0f && OceanDebugView == 0;
            bool temporalEnabled = false;
            bool historyValidNow = false;
            float oceanHistoryWeight = 0f;
            int oceanHistorySignatureNow = 0;
            CameraFrame oceanFrame = new CameraFrame
            {
                position = worldData.cameraOrigin,
                forward = worldData.camForward,
                right = worldData.camRight,
                up = worldData.camUp,
                screenDist = worldData.camScreenDist,
                aspect = texWidth / (float)texHeight,
                nearPlane = worldData.nearPlane,
                farPlane = worldData.farPlane,
            };
            if (temporalWanted)
            {
                temporalEnabled = EnsureOceanTemporalTargets(texWidth, texHeight);
                if (temporalEnabled)
                {
                    oceanHistorySignatureNow = ComputeOceanHistorySignature(worldData, ocean);
                    bool consecutive = oceanLastFrameIndex != int.MinValue &&
                        frameIndex == oceanLastFrameIndex + 1;
                    bool sameCameraFrame = oceanHasPreviousCamera &&
                        MathF.Abs(oceanFrame.screenDist - oceanPreviousCamera.screenDist) < 1e-4f &&
                        MathF.Abs(oceanFrame.aspect - oceanPreviousCamera.aspect) < 1e-4f;
                    bool cameraJump = oceanHasPreviousCamera &&
                        (math.length(oceanFrame.position - oceanPreviousCamera.position) > 8f ||
                         math.dot(oceanFrame.forward, oceanPreviousCamera.forward) < 0.9f);
                    historyValidNow = oceanHistoryReady && consecutive && sameCameraFrame &&
                        !cameraJump && oceanHistorySignatureSet &&
                        oceanHistorySignature == oceanHistorySignatureNow;
                    oceanHistoryWeight = historyValidNow ? ocean.oceanTemporalStrength : 0f;
                }
                else
                {
                    ResetOceanHistoryState();
                }
            }
            else
            {
                ResetOceanHistoryState();
            }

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
            shader.SetFloat("oceanSeaChop", 2.2f + 2.8f * effectiveChop);
            shader.SetFloat("oceanWindDirectionDeg", effectiveWindDirDeg);
            shader.SetInt("oceanSeed", ocean.oceanSeed);
            shader.SetInt("oceanQuality", (int)ocean.oceanQuality);
            shader.SetInt("oceanDebug", OceanDebugView);
            shader.SetFloat("oceanDetailStrength", ocean.oceanDetailStrength);
            shader.SetFloat("oceanDetailScale", ocean.oceanDetailScale);
            shader.SetInt("oceanDetailOctaves", ocean.oceanDetailOctaves);
            shader.SetFloat("oceanHeightMin", totalHeightMin);
            shader.SetFloat("oceanHeightMax", totalHeightMax);
            shader.SetInt("oceanReflectionEnabled", ocean.oceanReflectionEnabled ? 1 : 0);
            shader.SetFloat("oceanReflectionGain", ocean.oceanReflectionGain);
            shader.SetVector("oceanDeepColor", ocean.oceanDeepColor);
            shader.SetFloat("oceanSunHighlightStrength", ocean.oceanSunHighlightStrength);
            shader.SetInt("oceanSunGlitterEnabled", ocean.oceanSunGlitterEnabled ? 1 : 0);
            shader.SetFloat("oceanSunGlitterStrength", ocean.oceanSunGlitterStrength);
            shader.SetFloat("oceanSunGlitterClamp", ocean.oceanSunGlitterClamp);
            shader.SetFloat("oceanWindRoughness", ocean.oceanWindRoughness);
            shader.SetFloat("oceanSeaStateSlopeVariance", seaState.SlopeVariance);
            shader.SetVector("oceanGlitterWindDir", seaState.WindDir);
            shader.SetInt("oceanFrameIndex", frameIndex);
            shader.SetInt("oceanShoreDepth", ocean.oceanShoreDepth ? 1 : 0);
            shader.SetFloat("oceanShallowTint", ocean.oceanShallowTint);
            shader.SetFloat("oceanShallowDepthM", ocean.oceanShallowDepthM);
            shader.SetVector("oceanShallowColor", ocean.oceanShallowColor);
            shader.SetFloat("oceanShoreFadeM", ocean.oceanShoreFadeM);
            shader.SetFloat("oceanWaterOptics", ocean.oceanWaterOptics);
            shader.SetVector("oceanWaterAbsorption", ocean.oceanWaterAbsorption);
            shader.SetVector("oceanWaterScattering", ocean.oceanWaterScattering);
            shader.SetVector("oceanWaterDeepColor", ocean.oceanWaterDeepColor);
            shader.SetFloat("oceanWaterMaxPathM", ocean.oceanWaterMaxPathM);
            shader.SetFloat("oceanFoam", ocean.oceanFoam);
            shader.SetFloat("oceanFoamThreshold", ocean.oceanFoamThreshold);
            shader.SetFloat("oceanFoamSoftness", ocean.oceanFoamSoftness);
            shader.SetFloat("oceanFoamCrestStart", ocean.oceanFoamCrestStart);
            shader.SetFloat("oceanFoamCrestSpan", ocean.oceanFoamCrestSpan);
            shader.SetFloat("oceanFoamSlopeStart", ocean.oceanFoamSlopeStart);
            shader.SetFloat("oceanFoamSlopeFull", ocean.oceanFoamSlopeFull);
            shader.SetFloat("oceanFoamPatchScaleM", ocean.oceanFoamPatchScaleM);
            shader.SetFloat("oceanFoamDetailScaleM", ocean.oceanFoamDetailScaleM);
            shader.SetFloat("oceanFoamDetailStrength", ocean.oceanFoamDetailStrength);
            shader.SetFloat("oceanFoamCoverageGate", foamCoverageGate);
            shader.SetInt("oceanFoamStateValid", foamStateValid ? 1 : 0);
            shader.SetFloat("oceanFoamOriginX", foamOriginX);
            shader.SetFloat("oceanFoamOriginZ", foamOriginZ);
            shader.SetFloat("oceanFoamDomainM", ocean.oceanFoamDomainM);
            shader.SetFloat("oceanHorizonBlend", ocean.oceanHorizonBlend);
            shader.SetFloat("oceanHorizonBlendStartM", ocean.oceanHorizonBlendStartM);
            shader.SetFloat("oceanHorizonBlendEndM", ocean.oceanHorizonBlendEndM);
            shader.SetFloat("oceanSss", ocean.oceanSss);
            shader.SetFloat("oceanSssGain", ocean.oceanSssGain);
            shader.SetFloat("oceanSssCrestStartM", ocean.oceanSssCrestStartM);
            shader.SetFloat("oceanSssCrestSpanM", ocean.oceanSssCrestSpanM);
            shader.SetFloat("oceanSssThicknessM", ocean.oceanSssThicknessM);
            shader.SetFloat("oceanSssViewPower", ocean.oceanSssViewPower);
            shader.SetInt("oceanSimEnabled", simWanted && oceanSeascapeSimReady ? 1 : 0);
            shader.SetFloat("oceanSimDomainM", ocean.oceanSimDomainM);
            shader.SetInt("oceanSimResolution", simResolution);
            shader.SetFloat("oceanSimBound", simBaseBound);
            shader.SetFloat("oceanSimGain", simGain);
            shader.SetVector("oceanSimAnchorXZ", new float2(simAnchorX, simAnchorZ));
            shader.SetInt("oceanTemporalEnabled", temporalEnabled ? 1 : 0);

            shader.SetStructuredBuffer("worldData", SDFRenderSystem.WorldDataBuffer!);
            shader.SetTexture2D("atmosphereSkyView", atmosphereSkyViewLut!);
            shader.SetTexture2D("oceanDepthBeforeTex", oceanDepthBeforeTex);
            shader.SetTexture2D("oceanMaterialBeforeTex", oceanMaterialBeforeTex!);
            shader.SetTexture2D("oceanColorBeforeTex", oceanColorBeforeTex!);
            shader.SetStructuredBuffer("oceanSimField", oceanSeascapeSimBuffer ?? oceanSeascapeDummySimBuffer!);
            if (foamStateValid && oceanFoamStateA is not null && oceanFoamStateB is not null)
            {
                RWTexture2D<float4> foamStateNow = oceanFoamFlip != 0 ? oceanFoamStateB! : oceanFoamStateA!;
                shader.SetTexture2D("oceanFoamState", foamStateNow);
            }
            else
            {
                // oceanFoamStateValid == 0 makes every sample return without dereferencing the
                // state, so an already-bound SRV is a safe placeholder when advection is off.
                shader.SetTexture2D("oceanFoamState", oceanDepthBeforeTex);
            }
            shader.SetRWTexture2D("outputTexture", renderTex!);
            shader.SetRWTexture2D("depthNormals", depthNormalsTex!);
            shader.SetRWTexture2D("materialBuffer", materialTex!);
            shader.SetRWTexture2D("reflectionTexture", reflectionTex!);
            shader.SetRWTexture2D("refractionTexture", refractionTex!);
            shader.SetRWBuffer("entityIdBuffer", objectIdBuffer!);
            shader.SetRWTexture2D("primaryPosition", primaryPositionTex!);
            if (temporalEnabled && oceanCurrentTex is not null)
            {
                shader.SetRWTexture2D("oceanCurrentTex", oceanCurrentTex);
            }
            else
            {
                oceanSeascapeDummyCurrentTex ??= Context.CreateRWTexture2D<float4>(1, 1);
                shader.SetRWTexture2D("oceanCurrentTex", oceanSeascapeDummyCurrentTex);
            }

            shader.Dispatch2D(shader.FindKernel("Execute"), texWidth, texHeight);

            if (temporalEnabled)
            {
                // Doc 19 resolve: world-point reprojection through the previous camera, depth/
                // normal/motion/count validity, YCoCg clip and count cap (old shader reused).
                DivisionShader temporalShader = GetShader(typeof(OceanTemporalShader));
                temporalShader.SetFloat("width", texWidth);
                temporalShader.SetFloat("height", texHeight);
                temporalShader.SetFloat("aspect", texWidth / (float)texHeight);
                temporalShader.SetVector("jitter", cameraJitter);
                temporalShader.SetFloat("historyWeight", oceanHistoryWeight);
                temporalShader.SetInt("historyValid", historyValidNow ? 1 : 0);
                temporalShader.SetInt("oceanTemporalDebug", ocean.oceanTemporalDebug);
                CameraFrame prev = oceanHasPreviousCamera ? oceanPreviousCamera : oceanFrame;
                temporalShader.SetVector("prevCamPosition", prev.position);
                temporalShader.SetVector("prevCamForward", prev.forward);
                temporalShader.SetVector("prevCamRight", prev.right);
                temporalShader.SetVector("prevCamUp", prev.up);
                temporalShader.SetFloat("prevCamScreenDist", prev.screenDist);
                temporalShader.SetFloat("prevAspect", prev.aspect);
                temporalShader.SetStructuredBuffer("worldData", SDFRenderSystem.WorldDataBuffer!);
                temporalShader.SetTexture2D("oceanCurrentTex", oceanCurrentTex!);
                temporalShader.SetTexture2D("depthNormals", depthNormalsTex!);
                RWTexture2D<float4> readHistory = oceanHistoryFlip != 0 ? oceanHistoryB! : oceanHistoryA!;
                RWTexture2D<float4> writeHistory = oceanHistoryFlip != 0 ? oceanHistoryA! : oceanHistoryB!;
                RWTexture2D<float4> readMeta = oceanHistoryFlip != 0 ? oceanHistoryMetaB! : oceanHistoryMetaA!;
                RWTexture2D<float4> writeMeta = oceanHistoryFlip != 0 ? oceanHistoryMetaA! : oceanHistoryMetaB!;
                temporalShader.SetTexture2D("oceanHistoryRead", readHistory);
                temporalShader.SetTexture2D("oceanHistoryMetaRead", readMeta);
                temporalShader.SetRWTexture2D("outputTexture", renderTex!);
                temporalShader.SetRWTexture2D("oceanHistoryWrite", writeHistory);
                temporalShader.SetRWTexture2D("oceanHistoryMetaWrite", writeMeta);
                temporalShader.Dispatch2D(temporalShader.FindKernel("Execute"), texWidth, texHeight);

                oceanPreviousCamera = oceanFrame;
                oceanHasPreviousCamera = true;
                oceanHistoryReady = true;
                oceanHistorySignature = oceanHistorySignatureNow;
                oceanHistorySignatureSet = true;
                oceanLastFrameIndex = frameIndex;
                oceanHistoryFlip ^= 1;
            }

            if (!oceanSeascapePassLogged)
            {
                oceanSeascapePassLogged = true;
                Debug.Info($"Renderer: ocean seascape pass dispatched ({texWidth}x{texHeight}, " +
                    $"quality={ocean.oceanQuality})");
            }

            return true;
        }


        // -------------------------------------------------------------------------
        // Doc 15 — rebuilt-field foam advection/persistence state (opt-in).
        // State r is in the main shader's foamAmount units; source/mask constants mirror
        // OceanSeascapeShader's doc-07 rewire exactly. Uses old state fields/targets
        // (oceanFoamStateA/B, oceanFoamFlip, ...) that old PrepareOceanFoamState no longer
        // drives, so DisposeOceanResources' ReleaseOceanFoamState still owns cleanup.
        // -------------------------------------------------------------------------

        private static bool OceanSeascapeFoamWanted(OceanSettings o)
        {
            return o.oceanFoamAdvectEnabled && o.oceanFoam > 0f &&
                o.oceanQuality != OceanSettings.OceanQuality.Low;
        }

        private static int OceanSeascapeFoamResolution(OceanSettings.OceanQuality quality) =>
            quality == OceanSettings.OceanQuality.High ? 1024 : 512;

        /// <summary>Static state signature for rebuilt foam: only inputs its source/velocity use.</summary>
        private static int OceanSeascapeFoamSignatureFor(OceanSettings o, int resolution,
            Components.Environment env)
        {
            HashCode h = new HashCode();
            h.Add(2); // schema: rebuilt-field state (old schema 1 was Gerstner/old mask)
            h.Add(resolution);
            h.Add(o.oceanSeed); h.Add(o.oceanTimeScale); h.Add(o.oceanWaveScale);
            h.Add(o.oceanWaveHeight); h.Add(o.oceanLevel); h.Add((int)o.oceanQuality);
            h.Add(o.oceanWindDirectionDeg); h.Add(o.oceanChop);
            h.Add(o.oceanSimEnabled); h.Add(o.oceanSimDomainM);
            h.Add(o.oceanSimDepthM); h.Add(o.oceanSimAmplitudeM);
            h.Add((int)o.oceanSeaState); h.Add(o.oceanWindSpeed);
            h.Add(o.oceanGustStrength); h.Add(o.oceanGustRate); h.Add(o.oceanFoamCoverage);
            h.Add(o.oceanFoam); h.Add(o.oceanFoamThreshold); h.Add(o.oceanFoamSoftness);
            h.Add(o.oceanFoamCrestStart); h.Add(o.oceanFoamCrestSpan);
            h.Add(o.oceanFoamSlopeStart); h.Add(o.oceanFoamSlopeFull);
            h.Add(o.oceanFoamPatchScaleM); h.Add(o.oceanFoamDetailScaleM);
            h.Add(o.oceanFoamDetailStrength);
            h.Add(o.oceanFoamAdvectEnabled); h.Add(o.oceanFoamDecaySeconds);
            h.Add(o.oceanFoamDiffusion); h.Add(o.oceanFoamWindDrift);
            h.Add(o.oceanFoamOrbital); h.Add(o.oceanFoamDomainM); h.Add(o.oceanFoamInject);
            // Auto U10 / wind drift derive from Environment wind config (not per-frame gust).
            h.Add(env.windDirection.x); h.Add(env.windDirection.y); h.Add(env.windStrength);
            return h.ToHashCode();
        }

        /// <summary>
        /// Advances the opt-in doc-15 state for this frame. The window follows the camera XZ,
        /// but every texel is a world-space coordinate and the semi-Lagrangian lookup uses the
        /// previous frame's origin (no screen UV). Returns true only after the just-written
        /// target is ready to be sampled by the surface pass.
        /// </summary>
        private bool PrepareOceanSeascapeFoamState(SDFWorldDTO worldData, OceanSettings ocean,
            OceanSeaState seaState, Components.Environment environment, float oceanTime,
            float seaAmp0, float seaMean,
            float seaChop, float foamCoverageGate, int frameIndex, bool simActive,
            float simBound, float simGain, float simAnchorX, float simAnchorZ)
        {
            if (!OceanSeascapeFoamWanted(ocean))
            {
                // Keep allocated targets alive; just invalidate state so re-enabling injects.
                oceanFoamHasPrev = false;
                oceanFoamHistoryValid = false;
                oceanFoamLastFrameIndex = int.MinValue;
                oceanFoamLastWorldTime = float.NaN;
                oceanFoamSignatureSet = false;
                oceanFoamFlip = 0;
                return false;
            }

            int resolution = OceanSeascapeFoamResolution(ocean.oceanQuality);
            if (!EnsureOceanFoamState(resolution)) return false;

            float originX = worldData.cameraOrigin.x - 0.5f * ocean.oceanFoamDomainM;
            float originZ = worldData.cameraOrigin.z - 0.5f * ocean.oceanFoamDomainM;
            int signature = OceanSeascapeFoamSignatureFor(ocean, resolution, environment);
            float rawDt = oceanFoamHasPrev
                ? (worldData.time - oceanFoamLastWorldTime) * ocean.oceanTimeScale : 0f;
            bool consecutive = oceanFoamHasPrev && oceanFoamLastFrameIndex != int.MinValue &&
                frameIndex == oceanFoamLastFrameIndex + 1;
            bool cameraJump = oceanFoamHasPrev &&
                (math.length(worldData.cameraOrigin - oceanFoamPrevCamPos) >
                    0.25f * ocean.oceanFoamDomainM ||
                 math.dot(worldData.camForward, oceanFoamPrevCamForward) < 0.90f);
            bool reset = !oceanFoamHasPrev || !consecutive || !oceanFoamSignatureSet ||
                oceanFoamSignature != signature || cameraJump || !(rawDt > 0f) || rawDt > 0.25f;

            int steps = 1;
            float stepDt = 0f;
            if (!reset)
            {
                if (rawDt <= 0.05f) { steps = 1; stepDt = rawDt; }
                else
                {
                    steps = System.Math.Clamp((int)MathF.Ceiling(rawDt / 0.05f), 2, 4);
                    stepDt = rawDt / steps;
                }
            }

            DivisionShader foamShader = GetShader(typeof(OceanFoamStateShader));
            foamShader.SetInt("oceanFoamResolution", resolution);
            foamShader.SetInt("oceanSeed", ocean.oceanSeed);
            foamShader.SetFloat("oceanFoamDomainM", ocean.oceanFoamDomainM);
            foamShader.SetFloat("oceanFoamOriginX", originX);
            foamShader.SetFloat("oceanFoamOriginZ", originZ);
            float seaK0 = 0.16f;
            foamShader.SetFloat("oceanSeaTime",
                oceanTime * (0.8f * 0.16f / MathF.Max(seaK0, 1e-4f)));
            foamShader.SetFloat("oceanSeaAmp0", seaAmp0);
            foamShader.SetFloat("oceanSeaMean", seaMean);
            foamShader.SetFloat("oceanSeaK0", seaK0);
            foamShader.SetFloat("oceanSeaChop", seaChop);
            foamShader.SetFloat("oceanWindDirectionDeg", seaState.WindDirDeg);
            foamShader.SetFloat("oceanFoam", ocean.oceanFoam);
            foamShader.SetFloat("oceanFoamThreshold", ocean.oceanFoamThreshold);
            foamShader.SetFloat("oceanFoamSoftness", ocean.oceanFoamSoftness);
            foamShader.SetFloat("oceanFoamCrestStart", ocean.oceanFoamCrestStart);
            foamShader.SetFloat("oceanFoamCrestSpan", ocean.oceanFoamCrestSpan);
            foamShader.SetFloat("oceanFoamSlopeStart", ocean.oceanFoamSlopeStart);
            foamShader.SetFloat("oceanFoamSlopeFull", ocean.oceanFoamSlopeFull);
            foamShader.SetFloat("oceanFoamPatchScaleM", ocean.oceanFoamPatchScaleM);
            foamShader.SetFloat("oceanFoamDetailScaleM", ocean.oceanFoamDetailScaleM);
            foamShader.SetFloat("oceanFoamDetailStrength", ocean.oceanFoamDetailStrength);
            foamShader.SetFloat("oceanFoamCoverageGate", foamCoverageGate);
            foamShader.SetFloat("oceanFoamDecaySeconds", ocean.oceanFoamDecaySeconds);
            foamShader.SetFloat("oceanFoamDiffusion", ocean.oceanFoamDiffusion);
            foamShader.SetFloat("oceanFoamWindDrift", ocean.oceanFoamWindDrift);
            foamShader.SetFloat("oceanFoamOrbital", ocean.oceanFoamOrbital);
            foamShader.SetFloat("oceanFoamInject", ocean.oceanFoamInject);
            foamShader.SetFloat("oceanFoamU10", seaState.U10);
            foamShader.SetInt("oceanSimEnabled", simActive ? 1 : 0);
            foamShader.SetInt("oceanSimResolution", OceanSeascapeSimResolution(ocean.oceanQuality));
            foamShader.SetFloat("oceanSimDomainM", ocean.oceanSimDomainM);
            foamShader.SetFloat("oceanSimBound", simBound);
            foamShader.SetFloat("oceanSimGain", simGain);
            foamShader.SetVector("oceanSimShiftXZ", new float2(
                worldData.cameraOrigin.x - simAnchorX, worldData.cameraOrigin.z - simAnchorZ));
            foamShader.SetStructuredBuffer("oceanSimField",
                oceanSeascapeSimBuffer ?? oceanSeascapeDummySimBuffer!);

            int kernel = foamShader.FindKernel("Execute");
            for (int step = 0; step < steps; step++)
            {
                RWTexture2D<float4> readState = oceanFoamFlip != 0 ? oceanFoamStateB! : oceanFoamStateA!;
                RWTexture2D<float4> writeState = oceanFoamFlip != 0 ? oceanFoamStateA! : oceanFoamStateB!;
                bool resetStep = reset && step == 0;
                foamShader.SetInt("oceanFoamReset", resetStep ? 1 : 0);
                foamShader.SetFloat("oceanFoamDt", stepDt);
                if (step == 0)
                {
                    foamShader.SetFloat("oceanFoamPrevOriginX",
                        oceanFoamHasPrev ? oceanFoamPrevOriginX : originX);
                    foamShader.SetFloat("oceanFoamPrevOriginZ",
                        oceanFoamHasPrev ? oceanFoamPrevOriginZ : originZ);
                }
                else
                {
                    foamShader.SetFloat("oceanFoamPrevOriginX", originX);
                    foamShader.SetFloat("oceanFoamPrevOriginZ", originZ);
                }
                foamShader.SetTexture2D("oceanFoamStatePrev", readState);
                foamShader.SetRWTexture2D("oceanFoamStateNext", writeState);
                foamShader.Dispatch2D(kernel, resolution, resolution);
                oceanFoamFlip ^= 1;
            }

            oceanFoamHasPrev = true;
            oceanFoamHistoryValid = true;
            oceanFoamSignature = signature;
            oceanFoamSignatureSet = true;
            oceanFoamLastFrameIndex = frameIndex;
            oceanFoamLastWorldTime = worldData.time;
            oceanFoamPrevOriginX = originX;
            oceanFoamPrevOriginZ = originZ;
            oceanFoamOriginX = originX;
            oceanFoamOriginZ = originZ;
            oceanFoamPrevCamPos = worldData.cameraOrigin;
            oceanFoamPrevCamForward = worldData.camForward;
            return true;
        }
    }
}
