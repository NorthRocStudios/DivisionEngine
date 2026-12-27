//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Ocean surface pass - single gate, pre-water depth snapshot, and the G-buffer handoff
// contract shared by every ocean doc. Handoff 03 fills in the surface intersection and
// sky adoption; docs 04-07 replace the placeholder shading.
//
// PASS ORDER
//   BuildAtmosphereLuts -> SDF Execute (+ CTSS/SER, reflection, refraction)
//   -> RunOceanSurface -> RunSkyDetailComposite -> RunSunShafts -> denoise
//   -> DenoiseResolve (ACES) -> TAA/post.
// The call in RenderFrame is unconditional; OceanPassEnabled is the single gate.
// With ocean off the pass allocates nothing and writes nothing. The 01 gate is:
// ocean off / no active OceanSettings; CurrentDebugMode != None; CTSS debug view;
// non-Procedural sky; orbital view; missing/inactive camera; checkerboard; null or
// wrong-size G-buffer targets.
//
// G-BUFFER HANDOFF CONTRACT (doc 01 section 4.7)
//
// Before the ocean pass (after the SDF dispatch block):
//   - renderTex.rgb = linear HDR SDF base shading, renderTex.a = 1.
//   - depthNormals.r = rayLength / (farPlane - nearPlane), NOT view-Z;
//     depthNormals.gba = world geometric normal, and a zero normal means sky.
//   - primaryPosition.xyz = hit point (primaryPosition.w is accumulated SDF steps).
//   - materialBuffer = (roughness, metallic, flags, CTSS surface fraction in .w).
//   - reflectionTex / refractionTex = SDF secondary channels (zero on sky pixels).
//
// 1. Copy before read-and-write. D3D12 forbids the same resource as SRV and UAV in
//    one dispatch. Doc 03 creates oceanDepthBeforeTex (same-size RWTexture2D<float4>)
//    and does depthNormalsTex.CopyTo(oceanDepthBeforeTex) after the SDF block and
//    before the ocean dispatch (precedent: the prevDepthNormalsTex copy in
//    RenderFrame). Later docs read that copy as pre-water depth, never the live
//    depthNormals. Doc 03 owns oceanDepthBeforeTex.
// 2. Adopt only what you own. Doc 03 adopts SKY PIXELS ONLY via the zero-normal test
//    dot(depthNormals.gba, depthNormals.gba) < 0.01 (the SkyDetail isGeometry test)
//    and only when materialBuffer.w >= 0.999 (CTSS gate). Doc 06 extends adoption
//    to depth-tested geometry pixels and snapshots oceanColorBeforeTex /
//    oceanMaterialBeforeTex first. Doc 03 leaves primaryPosition, materialBuffer,
//    reflectionTex and refractionTex untouched.
// 3. renderTex.rgb = linear HDR water radiance; leave alpha 1. SkyDetail overwrites
//    alpha with cloud transmittance T. Do not add aerial perspective, do not
//    multiply cloud T and do not read the tonemapped image or TAA history.
// 4. depthNormals = float4(waterRayLength / (farPlane - nearPlane), non-zero unit
//    world normal). Ray length, not view-Z. A zero normal makes SkyDetail treat the
//    pixel as sky and skip AP and cloud clipping.
// 5. SkyDetail then does the rest: isGeometry (non-zero normal) ->
//    ApplyAerialPerspective(source.rgb, pixel, sceneDepthM, world) -> cloud march
//    clipped at sceneDepthKm -> clouds in front -> output alpha = cloud T.
//    DenoiseResolveShader then adds (reflection + refraction) * saturate(inputColor.a)
//    and ACES tonemaps. Do not apply AP or cloud T a second time in the ocean pass.
// 6. Doc 06 geometry adoption clears what it overwrites: for fully adopted water
//    pixels set materialBuffer.z = 0 and zero reflectionTexture / refractionTexture
//    (the resolve adds those channels unconditionally; the denoiser gates on the
//    material flags). Otherwise the SDF reflection of the submerged surface shows
//    through the water.
// 7. CTSS: the default camera has enableCtss = true; silhouette pixels carry
//    materialBuffer.w < 1. Read materialBuffer.w as an SRV (never as a UAV in that
//    dispatch), skip or explicitly blend by coverage, and never silently overwrite
//    a partial pixel. Doc 03 hard-skips.
// 8. Jitter: uv = ((pixel + 0.5 + jitter) / new float2(width, height)) * 2 - 1;
//    ShaderMath.GetCameraRayDirNew(aspect, uv, world.camScreenDist, world.camForward,
//    world.camRight, world.camUp) - exactly SDFShader3D.BaseSampleUv / SampleDirection.
//    jitter is zero unless TAA is enabled and its resolve is available. Never use
//    the raw pixel centre.
// 9. Clock/env: oceanTime = worldData.time * oceanTimeScale (seconds; worldData.time
//    is session seconds, so --fixed-frame 32 at 1/60 s is 0.5333 s).
//    worldData.mainLightDir points TOWARD the sun. Wind exists only as
//    Environment.windDirection (float2, not normalised), windStrength (0..1) and
//    windFrequency; there is no TimeOfDay, sunDirection or Wind class. Never hash
//    time into a history signature.
// 10. World anchor: oceanLevel is a world-Y datum in metres (default 0; the default
//     terrain is Y -90..-45, so the shoreline scene sets about -50).
//
// Ownership: doc 03 owns oceanDepthBeforeTex; doc 06 owns oceanColorBeforeTex and
// oceanMaterialBeforeTex; doc 19 owns ocean history signature and reset. Handoff 01
// creates none of them, does not grow SDFWorldDTO, does not edit SDFShader3D and does
// not add a GpuTimingCapture slot (doc 29 owns the Ocean.* slot; timedCapture is
// already in the RunOceanSurface signature and unused here).
//
// Doc 04 signature inputs for 19's ComputeOceanHistorySignature (not implemented
// yet): oceanReflectionEnabled, oceanReflectionGain, oceanDeepColor and
// oceanSunHighlightStrength all change water radiance and must be hashed. Never
// hash time, camera, jitter, frameIndex or debug flags.
//
// Doc 05 signature inputs for 19's ComputeOceanHistorySignature (not implemented
// yet): oceanDetailStrength, oceanDetailScale and oceanDetailOctaves change water
// radiance and must be hashed. Never hash time, camera, jitter, frameIndex or debug
// flags.
//
// Doc 09 signature inputs for 19's ComputeOceanHistorySignature (not implemented
// yet): oceanSeaState, oceanWindSpeed, oceanGustStrength, oceanGustRate and
// oceanFoamCoverage. Never hash time.
//
// Doc 06 signature inputs for 19's ComputeOceanHistorySignature (not implemented
// yet): oceanShoreDepth, oceanShallowTint, oceanShallowDepthM, oceanShallowColor
// and oceanShoreFadeM. Never hash time, camera, jitter, frameIndex or debug flags.
//
// Doc 10 signature inputs for 19's ComputeOceanHistorySignature (not implemented
// yet): oceanWaterOptics, oceanWaterAbsorption, oceanWaterScattering,
// oceanWaterDeepColor and oceanWaterMaxPathM. Never hash time.
//
// Doc 12 signature inputs for 19's ComputeOceanHistorySignature (not implemented
// yet): oceanHorizonBlend, oceanHorizonBlendStartM and oceanHorizonBlendEndM.
// Never hash time.
//
// Doc 07 signature inputs for 19's ComputeOceanHistorySignature (not implemented
// yet): oceanFoam, oceanFoamThreshold, oceanFoamSoftness, oceanFoamCrestStart,
// oceanFoamCrestSpan, oceanFoamSlopeStart, oceanFoamSlopeFull, oceanFoamPatchScaleM,
// oceanFoamDetailScaleM and oceanFoamDetailStrength. Never hash time.
//
// Doc 16 signature inputs for 19's ComputeOceanHistorySignature (not implemented
// yet): oceanSunGlitterEnabled, oceanSunGlitterStrength and oceanSunGlitterClamp.
// Never hash time (GlitterSamples jitter uses frameIndex, never the signature).
//
// Doc 11 signature inputs for 19's ComputeOceanHistorySignature (not implemented
// yet): oceanSss, oceanSssCrestStartM, oceanSssCrestSpanM, oceanSssThicknessM,
// oceanSssViewPower and oceanSssGain. Never hash time.
//
using DivisionEngine.Components;
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering.Ocean;
using DivisionEngine.Systems;

