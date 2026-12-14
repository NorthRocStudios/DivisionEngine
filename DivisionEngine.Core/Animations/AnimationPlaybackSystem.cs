//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Systems;

namespace DivisionEngine.Animations
{
    /// <summary>
    /// Plays the animation window's active sequence while the engine is in play mode.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The editor has one play state - the same Play/Stop control in the main toolbar and in
    /// the animation window. This system is what makes that play state also mean "play the
    /// active sequence": while the engine runs, it advances the sequence playhead and applies
    /// the animation after every world's update, so scripts and systems can still animate
    /// entities the sequence does not touch.
    /// </para>
    /// <para>
    /// The sequence's own <see cref="AnimationSequence.Playhead"/> is the source of truth, so
    /// the window, the ruler and playback all read the same time without a second clock.
    /// Stopping play mode restores the scene through <see cref="EngineCore"/>'s existing world
    /// snapshot, which is what makes animation preview non-destructive.
    /// </para>
    /// </remarks>
    public sealed class AnimationPlaybackSystem : SystemBase
    {
        /// <summary>Runs after the other app systems so sequence values win over simulation.</summary>
        public override int Priority => 1000;

        /// <summary>App-scoped: one playback state for the whole editor.</summary>
        public override SystemScope Scope => SystemScope.App;

        private static AnimationSequence? activeSequence;
        private static World? activeWorld;

        /// <summary>Sequence playback is currently bound to; null when no animation window is open.</summary>
        public static AnimationSequence? ActiveSequence => activeSequence;

        /// <summary>World the active sequence targets.</summary>
        public static World? ActiveWorld => activeWorld ?? (activeSequence == null ? null : AnimationBinder.ResolveWorld(activeSequence));

        /// <summary>True when a sequence is ready to play in play mode.</summary>
        public static bool IsActive => activeSequence != null;

        /// <summary>Raised when the active sequence changes.</summary>
        public static event Action? ActiveSequenceChanged;

        /// <summary>
        /// Binds or clears the sequence that play mode should drive. The animation window calls
        /// this when it opens, closes, or the artist picks another sequence.
        /// </summary>
        /// <param name="sequence">Sequence to play, or null to clear.</param>
        /// <param name="world">World the sequence animates.</param>
        public static void SetActive(AnimationSequence? sequence, World? world)
        {
            if (ReferenceEquals(activeSequence, sequence) && ReferenceEquals(activeWorld, world)) return;
            activeSequence = sequence;
            activeWorld = world;
            ActiveSequenceChanged?.Invoke();
        }

        /// <summary>
        /// Advances the active sequence by one frame's delta while the engine is playing.
        /// Paused or stopped play mode leaves the pose frozen.
        /// </summary>
        public override void Update()
        {
            AnimationSequence? sequence = activeSequence;
            if (sequence == null) return;
            if (!EngineCore.IsInPlayMode || !EngineCore.IsRunning) return;

            World? world = ActiveWorld;

            // The main toolbar's Advance Frame button calls EngineCore.RunFrame(step: true),
            // which services app systems once even while paused. Treat that call as an
            // animation frame step so the playhead follows the frame the rest of the engine
            // just simulated, exactly like the animation window's own step button.
            if (EngineCore.IsPaused)
            {
                Step(sequence, world, 1);
                return;
            }

            float delta = TimeSystem.DeltaTimeF;
            if (float.IsNaN(delta) || delta <= 0f) return;

            // A long hover or shader compile can produce a huge delta; clamp it so playback
            // slows down instead of teleporting across the sequence.
            delta = Math.Min(delta, 0.1f);
            Advance(sequence, world, delta);
        }

        /// <summary>Advances a sequence and applies its pose, handling the loop range.</summary>
        /// <param name="sequence">Sequence to advance.</param>
        /// <param name="world">World to apply to; null skips application.</param>
        /// <param name="deltaSeconds">Time to advance in seconds.</param>
        public static void Advance(AnimationSequence sequence, World? world, float deltaSeconds)
        {
            ArgumentNullException.ThrowIfNull(sequence);
            if (deltaSeconds <= 0f) return;

            float frameDuration = Math.Max(sequence.FrameDuration, 0f);
            float duration = Math.Max(sequence.Duration, frameDuration);
            float inPoint = Math.Clamp(sequence.InPoint, 0f, Math.Max(0f, duration - frameDuration));
            float outPoint = Math.Clamp(sequence.OutPoint,
                Math.Min(inPoint + frameDuration, duration), duration);
            float range = Math.Max(frameDuration, outPoint - inPoint);

            float time = sequence.Playhead;
            if (time < inPoint || time >= outPoint)
                time = sequence.Loop ? inPoint : Math.Min(outPoint - sequence.FrameDuration, Math.Max(inPoint, time));

            time += deltaSeconds;

            if (time >= outPoint)
            {
                if (sequence.Loop)
                {
                    time = inPoint + ((time - outPoint) % range);
                }
                else
                {
                    time = outPoint;
                    EngineCore.Pause();
                }
            }
            else if (time < inPoint)
            {
                time = inPoint;
            }

            sequence.Playhead = time;
            if (world != null)
                AnimationBinder.Apply(world, sequence, time);
        }

        /// <summary>Puts the playhead at a time and applies that pose immediately.</summary>
        /// <param name="sequence">Sequence to seek.</param>
        /// <param name="world">World to apply to; null skips application.</param>
        /// <param name="time">Target time in seconds.</param>
        /// <returns>The clamped time.</returns>
        public static float Seek(AnimationSequence sequence, World? world, float time)
        {
            ArgumentNullException.ThrowIfNull(sequence);
            sequence.Playhead = Math.Clamp(time, 0f, sequence.Duration);
            if (world != null)
                AnimationBinder.Apply(world, sequence, sequence.Playhead);
            return sequence.Playhead;
        }

        /// <summary>Steps the playhead by whole frames and applies the new pose.</summary>
        /// <param name="sequence">Sequence to step.</param>
        /// <param name="world">World to apply to; null skips application.</param>
        /// <param name="frames">Frames to step; negative steps backward.</param>
        public static void Step(AnimationSequence sequence, World? world, int frames)
        {
            ArgumentNullException.ThrowIfNull(sequence);
            float next = sequence.SnapToFrame(sequence.Playhead) + (frames * sequence.FrameDuration);
            Seek(sequence, world, next);
        }
    }
}
