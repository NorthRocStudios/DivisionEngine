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
using DivisionEngine.Components;
using DivisionEngine.Graphics;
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

            DivisionShader shader = GetShader(typeof(OceanSurfaceShader));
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

            float waveHeight = ocean.oceanWaveHeight * ocean.oceanWaveScale * seaState.AmplitudeScale;
            OceanGenera.EvaluateWaveAmplitudeBound(ocean.oceanWaveMinWavelength,
                ocean.oceanWaveMaxWavelength, ocean.oceanWaveCount, waveHeight, out float amplitudeBound);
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
            int dispatchWidth = texWidth;
            shader.Dispatch2D(shader.FindKernel("Execute"), dispatchWidth, texHeight);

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