namespace DivisionEngine.Rendering
{
    /// <summary>
    /// Ocean surface pass orchestration: the single gate, the pre-water depth snapshot,
    /// the dispatch and the shared G-buffer handoff contract (see the file header).
    /// </summary>
    public partial class RenderPipeline
    {
        /// <summary>Set once the handoff 01 stub dispatch has been reported.</summary>
        private bool oceanStubDispatchLogged;

        /// <summary>
        /// Per-invocation `--ocean-debug 0..7` override (08 section 4.5). 1 = linear
        /// Fresnel/foam/coverage mask (04 fills R, 07 fills G, 03's B stays), 2 = the
        /// unchanged 03 coverage/pre-depth/ocean-depth view. 04 supplied this minimal
        /// switch; 08 owns the full view set and renderer bypass.
        /// </summary>
        public static int OceanDebugView { get; set; }

        /// <summary>
        /// Per-invocation `--ocean-time <seconds>` pin (doc 08). When set, this replaces
        /// worldData.time * oceanTimeScale for the ocean clock AND the sea-state gust.
        /// Null means use the frame time. Never hashed into a history signature.
        /// </summary>
        public static float? OceanTimeOverride { get; set; }

        /// <summary>
        /// Snapshot of the pre-water depthNormals (doc 03). The surface dispatch reads
        /// this copy as an SRV and never depthNormalsTex itself, which is bound as a UAV.
        /// Allocated only while the pass runs and recreated when the frame size changes.
        /// </summary>
        private RWTexture2D<float4>? oceanDepthBeforeTex;

        /// <summary>
        /// Doc 06: snapshot of the pre-water renderTex (linear HDR base shading). Allocated
        /// full-frame; copied only while shore depth is on.
        /// </summary>
        private RWTexture2D<float4>? oceanColorBeforeTex;

        /// <summary>
        /// Doc 06: snapshot of the pre-water materialBuffer (roughness, metallic, flags,
        /// CTSS coverage). The only way the surface shader may read the material state.
        /// </summary>
        private RWTexture2D<float4>? oceanMaterialBeforeTex;

        // -----------------------------------------------------------------------------
        // Doc 20/21 FFT targets and state (allocated only while oceanFftEnabled; the off
        // path leaves every field null and never reads an FFT texture).
        // -----------------------------------------------------------------------------
        private RWTexture2D<float4>? oceanFftDisp0;
        private RWTexture2D<float4>? oceanFftDisp1;
        private RWTexture2D<float4>? oceanFftDisp2;
        private RWTexture2D<float4>? oceanFftNormal0;
        private RWTexture2D<float4>? oceanFftNormal1;
        private RWTexture2D<float4>? oceanFftNormal2;
        private RWTexture2D<float4>? oceanFftScratchA;
        private RWTexture2D<float4>? oceanFftScratchB;
        private RWTexture2D<float4>? oceanFftAuxTex;
        private int oceanFftTargetResolution;
        private int oceanFftAuxWidth;
        private int oceanFftAuxHeight;
        private bool oceanFftReady;
        private bool oceanFftFallbackLogged;
        private readonly float[] oceanFftNormScale = new float[3];
        private readonly int[] oceanFftNormSignature = [int.MinValue, int.MinValue, int.MinValue];

        // -----------------------------------------------------------------------------
        // Doc 15 world-space foam state (two RGBA32F ping-pong targets + camera-following
        // origin/signature/dt state). Allocated only when the advection gate is active.
        // -----------------------------------------------------------------------------
        private const int OceanFoamSchema = 1;
        private RWTexture2D<float4>? oceanFoamStateA;
        private RWTexture2D<float4>? oceanFoamStateB;
        private int oceanFoamStateResolution;
        private int oceanFoamFlip;
        private bool oceanFoamHasPrev;
        private bool oceanFoamHistoryValid;
        private int oceanFoamLastFrameIndex = int.MinValue;
        private float oceanFoamLastWorldTime = float.NaN;
        private int oceanFoamSignature;
        private bool oceanFoamSignatureSet;
        private float oceanFoamOriginX;
        private float oceanFoamOriginZ;
        private float oceanFoamPrevOriginX;
        private float oceanFoamPrevOriginZ;
        private float3 oceanFoamPrevCamPos;
        private float3 oceanFoamPrevCamForward;

        // -----------------------------------------------------------------------------
        // Doc 19 pre-AP water temporal history. Four ping-pong history/meta targets plus
        // one current-frame radiance/coverage target; allocated only while temporal is on.
        // -----------------------------------------------------------------------------
        private const int OceanHistorySchema = 2;
        private RWTexture2D<float4>? oceanCurrentTex;
        private RWTexture2D<float4>? oceanHistoryA;
        private RWTexture2D<float4>? oceanHistoryB;
        private RWTexture2D<float4>? oceanHistoryMetaA;
        private RWTexture2D<float4>? oceanHistoryMetaB;
        private int oceanTemporalWidth;
        private int oceanTemporalHeight;
        private int oceanHistoryFlip;
        private bool oceanHistoryReady;
        private bool oceanHistorySignatureSet;
        private bool oceanHasPreviousCamera;
        private int oceanHistorySignature;
        private int oceanLastFrameIndex = int.MinValue;
        private CameraFrame oceanPreviousCamera;

        /// <summary>Result of the standalone doc-20 FFT readback/timing command.</summary>
        public sealed class OceanFftTestResult
        {
            public int resolution;
            public float4[] displacement = [];
            public float4[] normal = [];
            public double meanMs;
            public double medianMs;
            public double minMs;
            public double maxMs;
            public double batchMeanMs;
            public int timingRepeats;
            public float normalizationScale;
            public float targetRms;
        }

        /// <summary>The enabled OceanSettings whose values the active world renders with.</summary>
        private Components.OceanSettings? GetActiveOceanSettings()
        {
            World? world = RenderActiveWorld ?? boundWorld;
            if (world == null) return null;
            foreach ((uint id, Components.OceanSettings ocean) in world.QueryData<Components.OceanSettings>())
                if (world.IsEntityEnabled(id)) return ocean;
            return null;
        }

        /// <summary>
        /// The single gate for the ocean surface pass. Returns false when ocean is off,
        /// a debug view owns the frame, the frame is a CTSS debug view, the sky is not
        /// Procedural, the view is orbital, the camera is missing/inactive, or the
        /// G-buffer targets are not allocated. (Phase-0 repair: the ocean no longer
        /// gates on or follows checkerboard rendering.)
        /// </summary>
        private bool OceanPassEnabled(SDFWorldDTO worldData)
        {
            Components.OceanSettings? ocean = GetActiveOceanSettings();
            if (ocean is null || !ocean.oceanEnabled) return false;
            if (CurrentDebugMode != DebugMode.None) return false;

            // The frame's ray camera is whichever Camera is active (SDFRenderSystem reads
            // cameraOrigin from it). In the editor's editing view that is the dedicated
            // EditorCamera and the scene Camera's isActive is off (EditorCameraSystem), so
            // requiring the first post-process camera to be active blocked the editing view.
            // Check for any enabled active camera instead; CTSS settings still come from
            // the first post-process camera, the same one the SDF pass uses for enableCtss.
            if (!HasActiveCamera()) return false;
            (Camera? camera, _, _) = FindPostProcessCamera();

            // Same condition as ctssDebugViewForComposite in RenderFrame, which is
            // declared after the call site; recompute it here because the gate runs first.
            if (camera is not null && camera.enableCtss &&
                (camera.debugCTSS == Camera.AntiAliasingDebugMode.CtssSamples ||
                 camera.debugCTSS == Camera.AntiAliasingDebugMode.CtssCoverage))
                return false;

            if (worldData.skyType != (int)Components.Environment.SkyType.Procedural) return false;
            if (IsOrbitalView(worldData)) return false;
            // Doc 04: the reflective sky sample needs the cloud-inclusive sky-view LUT.
            // It is rebuilt by BuildAtmosphereLuts before this pass; while it is null we
            // skip the pass rather than sampling a null SRV.
            if (renderTex is null || depthNormalsTex is null || materialTex is null ||
                atmosphereSkyViewLut is null) return false;
            if (materialTex.Width != renderTex.Width || materialTex.Height != renderTex.Height) return false;
            return true;
        }

