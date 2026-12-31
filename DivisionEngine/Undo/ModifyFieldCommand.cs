//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;
using System.Collections.Generic;
using System.Reflection;
using DivisionEngine.Rendering.Atmosphere;

namespace DivisionEngine.Editor.Undo
{
    /// <summary>
    /// Records a change to a single component field, so property-panel edits take part in
    /// undo/redo instead of leaving Ctrl+Z to reverse an older structural action.
    /// </summary>
    public class ModifyFieldCommand : IUndoCommand
    {
        private readonly uint entityId;
        private readonly Type componentType;
        private readonly string fieldName;
        private readonly object? oldValue;
        private object? newValue;
        private readonly World? targetWorld;
        // Optional companion field edits applied and undone with the main field (the cloud
        // kind auto-apply pushes all of them as one undo command).
        private readonly CloudFieldEdit[]? companions;

        public ModifyFieldCommand(uint entityId, Type componentType, string fieldName,
            object? oldValue, object? newValue, World? world = null,
            IReadOnlyList<CloudFieldEdit>? companions = null)
        {
            this.entityId = entityId;
            this.componentType = componentType;
            this.fieldName = fieldName;
            this.oldValue = oldValue;
            this.newValue = newValue;
            targetWorld = world ?? WorldManager.CurrentWorld;
            if (companions != null && companions.Count > 0)
            {
                CloudFieldEdit[] copy = [.. companions];
                this.companions = copy;
            }
        }

        public string Description => $"Modify field {fieldName}_{entityId}";

        public World? TargetWorld => targetWorld;

        public void Do()
        {
            SetField(newValue);
            SetCompanions(useNewValue: true);
        }

        public void Undo()
        {
            SetField(oldValue);
            SetCompanions(useNewValue: false);
        }

        /// <summary>
        /// Folds a follow-up edit of the same field into this command. Sliders and colour
        /// pickers fire continuously, so without this one drag would fill the undo history
        /// with hundreds of one-tick steps.
        /// </summary>
        internal bool MergeWith(ModifyFieldCommand next)
        {
            // A command with companion fields must stay a complete snapshot: merging a later
            // edit would keep the first command's companions and lose the intermediate state.
            if (companions != null || next.companions != null) return false;
            // Entity IDs are world-local: an edit to entity 1 in world B must never fold into
            // an edit to entity 1 in world A, or undo would restore B's value in A and lose
            // B's change entirely. Only consecutive edits of the same object in the same world
            // are one gesture.
            if (!ReferenceEquals(targetWorld, next.targetWorld)) return false;
            if (next.entityId != entityId) return false;
            if (next.componentType != componentType) return false;
            if (!string.Equals(next.fieldName, fieldName, StringComparison.Ordinal)) return false;
            if (Equals(newValue, next.newValue)) return false;

            newValue = next.newValue;
            return true;
        }

        private void SetField(object? value)
        {
            World? w = targetWorld;
            if (w == null || !w.EntityExists(entityId)) return;
            IComponent? comp = w.GetComponent(entityId, componentType);
            if (comp == null) return;
            FieldInfo? field = componentType.GetField(fieldName, BindingFlags.Public | BindingFlags.Instance);
            field?.SetValue(comp, value);
        }

        private void SetCompanions(bool useNewValue)
        {
            if (companions == null) return;
            World? w = targetWorld;
            if (w == null || !w.EntityExists(entityId)) return;
            IComponent? comp = w.GetComponent(entityId, componentType);
            if (comp == null) return;
            foreach (CloudFieldEdit edit in companions)
            {
                FieldInfo? field = componentType.GetField(edit.name, BindingFlags.Public | BindingFlags.Instance);
                field?.SetValue(comp, useNewValue ? edit.newValue : edit.oldValue);
            }
        }
    }
}
