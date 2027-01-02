//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// World-space spectral ocean surface pass and FLIP feedback transport.
//
// The sea is treated as a deformed implicit plane in world space:
//     F(p, t) = p.y - oceanLevel - H(p.xz, t) = 0
// where H is the spectral field: GPU FFT cascades c0..c2 (long swell, wind sea,
// ripple; c3..c5 are normal-only detail) plus the FLIP feedback transport when
// Ocean Fluid coupling is active. The legacy Seascape generator, the Seascape +
// spectrum bridge and the dispersive Airy/eWave residual layer are retired.
//
// One full-screen pass after the SDF G-buffer block enters this world, followed by two
// short passes for the SDF shoreline/contact rework:
//   * reconstruct the jittered camera ray exactly like the SDF shader;
//   * slab-bracket the implicit plane and solve a heightfield root;
//   * depth-test against the pre-water snapshot;
//   * write the same G-buffer data the SDF writes (renderTex, depthNormals,
//     materialBuffer, reflection/refraction clear, entity id, primary position).
// Then SDFShader3D.ExecuteOceanProximity runs the direct nearest-object SDF query at each
// adopted water hit (same ObjectSDF/terrain/DSDF sampling as the SDF renderer; no copy, no
// ray march), and OceanSeascapeShader.ExecuteShore composites contact foam. The wet band is
// a separate pre-water pass over above-water SDF geometry only.
// SkyDetail then applies aerial perspective and cloud clipping; DenoiseResolve applies ACES.
//
using DivisionEngine.Components;
using DivisionEngine.Graphics;
using DivisionEngine.Rendering.Ocean;
using DivisionEngine.Systems;

namespace DivisionEngine.Rendering
{
    /// <summary>
    /// Spectral ocean orchestration: spectrum generation, feedback transport and the
    /// ocean surface dispatch.
    /// </summary>
    public partial class RenderPipeline
    {
        private StructuredBuffer<float4>? oceanFluidFeedbackDummyBuffer;
        private bool oceanSeascapePassLogged;
        private OceanSpectrumSetup? oceanSpectrumSetup;
        private int oceanSpectrumSetupSignature;
        private bool oceanSpectrumSetupReady;
        private bool oceanSpectrumFallbackLogged;
        private Buffer<float4>? oceanTerrainDummyHeight;
        private Buffer<int4>? oceanTerrainDummyChunk;
        private StructuredBuffer<TerrainDTO>? oceanTerrainDummyMetadata;
        private RWTexture3D<float4>? oceanAerialDummy;

        /// <summary>Feedback transport field resolution by quality tier; always a power of two.</summary>
        private static int OceanFeedbackFieldResolution(OceanSettings.OceanQuality quality) => quality switch
        {
            OceanSettings.OceanQuality.Low => 64,
            OceanSettings.OceanQuality.High => 256,
            _ => 128,
        };

        /// <summary>
        /// Per-axis texel count of the world-space SDF coastline field by ocean quality tier.
        /// At the 1024 m base domain this is 5.3 m / 3.2 m / 2.0 m per texel (Low/Medium/High);
        /// the field contains the SDF world test, not wave detail, so this is only the smooth
        /// coast-distance probe the editable wave-height curve reads.
        /// </summary>
        private static int OceanCoastFieldResolutionFor(OceanSettings.OceanQuality quality) => quality switch
        {
            OceanSettings.OceanQuality.Low => 192,
            OceanSettings.OceanQuality.High => 512,
            _ => 320,
        };

        /// <summary>Releases targets owned only by the rebuilt ocean path.</summary>
        private void DisposeOceanSeascapeResources()
        {
            SafeDispose(oceanFluidFeedbackDummyBuffer, nameof(oceanFluidFeedbackDummyBuffer));
            oceanFluidFeedbackDummyBuffer = null;
            DisposeOceanSpectrumResources();
            DisposeOceanFoamState();
            SafeDispose(oceanTerrainDummyHeight, nameof(oceanTerrainDummyHeight));
            oceanTerrainDummyHeight = null;
            SafeDispose(oceanTerrainDummyChunk, nameof(oceanTerrainDummyChunk));
            oceanTerrainDummyChunk = null;
            SafeDispose(oceanTerrainDummyMetadata, nameof(oceanTerrainDummyMetadata));
            oceanTerrainDummyMetadata = null;
            SafeDispose(oceanAerialDummy, nameof(oceanAerialDummy));
            oceanAerialDummy = null;
            oceanSpectrumSetup = null;
            oceanSpectrumSetupReady = false;
            oceanSpectrumSetupSignature = 0;
            oceanSpectrumFallbackLogged = false;
            oceanSeascapePassLogged = false;
        }

