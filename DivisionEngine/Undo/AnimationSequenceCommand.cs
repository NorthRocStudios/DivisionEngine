//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Animations;

namespace DivisionEngine.Editor.Undo
{
    /// <summary>
    /// Undo/redo for a timeline edit, stored as a before/after snapshot of the sequence.
    /// </summary>
    /// <remarks>
    /// Animation sequences are project data rather than world state, so the command has no
    /// <see cref="IUndoCommand.TargetWorld"/> and is never discarded by
    /// <see cref="UndoManager.DiscardWorld"/>. Snapshots are copied back into the same live
    /// sequence instance, which keeps the animation window's selected sequence valid across
    /// undo. The playhead is deliberately not part of the snapshot: undoing a key edit should
    /// not teleport the artist's cursor.
    /// </remarks>
    /// <remarks>Creates a sequence snapshot command.</remarks>
    /// <param name="sequence">Live sequence to restore content into.</param>
    /// <param name="before">Snapshot from before the edit.</param>
    /// <param name="after">Snapshot from after the edit.</param>
    /// <param name="description">Text shown by the undo system.</param>
    public sealed class AnimationSequenceCommand(AnimationSequence sequence, AnimationSequence before,
        AnimationSequence after, string description) : IUndoCommand
    {
        private readonly AnimationSequence sequence = sequence;
        private readonly AnimationSequence before = before;
        private readonly AnimationSequence after = after;
        private bool firstExecution = true;

        /// <summary>Animation edits are project state, not tied to one world.</summary>
        public World? TargetWorld => null;

        /// <inheritdoc />
        public string Description { get; } = description;

        /// <summary>
        /// Re-applies the post-edit snapshot. The first call is a no-op: the live sequence
        /// already holds exactly that content, and copying it back would replace every track
        /// and clip instance, invalidating the window's selected clip and its key rows on
        /// every committed edit. Redo does perform the copy.
        /// </summary>
        /// <inheritdoc />
        public void Do()
        {
            if (firstExecution)
            {
                firstExecution = false;
                return;
            }
            sequence.CopyFrom(after);
        }

        /// <inheritdoc />
        public void Undo() => sequence.CopyFrom(before);

        /// <summary>Snapshot the command was built from, used by tests.</summary>
        internal AnimationSequence Before => before;

        /// <summary>Snapshot the command restores, used by tests.</summary>
        internal AnimationSequence After => after;
    }
}
