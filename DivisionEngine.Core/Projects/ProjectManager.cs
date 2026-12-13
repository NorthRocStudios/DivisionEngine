//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.Projects.Assets;
using DivisionEngine.Projects.Scripting;
using DivisionEngine.Serialization;
using DivisionEngine.Settings;

namespace DivisionEngine.Projects
{
    /// <summary>
    /// Handles project state management in Division Engine.
    /// </summary>
    public class ProjectManager
    {
        /// <summary>
        /// Current project name.
        /// </summary>
        public static string? CurrentProjectName { get; private set; } = null;

        /// <summary>
        /// Current project directory path.
        /// </summary>
        public static string? CurrentProjectPath { get; private set; } = null;

        /// <summary>
        /// Current loaded project data (settings, layout, etc.)
        /// </summary>
        public static DivisionProject? CurrentProjectData { get; private set; } = null;

        /// <summary>
        /// If a project is currently loaded.
        /// </summary>
        public static bool IsCurrentLoaded =>
            !string.IsNullOrWhiteSpace(CurrentProjectPath) && !string.IsNullOrWhiteSpace(CurrentProjectName);

        /// <summary>
        /// Asset manager currently in use.
        /// </summary>
        public static AssetManager? AssetManager { get; private set; }

        // Project Events
        public static event Action? ProjectLoaded;
        public static event Action? ProjectClosing;
        public static event Action? ProjectClosed;

		// On project load we deserialize the world synchronously, but scripts compile
		// asynchronously. If the compile hasn't finished by then, custom components
		// fail to resolve and get dropped. These two fields let us remember the raw
		// world data and reload it once the first compile succeeds.
		private static WorldData? pendingWorldReload = null;
		private static bool firstCompileHandled = false;

		// True while the live world is known to be missing components that only exist in
		// script assemblies which have not been loaded yet. Saving in that window would
		// overwrite the on-disk world with a stripped copy, so saves are refused instead.
		private static bool pendingReloadBlocksSave = false;

		/// <summary>
		/// Searches project directory to find the project file (ex. NewProject.divp).
		/// </summary>
		/// <param name="projDir">Project directory to search</param>
		/// <returns>Project file name (includes .divp extension)</returns>
		public static string? GetProjectFile(string projDir)
        {
            DirectoryInfo projDirInfo = new DirectoryInfo(projDir);
            if (projDirInfo.Exists)
            {
                foreach (FileInfo file in projDirInfo.EnumerateFiles("*.divp", SearchOption.TopDirectoryOnly))
                    return file.Name;
            }
            return null;
        }

        /// <summary>
        /// Gets the project file path from the project directory.
        /// </summary>
        /// <param name="projDir">Project top level directory</param>
        /// <returns>The path of the project file</returns>
        public static string GetProjectPath(string projDir) => $"{projDir}\\{GetProjectFile(projDir)!}";

        /// <summary>
        /// Gets the project file path from the project directory and project name.
        /// </summary>
        /// <param name="projDir">Project top level directory</param>
        /// <param name="projName">Project name</param>
        /// <returns>The path of the project file</returns>
        public static string GetProjectPath(string projDir, string projName) => $"{projDir}\\{projName}.divp";

        /// <summary>
        /// Checks to see if the project directory is a valid Division Engine project.
        /// </summary>
        /// <param name="projDir">Project directory to check</param>
        /// <returns>If the project directory is a Division Engine project</returns>
        public static bool IsDivisionProject(string projDir) => File.Exists(GetProjectPath(projDir));