        /// <summary>
        /// Phase 1A checkerboard fix: true when the ocean surface pass is eligible this frame.
        /// Mirrors the static gates of OceanPassEnabled (debug mode, active OceanSettings,
        /// active camera, Procedural sky, non-orbital) without the resource checks that only
        /// hold after the targets exist. While true the frame's SDF G-buffer must be rendered
        /// full width: the ocean reads same-frame per-pixel depth/material/colour snapshots,
        /// and a checkerboard frame leaves half the columns with the previous camera's data.
        /// </summary>
        private bool OceanSurfaceNeedsFullWidth(SDFWorldDTO worldData)
        {
            if (CurrentDebugMode != DebugMode.None) return false;
            Components.OceanSettings? ocean = GetActiveOceanSettings();
            if (ocean is null || !ocean.oceanEnabled) return false;
            if (!HasActiveCamera()) return false;
            if (worldData.skyType != (int)Components.Environment.SkyType.Procedural) return false;
            if (IsOrbitalView(worldData)) return false;
            return true;
        }

        /// <summary>True when the active world has at least one enabled, active Camera.</summary>
        private bool HasActiveCamera()
        {
            World? world = RenderActiveWorld ?? boundWorld;
            if (world == null) return false;
            foreach ((uint id, Camera camera) in world.QueryData<Camera>())
                if (world.IsEntityEnabled(id) && camera.isActive) return true;
            return false;
        }

        // =============================================================================
        // Doc 20/21: FFT spectrum targets, normalisation cache and generator dispatch.
        // =============================================================================

        private static int OceanFftResolutionValue(int resolution)
        {
            if (resolution < 192) return 128;
            if (resolution < 384) return 256;
            return 512;
        }

        private static OceanGenera.OceanFftCascade OceanFftConfiguredCascade(Components.OceanSettings ocean, int index)
        {
            OceanGenera.OceanFftCascade c = OceanGenera.OceanFftCascadeDefaults(index);
            c.tile *= ocean.oceanFftBandScale;
            c.lambdaMin *= ocean.oceanFftBandScale;
            c.lambdaMax *= ocean.oceanFftBandScale;
            c.fadeStart *= ocean.oceanFftLodBias;
            c.fadeEnd *= ocean.oceanFftLodBias;
            c.amplitudeRms *= ocean.oceanFftAmplitude;
            c.choppiness *= ocean.oceanFftChoppiness / 0.8f;
            return c;
        }

        private void DisposeOceanFftTargets()
        {
            oceanFftDisp0?.Dispose(); oceanFftDisp0 = null;
            oceanFftDisp1?.Dispose(); oceanFftDisp1 = null;
            oceanFftDisp2?.Dispose(); oceanFftDisp2 = null;
            oceanFftNormal0?.Dispose(); oceanFftNormal0 = null;
            oceanFftNormal1?.Dispose(); oceanFftNormal1 = null;
            oceanFftNormal2?.Dispose(); oceanFftNormal2 = null;
            oceanFftScratchA?.Dispose(); oceanFftScratchA = null;
            oceanFftScratchB?.Dispose(); oceanFftScratchB = null;
            oceanFftAuxTex?.Dispose(); oceanFftAuxTex = null;
            oceanFftTargetResolution = 0;
            oceanFftAuxWidth = 0;
            oceanFftAuxHeight = 0;
            oceanFftReady = false;
            for (int i = 0; i < oceanFftNormSignature.Length; i++) oceanFftNormSignature[i] = int.MinValue;
        }

        /// <summary>
        /// Ensures the three-band FFT textures plus ping-pong scratch and screen-res aux.
        /// Called only while oceanFftEnabled; the off path never allocates any of them.
        /// </summary>
        private bool EnsureOceanFftTargets(int resolution, int width, int height)
        {
            if (Context is null) return false;
            if (oceanFftDisp0 is null || oceanFftDisp1 is null || oceanFftDisp2 is null ||
                oceanFftNormal0 is null || oceanFftNormal1 is null || oceanFftNormal2 is null ||
                oceanFftScratchA is null || oceanFftScratchB is null ||
                oceanFftTargetResolution != resolution ||
                oceanFftAuxTex is null || oceanFftAuxWidth != width || oceanFftAuxHeight != height)
            {
                DisposeOceanFftTargets();
                oceanFftDisp0 = Context.CreateRWTexture2D<float4>(resolution, resolution);
                oceanFftDisp1 = Context.CreateRWTexture2D<float4>(resolution, resolution);
                oceanFftDisp2 = Context.CreateRWTexture2D<float4>(resolution, resolution);
                oceanFftNormal0 = Context.CreateRWTexture2D<float4>(resolution, resolution);
                oceanFftNormal1 = Context.CreateRWTexture2D<float4>(resolution, resolution);
                oceanFftNormal2 = Context.CreateRWTexture2D<float4>(resolution, resolution);
                oceanFftScratchA = Context.CreateRWTexture2D<float4>(resolution, resolution);
                oceanFftScratchB = Context.CreateRWTexture2D<float4>(resolution, resolution);
                oceanFftAuxTex = Context.CreateRWTexture2D<float4>(width, height);
                oceanFftTargetResolution = resolution;
                oceanFftAuxWidth = width;
                oceanFftAuxHeight = height;
                oceanFftReady = false;
            }
            return oceanFftDisp0 is not null && oceanFftNormal0 is not null && oceanFftAuxTex is not null;
        }

        private float OceanFftNormalisation(int band, Components.OceanSettings ocean,
            OceanGenera.OceanFftCascade c, float2 windDir)
        {
            int resolution = OceanFftResolutionValue(ocean.oceanFftResolution);
            float targetRms = c.amplitudeRms * ocean.oceanWaveScale;
            int signature = HashCode.Combine(resolution, c.tile, c.lambdaMin, c.lambdaMax,
                ocean.oceanFftWindSpeed, windDir.x, windDir.y, targetRms);
            if (oceanFftNormSignature[band] != signature)
            {
                oceanFftNormScale[band] = OceanGenera.OceanFftNormalizationScale(resolution, c.tile,
                    c.lambdaMin, c.lambdaMax, ocean.oceanFftWindSpeed, windDir, targetRms);
                oceanFftNormSignature[band] = signature;
            }
            return oceanFftNormScale[band];
        }

        /// <summary>
        /// Runs the one shared 8-field (4 complex IFFT) band generator. The surface path
        /// and `--cli ocean-fft` both call this method; no FFT math is duplicated in the CLI.
        /// </summary>
        private void RunOceanFftBand(Components.OceanSettings ocean, OceanGenera.OceanFftCascade c,
            float normScale, float2 windDir, float oceanTime, int resolution, int spikeMode,
            RWTexture2D<float4> dispTarget, RWTexture2D<float4> normalTarget)
        {
            DivisionShader shader = GetShader(typeof(OceanSpectrumShader));
            shader.SetInt("oceanFftResolution", resolution);
            shader.SetInt("oceanSeed", ocean.oceanSeed);
            shader.SetInt("oceanFftSpikeMode", spikeMode);
            shader.SetFloat("oceanFftTime", oceanTime);
            shader.SetFloat("oceanFftWindSpeed", ocean.oceanFftWindSpeed);
            shader.SetVector("oceanFftWindDir", windDir);
            shader.SetFloat("oceanFftLambdaMin", c.lambdaMin);
            shader.SetFloat("oceanFftLambdaMax", c.lambdaMax);
            shader.SetFloat("oceanFftTileSize", c.tile);
            shader.SetFloat("oceanFftChoppiness", c.choppiness);
            shader.SetFloat("oceanFftNormScale", normScale);
            shader.SetRWTexture2D("oceanFftScratchA", oceanFftScratchA!);
            shader.SetRWTexture2D("oceanFftScratchB", oceanFftScratchB!);
            shader.SetRWTexture2D("oceanFftDisp0", dispTarget);
            shader.SetRWTexture2D("oceanFftNormal0", normalTarget);
            int build = shader.FindKernel("BuildSpectrum");
            int rows = shader.FindKernel("FftRows");
            int cols = shader.FindKernel("FftColumns");
            int finish = shader.FindKernel("Finalize");
            for (int pair = 0; pair < 4; pair++)
            {
                shader.SetInt("oceanFftPair", pair);
                shader.Dispatch2D(build, resolution, resolution);
                // The line kernels need exactly N groups (one per line), not N x N: dispatch
                // N groups along X without the 3/4 early-return groups of Dispatch2D(N,N).
                shader.Dispatch(rows, (uint)resolution, 1u, 1u);
                shader.Dispatch(cols, (uint)resolution, 1u, 1u);
                shader.Dispatch2D(finish, resolution, resolution);
            }
        }

