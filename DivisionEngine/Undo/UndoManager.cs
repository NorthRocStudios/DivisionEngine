//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;
using System.Collections.Generic;
using System.Linq;

namespace DivisionEngine.Editor.Undo
{
    /// <summary>
    /// Handles state management for undo/redo operations.
    /// </summary>
    public static class UndoManager
    {
        private const int MaxUndoCount = 100;
        private static Stack<IUndoCommand> undoStack = new();
        private static readonly Stack<IUndoCommand> redoStack = new();

        public static event Action? UndoStackChanged;

        /// <summary>
        /// Raised when the editor UI has to be rebuilt from the world: after an undo or
        /// redo, and after a structural command (add/remove entity or component, handle
        /// transform). A live field edit does <b>not</b> raise this - the property editor
        /// that made the change already shows the new value, and rebuilding its panel
        /// would destroy the slider or text box that is currently capturing the pointer.
        /// Animation sequence commits (a key or clip edit, including auto-key) do not raise
        /// it either: the animation window refreshes itself from its own edit events, and a
        /// global refresh would clear key selection and rebuild every inspector mid-edit.
        /// </summary>
        public static event Action? UndoStateRestored;

        public static bool CanUndo => undoStack.Count > 0;
        public static bool CanRedo => redoStack.Count > 0;
        public static bool IsExecuting { get; private set; } = false;

        /// <summary>
        /// Executes an undo/redo command.
        /// </summary>
        /// <param name="command">Command to execute</param>
        public static void Execute(IUndoCommand command)
        {
            if (IsExecuting)
            {
                // Called from within another command, so just execute without recording
                command.Do();
                return;
            }

            // Collapse rapid successive edits of the same property (slider drags, colour
            // pickers) into one undo entry, keeping the value from before the gesture.
            // Auto-key places its animation commit directly above the field command it was
            // recorded with, so the field command beneath that companion stays mergeable.
            if (command is ModifyFieldCommand modify &&
                TryGetFieldMergeTarget(out ModifyFieldCommand? previous) && previous != null &&
                ReferenceEquals(previous.TargetWorld, modify.TargetWorld) &&
                previous.MergeWith(modify))
            {
                redoStack.Clear();
                UndoStackChanged?.Invoke();
                return;
            }

            // Auto-key can commit several ticks of the same gesture. Keep one animation entry
            // for the gesture by folding each follow-up snapshot into the previous one.
            if (command is AnimationSequenceCommand autoKey && autoKey.IsAutoKeyCommit &&
                undoStack.Count > 0 &&
                undoStack.Peek() is AnimationSequenceCommand previousAutoKey &&
                previousAutoKey.MergeWith(autoKey))
            {
                redoStack.Clear();
                UndoStackChanged?.Invoke();
                return;
            }

            IsExecuting = true;
            try
            {
                command.Do();
                undoStack.Push(command);
                redoStack.Clear();
                if (undoStack.Count > MaxUndoCount)
                {
                    // Keep the newest MaxUndoCount commands with the most recent on top.
                    // A Stack enumerates newest->oldest, so it has to be reversed before it
                    // is pushed back in (pushing in reverse leaves the oldest on top).
                    List<IUndoCommand> kept = [.. undoStack.Take(MaxUndoCount)];
                    kept.Reverse();
                    undoStack = new Stack<IUndoCommand>(kept);
                }
                UndoStackChanged?.Invoke();
                // A field edit is already reflected by its own editor, and an animation edit by
                // the animation window; only structural scene commands need the global refresh
                // that rebuilds the properties panels.
                if (command is not ModifyFieldCommand && command is not AnimationSequenceCommand)
                    UndoStateRestored?.Invoke();
            }
            finally
            {
                IsExecuting = false;
            }
        }

        /// <summary>
        /// Finds the field command a live field edit should merge into. Usually that is the
        /// stack top; when auto-key has committed keys above it, the auto-key entry is only a
        /// companion, so look one entry deeper to the field command that keyed it.
        /// </summary>
        private static bool TryGetFieldMergeTarget(out ModifyFieldCommand? target)
        {
            target = null;
            if (undoStack.Count == 0) return false;

            IUndoCommand top = undoStack.Peek();
            if (top is ModifyFieldCommand field)
            {
                target = field;
                return true;
            }

            if (top is AnimationSequenceCommand { IsAutoKeyCommit: true } && undoStack.Count > 1 &&
                undoStack.ElementAt(1) is ModifyFieldCommand belowField)
            {
                target = belowField;
                return true;
            }

            return false;
        }

        public static void Undo()
        {
            if (!CanUndo) return;
            IsExecuting = true;
            try
            {
                IUndoCommand command = undoStack.Pop();
                command.Undo();
                redoStack.Push(command);
                UndoStackChanged?.Invoke();
                UndoStateRestored?.Invoke();
            }
            finally
            {
                IsExecuting = false;
            }
        }

        public static void Redo()
        {
            if (!CanRedo) return;
            IsExecuting = true;
            try
            {
                IUndoCommand command = redoStack.Pop();
                command.Do();
                undoStack.Push(command);
                UndoStackChanged?.Invoke();
                UndoStateRestored?.Invoke();
            }
            finally
            {
                IsExecuting = false;
            }
        }

        public static void Clear()
        {
            undoStack.Clear();
            redoStack.Clear();
            UndoStackChanged?.Invoke();
        }

        /// <summary>
        /// Drops history entries that target a world that is no longer loaded, so undo
        /// cannot act on a stale world instance after a close or script reload.
        /// </summary>
        public static void DiscardWorld(World world)
        {
            // A Stack enumerates newest->oldest. Reverse the kept entries before pushing
            // them into a new stack so the newest command stays on top.
            List<IUndoCommand> keptUndo =
                [.. undoStack.Where(command => !ReferenceEquals(command.TargetWorld, world))];
            keptUndo.Reverse();
            undoStack = new Stack<IUndoCommand>(keptUndo);

            List<IUndoCommand> keptRedo =
                [.. redoStack.Where(command => !ReferenceEquals(command.TargetWorld, world))];
            redoStack.Clear();
            keptRedo.Reverse();
            foreach (IUndoCommand command in keptRedo) redoStack.Push(command);

            UndoStackChanged?.Invoke();
        }
    }
}