        /// <summary>
        /// Loads a project via its top level directory.
        /// </summary>
        /// <param name="projDir">Project directory to load</param>
        /// <returns>If the project was successfully loaded</returns>
        public static bool LoadProject(string projDir)
        {
            // If a project is already loaded, close it before getting new path and name
            if (IsCurrentLoaded) CloseProject();

            CurrentProjectPath = projDir;
            CurrentProjectName = GetProjectFile(projDir)?.Replace(".divp", "");

            if (IsCurrentLoaded)
            {
                // Force project validation
                bool validationStep = ForceValidateProjectDirectory(CurrentProjectName!, projDir);
                if (!validationStep)
                {
                    Debug.Error($"Project Failed Validation! | Path: {projDir}");
                    return false;
                }

				InitializeAssetSystem();

				// Reset reload tracking for this project
				pendingWorldReload = null;
				firstCompileHandled = false;

				ScriptCompilationPipeline.Initialize();
				ScriptCompilationPipeline.CompilationStarted += OnCompilationStarted;
				ScriptCompilationPipeline.ScriptsLoaded += OnScriptsLoaded;
				ScriptCompilationPipeline.CompilationCompleted += OnCompilationCompleted;
				_ = ScriptCompilationPipeline.RefreshAndCompileAsync();

				// Load project file
				CurrentProjectData = null;
                foreach (string projPath in Directory.EnumerateFiles(projDir, "*.divp", SearchOption.TopDirectoryOnly))
                {
                    string projJson = File.ReadAllText(projPath);
                    if (!string.IsNullOrEmpty(projJson)) CurrentProjectData = Deserialize.Default<DivisionProject>(projJson);
                    break; // Break after first project file
                }

                if (CurrentProjectData != null) Debug.Info("Project Manager: Loaded project settings.");
                else CurrentProjectData = new DivisionProject(CurrentProjectName!); // Create new project data if none exists

				// Worlds are project assets. Projects written by older builds kept one
				// next to the project file, so move those into Assets/Worlds first.
				WorldStore.MigrateLegacyWorlds();

				WorldData? tempWorldData = WorldStore.ReadProjectWorld(out string? worldPath);
				if (tempWorldData != null)
				{
					Debug.Info($"Project Manager: World data deserialized from '{worldPath}'.");

					// Stash the raw data so OnScriptsLoaded can replay it if the initial
					// deserialize couldn't resolve custom component types
					if (!firstCompileHandled)
					{
						pendingWorldReload = tempWorldData;
						pendingReloadBlocksSave = true;
					}

					LoadWorldDataIntoCurrent(tempWorldData, worldPath);
					ResolveAssetReferencesInWorld(WorldManager.CurrentWorld);

					if (CurrentProjectData != null) CurrentProjectData.ActiveWorld = worldPath;
				}
				else
				{
					// A project without world files starts from the default world; it shows
					// up unsaved in the World window until the project is saved.
					WorldManager.EnsureDefaultWorld();
					Debug.Info("Project Manager: project has no world files; opened the default world.");
				}

				ProjectLoaded?.Invoke(); // Notify that a project was loaded
                return true;
            }
            return false;
        }

        /// <summary>
        /// Resolves asset references in world components (called after world load).
        /// </summary>
        private static void ResolveAssetReferencesInWorld(World? world)
        {
            if (world == null || AssetManager == null) return;

            // This would iterate through all components and resolve AssetReference fields
            Debug.Info("Project Manager: Asset references ready for loading");
        }

		/// <summary>
		/// Fires at the start of every compile pass. For the first compile after
		/// project load, we skip the snapshot - LoadProject has already stashed the
		/// on-disk WorldData, and that's what should be replayed. For every
		/// subsequent compile, snapshot the live world so it can be re-materialized
		/// against the fresh assembly once the compile succeeds.
		/// </summary>
		private static void OnCompilationStarted()
		{
			if (firstCompileHandled && WorldManager.CurrentWorld != null)
			{
				pendingWorldReload = WorldData.Current;
				pendingReloadBlocksSave = false;
			}
		}

		/// <summary>
		/// Drops a live-world snapshot taken for a recompile that failed. Without this a
		/// failed recompile would leave the snapshot pending (and, on the first load, block
		/// saving forever), even though the live world itself is complete.
		/// </summary>
		private static void OnCompilationCompleted(ScriptCompileResult result)
		{
			if (!result.Success && !pendingReloadBlocksSave)
				pendingWorldReload = null;
		}

		/// <summary>
		/// Called when the script pipeline finishes a compile and a new assembly
		/// context has been loaded. Registers new systems on the current world, and
		/// - for the first successful compile after project load - replays the world
		/// data so any custom components that failed to deserialize before the
		/// assembly was available are restored.
		/// </summary>
		private static void OnScriptsLoaded(ScriptLoadContext context)
		{
            bool isFirstCompile = !firstCompileHandled;
            bool shouldReload = isFirstCompile || EngineSettings.Instance.ReloadWorldOnRecompile;

            if (shouldReload && pendingWorldReload != null)
            {
                WorldData snapshot = pendingWorldReload;
                pendingWorldReload = null;

                LoadWorldDataIntoCurrent(snapshot);
                ResolveAssetReferencesInWorld(WorldManager.CurrentWorld);
            }
            else
            {
                pendingWorldReload = null;
                WorldManager.CurrentWorld?.RegisterNewSystems();
            }

            firstCompileHandled = true;
            pendingReloadBlocksSave = false;
        }

