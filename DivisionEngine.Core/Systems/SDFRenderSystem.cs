//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Graphics;
using DivisionEngine.Components;
using DivisionEngine.Components.Lights;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Components.SDFs.Domains;
using DivisionEngine.Components.SDFs.Fractals;
using DivisionEngine.Components.SDFs.Primitives;
using DivisionEngine.Dsdf;
using DivisionEngine.MathLib;
using DivisionEngine.MathUtilities;
using DivisionEngine.Projects.Assets;
using DivisionEngine.Rendering;
using Environment = DivisionEngine.Components.Environment;

namespace DivisionEngine.Systems
{
    /// <summary>
    /// Critial system in charge of packaging world render information before each render cycle.
    /// </summary>
    public class SDFRenderSystem : SystemBase
    {
        public const float EPSILON = 0.0001f;

        /// <summary>
        /// When true (default), terrain grass whose blades cannot reach above the ocean surface is
        /// skipped while the ocean pass is enabled: the ocean pass overwrites those pixels anyway,
        /// so evaluating and shading the submerged blades is wasted work. Set false for diagnostics
        /// or worlds whose ocean pass is disabled. Exposed through the headless benchmark as
        /// <c>--underwater-grass on|off</c>.
        /// </summary>
        public static bool CullUnderwaterGrass = true;

        /// <summary>
        /// One prepared render packet. Each world owns its own packet; the renderer
        /// combines all enabled packets into a single frame.
        /// </summary>
        public sealed record RenderPacket(
            SDFWorldDTO WorldData,
            SDFObjectDTO[] Objects,
            SDFLightDTO[] Lights,
            FrameCamera? Camera);

        /// <summary>
        /// Identifies the world and entity behind one entry of the combined object array.
        /// Entity IDs are world-local, so the renderer cannot resolve a picked ID without it.
        /// </summary>
        public readonly record struct RenderObjectRef(World World, uint EntityId);

        /// <summary>
        /// Combined per-frame render packet for every enabled loaded world.
        /// </summary>
        public sealed class CombinedRenderData
        {
            public World? ActiveWorld { get; init; }
            public SDFWorldDTO WorldData { get; init; }
            public SDFObjectDTO[] Objects { get; init; } = [];
            public SDFLightDTO[] Lights { get; init; } = [];
            public RenderObjectRef[] ObjectRefs { get; init; } = [];
            /// <summary>
            /// Camera identity the packet's world data was gathered with. The render pipeline
            /// uses this exact identity for the frame's CTSS/post/ocean gates so the rendered
            /// image and its optics can never come from different cameras within one frame.
            /// </summary>
            public FrameCamera? Camera { get; init; }
        }

        private static readonly Dictionary<World, RenderPacket> packets = [];
        private static readonly Lock packetLock = new();

        /// <summary>
        /// Prepared settings for the world information.
        /// </summary>
        public static SDFWorldDTO PreparedWorldDTO { get; private set; }

        /// <summary>
        /// Prepared settings for all SDF objects in the world.
        /// </summary>
        public static SDFObjectDTO[] PreparedSDFObjectsDTO { get; private set; } = [];

        /// <summary>
        /// Prepared settings for all SDF lights in the world.
        /// </summary>
        public static SDFLightDTO[] PreparedLightsDTO { get; private set; } = [];

        /// <summary>
        /// Helper used to quickly get the world data in an allocated compute buffer.
        /// </summary>
        public static StructuredBuffer<SDFWorldDTO>? WorldDataBuffer { get; private set; }
        private static DivisionComputeContext? worldDataContext;

        /// <summary>
        /// Called right before the world is rendered to screen.
        /// </summary>
        public override void Render()
        {
            World? world = World ?? WorldContext.Current;
            if (world == null) return;

            FrameCamera? frameCamera = SelectFrameCamera(world);
            (SDFWorldDTO worldData, SDFObjectDTO[] objects, SDFLightDTO[] lights) =
                GetFullWorldSDFData(world, frameCamera);

            // Compatibility view for single-world callers/tests: the last world to render.
            PreparedWorldDTO = worldData;
            PreparedSDFObjectsDTO = objects;
            PreparedLightsDTO = lights;

            lock (packetLock) packets[world] = new RenderPacket(worldData, objects, lights, frameCamera);
        }

        /// <summary>Removes a world's prepared packet, e.g. when it is unloaded.</summary>
        public static void ForgetWorld(World world)
        {
            lock (packetLock) packets.Remove(world);
        }

        /// <summary>
        /// Publishes the combined frame to the compatibility fields read by editor panels
        /// and CLI diagnostics. Those fields describe what is actually on screen (the
        /// active world's camera/environment plus every enabled world's geometry), not
        /// whichever world happened to render last.
        /// </summary>
        public static void SetFrameView(CombinedRenderData combined)
        {
            PreparedWorldDTO = combined.WorldData;
            PreparedSDFObjectsDTO = combined.Objects;
            PreparedLightsDTO = combined.Lights;
        }

        /// <summary>
        /// Concatenates the prepared packets of every enabled loaded world. The active/
        /// first world supplies camera and environment; all worlds contribute objects and
        /// lights.
        /// </summary>
        public static CombinedRenderData GetCombinedRenderData()
        {
            PruneStalePackets();

            List<World> worlds = [];
            WorldManager.CollectWorlds(worlds);

            List<(World World, RenderPacket Packet)> available = [];
            lock (packetLock)
            {
                foreach (World world in worlds)
                    if (packets.TryGetValue(world, out RenderPacket? packet))
                        available.Add((world, packet));
            }

            if (available.Count == 0) return new CombinedRenderData();

            World? active = WorldManager.CurrentWorld;
            (World World, RenderPacket Packet) source = available.FirstOrDefault(entry =>
                ReferenceEquals(entry.World, active));
            if (source.Packet == null) source = available[0];

            int objectCount = 0;
            int lightCount = 0;
            foreach (var entry in available)
            {
                objectCount += entry.Packet.Objects.Length;
                lightCount += entry.Packet.Lights.Length;
            }

            SDFObjectDTO[] objects = new SDFObjectDTO[objectCount];
            RenderObjectRef[] refs = new RenderObjectRef[objectCount];
            if (lightCount == 0) lightCount = 1; // shader buffers cannot be empty
            SDFLightDTO[] lights = new SDFLightDTO[lightCount];

            int objectOffset = 0;
            int lightOffset = 0;
            foreach (var entry in available)
            {
                entry.Packet.Objects.CopyTo(objects, objectOffset);
                for (int i = 0; i < entry.Packet.Objects.Length; i++)
                    refs[objectOffset + i] = new RenderObjectRef(entry.World, entry.Packet.Objects[i].entityID);
                objectOffset += entry.Packet.Objects.Length;

                entry.Packet.Lights.CopyTo(lights, lightOffset);
                lightOffset += entry.Packet.Lights.Length;
            }

            if (lightOffset == 0)
            {
                lights[0] = new SDFLightDTO
                {
                    position = float3.zero,
                    rotation = Quaternion.Identity,
                    type = 0,
                    color = ColorPalette.Magenta,
                    intensity = 0f,
                };
            }

            return new CombinedRenderData
            {
                ActiveWorld = source.World,
                WorldData = source.Packet.WorldData,
                Objects = objects,
                Lights = lights,
                ObjectRefs = refs,
                Camera = source.Packet.Camera,
            };
        }

