//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine
{
    /// <summary>
    /// Core class that responsible for scheduling calls in Division Engine.
    /// </summary>
    public static class EngineCore
    {
        /// <summary>
        /// Is the engine running?
        /// </summary>
        public static bool IsRunning { get; private set; }

        /// <summary>
        /// Is the engine paused?
        /// </summary>
        public static bool IsPaused { get; private set; }

        /// <summary>
        /// Is the engine in play mode?
        /// </summary>
        public static bool IsInPlayMode { get; private set; }

        private sealed record PlaySnapshot(World World, World Backup, bool Enabled);

        /// <summary>
        /// Saved state for every loaded world, restored when play mode stops.
        /// </summary>
        private static List<PlaySnapshot>? savedWorlds;

        /// <summary>
        /// Event fired when play mode changes, true if in play mode, false if not.
        /// </summary>
        public static event Action<bool>? PlayModeChanged;

        /// <summary>
        /// Start the engine.
        /// </summary>
        public static void Start()
        {
            if (IsRunning) return;

            IsRunning = true;
            IsPaused = false;
            Debug.Info("Engine Core: Starting");

            List<World> worlds = [];
            WorldManager.CollectWorlds(worlds);
            foreach (World world in worlds) world.CallAwake();
        }

        /// <summary>
        /// Stop the engine.
        /// </summary>
        public static void Stop()
        {
            if (!IsRunning) return;

            IsRunning = false;
            IsPaused = false;
            Debug.Info("Engine Core: Stopping");

            List<World> worlds = [];
            WorldManager.CollectWorlds(worlds);
            foreach (World world in worlds) world.CallUnload();
        }

        /// <summary>
        /// Pause the engine.
        /// </summary>
        public static void Pause()
        {
            if (!IsRunning) return;
            IsPaused = true;
            Debug.Info("Engine Core: Paused");
            
        }

        /// <summary>
        /// Resume the engine.
        /// </summary>
        public static void Resume()
        {
            if (!IsRunning) return;
            IsPaused = false;
            Debug.Info("Engine Core: Resumed");
        }

        /// <summary>
        /// Execute a frame in the engine.
        /// </summary>
        /// <param name="step">Run exactly one frame even while paused (editor "Advance Frame").</param>
        /// <returns>Whether the frame was successfully executed</returns>
        public static bool RunFrame(bool step = false)
        {
            if (!IsRunning) return false;
            if (IsPaused && !step) return false;

            // Every enabled loaded world gets its own update phases. Worlds run
            // independently: a system in one world only ever sees that world.
            List<World> worlds = [];
            WorldManager.CollectWorlds(worlds);

            for (int i = 0; i < worlds.Count; i++) worlds[i].CallUpdate();
            for (int i = 0; i < worlds.Count; i++) worlds[i].CallFixedUpdate();

            AppSystems.CallUpdate();
            AppSystems.CallFixedUpdate();
            Systems.AudioSystem.AdvanceFrame();
            return true;
        }

        /// <summary>
        /// Saves the current world state for later restoration.
        /// </summary>
        public static void SaveWorldState()
        {
            List<World> worlds = [];
            if (WorldManager.LoadedWorlds.Count > 0 &&
                WorldManager.CurrentWorld != null &&
                WorldManager.IsWorldLoaded(WorldManager.CurrentWorld))
            {
                worlds.AddRange(WorldManager.LoadedWorlds);
            }
            else if (WorldManager.CurrentWorld != null)
            {
                worlds.Add(WorldManager.CurrentWorld);
            }

            if (worlds.Count == 0)
            {
                Debug.Warning("Cannot save world state: No current world");
                return;
            }

            savedWorlds = [];
            foreach (World world in worlds)
                savedWorlds.Add(new PlaySnapshot(world, world.Clone(), world.Enabled));

            Debug.Info($"World state saved for {savedWorlds.Count} world(s)");
        }

        /// <summary>
        /// Restores the previously saved world state.
        /// </summary>
        public static void RestoreWorldState()
        {
            if (savedWorlds == null)
            {
                Debug.Warning("Cannot restore world state: No saved world");
                return;
            }

            foreach (PlaySnapshot snapshot in savedWorlds)
            {
                if (!WorldManager.IsWorldLoaded(snapshot.World)) continue;
                snapshot.World.RestoreFrom(snapshot.Backup);
                snapshot.World.Enabled = snapshot.Enabled;
            }

            savedWorlds = null;
            Debug.Info("World state restored");
        }

        /// <summary>
        /// Enters play mode - saves current state and starts simulation.
        /// </summary>
        public static void EnterPlayMode()
        {
            if (IsInPlayMode)
            {
                Debug.Warning("Already in play mode");
                return;
            }

            // Save current world state
            SaveWorldState();
            Start();
            IsInPlayMode = true;
            PlayModeChanged?.Invoke(true);
            Debug.Info("Entered Play Mode");
        }

        /// <summary>
        /// Exits play mode - stops simulation and restores saved state.
        /// </summary>
        public static void ExitPlayMode()
        {
            if (!IsInPlayMode)
            {
                Debug.Warning("Not in play mode");
                return;
            }

            Stop();
            RestoreWorldState();
            IsInPlayMode = false;
            PlayModeChanged?.Invoke(false);
            Debug.Info("Exited Play Mode");
        }

        /// <summary>
        /// Resets the play mode without restoring state (for new game starts).
        /// </summary>
        public static void ResetPlayMode()
        {
            if (!IsInPlayMode) return;

            // Just stop without restoring
            Stop();
            IsInPlayMode = false;
            PlayModeChanged?.Invoke(false);
            Debug.Info("Play Mode Reset");
        }
    }
}