        /// <summary>
        /// Generates the three FFT cascades for the current frame. Off -> does nothing.
        /// On failure it logs once and returns false so the analytic path remains complete.
        /// </summary>
        private bool RunOceanSpectrum(Components.OceanSettings ocean, float oceanTime,
            float2 windDir, int texWidth, int texHeight)
        {
            if (!ocean.oceanFftEnabled) return false;
            int resolution = OceanFftResolutionValue(ocean.oceanFftResolution);
            if (!EnsureOceanFftTargets(resolution, texWidth, texHeight)) return false;
            try
            {
                for (int band = 0; band < 3; band++)
                {
                    OceanGenera.OceanFftCascade c = OceanFftConfiguredCascade(ocean, band);
                    float norm = OceanFftNormalisation(band, ocean, c, windDir);
                    RWTexture2D<float4> d = band == 0 ? oceanFftDisp0! : band == 1 ? oceanFftDisp1! : oceanFftDisp2!;
                    RWTexture2D<float4> n = band == 0 ? oceanFftNormal0! : band == 1 ? oceanFftNormal1! : oceanFftNormal2!;
                    RunOceanFftBand(ocean, c, norm, windDir, oceanTime + c.phase, resolution, 0, d, n);
                }
                oceanFftReady = true;
                return true;
            }
            catch (Exception ex)
            {
                oceanFftReady = false;
                if (!oceanFftFallbackLogged)
                {
                    oceanFftFallbackLogged = true;
                    Debug.Error("Renderer: ocean FFT generation failed; falling back to the analytic field", ex);
                }
                return false;
            }
        }

        /// <summary>
        /// Standalone doc-20 `--cli ocean-fft` backend: runs the same band generator and
        /// readback path as the surface, with warmups and per-iteration timing. Tallies
        /// use the first band's 256^2 single-band configuration (5-40 m target band).
        /// </summary>
        public OceanFftTestResult RunOceanFftTestStandalone(Components.OceanSettings ocean, float oceanTime,
            float windDirDeg, int timingRepeats, int spikeMode)
        {
            EnsureContext();
            int resolution = OceanFftResolutionValue(ocean.oceanFftResolution);
            if (!EnsureOceanFftTargets(resolution, 1, 1))
                throw new InvalidOperationException("Could not allocate the FFT test targets.");
            OceanGenera.OceanFftCascade c = OceanGenera.OceanFftCascadeDefaults(1);
            c.tile = ocean.oceanFftTileSize;
            c.lambdaMin = 5f;
            c.lambdaMax = 40f;
            c.amplitudeRms = 0.20f * ocean.oceanFftAmplitude;
            c.choppiness = ocean.oceanFftChoppiness;
            c.fadeStart = 120f;
            c.fadeEnd = 1200f;
            float2 windDir = OceanGenera.WindDirFromDegrees(windDirDeg);
            float targetRms = c.amplitudeRms * ocean.oceanWaveScale;
            float norm = OceanGenera.OceanFftNormalizationScale(resolution, c.tile, c.lambdaMin,
                c.lambdaMax, ocean.oceanFftWindSpeed, windDir, targetRms);
            for (int i = 0; i < 3; i++)
            {
                RunOceanFftBand(ocean, c, norm, windDir, oceanTime, resolution, spikeMode,
                    oceanFftDisp0!, oceanFftNormal0!);
                Context!.WaitForIdle();
            }
            int repeats = Math.Max(1, timingRepeats);
            double[] samples = new double[repeats];
            System.Diagnostics.Stopwatch sw = new();
            for (int i = 0; i < repeats; i++)
            {
                sw.Restart();
                RunOceanFftBand(ocean, c, norm, windDir, oceanTime, resolution, spikeMode,
                    oceanFftDisp0!, oceanFftNormal0!);
                Context!.WaitForIdle();
                sw.Stop();
                samples[i] = sw.Elapsed.TotalMilliseconds;
            }
            Array.Sort(samples);
            double sum = 0;
            for (int i = 0; i < samples.Length; i++) sum += samples[i];
            // Also measure the amortised per-band cost for back-to-back dispatches (the
            // shape a frame actually submits; the sync-per-iteration samples above include
            // a WaitForIdle round-trip in every sample).
            sw.Restart();
            for (int i = 0; i < repeats; i++)
                RunOceanFftBand(ocean, c, norm, windDir, oceanTime, resolution, spikeMode,
                    oceanFftDisp0!, oceanFftNormal0!);
            Context!.WaitForIdle();
            sw.Stop();
            double batchMeanMs = sw.Elapsed.TotalMilliseconds / repeats;
            OceanFftTestResult result = new OceanFftTestResult
            {
                resolution = resolution,
                displacement = oceanFftDisp0!.GetData(),
                normal = oceanFftNormal0!.GetData(),
                meanMs = sum / samples.Length,
                medianMs = samples[samples.Length / 2],
                minMs = samples[0],
                maxMs = samples[samples.Length - 1],
                batchMeanMs = batchMeanMs,
                timingRepeats = repeats,
                normalizationScale = norm,
                targetRms = targetRms,
            };
            oceanFftReady = true;
            return result;
        }

        // =============================================================================
        // Doc 15: world-space foam advection state (camera-following, no torus).
        // =============================================================================

        private static bool OceanFoamAdvectionWanted(Components.OceanSettings ocean)
        {
            return ocean.oceanFoamAdvectEnabled && ocean.oceanFoam > 0f && ocean.oceanShoreDepth &&
                ocean.oceanQuality != Components.OceanSettings.OceanQuality.Low;
        }

        private static int OceanFoamResolutionFor(Components.OceanSettings.OceanQuality quality)
        {
            return quality == Components.OceanSettings.OceanQuality.High ? 1024 : 512;
        }

        private void ReleaseOceanFoamState()
        {
            oceanFoamStateA?.Dispose(); oceanFoamStateA = null;
            oceanFoamStateB?.Dispose(); oceanFoamStateB = null;
            oceanFoamStateResolution = 0;
            oceanFoamFlip = 0;
            oceanFoamHasPrev = false;
            oceanFoamHistoryValid = false;
            oceanFoamLastFrameIndex = int.MinValue;
            oceanFoamLastWorldTime = float.NaN;
            oceanFoamSignature = 0;
            oceanFoamSignatureSet = false;
            oceanFoamOriginX = 0f;
            oceanFoamOriginZ = 0f;
            oceanFoamPrevOriginX = 0f;
            oceanFoamPrevOriginZ = 0f;
            oceanFoamPrevCamPos = new float3(0f);
            oceanFoamPrevCamForward = new float3(0f, 0f, 1f);
        }

        private bool EnsureOceanFoamState(int resolution)
        {
            if (Context is null) return false;
            if (oceanFoamStateA is null || oceanFoamStateB is null || oceanFoamStateResolution != resolution)
            {
                ReleaseOceanFoamState();
                oceanFoamStateA = Context.CreateRWTexture2D<float4>(resolution, resolution);
                oceanFoamStateB = Context.CreateRWTexture2D<float4>(resolution, resolution);
                oceanFoamStateResolution = resolution;
            }
            return oceanFoamStateA is not null && oceanFoamStateB is not null;
        }