        /// <summary>
        /// Drops packets for worlds that legacy/tool code replaced without unloading. They
        /// can never render again and their arrays would otherwise accumulate for the whole
        /// process lifetime.
        /// </summary>
        private static void PruneStalePackets()
        {
            lock (packetLock)
            {
                List<World> stale = [];
                foreach (World world in packets.Keys)
                {
                    if (WorldManager.IsWorldLoaded(world) ||
                        ReferenceEquals(world, WorldManager.CurrentWorld)) continue;
                    stale.Add(world);
                }

                foreach (World world in stale) packets.Remove(world);
            }
        }

        /// <summary>
        /// The single camera identity a frame renders with. <see cref="ViewTransform"/> and
        /// <see cref="ViewCamera"/> supply the ray origin/basis; <see cref="SettingsTransform"/>,
        /// <see cref="SettingsCamera"/> and <see cref="PostProcess"/> supply clip planes, FOV,
        /// ray-step limits, CTSS/anti-aliasing and post-processing. They are the same entity
        /// except in the editor's editing view, where the free-flying editor camera supplies
        /// the view while the enabled scene camera supplies the optics it previews.
        /// </summary>
        public readonly record struct FrameCamera(
            World World,
            uint ViewEntityId,
            Transform ViewTransform,
            Camera ViewCamera,
            uint SettingsEntityId,
            Transform? SettingsTransform,
            Camera SettingsCamera,
            PostProcessing? PostProcess,
            bool IsEditorView)
        {
            /// <summary>
            /// True when the view camera was enabled and marked active when the identity was
            /// resolved. Frozen with the selection so a mid-frame toggle cannot change gates.
            /// </summary>
            public bool ViewIsActive { get; init; }
        }

        /// <summary>
        /// True when <paramref name="entityId"/> is the editor's dedicated view camera. The
        /// editor camera is identified by its fixed id or its <see cref="EditorCamera"/>
        /// component, matching how the editor camera system and the renderer treat it.
        /// </summary>
        public static bool IsEditorCamera(World world, uint entityId)
            => entityId == EditorCamera.EditorCameraId || world.HasComponent<EditorCamera>(entityId);

        /// <summary>
        /// Resolves the frame's render camera once. This is the shared selection used by the
        /// SDF packet, the render pipeline (CTSS, post, ocean, TAA jitter), DOF autofocus,
        /// terrain streaming and editor picking/gizmo ray math so every consumer sees the
        /// same camera identity:
        /// <list type="bullet">
        /// <item>The view camera is the best enabled active scene camera (preferring one
        /// carrying <see cref="Player"/>, then one with <see cref="PostProcessing"/>), else
        /// the active editor camera, else the best enabled scene camera, else the enabled
        /// editor camera.</item>
        /// <item>The settings camera is the view camera when that is a scene camera. In the
        /// editor's editing view (the view camera is the editor camera) it is the best enabled
        /// scene camera, falling back to the editor camera when the scene has no camera.</item>
        /// </list>
        /// Disabled entities are never selected. Returns null when no enabled camera with a
        /// transform exists.
        /// </summary>
        public static FrameCamera? SelectFrameCamera(World? world)
        {
            if (world is null) return null;

            uint bestSceneId = 0, bestActiveSceneId = 0, bestEditorId = 0, bestActiveEditorId = 0;
            Transform? bestSceneTransform = null, bestActiveSceneTransform = null;
            Transform? bestEditorTransform = null, bestActiveEditorTransform = null;
            Camera? bestSceneCamera = null, bestActiveSceneCamera = null;
            Camera? bestEditorCamera = null, bestActiveEditorCamera = null;
            PostProcessing? bestScenePost = null;
            int bestSceneRank = int.MaxValue;
            int bestActiveSceneRank = int.MaxValue;

            foreach ((uint id, Transform transform, Camera camera) in world.QueryData<Transform, Camera>())
            {
                if (!world.IsEntityEnabled(id)) continue;

                if (IsEditorCamera(world, id))
                {
                    if (bestEditorId == 0)
                    {
                        bestEditorId = id;
                        bestEditorTransform = transform;
                        bestEditorCamera = camera;
                    }
                    if (camera.isActive && bestActiveEditorId == 0)
                    {
                        bestActiveEditorId = id;
                        bestActiveEditorTransform = transform;
                        bestActiveEditorCamera = camera;
                    }
                    continue;
                }

                PostProcessing? post = world.GetComponent<PostProcessing>(id);
                int rank = SceneCameraRank(world, id, camera, post);
                if (rank < bestSceneRank)
                {
                    bestSceneRank = rank;
                    bestSceneId = id;
                    bestSceneTransform = transform;
                    bestSceneCamera = camera;
                    bestScenePost = post;
                }
                if (camera.isActive && rank < bestActiveSceneRank)
                {
                    bestActiveSceneRank = rank;
                    bestActiveSceneId = id;
                    bestActiveSceneTransform = transform;
                    bestActiveSceneCamera = camera;
                }
            }

            // The active scene camera is the gameplay view. In the editor's editing view
            // EditorCameraSystem deactivates scene cameras and activates the editor camera,
            // so the active editor camera is the view. When nothing is active (headless
            // scenes with no editor camera system), fall back to the best enabled scene
            // camera and finally the editor camera.
            uint viewId;
            Transform viewTransform;
            Camera viewCamera;
            if (bestActiveSceneCamera is not null)
            {
                viewId = bestActiveSceneId;
                viewTransform = bestActiveSceneTransform!;
                viewCamera = bestActiveSceneCamera;
            }
            else if (bestActiveEditorCamera is not null)
            {
                viewId = bestActiveEditorId;
                viewTransform = bestActiveEditorTransform!;
                viewCamera = bestActiveEditorCamera;
            }
            else if (bestSceneCamera is not null)
            {
                viewId = bestSceneId;
                viewTransform = bestSceneTransform!;
                viewCamera = bestSceneCamera;
            }
            else if (bestEditorCamera is not null)
            {
                viewId = bestEditorId;
                viewTransform = bestEditorTransform!;
                viewCamera = bestEditorCamera;
            }
            else
            {
                return null;
            }

            if (!IsEditorCamera(world, viewId))
            {
                PostProcessing? viewPost = world.GetComponent<PostProcessing>(viewId);
                return new FrameCamera(world, viewId, viewTransform, viewCamera,
                    viewId, viewTransform, viewCamera, viewPost, IsEditorView: false)
                {
                    ViewIsActive = viewCamera.isActive,
                };
            }

            // Editor view: optics and post settings come from the enabled scene camera being
            // previewed; with no enabled scene camera the editor camera's own settings are used.
            if (bestSceneCamera is not null)
            {
                return new FrameCamera(world, viewId, viewTransform, viewCamera,
                    bestSceneId, bestSceneTransform, bestSceneCamera, bestScenePost, IsEditorView: true)
                {
                    ViewIsActive = viewCamera.isActive,
                };
            }
            return new FrameCamera(world, viewId, viewTransform, viewCamera,
                viewId, viewTransform, viewCamera, world.GetComponent<PostProcessing>(viewId),
                IsEditorView: true)
            {
                ViewIsActive = viewCamera.isActive,
            };
        }

