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
using DivisionEngine.Rendering.Atmosphere;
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

        /// <summary>
        /// Raised after script reload replaces the entire world set. Editor state that holds
        /// world/entity references (selection, undo history, inspector windows) must reset.
        /// </summary>
        public static event Action? WorldsRebuilt;

		// On project load we deserialize the worlds synchronously, but scripts compile
		// asynchronously. If the compile hasn't finished by then, custom components
		// fail to resolve and get dropped. These fields remember the raw world data for
		// every loaded world and reload the whole set once the first compile succeeds.
		private sealed record PendingWorld(string? RelativePath, WorldData Data, bool Enabled);
		private static List<PendingWorld>? pendingWorldReloads = null;
		private static string? pendingActiveWorld = null;
		private static bool firstCompileHandled = false;

		// True while the live world is known to be missing components that only exist in
		// script assemblies which have not been loaded yet. Saving in that window would
		// overwrite the on-disk world with a stripped copy, so saves are refused instead.
		private static bool pendingReloadBlocksSave = false;

		// A script compile can finish while play mode is running. Rebuilding the world
		// then would stop the engine and destroy the pre-play snapshot, so defer the
		// reload until play mode ends and apply it to the restored live worlds.
		private static bool deferredPlayReload = false;
		private static bool deferredPlayReloadWasFirstCompile = false;
		private static bool compileStartedDuringPlay = false;

		// Save As reloads the copied project asynchronously through the script pipeline.
		// Its first successful compile frees the save guard; persist the editor's layout
		// then if the caller's immediate save was still blocked.
		private static bool saveProjectWhenCompileCompletes = false;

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
            if (IsCurrentLoaded)
            {
                CloseProject();
            }
            else
            {
                // Opening a project replaces the project-less startup world/editor session.
                // Keep additive behavior only between worlds that already belong to the
                // project being loaded.
                DiscardUntitledWorlds();
            }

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
				pendingWorldReloads = null;
				pendingActiveWorld = null;
				firstCompileHandled = false;

				ScriptCompilationPipeline.Initialize();
				ScriptCompilationPipeline.CompilationStarted += OnCompilationStarted;
				ScriptCompilationPipeline.ScriptsLoaded += OnScriptsLoaded;
				ScriptCompilationPipeline.CompilationCompleted += OnCompilationCompleted;
				EngineCore.PlayModeChanged -= OnPlayModeChanged;
				EngineCore.PlayModeChanged += OnPlayModeChanged;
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

                // One-time project-layout migrations only apply to projects written before the
                // explicit format version existed. Current-format projects skip them.
                bool legacyProjectFormat =
                    CurrentProjectData.FormatVersion < DivisionProject.CurrentFormatVersion;

                // Animation sequences are plain data edited by the animation window; clamp
                // their ranges and clip windows against their own duration so a hand-edited
                // or older project file cannot put the timeline in an invalid state.
                foreach (Animations.AnimationSequence sequence in CurrentProjectData.Sequences)
                    sequence.Normalize();

				// Worlds are project assets. Projects written by older builds kept one
				// next to the project file, so move those into Assets/Worlds first. This is
				// a one-time old-format migration, gated on the project format version.
				if (legacyProjectFormat) WorldStore.MigrateLegacyWorlds();

				List<ProjectWorldEntry> entries = WorldStore.ReadProjectWorldEntries(out string? activePath);
				List<PendingWorld> snapshots = [];
				List<World> loaded = [];

				foreach (ProjectWorldEntry entry in entries)
				{
					WorldData? worldData = WorldStore.Read(entry.RelativePath);
					if (worldData == null) continue;

					snapshots.Add(new PendingWorld(entry.RelativePath, worldData, entry.Enabled));

					World world = CreateWorldFromData(worldData, entry.RelativePath,
						editorCamera: null, enabled: entry.Enabled);
					WorldManager.LoadWorld(world, activate: false);
					loaded.Add(world);
					ResolveAssetReferencesInWorld(world);
				}

				if (loaded.Count == 0)
				{
					// A project without world files starts from the default world; it shows
					// up unsaved in the World window until the project is saved.
					WorldManager.EnsureDefaultWorld();
					CurrentProjectData?.ActiveWorld = WorldManager.CurrentWorld?.File?.RelativePath;
					Debug.Info("Project Manager: project has no world files; opened the default world.");
				}
				else
				{
					World active = loaded.FirstOrDefault(world =>
									   world.File != null && string.Equals(world.File.RelativePath,
										   activePath, StringComparison.OrdinalIgnoreCase))
								   ?? loaded.FirstOrDefault(world => world.Enabled)
								   ?? loaded[0];
					WorldManager.SetActiveWorld(active);

					if (!firstCompileHandled)
					{
						pendingWorldReloads = snapshots;
						pendingActiveWorld = active.File?.RelativePath;
						pendingReloadBlocksSave = true;
					}

					CurrentProjectData?.ActiveWorld = active.File?.RelativePath;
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
        /// Drops project-less worlds (the startup default world) when a project is about to
        /// replace the editor session. Their unsaved state is intentionally discarded, which
        /// matches the historical behavior of opening a project over the startup scene.
        /// </summary>
        private static void DiscardUntitledWorlds()
        {
            List<World> worlds = [.. WorldManager.LoadedWorlds];
            if (WorldManager.CurrentWorld != null && !worlds.Contains(WorldManager.CurrentWorld))
                worlds.Add(WorldManager.CurrentWorld);
            if (worlds.Count == 0) return;

            foreach (World world in worlds)
            {
                try { world.CallUnload(); }
                catch (Exception ex) { Debug.Warning($"ProjectManager: CallUnload threw discarding '{world.Name}'", ex); }
                world.systems.Clear();
            }

            Rendering.RenderPipeline.Instance?.UnbindWorld();
            WorldManager.ClearAllWorlds();
        }

		/// <summary>
		/// Fires at the start of every compile pass. For the first compile after
		/// project load, we skip the snapshot - LoadProject has already stashed the
		/// on-disk WorldData for every world, and that's what should be replayed. For
		/// every subsequent compile, snapshot all loaded worlds so they can be
		/// re-materialized against the fresh assembly once the compile succeeds.
		/// </summary>
		private static void OnCompilationStarted()
		{
			// Never disturb a running play session. OnScriptsLoaded defers the rebuild
			// until play mode exits, when the pre-play state has been restored.
			if (EngineCore.IsInPlayMode)
			{
				compileStartedDuringPlay = true;
				return;
			}
			if (!firstCompileHandled) return;

			pendingWorldReloads = SnapshotLiveWorlds();
			pendingActiveWorld = WorldManager.CurrentWorld?.File?.RelativePath;
			pendingReloadBlocksSave = false;
		}

		/// <summary>
		/// Drops a live-world snapshot taken for a recompile that failed. Without this a
		/// failed recompile would leave the snapshot pending (and, on the first load, block
		/// saving forever), even though the live world itself is complete.
		/// </summary>
		private static void OnCompilationCompleted(ScriptCompileResult result)
		{
			if (!result.Success) compileStartedDuringPlay = false;
			if (!result.Success && !pendingReloadBlocksSave)
				pendingWorldReloads = null;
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
            bool compiledAcrossPlayExit = compileStartedDuringPlay;
            compileStartedDuringPlay = false;

            if (EngineCore.IsInPlayMode)
            {
                // Rebuilding now would stop the engine, replace every world mid-play,
                // and invalidate the pre-play snapshot ExitPlayMode needs to restore.
                // Keep the loaded assembly and apply it after the play session ends.
                deferredPlayReload = true;
                deferredPlayReloadWasFirstCompile = isFirstCompile;
                return;
            }

            if (compiledAcrossPlayExit && pendingWorldReloads == null)
            {
                // A compile that began while play was running has no live snapshot yet.
                // ExitPlayMode has restored the pre-play state, so take it now.
                pendingWorldReloads = SnapshotLiveWorlds();
                pendingActiveWorld = WorldManager.CurrentWorld?.File?.RelativePath;
            }

            bool shouldReload = isFirstCompile || EngineSettings.Instance.ReloadWorldOnRecompile;

            if (shouldReload && pendingWorldReloads != null)
            {
                List<PendingWorld> snapshots = pendingWorldReloads;
                string? activePath = pendingActiveWorld;
                pendingWorldReloads = null;
                pendingActiveWorld = null;

                if (isFirstCompile)
                {
                    // LoadProject replays the on-disk snapshot so custom components that
                    // could not be resolved at load time come back. Preserve any live
                    // world edits made while the scripts were compiling, restoring only
                    // the project-script components that were missing from the live world.
                    List<PendingWorld> live = SnapshotLiveWorlds();
                    if (live.Count > 0)
                    {
                        snapshots = MergeMissingScriptComponents(live, snapshots);
                        activePath = WorldManager.CurrentWorld?.File?.RelativePath ?? activePath;
                    }
                }

                RebuildLoadedWorlds(snapshots, activePath);
                ResolveAssetReferencesInWorld(WorldManager.CurrentWorld);
            }
            else
            {
                pendingWorldReloads = null;
                pendingActiveWorld = null;

                if (WorldManager.LoadedWorlds.Count > 0)
                {
                    foreach (World world in WorldManager.LoadedWorlds)
                        world.RegisterNewSystems();
                }
                else WorldManager.CurrentWorld?.RegisterNewSystems();
            }

            firstCompileHandled = true;
            pendingReloadBlocksSave = false;
            CompleteDeferredSaveAfterCompile();
        }

        /// <summary>
        /// Snapshots every live loaded world (or the current world for tools that do not
        /// use the loaded-world set) for a script reload.
        /// </summary>
        private static List<PendingWorld> SnapshotLiveWorlds()
        {
            List<PendingWorld> snapshots = [];
            foreach (World world in WorldManager.LoadedWorlds)
                snapshots.Add(new PendingWorld(world.File?.RelativePath, new WorldData(world), world.Enabled));

            if (snapshots.Count == 0 && WorldManager.CurrentWorld is { } current)
                snapshots.Add(new PendingWorld(current.File?.RelativePath, new WorldData(current), current.Enabled));

            return snapshots;
        }

        /// <summary>
        /// Adds project-script components that are present in <paramref name="disk"/>
        /// but missing from <paramref name="live"/> at first-compile time. Those are the
        /// components LoadProject had to drop because the project scripts had not compiled
        /// yet; engine components removed by the user are deliberately not restored.
        /// </summary>
        private static List<PendingWorld> MergeMissingScriptComponents(
            List<PendingWorld> live, List<PendingWorld> disk)
        {
            Dictionary<string, PendingWorld> diskByPath = new(StringComparer.OrdinalIgnoreCase);
            foreach (PendingWorld candidate in disk)
            {
                if (!string.IsNullOrWhiteSpace(candidate.RelativePath))
                    diskByPath.TryAdd(candidate.RelativePath!, candidate);
            }

            foreach (PendingWorld world in live)
            {
                if (string.IsNullOrWhiteSpace(world.RelativePath) ||
                    !diskByPath.TryGetValue(world.RelativePath!, out PendingWorld? original))
                    continue;

                Dictionary<uint, EntityData> originalEntities = [];
                foreach (EntityData entityData in original.Data.Entities ?? [])
                    originalEntities[entityData.Id] = entityData;

                foreach (EntityData entityData in world.Data.Entities ?? [])
                {
                    if (!originalEntities.TryGetValue(entityData.Id, out EntityData? sourceEntity))
                        continue;

                    HashSet<(string TypeName, string AssemblyName)> present = [];
                    foreach (ComponentData component in entityData.Components)
                        present.Add((component.TypeName, component.AssemblyName));

                    foreach (ComponentData component in sourceEntity.Components)
                    {
                        (string TypeName, string AssemblyName) key = (component.TypeName, component.AssemblyName);
                        if (present.Contains(key)) continue;

                        Type? type = ScriptAssemblyScope.ResolveType(component.TypeName, component.AssemblyName);
                        if (type == null || !ScriptAssemblyScope.IsCurrentScriptAssembly(type.Assembly))
                            continue;

                        entityData.Components.Add(component);
                        present.Add(key);
                    }
                }
            }

            return live;
        }

        /// <summary>
        /// Applies a script rebuild that finished while play mode was running. The
        /// PlayModeChanged handler runs after ExitPlayMode has restored the pre-play worlds.
        /// </summary>
        private static void OnPlayModeChanged(bool inPlayMode)
        {
            if (inPlayMode || !deferredPlayReload) return;

            deferredPlayReload = false;
            bool firstCompile = deferredPlayReloadWasFirstCompile;
            deferredPlayReloadWasFirstCompile = false;

            List<PendingWorld> snapshots = SnapshotLiveWorlds();
            if (firstCompile && pendingWorldReloads != null)
            {
                snapshots = snapshots.Count > 0
                    ? MergeMissingScriptComponents(snapshots, pendingWorldReloads)
                    : pendingWorldReloads;
            }

            string? activePath = WorldManager.CurrentWorld?.File?.RelativePath ?? pendingActiveWorld;
            pendingWorldReloads = null;
            pendingActiveWorld = null;
            pendingReloadBlocksSave = false;

            if (snapshots.Count > 0)
            {
                RebuildLoadedWorlds(snapshots, activePath);
                ResolveAssetReferencesInWorld(WorldManager.CurrentWorld);
            }
            else if (WorldManager.LoadedWorlds.Count > 0)
            {
                foreach (World world in WorldManager.LoadedWorlds)
                    world.RegisterNewSystems();
            }
            else WorldManager.CurrentWorld?.RegisterNewSystems();

            firstCompileHandled = true;
            CompleteDeferredSaveAfterCompile();
        }

        /// <summary>
        /// Persists the project once a Save As reload frees its first-compile save guard,
        /// in case the caller's immediate save was refused while scripts were loading.
        /// </summary>
        private static void CompleteDeferredSaveAfterCompile()
        {
            if (!saveProjectWhenCompileCompletes) return;
            saveProjectWhenCompileCompletes = false;
            if (IsCurrentLoaded && !EngineCore.IsInPlayMode)
                SaveCurrentProject();
        }

		/// <summary>
		/// Builds a live world from serialized data without making it current. The caller
		/// decides where it belongs in the loaded set.
		/// </summary>
		private static World CreateWorldFromData(
			WorldData worldData, string? relativePath,
			Dictionary<Type, IComponent>? editorCamera, bool enabled)
		{
			string worldName = relativePath != null
				? Path.GetFileNameWithoutExtension(relativePath)
				: worldData.Name;
			if (string.IsNullOrWhiteSpace(worldName)) worldName = "World";

			World world = new(worldName)
			{
				entities = [],
				NextEntityId = worldData.NextEntityId,
				Enabled = enabled,
			};

			foreach (EntityData entityData in worldData.Entities)
			{
				world.entities.Add(entityData.Id);
				foreach (ComponentData componentData in entityData.Components)
					world.AddComponentFromData(entityData.Id, componentData);
			}

			// Old-format worlds predate the FluidSettings/OceanSettings components and the
			// cloud kind-profile fields. Patch them once here, before Bind() snapshots the
			// world, so untouched old worlds still open clean. Current-format worlds skip
			// this entirely: a component the user removed must stay removed.
			bool legacyWorldFormat = worldData.FormatVersion < WorldData.CurrentFormatVersion;
			if (legacyWorldFormat)
			{
				// Add the settings cards default-off so old worlds keep rendering as before.
				WorldTemplates.EnsureFluidSettings(world);
				WorldTemplates.EnsureOceanSettings(world);
				foreach ((uint _, CloudSettings clouds) in world.QueryData<CloudSettings>())
					CloudKindProfiles.EnsureMigrated(clouds);
			}

			// The editor camera is viewport state that WorldData deliberately leaves out.
			if (editorCamera != null)
			{
				world.entities.Add(EditorCamera.EditorCameraId);
				foreach (var kv in editorCamera)
					world.AddComponent(EditorCamera.EditorCameraId, kv.Value);
			}

			world.RegisterAllSystems();

			// AppStart is app-lifetime (deduplicated by system type inside World), while
			// Awake is per-world.
			world.CallAppStart();
			world.CallAwake();

			if (relativePath != null) WorldStore.Bind(world, relativePath);
			return world;
		}

		/// <summary>
		/// Replaces the entire loaded world set with fresh worlds rebuilt from snapshots.
		/// Used after a script reload so every world gets the new component/system types.
		/// </summary>
		private static void RebuildLoadedWorlds(List<PendingWorld> snapshots, string? activePath)
		{
			World? outgoingActive = WorldManager.CurrentWorld;
			Dictionary<Type, IComponent>? editorCamera = null;
			if (outgoingActive != null && outgoingActive.EntityExists(EditorCamera.EditorCameraId))
				editorCamera = outgoingActive.GetClonedComponents(EditorCamera.EditorCameraId);

			int oldActiveIndex = outgoingActive != null
				? WorldManager.LoadedWorlds.ToList().IndexOf(outgoingActive)
				: -1;

			foreach (World world in WorldManager.LoadedWorlds.ToArray())
			{
				try { world.CallUnload(); }
				catch (Exception ex) { Debug.Warning("ProjectManager: CallUnload threw during world rebuild", ex); }
				world.systems.Clear();
			}
			WorldManager.ClearAllWorlds();

			List<World> rebuilt = [];
			for (int i = 0; i < snapshots.Count; i++)
			{
				PendingWorld snapshot = snapshots[i];
				bool isActive = activePath != null
					? string.Equals(snapshot.RelativePath, activePath, StringComparison.OrdinalIgnoreCase)
					: i == oldActiveIndex;

				World world = CreateWorldFromData(snapshot.Data, snapshot.RelativePath,
					isActive ? editorCamera : null, snapshot.Enabled);
				WorldManager.LoadWorld(world, activate: false);
				rebuilt.Add(world);
			}

			if (rebuilt.Count == 0)
			{
				WorldManager.EnsureDefaultWorld();
				return;
			}

			World active = rebuilt.FirstOrDefault(world =>
							   world.File != null && string.Equals(world.File.RelativePath,
								   activePath, StringComparison.OrdinalIgnoreCase))
						   ?? rebuilt.FirstOrDefault(world => world.Enabled)
						   ?? rebuilt[0];
			WorldManager.SetActiveWorld(active);

			CurrentProjectData?.ActiveWorld = active.File?.RelativePath;

			WorldsRebuilt?.Invoke();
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

            // Already loaded: just activate it.
            World? existing = WorldManager.LoadedWorlds.FirstOrDefault(world =>
                world.File != null && string.Equals(world.File.RelativePath, relativePath,
                    StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                if (!existing.Enabled) WorldManager.SetWorldEnabled(existing, true);
                WorldManager.SetActiveWorld(existing);

                CurrentProjectData?.ActiveWorld = relativePath;
                if (!SaveProject(CurrentProjectName!, CurrentProjectPath!))
                    Debug.Warning("Project Manager: the world was activated but the project file could not be updated.");

                return true;
            }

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

            // Play-mode changes are throwaway state: leave play mode before loading more
            // content into the editor.
            if (EngineCore.IsInPlayMode) EngineCore.ExitPlayMode();

            Dictionary<Type, IComponent>? editorCamera = null;
            if (current != null && current.EntityExists(EditorCamera.EditorCameraId))
                editorCamera = current.GetClonedComponents(EditorCamera.EditorCameraId);

            // Additive load: the other worlds stay loaded. Their unsaved edits are not
            // disturbed; autosave/project save handles them separately.
            World newWorld = CreateWorldFromData(worldData, relativePath, editorCamera, enabled: true);
            WorldManager.LoadWorld(newWorld);

            CurrentProjectData?.ActiveWorld = relativePath;

            // Persist which world is open so reopening the project starts here.
            if (!SaveProject(CurrentProjectName!, CurrentProjectPath!))
                Debug.Warning("Project Manager: the world was opened but the project file could not be updated.");

            Debug.Info($"Project Manager: opened world '{relativePath}'");
            return true;
        }

        /// <summary>
        /// Closes one loaded world, saving it first when it has unsaved changes. The last
        /// loaded world cannot be closed; the editor always needs a world to edit.
        /// </summary>
        /// <param name="world">World to close</param>
        /// <param name="error">Reason the world was not closed</param>
        /// <returns>Whether the world is no longer loaded</returns>
        public static bool CloseWorld(World world, out string? error)
        {
            error = null;
            if (!IsCurrentLoaded)
            {
                error = "No project is loaded.";
                return false;
            }

            if (!WorldManager.IsWorldLoaded(world))
            {
                error = "The world is not loaded.";
                return false;
            }

            if (WorldManager.LoadedWorlds.Count <= 1)
            {
                error = "The last loaded world cannot be closed. Open or create another world first.";
                return false;
            }

            if (pendingReloadBlocksSave)
            {
                error = "Wait for the project's scripts to finish loading before closing a world.";
                return false;
            }

            if (EngineCore.IsInPlayMode) EngineCore.ExitPlayMode();

            if (WorldStore.HasUnsavedChanges(world) && !WorldStore.Save(world))
            {
                error = $"The world '{world.Name}' could not be saved, so it was not closed.";
                return false;
            }

            try { world.CallUnload(); }
            catch (Exception ex) { Debug.Warning($"ProjectManager: CallUnload threw while closing '{world.Name}'", ex); }
            world.systems.Clear();

            WorldManager.UnloadWorld(world);

            CurrentProjectData?.ActiveWorld = WorldManager.CurrentWorld?.File?.RelativePath;

            if (!SaveProject(CurrentProjectName!, CurrentProjectPath!))
                Debug.Warning("Project Manager: the world was closed but the project file could not be updated.");

            Debug.Info($"Project Manager: closed world '{world.Name}'");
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

			if (EngineCore.IsInPlayMode)
			{
				Debug.Warning("Project Manager: Save As is disabled while play mode is running.");
				return false;
			}

			// Save As with an open project copies the live project into the new location,
			// closes the old project, and loads the copy. The project-less path below
			// turns the startup world into a new project instead.
			if (IsCurrentLoaded) return SaveCurrentProjectAs(projName, projDir);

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

			pendingWorldReloads = null;
			pendingActiveWorld = null;
			firstCompileHandled = false;
			deferredPlayReload = false;
			deferredPlayReloadWasFirstCompile = false;
			compileStartedDuringPlay = false;
			saveProjectWhenCompileCompletes = false;

			ScriptCompilationPipeline.Initialize();
			ScriptCompilationPipeline.CompilationStarted += OnCompilationStarted;
			ScriptCompilationPipeline.ScriptsLoaded += OnScriptsLoaded;
			ScriptCompilationPipeline.CompilationCompleted += OnCompilationCompleted;
			EngineCore.PlayModeChanged -= OnPlayModeChanged;
			EngineCore.PlayModeChanged += OnPlayModeChanged;
			_ = ScriptCompilationPipeline.RefreshAndCompileAsync();

			ProjectLoaded?.Invoke();
			return true;
		}

        /// <summary>
        /// Saves the open project as a copy in a new directory, preserving its assets,
        /// scripts, worlds, sequences and settings, then switches the editor to the copy.
        /// </summary>
        private static bool SaveCurrentProjectAs(string projName, string projDir)
        {
            if (string.IsNullOrWhiteSpace(CurrentProjectPath) ||
                string.IsNullOrWhiteSpace(CurrentProjectName))
                return false;

            string sourceDir;
            string targetDir;
            try
            {
                sourceDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(CurrentProjectPath));
                targetDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projDir));
            }
            catch (Exception ex)
            {
                Debug.Error("Project Manager: Save As path is invalid", ex);
                return false;
            }

            if (string.Equals(sourceDir, targetDir, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(projName, CurrentProjectName, StringComparison.OrdinalIgnoreCase))
                {
                    Debug.Warning("Project Manager: Save As needs a different directory to change the project name.");
                    return false;
                }
                return SaveCurrentProject();
            }

            if (IsSubPath(sourceDir, targetDir) || IsSubPath(targetDir, sourceDir))
            {
                Debug.Warning("Project Manager: Save As target must not be inside the current project (or vice versa).");
                return false;
            }

            try
            {
                // Flush whatever is currently live to the old project before copying it.
                if (!SaveCurrentProject()) return false;

                string sourceProjectFile = GetProjectPath(sourceDir, CurrentProjectName);
                if (!File.Exists(sourceProjectFile))
                {
                    Debug.Error($"Project Manager: Save As could not find '{sourceProjectFile}'.");
                    return false;
                }

                DivisionProject? projectData =
                    Deserialize.Default<DivisionProject>(File.ReadAllText(sourceProjectFile));
                if (projectData == null) return false;
                projectData.Name = projName;
                projectData.LastSaved = DateTime.Now;
                projectData.FormatVersion = DivisionProject.CurrentFormatVersion;

                if (!ForceValidateProjectDirectory(projName, targetDir)) return false;

                string sourceAssets = Path.Combine(sourceDir, "Assets");
                if (Directory.Exists(sourceAssets))
                    CopyDirectory(sourceAssets, Path.Combine(targetDir, "Assets"));

                // A not-yet-clean target may contain an older project file. The caller has
                // already confirmed an overwrite when one exists; keep only the new file so
                // LoadProject cannot pick up an unrelated project.
                foreach (string staleProject in Directory.EnumerateFiles(
                    targetDir, "*.divp", SearchOption.TopDirectoryOnly))
                    File.Delete(staleProject);

                WriteFileAtomic(GetProjectPath(targetDir, projName), Serialize.Default(projectData));

                CloseProject();
                if (!LoadProject(targetDir))
                {
                    Debug.Error($"Project Manager: Save As wrote '{targetDir}' but could not reload it.");
                    // Best effort: put the user back in the snapshot the old project still
                    // has on disk rather than leaving the editor project-less.
                    if (Directory.Exists(sourceDir)) LoadProject(sourceDir);
                    return false;
                }

                // The copied project's first script compile can briefly block saves while
                // custom components are restored. Persist the layout once that guard lifts.
                if (!firstCompileHandled) saveProjectWhenCompileCompletes = true;
                Debug.Info($"Project Manager: saved project as '{projName}' at '{targetDir}'");
                return true;
            }
            catch (Exception ex)
            {
                Debug.Error($"Project Manager: Save As failed for '{projDir}'", ex);
                return false;
            }
        }

        private static bool IsSubPath(string parent, string child) =>
            child.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        private static void CopyDirectory(string sourceDirectory, string targetDirectory)
        {
            Directory.CreateDirectory(targetDirectory);
            foreach (string file in Directory.EnumerateFiles(sourceDirectory))
                File.Copy(file, Path.Combine(targetDirectory, Path.GetFileName(file)), overwrite: true);
            foreach (string directory in Directory.EnumerateDirectories(sourceDirectory))
                CopyDirectory(directory, Path.Combine(targetDirectory, Path.GetFileName(directory)));
        }

        /// <summary>
        /// Saves the current project.
        /// </summary>
        /// <returns>If a project is loaded</returns>
        public static bool SaveCurrentProject()
        {
            if (EngineCore.IsInPlayMode)
            {
                Debug.Warning("Project Manager: save skipped - stop play mode before saving the live world.");
                return false;
            }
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
                    CurrentProjectData.FormatVersion = DivisionProject.CurrentFormatVersion;
                }
                else CurrentProjectData = new DivisionProject(projName);

                // Every loaded world is its own asset. Saving only the dirty ones keeps
                // periodic autosave from rewriting every world on every tick.
                List<World> worlds = [];
                if (WorldManager.LoadedWorlds.Count > 0 &&
                    (WorldManager.CurrentWorld == null ||
                     WorldManager.IsWorldLoaded(WorldManager.CurrentWorld)))
                {
                    worlds.AddRange(WorldManager.LoadedWorlds);
                }
                else if (WorldManager.CurrentWorld != null)
                {
                    // Compatibility for tools/tests that make one world current without
                    // loading it: save that world as the project's only world.
                    worlds.Add(WorldManager.CurrentWorld);
                }

                if (worlds.Count == 0) return false;

                List<ProjectWorldEntry> entries = [];
                foreach (World world in worlds)
                {
                    if (WorldStore.HasUnsavedChanges(world) && !WorldStore.Save(world))
                        return false;

                    if (world.File == null || string.IsNullOrWhiteSpace(world.File.RelativePath))
                        return false;

                    entries.Add(new ProjectWorldEntry
                    {
                        RelativePath = world.File.RelativePath,
                        Enabled = world.Enabled,
                    });
                }

                CurrentProjectData.LoadedWorlds = entries;
                CurrentProjectData.ActiveWorld = WorldManager.CurrentWorld?.File?.RelativePath
                    ?? entries[0].RelativePath;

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
            // Dispose any previous manager first so its AssetChanged subscription is removed
            // before the new project's manager takes over.
            AssetManager?.Dispose();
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

            // The project is closing; do not restore the pre-play snapshots into worlds
            // that are about to be destroyed.
            EngineCore.PlayModeChanged -= OnPlayModeChanged;
            if (EngineCore.IsInPlayMode) EngineCore.ResetPlayMode();

            List<World> outgoingWorlds = [.. WorldManager.LoadedWorlds];
            if (WorldManager.CurrentWorld != null && !outgoingWorlds.Contains(WorldManager.CurrentWorld))
                outgoingWorlds.Add(WorldManager.CurrentWorld);
            World? exitWorld = WorldManager.CurrentWorld ?? outgoingWorlds.FirstOrDefault();

            foreach (World outgoingWorld in outgoingWorlds)
            {
                try { outgoingWorld.CallUnload(); }
                catch (Exception ex) { Debug.Warning($"Project Manager: CallUnload threw closing '{outgoingWorld.Name}'", ex); }

                // Drop the system instances entirely. Their types still exist, but nothing in this world can reach them
                outgoingWorld.systems.Clear();
            }

            // AppExit is application-lifetime and must run once, not once per world.
            if (exitWorld != null)
            {
                try { exitWorld.CallAppExit(); }
                catch (Exception ex) { Debug.Warning("Project Manager: CallAppExit threw during close", ex); }
            }

            ScriptCompilationPipeline.CompilationStarted -= OnCompilationStarted;
            ScriptCompilationPipeline.ScriptsLoaded -= OnScriptsLoaded;
            ScriptCompilationPipeline.CompilationCompleted -= OnCompilationCompleted;
            ScriptCompilationPipeline.Shutdown();

            WorldStore.DetachAssetNotifications();
            AssetDatabase.StopFileWatcher();
            AssetDatabase.SaveAll();
            // Dispose (not just UnloadAll): the manager must unsubscribe from AssetDatabase's
            // static AssetChanged event so the outgoing project's cache cannot react to the
            // next project's asset events.
            AssetManager?.Dispose();

            // Now safe to forget the world
            WorldManager.ClearAllWorlds();

            // The next project gets fresh application-lifetime system instances, so
            // their AppStart callbacks must be allowed to run again.
            World.ResetAppStartTracking();

            pendingWorldReloads = null;
            pendingActiveWorld = null;
            firstCompileHandled = false;
            pendingReloadBlocksSave = false;
            deferredPlayReload = false;
            deferredPlayReloadWasFirstCompile = false;
            compileStartedDuringPlay = false;
            saveProjectWhenCompileCompletes = false;

            AssetManager = null;
            CurrentProjectName = null;
            CurrentProjectPath = null;
            CurrentProjectData = null;

            ProjectClosed?.Invoke();
        }
    }
}