        /// <summary>
        /// Runs the world-space spectral ocean surface pass. Called once per
        /// frame from RenderFrame immediately after the SDF dispatch block and before
        /// SkyDetail, i.e. at the existing ocean hook.
        /// </summary>
        private bool RunOceanSeascapeSurface(SDFWorldDTO worldData, int texWidth, int texHeight,
            float2 cameraJitter, int frameIndex, GpuTimingCapture? timedCapture)
        {
            // OceanPassEnabled is a pure eligibility check (procedural sky, active camera,
            // ocean enabled, not orbital/debug). A gated-off frame allocates and writes
            // nothing.
            if (!OceanPassEnabled(worldData))
            {
                // The ocean is disabled or its OceanSettings component is gone: release the
                // full-resolution snapshots, foam inputs, proximity target and FFT/foam
                // history instead of keeping them resident until device teardown. A
                // re-enable reallocates on the next ocean-enabled frame.
                Components.OceanSettings? currentOcean = GetActiveOceanSettings();
                if (currentOcean is null || !currentOcean.oceanEnabled)
                    ReleaseOceanIdleTargets();

                // Ocean Fluid only acts while the ocean pass is enabled. Release rather
                // than park: toggling the ocean off drops the FLIP/SDF allocations.
                ReleaseOceanFluidIfIdle();
                ReleaseOceanFoamState();
                return false;
            }

            OceanSettings? ocean = GetActiveOceanSettings();
            if (ocean is null || Context is null) return false;
            // Compiled on a background worker by the first-frame preflight; if a reload
            // removed it, skip the ocean rather than compiling inside the frame.
            DivisionShader? shader = GetCachedShader(typeof(OceanSeascapeShader));
            if (shader is null) return false;

            // Checkerboard parity is shared with SDF: dispatch half the columns on the same
            // (frameIndex & 1) parity and touch only those pixels. The snapshots stay full
            // resolution; the active parity reads fresh SDF data and the inactive parity is
            // neither read nor written here.
            bool checkerboard = CheckerboardRenderingEnabled;
            int dispatchWidth = checkerboard ? (texWidth + 1) / 2 : texWidth;

            float oceanTime = OceanTimeOverride ?? worldData.time * ocean.oceanTimeScale;
            // One sea-state block per frame. Off returns the manual wave fields
            // (amplitude scale 1, heading from oceanWindDirectionDeg); Auto adds the
            // Environment wind / deterministic gust. The derived values drive spectral
            // amplitude, wind heading and Cox-Munk roughness.
            Components.Environment environment = GetActiveAtmosphereEnvironment()
                ?? new Components.Environment();
            OceanSeaState seaState = OceanSeaState.Evaluate(ocean, environment, oceanTime);
            float seaStateAmpScale = seaState.AmplitudeScale;
            // Foam coverage target: explicit oceanFoamCoverage >= 0, else Auto from the
            // resolved U10 (Off = manual wind, Auto = env wind x deterministic gust), then
            // passed through the authoring remap curve (x = raw target, y = coverage 0..1).
            float rawFoamCoverage = seaState.EffectiveFoamCoverage;
            float foamCoverageGate = OceanCurves.EvaluateCoverage(ocean.oceanFoamCoverageCurve, rawFoamCoverage);
            // FLIP feedback transport anchor: cameraOrigin mod the 128 m periodic field, in
            // double. qSim = rayDir.xz*t + anchor is congruent to the world hit modulo the
            // domain, so the field stays world-anchored while avoiding large-|worldXZ|
            // fraction loss.
            double simDomainD = OceanFluidConstants.FeedbackFieldDomainM;
            float simAnchorX = (float)(worldData.cameraOrigin.x -
                System.Math.Floor(worldData.cameraOrigin.x / simDomainD) * simDomainD);
            float simAnchorZ = (float)(worldData.cameraOrigin.z -
                System.Math.Floor(worldData.cameraOrigin.z / simDomainD) * simDomainD);

            // ---- pre-water snapshots (SRV copies before the live targets become UAVs) ----
            if (timedCapture is not null)
                TimedSectionBegin(timedCapture, GpuTimingCapture.SlotOceanSnapshots);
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
            if (timedCapture is not null)
                TimedSectionEnd(timedCapture, GpuTimingCapture.SlotOceanSnapshots);

            // ---- spectral wave source: mandatory when the ocean pass is enabled ----
            // c0..c2 are geometric (long swell, wind sea, ripple); c3..c5 are normal-only
            // detail cascades. Generation is a separate pass before the surface dispatch
            // because the surface pass consumes all of its SRVs/UAVs. There is no Seascape
            // fallback: a generation failure disables the ocean for that frame.
            int geometricSpectrumResolution = OceanSpectrumCascades.ResolutionFor(ocean.oceanQuality);
            int simResolution = OceanFeedbackFieldResolution(ocean.oceanQuality);
            bool spectrumActive;
            try
            {
                int spectrumSignature = OceanSpectrumSetup.StaticSignature(ocean, seaState, environment, geometricSpectrumResolution);
                if (!oceanSpectrumSetupReady || oceanSpectrumSetup is null || oceanSpectrumSetupSignature != spectrumSignature)
                {
                    oceanSpectrumSetup = OceanSpectrumSetup.Build(ocean, seaState, environment, geometricSpectrumResolution);
                    oceanSpectrumSetupSignature = spectrumSignature;
                    oceanSpectrumSetupReady = true;
                }
                else
                {
                    oceanSpectrumSetup = oceanSpectrumSetup.WithLevels(ocean, seaState, geometricSpectrumResolution);
                }
                spectrumActive = RunOceanSpectrumGeneration(oceanSpectrumSetup, oceanTime, timedCapture);
            }
            catch (Exception ex)
            {
                spectrumActive = false;
                if (!oceanSpectrumFailureLogged)
                {
                    oceanSpectrumFailureLogged = true;
                    Debug.Error("Renderer: ocean spectrum setup failed", ex);
                }
            }
            if (!spectrumActive || oceanSpectrumSetup is null)
            {
                if (!oceanSpectrumFallbackLogged)
                {
                    oceanSpectrumFallbackLogged = true;
                    Debug.Error("Renderer: ocean spectrum generation failed; ocean disabled (no Seascape fallback).");
                }
                ReleaseOceanFluidIfIdle();
                return false;
            }
            OceanSpectrumSetup setup = oceanSpectrumSetup;

            if (oceanFluidFeedbackDummyBuffer is null)
            {
                // The shader always declares the feedback SRV. Bind a one-element park buffer;
                // oceanSimEnabled == 0 makes every sample return exactly zero.
                oceanFluidFeedbackDummyBuffer = Context.CreateStructuredBuffer(new float4[1]);
            }

            // ---- crest/trough/foam height reference ----
            // A0 = 0.6 * (Hs / 1.2) * waveScale * seaStateAmplitudeScale * amplitudeCurveScale:
            // the 1.2 m / 1.0 default is the calibrated crest reference used by
            // foam/trough/crest tint. The curve factor is exactly 1 at the identity curve, so the
            // old formula is unchanged for existing worlds; non-identity curves scale it by the
            // geometric target-amplitude ratio.
            float ampScale = ocean.oceanWaveScale * (ocean.oceanWaveHeight / 1.2f) * seaStateAmpScale
                * setup.AmplitudeCurveScale;
            if (!float.IsFinite(ampScale) || ampScale < 0f) ampScale = 0f;
            float seaAmp0 = 0.6f * ampScale;
            // A tiny slab pad keeps the bracket non-degenerate for the flat mirror-calm path
            // (waveScale 0 -> H is identically 0) and absorbs float/calibration rounding.
            const float boundPad = 0.01f;
            float spectrumDispBound = MathF.Max(setup.TotalDispBound, 0.05f);
            float spectrumHeightBound = MathF.Max(setup.TotalHeightBound, 0f);
            float spectrumFarHeightBound = MathF.Max(setup.HeightBound[0], 0.05f);
            int terrainHeightCount = terrainHeightBuffer?.Length ?? 0;
            int terrainChunkCount = terrainChunkInfoBuffer?.Length ?? 0;
            // Terrain-driven shallow effects (swash/run-up, surf break, shallow tint, wet band)
            // stay available while either the SDF coast response or the legacy depth damping is
            // on. With the coast response active, setting Legacy Depth Damping to 0 only removes
            // the legacy shoal term; it must not disable shoreline depth queries.
            bool terrainPresent = (ocean.oceanCoastWaveStrength > 0f || ocean.oceanShallowWaveAttenuation > 0f) &&
                terrainHeightCount > 1 && terrainChunkCount > 0 &&
                terrainMetadataBuffer is { Length: > 0 };
            // Shoreline shoaling/swash (OceanSeascapeShader.CascadeShallowWeight /
            // ShoreSwashHeight) raises the surface by up to ~1.55x in the shallow band and
            // adds the swash term near the waterline. Pad the conservative trace bracket when
            // terrain is present so the first-crossing search still brackets every crest;
            // without terrain the arithmetic is unchanged.
            float shorePadMax = terrainPresent ? 0.62f * spectrumHeightBound + 0.70f * seaAmp0 + 0.45f : 0f;
            float shorePadMin = terrainPresent ? 0.62f * spectrumHeightBound + 0.55f * seaAmp0 + 0.30f : 0f;
            float totalHeightMin = -spectrumHeightBound - boundPad - shorePadMin;
            float totalHeightMax = spectrumHeightBound + boundPad + shorePadMax;

            // Ocean Fluid runs here, after the spectrum field is generated and before the
            // ocean surface dispatch. It returns the local feedback field's bounds/origin for
            // the ocean shader and the liquid pass. Off = no allocation and no dispatch, and
            // FeedbackActive stays false so the ocean arithmetic is unchanged.
            OceanFluidFrameInfo fluidInfo = PrepareOceanFluid(worldData, ocean, frameIndex, timedCapture);
            if (fluidInfo.FeedbackActive)
            {
                totalHeightMin -= fluidInfo.Bound;
                totalHeightMax += fluidInfo.Bound;
            }
            // Build the periodic feedback transport field the ocean shader samples as
            // oceanSimField (feedback only; no Airy residual). Null when feedback is off, in
            // which case the one-element park buffer is bound and oceanSimEnabled == 0.
            RWStructuredBuffer<float4>? combinedSimField = InjectOceanFluidFeedbackIntoSimField(
                fluidInfo, simResolution);
            // FlipOnly debug: the simulation/coupling ran, but leave the SDF pixels untouched
            // so the liquid pass is judged without ocean water underneath.
            if (fluidInfo.FeedbackActive && ocean.oceanFluidDebug == OceanFluidDebugView.FlipOnly)
                return false;
            bool simEnabledForOcean = combinedSimField is not null;
            float simBoundForOcean = combinedSimField is not null ? OceanFluidConstants.FeedbackMaxEtaM : 0f;
            const float simGain = 1f;

            // Unified Crest Foam history: advances at 30 Hz from world time after the FFT
            // targets exist and before the surface pass samples the latest target. Foam off,
            // coverage 0 or dispatch failure returns false and the surface uses its fresh +
            // coverage-fill path (still all-band and every distance).
            bool foamStateValid = PrepareOceanFoamState(worldData, ocean, setup, seaState,
                foamCoverageGate, seaAmp0, frameIndex, timedCapture);

            // ---- world-space SDF coastline wave-height field ----
            // The SDF world test writes one sea-level distance per texel of a camera-following
            // grid; the ocean wave field samples it by world XZ through the editable coast curve.
            // A 1024 m domain covers the shoreline/surf scale near the view; reaches above 128 m
            // switch to 2048 m so the whole curve span fits in the field. The camera bias is
            // one eighth of the domain beyond the camera, then snapped to the texel grid so the
            // field stays world-anchored while the camera moves. With no SDF objects, strength 0
            // or reach 0 the pass is skipped and the ocean falls back to the legacy depth path.
            bool coastFieldWanted = ocean.oceanCoastWaveStrength > 0f &&
                ocean.oceanCoastWaveReachM > 0f && objectRefs is { Length: > 0 };
            int coastFieldResolution = OceanCoastFieldResolutionFor(ocean.oceanQuality);
            float coastFieldDomainM = ocean.oceanCoastWaveReachM > 128f ? 2048f : 1024f;
            float coastFieldTexelM = coastFieldDomainM / coastFieldResolution;
            float2 coastForward = new float2(worldData.camForward.x, worldData.camForward.z);
            float coastForwardLen = MathF.Sqrt(coastForward.x * coastForward.x +
                coastForward.y * coastForward.y);
            if (coastForwardLen > 1e-4f)
                coastForward = new float2(coastForward.x / coastForwardLen,
                    coastForward.y / coastForwardLen);
            else
                coastForward = new float2(0f, 0f);
            float2 coastProbe = new float2(worldData.cameraOrigin.x, worldData.cameraOrigin.z) +
                coastForward * (coastFieldDomainM * 0.15f);
            float2 coastFieldOrigin = new float2(
                MathF.Floor((coastProbe.x - coastFieldDomainM * 0.5f) / coastFieldTexelM) * coastFieldTexelM,
                MathF.Floor((coastProbe.y - coastFieldDomainM * 0.5f) / coastFieldTexelM) * coastFieldTexelM);
            DivisionShader? coastFieldShader = coastFieldWanted
                ? GetCachedShader(typeof(SDFShader3D)) : null;
            int coastFieldKernel = coastFieldShader?.FindKernel("ExecuteOceanCoastProximity") ?? -1;
            bool coastFieldCanDispatch = coastFieldShader is not null && coastFieldKernel >= 0;
            RWTexture2D<float4>? oceanCoastFieldTarget = coastFieldCanDispatch
                ? EnsureOceanCoastFieldTarget(coastFieldResolution) : null;

            shader.SetFloat("width", texWidth);
            shader.SetFloat("height", texHeight);
            shader.SetFloat("aspect", texWidth / (float)texHeight);
            shader.SetVector("jitter", cameraJitter);
            shader.SetFloat("oceanTime", oceanTime);
            shader.SetFloat("oceanLevel", ocean.oceanLevel);
            shader.SetFloat("oceanSeaAmp0", seaAmp0);
            shader.SetInt("oceanSeed", ocean.oceanSeed);
            shader.SetInt("oceanDebug", OceanDebugView);
            shader.SetInt("oceanTier", (int)ocean.oceanQuality);
            shader.SetFloat("oceanHeightMin", totalHeightMin);
            shader.SetFloat("oceanHeightMax", totalHeightMax);
            shader.SetInt("oceanReflectionEnabled", ocean.oceanReflectionEnabled ? 1 : 0);
            shader.SetFloat("oceanReflectionGain", ocean.oceanReflectionGain);
            shader.SetFloat("oceanFresnelCap", ocean.oceanFresnelCap);
            shader.SetFloat("oceanReflectionRoughness", ocean.oceanReflectionRoughness);
            // SDF-depth SSR: only trace when the scene actually has SDF geometry; open-ocean
            // views (no terrain/objects in the snapshot) keep the sky-LUT reflection at zero cost.
            bool ssrSceneGeometry = objectRefs is { Length: > 0 };
            shader.SetInt("oceanSsrEnabled", ocean.oceanSsrEnabled ? 1 : 0);
            shader.SetFloat("oceanSsrStrength", ocean.oceanSsrStrength);
            shader.SetFloat("oceanSsrMaxDistanceM", ocean.oceanSsrMaxDistanceM);
            shader.SetInt("oceanSsrSceneGeometry", ssrSceneGeometry ? 1 : 0);
            // Screen-space refraction (F2): above-water refracted submerged trace and underwater
            // Snell-window scene/sky tracing; TIR/Fresnel reflection SSR stays on the SSR gate.
            shader.SetInt("oceanRefractionEnabled", ocean.oceanRefractionEnabled ? 1 : 0);
            shader.SetInt("oceanWaveShadowsEnabled", ocean.oceanWaveShadowsEnabled ? 1 : 0);
            // F5 physical in-water transport (absorption/scattering, downwelling sun+sky, depth
            // attenuation, single scatter + asymptotic deep) is opt-in. The default body is the
            // calibrated legacy deepColor anchor; oceanDeepColor is that legacy/art override
            // (windsea is the authored preset that sets it via --ocean-deep-color / DeepColor).
            float3 deepScatter = ocean.oceanDeepColorFromIops
                ? OceanGenera.OceanDeepScatterFromIops(ocean.oceanWaterAbsorption, ocean.oceanWaterScattering)
                : ocean.oceanDeepColor.rgb;
            shader.SetVector("oceanDeepColor", new float4(deepScatter, 1f));
            shader.SetInt("oceanDeepColorFromIops", ocean.oceanDeepColorFromIops ? 1 : 0);
            shader.SetFloat("oceanSunHighlightStrength", ocean.oceanSunHighlightStrength);
            shader.SetInt("oceanSunGlitterEnabled", ocean.oceanSunGlitterEnabled ? 1 : 0);
            shader.SetFloat("oceanSunGlitterStrength", ocean.oceanSunGlitterStrength);
            shader.SetFloat("oceanSunGlitterClamp", ocean.oceanSunGlitterClamp);
            shader.SetFloat("oceanWindRoughness", ocean.oceanWindRoughness);
            shader.SetFloat("oceanSeaStateSlopeVariance", seaState.SlopeVariance);
            shader.SetVector("oceanGlitterWindDir", seaState.WindDir);
            shader.SetInt("oceanFrameIndex", frameIndex);
            shader.SetInt("enableCheckerboard", checkerboard ? 1 : 0);
            shader.SetFloat("oceanShallowTint", ocean.oceanShallowTint);
            shader.SetFloat("oceanShallowDepthM", ocean.oceanShallowDepthM);
            shader.SetVector("oceanShallowColor", ocean.oceanShallowColor);
            shader.SetFloat("oceanShoreFadeM", ocean.oceanShoreFadeM);
            shader.SetInt("oceanWetBandEnabled", ocean.oceanWetBandEnabled ? 1 : 0);
            shader.SetFloat("oceanWetBandStrength", ocean.oceanWetBandStrength);
            shader.SetFloat("oceanWetBandDarkening", ocean.oceanWetBandDarkening);
            shader.SetFloat("oceanWetBandReflection", ocean.oceanWetBandReflection);
            shader.SetFloat("oceanWetBandWidth", ocean.oceanWetBandWidth);
            shader.SetVector("oceanWaterAbsorption", ocean.oceanWaterAbsorption);
            shader.SetVector("oceanWaterScattering", ocean.oceanWaterScattering);
            shader.SetFloat("oceanWaterMaxPathM", ocean.oceanWaterMaxPathM);
            shader.SetFloat("oceanSssStrength", ocean.oceanSssStrength);
            shader.SetInt("oceanSssPhysical", ocean.oceanSssPhysical ? 1 : 0);
            shader.SetFloat("oceanSssPhysicalStrength", ocean.oceanSssPhysicalStrength);
            shader.SetVector("oceanSssTint", ocean.oceanSssTint);
            shader.SetFloat("oceanSssBase", ocean.oceanSssBase);
            shader.SetFloat("oceanSssSun", ocean.oceanSssSun);
            shader.SetFloat("oceanSssSunFallOff", ocean.oceanSssSunFallOff);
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
            shader.SetFloat("oceanFoamWindStretch", ocean.oceanFoamWindStretch);
            shader.SetFloat("oceanFoamBubbles", ocean.oceanFoamBubbles);
            shader.SetFloat("oceanFoamResidual", ocean.oceanFoamResidual);
            shader.SetFloat("oceanFoamCapScaleM", ocean.oceanFoamCapScaleM);
            shader.SetInt("oceanFoamStateValid", foamStateValid ? 1 : 0);
            shader.SetFloat("oceanFoamStateOriginX", oceanFoamOriginX);
            shader.SetFloat("oceanFoamStateOriginZ", oceanFoamOriginZ);
            shader.SetFloat("oceanFoamStateDomainM", oceanFoamDomainM);
            shader.SetFloat("oceanShoreFoam", ocean.oceanShoreFoam);
            shader.SetInt("oceanSimEnabled", simEnabledForOcean ? 1 : 0);
            shader.SetFloat("oceanSimDomainM", OceanFluidConstants.FeedbackFieldDomainM);
            shader.SetInt("oceanSimResolution", simResolution);
            shader.SetFloat("oceanSimBound", simBoundForOcean);
            shader.SetFloat("oceanSimGain", simGain);
            shader.SetVector("oceanSimAnchorXZ", new float2(simAnchorX, simAnchorZ));

            // Spectral uniforms. The resources and terrain buffers are bound below; disabled
            // detail cascades get safe stand-ins so every declared SRV is valid.
            int spectrumDetailCount = 0;
            for (int c = 3; c < 6 && c < oceanSpectrumDisp.Length; c++)
            {
                if (oceanSpectrumDisp[c] is not null && oceanSpectrumSurf[c] is not null &&
                    c < oceanSpectrumResolutions.Length && oceanSpectrumResolutions[c] > 0)
                    spectrumDetailCount++;
            }
            shader.SetInt("oceanSpectrumDetailEnabled", spectrumDetailCount);
            shader.SetInt("oceanTerrainPresent", terrainPresent ? 1 : 0);
            shader.SetInt("oceanTerrainHeightCount", terrainHeightCount);
            shader.SetInt("oceanTerrainChunkCount", terrainChunkCount);
            shader.SetFloat("oceanSpectrumFoldFoam", ocean.oceanSpectrumFoldFoam);
            shader.SetFloat("oceanSpectrumDispBound", spectrumDispBound);
            shader.SetFloat("oceanSpectrumFarHeightBound", spectrumFarHeightBound);
            shader.SetFloat("oceanSpectrumLodBias", ocean.oceanSpectrumLodBias);
            shader.SetFloat("oceanSpectrumNormalGain", ocean.oceanSpectrumNormalGain);
            for (int c = 0; c < 6; c++)
            {
                float slopeVar = c < setup.SlopeVariance.Length ? setup.SlopeVariance[c] : 0f;
                shader.SetFloat($"oceanSpectrumSlopeVar{c}", MathF.Max(slopeVar, 0f));
            }
            // Per-band height RMS for local-crest foam detection at every geometric scale.
            for (int c = 0; c < 3; c++)
            {
                float heightVar = c < setup.TargetVariance.Length ? setup.TargetVariance[c] : 0f;
                shader.SetFloat($"oceanSpectrumHeightSigma{c}", MathF.Sqrt(MathF.Max(heightVar, 0f)));
            }
            shader.SetFloat("oceanShallowWaveAttenuation", ocean.oceanShallowWaveAttenuation);
            shader.SetFloat("oceanShallowsMaxDepthM", ocean.oceanShallowsMaxDepthM);
            // SDF coastline wave-height response. oceanCoastWaveActive starts at 0 so a failed
            // or skipped SDF coast dispatch falls back cleanly to the legacy depth path; it is
            // raised after the field dispatch below, before the wet band and main ocean pass.
            shader.SetInt("oceanCoastWaveActive", 0);
            shader.SetFloat("oceanCoastWaveStrength", ocean.oceanCoastWaveStrength);
            shader.SetFloat("oceanCoastWaveReachM", ocean.oceanCoastWaveReachM);
            shader.SetVector("oceanCoastFieldOrigin", coastFieldOrigin);
            shader.SetFloat("oceanCoastFieldDomainM", coastFieldDomainM);
            shader.SetTexture2D("oceanCoastField",
                oceanCoastFieldTarget ?? EnsureOceanProximityTarget(0, 0, false));
            shader.SetTexture2D("oceanCoastWaveCurve",
                EnsureOceanCoastWaveCurveLut(ocean.oceanCoastWaveCurve));
            for (int c = 0; c < 6; c++)
            {
                int cascadeResolution = c < oceanSpectrumResolutions.Length && oceanSpectrumResolutions[c] > 0
                    ? oceanSpectrumResolutions[c] : geometricSpectrumResolution;
                shader.SetFloat($"oceanSpectrumTile{c}", OceanSpectrumCascades.TileM(c, ocean.oceanQuality));
                shader.SetFloat($"oceanSpectrumHalfTexel{c}", 0.5f / MathF.Max(cascadeResolution, 1));
                shader.SetVector($"oceanSpectrumXform{c}", new float4(
                    setup.AxisCos[c], setup.AxisSin[c], setup.AlongScale[c], setup.WidthScale[c]));
                shader.SetFloat($"oceanSpectrumLambdaMin{c}", setup.EffectiveLambdaMinM(c));
            }
            shader.SetStructuredBuffer("worldData", SDFRenderSystem.WorldDataBuffer!);
            shader.SetTexture2D("atmosphereSkyView", atmosphereSkyViewLut!);
            shader.SetTexture2D("atmosphereSkyIrradiance", atmosphereSkyIrradianceLut!);
            // Underwater light and the Snell window read the cloud-free map; the
            // cloud-inclusive view stays for above-water reflections and the SDF sky match.
            shader.SetTexture2D("atmosphereClearSkyView", atmosphereClearSkyViewLut!);
            shader.SetTexture2D("oceanDepthBeforeTex", oceanDepthBeforeTex);
            shader.SetTexture2D("oceanMaterialBeforeTex", oceanMaterialBeforeTex!);
            shader.SetTexture2D("oceanColorBeforeTex", oceanColorBeforeTex!);
            // CTSS edge texture gba carries the captured foreground base shading for partial
            // pixels (x stays the silhouette coverage). Read live: the SDF pass has finished.
            shader.SetTexture2D("partialBase", ctssEdgeTex!);
            // The primary SDF pass wrote entityIdBuffer.x; the ocean reads it for the
            // pre-water object type so the shoreline look only applies to terrain.
            shader.SetStructuredBuffer("sdfObjects", sdfObjBuffer!);
            RWTexture2D<float4> spectrumFallback = oceanDepthBeforeTex!;
            // Displacement SRVs exist only for the geometric cascades c0..c2; c3..c5 are
        // normal-only and expose Surf only. c3..c5 fall back to the c2 surface (their
        // detail count is zero when absent, so the fallback is never read as detail).
        RWTexture2D<float4> lastGeometricSurf = oceanSpectrumSurf.Length > 2 && oceanSpectrumSurf[2] is { } s2
            ? s2 : spectrumFallback;
        for (int c = 0; c < 6; c++)
        {
            bool has = c < oceanSpectrumDisp.Length &&
                oceanSpectrumDisp[c] is not null && oceanSpectrumSurf[c] is not null;
            if (c < 3)
            {
                RWTexture2D<float4> disp = has ? oceanSpectrumDisp[c]! : spectrumFallback;
                shader.SetTexture2D($"oceanSpectrumDisp{c}", disp);
            }
            RWTexture2D<float4> surf = has ? oceanSpectrumSurf[c]! : (c >= 3 ? lastGeometricSurf : spectrumFallback);
            shader.SetTexture2D($"oceanSpectrumSurf{c}", surf);
        }
            if (terrainHeightBuffer is null)
            {
                oceanTerrainDummyHeight ??= Context.CreateBuffer(new float4[1]);
                oceanTerrainDummyChunk ??= Context.CreateBuffer(new int4[1]);
                oceanTerrainDummyMetadata ??= Context.CreateStructuredBuffer(new TerrainDTO[1]);
            }
            shader.SetBuffer("terrainHeightData", terrainHeightBuffer ?? oceanTerrainDummyHeight!);
            shader.SetBuffer("terrainChunkInfo", terrainChunkInfoBuffer ?? oceanTerrainDummyChunk!);
            shader.SetStructuredBuffer("terrainMetadata", terrainMetadataBuffer ?? oceanTerrainDummyMetadata!);
            Components.Environment? cloudEnv = GetActiveAtmosphereEnvironment();
            Components.CloudSettings? clouds = GetActiveCloudSettings();
            bool cloudShadows = cloudShadowMap is not null && cloudEnv is not null &&
                cloudEnv.skyType == Components.Environment.SkyType.Procedural && clouds is not null &&
                clouds.cloudsEnabled && clouds.cloudShadows && ocean.oceanSpectrumCloudShadow > 0f;
            shader.SetTexture2D("atmosphereCloudShadow", cloudShadowMap ?? oceanDepthBeforeTex!);
            // Reflected-hit haze (SSR polish): the ocean pass reads the same 32^3 aerial
            // perspective LUT SkyDetail applies at the water hit, so a screen-space reflection
            // can be pre-compensated to the hit's own screen uv/depth. Under the procedural-sky
            // ocean gate the LUT is built before this pass; the 1^3 dummy is a defensive fallback
            // and oceanAerialEnabled == 0 keeps the shader's identity path exact.
            bool aerialLutAvailable = atmosphereAerialPerspectiveLut is not null;
            oceanAerialDummy ??= aerialLutAvailable ? null : Context.CreateRWTexture3D<float4>(1, 1, 1);
            shader.SetTexture3D("oceanAerialPerspective",
                aerialLutAvailable ? atmosphereAerialPerspectiveLut! : oceanAerialDummy!);
            shader.SetInt("oceanAerialEnabled",
                aerialLutAvailable && environment.atmosphereAerialPerspective ? 1 : 0);
            shader.SetFloat("oceanAerialStrength", environment.atmosphereAerialStrength);
            // Unified foam history SRV. When history is off/invalid the 1x1 zero dummy is
            // bound and oceanFoamStateValid == 0 makes the surface ignore it.
            Texture2D<float> foamDummy = EnsureOceanFoamDummy();
            if (foamStateValid && OceanFoamStateCurrent is { } foamCurrent)
                shader.SetTexture2D("oceanFoamState", foamCurrent);
            else
                shader.SetTexture2D("oceanFoamState", foamDummy);
            shader.SetInt("cloudShadowEnabled", cloudShadows ? 1 : 0);
            shader.SetFloat("cloudShadowStrength", (clouds?.cloudShadowStrength ?? 0.55f) * ocean.oceanSpectrumCloudShadow);
            if (combinedSimField is not null)
                shader.SetStructuredBuffer("oceanSimField", combinedSimField);
            else
                shader.SetStructuredBuffer("oceanSimField", oceanFluidFeedbackDummyBuffer!);
            shader.SetRWTexture2D("outputTexture", renderTex!);
            shader.SetRWTexture2D("depthNormals", depthNormalsTex!);
            shader.SetRWTexture2D("materialBuffer", materialTex!);
            shader.SetRWTexture2D("reflectionTexture", reflectionTex!);
            shader.SetRWTexture2D("refractionTexture", refractionTex!);
            shader.SetRWBuffer("entityIdBuffer", objectIdBuffer!);
            shader.SetRWTexture2D("primaryPosition", primaryPositionTex!);
            // Contact proximity target: bound before the main dispatch so the descriptor table
            // is complete; ExecuteOceanProximity (SDF shader) fills it after this dispatch and
            // ExecuteShore (second ocean kernel) reads it. Valid stays 0 until the query runs.
            RWTexture2D<float4> oceanProximityTarget = EnsureOceanProximityTarget(texWidth, texHeight, true);
            shader.SetTexture2D("oceanProximity", oceanProximityTarget);
            shader.SetInt("oceanProximityValid", 0);
            shader.SetFloat("oceanFoamContactReachM", MathF.Max(ocean.oceanFoamShoreDepthM, 0.1f));
            // Unified foam source bundle: Execute writes A/B, ExecuteShore reads A/B. The unused
            // side of each pair is parked on a 1x1 dummy so the same target is never SRV and UAV
            // in one dispatch (DivisionShader rejects that).
            EnsureOceanFoamInputTargets(texWidth, texHeight);
            shader.SetInt("oceanFoamInputValid", 1);
            shader.SetRWTexture2D("oceanFoamInputWriteA", oceanFoamInputTexA!);
            shader.SetRWTexture2D("oceanFoamInputWriteB", oceanFoamInputTexB!);
            shader.SetTexture2D("oceanFoamInputReadA", oceanFoamInputReadDummy!);
            shader.SetTexture2D("oceanFoamInputReadB", oceanFoamInputReadDummy!);

            // SDF coastline wave field: the same ObjectSDF world test as the contact-foam query,
            // evaluated once per texel of the sea-level grid. It must run before the wet band and
            // the main surface pass because both evaluate the coast curve while building wave
            // heights; the field is world anchored and independent of checkerboard/jitter.
            bool coastFieldValid = false;
            if (oceanCoastFieldTarget is not null && coastFieldShader is not null && coastFieldKernel >= 0)
            {
                coastFieldShader.SetRWTexture2D("oceanCoastField", oceanCoastFieldTarget);
                coastFieldShader.SetInt("oceanCoastFieldResolution", coastFieldResolution);
                coastFieldShader.SetFloat("oceanCoastFieldDomainM", coastFieldDomainM);
                coastFieldShader.SetVector("oceanCoastFieldOrigin", coastFieldOrigin);
                coastFieldShader.SetFloat("oceanCoastReach", ocean.oceanCoastWaveReachM);
                TimedDispatch2D(timedCapture, coastFieldShader, coastFieldKernel,
                    coastFieldResolution, coastFieldResolution, GpuTimingCapture.SlotSdfOceanCoastField);
                coastFieldValid = true;
            }
            shader.SetInt("oceanCoastWaveActive", coastFieldValid ? 1 : 0);

            // Pre-water wet band: only the above-water swash strip of SDF geometry is tinted as
            // wet; submerged surfaces stay dry. Refresh the colour snapshot afterwards so the
            // water pass, refraction and SSR see the wet shoreline substrate and dry seabed.
            int wetKernel = shader.FindKernel("ExecuteWetBand");
            if (wetKernel >= 0)
            {
                TimedDispatch2D(timedCapture, shader, wetKernel, dispatchWidth, texHeight,
                    GpuTimingCapture.SlotOceanWetBand);
                renderTex!.CopyTo(oceanColorBeforeTex!);
            }

            TimedDispatch2D(timedCapture, shader, shader.FindKernel("Execute"), dispatchWidth, texHeight,
                GpuTimingCapture.SlotOceanSurface);

            // SDF contact proximity: one direct field evaluation per SDF object at each adopted
            // water hit (the same loop shape as CalculateInterObjectAO, no ray tracing). The
            // query reuses SDFShader3D's ObjectSDF/terrain/DSDF evaluators so there is no copied
            // sampler and primitive/terrain/DSDF parity is automatic. It runs after the main
            // ocean dispatch wrote primaryPosition and the ocean-surface flag, then the second
            // ocean kernel composites contact foam on water. The wet band was already applied
            // to above-water geometry by the pre-water pass.
            bool proximityValid = false;
            float contactReach = MathF.Max(ocean.oceanFoamShoreDepthM, 0.1f);
            if (ocean.oceanShoreFoam > 0f && foamCoverageGate > 0f &&
                objectRefs is { Length: > 0 } && oceanProximityTex is not null)
            {
                DivisionShader? proximityShader = GetCachedShader(typeof(SDFShader3D));
                if (proximityShader is not null)
                {
                    int proximityKernel = proximityShader.FindKernel("ExecuteOceanProximity");
                    if (proximityKernel >= 0)
                    {
                        proximityShader.SetRWTexture2D("oceanProximity", oceanProximityTex);
                        proximityShader.SetFloat("oceanProximityReach", contactReach);
                        TimedDispatch2D(timedCapture, proximityShader, proximityKernel, dispatchWidth, texHeight,
                            GpuTimingCapture.SlotSdfOceanProximity);
                        proximityValid = true;
                    }
                }
            }
            shader.SetInt("oceanProximityValid", proximityValid ? 1 : 0);
            // Swap the foam bundle to the read side for the single unified foam evaluator.
            shader.SetTexture2D("oceanFoamInputReadA", oceanFoamInputTexA!);
            shader.SetTexture2D("oceanFoamInputReadB", oceanFoamInputTexB!);
            shader.SetRWTexture2D("oceanFoamInputWriteA", oceanFoamInputWriteDummy!);
            shader.SetRWTexture2D("oceanFoamInputWriteB", oceanFoamInputWriteDummy!);
            int shoreKernel = shader.FindKernel("ExecuteShore");
            if (shoreKernel >= 0)
            {
                TimedDispatch2D(timedCapture, shader, shoreKernel, dispatchWidth, texHeight,
                    GpuTimingCapture.SlotOceanShore);
            }

            if (!oceanSeascapePassLogged)
            {
                oceanSeascapePassLogged = true;
                Debug.Info($"Renderer: ocean surface pass dispatched (dispatch={dispatchWidth}x{texHeight}, " +
                    $"target={texWidth}x{texHeight}, checkerboard={(checkerboard ? "on" : "off")}, " +
                    $"quality={ocean.oceanQuality})");
            }

            return true;
        }
    }
}
