//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System.Reflection;

namespace DivisionEngine.Animations
{
    /// <summary>
    /// Non-destructive edit-mode preview of a sequence: applies the sequence at the playhead
    /// and can put every touched component field back exactly as it was.
    /// </summary>
    /// <remarks>
    /// Play mode already restores the world from <see cref="EngineCore"/>'s snapshot when it
    /// stops. Scrubbing the timeline in edit mode does not enter play mode, so it needs its own
    /// memory of the values the animation overwrote. The preview collects those values through
    /// the binder's write observer the first time it touches each field, and <see cref="Hide"/>
    /// writes them back.
    /// </remarks>
    public sealed class AnimationScenePreview : IAnimationWriteObserver
    {
        private readonly List<FieldSnapshot> originals = [];
        private readonly HashSet<FieldSnapshotKey> captured = [];
        private AnimationSequence? sequence;
        private World? world;

        /// <summary>Sequence currently being previewed, or null.</summary>
        public AnimationSequence? Sequence => sequence;

        /// <summary>World the preview applies to, or null.</summary>
        public World? World => world;

        /// <summary>True while at least one field is holding a preview value.</summary>
        public bool HasSnapshot => originals.Count > 0;

        /// <summary>
        /// Applies the sequence at its current playhead. Replaces any previous preview first so
        /// switching sequences cannot leave stale values behind.
        /// </summary>
        /// <param name="target">Sequence to preview.</param>
        /// <param name="targetWorld">World to apply to; resolved from the sequence when null.</param>
        /// <returns>Number of fields written.</returns>
        public int Show(AnimationSequence target, World? targetWorld = null)
        {
            ArgumentNullException.ThrowIfNull(target);
            Hide();
            sequence = target;
            world = targetWorld ?? AnimationBinder.ResolveWorld(target);
            if (world == null) return 0;
            AnimationApplyResult result = AnimationBinder.Apply(world, target, target.Playhead, this);
            return result.FieldsWritten;
        }

        /// <summary>
        /// Re-applies the sequence at a new time, keeping the original scene values captured
        /// the first time a field was touched.
        /// </summary>
        /// <param name="time">Sequence time to apply; the playhead is updated too.</param>
        /// <returns>Number of fields written.</returns>
        public int Seek(float time)
        {
            if (sequence == null || world == null) return 0;
            sequence.Playhead = Math.Clamp(time, 0f, sequence.Duration);
            AnimationApplyResult result = AnimationBinder.Apply(world, sequence, sequence.Playhead, this);
            return result.FieldsWritten;
        }

        /// <summary>
        /// Re-applies the sequence at the current playhead without recapturing originals. Call
        /// after an edit (a key moved, a curve changed) so the viewport reflects the new pose.
        /// </summary>
        /// <returns>Number of fields written.</returns>
        public int Refresh()
        {
            if (sequence == null || world == null) return 0;
            AnimationApplyResult result = AnimationBinder.Apply(world, sequence, sequence.Playhead, this);
            return result.FieldsWritten;
        }

        /// <summary>Restores every field the preview touched and clears its state.</summary>
        public void Hide()
        {
            if (originals.Count > 0 && world != null)
            {
                // Restore in reverse order of capture so a field captured by two tracks ends up
                // with the value it had before the first write.
                for (int i = originals.Count - 1; i >= 0; i--)
                {
                    FieldSnapshot snapshot = originals[i];
                    try
                    {
                        IComponent? component = world.GetComponent(snapshot.EntityId, snapshot.ComponentType);
                        FieldInfo? field = snapshot.ComponentType.GetField(
                            snapshot.FieldName,
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (component != null && field != null) field.SetValue(component, snapshot.Value);
                    }
                    catch (Exception ex)
                    {
                        Debug.Warning($"Animation preview could not restore {snapshot.ComponentType.Name}.{snapshot.FieldName}: {ex.Message}");
                    }
                }
            }

            originals.Clear();
            captured.Clear();
            sequence = null;
            world = null;
        }

        /// <inheritdoc />
        public void OnFieldWriting(World ownerWorld, uint entityId, IComponent component,
            FieldInfo field, object? previousValue)
        {
            FieldSnapshotKey key = new(ownerWorld, entityId, component.GetType(), field.Name);
            if (!captured.Add(key)) return;
            originals.Add(new FieldSnapshot(ownerWorld, entityId, component.GetType(), field.Name, previousValue));
        }

        private readonly record struct FieldSnapshotKey(World World, uint EntityId, Type ComponentType, string FieldName);

        private readonly record struct FieldSnapshot(World World, uint EntityId, Type ComponentType,
            string FieldName, object? Value);
    }
}
