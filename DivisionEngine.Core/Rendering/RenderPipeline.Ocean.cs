//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Ocean surface pass: the single gate, the pre-water snapshots and the G-buffer write
// contract shared by the ocean shaders.
//
// PASS ORDER
//   BuildAtmosphereLuts -> SDF Execute (+ CTSS/SER, reflection, refraction)
//   -> RunOceanSeascapeSurface -> RunSkyDetailComposite -> RunSunShafts -> denoise
//   -> DenoiseResolve (ACES) -> TAA/post.
// The call in RenderFrame is unconditional; OceanPassEnabled is the single gate.
// With ocean off the pass allocates nothing and writes nothing. The gate:
// ocean off / no active OceanSettings; CurrentDebugMode != None; CTSS debug view;
// non-Procedural sky; orbital view; missing/inactive camera; null or wrong-size
// G-buffer targets. Checkerboard is not a gate: the Seascape pass follows the SDF
// parity at half dispatch width (see RunOceanSeascapeSurface).
//
// G-BUFFER WRITE CONTRACT
//
// Before the ocean pass (after the SDF dispatch block):
//   - renderTex.rgb = linear HDR SDF base shading, renderTex.a = 1.
//   - depthNormals.r = rayLength / (farPlane - nearPlane), NOT view-Z;
//     depthNormals.gba = world geometric normal, and a zero normal means sky.
//   - primaryPosition.xyz = hit point (primaryPosition.w is accumulated SDF steps).
//   - materialBuffer = (roughness, metallic, flags, CTSS captured-surface fraction in .w).
//     materialBuffer.z bits: 0..3 SDF flags, bit 4 underwater surface, bits 8..23 CTSS
//     sky fraction (partial pixels only, packed as 0..65535).
//   - reflectionTex / refractionTex = SDF secondary channels (zero on sky pixels).
//
// 1. Copy before read-and-write. D3D12 forbids the same resource as SRV and UAV in
//    one dispatch, so oceanDepthBeforeTex, oceanMaterialBeforeTex and oceanColorBeforeTex
//    are snapshots of the SDF targets taken before the ocean binds the live targets.
// 2. Adopt only what the pass owns. Sky pixels adopt via the zero-normal test
//    dot(depthNormals.gba, depthNormals.gba) < 0.01. Geometry pixels adopt only with
//    oceanShoreDepth on and water in front, with the material snapshot read as an SRV.
// 3. renderTex.rgb = linear HDR water radiance; leave alpha 1. SkyDetail overwrites
//    alpha with cloud transmittance T. Do not add aerial perspective, do not
//    multiply cloud T and do not read the tonemapped image or TAA history.
// 4. depthNormals = float4(waterRayLength / (farPlane - nearPlane), non-zero unit
//    world normal). Ray length, not view-Z. A zero normal makes SkyDetail treat the
//    pixel as sky and skip aerial perspective and cloud clipping.
// 5. SkyDetail then does the rest: isGeometry (non-zero normal) ->
//    ApplyAerialPerspective(source.rgb, pixel, sceneDepthM, world) -> cloud march
//    clipped at sceneDepthKm -> clouds in front -> output alpha = cloud T.
//    DenoiseResolveShader then adds (reflection + refraction) * saturate(inputColor.a)
//    and ACES tonemaps. Do not apply AP or cloud T a second time in the ocean pass.
// 6. Geometry adoption clears what it overwrites: for fully adopted water pixels set
//    materialBuffer.z to 0 (SDF flags cleared, water roughness written) and zero
//    reflectionTexture / refractionTexture (the resolve adds those channels
//    unconditionally; the denoiser gates on the material flags). Otherwise the SDF
//    reflection of the submerged surface shows through the water. Underwater water
//    pixels additionally set materialBuffer.z bit 4 so SkyDetail skips clouds.
// 7. CTSS: the default camera has enableCtss = true, and silhouette pixels carry
//    materialBuffer.w < 1 with their sky share packed in materialBuffer.z bits 8..23.
//    Read materialBuffer.w/z as an SRV (never as a UAV in that dispatch). The
//    Seascape shader blends the sky share of a partial pixel into water and leaves a
//    partial pixel with no sky share to the SDF pass; never silently overwrite a
//    partial pixel's G-buffer.
// 8. Jitter: uv = ((pixel + 0.5 + jitter) / new float2(width, height)) * 2 - 1;
//    ShaderMath.GetCameraRayDirNew(aspect, uv, world.camScreenDist, world.camForward,
//    world.camRight, world.camUp) - exactly SDFShader3D.BaseSampleUv / SampleDirection.
//    jitter is zero unless TAA is enabled and its resolve is available. Never use
//    the raw pixel centre.
// 9. Clock/env: oceanTime = worldData.time * oceanTimeScale (seconds; worldData.time
//    is the frame clock in seconds, so --fixed-frame 32 at 1/60 s is 0.5333 s).
//    worldData.mainLightDir points TOWARD the sun. Wind exists only as
//    Environment.windDirection (float2, not normalised), windStrength (0..1) and
//    windFrequency; there is no TimeOfDay, sunDirection or Wind class. Never hash
//    time into a history signature.
// 10. World anchor: oceanLevel is a world-Y datum in metres (default 0).
//
using DivisionEngine.Components;
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.Systems;

