//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Controls;
using DivisionEngine.Components;
using DivisionEngine.Editor.Undo;
using DivisionEngine.Editor.ViewModels;
using DivisionEngine.Editor.Windowing;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Assets;
using DivisionEngine.Projects.Scripting;
using DivisionEngine.Rendering;
using DivisionEngine.Serialization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Headless checks for File &gt; New: the open project is saved, the editor returns to
    /// its startup state (default world, default layout, no project) and the renderer is
    /// rebound to the new world instead of presenting the closed project's last frame.
    /// Invoked as <c>DivisionEngine.Editor.exe --cli newprojecttest</c>.
    /// </summary>
    internal static class NewProjectTest
    {
        private static int passed;
        private static int failed;
        private static string testRoot = string.Empty;
        private static RenderPipeline renderer = null!;

        /// <summary>Runs the File &gt; New checks. Exits 1 when any check fails.</summary>
        public static bool Run(string[] args)
        {
            Console.WriteLine("divisioncli newprojecttest: File > New saves the project and resets the editor");

            passed = 0;
            failed = 0;
            testRoot = Path.Combine(Path.GetTempPath(), $"DivisionEngineNewProjectTest_{Guid.NewGuid():N}");

            try
            {
                Directory.CreateDirectory(testRoot);
                ScriptCompilationPipeline.SetCompiler(new RoslynScriptCompiler());
                renderer = new RenderPipeline();

                Check("a project-less default world is bound to the renderer", DefaultWorldRebindsRenderer);
                Check("File > New saves the project and restores the startup editor", FileNewRestoresStartupEditor);
            }
            catch (Exception ex)
            {
                failed++;
                Console.Error.WriteLine($"newprojecttest: {ex}");
            }
            finally
            {
                Teardown();
            }

            Console.WriteLine();
            Console.WriteLine($"{{\"checks\":{passed + failed},\"passed\":{passed},\"failed\":{failed}}}");
            Console.WriteLine(failed == 0 ? "newprojecttest: PASS" : "newprojecttest: FAIL");

            DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
            return true;
        }

        /// <summary>
        /// Closing a project unbinds the renderer and clears the world table. Recovering
        /// the project-less editor must bind the fresh default world, or the environment
        /// window keeps showing the closed project's frame forever.
        /// </summary>
        private static bool DefaultWorldRebindsRenderer()
        {
            WorldManager.ClearAllWorlds();
            World first = WorldManager.EnsureDefaultWorld();
            bool firstBound = ReferenceEquals(renderer.boundWorld, first);

            // Reproduce the teardown half of File > New without going through a project.
            renderer.UnbindWorld();
            WorldManager.ClearAllWorlds();
            World second = WorldManager.EnsureDefaultWorld();
            bool secondBound = ReferenceEquals(renderer.boundWorld, second);

            if (!firstBound) Console.WriteLine("        the first default world was not bound to the renderer");
            if (!secondBound) Console.WriteLine("        the recovered default world was not bound to the renderer");
            return firstBound && secondBound;
        }

        private static bool FileNewRestoresStartupEditor()
        {
            // A saved project with a marker entity, so the test can prove the world was
            // written to disk before the project was closed.
            WorldManager.ClearAllWorlds();
            World seed = WorldManager.EnsureDefaultWorld();
            seed.CreateEntity("BeforeNew");

            string projectDirectory = Path.Combine(testRoot, "ExistingProject");
            if (!ProjectManager.SaveNewProject("ExistingProject", projectDirectory))
                return Fail("could not create the test project");
            if (!WaitForScriptsToLoad()) return Fail("the test project's scripts did not load");

            // Reopen it the way File > Open and --project do, then wait for the load-time
            // script pass so the live world is complete and saving is allowed.
            ProjectManager.CloseProject();
            if (!ProjectManager.LoadProject(projectDirectory))
                return Fail("could not reopen the test project");
            if (!ReferenceEquals(renderer.boundWorld, WorldManager.CurrentWorld))
                return Fail("opening the project left the previous world bound to the renderer");
            if (!WaitForScriptsToLoad()) return Fail("the reloaded project's scripts did not load");
            AssetDatabase.StopFileWatcher();

            World opened = WorldManager.CurrentWorld!;
            if (!ReferenceEquals(renderer.boundWorld, opened))
                return Fail("the renderer was not showing the opened project before New");

            // An unsaved edit File > New is responsible for writing.
            uint savedByNew = opened.CreateEntity("SavedByNew");
            opened.AddComponent(savedByNew, new Transform { position = new float3(7f, 8f, 9f) });

            // Editor state a freshly opened editor would not have: a selection, an undo
            // entry, a customized layout and a status-bar message.
            Selection.SelectEntity(savedByNew);
            UndoManager.Execute(new AddEntityCommand(5000, [], "UndoEntity"));
            renderer.CurrentDebugMode = RenderPipeline.DebugMode.Shadows;
            if (!UndoManager.CanUndo) return Fail("could not prepare the undo history");

            // The real editor is initialized by now; the view-model test builds the same
            // dock layout the editor uses. Doing this after the script passes above keeps
            // Avalonia's synchronization context out of the synchronous test waits.
            EditorProgram.BuildAvaloniaApp().SetupWithoutStarting();
            Window host = new() { Width = 800, Height = 600, ShowInTaskbar = false };
            MainWindowViewModel viewModel = new(host);
            viewModel.OpenWindow(new SystemsWindowViewModel(), "center");
            viewModel.RecentControlsText = "(test) File > New";

            viewModel.CreateNewProjectAsync().GetAwaiter().GetResult();

            // Saved: the unsaved edit from before New is in the project's world file.
            string worldPath = Path.Combine(projectDirectory, "Assets", "Worlds", "default.wld");
            bool worldFileExists = File.Exists(worldPath);
            WorldData? savedWorld = worldFileExists
                ? Deserialize.Default<WorldData>(File.ReadAllText(worldPath))
                : null;
            bool savedByNewPersisted = savedWorld != null && savedWorld.Entities.Any(entity =>
                entity.Components.Any(component =>
                    component.Properties.Values.Contains("SavedByNew", StringComparer.Ordinal)));

            // Reset: no project, a fresh project-less default world, no carry-over state.
            bool projectClosed = !ProjectManager.IsCurrentLoaded;
            World fresh = WorldManager.CurrentWorld
                ?? throw new InvalidOperationException("New left the editor without a world");
            bool freshWorld = fresh.File == null
                && string.Equals(fresh.Name, WorldStore.DefaultWorldName, StringComparison.Ordinal);

            HashSet<string> names = [];
            foreach ((uint _, Name name) in fresh.QueryData<Name>()) names.Add(name.name ?? string.Empty);
            bool defaultEntities = names.SetEquals(
                ["Camera", "Environment", "Sun", "Sphere", "Terrain", "Rounded Box"]);
            bool noStaleEntities = !names.Contains("BeforeNew")
                && !names.Contains("SavedByNew")
                && !names.Contains("UndoEntity");

            bool rendererBound = ReferenceEquals(renderer.boundWorld, fresh);
            bool undoCleared = !UndoManager.CanUndo;
            bool selectionCleared = Selection.SelectedType == SelectionType.None
                && Selection.Entity == uint.MaxValue;
            bool debugModeCleared = renderer.CurrentDebugMode == RenderPipeline.DebugMode.None;

            DockLayout expectedLayout = new();
            DockLayoutSerialization.Apply(EditorLayoutPresets.DefaultPreset.Create(), expectedLayout);
            bool layoutReset = DockLayoutSerialization.Describe(viewModel.Layout.Root)
                == DockLayoutSerialization.Describe(expectedLayout.Root);
            bool statusCleared = viewModel.RecentControlsText == null;

            if (!worldFileExists) Console.WriteLine($"        the closed project's world file is missing: {worldPath}");
            if (!savedByNewPersisted) Console.WriteLine("        the unsaved edit was not written before the project closed");
            if (!projectClosed) Console.WriteLine("        a project is still loaded after New");
            if (!freshWorld) Console.WriteLine($"        the current world is '{fresh.Name}' with file '{fresh.File?.RelativePath}'");
            if (!defaultEntities) Console.WriteLine($"        the new world's entities are: {string.Join(", ", names.Order())}");
            if (!noStaleEntities) Console.WriteLine("        an entity from the closed project survived into the new world");
            if (!rendererBound) Console.WriteLine("        the renderer is not bound to the new default world");
            if (!undoCleared) Console.WriteLine("        the undo history survived New");
            if (!selectionCleared) Console.WriteLine("        the selection survived New");
            if (!debugModeCleared) Console.WriteLine(
                $"        the debug mode survived New: {renderer.CurrentDebugMode}");
            if (!layoutReset) Console.WriteLine(
                $"        the layout was not reset:\n          actual   {DockLayoutSerialization.Describe(viewModel.Layout.Root)}\n" +
                $"          expected {DockLayoutSerialization.Describe(expectedLayout.Root)}");
            if (!statusCleared) Console.WriteLine("        the status-bar message survived New");

            return savedByNewPersisted
                && projectClosed
                && freshWorld
                && defaultEntities
                && noStaleEntities
                && rendererBound
                && undoCleared
                && selectionCleared
                && debugModeCleared
                && layoutReset
                && statusCleared;
        }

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

        private static bool Fail(string detail)
        {
            Console.WriteLine($"        {detail}");
            return false;
        }

        /// <summary>
        /// Waits for the load or save script pass to finish. ProjectManager refuses to
        /// save a world until the pass has replayed script-defined components.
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
                Console.Error.WriteLine("newprojecttest: timed out waiting for the project scripts to load.");
                return false;
            }
            finally
            {
                ScriptCompilationPipeline.ScriptsLoaded -= OnScriptsLoaded;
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
                Console.Error.WriteLine($"newprojecttest: project cleanup failed: {ex.Message}");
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
                    Console.Error.WriteLine($"newprojecttest: could not delete the temp project yet ({ex.Message}); retrying.");
                    Thread.Sleep(250);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"newprojecttest: could not delete '{testRoot}': {ex.Message}");
                }
            }
        }

        #endregion
    }
}