        /// <summary>
        /// Doc 15 state signature. Deliberately hashes the sea-state CONFIG inputs rather
        /// than the per-frame derived Gust/U10/chop values: those vary with time and hashing
        /// them would reset the foam every frame (the doc list naming seaStateGust cannot be
        /// literal without breaking persistence). Never hashes time/camera/jitter/frame.
        /// </summary>
        private static int ComputeOceanFoamSignature(SDFWorldDTO w, Components.OceanSettings o)
        {
            HashCode h = new();
            h.Add(OceanFoamSchema);
            h.Add(w.windDirection.x); h.Add(w.windDirection.y); h.Add(w.windStrength);
            h.Add(o.oceanSeed); h.Add(o.oceanTimeScale); h.Add(o.oceanWaveScale); h.Add(o.oceanLevel);
            h.Add((int)o.oceanQuality); h.Add((int)o.oceanSeaState); h.Add(o.oceanWindSpeed);
            h.Add(o.oceanGustStrength); h.Add(o.oceanGustRate); h.Add(o.oceanFoamCoverage);
            h.Add(o.oceanWindDirectionDeg); h.Add(o.oceanWindSpreadDeg); h.Add(o.oceanChop);
            h.Add(o.oceanWaveCount); h.Add(o.oceanWaveMinWavelength); h.Add(o.oceanWaveMaxWavelength);
            h.Add(o.oceanWaveHeight); h.Add(o.oceanShoreDepth);
            h.Add(o.oceanFoamAdvectEnabled); h.Add(o.oceanFoamDecaySeconds); h.Add(o.oceanFoamDiffusion);
            h.Add(o.oceanFoamWindDrift); h.Add(o.oceanFoamOrbital); h.Add(o.oceanFoamDomainM);
            h.Add(o.oceanFoamInject);
            h.Add(o.oceanFoam); h.Add(o.oceanFoamThreshold); h.Add(o.oceanFoamSoftness);
            h.Add(o.oceanFoamCrestStart); h.Add(o.oceanFoamCrestSpan); h.Add(o.oceanFoamSlopeStart);
            h.Add(o.oceanFoamSlopeFull); h.Add(o.oceanFoamPatchScaleM); h.Add(o.oceanFoamDetailScaleM);
            h.Add(o.oceanFoamDetailStrength);
            h.Add(o.oceanFftEnabled); h.Add(o.oceanFftResolution); h.Add(o.oceanFftWindSpeed);
            h.Add(o.oceanFftChoppiness); h.Add(o.oceanFftAmplitude); h.Add(o.oceanFftTileSize);
            h.Add(o.oceanFftLodBias); h.Add(o.oceanFftBandScale); h.Add(o.oceanFftFoamStrength);
            return h.ToHashCode();
        }

