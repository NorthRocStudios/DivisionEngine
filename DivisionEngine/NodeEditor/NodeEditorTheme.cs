//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Media;
using DivisionEngine.Nodes;
using System;
using System.Collections.Concurrent;

namespace DivisionEngine.Editor.ViewModels
{
    /// <summary>
    /// Colours, brushes and layout constants shared by the node editor view models and
    /// the graph canvas. Keeping them in one place makes custom node views trivial to
    /// theme consistently.
    /// </summary>
    /// <remarks>
    /// The colours themselves are tokens declared in Styles/Theme.axaml and resolved
    /// through <see cref="EditorPalette"/>; the values here are only fallbacks for the
    /// case where no Avalonia application is available. Retheming the graph therefore
    /// means editing the "Div.Node.*" tokens, not this file.
    /// </remarks>
    public static class NodeEditorTheme
    {
        /// <summary>Default width of a node, in graph units.</summary>
        public const double NodeWidth = 280;

        /// <summary>Height of a node header, in graph units.</summary>
        public const double HeaderHeight = 30;

        /// <summary>Height of one port row, in graph units.</summary>
        public const double PortRowHeight = 24;

        /// <summary>Height of one inspector-style property row inside a node, in graph units.</summary>
        public const double PropertyRowHeight = 24;

        /// <summary>Padding below the last content row.</summary>
        public const double ContentBottomPadding = 6;

        /// <summary>Minimum zoom factor. Single-digit zoom keeps very large graphs navigable.</summary>
        public const double MinZoom = 0.05;

        /// <summary>Maximum zoom factor.</summary>
        public const double MaxZoom = 2.5;

        /// <summary>Graph background. Deliberately darker than the node and panel surfaces.</summary>
        public static IBrush CanvasBackground { get; } = EditorPalette.Brush("Div.Node.Canvas", "#141414");

        /// <summary>Minor grid line colour: barely above the background.</summary>
        public static IBrush GridDot { get; } = EditorPalette.Brush("Div.Node.Grid", "#191919");

        /// <summary>Major grid line colour: still close to the background.</summary>
        public static IBrush GridDotMajor { get; } = EditorPalette.Brush("Div.Node.GridMajor", "#202020");

        /// <summary>Node body surface, one step lighter than the canvas and side panel.</summary>
        public static IBrush NodeBody { get; } = EditorPalette.Brush("Div.Node.Body", "#2E2E2E");

        /// <summary>Idle node outline. Deliberately near-invisible so cards read as one surface.</summary>
        public static IBrush NodeBorder { get; } = EditorPalette.Brush("Div.Node.Border", "#1B1B1B");

        /// <summary>Selected node outline.</summary>
        public static IBrush NodeBorderSelected { get; } = EditorPalette.Brush("Div.Node.BorderSelected", "#5B7FA6");

        /// <summary>Node drop shadow.</summary>
        public static IBrush NodeShadow { get; } = EditorPalette.Brush("Div.Node.Shadow", "#37000000");

        /// <summary>Primary text.</summary>
        public static IBrush TextPrimary { get; } = EditorPalette.Brush("Div.Node.TextPrimary", "#E2E2E2");

        /// <summary>Secondary text.</summary>
        public static IBrush TextSecondary { get; } = EditorPalette.Brush("Div.Node.TextSecondary", "#A8A8A8");

        /// <summary>Dimmed text.</summary>
        public static IBrush TextDim { get; } = EditorPalette.Brush("Div.Node.TextDim", "#777777");

        /// <summary>Value field fill. No outline: cards are surfaces, not boxes.</summary>
        public static IBrush FieldBackground { get; } = EditorPalette.Brush("Div.Node.Field", "#232323");

        /// <summary>Value field outline used only where a boundary is functionally needed.</summary>
        public static IBrush FieldBorder { get; } = EditorPalette.Brush("Div.Node.FieldBorder", "#2E2E2E");

        /// <summary>Accent used for marquee selection and highlights.</summary>
        public static IBrush Selection { get; } = EditorPalette.Brush("Div.Node.Selection", "#3F6E9E");

        /// <summary>Accepted-connection glow colour.</summary>
        public static IBrush ConnectionValid { get; } = EditorPalette.Brush("Div.Node.ConnectionValid", "#7FA870");

