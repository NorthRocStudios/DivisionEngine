//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DivisionEngine.Components;
using DivisionEngine.Components.Lights;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Assets;
using DivisionEngine.Projects.Scripting;
using DivisionEngine.Rendering.Atmosphere;
using DivisionEngine.Serialization;
using Material.Icons.Avalonia;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Environment = System.Environment;
using Transform = DivisionEngine.Components.Transform;
using static DivisionEngine.Editor.CliArgs;
using static DivisionEngine.Editor.CliChecks;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Headless checks for worlds as project assets: where world files live, when they need
    /// saving, how existing projects migrate, and how the World window presents them.
    /// Invoked as <c>DivisionEngine.Editor.exe --cli worldtest [--ui]</c>.
    /// </summary>
    internal static class WorldTest
    {

        private static string testRoot = string.Empty;
        private static string projectDirectory = string.Empty;
        private static string artifactDirectory = string.Empty;
        private static bool renderWindow;

        /// <summary>Runs every world-asset check. Exits 1 when any check fails.</summary>
        public static bool Run(string[] args)
        {
            CliArgs.Validate(args, new[] { "--ui", "--out" });
            CliChecks.Reset();
            Console.WriteLine("divisioncli worldtest: world assets and World window checks");


            renderWindow = HasFlag(args, "--ui");
            artifactDirectory = GetString(args, "--out",
                Path.Combine(Environment.CurrentDirectory, "artifacts", "worlds"));

            // These two run before a project is opened: they are the editor's project-less
            // starting state.
            Check("a world exists when no project is loaded", DefaultWorldExists);
            Check("a world without a file needs saving", UnsavedWorldIsDirty);

            if (!Setup())
            {
                DivisionCLI.SetExitCode(1);
                return true;
            }

            try
            {
                Check("saving a project stores its world under Assets/Worlds", SavingWritesWorldAsset);
                Check("a saved world reports no unsaved changes", SavedWorldIsClean);
                Check("editing a world marks it as needing a save", EditingMarksWorldDirty);
                Check("the editor camera is not persisted and does not dirty the world", EditorCameraIsTransient);
                Check("reopening a project restores its active world", ReopeningRestoresWorld);
                Check("legacy worlds next to the project file migrate into Assets", LegacyWorldMigrates);
                Check("moving a world asset keeps the open world attached", WorldAssetRenameFollows);
                Check("new worlds start from the starter scene", StarterWorldTemplate);
                Check("world names are validated before creation", WorldNameValidation);
                Check("creating a world saves it as an asset and opens it", CreatingWorldOpensIt);
                Check("opening a world asset switches the editor", OpeningWorldSwitches);

                if (renderWindow)
                {
                    Check("the world window lists the world, its entities and its save state", WorldWindowChrome);
                    Check("double-clicking a world asset loads it in tile and list views", WorldAssetDoubleClickLoads);
                }
                else
                    Skip("the world window lists the world, its entities and its save state",
                        "pass --ui to render the window offscreen");

                Check("current-format worlds keep removed ocean/fluid cards removed", CurrentFormatSkipsRemovedCards);
                Check("creating a project saves its default world as an asset", NewProjectSavesDefaultWorld);
            }
            finally
            {
                Teardown();
            }

            Console.WriteLine();
            Console.WriteLine(CliChecks.Json(includeSkipped: true));
            Console.WriteLine(CliChecks.Failed == 0 ? "worldtest: PASS" : "worldtest: FAIL");

            DivisionCLI.SetExitCode(CliChecks.Failed == 0 ? 0 : 1);
            return true;
        }

        #region checks

        private static bool DefaultWorldExists()
        {
            WorldManager.ClearAllWorlds();
            World world = WorldManager.EnsureDefaultWorld();
            bool sameWorld = ReferenceEquals(world, WorldManager.EnsureDefaultWorld());
            return ProjectManager.IsCurrentLoaded == false
                && sameWorld
                && world.Name == WorldStore.DefaultWorldName
                && world.File == null;
        }

        private static bool UnsavedWorldIsDirty() =>
            WorldStore.HasUnsavedChanges(WorldManager.CurrentWorld!);

        private static bool SavingWritesWorldAsset()
        {
            bool saved = ProjectManager.SaveCurrentProject();
            World world = WorldManager.CurrentWorld!;

            string expectedRelative = Path.Combine("Assets", "Worlds", "default.wld");
            string expectedFull = Path.Combine(projectDirectory, expectedRelative);
            AssetMetadata? metadata = AssetDatabase.GetAssetMetadataByPath(expectedRelative);
            WorldData? savedWorld = File.Exists(expectedFull)
                ? Deserialize.Default<WorldData>(File.ReadAllText(expectedFull)) : null;
            DivisionProject? savedProject = Deserialize.Default<DivisionProject>(
                File.ReadAllText(Path.Combine(projectDirectory, "WorldTest.divp")));

            return saved
                && File.Exists(expectedFull)
                && !File.Exists(Path.Combine(projectDirectory, "default.wld"))
                && metadata?.Type == AssetType.World
                && !string.IsNullOrEmpty(metadata.ID)
                && world.File?.RelativePath == expectedRelative
                && world.File?.AssetId == metadata.ID
                && ProjectManager.CurrentProjectData?.ActiveWorld == expectedRelative
                && savedWorld?.FormatVersion == WorldData.CurrentFormatVersion
                && savedProject?.FormatVersion == DivisionProject.CurrentFormatVersion;
        }

        private static bool SavedWorldIsClean() =>
            !WorldStore.HasUnsavedChanges(WorldManager.CurrentWorld!);

        private static bool EditingMarksWorldDirty()
        {
            World world = WorldManager.CurrentWorld!;
            world.CreateEntity("Edited");

            bool dirty = WorldStore.HasUnsavedChanges(world);
            bool saved = ProjectManager.SaveCurrentProject();

            return dirty && saved && !WorldStore.HasUnsavedChanges(world);
        }

        private static bool EditorCameraIsTransient()
        {
            World world = WorldManager.CurrentWorld!;
            bool cleanBefore = !WorldStore.HasUnsavedChanges(world);

            // The editor camera system adds its entity straight to the world's entity set,
            // deliberately not through AddEntityWithId: it must not move NextEntityId.
            world.entities.Add(EditorCamera.EditorCameraId);
            world.AddComponent(EditorCamera.EditorCameraId, new Transform { position = new float3(1f, 2f, 3f) });
            world.AddComponent(EditorCamera.EditorCameraId, new Camera());
            world.AddComponent(EditorCamera.EditorCameraId, new EditorCamera());

            bool cleanAfterAdd = !WorldStore.HasUnsavedChanges(world);

            world.GetComponent<Transform>(EditorCamera.EditorCameraId)!.position = new float3(9f, 9f, 9f);
            bool cleanAfterMove = !WorldStore.HasUnsavedChanges(world);

            // Force a write even though the world is clean, then inspect what was written.
            bool saved = WorldStore.Save(world);
            string fullPath = Path.Combine(projectDirectory, world.File!.RelativePath);
            WorldData? data = Deserialize.Default<WorldData>(File.ReadAllText(fullPath));

            bool noCameraEntity = data != null && data.Entities.All(entity => entity.Id != EditorCamera.EditorCameraId);
            bool noCameraComponent = data != null && data.Entities
                .SelectMany(entity => entity.Components)
                .All(component => component.TypeName != typeof(EditorCamera).FullName);

            return cleanBefore && cleanAfterAdd && cleanAfterMove && saved && noCameraEntity && noCameraComponent;
        }

        private static bool ReopeningRestoresWorld()
        {
            World before = WorldManager.CurrentWorld!;
            uint marker = before.CreateEntity("Reloaded");

            string expectedPath = before.File!.RelativePath;
            if (!ProjectManager.SaveCurrentProject()) return false;
            if (!ProjectManager.LoadProject(projectDirectory)) return false;
            if (!WaitForScriptsToLoad()) return false;
            AssetDatabase.StopFileWatcher();

            World? world = WorldManager.CurrentWorld;
            return world != null
                && !ReferenceEquals(world, before)
                && world.File?.RelativePath == expectedPath
                && !string.IsNullOrEmpty(world.File?.AssetId)
                && world.EntityExists(marker)
                && world.GetComponent<Name>(marker)?.name == "Reloaded"
                && !WorldStore.HasUnsavedChanges(world);
        }

        private static bool LegacyWorldMigrates()
        {
            // Build a project the way older builds wrote it: no FormatVersion, one world
            // next to the .divp, Environment without the newer settings components, and a
            // CloudSettings save from before cloudProfileVersion existed.
            string legacyDirectory = Path.Combine(testRoot, "LegacyProject");
            Directory.CreateDirectory(Path.Combine(legacyDirectory, "Assets"));
            File.WriteAllText(Path.Combine(legacyDirectory, "LegacyProject.divp"),
                Serialize.Default(new DivisionProject("LegacyProject") { FormatVersion = 0 }));

            World legacy = new("default");
            uint marker = legacy.CreateEntity("FromLegacy");
            uint environment = legacy.CreateEntity("Environment");
            legacy.AddComponent(environment, new DivisionEngine.Components.Environment());
            legacy.AddComponent(environment, new CloudSettings { cloudsEnabled = false });
            WorldData legacyData = new(legacy) { FormatVersion = 0 };
            ComponentData? cloudData = legacyData.Entities
                .SelectMany(entity => entity.Components)
                .FirstOrDefault(component => component.TypeName == typeof(CloudSettings).FullName);
            cloudData?.Properties.Remove(nameof(CloudSettings.cloudProfileVersion));
            File.WriteAllText(Path.Combine(legacyDirectory, "default.wld"),
                Serialize.Default(legacyData));

            if (!ProjectManager.LoadProject(legacyDirectory)) return false;
            if (!WaitForScriptsToLoad()) return false;
            AssetDatabase.StopFileWatcher();

            string expectedRelative = Path.Combine("Assets", "Worlds", "default.wld");
            string expectedFull = Path.Combine(legacyDirectory, expectedRelative);
            AssetMetadata? metadata = AssetDatabase.GetAssetMetadataByPath(expectedRelative);
            World? world = WorldManager.CurrentWorld;
            bool oldCardsDefaultOff = world != null
                && world.QueryData<OceanSettings>().Any(pair => !pair.Item2.oceanEnabled)
                && world.QueryData<FluidSettings>().Any(pair => !pair.Item2.fluidEnabled);
            bool cloudMigrated = world != null
                && world.QueryData<CloudSettings>().Any(pair =>
                    pair.Item2.cloudProfileVersion == CloudKindProfiles.CurrentVersion &&
                    MathF.Abs(pair.Item2.cloud1Warp - 0.05f) < 1e-4f);
            bool cleanAfterLoad = world != null && !WorldStore.HasUnsavedChanges(world);

            // A clean world is not rewritten by SaveCurrentProject, so force the world write
            // to verify the migrated data is persisted with the current format version.
            bool forcedWorldSave = world != null && WorldStore.Save(world);
            bool saved = ProjectManager.SaveCurrentProject();
            DivisionProject? savedProject = Deserialize.Default<DivisionProject>(
                File.ReadAllText(Path.Combine(legacyDirectory, "LegacyProject.divp")));
            WorldData? savedWorld = Deserialize.Default<WorldData>(File.ReadAllText(expectedFull));

            return world != null
                && File.Exists(expectedFull)
                && !File.Exists(Path.Combine(legacyDirectory, "default.wld"))
                && metadata?.Type == AssetType.World
                && world.EntityExists(marker)
                && world.GetComponent<Name>(marker)?.name == "FromLegacy"
                && oldCardsDefaultOff
                && cloudMigrated
                && cleanAfterLoad
                && forcedWorldSave
                && saved
                && savedProject?.FormatVersion == DivisionProject.CurrentFormatVersion
                && savedWorld?.FormatVersion == WorldData.CurrentFormatVersion;
        }

        private static bool CurrentFormatSkipsRemovedCards()
        {
            // A current-format world with no OceanSettings/FluidSettings must keep those
            // components removed (only old-format worlds get the cards added).
            string currentDirectory = Path.Combine(testRoot, "CurrentProject");
            Directory.CreateDirectory(Path.Combine(currentDirectory, "Assets", "Worlds"));
            File.WriteAllText(Path.Combine(currentDirectory, "CurrentProject.divp"),
                Serialize.Default(new DivisionProject("CurrentProject")));

            World source = new("default");
            uint environment = source.CreateEntity("Environment");
            source.AddComponent(environment, new DivisionEngine.Components.Environment());
            File.WriteAllText(Path.Combine(currentDirectory, "Assets", "Worlds", "default.wld"),
                Serialize.Default(new WorldData(source)));

            if (!ProjectManager.LoadProject(currentDirectory)) return false;
            if (!WaitForScriptsToLoad()) return false;
            AssetDatabase.StopFileWatcher();

            World? world = WorldManager.CurrentWorld;
            return world != null
                && !world.QueryData<OceanSettings>().Any()
                && !world.QueryData<FluidSettings>().Any()
                && !world.QueryData<CloudSettings>().Any()
                && !WorldStore.HasUnsavedChanges(world)
                && ProjectManager.CurrentProjectData?.FormatVersion == DivisionProject.CurrentFormatVersion;
        }

        private static bool WorldAssetRenameFollows()
        {
            World world = WorldManager.CurrentWorld!;
            string oldRelative = world.File!.RelativePath;
            string assetId = world.File.AssetId!;

            AssetRenameResult rename = AssetDatabase.RenameAsset(assetId, "renamed.wld");
            if (!rename.Success) return false;

            string newRelative = Path.Combine("Assets", "Worlds", "renamed.wld");
            bool pathFollowed = world.File.RelativePath == newRelative;
            bool nameFollowed = world.Name == "renamed";
            bool registryFollowed = ReferenceEquals(WorldManager.GetWorld("renamed"), world);
            bool stillClean = !WorldStore.HasUnsavedChanges(world);

            // Saving only has to write the project here: the world file itself did not change.
            bool saved = ProjectManager.SaveCurrentProject();
            string projectPath = ProjectManager.CurrentProjectPath!;

            bool result = pathFollowed
                && nameFollowed
                && registryFollowed
                && stillClean
                && saved
                && File.Exists(Path.Combine(projectPath, newRelative))
                && !File.Exists(Path.Combine(projectPath, oldRelative))
                && ProjectManager.CurrentProjectData?.ActiveWorld == newRelative;

            if (!result)
            {
                Console.WriteLine($"        path={pathFollowed} name={nameFollowed} registry={registryFollowed} " +
                    $"clean={stillClean} saved={saved} " +
                    $"newFile={File.Exists(Path.Combine(projectPath, newRelative))} " +
                    $"oldGone={!File.Exists(Path.Combine(projectPath, oldRelative))} " +
                    $"active={ProjectManager.CurrentProjectData?.ActiveWorld}");
            }

            return result;
        }

        private static bool StarterWorldTemplate()
        {
            WorldData data = WorldTemplates.CreateStarterSceneData("Template World");
            List<string> names = [.. data.Entities.Select(EntityName)];

            return data.Entities.Count == 3
                && data.NextEntityId == 3
                && names.SequenceEqual(["Camera", "Environment", "Sun"])
                && data.Entities[0].Components.Any(component => component.TypeName == typeof(Camera).FullName)
                && data.Entities[1].Components.Any(component =>
                    component.TypeName == typeof(DivisionEngine.Components.Environment).FullName)
                && data.Entities[2].Components.Any(component => component.TypeName == typeof(DirectionalLight).FullName);
        }

        private static bool WorldNameValidation()
        {
            bool emptyRejected = WorldNameDialog.ValidateName("  ", []) != null;
            bool duplicateRejected = WorldNameDialog.ValidateName("Existing", ["Other", "Existing"]) != null;
            bool extensionDropped = WorldNameDialog.NormalizeName("Level.wld") == "Level";
            bool validAccepted = WorldNameDialog.ValidateName("Level", ["Other"]) == null;
            bool invalidCharactersRejected = WorldNameDialog.ValidateName("Bad|Name", []) != null;

            return emptyRejected && duplicateRejected && extensionDropped &&
                   validAccepted && invalidCharactersRejected;
        }

        private static bool CreatingWorldOpensIt()
        {
            World previous = WorldManager.CurrentWorld!;
            previous.CreateEntity("KeptBySwitch"); // unsaved edit that the switch has to preserve

            bool created = EditorWorlds.CreateWorld(WorldStore.WorldsFolder, "Created World", out string? error);
            World? current = WorldManager.CurrentWorld;

            string relative = Path.Combine("Assets", "Worlds", "Created World.wld");
            AssetMetadata? metadata = AssetDatabase.GetAssetMetadataByPath(relative);

            bool previousSaved = previous.File != null
                && !WorldStore.HasUnsavedChanges(previous)
                && EntityNames(previous).Contains("KeptBySwitch");

            HashSet<string> names = current == null ? [] : EntityNames(current);
            bool starterScene = current != null
                && names.SetEquals(["Camera", "Environment", "Sun"])
                && current.GetEntityIds().Count(id => id != EditorCamera.EditorCameraId) == 3;

            // The editor camera system flips scene-camera active flags on its first frame;
            // that editor-managed state must not make the new world look unsaved.
            current?.CallEditorUpdate();
            bool cleanAfterEditorFrame = current != null && !WorldStore.HasUnsavedChanges(current);

            return created
                && error == null
                && current != null
                && !ReferenceEquals(current, previous)
                && current.Name == "Created World"
                && current.File?.RelativePath == relative
                && metadata?.Type == AssetType.World
                && starterScene
                && previousSaved
                && cleanAfterEditorFrame
                && ProjectManager.CurrentProjectData?.ActiveWorld == relative;
        }

        private static bool OpeningWorldSwitches()
        {
            string renamedPath = Path.Combine("Assets", "Worlds", "renamed.wld");
            bool opened = EditorWorlds.OpenWorld(renamedPath, out string? error);
            World? renamed = WorldManager.CurrentWorld;

            bool switched = opened
                && error == null
                && renamed?.Name == "renamed"
                && renamed.File?.RelativePath == renamedPath
                && EntityNames(renamed).Contains("KeptBySwitch")
                && ProjectManager.CurrentProjectData?.ActiveWorld == renamedPath
                && !WorldStore.HasUnsavedChanges(renamed);

            string createdPath = Path.Combine("Assets", "Worlds", "Created World.wld");
            bool reopened = EditorWorlds.OpenWorld(createdPath, out string? reopenError);
            World? created = WorldManager.CurrentWorld;

            return switched
                && reopened
                && reopenError == null
                && created?.Name == "Created World"
                && created.File?.RelativePath == createdPath
                && ProjectManager.CurrentProjectData?.ActiveWorld == createdPath
                && !WorldStore.HasUnsavedChanges(created);
        }

        private static string EntityName(EntityData entity) =>
            entity.Components
                .FirstOrDefault(component => component.TypeName == typeof(Name).FullName)
                ?.Properties.GetValueOrDefault("name") ?? string.Empty;

        private static HashSet<string> EntityNames(World world) =>
            [.. world.Query<Name>()
                .Select(entityId => world.GetComponent<Name>(entityId)?.name)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name!)];

        private static bool NewProjectSavesDefaultWorld()
        {
            if (ProjectManager.IsCurrentLoaded) ProjectManager.CloseProject();
            WorldManager.ClearAllWorlds();
            World world = WorldManager.EnsureDefaultWorld();

            string freshDirectory = Path.Combine(testRoot, "FreshProject");
            bool saved = ProjectManager.SaveNewProject("FreshProject", freshDirectory);
            if (!saved) return false;
            AssetDatabase.StopFileWatcher();

            string relative = Path.Combine("Assets", "Worlds", "default.wld");
            AssetMetadata? metadata = AssetDatabase.GetAssetMetadataByPath(relative);
            World? current = WorldManager.CurrentWorld;
            DivisionProject? savedProject = Deserialize.Default<DivisionProject>(
                File.ReadAllText(Path.Combine(freshDirectory, "FreshProject.divp")));
            WorldData? savedWorld = Deserialize.Default<WorldData>(
                File.ReadAllText(Path.Combine(freshDirectory, relative)));

            return ReferenceEquals(current, world)
                && File.Exists(Path.Combine(freshDirectory, relative))
                && !File.Exists(Path.Combine(freshDirectory, "default.wld"))
                && current.File?.RelativePath == relative
                && current.File?.AssetId == metadata?.ID
                && ProjectManager.CurrentProjectData?.ActiveWorld == relative
                && !WorldStore.HasUnsavedChanges(current)
                && savedProject?.FormatVersion == DivisionProject.CurrentFormatVersion
                && savedWorld?.FormatVersion == WorldData.CurrentFormatVersion
                && new CloudSettings().cloudProfileVersion == CloudKindProfiles.CurrentVersion;
        }

        private static bool WorldWindowChrome()
        {
            Window? host = null;
            try
            {
                EditorProgram.BuildAvaloniaApp().SetupWithoutStarting();
                Directory.CreateDirectory(artifactDirectory);

                World world = WorldManager.CurrentWorld!;

                WorldWindow window = new();
                host = ShowOffscreenWindow(window, 380, 560);
                LayOut(window, 380, 560);
                window.RefreshEntityList();
                Pump();
                LayOut(window, 380, 560);

                List<Border> sections = [.. FindDescendants<Border>(window).Where(border => border.Classes.Contains("world-section"))];
                int expectedSections = Math.Max(1, WorldManager.LoadedWorlds.Count);
                if (sections.Count != expectedSections)
                    return Fail($"{sections.Count} world sections, expected {expectedSections}");

                Border? worldSection = sections.FirstOrDefault(section =>
                    FindDescendants<TextBlock>(section).Any(block =>
                        block.Classes.Contains("world-section-name") && block.Text == world.Name));
                if (worldSection == null)
                    return Fail($"no world section shows '{world.Name}'");

                List<Border> rows = [.. FindDescendants<Border>(window).Where(border => border.Classes.Contains("world-row"))];
                if (rows.Count == 0) return Fail("the world section has no entity rows");
                if (rows.Any(row => !HasAncestorClass(row, "world-section")))
                    return Fail("an entity row is outside the world section");
                List<Border> worldRows = [.. FindDescendants<Border>(worldSection).Where(border => border.Classes.Contains("world-row"))];
                if (worldRows.Count == 0) return Fail("the active world section has no entity rows");

                MaterialIcon? dirtyDot = FindDescendants<MaterialIcon>(worldSection)
                    .FirstOrDefault(icon => icon.Classes.Contains("world-dirty"));
                if (dirtyDot == null) return Fail("the world header has no save-state dot");
                if (dirtyDot.IsVisible)
                    return Fail("the save-state dot is visible on a world that matches its file");

                // Make an edit: the dot has to appear without waiting for a window refresh.
                uint probe = world.CreateEntity("WindowProbe");
                world.AddComponent(probe, new Transform { position = new float3(0f, 2f, 0f) });
                window.RefreshEntityList();
                Pump();
                if (!dirtyDot.IsVisible) return Fail("the save-state dot is hidden on a world with unsaved changes");

                RenderControl(window, 380, 560, Path.Combine(artifactDirectory, "world-window.png"));
                Console.WriteLine($"        world window screenshot -> {Path.Combine(artifactDirectory, "world-window.png")}");

                // A saved world loses the dot; the window has to refresh it in place.
                if (!ProjectManager.SaveCurrentProject()) return Fail("could not save the test world");
                window.RefreshEntityList();
                Pump();
                if (dirtyDot.IsVisible) return Fail("the save-state dot did not clear after saving");

                // The header chevron collapses the world and its entities.
                Button? toggle = FindDescendants<Button>(worldSection)
                    .FirstOrDefault(button => button.Classes.Contains("world-section-toggle"));
                if (toggle == null) return Fail("the world header has no collapse button");
                if (!worldRows[0].IsEffectivelyVisible) return Fail("entity rows start collapsed");

                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump();
                LayOut(window, 380, 560);
                if (worldRows[0].IsEffectivelyVisible) return Fail("collapsing the world did not hide its entities");

                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump();
                LayOut(window, 380, 560);
                if (!worldRows[0].IsEffectivelyVisible) return Fail("expanding the world did not restore its entities");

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

        /// <summary>
        /// The tile view is a second entry point to the same additive world-open action as
        /// the Properties window's Load World button. It has to reopen a world that is not
        /// currently loaded rather than merely activating an already loaded instance.
        /// </summary>
        private static bool WorldAssetDoubleClickLoads()
        {
            Window? host = null;
            try
            {
                if (!EditorWorlds.CreateWorld(WorldStore.WorldsFolder, "Double Click Target", out string? createError))
                    return Fail($"could not create the target world: {createError}");
                World target = WorldManager.CurrentWorld!;
                World other = WorldManager.LoadedWorlds.FirstOrDefault(candidate => !ReferenceEquals(candidate, target))
                    ?? throw new InvalidOperationException("the test needs a second loaded world");
                string relative = target.File!.RelativePath;
                EditorWorlds.ActivateWorld(other);
                if (!EditorWorlds.CloseWorld(target, out string? closeError))
                    return Fail($"could not unload the target world: {closeError}");
                if (WorldManager.FindLoadedWorld(null, relative) != null)
                    return Fail("the target world is still loaded before the double-click");

                AssetsWindow window = new();
                host = ShowOffscreenWindow(window, 900, 520);
                AssetsWindow.LoadAssets(Path.Combine(ProjectManager.CurrentProjectPath!, "Assets", "Worlds"));
                for (int i = 0; i < 4; i++) Pump();

                List<Border> tiles = [.. FindDescendants<Border>(window)
                    .Where(border => border.Classes.Contains("asset-tile"))];
                Border? targetTile = tiles.FirstOrDefault(tile =>
                    FindDescendants<TextBlock>(tile).Any(block =>
                        block.Classes.Contains("asset-tile-label") &&
                        block.Text != null && block.Text.StartsWith("Double Cli", StringComparison.Ordinal)));
                if (targetTile == null)
                    return Fail($"the world asset tile was not found among {tiles.Count} tile(s)");

                targetTile.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, null)
                {
                    Source = targetTile,
                });
                Pump();
                for (int i = 0; i < 4; i++) Pump();

                World? current = WorldManager.CurrentWorld;
                bool loaded = current != null && WorldManager.IsWorldLoaded(current) &&
                    string.Equals(current.File?.RelativePath, relative, StringComparison.OrdinalIgnoreCase);
                if (!loaded)
                    return Fail($"the target world is not current after the double-click (current='{current?.Name}')");

                // The table view is the second presentation of the same assets. Its row
                // double-click has to take the same route (the table handles pointer input
                // for its own selection, so the handler must run even when the event is
                // marked handled).
                if (!EditorWorlds.CloseWorld(current, out string? listCloseError))
                    return Fail($"could not unload the target world for the list-view check: {listCloseError}");
                for (int i = 0; i < 4; i++) Pump();
                window.ToggleViewState();
                for (int i = 0; i < 4; i++) Pump();
                host.UpdateLayout();

                TableView? table = FindDescendants<TableView>(window).FirstOrDefault();
                TextBlock? rowText = FindDescendants<TextBlock>(window).FirstOrDefault(block =>
                    block.Text == "Double Click Target" &&
                    block.GetVisualAncestors().Any(ancestor => ancestor is TableViewRow));
                if (table == null || rowText == null)
                    return Fail("the world asset row was not found in list view");
                table.SelectedItem = rowText.DataContext;
                Pump();
                rowText.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, null)
                {
                    Source = rowText,
                    // Model the table's selection handler having already consumed the gesture.
                    Handled = true,
                });
                for (int i = 0; i < 4; i++) Pump();

                current = WorldManager.CurrentWorld;
                loaded = current != null && WorldManager.IsWorldLoaded(current) &&
                    string.Equals(current.File?.RelativePath, relative, StringComparison.OrdinalIgnoreCase);
                if (!loaded)
                    return Fail($"the target world is not current after the list-view double-click (current='{current?.Name}')");
                return true;
            }
            catch (Exception ex)
            {
                return Fail($"{ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                host?.Close();
                Pump();
            }
        }

        #endregion

        #region setup

        private static bool Setup()
        {
            try
            {
                testRoot = Path.Combine(Path.GetTempPath(), $"DivisionEngineWorldTest_{Guid.NewGuid():N}");
                projectDirectory = Path.Combine(testRoot, "WorldTest");
                Directory.CreateDirectory(Path.Combine(projectDirectory, "Assets"));
                File.WriteAllText(Path.Combine(projectDirectory, "WorldTest.divp"),
                    Serialize.Default(new DivisionProject("WorldTest")));

                // The editor installs the compiler during App startup; CLI commands bypass
                // that path. Without it a world load waits forever for script assemblies
                // and refuses to save.
                ScriptCompilationPipeline.SetCompiler(new RoslynScriptCompiler());

                // The CLI does not run the editor startup; DefaultWorldExists already made
                // sure a project-less world exists, and the project opens around it.
                if (WorldManager.CurrentWorld == null) WorldManager.EnsureDefaultWorld();

                if (!ProjectManager.LoadProject(projectDirectory))
                {
                    Console.Error.WriteLine($"worldtest: could not load the test project '{projectDirectory}'.");
                    return false;
                }

                if (!WaitForScriptsToLoad()) return false;

                // Every refresh this test needs is explicit; keep the watcher out of it.
                AssetDatabase.StopFileWatcher();
                return true;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"worldtest: setup threw: {ex}");
                return false;
            }
        }

        private static void Teardown()
        {
            try
            {
                if (ProjectManager.IsCurrentLoaded) ProjectManager.CloseProject();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"worldtest: project cleanup failed: {ex.Message}");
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
                    Console.Error.WriteLine($"worldtest: could not delete the temp project yet ({ex.Message}); retrying.");
                    Thread.Sleep(250);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"worldtest: could not delete '{testRoot}': {ex.Message}");
                }
            }
        }

        #endregion

        #region helpers



        private static bool Fail(string detail)
        {
            Console.WriteLine($"        {detail}");
            return false;
        }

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
                Console.Error.WriteLine("worldtest: timed out waiting for the project scripts to load.");
                return false;
            }
            finally
            {
                ScriptCompilationPipeline.ScriptsLoaded -= OnScriptsLoaded;
            }
        }



        private static Window ShowOffscreenWindow(Control content, double width, double height)
        {
            Window host = new()
            {
                Width = width,
                Height = height,
                Content = content,
                Background = new SolidColorBrush(Color.FromRgb(34, 34, 34)),
                ShowInTaskbar = false,
                ShowActivated = false,
                WindowDecorations = WindowDecorations.None,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Position = new PixelPoint(-20000, -20000),
            };
            host.Show();
            Pump();
            return host;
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

        private static bool HasAncestorClass(Control control, string className)
        {
            Visual? parent = control.GetVisualParent();
            while (parent != null)
            {
                if (parent is StyledElement styled && styled.Classes.Contains(className)) return true;
                parent = parent.GetVisualParent();
            }
            return false;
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
