//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Controls;

namespace DivisionEngine.Editor.Editing
{
    /// <summary>
    /// Implemented by a class marked with <see cref="CustomComponentEditorAttribute"/>
    /// to draw a component's inspector card.
    /// </summary>
    /// <remarks>
    /// The returned control is placed inside the normal component card (header,
    /// collapse state and remove button are still owned by the properties window).
    /// Use <see cref="ComponentEditorContext.BuildFieldEditor(System.Reflection.FieldInfo)"/>
    /// for the standard field editors and <see cref="ComponentEditorContext.BuildCard"/>
    /// for nested collapsible sections.
    /// </remarks>
    public interface IComponentEditor
    {
        /// <summary>
        /// Builds the content for one component card.
        /// </summary>
        /// <param name="context">The selected entity, component instance and UI helpers.</param>
        /// <returns>The control to place inside the card.</returns>
        Control BuildEditor(ComponentEditorContext context);
    }
}