        /// <summary>
        /// Preference order for scene cameras: active with Player controls and post-processing,
        /// active with Player, active with post-processing, any active, then the same order for
        /// inactive cameras. Lower is better; the first camera in query order wins ties.
        /// </summary>
        private static int SceneCameraRank(World world, uint id, Camera camera, PostProcessing? post)
        {
            bool player = world.HasComponent<Player>(id);
            bool hasPost = post is not null;
            int order = player ? (hasPost ? 0 : 1) : (hasPost ? 2 : 3);
            return camera.isActive ? order : order + 4;
        }

        /// <summary>
        /// Translates the world to a GPU-relevant format.
        /// </summary>
        /// <returns>ECS world information as data buffers</returns>
        public static (SDFWorldDTO, SDFObjectDTO[], SDFLightDTO[]) GetFullWorldSDFData()
        {
            World? world = WorldContext.Current ?? WorldManager.CurrentWorld
                ?? throw new InvalidOperationException("No world is available to prepare render data.");
            return GetFullWorldSDFData(world);
        }

        /// <summary>
        /// Translates one specific world to a GPU-relevant format, regardless of which
        /// world is currently active in the editor.
        /// </summary>
        public static (SDFWorldDTO, SDFObjectDTO[], SDFLightDTO[]) GetFullWorldSDFData(World world)
            => GetFullWorldSDFData(world, SelectFrameCamera(world));

