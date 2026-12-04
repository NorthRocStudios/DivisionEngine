//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using DivisionEngine.MathUtilities;
using Material.Icons;
using Material.Icons.Avalonia;
using System;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Compact Properties-window curve field. It shows a small curve thumbnail in the
    /// inspector row and opens the full <see cref="CurveFieldControl"/> in a popup, the
    /// same way the colour-picker fields open a larger editor for their value.
    /// </summary>
    public sealed class CurveFieldPreview : Button
    {
        private static readonly IBrush FieldBackground = EditorColor.FromRGB(32, 32, 32);
        private static readonly IBrush FieldBackgroundHover = EditorColor.FromRGB(42, 42, 42);
        private static readonly IBrush FieldBorder = EditorColor.FromRGB(58, 58, 58);
        private static readonly IBrush FieldBorderHover = EditorColor.FromRGB(82, 82, 82);
        private static readonly IBrush ChevronBrush = EditorColor.FromRGB(160, 160, 160);

        private readonly CurvePreview preview;
        private readonly CurveFieldControl editor;
        private readonly Flyout flyout;
        private Curve curve;

        /// <summary>Creates the compact field for an initial curve.</summary>
        /// <param name="curve">Initial curve. The field keeps its own working copy.</param>
        public CurveFieldPreview(Curve? curve)
        {
            this.curve = curve?.Clone() ?? new Curve();

            Background = FieldBackground;
            BorderBrush = FieldBorder;
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(3);
            Padding = new Thickness(3, 1);
            Height = 24;
            HorizontalAlignment = HorizontalAlignment.Stretch;
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            VerticalContentAlignment = VerticalAlignment.Center;
            Cursor = new Cursor(StandardCursorType.Hand);
            Focusable = true;

            preview = new CurvePreview { Curve = this.curve };
            MaterialIcon chevron = new()
            {
                Kind = MaterialIconKind.ChevronDown,
                Width = 10,
                Height = 10,
                Margin = new Thickness(3, 0, 1, 0),
                Foreground = ChevronBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid content = new()
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition(new GridLength(1, GridUnitType.Star)),
                    new ColumnDefinition(GridLength.Auto),
                },
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(preview, 0);
            Grid.SetColumn(chevron, 1);
            content.Children.Add(preview);
            content.Children.Add(chevron);
            Content = content;

            PointerEntered += (_, _) =>
            {
                Background = FieldBackgroundHover;
                BorderBrush = FieldBorderHover;
            };
            PointerExited += (_, _) =>
            {
                Background = FieldBackground;
                BorderBrush = FieldBorder;
            };

            // The cursor picks up the larger editor, exactly like a colour swatch opening
            // the colour picker. Edits are committed live, so closing the popup never asks
            // the user to apply anything.
            editor = new CurveFieldControl(this.curve, canvasHeight: 260, showCloseButton: true)
            {
                Width = 440,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            editor.CurveChanged += OnEditorCurveChanged;

            // The bare presenter theme removes the FlyoutPresenter background, padding and
            // scroll viewer, so the editor card fills the popup exactly.
            flyout = new Flyout
            {
                Placement = PlacementMode.BottomEdgeAlignedRight,
                ShowMode = FlyoutShowMode.Standard,
                FlyoutPresenterTheme = CurveFlyoutTheme.PresenterTheme,
                Content = editor,
            };
            editor.CloseRequested += (_, _) => flyout.Hide();
            DetachedFromVisualTree += (_, _) => flyout.Hide();

            Click += (_, _) =>
            {
                if (flyout.IsOpen)
                {
                    flyout.Hide();
                    return;
                }

                editor.SetCurve(this.curve, frame: true);
                flyout.ShowAt(this);
            };

            UpdateToolTip();
        }

        /// <summary>Raised after the popup editor changes the curve. Carries a snapshot.</summary>
        public event EventHandler<CurveChangedEventArgs>? CurveChanged;

        /// <summary>The field's working copy of the curve.</summary>
        public Curve Curve => curve;

        /// <summary>Replaces the displayed curve, for example after a reset or undo rebuild.</summary>
        /// <param name="value">Curve to display.</param>
        public void SetCurve(Curve? value)
        {
            curve = value?.Clone() ?? new Curve();
            preview.Curve = curve;
            editor.SetCurve(curve, frame: true);
            UpdateToolTip();
        }

        private void OnEditorCurveChanged(object? sender, CurveChangedEventArgs e)
        {
            curve = e.Curve.Clone();
            preview.Curve = curve;
            UpdateToolTip();
            CurveChanged?.Invoke(this, new CurveChangedEventArgs(curve.Clone()));
        }

        private void UpdateToolTip()
        {
            int count = curve.Length;
            string keys = count switch
            {
                0 => "no keys",
                1 => "1 key",
                _ => $"{count} keys",
            };
            ToolTip.SetTip(this, $"Edit curve ({keys})");
        }
    }
}
