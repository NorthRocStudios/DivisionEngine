//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using DivisionEngine.MathUtilities;
using Material.Icons;
using Material.Icons.Avalonia;
using System;
using System.Collections.Generic;
using Math = System.Math;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// The full curve editor shown in the popup launched by <see cref="CurveFieldPreview"/>.
    /// It pairs the interactive <see cref="CurveCanvas"/> with a compact toolbar (add key,
    /// smooth, frame, presets), a selection readout and before/after wrap-mode pickers.
    /// </summary>
    public sealed class CurveFieldControl : Border
    {
        private static readonly IBrush FieldBackground = EditorColor.FromRGB(20, 20, 20);
        private static readonly IBrush FieldBorder = EditorColor.FromRGB(44, 44, 44);
        private static readonly IBrush HeaderText = EditorColor.FromRGB(170, 170, 170);
        private static readonly IBrush FooterText = EditorColor.FromRGB(134, 134, 134);
        private static readonly IBrush DividerBrush = EditorColor.FromRGB(48, 48, 48);
        private static readonly IBrush PresetMenuBackground = EditorColor.FromRGB(26, 26, 26);
        private static readonly IBrush PresetMenuBorder = EditorColor.FromRGB(72, 72, 72);
        private static readonly IBrush PresetHoverBackground = EditorColor.FromRGB(45, 45, 45);
        private static readonly IBrush PresetLinearIcon = EditorColor.FromRGB(110, 200, 230);
        private static readonly IBrush PresetEaseIcon = EditorColor.FromRGB(126, 214, 166);
        private static readonly IBrush PresetConstantIcon = EditorColor.FromRGB(196, 196, 196);
        private static readonly IBrush PresetClearIcon = EditorColor.FromRGB(220, 128, 128);

        private readonly CurveCanvas canvas;
        private readonly TextBlock keyReadout;
        private readonly ComboBox beforeWrap;
        private readonly ComboBox afterWrap;
        private readonly List<WrapChoice> wrapChoices;
        private bool syncingWrapModes;

        /// <summary>Creates a curve field bound to an initial curve.</summary>
        /// <param name="curve">Initial curve. The control keeps its own working copy.</param>
        /// <param name="canvasHeight">Height of the graph. The popup editor uses a taller graph.</param>
        /// <param name="showCloseButton">True to show the popup's close button in the toolbar.</param>
        public CurveFieldControl(Curve? curve, double canvasHeight = 150, bool showCloseButton = false)
        {
            Background = FieldBackground;
            BorderBrush = FieldBorder;
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(4);
            Padding = new Thickness(5, 4, 5, 4);

            keyReadout = new TextBlock
            {
                FontSize = 10,
                Foreground = HeaderText,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 0, 0),
            };

            canvas = new CurveCanvas
            {
                Height = Math.Clamp(canvasHeight, 120, 420),
            };
            Border canvasHost = new()
            {
                Background = FieldBackground,
                BorderBrush = EditorColor.FromRGB(40, 40, 40),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(3),
                ClipToBounds = true,
                Child = canvas,
            };
            canvas.CurveChanged += OnCanvasCurveChanged;
            canvas.SelectionChanged += (_, _) => UpdateReadout();

            wrapChoices = BuildWrapChoices();
            beforeWrap = CreateWrapCombo();
            afterWrap = CreateWrapCombo();
            beforeWrap.SelectionChanged += (_, _) => OnWrapChanged(incoming: true);
            afterWrap.SelectionChanged += (_, _) => OnWrapChanged(incoming: false);

            StackPanel root = new() { Spacing = 3 };
            root.Children.Add(BuildHeader(showCloseButton));
            root.Children.Add(canvasHost);
            root.Children.Add(BuildFooter());
            Child = root;

            SetCurve(curve, frame: true);
        }

        /// <summary>Raised when the toolbar's close button is pressed.</summary>
        public event EventHandler? CloseRequested;

        /// <summary>Raised after the user edits the curve. Carries a snapshot.</summary>
        public event EventHandler<CurveChangedEventArgs>? CurveChanged;

        /// <summary>The control's working copy of the curve.</summary>
        public Curve Curve => canvas.Curve;

        /// <summary>
        /// Replaces the displayed curve. The control clones the value, so the caller's
        /// component field and the editor never share a mutable instance.
        /// </summary>
        /// <param name="curve">Curve to display.</param>
        /// <param name="frame">True to reset the view around the new keys.</param>
        public void SetCurve(Curve? curve, bool frame = false)
        {
            canvas.SetCurve(curve, frame);
            SyncWrapModes();
            UpdateReadout();
        }

        /// <summary>Frames the graph around every key.</summary>
        public void FrameAll() => canvas.FrameAll();

        private DockPanel BuildHeader(bool showCloseButton)
        {
            DockPanel header = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
            DockPanel.SetDock(keyReadout, Dock.Left);
            header.Children.Add(keyReadout);

            StackPanel tools = new()
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                HorizontalAlignment = HorizontalAlignment.Right,
            };

            tools.Children.Add(CreateIconButton(MaterialIconKind.Plus,
                "Add a key at the centre of the view", canvas.AddKeyAtViewCenter));
            tools.Children.Add(CreateIconButton(MaterialIconKind.TaskAuto,
                "Smooth the selected key's tangents", canvas.SmoothSelected));
            tools.Children.Add(CreateIconButton(MaterialIconKind.FitToScreen,
                "Frame all keys", canvas.FrameAll));
            tools.Children.Add(CreateSeparator());
            tools.Children.Add(BuildPresetButton());
            if (showCloseButton)
            {
                tools.Children.Add(CreateIconButton(MaterialIconKind.Close,
                    "Close the curve editor", () => CloseRequested?.Invoke(this, EventArgs.Empty)));
            }

            DockPanel.SetDock(tools, Dock.Right);
            header.Children.Add(tools);
            return header;
        }

        private Grid BuildFooter()
        {
            Grid footer = new()
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(new GridLength(1, GridUnitType.Star)),
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(new GridLength(1, GridUnitType.Star)),
                },
                Margin = new Thickness(1, 1, 1, 0),
            };

            TextBlock beforeLabel = CreateFooterLabel("Before");
            TextBlock afterLabel = CreateFooterLabel("After");
            beforeLabel.Margin = new Thickness(0, 0, 4, 0);
            afterLabel.Margin = new Thickness(8, 0, 4, 0);

            Grid.SetColumn(beforeLabel, 0);
            Grid.SetColumn(beforeWrap, 1);
            Grid.SetColumn(afterLabel, 2);
            Grid.SetColumn(afterWrap, 3);
            footer.Children.Add(beforeLabel);
            footer.Children.Add(beforeWrap);
            footer.Children.Add(afterLabel);
            footer.Children.Add(afterWrap);
            return footer;
        }

        private static TextBlock CreateFooterLabel(string text) => new()
        {
            Text = text,
            FontSize = 9,
            Foreground = FooterText,
            VerticalAlignment = VerticalAlignment.Center,
        };

        private static Border CreateSeparator() => new Border
        {
            Width = 1,
            Height = 14,
            Margin = new Thickness(2, 0, 2, 0),
            Background = DividerBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };

        private static Button CreateIconButton(MaterialIconKind kind, string tooltip, Action onClick)
        {
            Button button = new()
            {
                Classes = { "icon-btn" },
                Width = 22,
                Height = 20,
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Content = new MaterialIcon
                {
                    Kind = kind,
                    Width = 13,
                    Height = 13,
                    Foreground = EditorColor.FromRGB(200, 200, 200),
                },
            };
            ToolTip.SetTip(button, tooltip);
            button.Click += (_, _) => onClick();
            return button;
        }

        private Button BuildPresetButton()
        {
            Button button = CreateIconButton(MaterialIconKind.FormatListBulleted, "Apply a curve preset", () => { });
            Flyout menuFlyout = new()
            {
                Placement = PlacementMode.BottomEdgeAlignedRight,
                ShowMode = FlyoutShowMode.Standard,
                FlyoutPresenterTheme = CurveFlyoutTheme.PresenterTheme,
            };

            StackPanel menu = new() { Spacing = 2, Width = 226 };
            menu.Children.Add(new TextBlock
            {
                Text = "CURVE PRESETS",
                FontSize = 9,
                FontWeight = FontWeight.SemiBold,
                Foreground = EditorColor.FromRGB(132, 132, 132),
                Margin = new Thickness(7, 2, 7, 4),
            });
            menu.Children.Add(CreatePresetButton("Linear", "Ramp from 0 to 1 across the key range",
                MaterialIconKind.ChartLine, PresetLinearIcon,
                () => { ApplyPreset(PresetKind.Linear); menuFlyout.Hide(); }));
            menu.Children.Add(CreatePresetButton("Ease In-Out", "Smooth 0 to 1 ramp with flat ends",
                MaterialIconKind.ChartBellCurveCumulative, PresetEaseIcon,
                () => { ApplyPreset(PresetKind.EaseInOut); menuFlyout.Hide(); }));
            menu.Children.Add(CreatePresetButton("Constant", "Flat line at the first value",
                MaterialIconKind.Minus, PresetConstantIcon,
                () => { ApplyPreset(PresetKind.Constant); menuFlyout.Hide(); }));
            menu.Children.Add(new Border
            {
                Height = 1,
                Background = DividerBrush,
                Margin = new Thickness(5, 3, 5, 3),
            });
            menu.Children.Add(CreatePresetButton("Clear Keys", "Remove every key from the curve",
                MaterialIconKind.Delete, PresetClearIcon,
                () => { ApplyPreset(PresetKind.Clear); menuFlyout.Hide(); }));

            menuFlyout.Content = new Border
            {
                Background = PresetMenuBackground,
                BorderBrush = PresetMenuBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(4),
                Child = menu,
            };

            button.Click += (_, _) =>
            {
                if (menuFlyout.IsOpen) menuFlyout.Hide();
                else menuFlyout.ShowAt(button);
            };
            DetachedFromVisualTree += (_, _) => menuFlyout.Hide();
            return button;
        }

        private static Button CreatePresetButton(string title, string description,
            MaterialIconKind icon, IBrush iconBrush, Action onClick)
        {
            MaterialIcon glyph = new()
            {
                Kind = icon,
                Width = 16,
                Height = 16,
                Foreground = iconBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
            };

            StackPanel text = new() { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 11,
                Foreground = Brushes.White,
            });
            text.Children.Add(new TextBlock
            {
                Text = description,
                FontSize = 9,
                Foreground = EditorColor.FromRGB(140, 140, 140),
            });

            Grid content = new()
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(new GridLength(1, GridUnitType.Star)),
                },
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(glyph, 0);
            Grid.SetColumn(text, 1);
            content.Children.Add(glyph);
            content.Children.Add(text);

            Button button = new()
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(7, 4),
                Margin = new Thickness(0, 1),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center,
                Content = content,
            };
            button.PointerEntered += (_, _) => button.Background = PresetHoverBackground;
            button.PointerExited += (_, _) => button.Background = Brushes.Transparent;
            button.Click += (_, _) => onClick();
            return button;
        }

        private ComboBox CreateWrapCombo()
        {
            ComboBox combo = new()
            {
                Classes = { "field-editor" },
                ItemsSource = wrapChoices,
                MinWidth = 58,
                MaxWidth = 106,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                FontSize = 10,
                ItemTemplate = new FuncDataTemplate<WrapChoice>((choice, _) => new TextBlock
                {
                    Text = choice!.Name,
                    FontSize = 10,
                    Foreground = Brushes.White,
                    VerticalAlignment = VerticalAlignment.Center,
                }),
            };
            ToolTip.SetTip(combo, "How the curve behaves outside of the keyed time range");
            return combo;
        }

        private void OnWrapChanged(bool incoming)
        {
            if (syncingWrapModes) return;

            ComboBox combo = incoming ? beforeWrap : afterWrap;
            if (combo.SelectedItem is not WrapChoice choice) return;

            Curve updated = canvas.Curve.Clone();
            if (incoming) updated.PreWrapMode = choice.Mode;
            else updated.PostWrapMode = choice.Mode;
            CommitCurve(updated);
        }

        private void OnCanvasCurveChanged(object? sender, CurveChangedEventArgs e)
        {
            UpdateReadout();
            CurveChanged?.Invoke(this, new CurveChangedEventArgs(e.Curve.Clone()));
        }

        private void CommitCurve(Curve curve)
        {
            // SetCurve clones; raise the same snapshot the canvas now owns so undo records
            // exactly what the field will store.
            canvas.SetCurve(curve, frame: false);
            UpdateReadout();
            CurveChanged?.Invoke(this, new CurveChangedEventArgs(canvas.Curve.Clone()));
        }

        private void SyncWrapModes()
        {
            syncingWrapModes = true;
            try
            {
                SelectWrapChoice(beforeWrap, canvas.Curve.PreWrapMode);
                SelectWrapChoice(afterWrap, canvas.Curve.PostWrapMode);
            }
            finally
            {
                syncingWrapModes = false;
            }
        }

        private void UpdateReadout()
        {
            if (canvas.SelectedIndex >= 0 && canvas.SelectedIndex < canvas.Curve.Length)
            {
                CurveKey key = canvas.Curve[canvas.SelectedIndex];
                keyReadout.Text = FormattableString.Invariant(
                    $"t {key.time:0.###}   v {key.value:0.###}");
                keyReadout.Foreground = EditorColor.FromRGB(214, 196, 150);
            }
            else
            {
                int count = canvas.Curve.Length;
                keyReadout.Text = count switch
                {
                    0 => "No keys",
                    1 => "1 key",
                    _ => $"{count} keys",
                };
                keyReadout.Foreground = HeaderText;
            }
        }

        private void ApplyPreset(PresetKind kind)
        {
            Curve current = canvas.Curve;
            float startTime = current.Length > 0 ? current[0].time : 0f;
            float endTime = current.Length > 0 ? current[current.Length - 1].time : 1f;
            if (endTime <= startTime) endTime = startTime + 1f;

            // Presets are standard authored shapes: they always span 0 to 1 over the
            // current key range, so existing keys cannot make Linear/Ease In-Out collapse
            // into a flat line. Constant keeps the starting value so it remains a flat hold.
            float firstValue = current.Length > 0 ? current[0].value : 0f;
            Curve preset = kind switch
            {
                PresetKind.Linear => Curve.Linear(startTime, 0f, endTime, 1f),
                PresetKind.EaseInOut => Curve.EaseInOut(startTime, 0f, endTime, 1f),
                PresetKind.Constant => Curve.Constant(startTime, endTime, firstValue),
                _ => new Curve(),
            };
            canvas.ApplyPreset(preset);
        }

        private static void SelectWrapChoice(ComboBox combo, CurveWrapMode mode)
        {
            if (combo.ItemsSource is not List<WrapChoice> choices) return;

            for (int i = 0; i < choices.Count; i++)
            {
                if (choices[i].Mode != mode) continue;
                combo.SelectedIndex = i;
                return;
            }
            combo.SelectedIndex = 0;
        }

        private static List<WrapChoice> BuildWrapChoices() =>
        [
            new(CurveWrapMode.Clamp, "Clamp"),
            new(CurveWrapMode.ClampForever, "Clamp Forever"),
            new(CurveWrapMode.Once, "Once"),
            new(CurveWrapMode.Loop, "Loop"),
            new(CurveWrapMode.PingPong, "Ping-Pong"),
            new(CurveWrapMode.Default, "Default"),
        ];

        private enum PresetKind
        {
            Linear,
            EaseInOut,
            Constant,
            Clear,
        }

        private sealed class WrapChoice(CurveWrapMode mode, string name)
        {
            public CurveWrapMode Mode { get; } = mode;
            public string Name { get; } = name;
            public override string ToString() => Name;
        }
    }
}