        /// <summary>
        /// Translates one specific world using an already-resolved camera identity.
        /// </summary>
        private static (SDFWorldDTO, SDFObjectDTO[], SDFLightDTO[]) GetFullWorldSDFData(
            World world, FrameCamera? resolvedCamera)
        {
            using WorldContext.Scope scope = WorldContext.Enter(world);

            SDFWorldDTO worldData = new SDFWorldDTO();
            List<SDFObjectDTO> sdfObjects = [];
            List<SDFLightDTO> sdfLights = [];

            // Visual clock: the renderer's frame clock, not the simulation clock. Simulation
            // time stops while the engine is stopped or paused, but wind, ocean, foam and other
            // time-driven shading must keep animating in the editor and on pause screens.
            worldData.time = (float)RenderPipeline.Time;

            // The frame's single camera identity (shared with the render pipeline, terrain
            // streaming, DOF and editor picking). The view camera supplies origin/basis; the
            // settings camera supplies clip planes, FOV and ray steps. In the editor's editing
            // view the editor camera is the view and an enabled scene camera supplies the
            // optics it previews; with no enabled scene camera the editor camera's settings
            // are the fallback so a deleted/switched-off camera never leaves zero clip planes.
            if (resolvedCamera is { } frameCamera)
            {
                Transform view = frameCamera.ViewTransform;
                worldData.cameraOrigin = view.position;
                worldData.camForward = view.Forward;
                worldData.camRight = view.Right;
                worldData.camUp = view.Up;

                Camera settings = frameCamera.SettingsCamera;
                worldData.nearPlane = settings.nearClip;
                worldData.farPlane = settings.farClip;
                worldData.camScreenDist = CameraSystem.FovToScreenDistance(settings);
                worldData.maxRaySteps = settings.maxRaySteps;
                worldData.maxShadowRaySteps = settings.maxShadowRaySteps;
            }

            // Gather post-process data
            foreach (var (cameraId, postProcess) in W.QueryData<PostProcessing>())
            {
                if (!W.IsEntityEnabled(cameraId)) continue;

                if (cameraId != EditorCamera.EditorCameraId)
                {
                    worldData.enableAces = postProcess.enableAcesTonemapper ? 1 : 0;
                }
            }

            // Gather environment data
            foreach (var (id, environment) in W.QueryData<Environment>())
            {
                if (!W.IsEntityEnabled(id)) continue;

                worldData.skyColor = environment.skyColor;
                worldData.bottomSkyColor = environment.bottomSkyColor;
                worldData.middleSkyColor = environment.middleSkyColor;
                worldData.topSkyColor = environment.topSkyColor;
                worldData.hdriTexMetaID = string.IsNullOrEmpty(environment.hdriMap.ID)
                    ? -1
                    : TextureSystem.GetTextureMetadataIndex(environment.hdriMap.ID);
                worldData.ambientStrength = environment.ambientStrength;
                worldData.mainLightDir = new float3(1, 0, 0);
                worldData.skyType = (int)environment.skyType;
                worldData.skyIntensity = environment.skyIntensity;

                // Procedural (physically based) sky
                worldData.planetRadius = environment.planetRadius;
                worldData.atmosphereHeight = environment.atmosphereHeight;
                worldData.atmosphereDensity = environment.atmosphereDensity;
                worldData.atmosphereExposure = environment.atmosphereExposure;
                worldData.mieAnisotropy = environment.mieAnisotropy;
                worldData.sunDiscSize = environment.sunDiscSize;
                worldData.sunFalloff = environment.sunFalloff;
                worldData.sunIntensity = environment.sunIntensity;
                worldData.sunColor = environment.sunColor;
                // Wind
                worldData.windDirection = environment.windDirection;
                worldData.windStrength = environment.windStrength;
                break; // Use first environment
            }


            // Gather water data. Only the ocean pass that runs after the SDF pass can overwrite
            // submerged grass, so the flag is set only when that pass is enabled on this world.
            worldData.waterLevel = 0f;
            worldData.waterEnabled = 0;
            foreach (var (id, ocean) in W.QueryData<OceanSettings>())
            {
                if (!W.IsEntityEnabled(id)) continue;
                if (ocean.oceanEnabled && CullUnderwaterGrass)
                {
                    worldData.waterLevel = ocean.oceanLevel;
                    worldData.waterEnabled = 1;
                }
                break; // Use first ocean component
            }

            // Gather and transform all lights
            foreach (var (id, transform) in W.QueryData<Transform>())
            {
                // A switched-off entity's lights are off.
                if (!W.IsEntityEnabled(id)) continue;

                // Setup
                SDFLightDTO curLight = new SDFLightDTO
                {
                    position = transform.position,
                    rotation = transform.rotation,
                };

                // Lights
                if (W.HasComponent<DirectionalLight>(id))
                {
                    DirectionalLight light = W.GetComponent<DirectionalLight>(id)!;
                    curLight.type = 0;
                    curLight.color = light.color;
                    curLight.intensity = light.intensity;
                    sdfLights.Add(curLight);
                }
                else if (W.HasComponent<PointLight>(id))
                {
                    PointLight light = W.GetComponent<PointLight>(id)!;
                    curLight.type = 1;
                    curLight.color = light.color;
                    curLight.intensity = light.intensity;
                    curLight.radius = light.radius;
                    sdfLights.Add(curLight);
                }
                else if (W.HasComponent<AreaLight>(id))
                {
                    AreaLight light = W.GetComponent<AreaLight>(id)!;
                    curLight.type = light.shape == AreaLight.LightShape.Rectangle ? 3 : 2;
                    curLight.color = light.color;
                    curLight.intensity = light.intensity;
                    curLight.radius = light.radius;
                    // The shader works with half extents, matching how it samples the
                    // rectangle around its centre.
                    curLight.size = new float2(math.max(light.size.x, 1e-4f) * 0.5f,
                        math.max(light.size.y, 1e-4f) * 0.5f);
                    curLight.range = light.range;
                    curLight.epsilon = math.clamp(light.epsilon, 0.01f, 0.5f);
                    curLight.samples = math.clamp(light.samples, 1, 64);
                    sdfLights.Add(curLight);
                }

                // Space to add more lights in the future
            }

            // Create default sun light if no lights exits, to prevent a crash
            if (sdfLights.Count < 1)
            {
                sdfLights.Add(new SDFLightDTO
                {
                    position = new float3(0f, 0f, 0f),
                    rotation = Quaternion.Identity,
                    type = 0,
                    color = ColorPalette.Magenta,
                    intensity = 0f,
                });
            }

            // Calculate main light direction
            for (int i = 0; i < sdfLights.Count; i++)
            {
                if (sdfLights[i].type == 0)
                {
                    worldData.mainLightDir = sdfLights[i].rotation.RotateVector(new float3(0, 0, -1)).Normalize();
                    break;
                }
            }

            // Gather and transform all SDFs and effects
            foreach (var (id, transform) in W.QueryData<Transform>())
            {
                // A switched-off entity is invisible until it is enabled again.
                if (!W.IsEntityEnabled(id)) continue;

                // Setup
                SDFObjectDTO curSDF = new SDFObjectDTO
                {
                    entityID = id,
                    type = -1,
                    position = transform.position,
                    rotation = transform.rotation,
                    scaling = new float3(
                        math.max(1f / transform.scaling.x, EPSILON),
                        math.max(1f / transform.scaling.y, EPSILON),
                        math.max(1f / transform.scaling.z, EPSILON)),
                    color = new float4(1f, 0f, 1f, 1f), // Default render color if no material active
                    stepBias = 1f,
                    // Air-like IOR by default. Refraction divides by this value, so a
                    // zero default would turn every ray that leaves a refractive object
                    // into total internal reflection (and render the world behind the
                    // glass black) for objects that have no SDFMaterial.
                    ior = 1f,

                    // Shadows
                    shadowType = 1,
                    shadowEffects = new int2(1, 1),
                    shadowDistances = new float3(0f, 100f, 40f),
                    // No emission until a material supplies it; -1 keeps an object with no
                    // SDFMaterial from sampling texture 0 as its emissive map.
                    emissionTexMetaID = -1,
                };

                // 1/max(scaling): the world-distance multiplier ObjectSDF needs. scaling is
                // already clamped to >= EPSILON above, so the reciprocal is finite.
                curSDF.distanceScale = 1f / math.max(curSDF.scaling.x,
                    math.max(curSDF.scaling.y, curSDF.scaling.z));

                // Effects
                if (W.HasComponent<Shadows>(id))
                {
                    Shadows shadows = W.GetComponent<Shadows>(id)!;
                    curSDF.shadowType = (int)shadows.shadowStyle;
                    curSDF.shadowEffects = new int2(
                        shadows.shadowCaster ? 1 : 0,
                        shadows.shadowReceiver ? 1 : 0);
                    curSDF.shadowDistances = new float3(shadows.minDistance, shadows.maxDistance, shadows.penumbraDistance);
                }
                if (W.HasComponent<Reflections>(id))
                {
                    Reflections reflect = W.GetComponent<Reflections>(id)!;
                    if (reflect.hasReflections) curSDF.hasReflection = 1;
                    else curSDF.hasReflection = 0;
                    if (reflect.reflectionShadows) curSDF.reflectionShadows = 1;
                    else curSDF.reflectionShadows = 0;
                    curSDF.reflectRayStepFalloff = reflect.rayStepsFalloff;
                    curSDF.reflectionMaxBounces = reflect.maxBounces;
                }
                if (W.HasComponent<Refractions>(id))
                {
                    Refractions refract = W.GetComponent<Refractions>(id)!;
                    if (refract.hasRefractions) curSDF.hasRefraction = 1;
                    else curSDF.hasRefraction = 0;
                    curSDF.absorptionColor = refract.absorptionColor;
                    curSDF.absorptionDistance = math.max(refract.absorptionDistance, 0.001f);
                    curSDF.refractionMaxSteps = refract.maxRaySteps;
                }

                // Material
                if (W.HasComponent<SDFMaterial>(id))
                {
                    SDFMaterial mat = W.GetComponent<SDFMaterial>(id)!;

                    // Textures
                    curSDF.albedoTexMetaID = GetTexMetaID(mat.albedoMap);
                    curSDF.normalTexMetaID = GetTexMetaID(mat.normalMap);
                    curSDF.normalStrength = mat.normalStrength;
                    curSDF.roughTexMetaID = GetTexMetaID(mat.roughnessMap);
                    curSDF.metalTexMetaID = GetTexMetaID(mat.metallicMap);
                    curSDF.emissionTexMetaID = GetTexMetaID(mat.emissiveMap);
                    curSDF.emissionStrength = mat.emissionStrength;
                    curSDF.texTilingOffset = new float4(mat.uvScale.x, mat.uvScale.y, mat.uvOffset.x, mat.uvOffset.y);
                    curSDF.triplanarBlend = mat.triplanarBlend;

                    // Material properties
                    curSDF.color = mat.albedoColor;
                    curSDF.metallic = mat.metallic;
                    curSDF.roughness = mat.roughness;
                    curSDF.specular = mat.specular;
                    curSDF.ior = mat.ior;
                    curSDF.aoValues = new float3(mat.ambientOcclusion, mat.ambientRange, mat.ambientFalloff);
                    curSDF.reflectance = mat.reflectance;
                    curSDF.reflectionCutoff = math.clamp(mat.reflectionCutoff, 0f, 1f);
                    curSDF.stepBias = mat.stepBias;

                    // Precalculate material values
                    float s2016 = 0.16f * mat.specular * mat.specular;
                    float3 f0 = new float3(s2016, s2016, s2016);
                    curSDF.f0_reflectance = new float3(
                        math.lerp(f0.x, mat.albedoColor.x, mat.metallic),
                        math.lerp(f0.y, mat.albedoColor.y, mat.metallic),
                        math.lerp(f0.z, mat.albedoColor.z, mat.metallic));
                    if (curSDF.hasRefraction == 1) curSDF.f0_dielectric = math.pow((mat.ior - 1.0f) / (mat.ior + 1.0f), 2.0f);
                }

                // SDF Objects
                if (W.HasComponent<SDFSphere>(id)) // Check sphere primitive
                {
                    SDFSphere sphere = W.GetComponent<SDFSphere>(id)!;
                    curSDF.type = 0; // Sphere type
                    curSDF.parameters = new float4(sphere.radius, 0f, 0f, 0f);
                    curSDF.bounds = Bounds(curSDF.position, sphere.radius, transform.scaling);
                    sdfObjects.Add(curSDF);
                }
                if (W.HasComponent<SDFBox>(id)) // Check box primitive
                {
                    SDFBox box = W.GetComponent<SDFBox>(id)!;
                    curSDF.type = 1; // Box type
                    curSDF.parameters = new float4(box.size.x, box.size.y, box.size.z, 0f);
                    curSDF.bounds = Bounds(curSDF.position, math.sqrt(box.size.x * box.size.x + box.size.y * box.size.y + box.size.z * box.size.z), transform.scaling);
                    sdfObjects.Add(curSDF);
                }
                if (W.HasComponent<SDFRoundedBox>(id)) // Check rounded box primitive
                {
                    SDFRoundedBox roundedBox = W.GetComponent<SDFRoundedBox>(id)!;
                    curSDF.type = 2; // Rounded box type
                    curSDF.parameters = new float4(roundedBox.size.x, roundedBox.size.y, roundedBox.size.z, roundedBox.bevel);
                    curSDF.bounds = Bounds(curSDF.position, math.sqrt(roundedBox.size.x * roundedBox.size.x + roundedBox.size.y * roundedBox.size.y + roundedBox.size.z * roundedBox.size.z) + roundedBox.bevel, transform.scaling);
                    sdfObjects.Add(curSDF);
                }
                if (W.HasComponent<SDFTorus>(id)) // Check torus primitive
                {
                    SDFTorus torus = W.GetComponent<SDFTorus>(id)!;
                    curSDF.type = 3; // Torus type
                    curSDF.parameters = new float4(torus.wholeRadius, torus.ringRadius, 0f, 0f);
                    curSDF.bounds = Bounds(curSDF.position, torus.wholeRadius + torus.ringRadius, transform.scaling);
                    sdfObjects.Add(curSDF);
                }
                if (W.HasComponent<SDFPyramid>(id)) // Check pyramid primitive
                {
                    SDFPyramid pyramid = W.GetComponent<SDFPyramid>(id)!;
                    curSDF.type = 4; // Pyramid type
                    curSDF.parameters = new float4(pyramid.height, 0f, 0f, 0f);
                    curSDF.bounds = Bounds(curSDF.position, pyramid.height + 1f, transform.scaling);
                    sdfObjects.Add(curSDF);
                }
                if (W.HasComponent<SDFPlane>(id)) // Check plane primitive
                {
                    SDFPlane plane = W.GetComponent<SDFPlane>(id)!;
                    curSDF.type = 5; // Plane type
                    curSDF.parameters = new float4(plane.normal.x, plane.normal.y, plane.normal.z, plane.height);
                    curSDF.bounds = Bounds(curSDF.position, 1e9f, transform.scaling);
                    sdfObjects.Add(curSDF);
                }
                if (W.HasComponent<SDFCylinder>(id)) // Check cylinder primitive
                {
                    SDFCylinder cylinder = W.GetComponent<SDFCylinder>(id)!;
                    curSDF.type = 6; // Cylinder type
                    curSDF.parameters = new float4(cylinder.radius, cylinder.height, 0f, 0f);
                    curSDF.bounds = Bounds(curSDF.position, math.sqrt(cylinder.radius * cylinder.radius + cylinder.height * cylinder.height), transform.scaling);
                    sdfObjects.Add(curSDF);
                }
                if (W.HasComponent<SDFCapsule>(id)) // Check capsule primitive
                {
                    SDFCapsule capsule = W.GetComponent<SDFCapsule>(id)!;
                    curSDF.type = 7; // Capsule type
                    curSDF.parameters = new float4(capsule.radius, capsule.height, 0f, 0f);
                    curSDF.bounds = Bounds(curSDF.position, capsule.radius + capsule.height, transform.scaling);
                    sdfObjects.Add(curSDF);
                }
                if (W.HasComponent<SDFCone>(id)) // Check cone primitive
                {
                    SDFCone cone = W.GetComponent<SDFCone>(id)!;
                    curSDF.type = 8; // Cone type
                    curSDF.parameters = new float4(cone.cone.x, cone.cone.y, cone.height, 0f);
                    curSDF.bounds = Bounds(curSDF.position, math.max(cone.height, cone.cone.x) * 1.5f, transform.scaling);
                    sdfObjects.Add(curSDF);
                }
                if (W.HasComponent<SDFEllipsoid>(id)) // Check ellipsoid primitive
                {
                    SDFEllipsoid ellipsoid = W.GetComponent<SDFEllipsoid>(id)!;
                    curSDF.type = 13; // Ellipsoid type
                    curSDF.parameters = new float4(ellipsoid.radii.x, ellipsoid.radii.y, ellipsoid.radii.z, 0f);
                    curSDF.bounds = Bounds(curSDF.position,
                        math.max(ellipsoid.radii.x, math.max(ellipsoid.radii.y, ellipsoid.radii.z)),
                        transform.scaling);
                    sdfObjects.Add(curSDF);
                }
                if (W.HasComponent<SDFHexPrism>(id)) // Check hexagonal prism primitive
                {
                    SDFHexPrism prism = W.GetComponent<SDFHexPrism>(id)!;
                    curSDF.type = 14; // Hex prism type
                    curSDF.parameters = new float4(prism.radius, prism.height, 0f, 0f);
                    curSDF.bounds = Bounds(curSDF.position,
                        math.sqrt(prism.radius * prism.radius + prism.height * prism.height),
                        transform.scaling);
                    sdfObjects.Add(curSDF);
                }
                if (W.HasComponent<SDFLink>(id)) // Check chain-link primitive
                {
                    SDFLink link = W.GetComponent<SDFLink>(id)!;
                    curSDF.type = 15; // Link type
                    curSDF.parameters = new float4(link.length, link.radius1, link.radius2, 0f);
                    curSDF.bounds = Bounds(curSDF.position,
                        link.length + link.radius1 + link.radius2, transform.scaling);
                    sdfObjects.Add(curSDF);
                }

                // DSDF model instances. The flattened graph lives in shared GPU tables;
                // the object only carries the offsets and the declared bounds.
                if (W.HasComponent<DSDFInstance>(id))
                {
                    DSDFInstance instance = W.GetComponent<DSDFInstance>(id)!;
                    if (DsdfScenePrograms.TryGet(instance.asset.ID, out DsdfSceneProgram? program) &&
                        program != null)
                    {
                        curSDF.type = 16; // DSDF graph
                        // parameters.x carries the conservative program certification bits
                        // (see DsdfCertification), read by the scene shader's exact-field
                        // fast paths. The rest of parameters is unused for type 16.
                        curSDF.parameters = new float4(program.Flags, 0f, 0f, 0f);
                        curSDF.dsdfInstructionOffset = program.InstructionOffset;
                        curSDF.dsdfInstructionCount = program.InstructionCount;
                        curSDF.dsdfChainOffset = program.ChainOffset;
                        curSDF.dsdfMaterialOffset = program.MaterialOffset;
                        curSDF.dsdfMaterialCount = program.MaterialCount;
                        curSDF.dsdfLeafWord = -1;
                        curSDF.dsdfLeafBoundOffset = program.LeafBoundOffset;
                        curSDF.dsdfLeafBoundCount = program.LeafBoundCount;
                        curSDF.dsdfUnionOffset = program.UnionLeafOffset;
                        curSDF.dsdfUnionCount = program.UnionLeafCount;
                        curSDF.dsdfDistanceOffset = program.DistanceInstructionOffset;
                        curSDF.dsdfDistanceCount = program.DistanceInstructionCount;
                        curSDF.dsdfSpineOffset = program.SpineOffset;
                        curSDF.dsdfSpineStageCount = program.SpineStageCount;
                        curSDF.dsdfSubBoundOffset = program.SubBoundOffset;
                        curSDF.dsdfSubBoundCount = program.SubBoundCount;
                        curSDF.bounds = DsdfBounds(position: curSDF.position, program.Bounds,
                            transform.rotation, transform.scaling);

                        // A DSDF object is only refractive when one of its surface
                        // materials actually transmits light. Per-hit material resolution
                        // refines this further for models that mix glass and opaque parts.
                        if (curSDF.hasRefraction == 1 &&
                            !(program.Asset.Document?.Materials.Exists(material =>
                                material.Transmission > 0.001f) ?? false))
                            curSDF.hasRefraction = 0;

                        sdfObjects.Add(curSDF);
                    }
                }

                // Fractals
                if (W.HasComponent<SDFMandelbulb>(id))
                {
                    SDFMandelbulb mandelbulb = W.GetComponent<SDFMandelbulb>(id)!;
                    curSDF.type = 10; // Mandelbulb type
                    curSDF.parameters = new float4(mandelbulb.power, mandelbulb.iterations, mandelbulb.bailout, 0f);
                    curSDF.bounds = Bounds(curSDF.position, 1.4f, transform.scaling);
                    sdfObjects.Add(curSDF);
                }
                if (W.HasComponent<SDFMengerSponge>(id))
                {
                    SDFMengerSponge sponge = W.GetComponent<SDFMengerSponge>(id)!;
                    curSDF.type = 11; // Menger sponge type
                    curSDF.parameters = new float4(sponge.size, sponge.holeScale, sponge.iterations, 0f);
                    curSDF.bounds = Bounds(curSDF.position, sponge.size * 1.732f, transform.scaling);
                    sdfObjects.Add(curSDF);
                }
                if (W.HasComponent<SDFMandelbox>(id))
                {
                    SDFMandelbox mandelbox = W.GetComponent<SDFMandelbox>(id)!;
                    curSDF.type = 12; // Mandelbox type
                    curSDF.parameters = new float4(mandelbox.scale, mandelbox.minRadius, mandelbox.foldLimit, mandelbox.iterations);
                    curSDF.bounds = Bounds(curSDF.position, 8f, transform.scaling);
                    sdfObjects.Add(curSDF);
                }

                // Terrains
                if (W.HasComponent<SDFTerrain>(id))
                {
                    SDFTerrain terrain = W.GetComponent<SDFTerrain>(id)!;
                    curSDF.type = 9;
                    curSDF.terrainDataIndex = TerrainSystem.GetTerrainMetadataIndex(world, id);
                    curSDF.parameters = new float4(terrain.size, terrain.height, terrain.frequency, terrain.heightmapSize);
                    curSDF.bounds = Bounds(curSDF.position, 1e9f, transform.scaling);

                    // A terrain material owns the terrain's shading. Its ground layer is
                    // also published as the object material so paths that treat a terrain
                    // like any other object (object tinting) still get a sensible color
                    // instead of the default magenta.
                    if (W.HasComponent<SDFTerrainMaterial>(id))
                    {
                        SDFTerrainMaterial terrainMaterial = W.GetComponent<SDFTerrainMaterial>(id)!;
                        curSDF.color = terrainMaterial.groundColor;
                        curSDF.roughness = terrainMaterial.groundRoughness;
                        curSDF.metallic = 0f;
                        curSDF.albedoTexMetaID = GetTexMetaID(terrainMaterial.groundAlbedoMap);
                        // Generic object shading (reflected/refracted views)
                        // samples texTilingOffset the same way a material does: world units
                        // per texture repeat.
                        curSDF.texTilingOffset = new float4(terrainMaterial.groundTiling,
                            terrainMaterial.groundTiling, 0f, 0f);
                    }
                    sdfObjects.Add(curSDF);
                }

                // Space to find more SDF objects in the future
            }

            ApplyDomainRepetition(world, sdfObjects);

            return (worldData, sdfObjects.ToArray(), sdfLights.ToArray());
        }

