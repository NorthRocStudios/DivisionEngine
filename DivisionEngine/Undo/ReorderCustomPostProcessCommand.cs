//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components.SDFs.Effects;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace DivisionEngine.Editor.Undo
{
    /// <summary>
    /// Rewrites the <c>sortOrder</c> of every custom post-process effect on an entity as
    /// one undoable step. Used by the PostProcessing inspector's up/down controls.
    /// </summary>
    public sealed class ReorderCustomPostProcessCommand : IUndoCommand
    {
        private static readonly FieldInfo SortOrderField =
            typeof(CustomPostProcessComponent).GetField(nameof(CustomPostProcessComponent.sortOrder))!;

        private readonly uint entityId;
        private readonly (Type ComponentType, int OldOrder, int NewOrder)[] changes;
        private readonly World? targetWorld;

        /// <summary>
        /// Creates a reorder command.
        /// </summary>
        /// <param name="entityId">The entity that owns the effects.</param>
        /// <param name="changes">One entry per effect whose sort order changes.</param>
        public ReorderCustomPostProcessCommand(
            uint entityId,
            IReadOnlyList<(Type ComponentType, int OldOrder, int NewOrder)> changes,
            World? world = null)
        {
            this.entityId = entityId;
            this.changes = [.. changes];
            targetWorld = world ?? WorldManager.CurrentWorld;
        }

        /// <inheritdoc/>
        public string Description => $"Reorder custom post-process effects on entity {entityId}";

        /// <inheritdoc/>
        public World? TargetWorld => targetWorld;

        /// <inheritdoc/>
        public void Do() => Apply(newOrder: true);

        /// <inheritdoc/>
        public void Undo() => Apply(newOrder: false);

        private void Apply(bool newOrder)
        {
            World? world = targetWorld;
            if (world is null || !world.EntityExists(entityId)) return;

            foreach ((Type componentType, int oldOrder, int newOrderValue) in changes)
            {
                if (world.GetComponent(entityId, componentType) is not CustomPostProcessComponent effect)
                    continue;

                SortOrderField.SetValue(effect, newOrder ? newOrderValue : oldOrder);
            }
        }
    }
}