        /// <summary>Default connection colour.</summary>
        public static IBrush Connection { get; } = EditorPalette.Brush("Div.Node.Connection", "#8A8A8A");

        /// <summary>Pending / invalid connection colour.</summary>
        public static IBrush ConnectionInvalid { get; } = EditorPalette.Brush("Div.Node.ConnectionInvalid", "#C06060");

        /// <summary>Toolbar background.</summary>
        public static IBrush ToolbarBackground { get; } = EditorPalette.Brush("Div.Node.Toolbar", "#3A3A3A");

        /// <summary>Toolbar border.</summary>
        public static IBrush ToolbarBorder { get; } = EditorPalette.Brush("Div.Node.ToolbarBorder", "#222222");

        /// <summary>Default typeface used by custom node previews.</summary>
        public static Typeface Typeface { get; } = new(FontFamily.Default);

        /// <summary>Pen used to draw node borders.</summary>
        public static IPen NodeBorderPen { get; } = new Pen(NodeBorder, 1);

        private static readonly ConcurrentDictionary<NodeValueKind, IBrush> PortBrushes = new();
        private static readonly ConcurrentDictionary<string, IBrush> CategoryBrushes = new(StringComparer.OrdinalIgnoreCase);
        private static readonly IBrush FallbackPortBrush = Brush("#999999");
        private static readonly IBrush FallbackCategoryBrush = Brush("#7A7A7A");

        /// <summary>
        /// Returns the semantic colour for a port kind.
        /// </summary>
        /// <param name="kind">Port value kind.</param>
        public static IBrush GetPortBrush(NodeValueKind kind)
            => PortBrushes.GetOrAdd(kind, static k => k switch
            {
                NodeValueKind.Float => Brush("#A8C46A"),
                NodeValueKind.Numeric => Brush("#B7BA78"),
                NodeValueKind.Int => Brush("#7FB7A9"),
                NodeValueKind.Bool => Brush("#C06060"),
                NodeValueKind.String => Brush("#B08BC0"),
                NodeValueKind.Vector2 => Brush("#7FA6B0"),
                NodeValueKind.Vector3 => Brush("#7F9EC0"),
                NodeValueKind.Vector4 => Brush("#B08BC0"),
                NodeValueKind.Color => Brush("#C7AE7A"),
                NodeValueKind.Sdf => Brush("#C08A55"),
                NodeValueKind.Audio => Brush("#B57A8C"),
                NodeValueKind.Material => Brush("#C06060"),
                NodeValueKind.Texture => Brush("#7FA6B0"),
                NodeValueKind.Object => Brush("#999999"),
                _ => FallbackPortBrush,
            });

        /// <summary>
        /// Returns the accent colour for a node category.
        /// </summary>
        /// <param name="category">Top level menu category.</param>
        public static IBrush GetCategoryBrush(string? category)
            => CategoryBrushes.GetOrAdd(category ?? string.Empty, static value => value.ToLowerInvariant() switch
            {
                "input" => Brush("#6FA89A"),
                "math" => Brush("#6F8FB0"),
                "sdf" => Brush("#C08A55"),
                "geometry" => Brush("#7C9CC4"),
                "output" => Brush("#9A7FB5"),
                "audio" => Brush("#B57A8C"),
                "values" => Brush("#6FA89A"),
                "texture" => Brush("#7FA6B0"),
                "material" => Brush("#C7AE7A"),
                _ => FallbackCategoryBrush,
            });

        /// <summary>
        /// Creates a solid brush from a hex colour string.
        /// </summary>
        /// <param name="hex">RGB or ARGB hex string, with or without a leading '#'.</param>
        public static IBrush Brush(string hex)
        {
            string value = hex.TrimStart('#');
            Color color = value.Length switch
            {
                8 => Color.FromArgb(
                    Convert.ToByte(value[..2], 16), Convert.ToByte(value[2..4], 16),
                    Convert.ToByte(value[4..6], 16), Convert.ToByte(value[6..8], 16)),
                6 => Color.FromRgb(
                    Convert.ToByte(value[..2], 16), Convert.ToByte(value[2..4], 16),
                    Convert.ToByte(value[4..6], 16)),
                _ => Colors.Magenta,
            };
            return new SolidColorBrush(color);
        }
    }
}

