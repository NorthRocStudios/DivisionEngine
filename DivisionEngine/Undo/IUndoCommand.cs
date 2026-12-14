//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Editor.Undo
{
    /// <summary>
    /// Represents an undo/redo operation.
    /// </summary>
    public interface IUndoCommand
    {
        /// <summary>
        /// World this command edits. Null for commands that are not entity/world scoped.
        /// Undo uses it instead of assuming the current world, because several worlds can
        /// be loaded and the selection may point into any of them.
        /// </summary>
        World? TargetWorld => null;

        string Description { get; } // description of operation
        void Do(); // execute or redo
        void Undo(); // reverse
    }
}
