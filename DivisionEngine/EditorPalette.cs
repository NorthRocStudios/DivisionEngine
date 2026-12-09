//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using System;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Resolves the editor design tokens declared in Styles/Theme.axaml for UI that is
    /// built in code rather than XAML.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The stylesheet is the single source of truth for editor colours, but a fair
    /// amount of the editor builds its controls imperatively. <see cref="Brush(string,string)"/>
    /// lets that code ask for the same token a style would use, so changing the token
    /// recolours XAML and code-built UI together instead of leaving a second copy of
    /// the palette behind.
    /// </para>
    /// <para>
    /// Every lookup takes the literal value it replaced as a fallback. That keeps the
    /// look identical before Avalonia's application object exists (for example in a
    /// headless command), and means a missing token is a colour that did not move
    /// rather than a crash or an invisible control.
    /// </para>
    /// </remarks>
    internal static class EditorPalette
    {
        /// <summary>
        /// Resolves a brush token, falling back to a literal hex colour.
        /// </summary>
        /// <param name="key">Token key declared in Styles/Theme.axaml.</param>
        /// <param name="fallbackHex">Hex colour used when the token cannot be resolved.</param>
        /// <returns>The token brush, or a brush built from <paramref name="fallbackHex"/>.</returns>
        public static IBrush Brush(string key, string fallbackHex)
        {
            if (TryFind(key, out object? value) && value is IBrush brush) return brush;
            return EditorColor.FromHex(fallbackHex);
        }

        /// <summary>
        /// Resolves a numeric token (font size, radius), falling back to a literal value.
        /// </summary>
        /// <param name="key">Token key declared in Styles/Theme.axaml.</param>
        /// <param name="fallback">Value used when the token cannot be resolved.</param>
        /// <returns>The token value, or <paramref name="fallback"/>.</returns>
        public static double Metric(string key, double fallback)
        {
            if (TryFind(key, out object? value) && value is double number) return number;
            return fallback;
        }

        private static bool TryFind(string key, out object? value)
        {
            value = null;
            if (Application.Current is not { } app) return false;

            ThemeVariant variant = app.ActualThemeVariant;
            return app.TryGetResource(key, variant, out value);
        }
    }
}

