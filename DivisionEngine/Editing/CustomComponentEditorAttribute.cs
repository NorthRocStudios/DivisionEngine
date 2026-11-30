//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;

namespace DivisionEngine.Editor.Editing
{
    /// <summary>
    /// Marks an editor-side class as the custom inspector for a component type.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The class must implement <see cref="IComponentEditor"/> and have a public
    /// parameterless constructor. It is discovered from engine assemblies and from
    /// the current project's compiled editor scripts, so a custom editor can itself
    /// be a script asset that hot reloads with the project.
    /// </para>
    /// <para>
    /// A custom editor replaces the default reflection field list for that component.
    /// It can build whatever Avalonia controls it needs; the
    /// <see cref="ComponentEditorContext"/> exposes the standard field editor, card
    /// chrome, undo-aware field writes, and component add/remove helpers so custom
    /// editors do not have to reimplement the inspector.
    /// </para>
    /// </remarks>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
    public sealed class CustomComponentEditorAttribute : Attribute
    {
        /// <summary>
        /// Creates the attribute for a component type.
        /// </summary>
        /// <param name="componentType">The component this editor draws.</param>
        /// <exception cref="ArgumentNullException">When <paramref name="componentType"/> is null.</exception>
        public CustomComponentEditorAttribute(Type componentType)
        {
            ComponentType = componentType ?? throw new ArgumentNullException(nameof(componentType));
        }

        /// <summary>The component type this editor draws.</summary>
        public Type ComponentType { get; }
    }
}