        /// <summary>
        /// Advances the foam state for this frame: signature/continuity/reset checks, then
        /// one or up to four sub-0.05 s semi-Lagrangian steps via OceanFoamShader. Returns
        /// true when a state target was written and can be sampled by the surface pass.
        /// </summary>
        private bool PrepareOceanFoamState(SDFWorldDTO worldData, Components.OceanSettings ocean,
            OceanSeaState seaState, float oceanTime, int frameIndex)
        {
            if (!OceanFoamAdvectionWanted(ocean))
            {
                // Keep any previously allocated state texture alive: shader bindings persist
                // across dispatches and a disposed bound resource would fail the next pass.
                // Just invalidate history so re-enabling starts from injection.
                oceanFoamHasPrev = false;
                oceanFoamHistoryValid = false;
                oceanFoamLastFrameIndex = int.MinValue;
                oceanFoamLastWorldTime = float.NaN;
                oceanFoamSignatureSet = false;
                oceanFoamFlip = 0;
                return false;
            }
            int resolution = OceanFoamResolutionFor(ocean.oceanQuality);
            if (!EnsureOceanFoamState(resolution)) return false;

            float originX = worldData.cameraOrigin.x - 0.5f * ocean.oceanFoamDomainM;
            float originZ = worldData.cameraOrigin.z - 0.5f * ocean.oceanFoamDomainM;
            int signature = ComputeOceanFoamSignature(worldData, ocean);
            float rawDt = oceanFoamHasPrev
                ? (worldData.time - oceanFoamLastWorldTime) * ocean.oceanTimeScale : 0f;
            bool consecutive = oceanFoamHasPrev && oceanFoamLastFrameIndex != int.MinValue &&
                frameIndex == oceanFoamLastFrameIndex + 1;
            bool cameraJump = oceanFoamHasPrev &&
                (math.length(worldData.cameraOrigin - oceanFoamPrevCamPos) > 0.25f * ocean.oceanFoamDomainM ||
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

            DivisionShader shader = GetShader(typeof(OceanFoamShader));
            shader.SetInt("oceanFoamResolution", resolution);
            shader.SetInt("oceanSeed", ocean.oceanSeed);
            shader.SetFloat("oceanFoamDomainM", ocean.oceanFoamDomainM);
            shader.SetFloat("oceanFoamOriginX", originX);
            shader.SetFloat("oceanFoamOriginZ", originZ);
            shader.SetFloat("oceanFoamTime", oceanTime);
            shader.SetFloat("oceanFoamDecaySeconds", ocean.oceanFoamDecaySeconds);
            shader.SetFloat("oceanFoamDiffusion", ocean.oceanFoamDiffusion);
            shader.SetFloat("oceanFoamWindDrift", ocean.oceanFoamWindDrift);
            shader.SetFloat("oceanFoamOrbital", ocean.oceanFoamOrbital);
            shader.SetFloat("oceanFoamInject", ocean.oceanFoamInject);
            shader.SetFloat("seaStateU10", seaState.U10);
            shader.SetFloat("seaStateSpreadDeg", seaState.Spread * 90f);
            shader.SetFloat("seaStateChop", seaState.Chop);
            shader.SetFloat("seaStateAmplitudeScale", seaState.AmplitudeScale);
            shader.SetFloat("seaStateWindDirDeg", seaState.WindDirDeg);
            shader.SetVector("seaStateWindDir", seaState.WindDir);
            shader.SetFloat("seaStateFoamCoverage", seaState.FoamCoverage);
            shader.SetFloat("oceanWaveScale", ocean.oceanWaveScale);
            shader.SetFloat("oceanWaveHeight", ocean.oceanWaveHeight);
            shader.SetFloat("oceanWaveMinWavelength", ocean.oceanWaveMinWavelength);
            shader.SetFloat("oceanWaveMaxWavelength", ocean.oceanWaveMaxWavelength);
            shader.SetInt("oceanWaveCount", ocean.oceanWaveCount);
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
            shader.SetFloat("oceanFoamHsM", Math.Max(ocean.oceanWaveHeight * ocean.oceanWaveScale
                * seaState.AmplitudeScale, 0.05f));
            int kernel = shader.FindKernel("Execute");

            for (int step = 0; step < steps; step++)
            {
                RWTexture2D<float4> readState = oceanFoamFlip != 0 ? oceanFoamStateB! : oceanFoamStateA!;
                RWTexture2D<float4> writeState = oceanFoamFlip != 0 ? oceanFoamStateA! : oceanFoamStateB!;
                bool resetStep = reset && step == 0;
                shader.SetInt("oceanFoamReset", resetStep ? 1 : 0);
                shader.SetFloat("oceanFoamDt", stepDt);
                if (step == 0)
                {
                    shader.SetFloat("oceanFoamPrevOriginX", oceanFoamHasPrev ? oceanFoamPrevOriginX : originX);
                    shader.SetFloat("oceanFoamPrevOriginZ", oceanFoamHasPrev ? oceanFoamPrevOriginZ : originZ);
                }
                else
                {
                    shader.SetFloat("oceanFoamPrevOriginX", originX);
                    shader.SetFloat("oceanFoamPrevOriginZ", originZ);
                }
                shader.SetTexture2D("oceanFoamStatePrev", readState);
                shader.SetRWTexture2D("oceanFoamStateNext", writeState);
                shader.Dispatch2D(kernel, resolution, resolution);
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

        // =============================================================================
        // Doc 19: pre-AP water temporal history state, signature and reset.
        // =============================================================================

        /// <summary>Drops all temporal validity state but keeps the allocated textures.</summary>
        private void ResetOceanHistoryState()
        {
            oceanHistoryReady = false;
            oceanHistorySignatureSet = false;
            oceanHasPreviousCamera = false;
            oceanHistorySignature = 0;
            oceanLastFrameIndex = int.MinValue;
            oceanHistoryFlip = 0;
            oceanPreviousCamera = default;
        }

        private void ReleaseOceanTemporalTargets()
        {
            oceanCurrentTex?.Dispose(); oceanCurrentTex = null;
            oceanHistoryA?.Dispose(); oceanHistoryA = null;
            oceanHistoryB?.Dispose(); oceanHistoryB = null;
            oceanHistoryMetaA?.Dispose(); oceanHistoryMetaA = null;
            oceanHistoryMetaB?.Dispose(); oceanHistoryMetaB = null;
            oceanTemporalWidth = 0;
            oceanTemporalHeight = 0;
            ResetOceanHistoryState();
        }

        private bool EnsureOceanTemporalTargets(int width, int height)
        {
            if (Context is null) return false;
            if (oceanCurrentTex is null || oceanHistoryA is null || oceanHistoryB is null ||
                oceanHistoryMetaA is null || oceanHistoryMetaB is null ||
                oceanTemporalWidth != width || oceanTemporalHeight != height)
            {
                ReleaseOceanTemporalTargets();
                oceanCurrentTex = Context.CreateRWTexture2D<float4>(width, height);
                oceanHistoryA = Context.CreateRWTexture2D<float4>(width, height);
                oceanHistoryB = Context.CreateRWTexture2D<float4>(width, height);
                oceanHistoryMetaA = Context.CreateRWTexture2D<float4>(width, height);
                oceanHistoryMetaB = Context.CreateRWTexture2D<float4>(width, height);
                oceanTemporalWidth = width;
                oceanTemporalHeight = height;
            }
            return oceanCurrentTex is not null && oceanHistoryA is not null && oceanHistoryB is not null &&
                oceanHistoryMetaA is not null && oceanHistoryMetaB is not null;
        }

        /// <summary>
        /// Doc 19 signature: every radiance-affecting OceanSettings field from the 01-16
        /// comment list plus the Phase 2 FFT / foam-advect / temporal fields, and the
        /// sky/sun/wind world inputs. Never time, camera, jitter, frame index or debug flags.
        /// </summary>
        private int ComputeOceanHistorySignature(SDFWorldDTO w, Components.OceanSettings o)
        {
            HashCode h = new();
            h.Add(OceanHistorySchema);
            // 01 master block.
            h.Add((int)o.oceanQuality); h.Add(o.oceanLevel); h.Add(o.oceanSeed);
            h.Add(o.oceanTimeScale); h.Add(o.oceanWaveScale);
            // 02 wave block.
            h.Add(o.oceanWaveCount); h.Add(o.oceanWaveMinWavelength); h.Add(o.oceanWaveMaxWavelength);
            h.Add(o.oceanWaveHeight); h.Add(o.oceanWindDirectionDeg); h.Add(o.oceanWindSpreadDeg);
            h.Add(o.oceanChop);
            // 04 reflection block.
            h.Add(o.oceanReflectionEnabled); h.Add(o.oceanReflectionGain);
            h.Add(o.oceanDeepColor.x); h.Add(o.oceanDeepColor.y); h.Add(o.oceanDeepColor.z);
            h.Add(o.oceanSunHighlightStrength);
            // 05 detail block.
            h.Add(o.oceanDetailStrength); h.Add(o.oceanDetailScale); h.Add(o.oceanDetailOctaves);
            // 09 sea-state config block.
            h.Add((int)o.oceanSeaState); h.Add(o.oceanWindSpeed); h.Add(o.oceanGustStrength);
            h.Add(o.oceanGustRate); h.Add(o.oceanFoamCoverage);
            // 06 shoreline block.
            h.Add(o.oceanShoreDepth); h.Add(o.oceanShallowTint); h.Add(o.oceanShallowDepthM);
            h.Add(o.oceanShallowColor.x); h.Add(o.oceanShallowColor.y); h.Add(o.oceanShallowColor.z);
            h.Add(o.oceanShoreFadeM);
            // 10 water optics block.
            h.Add(o.oceanWaterOptics); h.Add(o.oceanWaterAbsorption.x); h.Add(o.oceanWaterAbsorption.y);
            h.Add(o.oceanWaterAbsorption.z); h.Add(o.oceanWaterScattering.x); h.Add(o.oceanWaterScattering.y);
            h.Add(o.oceanWaterScattering.z); h.Add(o.oceanWaterDeepColor.x); h.Add(o.oceanWaterDeepColor.y);
            h.Add(o.oceanWaterDeepColor.z); h.Add(o.oceanWaterMaxPathM);
            // 12 horizon block.
            h.Add(o.oceanHorizonBlend); h.Add(o.oceanHorizonBlendStartM); h.Add(o.oceanHorizonBlendEndM);
            // 07 foam block.
            h.Add(o.oceanFoam); h.Add(o.oceanFoamThreshold); h.Add(o.oceanFoamSoftness);
            h.Add(o.oceanFoamCrestStart); h.Add(o.oceanFoamCrestSpan); h.Add(o.oceanFoamSlopeStart);
            h.Add(o.oceanFoamSlopeFull); h.Add(o.oceanFoamPatchScaleM); h.Add(o.oceanFoamDetailScaleM);
            h.Add(o.oceanFoamDetailStrength);
            // 16 sun-glitter block.
            h.Add(o.oceanSunGlitterEnabled); h.Add(o.oceanSunGlitterStrength); h.Add(o.oceanSunGlitterClamp);
            // 11 SSS block.
            h.Add(o.oceanSss); h.Add(o.oceanSssCrestStartM); h.Add(o.oceanSssCrestSpanM);
            h.Add(o.oceanSssThicknessM); h.Add(o.oceanSssViewPower); h.Add(o.oceanSssGain);
            // 20/21 FFT config.
            h.Add(o.oceanFftEnabled); h.Add(o.oceanFftResolution); h.Add(o.oceanFftWindSpeed);
            h.Add(o.oceanFftChoppiness); h.Add(o.oceanFftAmplitude); h.Add(o.oceanFftTileSize);
            h.Add(o.oceanFftLodBias); h.Add(o.oceanFftBandScale); h.Add(o.oceanFftFoamStrength);
            // 15 foam advection block.
            h.Add(o.oceanFoamAdvectEnabled); h.Add(o.oceanFoamDecaySeconds); h.Add(o.oceanFoamDiffusion);
            h.Add(o.oceanFoamWindDrift); h.Add(o.oceanFoamOrbital); h.Add(o.oceanFoamDomainM);
            h.Add(o.oceanFoamInject);
            // 19 temporal strength (debug excluded).
            h.Add(o.oceanTemporalStrength);
            // Restored rebuild inputs: the Airy residual changes radiance, and the doc-16
            // wind-roughness gain widens the GGX highlight when Cox-Munk is off.
            h.Add(o.oceanSimEnabled); h.Add(o.oceanSimDomainM);
            h.Add(o.oceanSimDepthM); h.Add(o.oceanSimAmplitudeM);
            h.Add(o.oceanWindRoughness);
            // World sky/sun/wind inputs used by the reflection and shading paths.
            h.Add(w.skyType);
            h.Add(w.mainLightDir.x); h.Add(w.mainLightDir.y); h.Add(w.mainLightDir.z);
            h.Add(w.sunColor.x); h.Add(w.sunColor.y); h.Add(w.sunColor.z);
            h.Add(w.sunIntensity); h.Add(w.atmosphereExposure); h.Add(w.sunDiscSize); h.Add(w.sunFalloff);
            h.Add(w.atmosphereDensity); h.Add(w.windDirection.x); h.Add(w.windDirection.y);
            h.Add(w.windStrength); h.Add(w.planetRadius); h.Add(w.atmosphereHeight);
            Components.Environment? env = GetActiveAtmosphereEnvironment();
            if (env is not null)
            {
                h.Add(env.atmosphereAerosol); h.Add(env.atmosphereOzone); h.Add(env.atmosphereMultiScatter);
                h.Add(env.atmosphereGroundAlbedo); h.Add(env.atmosphereAerialPerspective);
                h.Add(env.atmosphereAerialStrength);
            }
            return h.ToHashCode();
        }

        /// <summary>
        /// Runs the ocean surface pass: gate, pre-water depth snapshot, the full uniform
        /// block and SRV/UAV bindings, then dispatches OceanSurfaceShader at full width.
        /// Phase-0 repair: the ocean no longer follows the SDF pass's checkerboard
        /// half-width dispatch (editor TAA is off, so missing columns were never rebuilt).
        /// Gated-off frames return before any allocation or copy.
        /// </summary>
        /// <param name="timedCapture">Reserved for doc 29's Ocean.* GPU timing slot.</param>
        private bool RunOceanSurface(SDFWorldDTO worldData, int texWidth, int texHeight,
            float2 cameraJitter, int frameIndex, GpuTimingCapture? timedCapture)
        {
            if (!OceanPassEnabled(worldData)) return false;

            Components.OceanSettings? ocean = GetActiveOceanSettings();
            if (ocean is null) return false; // OceanPassEnabled already proved it exists.

            // Doc 09: one sea-state block per frame, before the uniforms are pushed. The
            // same effective wave inputs drive the trace (WaveHeightAt), the shading field
            // and the detail band; 09's Off mode reproduces the 02 manual fields exactly.
            float oceanTime = OceanTimeOverride ?? worldData.time * ocean.oceanTimeScale;
            Components.Environment environment = GetActiveAtmosphereEnvironment() ?? new Components.Environment();
            OceanSeaState seaState = OceanSeaState.Evaluate(ocean, environment, oceanTime);

            // Phase 2 state block. Order: FFT generator (before the surface reads it),
            // foam state dispatch (before the surface samples it), then temporal state
            // validation (the temporal dispatch runs after the surface).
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

            bool fftActive = false;
            if (ocean.oceanFftEnabled)
            {
                fftActive = RunOceanSpectrum(ocean, oceanTime, seaState.WindDir, texWidth, texHeight);
                if (!fftActive && !oceanFftFallbackLogged)
                {
                    oceanFftFallbackLogged = true;
                    Debug.Warning("Renderer: ocean FFT unavailable this frame; analytic fallback is active");
                }
            }
            else
            {
                oceanFftReady = false;
            }

            bool foamActive = PrepareOceanFoamState(worldData, ocean, seaState, oceanTime, frameIndex);

            bool temporalWanted = ocean.oceanTemporalStrength > 0f && OceanDebugView == 0;
            bool temporalEnabled = false;
            bool historyValidNow = false;
            float oceanHistoryWeight = 0f;
            int oceanHistorySignatureNow = 0;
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
                    historyValidNow = oceanHistoryReady && consecutive && sameCameraFrame && !cameraJump &&
                        oceanHistorySignatureSet && oceanHistorySignature == oceanHistorySignatureNow;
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

            // Doc 03: snapshot pre-water depthNormals before depthNormalsTex is bound as a
            // UAV. Fresh copy every ocean-on frame, after the SDF dispatch block; gated
            // frames returned above without allocating or copying.
            if (oceanDepthBeforeTex is null || oceanDepthBeforeTex.Width != texWidth ||
                oceanDepthBeforeTex.Height != texHeight)
            {
                oceanDepthBeforeTex?.Dispose();
                oceanDepthBeforeTex = Context!.CreateRWTexture2D<float4>(texWidth, texHeight);
            }
            depthNormalsTex!.CopyTo(oceanDepthBeforeTex);

            // Doc 06: the material snapshot is always taken when the pass runs, because
            // the 03 coverage gate (preCoverage >= 0.999) still needs materialBuffer.w and
            // materialBuffer is a UAV in this dispatch. The colour snapshot is 06-only:
            // it is copied only while shore depth is on (the --ocean-shore-depth off path
            // skips it). Both are allocated so the shader's SRV bindings stay valid.
            EnsureOceanShoreSnapshots(texWidth, texHeight);
            materialTex!.CopyTo(oceanMaterialBeforeTex!);
            if (ocean.oceanShoreDepth)
                renderTex!.CopyTo(oceanColorBeforeTex!);

            // Byte-exact inherited path: when every Phase 2 feature is off, dispatch the
            // verbatim Phase 1B shader (new code paths alter DXC rounding on a few pixels).
            bool useLegacySurface = !fftActive && !foamActive && !temporalEnabled;
            DivisionShader shader = GetShader(useLegacySurface
                ? typeof(OceanSurfaceLegacyShader) : typeof(OceanSurfaceShader));
            shader.SetFloat("width", texWidth);
            shader.SetFloat("height", texHeight);
            shader.SetFloat("aspect", texWidth / (float)texHeight);
            shader.SetVector("jitter", cameraJitter);
            shader.SetInt("frameIndex", frameIndex);
            shader.SetFloat("oceanTime", oceanTime);
            shader.SetFloat("oceanLevel", ocean.oceanLevel);
            shader.SetFloat("oceanWaveScale", ocean.oceanWaveScale);
            shader.SetInt("oceanSeed", ocean.oceanSeed);
            shader.SetInt("oceanQuality", (int)ocean.oceanQuality);
            shader.SetInt("oceanWaveCount", ocean.oceanWaveCount);
            shader.SetFloat("oceanWaveMinWavelength", ocean.oceanWaveMinWavelength);
            shader.SetFloat("oceanWaveMaxWavelength", ocean.oceanWaveMaxWavelength);
            shader.SetFloat("oceanWaveHeight", ocean.oceanWaveHeight);
            shader.SetFloat("oceanWindDirectionDeg", ocean.oceanWindDirectionDeg);
            shader.SetFloat("oceanWindSpreadDeg", ocean.oceanWindSpreadDeg);
            shader.SetFloat("oceanChop", ocean.oceanChop);
            // Doc 04 reflection block (pushed every frame; bindings are not sticky).
            shader.SetInt("oceanReflectionEnabled", ocean.oceanReflectionEnabled ? 1 : 0);
            shader.SetFloat("oceanReflectionGain", ocean.oceanReflectionGain);
            shader.SetVector("oceanDeepColor", ocean.oceanDeepColor);
            shader.SetFloat("oceanSunHighlightStrength", ocean.oceanSunHighlightStrength);
            // Doc 05 detail normals (pushed every frame; bindings are not sticky).
            shader.SetFloat("oceanDetailStrength", ocean.oceanDetailStrength);
            shader.SetFloat("oceanDetailScale", ocean.oceanDetailScale);
            shader.SetInt("oceanDetailOctaves", ocean.oceanDetailOctaves);
            // Doc 09: the one sea-state block, pushed every frame (no stale values).
            shader.SetFloat("seaStateU10", seaState.U10);
            shader.SetVector("seaStateWindDir", seaState.WindDir);
            shader.SetFloat("seaStateWindDirDeg", seaState.WindDirDeg);
            shader.SetFloat("seaStateSpread", seaState.Spread);
            shader.SetFloat("seaStateSpreadDeg", seaState.Spread * 90f);
            shader.SetFloat("seaStateChop", seaState.Chop);
            shader.SetFloat("seaStateFoamCoverage", seaState.FoamCoverage);
            shader.SetFloat("seaStateGust", seaState.Gust);
            shader.SetFloat("seaStateStorm", seaState.Storm);
            shader.SetFloat("seaStateAmplitudeScale", seaState.AmplitudeScale);
            shader.SetFloat("seaStateSlopeVariance", seaState.SlopeVariance);
            // Doc 06 shoreline block.
            shader.SetInt("oceanShoreDepth", ocean.oceanShoreDepth ? 1 : 0);
            shader.SetFloat("oceanShallowTint", ocean.oceanShallowTint);
            shader.SetFloat("oceanShallowDepthM", ocean.oceanShallowDepthM);
            shader.SetVector("oceanShallowColor", ocean.oceanShallowColor);
            shader.SetFloat("oceanShoreFadeM", ocean.oceanShoreFadeM);
            // Doc 10 water optics block.
            shader.SetFloat("oceanWaterOptics", ocean.oceanWaterOptics);
            shader.SetVector("oceanWaterAbsorption", ocean.oceanWaterAbsorption);
            shader.SetVector("oceanWaterScattering", ocean.oceanWaterScattering);
            shader.SetVector("oceanWaterDeepColor", ocean.oceanWaterDeepColor);
            shader.SetFloat("oceanWaterMaxPathM", ocean.oceanWaterMaxPathM);
            // Doc 12 horizon blend (shipped after the seam gate failed).
            shader.SetFloat("oceanHorizonBlend", ocean.oceanHorizonBlend);
            shader.SetFloat("oceanHorizonBlendStartM", ocean.oceanHorizonBlendStartM);
            shader.SetFloat("oceanHorizonBlendEndM", ocean.oceanHorizonBlendEndM);
            // Doc 07 crest foam block (oceanFoamHsM is derived, not an OceanSettings field).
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
            shader.SetFloat("oceanFoamHsM", Math.Max(ocean.oceanWaveHeight * ocean.oceanWaveScale
                * seaState.AmplitudeScale, 0.05f));
            // Doc 16 sun glitter block.
            shader.SetInt("oceanSunGlitterEnabled", ocean.oceanSunGlitterEnabled ? 1 : 0);
            shader.SetFloat("oceanSunGlitterStrength", ocean.oceanSunGlitterStrength);
            shader.SetFloat("oceanSunGlitterClamp", ocean.oceanSunGlitterClamp);
            // Doc 11 subsurface scattering block.
            shader.SetFloat("oceanSss", ocean.oceanSss);
            shader.SetFloat("oceanSssCrestStartM", ocean.oceanSssCrestStartM);
            shader.SetFloat("oceanSssCrestSpanM", ocean.oceanSssCrestSpanM);
            shader.SetFloat("oceanSssThicknessM", ocean.oceanSssThicknessM);
            shader.SetFloat("oceanSssViewPower", ocean.oceanSssViewPower);
            shader.SetFloat("oceanSssGain", ocean.oceanSssGain);
            // Doc 20/21 FFT surface block. Cascade values are the frozen table with the
            // band scale / LOD bias applied on the CPU; the shader only uses tile/lambda/fade.
            OceanGenera.OceanFftCascade fftC0 = OceanFftConfiguredCascade(ocean, 0);
            OceanGenera.OceanFftCascade fftC1 = OceanFftConfiguredCascade(ocean, 1);
            OceanGenera.OceanFftCascade fftC2 = OceanFftConfiguredCascade(ocean, 2);
            if (!useLegacySurface)
            {
                shader.SetInt("oceanFftEnabled", fftActive ? 1 : 0);
                shader.SetInt("oceanFftResolution", OceanFftResolutionValue(ocean.oceanFftResolution));
                shader.SetFloat("oceanFftFoamStrength", ocean.oceanFftFoamStrength);
                shader.SetFloat("oceanFftTile0", fftC0.tile);
                shader.SetFloat("oceanFftTile1", fftC1.tile);
                shader.SetFloat("oceanFftTile2", fftC2.tile);
                shader.SetFloat("oceanFftLambdaMin0", fftC0.lambdaMin);
                shader.SetFloat("oceanFftLambdaMin1", fftC1.lambdaMin);
                shader.SetFloat("oceanFftLambdaMin2", fftC2.lambdaMin);
                shader.SetFloat("oceanFftFadeStart0", fftC0.fadeStart);
                shader.SetFloat("oceanFftFadeStart1", fftC1.fadeStart);
                shader.SetFloat("oceanFftFadeStart2", fftC2.fadeStart);
                shader.SetFloat("oceanFftFadeEnd0", fftC0.fadeEnd);
                shader.SetFloat("oceanFftFadeEnd1", fftC1.fadeEnd);
                shader.SetFloat("oceanFftFadeEnd2", fftC2.fadeEnd);
                // Doc 15 foam state read block.
                shader.SetInt("oceanFoamAdvectEnabled", foamActive ? 1 : 0);
                shader.SetInt("oceanFoamStateValid", foamActive ? 1 : 0);
                shader.SetFloat("oceanFoamOriginX", oceanFoamOriginX);
                shader.SetFloat("oceanFoamOriginZ", oceanFoamOriginZ);
                shader.SetFloat("oceanFoamDomainM", ocean.oceanFoamDomainM);
                // Doc 19: surface routes to oceanCurrentTex only when temporal is enabled.
                shader.SetInt("oceanTemporalEnabled", temporalEnabled ? 1 : 0);
            }

            float waveHeight = ocean.oceanWaveHeight * ocean.oceanWaveScale * seaState.AmplitudeScale;
            OceanGenera.EvaluateWaveAmplitudeBound(ocean.oceanWaveMinWavelength,
                ocean.oceanWaveMaxWavelength, ocean.oceanWaveCount, waveHeight, out float amplitudeBound);
            if (fftActive)
            {
                // Doc 21: replace the analytic bound with the FFT crest bound while on,
                // but keep the max with the analytic bound because far pixels may fall back.
                float fftSigmaSq = fftC0.amplitudeRms * fftC0.amplitudeRms
                    + fftC1.amplitudeRms * fftC1.amplitudeRms
                    + fftC2.amplitudeRms * fftC2.amplitudeRms;
                float fftSigma = MathF.Sqrt(fftSigmaSq) * ocean.oceanWaveScale;
                float fftBound = 3.5f * fftSigma + (fftSigma > 0f ? 0.20f : 0f);
                amplitudeBound = Math.Max(amplitudeBound, fftBound);
            }
            (Camera? camera, _, _) = FindPostProcessCamera();
            shader.SetFloat("oceanAmplitudeBound", amplitudeBound);
            shader.SetInt("enableCtss", camera is { enableCtss: true } ? 1 : 0);
            // 04 supplies the minimal 08-section-4.5 switch (views 1 = Fresnel/coverage,
            // 2 = 03 depth view); 08 owns the rest of the view set.
            shader.SetInt("oceanDebug", OceanDebugView);
            // Phase-0 repair: ALWAYS dispatch the ocean at full width. The old
            // checkerboard half-width path shaded (w+1)/2 columns with SDF parity while
            // the editor camera has TAA off, so the missing columns stayed stale (dashed
            // rings, half-res ocean). The SDF pass may still use its own checkerboard.
            shader.SetInt("enableCheckerboard", 0);
            shader.SetStructuredBuffer("worldData", SDFRenderSystem.WorldDataBuffer!);
            shader.SetTexture2D("oceanDepthBeforeTex", oceanDepthBeforeTex);
            shader.SetTexture2D("oceanColorBeforeTex", oceanColorBeforeTex!);
            shader.SetTexture2D("oceanMaterialBeforeTex", oceanMaterialBeforeTex!);
            shader.SetTexture2D("atmosphereSkyView", atmosphereSkyViewLut!);
            // Doc 06: materialBuffer / reflectionTexture / refractionTexture are UAVs in this
            // dispatch (the exact secondary cleanup writes them); read via the snapshots.
            shader.SetRWTexture2D("materialBuffer", materialTex!);
            shader.SetRWTexture2D("reflectionTexture", reflectionTex!);
            shader.SetRWTexture2D("refractionTexture", refractionTex!);
            shader.SetRWTexture2D("outputTexture", renderTex!);
            shader.SetRWTexture2D("depthNormals", depthNormalsTex!);
            if (!useLegacySurface && oceanFftDisp0 is not null && oceanFftNormal0 is not null && oceanFftAuxTex is not null)
            {
                shader.SetRWTexture2D("oceanFftDisp0", oceanFftDisp0!);
                shader.SetRWTexture2D("oceanFftDisp1", oceanFftDisp1!);
                shader.SetRWTexture2D("oceanFftDisp2", oceanFftDisp2!);
                shader.SetRWTexture2D("oceanFftNormal0", oceanFftNormal0!);
                shader.SetRWTexture2D("oceanFftNormal1", oceanFftNormal1!);
                shader.SetRWTexture2D("oceanFftNormal2", oceanFftNormal2!);
                shader.SetRWTexture2D("oceanFftAuxTex", oceanFftAuxTex!);
            }
            if (!useLegacySurface && oceanFoamStateA is not null && oceanFoamStateB is not null)
            {
                RWTexture2D<float4> foamStateNow = oceanFoamFlip != 0 ? oceanFoamStateB! : oceanFoamStateA!;
                shader.SetTexture2D("oceanFoamState", foamStateNow);
            }
            if (!useLegacySurface && oceanCurrentTex is not null)
            {
                shader.SetRWTexture2D("oceanCurrentTex", oceanCurrentTex!);
            }
            int dispatchWidth = texWidth;
            shader.Dispatch2D(shader.FindKernel("Execute"), dispatchWidth, texHeight);

            if (temporalEnabled)
            {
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
            else
            {
                ResetOceanHistoryState();
            }

            if (!oceanStubDispatchLogged)
            {
                oceanStubDispatchLogged = true;
                Debug.Info($"Renderer: ocean surface dispatched ({texWidth}x{texHeight}, quality={ocean.oceanQuality})");
            }
            return true;
        }

        /// <summary>
        /// Releases ocean-owned targets: oceanDepthBeforeTex (doc 03) and later docs'
        /// ocean history / snapshot targets. Deliberately not part of the denoise block.
        /// </summary>
        private void DisposeOceanResources()
        {
            oceanDepthBeforeTex?.Dispose();
            oceanDepthBeforeTex = null;
            oceanColorBeforeTex?.Dispose();
            oceanColorBeforeTex = null;
            oceanMaterialBeforeTex?.Dispose();
            oceanMaterialBeforeTex = null;
            DisposeOceanFftTargets();
            ReleaseOceanFoamState();
            ReleaseOceanTemporalTargets();
            DisposeOceanSeascapeResources();
        }

        /// <summary>
        /// Doc 06: ensures the two pre-water snapshots exist at the frame size. Called on
        /// every ocean-on frame; the copies happen only when oceanShoreDepth is on.
        /// </summary>
        private void EnsureOceanShoreSnapshots(int width, int height)
        {
            if (oceanColorBeforeTex is null || oceanColorBeforeTex.Width != width ||
                oceanColorBeforeTex.Height != height)
            {
                oceanColorBeforeTex?.Dispose();
                oceanColorBeforeTex = Context!.CreateRWTexture2D<float4>(width, height);
            }
            if (oceanMaterialBeforeTex is null || oceanMaterialBeforeTex.Width != width ||
                oceanMaterialBeforeTex.Height != height)
            {
                oceanMaterialBeforeTex?.Dispose();
                oceanMaterialBeforeTex = Context!.CreateRWTexture2D<float4>(width, height);
            }
        }
    }
}
