//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System.Diagnostics;
using static DivisionEngine.Debug;

namespace DivisionEngine.Systems
{
    /// <summary>
    /// Manages the timing and frame rate of the engine.
    /// </summary>
    public class TimeSystem : SystemBase
    {
        public override SystemScope Scope => SystemScope.App;

        public const int FPSFramesMeasured = 20;

        private double timeBetweenFrames; // in seconds
        private int fpsFrameCounter;
        // Render-side clock used only to measure display FPS. Simulation time and delta come
        // from EngineCore's clock so a slow/absent renderer cannot stall the simulation.
        private readonly Stopwatch renderClock = new();
        private double lastRenderSeconds;

        /// <summary>
        /// Current simulation delta in the world (time between RunFrame calls) in seconds.
        /// This is EngineCore's clamped wall-clock delta, independent of the renderer.
        /// </summary>
        public static double DeltaTime => EngineCore.DeltaTime;

        /// <summary>
        /// Current delta time in the world (time between frames) in seconds, floating point.
        /// </summary>
        public static float DeltaTimeF => (float)DeltaTime;

        /// <summary>
        /// Current accumulated simulation time in the world, in seconds.
        /// </summary>
        public static double Time => EngineCore.SimulationTime;

        /// <summary>
        /// Current time in the world, floating point.
        /// </summary>
        public static float TimeF => (float)Time;

        /// <summary>
        /// Length of one fixed simulation step in seconds (60 Hz).
        /// </summary>
        public static double FixedDeltaTime => EngineCore.FixedTimeStep;

        /// <summary>
        /// Length of one fixed simulation step in seconds, floating point.
        /// </summary>
        public static float FixedDeltaTimeF => (float)FixedDeltaTime;

        /// <summary>
        /// Number of frames elapsed since world began.
        /// </summary>
        public static int FrameCount { get; private set; }

        /// <summary>
        /// Frames per second, recorded every 20 frames.
        /// </summary>
        public static float FPS { get; private set; }

        public override void Awake()
        {
            fpsFrameCounter = 0;
            FrameCount = 0;
            timeBetweenFrames = 0;
            renderClock.Restart();
            lastRenderSeconds = 0d;
            Info("Time measurement began in current world");
        }

        public override void Render()
        {
            FrameCount++;

            // Measure the display frame rate from the renderer's own cadence. Using the
            // simulation delta here would show 0 FPS while stopped and the sim rate (not the
            // render rate) while the two differ.
            if (!renderClock.IsRunning)
            {
                renderClock.Restart();
                lastRenderSeconds = 0d;
                return;
            }

            double now = renderClock.Elapsed.TotalSeconds;
            double renderDelta = now - lastRenderSeconds;
            lastRenderSeconds = now;
            if (renderDelta <= 0d) return;

            fpsFrameCounter++;
            timeBetweenFrames += renderDelta;
            if (fpsFrameCounter > FPSFramesMeasured)
            {
                FPS = fpsFrameCounter / (float)timeBetweenFrames;
                timeBetweenFrames = 0;
                fpsFrameCounter = 0;
            }
        }
    }
}
