//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Animations;
using DivisionEngine.Editor.Undo;
using DivisionEngine.Serialization;
using System;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Groups one timeline gesture (a clip drag, a key edit, a menu action) into a single
    /// undo entry by snapshotting the sequence on <see cref="Begin"/> and comparing it on
    /// <see cref="Commit"/>.
    /// </summary>
    /// <remarks>
    /// The undo manager has no transaction API: every <c>Execute</c> call is its own stack
    /// entry, and only consecutive field edits of the same property merge. A whole-sequence
    /// before/after snapshot is the simplest correct grouping for timeline gestures, and it
    /// also covers structural changes (clips added, tracks deleted) that field commands cannot
    /// express. Sequences are small enough that the JSON comparison only runs on commit.
    /// </remarks>
    /// <remarks>Creates a session for one sequence.</remarks>
    /// <param name="sequence">Sequence the window is editing.</param>
    public sealed class AnimationEditSession(AnimationSequence sequence)
    {
        private readonly AnimationSequence sequence = sequence;
        private AnimationSequence? before;

        /// <summary>The sequence this session snapshots.</summary>
        public AnimationSequence Sequence => sequence;

        /// <summary>True while a gesture is capturing changes.</summary>
        public bool IsEditing => before != null;

        /// <summary>Starts capturing changes. Calling it twice keeps the first snapshot.</summary>
        public void Begin()
        {
            before ??= sequence.Clone();
        }

        /// <summary>Cancels a capture without touching the undo stack.</summary>
        public void Cancel() => before = null;

        /// <summary>
        /// Ends a capture and pushes one undo entry when the sequence actually changed.
        /// </summary>
        /// <param name="description">Undo description, e.g. "Move clip".</param>
        /// <param name="autoKeyCommit">
        /// True when auto-key wrote the keys for a scene edit. Such a commit is grouped with
        /// the scene command and does not trigger an editor-wide undo refresh.
        /// </param>
        /// <returns>True when an undo entry was pushed.</returns>
        public bool Commit(string description, bool autoKeyCommit = false)
        {
            if (before == null) return false;

            AnimationSequence snapshot = before;
            before = null;

            AnimationSequence after = sequence.Clone();
            if (string.Equals(Serialize.Default(snapshot), Serialize.Default(after), StringComparison.Ordinal))
                return false;

            UndoManager.Execute(new AnimationSequenceCommand(sequence, snapshot, after, description, autoKeyCommit));
            return true;
        }
    }
}