namespace DivisionEngine.Rendering
{
    /// <summary>
    /// Ocean surface pass orchestration: the single gate, the pre-water depth snapshot,
    /// the dispatch and the shared G-buffer write contract (see the file header).
    /// </summary>
    public partial class RenderPipeline
    {
        /// <summary>
        /// Per-invocation '--ocean-debug 0..2' override. 1 = linear (Fresnel, foam, 1),
        /// 2 = (1, pre-water depth, water depth). Debug views are written for fully
        /// adopted pixels only; skipped and partial pixels keep the SDF shading.
        /// </summary>
        public static int OceanDebugView { get; set; }

        /// <summary>
        /// Per-invocation '--ocean-time <seconds>' pin. When set, this replaces
        /// worldData.time * oceanTimeScale for the ocean clock and the sea-state gust.
        /// Null means use the frame time. Never hashed into a history signature.
        /// </summary>
        public static float? OceanTimeOverride { get; set; }

        /// <summary>
        /// Snapshot of the pre-water depthNormals. The surface dispatch reads this copy as
        /// an SRV and never depthNormalsTex itself, which is bound as a UAV. Allocated only
        /// while the pass runs and recreated when the frame size changes.
        /// </summary>
        private RWTexture2D<float4>? oceanDepthBeforeTex;

        /// <summary>
        /// Snapshot of the pre-water renderTex (linear HDR base shading). Allocated
        /// full-frame and copied on every ocean frame for the shoreline and partial-pixel
        /// blends.
        /// </summary>
        private RWTexture2D<float4>? oceanColorBeforeTex;

        /// <summary>
        /// Snapshot of the pre-water materialBuffer (roughness, metallic, flags and CTSS
        /// sky fraction, captured-surface fraction). The only way the surface shader may
        /// read the material state.
        /// </summary>
        private RWTexture2D<float4>? oceanMaterialBeforeTex;

        // -----------------------------------------------------------------------------
        // World-space foam state (two RGBA32F ping-pong targets plus camera-following
        // origin, signature and time state). Allocated only when advection is active.
        // -----------------------------------------------------------------------------
        private RWTexture2D<float4>? oceanFoamStateA;
        private RWTexture2D<float4>? oceanFoamStateB;
        private int oceanFoamStateResolution;
        private int oceanFoamFlip;
        private bool oceanFoamHasPrev;
        private int oceanFoamLastFrameIndex = int.MinValue;
        private float oceanFoamLastWorldTime = float.NaN;
        private int oceanFoamSignature;
        private bool oceanFoamSignatureSet;
        private float oceanFoamPrevOriginX;
        private float oceanFoamPrevOriginZ;
        private float3 oceanFoamPrevCamPos;
        private float3 oceanFoamPrevCamForward;

        // -----------------------------------------------------------------------------
        // Pre-aerial-perspective water temporal history. Four ping-pong history/meta
        // targets plus one current-frame radiance/coverage target; allocated only while
        // temporal history is on.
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
        /// G-buffer targets are not allocated. Checkerboard is not a gate: the ocean
        /// follows the SDF parity when it is enabled.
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
            // The reflective sky sample and the clear-sky underwater light both need the
            // sky-view LUTs. BuildAtmosphereLuts rebuilds them before this pass; while the
            // cloud-inclusive map is null we skip the pass rather than sampling a null SRV.
            if (renderTex is null || depthNormalsTex is null || materialTex is null ||
                atmosphereSkyViewLut is null) return false;
            if (materialTex.Width != renderTex.Width || materialTex.Height != renderTex.Height) return false;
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
        // World-space foam advection state, signature and reset.
        // =============================================================================