        /// <summary>
        /// Builds the world-space bounding sphere used to skip objects during ray marching.
        /// </summary>
        private static float4 Bounds(float3 position, float radius, float3 scaling)
        {
            float maxScale = math.max(scaling.x, math.max(scaling.y, scaling.z));
            return new float4(position.x, position.y, position.z, radius * maxScale * 1.05f + 0.01f);
        }

        /// <summary>
        /// Builds the world-space bounding sphere for a DSDF instance. The declared AABB is
        /// in the model's local space; it is rotated and scaled into the entity's space.
        /// Models without bounds use a huge sphere so they are never culled.
        /// </summary>
        private static float4 DsdfBounds(float3 position, DsdfBounds? bounds, float4 rotation,
            float3 scaling)
        {
            if (bounds is null || !bounds.IsFinite || !bounds.IsOrdered)
                return new float4(position.x, position.y, position.z, 1e9f);

            float3 localCenter = new(
                (bounds.Min.x + bounds.Max.x) * 0.5f,
                (bounds.Min.y + bounds.Max.y) * 0.5f,
                (bounds.Min.z + bounds.Max.z) * 0.5f);
            float dx = bounds.Max.x - bounds.Min.x;
            float dy = bounds.Max.y - bounds.Min.y;
            float dz = bounds.Max.z - bounds.Min.z;
            float radius = 0.5f * math.sqrt(dx * dx + dy * dy + dz * dz);
            float3 worldCenter = position + rotation.RotateVector(new float3(
                localCenter.x * scaling.x,
                localCenter.y * scaling.y,
                localCenter.z * scaling.z));
            float maxScale = math.max(scaling.x, math.max(scaling.y, scaling.z));
            return new float4(worldCenter.x, worldCenter.y, worldCenter.z,
                radius * maxScale * 1.05f + 0.01f);
        }

