//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System.Diagnostics;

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

        /// <summary>
        /// Fixed simulation step rate: 60 Hz. FixedUpdate callbacks run from an accumulator
        /// in whole steps of this length, independent of how often RunFrame is called.
        /// </summary>
        public const double FixedTimeStep = 1.0 / 60.0;

        /// <summary>
        /// Largest wall-clock delta a single RunFrame may advance the simulation by. A long
        /// stall (hovering a menu, a shader compile, a breakpoint) is clamped to this so the
        /// simulation slows down for one frame instead of teleporting or spiralling on fixed
        /// steps.
        /// </summary>
        public const double MaxFrameDelta = 0.1;

        /// <summary>
        /// Hard cap on fixed steps run by one RunFrame (MaxFrameDelta / FixedTimeStep = 6).
        /// </summary>
        public const int MaxFixedStepsPerFrame = 6;

        // The engine's own monotonic simulation clock. It deliberately does not read the
        // renderer's DeltaTime/Time: rendering, editor ticks and the Player loop all run at
        // different cadences, so simulation time has to be measured independently of them.
        private static readonly Stopwatch simulationClock = new();
        private static double lastFrameTimestamp;
        private static double simulationTime;
        private static double frameDelta;
        private static double fixedAccumulator;

        /// <summary>
        /// Accumulated simulation time in seconds. Advances by the clamped wall-clock delta
        /// of every RunFrame, resets to zero on <see cref="Start"/>, and is read by
        /// <see cref="Systems.TimeSystem.Time"/>.
        /// </summary>
        public static double SimulationTime => simulationTime;

        /// <summary>
        /// Simulation delta of the most recent RunFrame in seconds (zero when stopped or
        /// paused). Read by <see cref="Systems.TimeSystem.DeltaTime"/>.
        /// </summary>
        public static double DeltaTime => frameDelta;

        /// <summary>Length of one fixed simulation step in seconds.</summary>
        public static double FixedDeltaTime => FixedTimeStep;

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
        /// Event fired when play mode is paused or resumed. Play mode itself does not change
        /// when Pause is pressed, so UI that shows "Playing" versus "Paused" (the main
        /// toolbar pill and the animation transport) needs its own signal.
        /// </summary>
        public static event Action<bool>? PauseChanged;

        /// <summary>
        /// Event fired just before play mode saves the world and starts simulating. Editor
        /// preview features use it to put the scene back the way it was before play mode took
        /// its snapshot; the snapshot itself must not capture preview animation values.
        /// </summary>
        public static event Action? PlayModeEntering;

        /// <summary>
        /// Start the engine.
        /// </summary>
        public static void Start()
        {
            if (IsRunning) return;

            IsRunning = true;
            SetPaused(false);
            ResetSimulationClock();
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
            SetPaused(false);
            // A stopped engine reports no elapsed simulation time; the next Start resets the
            // clock and accumulated time completely.
            frameDelta = 0d;
            fixedAccumulator = 0d;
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
            SetPaused(true);
            Debug.Info("Engine Core: Paused");
            
        }

        /// <summary>
        /// Resume the engine.
        /// </summary>
        public static void Resume()
        {
            if (!IsRunning) return;
            SetPaused(false);
            Debug.Info("Engine Core: Resumed");
        }

        private static void SetPaused(bool paused)
        {
            if (IsPaused == paused) return;
            IsPaused = paused;

            if (IsRunning)
            {
                // Re-anchor the clock and drop any partial fixed-step debt on both pause and
                // resume. Otherwise the paused duration is charged to the first resumed frame
                // (or the accumulated debt fires a burst of fixed steps), which is the
                // catch-up jump this clock exists to prevent.
                lastFrameTimestamp = simulationClock.Elapsed.TotalSeconds;
                fixedAccumulator = 0d;
                frameDelta = 0d;
            }

            PauseChanged?.Invoke(paused);
        }

        private static void ResetSimulationClock()
        {
            simulationClock.Restart();
            lastFrameTimestamp = 0d;
            simulationTime = 0d;
            frameDelta = 0d;
            fixedAccumulator = 0d;
        }

        /// <summary>
        /// Execute a frame in the engine.
        /// </summary>
        /// <param name="step">Run exactly one frame even while paused (editor "Advance Frame").</param>
        /// <param name="forcedDelta">
        /// Optional simulation delta in seconds for deterministic tests. When set, the frame
        /// advances by this clamped delta instead of measuring wall-clock time.
        /// </param>
        /// <returns>Whether the frame was successfully executed</returns>
        public static bool RunFrame(bool step = false, double? forcedDelta = null)
        {
            if (!IsRunning) return false;
            if (IsPaused && !step) return false;

            // Measure this frame's simulation delta from the engine's own clock. Paused
            // "Advance Frame" steps run exactly one fixed step so a stepped frame always
            // advances systems that integrate by DeltaTime, regardless of wall time.
            double delta;
            if (IsPaused)
            {
                delta = FixedTimeStep;
            }
            else
            {
                double now = simulationClock.Elapsed.TotalSeconds;
                delta = now - lastFrameTimestamp;
                lastFrameTimestamp = now;
                if (forcedDelta.HasValue) delta = forcedDelta.Value;

                if (double.IsNaN(delta) || double.IsInfinity(delta) || delta < 0d) delta = 0d;
                delta = Math.Min(delta, MaxFrameDelta);
            }

            frameDelta = delta;
            simulationTime += delta;

            // Turn the elapsed time into whole 60 Hz steps. Leftover time stays in the
            // accumulator for the next frame, so the fixed rate is independent of how often
            // the editor timer or Player loop calls RunFrame. The cap drops excess debt so a
            // clamped stall cannot trigger a fixed-step cascade on following frames.
            int fixedSteps;
            if (IsPaused)
            {
                fixedSteps = 1;
                fixedAccumulator = 0d;
            }
            else
            {
                fixedAccumulator += delta;
                fixedSteps = (int)(fixedAccumulator / FixedTimeStep);
                if (fixedSteps > MaxFixedStepsPerFrame)
                {
                    fixedSteps = MaxFixedStepsPerFrame;
                    fixedAccumulator = 0d;
                }
                else
                {
                    fixedAccumulator -= fixedSteps * FixedTimeStep;
                }
            }

            // Every enabled loaded world gets its own update phases. Worlds run
            // independently: a system in one world only ever sees that world.
            List<World> worlds = [];
            WorldManager.CollectWorlds(worlds);

            for (int i = 0; i < worlds.Count; i++) worlds[i].CallUpdate();

            // Fixed steps run before the app Update pass so the animation playback system
            // (which applies the active sequence after every other system) keeps winning
            // over both Update and FixedUpdate integration, exactly as it did when one
            // fixed step ran between the world and app Update passes.
            for (int fixedStep = 0; fixedStep < fixedSteps; fixedStep++)
            {
                for (int i = 0; i < worlds.Count; i++) worlds[i].CallFixedUpdate();
            }

            AppSystems.CallUpdate();

            for (int fixedStep = 0; fixedStep < fixedSteps; fixedStep++)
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

            PlayModeEntering?.Invoke();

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
