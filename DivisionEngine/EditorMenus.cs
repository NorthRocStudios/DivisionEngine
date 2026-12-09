//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Material.Icons;
using Material.Icons.Avalonia;
using System;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Builds the editor's context menus so every panel gets the same surface and the
    /// same icon-bearing entries.
    /// </summary>
    /// <remarks>
    /// The look itself lives in Styles/Base.axaml (ContextMenu.editor-menu); this type
    /// only assembles structure. Before it existed, six panels each repeated the
    /// background/border setters and built their own icon-bearing items.
    /// </remarks>
    internal static class EditorMenus
    {
        /// <summary>
        /// Creates an empty context menu with the shared editor surface.
        /// </summary>
        /// <returns>A context menu ready for items.</returns>
        public static ContextMenu Create() => new() { Classes = { "editor-menu" } };

        /// <summary>
        /// Creates a context menu entry whose icon is part of the header, the layout
        /// <see cref="EditorUI.CreateContextMenuItem"/> has always produced.
        /// </summary>
        /// <remarks>
        /// Kept separate from <see cref="Item"/> on purpose: <see cref="Item"/> uses
        /// <see cref="MenuItem.Icon"/>, which places the icon in the template's icon
        /// column, while this one puts icon and label in a header panel with an 8px gap.
        /// The two look different, and the panels that already used the header layout
        /// must not shift by four pixels when they adopt the shared menu surface.
        /// </remarks>
        /// <param name="header">Entry text.</param>
        /// <param name="icon">Icon shown before the text.</param>
        /// <param name="onClick">Action invoked when the entry is clicked.</param>
        /// <param name="foreground">Optional text/icon override.</param>
        /// <param name="iconSize">Icon edge length in pixels.</param>
        /// <returns>The configured menu item.</returns>
        public static MenuItem HeaderItem(
            string header,
            MaterialIconKind icon,
            Action onClick,
            IBrush? foreground = null,
            double iconSize = 16)
        {
            IBrush brush = foreground ?? Brushes.White;
            MenuItem item = new()
            {
                Header = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children =
                    {
                        new MaterialIcon
                        {
                            Kind = icon,
                            Width = iconSize,
                            Height = iconSize,
                            Foreground = brush,
                        },
                        new TextBlock { Text = header, Foreground = brush },
                    },
                },
                Foreground = brush,
            };
            item.Click += (_, _) => onClick();
            return item;
        }

        /// <summary>
        /// Creates a context menu entry with an icon.
        /// <param name="header">Entry text.</param>
        /// <param name="icon">Icon shown before the text.</param>
        /// <param name="onClick">Action invoked when the entry is clicked.</param>
        /// <param name="foreground">Optional text/icon override (destructive entries).</param>
        /// <param name="iconSize">Icon edge length in pixels.</param>
        /// <returns>The configured menu item.</returns>
        public static MenuItem Item(
            string header,
            MaterialIconKind icon,
            Action onClick,
            IBrush? foreground = null,
            double iconSize = 16)
        {
            MenuItem item = new()
            {
                Header = header,
                Icon = new MaterialIcon { Kind = icon, Width = iconSize, Height = iconSize },
            };
            if (foreground is not null) item.Foreground = foreground;
            item.Click += (_, _) => onClick();
            return item;
        }
    }
}