		/// <summary>
		/// Loads a WorldData object into the current world.
		/// </summary>
		/// <param name="worldData">WorldData to parse and load</param>
		/// <param name="relativePath">
		/// World file the data came from, or null when replaying an in-memory snapshot.
		/// A replay inherits the outgoing world's file.
		/// </param>
		/// <param name="preserveEditorCamera">
		/// Keep the outgoing world's editor camera across the swap. Used for script reloads
		/// and for opening another world, where the view should not jump.
		/// </param>
		/// <returns>The world that is now current</returns>
		private static World LoadWorldDataIntoCurrent(
            WorldData worldData, string? relativePath = null, bool preserveEditorCamera = false)
        {
            // Tear down the outgoing world's systems first. This releases their event
            // subscriptions, timers, and any other resources they own, so they can't
            // fire into a world we're about to replace
            World? outgoing = WorldManager.CurrentWorld;
            Dictionary<Type, IComponent>? editorCamera = null;
            if ((relativePath == null || preserveEditorCamera) &&
                outgoing != null && outgoing.EntityExists(EditorCamera.EditorCameraId))
                editorCamera = outgoing.GetClonedComponents(EditorCamera.EditorCameraId);

            if (outgoing != null)
            {
                try { outgoing.CallUnload(); }
                catch (Exception ex) { Debug.Warning("ProjectManager: CallUnload threw during world reload", ex); }

                // AppExit is application-lifetime and runs when the project/editor closes.
                // Calling it for every script recompile used to shut down audio, save
                // settings, and cancel background work on each save.
            }

            // A loaded world is named after its file, the way a scene is named after its
            // asset. A replayed snapshot keeps the name it already had.
            string worldName = relativePath != null
                ? Path.GetFileNameWithoutExtension(relativePath)
                : worldData.Name;

            World newWorld = new World(worldName)
            {
                entities = [],
                NextEntityId = worldData.NextEntityId
            };

            foreach (EntityData entityData in worldData.Entities)
            {
                newWorld.entities.Add(entityData.Id);
                foreach (ComponentData componentData in entityData.Components)
                    newWorld.AddComponentFromData(entityData.Id, componentData);
            }

            // The editor camera is viewport state that WorldData deliberately leaves out;
            // put the outgoing one back so a script reload or world switch keeps the view.
            if (editorCamera != null)
            {
                newWorld.entities.Add(EditorCamera.EditorCameraId);
                foreach (var kv in editorCamera)
                    newWorld.AddComponent(EditorCamera.EditorCameraId, kv.Value);
            }

            newWorld.RegisterAllSystems();

            // AppStart is app-lifetime (deduplicated by system type inside World), while
            // Awake is per-world. Both matter after a project load: without AppStart the
            // new world's notification/selection systems would never subscribe.
            newWorld.CallAppStart();
            newWorld.CallAwake();

            if (relativePath != null) WorldStore.Bind(newWorld, relativePath);
            else if (outgoing?.File != null) newWorld.File = outgoing.File.Clone();

            WorldManager.SetWorld(newWorld);
            WorldManager.SwitchWorld(newWorld.Name);

            // The live world instance just changed. Rebind the renderer here rather than
            // relying on a later script-reload event, otherwise the viewport keeps showing
            // the previous world until that event happens (or forever, if scripts do not
            // compile).
            Rendering.RenderPipeline.Instance?.BindCurrentWorld();
            return newWorld;
        }

