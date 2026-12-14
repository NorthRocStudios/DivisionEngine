//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Components.SDFs.Primitives;
using DivisionEngine.MathUtilities;
using DivisionEngine.Projects;
using DivisionEngine.Rendering;
using Random = DivisionEngine.MathUtilities.Random;

namespace DivisionEngine
{
    /// <summary>
    /// Manages all worlds loaded and currently active.
    /// </summary>
    public static class WorldManager
    {
        /// <summary>
        /// Current active world.
        /// </summary>
        public static World? CurrentWorld { get; private set; }
        private static readonly Dictionary<string, World> worlds = [];
        private static readonly List<World> loadedWorlds = [];
        private static readonly Lock loadedGate = new();
        private static World[] loadedSnapshot = [];

        /// <summary>
        /// Every world currently loaded, in the order they were opened. This is what the
        /// editor lists, renders and saves; <see cref="CurrentWorld"/> is the active one.
        /// </summary>
        public static IReadOnlyList<World> LoadedWorlds => loadedSnapshot;

        /// <summary>Whether <paramref name="world"/> is part of the loaded set.</summary>
        public static bool IsWorldLoaded(World world) => loadedSnapshot.Contains(world);

        /// <summary>
        /// Finds the loaded world backed by a project asset. Asset identity is preferred, with
        /// the relative path as a fallback for worlds whose file was bound before the asset
        /// database had a GUID. Used by asset cards/inspectors, which have no importer for
        /// worlds and therefore derive load state from this set.
        /// </summary>
        public static World? FindLoadedWorld(string? assetId, string relativePath)
        {
            string normalizedPath = (relativePath ?? string.Empty).Replace('/', '\\');
            foreach (World world in loadedSnapshot)
            {
                WorldFile? file = world.File;
                if (file == null) continue;
                if (!string.IsNullOrEmpty(assetId) &&
                    string.Equals(file.AssetId, assetId, StringComparison.Ordinal))
                {
                    return world;
                }

                if (string.Equals(file.RelativePath.Replace('/', '\\'), normalizedPath,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return world;
                }
            }

            return null;
        }

        /// <summary>
        /// Raised when the loaded set, active world or enabled state changes. Editor
        /// windows use this to refresh world-aware state after additive loads and closes.
        /// </summary>
        public static event Action? WorldsChanged;

        private static void NotifyWorldsChanged() => WorldsChanged?.Invoke();

        /// <summary>
        /// Fills <paramref name="destination"/> with the worlds that should render and
        /// simulate this frame. In normal editor/project use that is every loaded world
        /// that is enabled. Legacy callers that make a single world current without
        /// loading it (CLI tests, tools) keep rendering just that world.
        /// </summary>
        public static void CollectWorlds(List<World> destination)
        {
            destination.Clear();
            World[] loaded = loadedSnapshot;
            World? current = CurrentWorld;

            if (current != null && loaded.Contains(current))
            {
                foreach (World world in loaded)
                    if (world.Enabled) destination.Add(world);
                return;
            }

            if (current != null) destination.Add(current);
        }

        /// <summary>
        /// Adds a world to the loaded set without disturbing the others, and optionally
        /// makes it active. Called when a project loads a world or the editor opens one
        /// additively.
        /// </summary>
        public static void LoadWorld(World world, bool activate = true)
        {
            lock (loadedGate)
            {
                if (!loadedWorlds.Contains(world)) loadedWorlds.Add(world);
                RefreshLoadedSnapshotLocked();
            }
            SetWorld(world);

            if (activate) SetActiveWorld(world);
            else RenderPipeline.Instance?.BindCurrentWorld();
            NotifyWorldsChanged();
        }

        /// <summary>
        /// Removes a world from the loaded set. The caller runs the world's unload/app-exit
        /// callbacks first; this only updates manager state and re-targets the active world.
        /// </summary>
        public static void UnloadWorld(World world)
        {
            bool removed;
            lock (loadedGate)
            {
                removed = loadedWorlds.Remove(world);
                RefreshLoadedSnapshotLocked();
            }
            if (!removed) return;

            foreach (var entry in worlds.Where(pair => ReferenceEquals(pair.Value, world)).ToList())
                worlds.Remove(entry.Key);

            if (ReferenceEquals(CurrentWorld, world))
            {
                World? next = loadedSnapshot.FirstOrDefault(candidate => candidate.Enabled);
                SetActiveWorld(next);
            }
            else
            {
                RenderPipeline.Instance?.BindCurrentWorld();
            }
            NotifyWorldsChanged();
        }

        /// <summary>
        /// Makes a world the active one. The active world supplies the editor camera,
        /// environment and render settings; every enabled world still renders.
        /// </summary>
        public static void SetActiveWorld(World? world)
        {
            if (world != null && !loadedSnapshot.Contains(world) && !ReferenceEquals(world, CurrentWorld))
            {
                lock (loadedGate)
                {
                    if (!loadedWorlds.Contains(world)) loadedWorlds.Add(world);
                    RefreshLoadedSnapshotLocked();
                }
            }

            World? previous = CurrentWorld;
            if (world != null && previous != null && !ReferenceEquals(previous, world))
                TransferEditorCameraView(previous, world);

            CurrentWorld = world;
            RenderPipeline.Instance?.BindCurrentWorld();
            NotifyWorldsChanged();
        }

        /// <summary>
        /// Copies the editor camera view from one world into another, so switching the
        /// active world does not move the viewport.
        /// </summary>
        public static void TransferEditorCameraView(World from, World to)
        {
            if (ReferenceEquals(from, to)) return;
            if (!from.EntityExists(Components.EditorCamera.EditorCameraId)) return;

            Dictionary<Type, IComponent> components =
                from.GetClonedComponents(Components.EditorCamera.EditorCameraId);
            if (to.EntityExists(Components.EditorCamera.EditorCameraId))
                to.DestroyEntity(Components.EditorCamera.EditorCameraId);

            to.entities.Add(Components.EditorCamera.EditorCameraId);
            foreach (var kv in components)
                to.AddComponent(Components.EditorCamera.EditorCameraId, kv.Value);
        }

        /// <summary>
        /// Enables or disables a loaded world. A disabled world stays loaded and editable
        /// but contributes no rendering and receives no simulation callbacks. Disabling the
        /// active world activates the next enabled world (or leaves no active world).
        /// </summary>
        public static void SetWorldEnabled(World world, bool enabled)
        {
            if (world.Enabled == enabled) return;
            world.Enabled = enabled;

            // A disabled world stops simulating, so its voices must stop too instead of
            // being left running by the global audio mixer.
            if (!enabled) world.GetSystem<Systems.AudioSystem>()?.SilenceAll();

            if (!enabled && ReferenceEquals(CurrentWorld, world))
            {
                World? next = loadedSnapshot.FirstOrDefault(candidate =>
                    !ReferenceEquals(candidate, world) && candidate.Enabled);
                SetActiveWorld(next);
            }
            else if (enabled && CurrentWorld == null)
            {
                // Recovering from "all worlds disabled": the first world the user turns
                // back on becomes the active camera/environment world again.
                SetActiveWorld(world);
            }

            RenderPipeline.Instance?.BindCurrentWorld();
            NotifyWorldsChanged();
        }

        /// <summary>
        /// Creates a new default world.
        /// </summary>
        /// <param name="makeCurrent">Makes the newly created default world the current world</param>
        /// <returns>The new default world</returns>
        /// <summary>
        /// Returns the currently loaded world, warning when none exists. Editor code
        /// that needs a world should call this instead of repeating the null check.
        /// </summary>
        public static World? RequireCurrentWorld()
        {
            World? world = CurrentWorld;
            if (world == null) Debug.Warning("No world is currently loaded to add entities to");
            return world;
        }
        public static World CreateDefaultWorld(bool makeCurrent)
        {
            World newDefaultWorld = new World("default");
            newDefaultWorld.RegisterAllSystems();

            // Camera, environment and sun are shared with new world assets; the demo
            // objects below are what make the project-less world a showcase.
            WorldTemplates.AddStarterScene(newDefaultWorld);

            // Spheres
            int sphereCount = 1;
            for (int i = 0; i < sphereCount; i++)
            {
                for (int j = 0; j < sphereCount; j++)
                {
                    uint sphereEntity = newDefaultWorld.CreateEntity("Sphere");
                    newDefaultWorld.AddComponent(sphereEntity, new Transform
                    {
                        position = new float3((i - sphereCount / 2) * 5, 1, (j - sphereCount / 2) * 5),
                    });
                    newDefaultWorld.AddComponent(sphereEntity, new SDFSphere
                    {
                        radius = 2f,
                    });
                    newDefaultWorld.AddComponent(sphereEntity, new SDFMaterial
                    {
                        albedoColor = ColorPalette.Khaki,
                        roughness = 0.1f,
                        metallic = 1f,
                        ior = 1.5f,
                    });
                    newDefaultWorld.AddComponent(sphereEntity, new Shadows());
                    newDefaultWorld.AddComponent(sphereEntity, new Reflections());
                    newDefaultWorld.AddComponent(sphereEntity, new Refractions
                    {
                        absorptionColor = new float4(0.4f, 0.7f, 0.8f, 0.06f),
                    });
                }
            }

            // Terrain
            uint terrainEntity = newDefaultWorld.CreateEntity("Terrain");
            newDefaultWorld.AddComponent(terrainEntity, new Transform
            {
                position = new float3(0, -90, 0),
            });
            newDefaultWorld.AddComponent(terrainEntity, new SDFTerrain
            {
                size = 2000f,
                height = 45f,
                frequency = 0.0008f,
            });
            // Terrains are shaded by their own layered material (ground, cliff, snow);
            // without a project there are no textures, so the layer colors are the look.
            newDefaultWorld.AddComponent(terrainEntity, new SDFTerrainMaterial
            {
                groundColor = new float4(0.20f, 0.40f, 0.13f, 1f),
                cliffColor = new float4(0.30f, 0.30f, 0.31f, 1f),
                snowColor = new float4(0.93f, 0.95f, 0.98f, 1f),
                groundTiling = 14f,
                cliffTiling = 10f,
                snowTiling = 8f,
            });
            newDefaultWorld.AddComponent(terrainEntity, new Shadows { maxDistance = 500f, penumbraDistance = 90f });

            // Rounded Box
            uint boxEntity = newDefaultWorld.CreateEntity("Rounded Box");
            newDefaultWorld.AddComponent(boxEntity, new Transform
            {
                position = new float3(5, 3, -5),
                rotation = Quaternion.CreateFromYawPitchRoll(Random.NextFloat(), Random.NextFloat(), Random.NextFloat()),
            });
            newDefaultWorld.AddComponent(boxEntity, new SDFRoundedBox
            {
                size = new float3(1f, 2f, 1f),
                bevel = 0.25f,
            });
            newDefaultWorld.AddComponent(boxEntity, new SDFMaterial
            {
                albedoColor = ColorPalette.Crimson,
            });
            newDefaultWorld.AddComponent(boxEntity, new Shadows());
            newDefaultWorld.AddComponent(boxEntity, new Reflections());
            // Create world
            SetWorld(newDefaultWorld);
            if (makeCurrent)
            {
                EngineCore.Stop();
                CurrentWorld = newDefaultWorld;
            }
            return newDefaultWorld;
        }

        /// <summary>
        /// Sets / adds a world based off its name.
        /// </summary>
        /// <param name="world">World to add / set</param>
        public static void SetWorld(World world)
        {
            if (!worlds.TryAdd(world.Name, world))
                worlds[world.Name] = world;
        }

        /// <summary>
        /// Makes sure there is a world to edit, creating and starting the default world
        /// when none is loaded. The editor calls this at startup and whenever a project is
        /// closed without a world to replace it.
        /// </summary>
        /// <remarks>
        /// The renderer is rebound to whatever world ends up current. Tearing a project
        /// down unbinds the renderer, so without this a project-less editor would keep
        /// presenting the last frame of the closed project and ignore every edit in the
        /// new world until another project load happened to bind it again.
        /// </remarks>
        /// <returns>The current world</returns>
        public static World EnsureDefaultWorld()
        {
            World world;
            if (CurrentWorld is { } current)
            {
                world = current;
                if (!IsWorldLoaded(current)) LoadWorld(current, activate: false);
            }
            else
            {
                world = CreateDefaultWorld(makeCurrent: true);
                world.CallAppStart();
                world.CallAwake();
                LoadWorld(world);
            }

            RenderPipeline.Instance?.BindCurrentWorld();
            return world;
        }

        /// <summary>
        /// Renames a world and re-keys the registry so lookups by name keep working.
        /// </summary>
        /// <param name="world">World to rename</param>
        /// <param name="newName">New world name</param>
        public static void RenameWorld(World world, string newName)
        {
            if (string.IsNullOrWhiteSpace(newName) ||
                string.Equals(world.Name, newName, StringComparison.Ordinal)) return;

            foreach (var entry in worlds.Where(pair => ReferenceEquals(pair.Value, world)).ToList())
                worlds.Remove(entry.Key);

            world.Name = newName;
            worlds[newName] = world;
        }

        /// <summary>
        /// Checks if a world exists in the world manager.
        /// </summary>
        /// <param name="name">Name to check for</param>
        /// <returns>If world exists</returns>
        public static bool HasWorld(string name) => worlds.ContainsKey(name);

        /// <summary>
        /// Gets a world based off a certain name.
        /// </summary>
        /// <param name="name">Name of the world to retrieve</param>
        /// <returns>The world referenced by name</returns>
        public static World? GetWorld(string name)
        {
            worlds.TryGetValue(name, out var world);
            return world;
        }

        /// <summary>
        /// Switches the current world to the one referenced by a certain name.
        /// </summary>
        /// <param name="name">Name of the world to make current</param>
        /// <returns>Whether or not the switch was successful</returns>
        public static bool SwitchWorld(string name)
        {
            if (worlds.TryGetValue(name, out var world))
            {
                EngineCore.Stop();
                CurrentWorld = world;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Removes a world from the world manager.
        /// </summary>
        /// <param name="name">Name of the world to remove</param>
        /// <returns>Whether the world could be removed or not</returns>
        public static bool RemoveWorld(string name)
        {
            if (CurrentWorld == worlds[name]) return false;
            return worlds.Remove(name);
        }

        /// <summary>
        /// Clears the current world and drops the world dictionary. Called on project
        /// close so old worlds stop holding references to old script assemblies -
        /// without this, ALC unload can never complete and stale system instances
        /// keep ticking.
        /// </summary>
        public static void ClearAllWorlds()
        {
            EngineCore.Stop();
            worlds.Clear();
            lock (loadedGate)
            {
                loadedWorlds.Clear();
                RefreshLoadedSnapshotLocked();
            }
            CurrentWorld = null;
            NotifyWorldsChanged();
        }

        private static void RefreshLoadedSnapshotLocked() =>
            loadedSnapshot = [.. loadedWorlds];

        #region playModeSpecific

        /// <summary>
        /// Restores the current world from a backup without changing world instance.
        /// </summary>
        /// <param name="backupWorld">The backup world to restore from</param>
        public static void RestoreWorldState(World backupWorld)
        {
            if (CurrentWorld == null) return;

            bool wasRunning = EngineCore.IsRunning;
            if (wasRunning) EngineCore.Stop();
            CurrentWorld.RestoreFrom(backupWorld); // Restore state into existing world
            RenderPipeline.Instance?.BindCurrentWorld(); // Rebind renderer
            if (wasRunning) EngineCore.Start();

            Debug.Info($"Restored world state from: {backupWorld.Name}");
        }

        #endregion playModeSpecific
    }
}







