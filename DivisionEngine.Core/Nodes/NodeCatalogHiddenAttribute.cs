//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Nodes
{
    /// <summary>
    /// Keeps a registered node type loadable and serializable while hiding it from the
    /// add-node catalog and context menus. Used for superseded node types after an editor
    /// level merge; existing graphs and imported documents still resolve their type.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class NodeCatalogHiddenAttribute : Attribute
    {
    }
}