        private const float RepetitionInfiniteRadius = 1e9f;
        private const float RepetitionBoxMode = 1f;
        private const float RepetitionRotationalMode = 2f;

        /// <summary>
        /// Encodes the generic repetition components into the packed objects and widens
        /// their culling bounds to cover every copy. The fold itself happens in the shader
        /// (the local query point is wrapped into one cell); this pass keeps the ray
        /// candidate mask and shadow/AO bounds from clipping copies beyond the base shape.
        /// </summary>
        private static void ApplyDomainRepetition(World world, List<SDFObjectDTO> objects)
        {
            for (int i = 0; i < objects.Count; i++)
            {
                SDFObjectDTO obj = objects[i];

                // Terrain reads its heightfield in local space and a plane is already
                // infinite, so repeating either in local space is meaningless.
                if (obj.type == 9 || obj.type == 5) continue;

                SDFBoxRepeat? box = world.GetComponent<SDFBoxRepeat>(obj.entityID);
                SDFRotationalRepeat? rotational = world.GetComponent<SDFRotationalRepeat>(obj.entityID);
                if (box == null && rotational == null) continue;

                // Pre-repetition world sphere radius: bounds.w is widened below, but the
                // refraction interior march must still step across one glass copy.
                float singleWorldRadius = obj.bounds.w;
                float3 localCenter = obj.rotation.InverseRotateVector(obj.bounds.xyz - obj.position) * obj.scaling;
                float maxWorldScale = 1f / math.max(
                    math.min(obj.scaling.x, math.min(obj.scaling.y, obj.scaling.z)), EPSILON);
                float localRadius = math.max(singleWorldRadius - 0.01f, 0f) / (1.05f * maxWorldScale);

                // Box repetition wins when both components are present; the rotation is
                // ignored rather than silently composing the two folds.
                if (box != null)
                {
                    float3 spacing = new(
                        RepetitionSpacing(box.spacing.x),
                        RepetitionSpacing(box.spacing.y),
                        RepetitionSpacing(box.spacing.z));
                    if (spacing.x > 0f || spacing.y > 0f || spacing.z > 0f)
                    {
                        // Total copies per axis, centred on the entity. 0 = unlimited.
                        float3 counts = new(
                            RepetitionCount(box.limits.x),
                            RepetitionCount(box.limits.y),
                            RepetitionCount(box.limits.z));
                        bool infinite = (spacing.x > 0f && counts.x < 0.5f) ||
                                        (spacing.y > 0f && counts.y < 0.5f) ||
                                        (spacing.z > 0f && counts.z < 0.5f);
                        // One copy per repeated axis is the identity: leave the object
                        // untouched so the shader branch stays cold.
                        bool identity = (spacing.x <= 0f || counts.x == 1f) &&
                                        (spacing.y <= 0f || counts.y == 1f) &&
                                        (spacing.z <= 0f || counts.z == 1f);
                        if (!identity)
                        {
                            obj.repetitionParams = new float4(spacing.x, spacing.y, spacing.z, RepetitionBoxMode);
                            obj.repetitionLimits = new float4(counts.x, counts.y, counts.z, singleWorldRadius);
                            obj.bounds = RepeatedBounds(obj, localCenter, localRadius, maxWorldScale,
                                spacing, counts, infinite);
                            if (obj.type == 16) DisableDsdfInstanceCulling(ref obj);
                            objects[i] = obj;
                            continue;
                        }
                    }
                }

                if (rotational != null)
                {
                    int count = System.Math.Clamp(rotational.count, 1, 65536);
                    float radius = RepetitionSpacing(rotational.radius);
                    int axis = System.Math.Clamp((int)rotational.axis, 0, 2);
                    if (count <= 1 && radius <= 0f) continue; // identity rotation

                    obj.repetitionParams = new float4(count, radius, axis, RepetitionRotationalMode);
                    obj.repetitionLimits = new float4(0f, 0f, 0f, singleWorldRadius);
                    float reach = math.sqrt(localCenter.x * localCenter.x +
                                            localCenter.y * localCenter.y +
                                            localCenter.z * localCenter.z) + localRadius + radius;
                    obj.bounds = new float4(obj.position.x, obj.position.y, obj.position.z,
                        reach * maxWorldScale * 1.05f + 0.01f);
                }

                if (obj.repetitionParams.w > 0f)
                {
                    if (obj.type == 16) DisableDsdfInstanceCulling(ref obj);
                    objects[i] = obj;
                }
            }
        }