        /// <summary>
        /// Opens a world asset in the editor, replacing the current world. The current world
        /// is saved first when it has unsaved changes, so switching can never lose edits.
        /// </summary>
        /// <param name="relativePath">Path of the world file, relative to the project folder</param>
        /// <param name="error">Human-readable reason when the world could not be opened</param>
        /// <returns>Whether the world is now current</returns>
        public static bool OpenWorld(string relativePath, out string? error)
        {
            error = null;

            if (!IsCurrentLoaded)
            {
                error = "No project is loaded.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(relativePath))
            {
                error = "No world file was specified.";
                return false;
            }

            World? current = WorldManager.CurrentWorld;
            if (current?.File != null &&
                string.Equals(current.File.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase))
                return true; // Already open

            if (pendingReloadBlocksSave)
            {
                error = "Wait for the project's scripts to finish loading before opening another world.";
                return false;
            }

            WorldData? worldData = WorldStore.Read(relativePath);
            if (worldData == null)
            {
                error = $"World '{relativePath}' could not be read.";
                return false;
            }

            // Play-mode changes are throwaway state: leave play mode before deciding whether
            // the edited world needs saving, so the save captures the authored world.
            if (EngineCore.IsInPlayMode) EngineCore.ExitPlayMode();

            if (current != null && WorldStore.HasUnsavedChanges(current))
            {
                // Save just the world here; the project file is written below with the new
                // active world, so there is no need for an intermediate project save.
                if (!WorldStore.Save(current))
                {
                    error = "The current world could not be saved, so the world was not opened.";
                    return false;
                }
            }

            LoadWorldDataIntoCurrent(worldData, relativePath, preserveEditorCamera: true);

            if (CurrentProjectData != null) CurrentProjectData.ActiveWorld = relativePath;

            // Persist which world is open so reopening the project starts here.
            if (!SaveProject(CurrentProjectName!, CurrentProjectPath!))
                Debug.Warning("Project Manager: the world was opened but the project file could not be updated.");

            Debug.Info($"Project Manager: opened world '{relativePath}'");
            return true;
        }

        /// <summary>
        /// Saves a new project with a specified name and project directory.
        /// </summary>
        /// <param name="projName">New project name</param>
        /// <param name="projDir">New project directory</param>
        /// <returns>If new project creation was successful</returns>
        public static bool SaveNewProject(string projName, string projDir)
        {
			if (string.IsNullOrWhiteSpace(projDir) || string.IsNullOrEmpty(projName))
				return false;

			if (WorldManager.CurrentWorld == null)
			{
				Debug.Warning("Project Manager: a project needs a world to save.");
				return false;
			}

			// Ensure any existing project is fully torn down first
			if (IsCurrentLoaded) CloseProject();

			CurrentProjectName = projName;
			CurrentProjectPath = projDir;
			CurrentProjectData = new DivisionProject(projName);

			// The project's world is an asset, so the asset database has to describe the new
			// project before the first save writes and registers that file.
			InitializeAssetSystem();

			bool saved = SaveProject(projName, projDir);
			if (!saved)
			{
				WorldStore.DetachAssetNotifications();
				AssetDatabase.StopFileWatcher();
				AssetManager?.UnloadAll();
				AssetManager = null;
				return false;
			}

			pendingWorldReload = null;
			firstCompileHandled = false;

			ScriptCompilationPipeline.Initialize();
			ScriptCompilationPipeline.CompilationStarted += OnCompilationStarted;
			ScriptCompilationPipeline.ScriptsLoaded += OnScriptsLoaded;
			ScriptCompilationPipeline.CompilationCompleted += OnCompilationCompleted;
			_ = ScriptCompilationPipeline.RefreshAndCompileAsync();

			ProjectLoaded?.Invoke();
			return true;
		}

        /// <summary>
        /// Saves the current project.
        /// </summary>
        /// <returns>If a project is loaded</returns>
        public static bool SaveCurrentProject()
        {
            if (IsCurrentLoaded) return SaveProject(CurrentProjectName!, CurrentProjectPath!);
            return false;
        }

        private static bool SaveProject(string projName, string projDir)
        {
            if (WorldManager.CurrentWorld == null) return false;

            // Refuse to overwrite the on-disk world while it is known to be missing components
            // whose script assemblies have not loaded yet: writing now would permanently delete
            // every script-defined component from the project file.
            if (pendingReloadBlocksSave)
            {
                Debug.Warning("Project Manager: save skipped - the world is still waiting for its scripts " +
                              "to compile, saving now would drop script components. Fix any script errors and " +
                              "compile again before saving.");
                return false;
            }

            try
            {
                // Force project validation
                bool validationStep = ForceValidateProjectDirectory(projName, projDir);
                if (!validationStep)
                {
                    Debug.Error($"Project Failed Validation! | Path: {projDir}");
                    return false;
                }

                // Update project data before saving
                if (CurrentProjectData != null)
                {
                    CurrentProjectData.Name = projName;
                    CurrentProjectData.LastSaved = DateTime.Now;
                }
                else CurrentProjectData = new DivisionProject(projName);

                // The world is its own asset. Skipping a world that already matches its
                // file keeps periodic autosave from rewriting every world on every tick.
                World world = WorldManager.CurrentWorld!;
                if (WorldStore.HasUnsavedChanges(world) && !WorldStore.Save(world)) return false;
                CurrentProjectData.ActiveWorld = world.File?.RelativePath;

                string serializedProjectData = Serialize.Default(CurrentProjectData);
                WriteFileAtomic(GetProjectPath(projDir, projName), serializedProjectData); // Project file

                // Asset database doesn't need saving, it's auto-saved via .divmeta files

                return true;
            }
            catch (Exception ex)
            {
                Debug.Error($"Project Manager: failed to save project '{projName}'", ex);
                return false;
            }
        }

        /// <summary>
        /// Writes a text file by writing a sibling temp file and moving it over the target,
        /// so an interrupted write cannot destroy the previous contents.
        /// </summary>
        private static void WriteFileAtomic(string path, string contents)
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            string tempPath = path + ".tmp";
            File.WriteAllText(tempPath, contents);
            File.Move(tempPath, path, overwrite: true);
        }

