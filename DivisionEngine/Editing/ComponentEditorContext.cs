//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Controls;
using DivisionEngine.Editor.Undo;
using Material.Icons;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace DivisionEngine.Editor.Editing
{
    /// <summary>
    /// Services exposed to a custom component editor: the selected component,
    /// standard field editors, card chrome, undo-aware field writes and component
    /// add/remove helpers.
    /// </summary>
    public sealed class ComponentEditorContext
    {
        private readonly PropertiesWindow owner;
        private readonly World? owningWorld;

        internal ComponentEditorContext(
            PropertiesWindow owner,
            IComponent component,
            uint entityId,
            World? world = null)
        {
            this.owner = owner;
            owningWorld = world;
            Component = component;
            EntityId = entityId;
        }

        /// <summary>The component instance this card is editing.</summary>
        public IComponent Component { get; }

        /// <summary>The runtime component type.</summary>
        public Type ComponentType => Component.GetType();

        /// <summary>The entity that owns the component.</summary>
        public uint EntityId { get; }

        /// <summary>
        /// The world that owns the edited entity. Entity IDs are world-local, so custom
        /// editors must address this world explicitly instead of the active one.
        /// </summary>
        public World? World => owningWorld;

        /// <summary>
        /// The fields the default inspector would show for this component, in
        /// declaration order and with <c>[HideInEditor]</c> respected.
        /// </summary>
        public IReadOnlyList<FieldInfo> GetEditableFields() => GetEditableFields(ComponentType);

        /// <summary>
        /// The fields the default inspector would show for a component type.
        /// </summary>
        public static IReadOnlyList<FieldInfo> GetEditableFields(Type componentType)
            => PropertiesWindow.GetEditableFieldsForCustomEditor(componentType);

        /// <summary>
        /// Builds the standard editor for one field on this card's component.
        /// </summary>
        public Control? BuildFieldEditor(FieldInfo field) => BuildFieldEditor(field, Component);

        /// <summary>
        /// Builds the standard editor for one field on a specific component instance,
        /// which is how a custom editor embeds the fields of helper components.
        /// </summary>
        public Control? BuildFieldEditor(FieldInfo field, IComponent component)
            => owner.BuildFieldEditorForCustomEditor(field, component, EntityId, owningWorld);

        /// <summary>
        /// Builds a field list that honours <c>[Foldout]</c>/<c>[EndFoldout]</c> groups.
        /// Use this instead of adding every field editor directly when the component has
        /// grouped fields.
        /// </summary>
        public Control BuildFieldGroups(IReadOnlyList<FieldInfo> fields)
            => owner.BuildFieldGroupsForCustomEditor(fields, Component, EntityId, owningWorld);

        /// <summary>
        /// Builds a collapsible card using the same chrome and saved expand/collapse
        /// state as the default component cards. Use a stable key per card.
        /// </summary>
        public Control BuildCard(
            string title,
            MaterialIconKind icon,
            Control content,
            Action? onRemove = null,
            string? cardKey = null)
            => owner.BuildCardForCustomEditor(title, icon, content, onRemove, cardKey);

        /// <summary>
        /// Writes a field on a component through the undo-aware editor path and
        /// records the change. Does not rebuild the inspector; call
        /// <see cref="RefreshEntity"/> if the layout must change.
        /// </summary>
        public void SetFieldValue(IComponent component, FieldInfo field, object? value)
            => PropertiesWindow.ApplyFieldEditForCustomEditor(owningWorld, EntityId, component, field, value);

        /// <summary>
        /// Adds a component to the selected entity through the undo stack and rebuilds
        /// the entity inspector.
        /// </summary>
        public void AddComponent(IComponent component)
        {
            ArgumentNullException.ThrowIfNull(component);

            UndoManager.Execute(new AddComponentCommand(EntityId, component, owningWorld));
            RefreshEntity();
        }

        /// <summary>
        /// Removes a component from the selected entity through the undo stack and
        /// rebuilds the entity inspector.
        /// </summary>
        public void RemoveComponent(IComponent component)
        {
            ArgumentNullException.ThrowIfNull(component);

            UndoManager.Execute(new RemoveComponentCommand(EntityId, component.GetType(), component, owningWorld));
            RefreshEntity();
        }

        /// <summary>Rebuilds the entire properties panel for the selected entity.</summary>
        public void RefreshEntity() => owner.ReloadEntity(owningWorld, EntityId);
    }
}
