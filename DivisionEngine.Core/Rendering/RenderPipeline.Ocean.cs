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
//   -> RunOceanSeascapeSurface (SDF coast field -> wet band -> ocean Execute -> SDF ExecuteOceanProximity -> ocean ExecuteShore)
//   -> RunSkyDetailComposite -> RunSunShafts -> denoise
//   -> DenoiseResolve (ACES) -> TAA/post.
// The call in RenderFrame is unconditional; OceanPassEnabled is the single gate.
// With ocean off the pass allocates nothing and writes nothing. The gate:
// ocean off / no active OceanSettings; CurrentDebugMode != None; CTSS debug view;
// non-Procedural sky; orbital view; missing/inactive camera; null or wrong-size
// G-buffer targets. Checkerboard is not a gate: the ocean surface pass follows the SDF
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
//     For CTSS partial pixels materialBuffer.y packs the nearest non-captured geometry
//     distance / (far-near) instead of metallic (0 = no other geometry), so the ocean can
//     resolve the other coverage share against the water.
//     materialBuffer.z bits: 0..3 SDF flags, bit 4 underwater surface, bit 5 CTSS partial
//     blended, bit 6 ocean-adopted surface, bits 8..23 CTSS sky fraction (partial pixels
//     only, packed as 0..65535).
//   - reflectionTex / refractionTex = SDF secondary channels (zero on sky pixels).
//
// 1. Copy before read-and-write. D3D12 forbids the same resource as SRV and UAV in
//    one dispatch, so oceanDepthBeforeTex, oceanMaterialBeforeTex and oceanColorBeforeTex
//    are snapshots of the SDF targets taken before the ocean binds the live targets.
// 2. Adopt only what the pass owns. Sky pixels adopt via the zero-normal test
//    dot(depthNormals.gba, depthNormals.gba) < 0.01. Geometry pixels adopt only when the
//    water is in front, with the material snapshot read as an SRV. Depth testing is always
//    on: water is a real 3D medium in every world (the old shore-depth switch is retired).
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
//    materialBuffer.z to bit 6 only (SDF flags cleared, water roughness written) and zero
//    reflectionTexture / refractionTexture (the resolve adds those channels
//    unconditionally; the denoiser gates on the material flags). Otherwise the SDF
//    reflection of the submerged surface shows through the water. Underwater water
//    pixels additionally set materialBuffer.z bit 4 so SkyDetail skips clouds.
// 7. CTSS: the default camera has enableCtss = true, and silhouette pixels carry
//    materialBuffer.w < 1 with their sky share packed in materialBuffer.z bits 8..23.
//    The SDF pass captures a geometry sample over sky for the G-buffer, writes the captured
//    foreground base shading into the CTSS edge texture gba, and packs the nearest other
//    geometry distance in materialBuffer.y. Read materialBuffer.w/z/y and the edge texture
//    as SRVs (never as UAVs in that dispatch). The ocean rebuilds the coverage blend: a
//    share behind the water becomes water; when every geometry share is behind water the
//    pixel is adopted as full water and its captured SDF secondary channels are cleared.
//    Only a partial pixel whose captured foreground is in front of the water keeps the SDF
//    G-buffer and its reflection/refraction channels.
// 8. Jitter: uv = ((pixel + 0.5 + jitter) / new float2(width, height)) * 2 - 1;
//    ShaderMath.GetCameraRayDirNew(aspect, uv, world.camScreenDist, world.camForward,
//    world.camRight, world.camUp) - exactly SDFShader3D.BaseSampleUv / SampleDirection.
//    jitter is zero unless TAA is enabled and its resolve is available. Never use
//    the raw pixel centre.
// 9. Clock/env: oceanTime = worldData.time * oceanTimeScale (seconds; worldData.time
//    is the frame clock in seconds, so --fixed-frame 32 at 1/60 s is 0.5333 s).
//    worldData.mainLightDir points TOWARD the sun. Wind exists only as
//    Environment.windDirection (float2, not normalised) and windStrength (0..1);
//    there is no TimeOfDay, sunDirection or Wind class. Never hash time into a
//    state signature.
// 10. World anchor: oceanLevel is a world-Y datum in metres (default 0).
// 11. SDF contact: after Execute writes primaryPosition and the bit-6 ocean flag,
//     SDFShader3D.ExecuteOceanProximity loops the SDF objects once at each adopted hit
//     (reusing ObjectSDF for terrain, primitives and DSDF, same bounds cull as inter-object
//     AO) and writes nearest distance/type/index to oceanProximity. ExecuteShore merges it
//     as a source into the single unified foam evaluator (crest + contact) and applies it to
//     water.
//     This is a direct field query, not an SDF ray trace, and adds no copied sampler.
// 11b. Coastline wave field: before the wet band, SDFShader3D.ExecuteOceanCoastProximity
//     evaluates the same SDF world test (ObjectSDF over terrain, primitives and DSDF) once per
//     texel on a camera-following world-space grid at mean sea level. The ocean wave field
//     samples that distance by world XZ, resolves it through the editable Coast Wave Curve and
//     strength/reach settings, and scales height, displacement, slopes, fold and foam while
//     replacing the legacy terrain-depth shoaling. c2 ripple and c3-c5 micro detail retain more
//     texture near shore, and the existing shore-break source stays active inside the coast band.
// 12. Wet band: ExecuteWetBand runs after the spectrum is generated and all ocean resources
//     are bound, before the main Execute. It tints only above-water SDF geometry in the swash
//     band above the local spectral water height with a subtle darkening + weak Fresnel sky
//     sheen; submerged geometry stays dry. renderTex is then copied to oceanColorBeforeTex again
//     so refraction, the waterline blend and SSR see the wet shoreline and dry seabed.
//
using DivisionEngine.Components;
using DivisionEngine.Graphics;
using DivisionEngine.MathUtilities;
using DivisionEngine.Rendering.Ocean;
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
        /// Per-invocation '--ocean-debug 0..14' override. 1 = linear (Fresnel, foam, 1),
        /// 2 = (1, pre-water depth, water depth); 3 = (breaking, foldCore, envelope);
        /// 4 = (lace, erosion, foamAlpha); 5 = (shoreFoam, bubble, dense); 6 = (fresh, old, foamAlpha);
        /// 7 = shore diagnostics; 8 = SSR; 9-13 = refraction/transport/visibility/SSS/F5 views;
        /// 14 = SDF coast wave response (applied height multiplier, normalized coast distance, field valid).
        /// Debug views are written for fully adopted pixels only; skipped and partial pixels
        /// keep the SDF shading.
        /// </summary>
        public static int OceanDebugView { get; set; }

        /// <summary>
        /// Per-invocation '--ocean-time <seconds>' pin. When set, this replaces
        /// worldData.time * oceanTimeScale for the ocean clock and the sea-state gust.
        /// Null means use the frame time. Never hashed into a state signature.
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

        /// <summary>
        /// Full-frame SDF proximity query for the current ocean frame (RGBA32F: nearest
        /// distance, closest type, closest index, valid). Bound as a UAV to the SDF shader's
        /// ExecuteOceanProximity and as an SRV to the ocean shader's ExecuteShore.
        /// </summary>
        private RWTexture2D<float4>? oceanProximityTex;

        /// <summary>1x1 stand-in bound to SDF/ocean when no proximity query runs this frame.</summary>
        private RWTexture2D<float4>? oceanProximityDummyTex;

        /// <summary>
        /// World-space SDF coastline distance field around the camera (RGBA32F, resolution by
        /// quality: nearest unsigned SDF distance at the sea datum, closest type/index, valid).
        /// Written by SDFShader3D.ExecuteOceanCoastProximity before the ocean wet band and
        /// sampled by the ocean wave field through the coast curve; full-frame and view
        /// independent inside its domain. Reallocated when the quality changes.
        /// </summary>
        private RWTexture2D<float4>? oceanCoastFieldTex;

        /// <summary>Number of samples in the 256x1 R32F-equivalent coast curve LUT.</summary>
        private const int OceanCoastWaveCurveLutSize = 256;
        /// <summary>Baked coast wave-height curve (RGBA32F, x = normalized coast distance, y = height multiplier).</summary>
        private Texture2D<float4>? oceanCoastWaveCurveLut;
        private int oceanCoastWaveCurveLutSignature;
        private bool oceanCoastWaveCurveLutValid;

        /// <summary>Two RGBA32F targets carrying the unified foam source bundle from Execute to ExecuteShore.</summary>
        private RWTexture2D<float4>? oceanFoamInputTexA;
        private RWTexture2D<float4>? oceanFoamInputTexB;
        /// <summary>1x1 stand-ins so a kernel never sees the same bundle target as both SRV and UAV.</summary>
        private RWTexture2D<float4>? oceanFoamInputReadDummy;
        private RWTexture2D<float4>? oceanFoamInputWriteDummy;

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
            if (!OceanPassEligible(worldData)) return false;
            // The reflective sky sample and the clear-sky underwater light both need the
            // sky-view LUTs. BuildAtmosphereLuts rebuilds them before this pass; while the
            // cloud-inclusive map is null we skip the pass rather than sampling a null SRV.
            if (renderTex is null || depthNormalsTex is null || materialTex is null ||
                ctssEdgeTex is null || atmosphereSkyViewLut is null ||
                atmosphereSkyIrradianceLut is null) return false;
            if (materialTex.Width != renderTex.Width || materialTex.Height != renderTex.Height) return false;
            return true;
        }

        /// <summary>
        /// The ocean pass gate without the frame-target checks: ocean enabled, normal view,
        /// active camera, procedural sky and not orbital. Used by the first-frame shader
        /// preflight before any render target exists; <see cref="OceanPassEnabled"/> adds the
        /// target checks at dispatch time.
        /// </summary>
        private bool OceanPassEligible(SDFWorldDTO worldData)
        {
            Components.OceanSettings? ocean = GetActiveOceanSettings();
            if (ocean is null || !ocean.oceanEnabled) return false;
            if (CurrentDebugMode != DebugMode.None) return false;

            // Use the frame's single camera identity (SDFRenderSystem.SelectFrameCamera). In
            // the editor's editing view the active EditorCamera supplies the view while the
            // enabled scene camera supplies the CTSS settings, so requiring the settings
            // camera itself to be active would block the editing view. ViewIsActive is false
            // only when no enabled camera is active (the fallback path), matching the old
            // "missing/inactive camera" gate.
            SDFRenderSystem.FrameCamera? frame = ResolveFrameCamera();
            if (frame is not { } camera || !camera.ViewIsActive) return false;

            // Same condition as ctssDebugView in RenderFrame, which is declared after the
            // call site; recompute it here because the gate runs first.
            Camera settingsCamera = camera.SettingsCamera;
            if (settingsCamera.enableCtss &&
                (settingsCamera.debugCTSS == Camera.AntiAliasingDebugMode.CtssSamples ||
                 settingsCamera.debugCTSS == Camera.AntiAliasingDebugMode.CtssCoverage))
                return false;

            if (worldData.skyType != (int)Components.Environment.SkyType.Procedural) return false;
            if (IsOrbitalView(worldData)) return false;
            return true;
        }

        /// <summary>
        /// Releases ocean-owned targets: the pre-water snapshots, FFT targets, feedback
        /// transport buffers and terrain stand-ins. Deliberately not part of the denoise block.
        /// </summary>
        private void DisposeOceanResources()
        {
            oceanDepthBeforeTex?.Dispose();
            oceanDepthBeforeTex = null;
            oceanColorBeforeTex?.Dispose();
            oceanColorBeforeTex = null;
            oceanMaterialBeforeTex?.Dispose();
            oceanMaterialBeforeTex = null;
            oceanProximityTex?.Dispose();
            oceanProximityTex = null;
            oceanProximityDummyTex?.Dispose();
            oceanProximityDummyTex = null;
            oceanCoastFieldTex?.Dispose();
            oceanCoastFieldTex = null;
            oceanCoastWaveCurveLut?.Dispose();
            oceanCoastWaveCurveLut = null;
            oceanCoastWaveCurveLutValid = false;
            oceanFoamInputTexA?.Dispose();
            oceanFoamInputTexA = null;
            oceanFoamInputTexB?.Dispose();
            oceanFoamInputTexB = null;
            oceanFoamInputReadDummy?.Dispose();
            oceanFoamInputReadDummy = null;
            oceanFoamInputWriteDummy?.Dispose();
            oceanFoamInputWriteDummy = null;
            DisposeOceanSeascapeResources();
        }

        /// <summary>
        /// Releases the full-resolution ocean targets while the ocean is off or its
        /// OceanSettings component is gone, keeping only the small 1x1 stand-ins and dummies.
        /// Mirrors the denoiser's ReleaseDenoiseTargets(): the next ocean-enabled frame
        /// reallocates on demand, so toggling the ocean off does not retain snapshots, foam
        /// inputs, the proximity target or the FFT/foam-history targets for the session.
        /// </summary>
        private void ReleaseOceanIdleTargets()
        {
            oceanDepthBeforeTex?.Dispose();
            oceanDepthBeforeTex = null;
            oceanColorBeforeTex?.Dispose();
            oceanColorBeforeTex = null;
            oceanMaterialBeforeTex?.Dispose();
            oceanMaterialBeforeTex = null;
            oceanProximityTex?.Dispose();
            oceanProximityTex = null;
            oceanCoastFieldTex?.Dispose();
            oceanCoastFieldTex = null;
            oceanFoamInputTexA?.Dispose();
            oceanFoamInputTexA = null;
            oceanFoamInputTexB?.Dispose();
            oceanFoamInputTexB = null;
            // FFT cascades/scratch and the persistent foam history are full-resolution too;
            // the tiny dummy buffers and the foam dummy survive for state-off bindings.
            DisposeOceanSpectrumResources();
            ReleaseOceanFoamState();
            oceanSpectrumSetup = null;
            oceanSpectrumSetupReady = false;
            oceanSpectrumSetupSignature = 0;
            oceanSpectrumFallbackLogged = false;
        }

        /// <summary>
        /// Ensures the unified foam source bundle targets and the 1x1 read/write stand-ins used
        /// to keep the same bundle texture from being bound as both SRV and UAV in one dispatch.
        /// </summary>
        private void EnsureOceanFoamInputTargets(int width, int height)
        {
            if (oceanFoamInputTexA is null || oceanFoamInputTexA.Width != width ||
                oceanFoamInputTexA.Height != height)
            {
                oceanFoamInputTexA?.Dispose();
                oceanFoamInputTexA = Context!.CreateRWTexture2D<float4>(width, height);
            }
            if (oceanFoamInputTexB is null || oceanFoamInputTexB.Width != width ||
                oceanFoamInputTexB.Height != height)
            {
                oceanFoamInputTexB?.Dispose();
                oceanFoamInputTexB = Context!.CreateRWTexture2D<float4>(width, height);
            }
            oceanFoamInputReadDummy ??= Context!.CreateRWTexture2D<float4>(1, 1);
            oceanFoamInputWriteDummy ??= Context!.CreateRWTexture2D<float4>(1, 1);
        }

        /// <summary>
        /// Ensures the SDF proximity target for the SDF shader binding. Allocates the full-frame
        /// target only when an active OceanSettings wants the pass, otherwise returns a 1x1 dummy.
        /// The returned resource is bound to the SDF shader's oceanProximity UAV; callers never
        /// read it unless ExecuteOceanProximity ran this frame.
        /// </summary>
        private RWTexture2D<float4> EnsureOceanProximityTarget(int width, int height, bool fullFrame)
        {
            if (!fullFrame || width <= 0 || height <= 0)
            {
                oceanProximityDummyTex ??= Context!.CreateRWTexture2D<float4>(1, 1);
                return oceanProximityDummyTex;
            }
            if (oceanProximityTex is null || oceanProximityTex.Width != width ||
                oceanProximityTex.Height != height)
            {
                oceanProximityTex?.Dispose();
                oceanProximityTex = Context!.CreateRWTexture2D<float4>(width, height);
            }
            return oceanProximityTex;
        }

        /// <summary>
        /// Ensures the world-space SDF coastline field target for the ocean coast query. The
        /// target is resized when the quality tier changes and is released with the other
        /// full-resolution ocean targets when the pass goes idle.
        /// </summary>
        private RWTexture2D<float4> EnsureOceanCoastFieldTarget(int resolution)
        {
            int size = System.Math.Max(resolution, 2);
            if (oceanCoastFieldTex is null || oceanCoastFieldTex.Width != size ||
                oceanCoastFieldTex.Height != size)
            {
                oceanCoastFieldTex?.Dispose();
                oceanCoastFieldTex = Context!.CreateRWTexture2D<float4>(size, size);
            }
            return oceanCoastFieldTex;
        }

        /// <summary>
        /// Bakes the editable coastline wave-height curve into a 256x1 float texture for the
        /// ocean shader. The upload is skipped while the sampled curve signature is unchanged.
        /// Empty/null curves bake the identity 1.0 (matches OceanCurves.EvaluateCoastWaveFactor).
        /// </summary>
        private Texture2D<float4> EnsureOceanCoastWaveCurveLut(Curve? curve)
        {
            oceanCoastWaveCurveLut ??= Context!.CreateTexture2D<float4>(OceanCoastWaveCurveLutSize, 1);
            int signature = OceanCurves.CoastWaveSignature(curve);
            if (!oceanCoastWaveCurveLutValid || oceanCoastWaveCurveLutSignature != signature)
            {
                float4[] lut = new float4[OceanCoastWaveCurveLutSize];
                for (int i = 0; i < OceanCoastWaveCurveLutSize; i++)
                {
                    float x = i / (float)(OceanCoastWaveCurveLutSize - 1);
                    float factor = OceanCurves.EvaluateCoastWaveFactor(curve, x);
                    lut[i] = new float4(factor, factor, factor, 1f);
                }
                oceanCoastWaveCurveLut.SetData(lut);
                oceanCoastWaveCurveLutSignature = signature;
                oceanCoastWaveCurveLutValid = true;
            }
            return oceanCoastWaveCurveLut;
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