        /// <summary>
        /// Drops the single-instance DSDF culling aids and classification bits after an
        /// external repetition is applied. The instruction, chain and material tables stay
        /// valid; only the leaf mask, sub-bound grid and exactness flags stop describing
        /// the (now repeated) object. The full-mask distance streams remain fast paths.
        /// </summary>
        private static void DisableDsdfInstanceCulling(ref SDFObjectDTO obj)
        {
            obj.dsdfLeafWord = -1;
            obj.dsdfLeafBoundOffset = 0;
            obj.dsdfLeafBoundCount = 0;
            obj.dsdfSubBoundOffset = 0;
            obj.dsdfSubBoundCount = 0;
            obj.parameters.x = 0f;
        }

        /// <summary>Finite, non-negative repetition spacing/radius; invalid input disables.</summary>
        private static float RepetitionSpacing(float value) =>
            float.IsFinite(value) ? math.max(value, 0f) : 0f;

        /// <summary>Rounded non-negative total copy count, clamped to the shader's safe range.</summary>
        private static float RepetitionCount(float value) =>
            float.IsFinite(value) ? math.clamp(MathF.Floor(value + 0.5f), 0f, 65536f) : 0f;

        /// <summary>
        /// Widens a box-repeated object's culling sphere to cover every copy. The grid
        /// is centred on the entity, so N copies span (N - 1) * spacing along an axis.
        /// </summary>
        private static float4 RepeatedBounds(SDFObjectDTO obj, float3 localCenter, float localRadius,
            float maxWorldScale, float3 spacing, float3 counts, bool infinite)
        {
            if (infinite)
                return new float4(obj.position.x, obj.position.y, obj.position.z, RepetitionInfiniteRadius);

            float3 extent = new(
                spacing.x > 0f ? math.max(counts.x - 1f, 0f) * 0.5f * spacing.x : 0f,
                spacing.y > 0f ? math.max(counts.y - 1f, 0f) * 0.5f * spacing.y : 0f,
                spacing.z > 0f ? math.max(counts.z - 1f, 0f) * 0.5f * spacing.z : 0f);
            float3 reach = new(
                extent.x + math.abs(localCenter.x),
                extent.y + math.abs(localCenter.y),
                extent.z + math.abs(localCenter.z));
            float localBound = math.sqrt(reach.x * reach.x + reach.y * reach.y + reach.z * reach.z) + localRadius;
            return new float4(obj.position.x, obj.position.y, obj.position.z,
                localBound * maxWorldScale * 1.05f + 0.01f);
        }