        private void ReleaseOceanFoamState()
        {
            oceanFoamStateA?.Dispose(); oceanFoamStateA = null;
            oceanFoamStateB?.Dispose(); oceanFoamStateB = null;
            oceanFoamStateResolution = 0;
            oceanFoamFlip = 0;
            oceanFoamHasPrev = false;
            oceanFoamLastFrameIndex = int.MinValue;
            oceanFoamLastWorldTime = float.NaN;
            oceanFoamSignature = 0;
            oceanFoamSignatureSet = false;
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

        // =============================================================================
        // Pre-AP water temporal history state, signature and reset.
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
        /// Temporal history signature: every radiance-affecting OceanSettings field, the
        /// sky/sun/wind world inputs and the atmosphere settings the ocean samples. Never
        /// time, camera, jitter, frame index or debug flags.
        /// </summary>
        private int ComputeOceanHistorySignature(SDFWorldDTO w, Components.OceanSettings o)
        {
            HashCode h = new();
            h.Add(OceanHistorySchema);
            // Master block.
            h.Add((int)o.oceanQuality); h.Add(o.oceanLevel); h.Add(o.oceanSeed);
            h.Add(o.oceanTimeScale); h.Add(o.oceanWaveScale);
            // Wind-wave block.
            h.Add(o.oceanWaveHeight); h.Add(o.oceanWindDirectionDeg); h.Add(o.oceanChop);
            // Reflection block.
            h.Add(o.oceanReflectionEnabled); h.Add(o.oceanReflectionGain);
            h.Add(o.oceanDeepColor.x); h.Add(o.oceanDeepColor.y); h.Add(o.oceanDeepColor.z);
            h.Add(o.oceanSunHighlightStrength);
            // Detail block.
            h.Add(o.oceanDetailStrength); h.Add(o.oceanDetailScale); h.Add(o.oceanDetailOctaves);
            // Sea-state config block.
            h.Add((int)o.oceanSeaState); h.Add(o.oceanWindSpeed); h.Add(o.oceanGustStrength);
            h.Add(o.oceanGustRate); h.Add(o.oceanFoamCoverage);
            // Shoreline block.
            h.Add(o.oceanShoreDepth); h.Add(o.oceanShallowTint); h.Add(o.oceanShallowDepthM);
            h.Add(o.oceanShallowColor.x); h.Add(o.oceanShallowColor.y); h.Add(o.oceanShallowColor.z);
            h.Add(o.oceanShoreFadeM);
            // Water optics block.
            h.Add(o.oceanWaterOptics); h.Add(o.oceanWaterAbsorption.x); h.Add(o.oceanWaterAbsorption.y);
            h.Add(o.oceanWaterAbsorption.z); h.Add(o.oceanWaterScattering.x); h.Add(o.oceanWaterScattering.y);
            h.Add(o.oceanWaterScattering.z); h.Add(o.oceanWaterDeepColor.x); h.Add(o.oceanWaterDeepColor.y);
            h.Add(o.oceanWaterDeepColor.z); h.Add(o.oceanWaterMaxPathM);
            // Horizon blend block.
            h.Add(o.oceanHorizonBlend); h.Add(o.oceanHorizonBlendStartM); h.Add(o.oceanHorizonBlendEndM);
            // Crest foam block.
            h.Add(o.oceanFoam); h.Add(o.oceanFoamThreshold); h.Add(o.oceanFoamSoftness);
            h.Add(o.oceanFoamCrestStart); h.Add(o.oceanFoamCrestSpan); h.Add(o.oceanFoamSlopeStart);
            h.Add(o.oceanFoamSlopeFull); h.Add(o.oceanFoamPatchScaleM); h.Add(o.oceanFoamDetailScaleM);
            h.Add(o.oceanFoamDetailStrength);
            // Sun-glitter block.
            h.Add(o.oceanSunGlitterEnabled); h.Add(o.oceanSunGlitterStrength); h.Add(o.oceanSunGlitterClamp);
            // Subsurface-scattering block.
            h.Add(o.oceanSss); h.Add(o.oceanSssCrestStartM); h.Add(o.oceanSssCrestSpanM);
            h.Add(o.oceanSssThicknessM); h.Add(o.oceanSssViewPower); h.Add(o.oceanSssGain);
            // Foam advection block.
            h.Add(o.oceanFoamAdvectEnabled); h.Add(o.oceanFoamDecaySeconds); h.Add(o.oceanFoamDiffusion);
            h.Add(o.oceanFoamWindDrift); h.Add(o.oceanFoamOrbital); h.Add(o.oceanFoamDomainM);
            h.Add(o.oceanFoamInject);
            // Temporal history strength (debug view excluded).
            h.Add(o.oceanTemporalStrength);
            // Dispersive residual inputs and the wind-roughness GGX gain.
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
        /// Releases ocean-owned targets: the pre-water snapshots, FFT targets, foam state,
        /// temporal history and the Seascape simulation resources. Deliberately not part of
        /// the denoise block.
        /// </summary>
        private void DisposeOceanResources()
        {
            oceanDepthBeforeTex?.Dispose();
            oceanDepthBeforeTex = null;
            oceanColorBeforeTex?.Dispose();
            oceanColorBeforeTex = null;
            oceanMaterialBeforeTex?.Dispose();
            oceanMaterialBeforeTex = null;
            ReleaseOceanFoamState();
            ReleaseOceanTemporalTargets();
            DisposeOceanSeascapeResources();
        }

        /// <summary>
        /// Ensures the two pre-water snapshots exist at the frame size. Called on every
        /// ocean-on frame.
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