        /// <summary>
        /// Validates correct project directory setup.
        /// </summary>
        /// <param name="projName">The name of the project folder</param>
        /// <param name="projectDir">The directiory of the project</param>
        /// <returns>Whether the project directory formatting executed successfully</returns>
        private static bool ForceValidateProjectDirectory(string projName, string projectDir)
        {
            if (!string.IsNullOrEmpty(projName) && !string.IsNullOrEmpty(projectDir))
            {
                // Validate project directory
                DirectoryInfo projDirInfo = new DirectoryInfo(projectDir);
                if (!projDirInfo.Exists)
                {
                    projDirInfo.Create();
                    Debug.Info($"Created Project Directory: {projDirInfo.FullName}");
                }

                // Validate assets directory
                DirectoryInfo assetsDir = new DirectoryInfo($"{projectDir}\\Assets\\");
                if (!assetsDir.Exists) assetsDir.Create();

                // Worlds are assets, so the project gets its world folder up front.
                DirectoryInfo worldsDir = new DirectoryInfo($"{projectDir}\\Assets\\{WorldStore.FolderName}\\");
                if (!worldsDir.Exists) worldsDir.Create();

                // Generate / refresh the Visual Studio solution and player/editor
                // .csproj files. Idempotent - content-only rewrites
                ProjectScaffolder.EnsureScaffolding(projName, projectDir);

                return true;
            }
            return false;
        }

        /// <summary>
        /// Sets up the asset database and asset manager.
        /// </summary>
        private static void InitializeAssetSystem()
        {
            // Initialize the asset database
            AssetManager = new AssetManager(); // Create asset manager instance
            AssetDatabase.Initialize();
            WorldStore.AttachAssetNotifications();
            AssetDatabase.StartFileWatcher();
        }

        /// <summary>
        /// Called when projects are closed.
        /// </summary>
        public static void CloseProject()
        {
            Debug.Info($"Project Manager: Closing {CurrentProjectName}");
            ProjectClosing?.Invoke();

            Rendering.RenderPipeline.Instance?.UnbindWorld();
            World? outgoingWorld = WorldManager.CurrentWorld;
            if (outgoingWorld != null)
            {
                try { outgoingWorld.CallUnload(); }
                catch (Exception ex) { Debug.Warning("Project Manager: CallUnload threw during close", ex); }

                try { outgoingWorld.CallAppExit(); }
                catch (Exception ex) { Debug.Warning("Project Manager: CallAppExit threw during close", ex); }

                // Drop the system instances entirely. Their types still exist, but nothing in this world can reach them
                outgoingWorld.systems.Clear();
            }

            ScriptCompilationPipeline.CompilationStarted -= OnCompilationStarted;
            ScriptCompilationPipeline.ScriptsLoaded -= OnScriptsLoaded;
            ScriptCompilationPipeline.CompilationCompleted -= OnCompilationCompleted;
            ScriptCompilationPipeline.Shutdown();

            WorldStore.DetachAssetNotifications();
            AssetDatabase.StopFileWatcher();
            AssetDatabase.SaveAll();
            AssetManager?.UnloadAll();

            // Now safe to forget the world
            WorldManager.ClearAllWorlds();

            // The next project gets fresh application-lifetime system instances, so
            // their AppStart callbacks must be allowed to run again.
            World.ResetAppStartTracking();

            pendingWorldReload = null;
            firstCompileHandled = false;
            pendingReloadBlocksSave = false;

            AssetManager = null;
            CurrentProjectName = null;
            CurrentProjectPath = null;
            CurrentProjectData = null;

            ProjectClosed?.Invoke();
        }
    }
}
