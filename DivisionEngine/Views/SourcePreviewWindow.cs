//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using DivisionEngine.Editor.Editing;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Resizable, syntax-coloured source viewer opened from a script asset's
    /// "Source Preview" header. Unlike the inline preview it shows the entire file.
    /// </summary>
    public sealed class SourcePreviewWindow : Window
    {
        private static readonly IBrush BackgroundBrush =
            new SolidColorBrush(Color.FromRgb(24, 24, 24));

        public SourcePreviewWindow(string source, string fileName, Window? owner)
        {
            Title = string.IsNullOrWhiteSpace(fileName)
                ? "Source Preview"
                : $"{fileName} - Source Preview";

            Width = 980;
            Height = 760;
            MinWidth = 480;
            MinHeight = 320;
            ShowInTaskbar = false;
            WindowStartupLocation = owner != null
                ? WindowStartupLocation.CenterOwner
                : WindowStartupLocation.CenterScreen;
            Background = BackgroundBrush;

            SelectableTextBlock code = new()
            {
                FontFamily = new FontFamily("Consolas, Menlo, monospace"),
                FontSize = 12,
                TextWrapping = TextWrapping.NoWrap,
                Foreground = ScriptSyntaxHighlighter.DefaultBrush,
            };

            foreach (Inline? inline in ScriptSyntaxHighlighter.CreateInlines(source))
                code.Inlines?.Add(inline);

            ScrollViewer scroll = new()
            {
                Content = code,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };

            Content = new Border
            {
                Background = BackgroundBrush,
                Padding = new Thickness(14),
                Child = scroll,
            };

            KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) Close();
            };
        }
    }
}
