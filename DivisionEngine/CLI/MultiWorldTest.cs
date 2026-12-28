//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DivisionEngine.Components;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Primitives;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Assets;
using DivisionEngine.Projects.Scripting;
using DivisionEngine.Rendering;
using DivisionEngine.Serialization;
using DivisionEngine.Systems;
using Material.Icons;
using Material.Icons.Avalonia;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using EngineEnvironment = DivisionEngine.Components.Environment;
using Environment = System.Environment;
using Transform = DivisionEngine.Components.Transform;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Headless checks for additive multi-world editing: the loaded set manager, per-world
    /// system scoping, per-world SDF packets merged by the combined renderer, enable/disable
    /// rules, persistence of the set, multi-world play mode and app-system uniqueness.
    /// Invoked as <c>DivisionEngine.Editor.exe --cli multiworldtest [--ui] [--out &lt;dir&gt;]</c>.
    /// </summary>
    internal static class MultiWorldTest
    {
        private static int passed;
        private static int failed;
        private static int skipped;

        private static string testRoot = string.Empty;
        private static string projectDirectory = string.Empty;
        private static string artifactDirectory = string.Empty;
        private static bool renderWindow;

        // Both worlds deliberately reuse the same entity IDs so any accidental cross-world
        // lookup or de-duplication shows up as a wrong value, not a missing entity.
        private const uint CameraEntityId = 1;
        private const uint EnvironmentEntityId = 2;
        private const uint SphereEntityId = 10;
        private const uint TerrainEntityId = 11;

        private const string MoverSystemTypeName = "MultiWorldPlayMoverSystem";
        private const string MoverEntityName = "PlayMover";
        private const string ProjectName = "MultiWorldTest";

        private static readonly string AlphaRelativePath =
            Path.Combine("Assets", WorldStore.FolderName, "Alpha" + WorldStore.Extension);
        private static readonly string BetaRelativePath =
            Path.Combine("Assets", WorldStore.FolderName, "Beta" + WorldStore.Extension);

        // Unique camera positions prove which world supplied the combined camera.
        private static readonly float3 AlphaCameraPosition = new(2f, 3f, 4f);
        private static readonly float3 BetaCameraPosition = new(20f, 30f, 40f);

        // Same IDs, different transforms: the collision is the point.
        private static readonly float3 AlphaSpherePosition = new(1f, 0f, 0f);
        private static readonly float3 BetaSpherePosition = new(-7f, 0f, 0f);
        private static readonly float3 AlphaTerrainPosition = new(0f, -60f, 0f);
        private static readonly float3 BetaTerrainPosition = new(9f, -60f, 9f);

        private static readonly float3 AlphaMoverStart = new(6f, 1f, 0f);
        private static readonly float3 BetaMoverStart = new(50f, 1f, 0f);

        private const float AlphaAmbientStrength = 0.25f;
        private const float BetaAmbientStrength = 0.75f;
        private const float AlphaSphereRadius = 1f;
        private const float BetaSphereRadius = 2f;

        private static World alpha = null!;
        private static World beta = null!;
        private static RenderPipeline? pipeline;
        private static uint alphaMoverEntity;
        private static uint betaMoverEntity;

        /// <summary>
        /// The test-only script system written into the temporary project before it is
        /// loaded. Every world owns its own instance, so a play-mode frame proves both
        /// worlds simulate with a system that only ever sees its own world.
        /// </summary>
        private const string MoverSystemSource = """
            using DivisionEngine;
            using DivisionEngine.Components;
            using DivisionEngine.Components.SDFs.Primitives;
            using DivisionEngine.MathLib;

            /// <summary>
            /// Test-only world system: one instance per world, driving only that world's
            /// "PlayMover" box through W (which resolves to the calling world).
            /// </summary>
            public class MultiWorldPlayMoverSystem : SystemBase
            {
                /// <summary>Update callbacks across every instance in this script assembly.</summary>
                public static int Updates;

                public override void Update()
                {
                    Updates++;
                    foreach (var (entityId, transform, box) in W.QueryData<Transform, SDFBox>())
                    {
                        if (!string.Equals(W.TryGetEntityName(entityId), "PlayMover", StringComparison.Ordinal))
                            continue;

                        transform.position = new float3(
                            transform.position.x + 1f,
                            transform.position.y,
                            transform.position.z);
                        box.size = new float3(box.size.x + 2f, box.size.y, box.size.z);
                    }
                }
            }
            """;

        /// <summary>Runs every multi-world check. Exits 1 when any check fails.</summary>
        public static bool Run(string[] args)
        {
            Console.WriteLine("divisioncli multiworldtest: additive worlds, scoped systems and combined renderer checks");

            passed = 0;
            failed = 0;
            skipped = 0;

            renderWindow = HasFlag(args, "--ui");
            artifactDirectory = GetString(args, "--out",
                Path.Combine(Environment.CurrentDirectory, "artifacts", "multiworld"));

            if (!Setup())
            {
                DivisionCLI.SetExitCode(1);
                return true;
            }

            try
            {
                Check("two worlds load additively in order with one active", OpenedWorldSet);
                Check("every world owns distinct system instances", DistinctWorldSystems);
                Check("WorldContext scopes the W helpers to one world", ContextScopesHelpers);
                Check("edits do not cross worlds for colliding entity ids", SameIdIsolation);
                Check("combined render data merges both worlds' packets", CombinedRenderMergesWorlds);
                Check("the active world supplies the combined camera and environment", ActiveWorldCamera);
                Check("disabling a world removes its objects from the frame", DisabledWorldContributesNothing);
                Check("a disabled world stays loaded and editable", DisabledWorldEditable);
                Check("disabling the active world activates the next enabled world", DisableActiveActivatesNext);
                Check("re-enabling a world restores its frame contribution", ReenableRestoresContribution);
                Check("all worlds disabled leaves no current world and no frame", AllDisabledNoCurrentWorld);
                Check("each world's terrain has its own metadata index", TerrainMetadataPerWorld);
                Check("unloading one world keeps the other world's terrain", UnloadKeepsOtherTerrain);
                Check("closing the last loaded world is refused", CloseLastRefused);
                Check("a closed world reopens additively", ReopenClosedWorld);
                Check("persistence restores the loaded set, flags and active world", PersistenceRoundTrip);
                Check("app systems exist once and world systems stay per-world", AppSystemScopes);
                Check("both worlds simulate during play mode", PlayModeSimulatesBothWorlds);
                Check("exiting play mode restores every world", ExitPlayModeRestoresWorlds);
                Check("time advances once per rendered frame with two worlds", TimeAdvancesOncePerFrame);
                Check("script reload rebuilds every loaded world", ScriptReloadRebuildsWorldSet);

                if (renderWindow)
                    Check("the world window shows one section per loaded world", WorldWindowShowsWorlds);
                else
                    Skip("the world window shows one section per loaded world",
                        "pass --ui to render the window offscreen");
            }
            finally
            {
                Teardown();
            }

            Console.WriteLine();
            Console.WriteLine($"{{\"checks\":{passed + failed},\"passed\":{passed},\"failed\":{failed},\"skipped\":{skipped}}}");
            Console.WriteLine(failed == 0 ? "multiworldtest: PASS" : "multiworldtest: FAIL");

            DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
            return true;
        }

        #region checks

        private static bool OpenedWorldSet()
        {
            List<World> loaded = [.. WorldManager.LoadedWorlds];
            bool order = loaded.Count == 2
                && ReferenceEquals(loaded[0], alpha)
                && ReferenceEquals(loaded[1], beta);
            bool active = ReferenceEquals(WorldManager.CurrentWorld, beta);
            bool enabled = alpha.Enabled && beta.Enabled;
            bool named = alpha.Name == "Alpha" && beta.Name == "Beta";
            bool files = alpha.File?.RelativePath == AlphaRelativePath
                && beta.File?.RelativePath == BetaRelativePath
                && File.Exists(Path.Combine(projectDirectory, AlphaRelativePath))
                && File.Exists(Path.Combine(projectDirectory, BetaRelativePath));
            bool collisions = alpha.EntityExists(CameraEntityId) && beta.EntityExists(CameraEntityId)
                && alpha.EntityExists(SphereEntityId) && beta.EntityExists(SphereEntityId)
                && alpha.EntityExists(TerrainEntityId) && beta.EntityExists(TerrainEntityId);

            if (!(order && active && enabled && named && files && collisions))
            {
                return Fail($"loaded={loaded.Count} [{string.Join(", ", loaded.Select(world => world.Name))}] " +
                    $"active={WorldManager.CurrentWorld?.Name ?? "<none>"} enabled={alpha.Enabled}/{beta.Enabled} " +
                    $"files={File.Exists(Path.Combine(projectDirectory, AlphaRelativePath))}/" +
                    $"{File.Exists(Path.Combine(projectDirectory, BetaRelativePath))}");
            }

            return true;
        }

        private static bool DistinctWorldSystems()
        {
            TerrainSystem? alphaTerrain = alpha.GetSystem<TerrainSystem>();
            TerrainSystem? betaTerrain = beta.GetSystem<TerrainSystem>();
            SDFRenderSystem? alphaRenderer = alpha.GetSystem<SDFRenderSystem>();
            SDFRenderSystem? betaRenderer = beta.GetSystem<SDFRenderSystem>();
            AudioSystem? alphaAudio = alpha.GetSystem<AudioSystem>();
            AudioSystem? betaAudio = beta.GetSystem<AudioSystem>();

            bool terrain = alphaTerrain != null && betaTerrain != null && !ReferenceEquals(alphaTerrain, betaTerrain)
                && alpha.systems.Count(system => system is TerrainSystem) == 1
                && beta.systems.Count(system => system is TerrainSystem) == 1;
            bool renderer = alphaRenderer != null && betaRenderer != null && !ReferenceEquals(alphaRenderer, betaRenderer)
                && alpha.systems.Count(system => system is SDFRenderSystem) == 1
                && beta.systems.Count(system => system is SDFRenderSystem) == 1;
            bool audio = alphaAudio != null && betaAudio != null && !ReferenceEquals(alphaAudio, betaAudio)
                && alpha.systems.Count(system => system is AudioSystem) == 1
                && beta.systems.Count(system => system is AudioSystem) == 1;

            // The script-defined system is the additively loaded worlds' genuine gameplay
            // system: both worlds must own one instance of the same script type.
            SystemBase? alphaMover = FindSystem(alpha, MoverSystemTypeName);
            SystemBase? betaMover = FindSystem(beta, MoverSystemTypeName);
            bool script = alphaMover != null && betaMover != null && !ReferenceEquals(alphaMover, betaMover)
                && alpha.systems.Count(system => system.GetType().Name == MoverSystemTypeName) == 1
                && beta.systems.Count(system => system.GetType().Name == MoverSystemTypeName) == 1;

            if (!(terrain && renderer && audio && script))
            {
                return Fail($"terrain={terrain} renderer={renderer} audio={audio} script={script} " +
                    $"systems={alpha.systems.Count}/{beta.systems.Count}");
            }

            return true;
        }

        private static bool ContextScopesHelpers()
        {
            uint alphaEntity;
            uint betaEntity;

            using (WorldContext.Enter(alpha))
            {
                if (!ReferenceEquals(W.CurrentWorld, alpha)) return Fail("W resolved to the wrong world inside an alpha scope");
                alphaEntity = W.CreateEntity("ContextAlpha");
                W.AddComponent(alphaEntity, new Transform { position = new float3(3f, 0f, 0f) });
            }

            // Entity IDs are world-local: the other world must not see the new entity at all,
            // even though both worlds happen to allocate the same numeric ID next.
            bool alphaOnly = alpha.EntityExists(alphaEntity) && !beta.EntityExists(alphaEntity);

            using (WorldContext.Enter(beta))
            {
                if (!ReferenceEquals(W.CurrentWorld, beta)) return Fail("W resolved to the wrong world inside a beta scope");
                betaEntity = W.CreateEntity("ContextBeta");
            }

            bool scoped = alphaOnly
                && beta.EntityExists(betaEntity)
                // The colliding numeric IDs now exist in both worlds, each naming its own entity.
                && alphaEntity == betaEntity
                && alpha.GetComponent<Name>(alphaEntity)?.name == "ContextAlpha"
                && beta.GetComponent<Name>(betaEntity)?.name == "ContextBeta";
            bool fallback = ReferenceEquals(W.CurrentWorld, WorldManager.CurrentWorld);

            return scoped && fallback
                || Fail($"alphaOnly={alphaOnly} scoped={scoped} fallback={fallback} " +
                    $"ids={alphaEntity}/{betaEntity} " +
                    $"names='{alpha.GetComponent<Name>(alphaEntity)?.name}'/'{beta.GetComponent<Name>(betaEntity)?.name}'");
        }

        private static bool SameIdIsolation()
        {
            // Edits through W inside alpha's scope must only reach alpha's same-ID entity.
            using (WorldContext.Enter(alpha))
            {
                W.GetComponent<Transform>(SphereEntityId)!.position = new float3(7f, 0f, 0f);
                W.GetComponent<SDFSphere>(SphereEntityId)!.radius = 4.5f;
            }

            float3 alphaPosition = alpha.GetComponent<Transform>(SphereEntityId)!.position;
            float3 betaPosition = beta.GetComponent<Transform>(SphereEntityId)!.position;
            float alphaRadius = alpha.GetComponent<SDFSphere>(SphereEntityId)!.radius;
            float betaRadius = beta.GetComponent<SDFSphere>(SphereEntityId)!.radius;

            bool alphaEdited = Near(alphaPosition, new float3(7f, 0f, 0f)) && Near(alphaRadius, 4.5f);
            bool betaUntouched = Near(betaPosition, BetaSpherePosition) && Near(betaRadius, BetaSphereRadius);

            return alphaEdited && betaUntouched
                || Fail($"alpha=({alphaPosition.x},{alphaRadius}) beta=({betaPosition.x},{betaRadius})");
        }

        private static bool CombinedRenderMergesWorlds()
        {
            RenderEnabledWorlds();

            SDFRenderSystem.CombinedRenderData combined = SDFRenderSystem.GetCombinedRenderData();

            // One camera is not an SDF object, so every world contributes its sphere and its
            // terrain. No lights exist, so the render system's fallback light adds one per world.
            bool objects = combined.Objects.Length == 4 && combined.ObjectRefs.Length == 4;
            bool bothWorlds = combined.ObjectRefs.Any(reference => ReferenceEquals(reference.World, alpha))
                && combined.ObjectRefs.Any(reference => ReferenceEquals(reference.World, beta));
            bool perWorldCounts = combined.ObjectRefs.Count(reference => ReferenceEquals(reference.World, alpha)) == 2
                && combined.ObjectRefs.Count(reference => ReferenceEquals(reference.World, beta)) == 2;
            bool sphereIds = combined.ObjectRefs.Any(reference =>
                    ReferenceEquals(reference.World, alpha) && reference.EntityId == SphereEntityId)
                && combined.ObjectRefs.Any(reference =>
                    ReferenceEquals(reference.World, beta) && reference.EntityId == SphereEntityId);
            bool terrainIds = combined.ObjectRefs.Any(reference =>
                    ReferenceEquals(reference.World, alpha) && reference.EntityId == TerrainEntityId)
                && combined.ObjectRefs.Any(reference =>
                    ReferenceEquals(reference.World, beta) && reference.EntityId == TerrainEntityId);
            bool lights = combined.Lights.Length == 2;

            // Each world also prepares its own packet with its own camera/environment.
            (SDFWorldDTO alphaWorld, SDFObjectDTO[] alphaObjects, _) = SDFRenderSystem.GetFullWorldSDFData(alpha);
            (SDFWorldDTO betaWorld, SDFObjectDTO[] betaObjects, _) = SDFRenderSystem.GetFullWorldSDFData(beta);
            bool perWorldPackets = alphaObjects.Length == 2 && betaObjects.Length == 2
                && Near(alphaWorld.cameraOrigin, AlphaCameraPosition)
                && Near(betaWorld.cameraOrigin, BetaCameraPosition)
                && Near(alphaWorld.ambientStrength, AlphaAmbientStrength)
                && Near(betaWorld.ambientStrength, BetaAmbientStrength);

            if (!(objects && bothWorlds && perWorldCounts && sphereIds && terrainIds && lights && perWorldPackets))
            {
                return Fail($"objects={combined.Objects.Length} refs={combined.ObjectRefs.Length} " +
                    $"lights={combined.Lights.Length} bothWorlds={bothWorlds} " +
                    $"perWorld={alphaObjects.Length}/{betaObjects.Length} " +
                    $"cameras=({alphaWorld.cameraOrigin.x},{betaWorld.cameraOrigin.x})");
            }

            return true;
        }

        private static bool ActiveWorldCamera()
        {
            // Beta is active before this check: the combined camera/environment must be beta's.
            WorldManager.SetActiveWorld(beta);
            RenderEnabledWorlds();
            SDFRenderSystem.CombinedRenderData betaFrame = SDFRenderSystem.GetCombinedRenderData();
            bool betaSource = ReferenceEquals(betaFrame.ActiveWorld, beta)
                && Near(betaFrame.WorldData.cameraOrigin, BetaCameraPosition)
                && Near(betaFrame.WorldData.ambientStrength, BetaAmbientStrength)
                && betaFrame.Objects.Length == 4;

            // Switching the active world switches the camera source without moving any object.
            WorldManager.SetActiveWorld(alpha);
            RenderEnabledWorlds();
            SDFRenderSystem.CombinedRenderData alphaFrame = SDFRenderSystem.GetCombinedRenderData();
            bool alphaSource = ReferenceEquals(alphaFrame.ActiveWorld, alpha)
                && Near(alphaFrame.WorldData.cameraOrigin, AlphaCameraPosition)
                && Near(alphaFrame.WorldData.ambientStrength, AlphaAmbientStrength)
                && alphaFrame.Objects.Length == 4;

            return betaSource && alphaSource
                || Fail($"betaSource={betaSource} alphaSource={alphaSource} " +
                    $"active={alphaFrame.ActiveWorld?.Name ?? "<none>"} " +
                    $"camera=({alphaFrame.WorldData.cameraOrigin.x},{alphaFrame.WorldData.cameraOrigin.y}," +
                    $"{alphaFrame.WorldData.cameraOrigin.z})");
        }

        private static bool DisabledWorldContributesNothing()
        {
            // Beta is not active here, so disabling it must leave the active world alone.
            WorldManager.SetWorldEnabled(beta, false);
            RenderEnabledWorlds();
            SDFRenderSystem.CombinedRenderData combined = SDFRenderSystem.GetCombinedRenderData();

            bool removed = combined.Objects.Length == 2
                && combined.ObjectRefs.Length == 2
                && combined.ObjectRefs.All(reference => ReferenceEquals(reference.World, alpha))
                && ReferenceEquals(combined.ActiveWorld, alpha);
            bool stillLoaded = WorldManager.IsWorldLoaded(beta)
                && WorldManager.LoadedWorlds.Count == 2
                && !beta.Enabled
                && ReferenceEquals(WorldManager.CurrentWorld, alpha);

            return (removed && stillLoaded)
                || Fail($"objects={combined.Objects.Length} refs={combined.ObjectRefs.Length} " +
                    $"stillLoaded={stillLoaded} active={combined.ActiveWorld?.Name ?? "<none>"}");
        }

        private static bool DisabledWorldEditable()
        {
            float3 alphaPositionBefore = alpha.GetComponent<Transform>(SphereEntityId)!.position;

            // A disabled world is out of the frame, not out of the editor: direct edits and
            // edits through a WorldContext scope still work while it is switched off.
            float3 editedPosition = new(BetaSpherePosition.x + 3f, BetaSpherePosition.y + 1f, BetaSpherePosition.z);
            uint createdEntity;
            using (WorldContext.Enter(beta))
            {
                W.GetComponent<Transform>(SphereEntityId)!.position = editedPosition;
                W.GetComponent<SDFSphere>(SphereEntityId)!.radius = 9.5f;
                createdEntity = W.CreateEntity("EditedWhileDisabled");
            }

            bool edited = Near(beta.GetComponent<Transform>(SphereEntityId)!.position, editedPosition)
                && Near(beta.GetComponent<SDFSphere>(SphereEntityId)!.radius, 9.5f)
                && beta.EntityExists(createdEntity);
            bool isolated = Near(alpha.GetComponent<Transform>(SphereEntityId)!.position, alphaPositionBefore);
            bool stillDisabled = !beta.Enabled && WorldManager.IsWorldLoaded(beta)
                && !ReferenceEquals(WorldManager.CurrentWorld, beta);

            return (edited && isolated && stillDisabled)
                || Fail($"edited={edited} isolated={isolated} stillDisabled={stillDisabled}");
        }

        private static bool DisableActiveActivatesNext()
        {
            WorldManager.SetWorldEnabled(beta, true);
            WorldManager.SetActiveWorld(beta);
            bool betaActive = ReferenceEquals(WorldManager.CurrentWorld, beta);

            // Disabling the active world hands the editor to the next enabled world; the
            // disabled one stays loaded so it can be switched back on.
            WorldManager.SetWorldEnabled(beta, false);
            bool nextActive = ReferenceEquals(WorldManager.CurrentWorld, alpha)
                && alpha.Enabled
                && WorldManager.IsWorldLoaded(beta)
                && !beta.Enabled;

            RenderEnabledWorlds();
            SDFRenderSystem.CombinedRenderData combined = SDFRenderSystem.GetCombinedRenderData();
            bool onlyAlpha = combined.Objects.Length == 2
                && combined.ObjectRefs.All(reference => ReferenceEquals(reference.World, alpha))
                && ReferenceEquals(combined.ActiveWorld, alpha);

            return (betaActive && nextActive && onlyAlpha)
                || Fail($"betaActive={betaActive} nextActive={nextActive} onlyAlpha={onlyAlpha}");
        }

        private static bool ReenableRestoresContribution()
        {
            WorldManager.SetWorldEnabled(beta, true);
            RenderEnabledWorlds();
            SDFRenderSystem.CombinedRenderData combined = SDFRenderSystem.GetCombinedRenderData();

            bool restored = combined.Objects.Length == 4
                && combined.ObjectRefs.Length == 4
                && combined.ObjectRefs.Any(reference => ReferenceEquals(reference.World, alpha))
                && combined.ObjectRefs.Any(reference => ReferenceEquals(reference.World, beta))
                && ReferenceEquals(combined.ActiveWorld, alpha)
                && beta.Enabled
                && WorldManager.IsWorldLoaded(beta);

            return restored
                || Fail($"objects={combined.Objects.Length} refs={combined.ObjectRefs.Length} active={combined.ActiveWorld?.Name}");
        }

        private static bool AllDisabledNoCurrentWorld()
        {
            WorldManager.SetWorldEnabled(beta, false);
            WorldManager.SetWorldEnabled(alpha, false);

            List<World> collected = [];
            WorldManager.CollectWorlds(collected);
            SDFRenderSystem.CombinedRenderData combined = SDFRenderSystem.GetCombinedRenderData();

            bool noCurrent = WorldManager.CurrentWorld == null;
            bool nothingCollected = collected.Count == 0;
            bool emptyFrame = combined.Objects.Length == 0
                && combined.ObjectRefs.Length == 0
                && combined.Lights.Length == 0
                && combined.ActiveWorld == null;
            bool stillLoaded = WorldManager.LoadedWorlds.Count == 2
                && WorldManager.IsWorldLoaded(alpha)
                && WorldManager.IsWorldLoaded(beta)
                && !alpha.Enabled
                && !beta.Enabled;

            bool throwsWithoutWorld = false;
            try
            {
                _ = SDFRenderSystem.GetFullWorldSDFData();
            }
            catch (InvalidOperationException)
            {
                throwsWithoutWorld = true;
            }

            return (noCurrent && nothingCollected && emptyFrame && stillLoaded && throwsWithoutWorld)
                || Fail($"current={WorldManager.CurrentWorld?.Name ?? "<none>"} collected={collected.Count} " +
                    $"objects={combined.Objects.Length} stillLoaded={stillLoaded} throws={throwsWithoutWorld}");
        }

        private static bool TerrainMetadataPerWorld()
        {
            WorldManager.SetWorldEnabled(beta, true);
            WorldManager.SetWorldEnabled(alpha, true);
            WorldManager.SetActiveWorld(alpha);
            RenderEnabledWorlds();

            int alphaIndex = TerrainSystem.GetTerrainMetadataIndex(alpha, TerrainEntityId);
            int betaIndex = TerrainSystem.GetTerrainMetadataIndex(beta, TerrainEntityId);
            bool perWorld = alphaIndex >= 0 && betaIndex >= 0 && alphaIndex != betaIndex;

            bool alphaDto = TryGetTerrainIndexFromWorld(alpha, out int alphaDtoIndex)
                && alphaDtoIndex == alphaIndex;
            bool betaDto = TryGetTerrainIndexFromWorld(beta, out int betaDtoIndex)
                && betaDtoIndex == betaIndex;

            // The combined frame must carry both terrains with distinct, valid data indices and
            // the render object refs must resolve them back to their own world.
            SDFRenderSystem.CombinedRenderData combined = SDFRenderSystem.GetCombinedRenderData();
            List<int> combinedIndices = [];
            bool combinedRefs = true;
            for (int i = 0; i < combined.Objects.Length; i++)
            {
                SDFObjectDTO sdfObject = combined.Objects[i];
                SDFRenderSystem.RenderObjectRef reference = combined.ObjectRefs[i];
                if (sdfObject.type != 9 || sdfObject.entityID != TerrainEntityId) continue;

                combinedIndices.Add(sdfObject.terrainDataIndex);
                if (ReferenceEquals(reference.World, alpha))
                {
                    if (sdfObject.terrainDataIndex != alphaIndex) combinedRefs = false;
                }
                else if (ReferenceEquals(reference.World, beta))
                {
                    if (sdfObject.terrainDataIndex != betaIndex) combinedRefs = false;
                }
                else combinedRefs = false;
            }

            bool combinedTerrains = combinedIndices.Count == 2
                && combinedIndices.Distinct().Count() == 2
                && combinedIndices.All(index => index >= 0)
                && combinedRefs;

            return (perWorld && alphaDto && betaDto && combinedTerrains)
                || Fail($"indices={alphaIndex}/{betaIndex} dto={alphaDto}/{betaDto} " +
                    $"combined=[{string.Join(",", combinedIndices)}] combinedRefs={combinedRefs}");
        }

        private static bool UnloadKeepsOtherTerrain()
        {
            WorldManager.SetActiveWorld(beta);
            RenderEnabledWorlds();
            int betaIndexBefore = TerrainSystem.GetTerrainMetadataIndex(beta, TerrainEntityId);
            int alphaIndexBefore = TerrainSystem.GetTerrainMetadataIndex(alpha, TerrainEntityId);

            bool closed = ProjectManager.CloseWorld(alpha, out string? error);
            int alphaIndexAfter = TerrainSystem.GetTerrainMetadataIndex(alpha, TerrainEntityId);
            int betaIndexAfter = TerrainSystem.GetTerrainMetadataIndex(beta, TerrainEntityId);

            bool activeKept = ReferenceEquals(WorldManager.CurrentWorld, beta)
                && WorldManager.LoadedWorlds.Count == 1
                && ReferenceEquals(WorldManager.LoadedWorlds[0], beta);
            bool alphaResourcesGone = !WorldManager.IsWorldLoaded(alpha) && alphaIndexAfter == -1;
            bool betaTerrainKept = betaIndexBefore >= 0 && betaIndexAfter >= 0;

            RenderEnabledWorlds();
            SDFRenderSystem.CombinedRenderData combined = SDFRenderSystem.GetCombinedRenderData();
            bool onlyBeta = combined.Objects.Length == 2
                && combined.ObjectRefs.Length == 2
                && combined.ObjectRefs.All(reference => ReferenceEquals(reference.World, beta))
                && ReferenceEquals(combined.ActiveWorld, beta);

            return (closed && error == null && activeKept && alphaResourcesGone && betaTerrainKept && onlyBeta)
                || Fail($"closed={closed} error={error} alphaBefore={alphaIndexBefore} " +
                    $"alphaAfter={alphaIndexAfter} betaBefore={betaIndexBefore} betaAfter={betaIndexAfter} " +
                    $"objects={combined.Objects.Length}");
        }

        private static bool CloseLastRefused()
        {
            bool closed = ProjectManager.CloseWorld(beta, out string? error);
            bool refused = !closed
                && !string.IsNullOrEmpty(error)
                && error.Contains("last", StringComparison.OrdinalIgnoreCase)
                && WorldManager.LoadedWorlds.Count == 1
                && ReferenceEquals(WorldManager.CurrentWorld, beta)
                && WorldManager.IsWorldLoaded(beta);

            return refused || Fail($"closed={closed} error='{error}' loaded={WorldManager.LoadedWorlds.Count}");
        }

        private static bool ReopenClosedWorld()
        {
            bool opened = ProjectManager.OpenWorld(AlphaRelativePath, out string? error);
            if (!opened || error != null) return Fail($"opened={opened} error='{error}'");

            List<World> loaded = [.. WorldManager.LoadedWorlds];
            bool order = loaded.Count == 2
                && ReferenceEquals(loaded[0], beta)
                && loaded[1].Name == "Alpha";
            if (!order) return Fail($"loaded={loaded.Count} [{string.Join(", ", loaded.Select(world => world.Name))}]");

            alpha = loaded[1];
            bool active = ReferenceEquals(WorldManager.CurrentWorld, alpha)
                && alpha.File?.RelativePath == AlphaRelativePath;
            bool content = alpha.EntityExists(SphereEntityId)
                && alpha.EntityExists(TerrainEntityId)
                && alpha.Enabled
                && beta.Enabled;

            return active && content
                || Fail($"active={WorldManager.CurrentWorld?.Name ?? "<none>"} content={content}");
        }

        private static bool PersistenceRoundTrip()
        {
            WorldManager.SetActiveWorld(alpha);

            // One world is persisted disabled; the active world stays active.
            WorldManager.SetWorldEnabled(beta, false);
            bool saved = ProjectManager.SaveCurrentProject();
            if (!saved) return Fail("the two-world project could not be saved");

            DivisionProject? savedData = Deserialize.Default<DivisionProject>(
                File.ReadAllText(ProjectManager.GetProjectPath(projectDirectory)));
            bool savedEntries = savedData != null
                && savedData.LoadedWorlds.Count == 2
                && savedData.LoadedWorlds[0].RelativePath == BetaRelativePath
                && !savedData.LoadedWorlds[0].Enabled
                && savedData.LoadedWorlds[1].RelativePath == AlphaRelativePath
                && savedData.LoadedWorlds[1].Enabled
                && savedData.ActiveWorld == AlphaRelativePath;
            if (!savedEntries)
            {
                string entries = savedData == null
                    ? "<no project data>"
                    : string.Join(", ", savedData.LoadedWorlds.Select(entry => $"{entry.RelativePath}:{entry.Enabled}"));
                return Fail($"saved entries [{entries}] active={savedData?.ActiveWorld}");
            }

            ProjectManager.CloseProject();
            if (!ProjectManager.LoadProject(projectDirectory)) return Fail("the project did not reload");
            if (!WaitForScriptsToLoad()) return Fail("scripts did not reload");
            AssetDatabase.StopFileWatcher();

            ScriptCompileResult? compile = ScriptCompilationPipeline.LastResult;
            if (compile is not { Success: true }) return Fail($"scripts failed after reload: {FormatDiagnostics(compile)}");

            List<World> loaded = [.. WorldManager.LoadedWorlds];
            bool order = loaded.Count == 2 && loaded[0].Name == "Beta" && loaded[1].Name == "Alpha";
            if (!order) return Fail($"loaded={loaded.Count} [{string.Join(", ", loaded.Select(world => world.Name))}]");

            beta = loaded[0];
            alpha = loaded[1];

            bool flags = !beta.Enabled && alpha.Enabled;
            bool activePath = WorldManager.CurrentWorld?.File?.RelativePath == AlphaRelativePath
                && ProjectManager.CurrentProjectData?.ActiveWorld == AlphaRelativePath
                && ReferenceEquals(WorldManager.CurrentWorld, alpha);
            bool content = alpha.EntityExists(SphereEntityId)
                && beta.EntityExists(TerrainEntityId)
                && File.Exists(Path.Combine(projectDirectory, AlphaRelativePath))
                && File.Exists(Path.Combine(projectDirectory, BetaRelativePath));

            return (flags && activePath && content)
                || Fail($"flags={beta.Enabled}/{alpha.Enabled} activePath={activePath} content={content}");
        }

        private static bool AppSystemScopes()
        {
            IReadOnlyList<SystemBase> appSystems = AppSystems.All;

            bool any = appSystems.Count > 0;
            bool appOnly = appSystems.All(system => system.Scope == SystemScope.App);
            bool timeOnce = appSystems.Count(system => system is TimeSystem) == 1
                && AppSystems.Get<TimeSystem>() != null;
            bool noWorldSystems = !appSystems.Any(system => system is TerrainSystem or SDFRenderSystem);

            bool terrainPerWorld = alpha.GetSystem<TerrainSystem>() != null
                && beta.GetSystem<TerrainSystem>() != null
                && !ReferenceEquals(alpha.GetSystem<TerrainSystem>(), beta.GetSystem<TerrainSystem>());
            bool rendererPerWorld = alpha.GetSystem<SDFRenderSystem>() != null
                && beta.GetSystem<SDFRenderSystem>() != null
                && !ReferenceEquals(alpha.GetSystem<SDFRenderSystem>(), beta.GetSystem<SDFRenderSystem>());
            bool appSystemsNotOwnedByWorlds = !alpha.systems.Any(system => system is TimeSystem)
                && !beta.systems.Any(system => system is TimeSystem);

            // AudioSystem is a world-scoped system in the current engine; if it ever becomes
            // an app system, exactly one app instance must exist instead of one per world.
            int alphaAudio = alpha.systems.Count(system => system is AudioSystem);
            int betaAudio = beta.systems.Count(system => system is AudioSystem);
            int appAudio = appSystems.Count(system => system is AudioSystem);
            bool audioScopedOnce = (alphaAudio == 1 && betaAudio == 1 && appAudio == 0)
                || (alphaAudio == 0 && betaAudio == 0 && appAudio == 1);

            return (any && appOnly && timeOnce && noWorldSystems && terrainPerWorld
                    && rendererPerWorld && appSystemsNotOwnedByWorlds && audioScopedOnce)
                || Fail($"app={appSystems.Count} appOnly={appOnly} time={timeOnce} " +
                    $"noWorldSystems={noWorldSystems} audio={alphaAudio}/{betaAudio}/{appAudio}");
        }

        private static bool PlayModeSimulatesBothWorlds()
        {
            WorldManager.SetWorldEnabled(alpha, true);
            WorldManager.SetWorldEnabled(beta, true);
            WorldManager.SetActiveWorld(alpha);

            alphaMoverEntity = AddMoverBox(alpha, AlphaMoverStart);
            betaMoverEntity = AddMoverBox(beta, BetaMoverStart);

            float3 alphaBefore = alpha.GetComponent<Transform>(alphaMoverEntity)!.position;
            float3 betaBefore = beta.GetComponent<Transform>(betaMoverEntity)!.position;
            bool entered = false;

            try
            {
                EngineCore.EnterPlayMode();
                entered = true;
                bool ran = EngineCore.RunFrame();

                // The script system's own static counter is shared by the script assembly, so
                // one frame must record one update from each world's own system instance.
                SystemBase? alphaMover = FindSystem(alpha, MoverSystemTypeName);
                SystemBase? betaMover = FindSystem(beta, MoverSystemTypeName);
                bool perWorldInstances = alphaMover != null
                    && betaMover != null
                    && !ReferenceEquals(alphaMover, betaMover);
                int updates = alphaMover == null ? -1 : ReadStaticInt(alphaMover.GetType(), "Updates");
                bool bothSimulated = updates == 2;

                float3 alphaAfter = alpha.GetComponent<Transform>(alphaMoverEntity)!.position;
                float3 betaAfter = beta.GetComponent<Transform>(betaMoverEntity)!.position;
                bool alphaMoved = Near(alphaAfter, new float3(alphaBefore.x + 1f, alphaBefore.y, alphaBefore.z));
                bool betaMoved = Near(betaAfter, new float3(betaBefore.x + 1f, betaBefore.y, betaBefore.z));
                bool boxesMoved = Near(alpha.GetComponent<SDFBox>(alphaMoverEntity)!.size.x, 3f)
                    && Near(beta.GetComponent<SDFBox>(betaMoverEntity)!.size.x, 3f);

                // A disabled world keeps its state but must not simulate. Only alpha's
                // script-system instance should run on the next frame.
                WorldManager.SetWorldEnabled(beta, false);
                bool disabledFrameRan = EngineCore.RunFrame();
                int updatesAfterDisabled = alphaMover == null
                    ? -1
                    : ReadStaticInt(alphaMover.GetType(), "Updates");
                bool disabledWorldFrozen = disabledFrameRan
                    && updatesAfterDisabled == updates + 1
                    && Near(beta.GetComponent<Transform>(betaMoverEntity)!.position, betaAfter)
                    && Near(alpha.GetComponent<Transform>(alphaMoverEntity)!.position,
                        new float3(alphaAfter.x + 1f, alphaAfter.y, alphaAfter.z));
                WorldManager.SetWorldEnabled(beta, true);
                bool bothEnabledAgain = alpha.Enabled && beta.Enabled;

                bool playing = EngineCore.IsInPlayMode && EngineCore.IsRunning;
                bool activeKept = ReferenceEquals(WorldManager.CurrentWorld, alpha)
                    && alpha.Enabled
                    && beta.Enabled;
                bool sceneKept = alpha.GetComponent<Camera>(CameraEntityId)?.isActive == true
                    && Near(alpha.GetComponent<EngineEnvironment>(EnvironmentEntityId)!.ambientStrength, AlphaAmbientStrength)
                    && beta.GetComponent<Camera>(CameraEntityId) != null;

                // A frame built while playing still merges both worlds (three objects each:
                // sphere, terrain and play mover) and still takes its camera from the active one.
                RenderEnabledWorlds();
                SDFRenderSystem.CombinedRenderData playFrame = SDFRenderSystem.GetCombinedRenderData();
                bool playFrameOk = ReferenceEquals(playFrame.ActiveWorld, alpha)
                    && Near(playFrame.WorldData.cameraOrigin, AlphaCameraPosition)
                    && playFrame.Objects.Length == 6
                    && playFrame.ObjectRefs.Any(reference => ReferenceEquals(reference.World, beta));

                return (ran && playing && perWorldInstances && bothSimulated
                        && alphaMoved && betaMoved && boxesMoved && disabledWorldFrozen
                        && bothEnabledAgain && activeKept && sceneKept && playFrameOk)
                    || Fail($"ran={ran} playing={playing} updates={updates} perWorld={perWorldInstances} " +
                        $"moved={alphaMoved}/{betaMoved} boxes={boxesMoved} activeKept={activeKept} " +
                        $"scene={sceneKept} frame={playFrameOk} disabledFrame={disabledWorldFrozen} " +
                        $"updatesAfterDisabled={updatesAfterDisabled} enabledAgain={bothEnabledAgain}");
            }
            finally
            {
                if (entered) EngineCore.ExitPlayMode();
            }
        }

        private static bool ExitPlayModeRestoresWorlds()
        {
            bool exited = !EngineCore.IsInPlayMode && !EngineCore.IsRunning;

            bool alphaRestored = Near(alpha.GetComponent<Transform>(alphaMoverEntity)!.position, AlphaMoverStart)
                && Near(alpha.GetComponent<SDFBox>(alphaMoverEntity)!.size.x, 1f)
                && Near(alpha.GetComponent<Transform>(SphereEntityId)!.position, new float3(7f, 0f, 0f));
            bool betaRestored = Near(beta.GetComponent<Transform>(betaMoverEntity)!.position, BetaMoverStart)
                && Near(beta.GetComponent<SDFBox>(betaMoverEntity)!.size.x, 1f)
                && Near(beta.GetComponent<SDFSphere>(SphereEntityId)!.radius, 9.5f);

            bool bothLoaded = WorldManager.LoadedWorlds.Count == 2
                && WorldManager.IsWorldLoaded(alpha)
                && WorldManager.IsWorldLoaded(beta)
                && alpha.Enabled
                && beta.Enabled;
            bool active = ReferenceEquals(WorldManager.CurrentWorld, alpha)
                && alpha.File?.RelativePath == AlphaRelativePath;
            bool scene = alpha.GetComponent<Camera>(CameraEntityId) != null
                && Near(alpha.GetComponent<EngineEnvironment>(EnvironmentEntityId)!.ambientStrength, AlphaAmbientStrength)
                && beta.GetComponent<Camera>(CameraEntityId) != null
                && Near(beta.GetComponent<EngineEnvironment>(EnvironmentEntityId)!.ambientStrength, BetaAmbientStrength);

            return (exited && alphaRestored && betaRestored && bothLoaded && active && scene)
                || Fail($"exited={exited} restored={alphaRestored}/{betaRestored} " +
                    $"loaded={bothLoaded} active={active} scene={scene}");
        }

        private static bool TimeAdvancesOncePerFrame()
        {
            DivisionCLI.WarnIfShaderCacheCold();

            pipeline = RenderPipeline.Instance ?? new RenderPipeline();
            if (!pipeline.BindCurrentWorld()) return Fail("the renderer could not bind the active world");

            bool deterministicBefore = RenderPipeline.DeterministicCapture;
            RenderPipeline.DeterministicCapture = true;
            try
            {
                int framesBefore = TimeSystem.FrameCount;
                float4[]? pixels = pipeline.RenderFixedFrames(64, 64, 1, 1.0 / 60.0);
                int afterFirst = TimeSystem.FrameCount;
                bool oneFrame = pixels != null && afterFirst == framesBefore + 1;

                // Six objects: sphere, terrain and play-mover box from each world.
                int objectCount = pipeline.ObjectRefs.Count;
                bool frameRefs = objectCount == 6
                    && pipeline.ObjectRefs.Any(reference => ReferenceEquals(reference.World, alpha))
                    && pipeline.ObjectRefs.Any(reference => ReferenceEquals(reference.World, beta));
                bool activeWorld = ReferenceEquals(pipeline.RenderActiveWorld, alpha);
                bool resolves = pipeline.TryGetObjectRef(0, out World? pickedWorld, out uint pickedEntity)
                    && (ReferenceEquals(pickedWorld, alpha) || ReferenceEquals(pickedWorld, beta))
                    && pickedEntity != uint.MaxValue;

                SDFRenderSystem.CombinedRenderData combined = SDFRenderSystem.GetCombinedRenderData();
                bool cameraFromActive = ReferenceEquals(combined.ActiveWorld, alpha)
                    && Near(combined.WorldData.cameraOrigin, AlphaCameraPosition)
                    && combined.Objects.Length == objectCount;

                pixels = pipeline.RenderFixedFrames(64, 64, 1, 1.0 / 60.0);
                bool secondFrame = pixels != null && TimeSystem.FrameCount == afterFirst + 1;

                return (oneFrame && secondFrame && frameRefs && activeWorld && resolves && cameraFromActive)
                    || Fail($"frames={afterFirst - framesBefore}/{TimeSystem.FrameCount - afterFirst} " +
                        $"refs={objectCount} active={pipeline.RenderActiveWorld?.Name} " +
                        $"resolves={resolves} camera={cameraFromActive} pixels={pixels != null}");
            }
            finally
            {
                RenderPipeline.DeterministicCapture = deterministicBefore;
            }
        }

        /// <summary>
        /// Hot reload must replace every loaded world, not only the active one: each new
        /// world keeps its serialized content and receives the newly compiled script
        /// system. This is what makes additive worlds survive a recompile.
        /// </summary>
        private static bool ScriptReloadRebuildsWorldSet()
        {
            World oldAlpha = alpha;
            World oldBeta = beta;

            const string markerTypeName = "MultiWorldReloadMarkerSystem";
            string scriptPath = Path.Combine(projectDirectory, "Assets", MoverSystemTypeName + ".cs");
            File.WriteAllText(scriptPath, MoverSystemSource + """

                /// <summary>Test-only marker added by the hot-reload check.</summary>
                public class MultiWorldReloadMarkerSystem : SystemBase
                {
                    public override void Update() { }
                }
                """);

            using ManualResetEventSlim finished = new(false);
            ScriptCompileResult? result = null;
            void OnCompleted(ScriptCompileResult completed)
            {
                result = completed;
                finished.Set();
            }

            ScriptCompilationPipeline.CompilationCompleted += OnCompleted;
            try
            {
                _ = ScriptCompilationPipeline.RefreshAndCompileAsync();
                if (!finished.Wait(TimeSpan.FromMinutes(2)))
                    return Fail("timed out waiting for the hot-reload compile");
            }
            finally
            {
                ScriptCompilationPipeline.CompilationCompleted -= OnCompleted;
            }

            if (result is not { Success: true })
                return Fail($"hot reload failed: {FormatDiagnostics(result)}");

            // Let the debounced follow-up pass (if any) settle before inspecting worlds.
            Thread.Sleep(750);

            List<World> loaded = [.. WorldManager.LoadedWorlds];
            if (loaded.Count != 2)
                return Fail($"loaded={loaded.Count} after hot reload " +
                    $"[{string.Join(", ", loaded.Select(world => world.Name))}]");

            World newBeta = loaded[0];
            World newAlpha = loaded[1];
            bool replaced = !ReferenceEquals(newAlpha, oldAlpha)
                && !ReferenceEquals(newBeta, oldBeta)
                && !WorldManager.IsWorldLoaded(oldAlpha)
                && !WorldManager.IsWorldLoaded(oldBeta);
            bool order = newBeta.Name == "Beta" && newAlpha.Name == "Alpha"
                && newAlpha.File?.RelativePath == AlphaRelativePath
                && newBeta.File?.RelativePath == BetaRelativePath;
            bool active = ReferenceEquals(WorldManager.CurrentWorld, newAlpha)
                && ProjectManager.CurrentProjectData?.ActiveWorld == AlphaRelativePath;
            bool enabled = newAlpha.Enabled && newBeta.Enabled;

            bool content = newAlpha.EntityExists(SphereEntityId)
                && newBeta.EntityExists(SphereEntityId)
                && Near(newAlpha.GetComponent<Transform>(SphereEntityId)!.position, new float3(7f, 0f, 0f))
                && Near(newAlpha.GetComponent<SDFSphere>(SphereEntityId)!.radius, 4.5f)
                && Near(newBeta.GetComponent<Transform>(SphereEntityId)!.position,
                    new float3(BetaSpherePosition.x + 3f, BetaSpherePosition.y + 1f, BetaSpherePosition.z))
                && Near(newBeta.GetComponent<SDFSphere>(SphereEntityId)!.radius, 9.5f)
                && Near(newAlpha.GetComponent<EngineEnvironment>(EnvironmentEntityId)!.ambientStrength,
                    AlphaAmbientStrength)
                && Near(newBeta.GetComponent<EngineEnvironment>(EnvironmentEntityId)!.ambientStrength,
                    BetaAmbientStrength);

            bool systems = FindSystem(newAlpha, markerTypeName) != null
                && FindSystem(newBeta, markerTypeName) != null
                && FindSystem(newAlpha, MoverSystemTypeName) != null
                && FindSystem(newBeta, MoverSystemTypeName) != null
                && !ReferenceEquals(FindSystem(newAlpha, MoverSystemTypeName),
                    FindSystem(newBeta, MoverSystemTypeName));

            alpha = newAlpha;
            beta = newBeta;

            return (replaced && order && active && enabled && content && systems)
                || Fail($"loaded={loaded.Count} replaced={replaced} order={order} active={active} " +
                    $"enabled={enabled} content={content} systems={systems} " +
                    $"alpha={newAlpha.GetComponent<Transform>(SphereEntityId)?.position}/" +
                    $"{newAlpha.GetComponent<SDFSphere>(SphereEntityId)?.radius}/" +
                    $"{newAlpha.GetComponent<EngineEnvironment>(EnvironmentEntityId)?.ambientStrength} " +
                    $"beta={newBeta.GetComponent<Transform>(SphereEntityId)?.position}/" +
                    $"{newBeta.GetComponent<SDFSphere>(SphereEntityId)?.radius}/" +
                    $"{newBeta.GetComponent<EngineEnvironment>(EnvironmentEntityId)?.ambientStrength}");
        }

        private static bool WorldWindowShowsWorlds()
        {
            Window? host = null;
            try
            {
                EditorProgram.BuildAvaloniaApp().SetupWithoutStarting();
                Directory.CreateDirectory(artifactDirectory);

                WorldManager.SetWorldEnabled(alpha, true);
                WorldManager.SetWorldEnabled(beta, true);
                WorldManager.SetActiveWorld(alpha);
                List<World> loaded = [.. WorldManager.LoadedWorlds];

                WorldWindow window = new();
                host = new Window
                {
                    Width = 440,
                    Height = 680,
                    Content = window,
                    Background = new SolidColorBrush(Color.FromRgb(34, 34, 34)),
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    WindowDecorations = WindowDecorations.None,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Position = new PixelPoint(-20000, -20000),
                };
                host.Show();
                Pump();
                LayOut(window, 440, 680);
                window.RefreshEntityList();
                Pump();
                LayOut(window, 440, 680);

                List<Border> sections = [.. FindDescendants<Border>(window).Where(border => border.Classes.Contains("world-section"))];
                if (sections.Count != loaded.Count)
                    return Fail($"{sections.Count} world sections, expected {loaded.Count}");

                List<string?> sectionNames = [.. sections
                    .Select(section => FindDescendants<TextBlock>(section)
                        .FirstOrDefault(block => block.Classes.Contains("world-section-name"))?.Text)];
                List<string> expectedNames = [.. loaded.Select(world => world.Name)];
                if (!sectionNames.SequenceEqual(expectedNames))
                    return Fail($"sections [{string.Join(", ", sectionNames)}], expected [{string.Join(", ", expectedNames)}]");

                // The active world's section header is highlighted; the others are not.
                foreach (Border section in sections)
                {
                    string? name = FindDescendants<TextBlock>(section)
                        .FirstOrDefault(block => block.Classes.Contains("world-section-name"))?.Text;
                    Border? header = FindDescendants<Border>(section)
                        .FirstOrDefault(border => border.Classes.Contains("world-section-header"));
                    if (header == null) return Fail($"world section '{name}' has no header");

                    bool expectedActive = name == alpha.Name;
                    if (header.Classes.Contains("active") != expectedActive)
                        return Fail($"world section '{name}' active highlight is wrong");
                }

                List<Button?> eyes = [.. sections
                    .Select(section => FindDescendants<Button>(section)
                        .FirstOrDefault(button => button.Classes.Contains("world-section-eye")))];
                if (eyes.Any(eye => eye == null)) return Fail("a world section has no enable/disable eye");

                // Both worlds are loaded, so each section may offer a close control.
                List<Button?> closes = [.. sections
                    .Select(section => FindDescendants<Button>(section)
                        .FirstOrDefault(button => button.Classes.Contains("world-section-close")))];
                if (closes.Any(close => close == null || !close.IsVisible))
                    return Fail("a loaded world has no visible close button");

                // A disabled world dims and shows the closed-eye icon.
                World disabledWorld = loaded.First(world => !ReferenceEquals(world, alpha));
                WorldManager.SetWorldEnabled(disabledWorld, false);
                window.RefreshEntityList();
                Pump();
                LayOut(window, 440, 680);

                Border? disabledSection = sections.FirstOrDefault(section =>
                    FindDescendants<TextBlock>(section).Any(block =>
                        block.Classes.Contains("world-section-name") && block.Text == disabledWorld.Name));
                if (disabledSection == null) return Fail("the disabled world's section disappeared");
                MaterialIcon? disabledEye = FindDescendants<MaterialIcon>(disabledSection)
                    .FirstOrDefault(icon => icon.Classes.Contains("world-section-eye-icon"));
                bool disabledChrome = disabledSection.Classes.Contains("disabled")
                    && disabledEye?.Kind == MaterialIconKind.EyeOffOutline;
                if (!disabledChrome) return Fail("the disabled world's section did not dim the eye");

                WorldManager.SetWorldEnabled(disabledWorld, true);
                window.RefreshEntityList();
                Pump();
                LayOut(window, 440, 680);

                string screenshot = Path.Combine(artifactDirectory, "world-window-two-worlds.png");
                RenderControl(window, 440, 680, screenshot);
                Console.WriteLine($"        world window screenshot -> {screenshot}");

                return true;
            }
            catch (Exception ex)
            {
                return Fail($"{ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                host?.Close();
            }
        }

        #endregion

        #region setup

        private static bool Setup()
        {
            try
            {
                testRoot = Path.Combine(Path.GetTempPath(), $"DivisionEngineMultiWorldTest_{Guid.NewGuid():N}");
                projectDirectory = Path.Combine(testRoot, ProjectName);
                Directory.CreateDirectory(Path.Combine(projectDirectory, "Assets"));

                File.WriteAllText(Path.Combine(projectDirectory, ProjectName + ".divp"),
                    Serialize.Default(new DivisionProject(ProjectName)));

                // A test-only script system: each world instantiates its own copy, which is what
                // proves play-mode updates stay inside their world.
                File.WriteAllText(Path.Combine(projectDirectory, "Assets", MoverSystemTypeName + ".cs"),
                    MoverSystemSource);

                // The editor installs the compiler during App startup; CLI commands bypass
                // that path. Without it world loads wait forever for script assemblies.
                ScriptCompilationPipeline.SetCompiler(new RoslynScriptCompiler());

                if (!ProjectManager.LoadProject(projectDirectory))
                {
                    Console.Error.WriteLine($"multiworldtest: could not load the test project '{projectDirectory}'.");
                    return false;
                }

                if (!WaitForScriptsToLoad())
                {
                    Console.Error.WriteLine("multiworldtest: timed out waiting for the project scripts to load.");
                    return false;
                }

                AssetDatabase.StopFileWatcher();

                ScriptCompileResult? compile = ScriptCompilationPipeline.LastResult;
                if (compile is not { Success: true })
                {
                    Console.Error.WriteLine($"multiworldtest: the test project's scripts failed to compile: " +
                        FormatDiagnostics(compile));
                    return false;
                }

                // A project without world files opens a default world first; the loaded set then
                // grows additively until only Alpha and Beta remain.
                World? defaultWorld = WorldManager.CurrentWorld;
                if (defaultWorld == null)
                {
                    Console.Error.WriteLine("multiworldtest: the empty test project did not open a default world.");
                    return false;
                }

                WorldData alphaData = BuildWorldData("Alpha", AlphaCameraPosition, AlphaSpherePosition,
                    AlphaSphereRadius, AlphaAmbientStrength, AlphaTerrainPosition, terrainSeed: 7);
                WorldData betaData = BuildWorldData("Beta", BetaCameraPosition, BetaSpherePosition,
                    BetaSphereRadius, BetaAmbientStrength, BetaTerrainPosition, terrainSeed: 19);

                if (!WorldStore.Create(AlphaRelativePath, alphaData))
                {
                    Console.Error.WriteLine($"multiworldtest: could not create '{AlphaRelativePath}'.");
                    return false;
                }

                if (!WorldStore.Create(BetaRelativePath, betaData))
                {
                    Console.Error.WriteLine($"multiworldtest: could not create '{BetaRelativePath}'.");
                    return false;
                }

                if (!ProjectManager.OpenWorld(AlphaRelativePath, out string? alphaError))
                {
                    Console.Error.WriteLine($"multiworldtest: could not open Alpha: {alphaError}");
                    return false;
                }

                if (!ProjectManager.OpenWorld(BetaRelativePath, out string? betaError))
                {
                    Console.Error.WriteLine($"multiworldtest: could not open Beta: {betaError}");
                    return false;
                }

                // Leave exactly Alpha and Beta loaded, in open order.
                if (!ProjectManager.CloseWorld(defaultWorld, out string? closeError))
                {
                    Console.Error.WriteLine($"multiworldtest: could not close the project's default world: {closeError}");
                    return false;
                }

                List<World> loaded = [.. WorldManager.LoadedWorlds];
                if (loaded.Count != 2)
                {
                    Console.Error.WriteLine($"multiworldtest: expected 2 loaded worlds, found {loaded.Count} " +
                        $"[{string.Join(", ", loaded.Select(world => world.Name))}].");
                    return false;
                }

                alpha = loaded.FirstOrDefault(world => world.Name == "Alpha")!;
                beta = loaded.FirstOrDefault(world => world.Name == "Beta")!;
                if (alpha == null || beta == null)
                {
                    Console.Error.WriteLine("multiworldtest: Alpha and Beta were not both loaded.");
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"multiworldtest: setup threw: {ex}");
                return false;
            }
        }

        /// <summary>
        /// Builds one world's serialized data. Entity IDs deliberately collide with the other
        /// world while the transforms and component values differ.
        /// </summary>
        private static WorldData BuildWorldData(
            string name, float3 cameraPosition, float3 spherePosition, float sphereRadius,
            float ambientStrength, float3 terrainPosition, int terrainSeed)
        {
            World world = new(name);

            world.AddEntityWithId(CameraEntityId, "Camera");
            world.AddComponent(CameraEntityId, new Transform { position = cameraPosition });
            world.AddComponent(CameraEntityId, new Camera { isActive = true, nearClip = 0.05f, farClip = 5000f });

            world.AddEntityWithId(EnvironmentEntityId, "Environment");
            world.AddComponent(EnvironmentEntityId, new EngineEnvironment { ambientStrength = ambientStrength });

            world.AddEntityWithId(SphereEntityId, "Sphere");
            world.AddComponent(SphereEntityId, new Transform { position = spherePosition });
            world.AddComponent(SphereEntityId, new SDFSphere { radius = sphereRadius });
            world.AddComponent(SphereEntityId, new SDFMaterial());

            world.AddEntityWithId(TerrainEntityId, "Terrain");
            world.AddComponent(TerrainEntityId, new Transform { position = terrainPosition });
            world.AddComponent(TerrainEntityId, new SDFTerrain
            {
                infinite = false,
                fixedQuadtree = false,
                size = 64f,
                height = 12f,
                heightmapSize = 64,
                erosion = false,
                seed = terrainSeed,
            });

            return new WorldData(world);
        }

        private static void Teardown()
        {
            try
            {
                RenderPipeline.DeterministicCapture = false;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"multiworldtest: could not reset render flags: {ex.Message}");
            }

            try
            {
                if (ProjectManager.IsCurrentLoaded) ProjectManager.CloseProject();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"multiworldtest: project cleanup failed: {ex.Message}");
            }

            try
            {
                WorldManager.ClearAllWorlds();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"multiworldtest: world cleanup failed: {ex.Message}");
            }

            if (testRoot.Length == 0) return;

            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (Directory.Exists(testRoot)) Directory.Delete(testRoot, recursive: true);
                    return;
                }
                catch (Exception ex) when (attempt < 2)
                {
                    Console.Error.WriteLine($"multiworldtest: could not delete the temp project yet ({ex.Message}); retrying.");
                    Thread.Sleep(250);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"multiworldtest: could not delete '{testRoot}': {ex.Message}");
                }
            }
        }

        #endregion

        #region helpers

        private static void Check(string name, Func<bool> check)
        {
            try
            {
                if (check())
                {
                    passed++;
                    Console.WriteLine($"  PASS  {name}");
                }
                else
                {
                    failed++;
                    Console.WriteLine($"  FAIL  {name}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  FAIL  {name} ({ex.GetType().Name}: {ex.Message})");
            }
        }

        private static void Skip(string name, string reason)
        {
            skipped++;
            Console.WriteLine($"  SKIP  {name} ({reason})");
        }

        private static bool Fail(string detail)
        {
            Console.WriteLine($"        {detail}");
            return false;
        }

        /// <summary>Feeds every enabled loaded world's systems a render pass, like a frame does.</summary>
        private static void RenderEnabledWorlds()
        {
            foreach (World world in WorldManager.LoadedWorlds)
            {
                if (!world.Enabled) continue;
                world.CallRender();
            }
        }

        private static uint AddMoverBox(World world, float3 position)
        {
            uint entity = world.CreateEntity(MoverEntityName);
            world.AddComponent(entity, new Transform { position = position });
            world.AddComponent(entity, new SDFBox { size = new float3(1f, 1f, 1f) });
            return entity;
        }

        private static SystemBase? FindSystem(World world, string typeName) =>
            world.systems.FirstOrDefault(system => system.GetType().Name == typeName);

        private static int ReadStaticInt(Type type, string fieldName)
        {
            FieldInfo? field = type.GetField(fieldName, BindingFlags.Public | BindingFlags.Static);
            return field?.GetValue(null) is int value ? value : -1;
        }

        private static bool TryGetTerrainIndexFromWorld(World world, out int index)
        {
            (_, SDFObjectDTO[] objects, _) = SDFRenderSystem.GetFullWorldSDFData(world);
            foreach (SDFObjectDTO sdfObject in objects)
            {
                if (sdfObject.type != 9 || sdfObject.entityID != TerrainEntityId) continue;
                index = sdfObject.terrainDataIndex;
                return true;
            }

            index = -1;
            return false;
        }

        private static bool Near(float a, float b) => Math.Abs(a - b) < 1e-4f;

        private static bool Near(float3 a, float3 b) => Near(a.x, b.x) && Near(a.y, b.y) && Near(a.z, b.z);

        /// <summary>
        /// Waits for the load-time script pass to finish. ProjectManager refuses to save a
        /// world until that pass has replayed script-defined components, so a test that
        /// saves right after opening a project has to wait for it.
        /// </summary>
        private static bool WaitForScriptsToLoad()
        {
            if (ScriptCompilationPipeline.CurrentLoadContext != null) return true;

            using ManualResetEventSlim loaded = new(false);
            void OnScriptsLoaded(ScriptLoadContext context) => loaded.Set();

            ScriptCompilationPipeline.ScriptsLoaded += OnScriptsLoaded;
            try
            {
                if (loaded.Wait(TimeSpan.FromMinutes(2))) return true;
                Console.Error.WriteLine("multiworldtest: timed out waiting for the project scripts to load.");
                return false;
            }
            finally
            {
                ScriptCompilationPipeline.ScriptsLoaded -= OnScriptsLoaded;
            }
        }

        private static string FormatDiagnostics(ScriptCompileResult? result)
        {
            if (result == null) return "no compile result";

            List<string> messages = [.. result.Diagnostics
                .Where(diagnostic => diagnostic.Severity == ScriptDiagnosticSeverity.Error)
                .Select(diagnostic => diagnostic.ToString())];
            return messages.Count == 0 ? "no error diagnostics" : string.Join(" | ", messages);
        }

        private static bool HasFlag(string[] args, string flag) =>
            args.Any(arg => string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase));

        private static string GetString(string[] args, string option, string fallback)
        {
            int index = Array.FindIndex(args, arg => string.Equals(arg, option, StringComparison.OrdinalIgnoreCase));
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
        }

        private static void Pump()
        {
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
            Dispatcher.UIThread.RunJobs();
        }

        private static void LayOut(Control control, double width, double height)
        {
            control.Measure(new Size(width, height));
            control.Arrange(new Rect(0, 0, width, height));
            Dispatcher.UIThread.RunJobs();
        }

        private static List<T> FindDescendants<T>(Control root) where T : Control
        {
            List<T> found = [];
            void Walk(Control control)
            {
                if (control is T match) found.Add(match);
                foreach (Control child in control.GetVisualChildren().OfType<Control>()) Walk(child);
            }
            Walk(root);
            return found;
        }

        private static void RenderControl(Control control, double width, double height, string path)
        {
            LayOut(control, width, height);

            PixelSize pixelSize = new(
                (int)Math.Ceiling(control.Bounds.Width),
                (int)Math.Ceiling(control.Bounds.Height));
            if (pixelSize.Width <= 0 || pixelSize.Height <= 0)
                throw new InvalidOperationException("the world window laid out to an empty size");

            using RenderTargetBitmap bitmap = new(pixelSize, new Vector(96, 96));
            bitmap.Render(control);
            using FileStream stream = File.Create(path);
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        }

        #endregion
    }
}