        /// <summary>
        /// Resolves a material texture reference to its metadata index. The texture
        /// system is the source of truth: an asset that failed to decode simply has no
        /// metadata entry, so no separate IsLoaded check is needed.
        /// </summary>
        private static int GetTexMetaID(AssetRef<TextureAsset> assetRef) =>
            string.IsNullOrEmpty(assetRef.ID) ? -1 : TextureSystem.GetTextureMetadataIndex(assetRef.ID);

        public static void UploadWorldData(DivisionComputeContext context)
        {
            UploadWorldData(context, PreparedWorldDTO);
        }

        /// <summary>
        /// Uploads the combined frame's camera/environment packet. With several worlds the
        /// static compatibility packet is not necessarily the active world's, so the
        /// renderer passes the packet explicitly.
        /// </summary>
        public static void UploadWorldData(DivisionComputeContext context, SDFWorldDTO worldData)
        {
            // Reuse the buffer within a live context: recreating it every frame forced the
            // previous buffer's Dispose to wait for the last SDF dispatch on the GPU, which
            // serialized the whole frame. A range upload on the same queue is ordered after
            // the previous frame without a CPU wait.
            StructuredBuffer<SDFWorldDTO>? existing = WorldDataBuffer;
            if (existing is not null &&
                ReferenceEquals(worldDataContext, context) &&
                existing.Length == 1)
            {
                existing.SetData([worldData]);
                return;
            }

            // Normally the pipeline's cleanup hook already released the previous buffer
            // before its context was disposed. Dispose defensively anyway: a stale buffer
            // from a dead device must not make the whole frame throw.
            StructuredBuffer<SDFWorldDTO>? previous = existing;
            WorldDataBuffer = null;
            worldDataContext = null;
            if (previous is not null)
            {
                try
                {
                    previous.Dispose();
                }
                catch (Exception ex)
                {
                    Debug.Warning("SDF renderer: failed to dispose the previous world data buffer", ex);
                }
            }

            WorldDataBuffer = context.CreateStructuredBuffer([worldData]);
            worldDataContext = context;
        }

        /// <summary>
        /// Disposes the static world-data buffer and clears the reference, so it does not
        /// keep a dead compute context (and its D3D12 device) alive across device loss or
        /// renderer shutdown. The next <see cref="UploadWorldData(DivisionComputeContext, SDFWorldDTO)"/>
        /// recreates it on the current context.
        /// </summary>
        public static void ReleaseGpuResources()
        {
            StructuredBuffer<SDFWorldDTO>? buffer = WorldDataBuffer;
            WorldDataBuffer = null;
            worldDataContext = null;
            if (buffer is null) return;

            try
            {
                buffer.Dispose();
            }
            catch (Exception ex)
            {
                Debug.Warning("SDF renderer: failed to dispose the static world data buffer", ex);
            }
        }
    }
}
