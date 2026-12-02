//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DivisionEngine.MathUtilities;
using Material.Icons;
using Material.Icons.Avalonia;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace DivisionEngine.Editor;

/// <summary>
/// Developer utility window showing ColorPalette colors and Material Icons.
/// </summary>
public partial class DeveloperWindow : EditorWindow
{
    /// <summary>Icon cards created per editor tick while the Icons tab fills in.</summary>
    private const int IconBatchSize = 100;

    /// <summary>
    /// Every distinct Material icon glyph. The enum repeats aliases for the same glyph
    /// value, so the deduplicated list is built once and shared by all windows.
    /// </summary>
    private static readonly MaterialIconKind[] IconKinds = BuildIconKinds();

    private readonly TabControl? tabControl;
    private ScrollViewer? colorScrollViewer;
    private ScrollViewer? iconScrollViewer;
    private StackPanel? colorPanel;
    private WrapPanel? iconPanel;
    private TabItem? iconsTabItem;
    private TextBox? iconSearchBox;
    private TextBox? colorSearchBox;
    private ComboBox? iconSizeComboBox;
    private TextBlock? iconStatsText;
    private string iconSearchFilter = string.Empty;
    private string colorSearchFilter = string.Empty;
    private int currentIconSize = 24;
    private int iconCursor;
    private bool iconsLoadStarted;
    private bool iconsLoadComplete;
    private bool iconBatchPending;

    public DeveloperWindow()
    {
        InitializeComponent();

        DockPanel mainPanel = new DockPanel();
        tabControl = new TabControl
        {
            Margin = new Thickness(4),
            Background = EditorColor.FromRGBA(24, 24, 24, 0),
        };

        // Colors Tab
        Grid colorsTab = CreateColorsTab();
        tabControl.Items.Add(new TabItem
        {
            Header = "Colors",
            Content = colorsTab,
        });

        // Icons Tab. There are thousands of glyphs, so the cards are only built once this
        // tab is actually selected - and even then in small batches (see EnsureIconsLoaded).
        Grid iconsTab = CreateIconsTab();
        iconsTabItem = new TabItem
        {
            Header = "Material Icons",
            Content = iconsTab,
        };
        tabControl.Items.Add(iconsTabItem);
        tabControl.SelectionChanged += (_, _) =>
        {
            if (ReferenceEquals(tabControl.SelectedItem, iconsTabItem)) EnsureIconsLoaded();
        };

        mainPanel.Children.Add(tabControl);

        Border? border = this.FindControl<Border>("MainBorder");
        if (border != null) border.Child = mainPanel;
    }

    private Grid CreateColorsTab()
    {
        Grid mainGrid = new Grid
        {
            Margin = new Thickness(8),
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
            }
        };
        StackPanel searchPanel = new StackPanel // Search bar
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 0, 0, 8),
        };
        MaterialIcon searchIcon = new MaterialIcon
        {
            Kind = MaterialIconKind.Magnify,
            Foreground = EditorColor.FromRGB(140, 140, 140),
            Width = 16,
            Height = 16,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        colorSearchBox = new TextBox
        {
            InnerLeftContent = searchIcon,
            PlaceholderText = "Search colors...",
            Width = 250,
            Background = EditorColor.FromRGB(20, 20, 20),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        colorSearchBox.TextChanged += ColorSearchBox_TextChanged;

        TextBlock statsText = new TextBlock
        {
            Text = "Loading...",
            Foreground = Brushes.Gray,
            VerticalAlignment = VerticalAlignment.Center,
        };

        searchPanel.Children.Add(colorSearchBox);
        searchPanel.Children.Add(statsText);

        colorScrollViewer = new ScrollViewer // Color grid
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        colorPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 2,
        };
        colorScrollViewer.Content = colorPanel;

        Grid.SetRow(searchPanel, 0); // Add to grid
        Grid.SetRow(colorScrollViewer, 1);

        mainGrid.Children.Add(searchPanel);
        mainGrid.Children.Add(colorScrollViewer);

        LoadAllColors((text) => Dispatcher.UIThread.Post(() => statsText.Text = text));
        return mainGrid;
    }

    private Grid CreateIconsTab()
    {
        Grid mainGrid = new Grid
        {
            Margin = new Thickness(8),
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
            }
        };

        StackPanel controlsPanel = new StackPanel // Controls panel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Margin = new Thickness(0, 0, 0, 8),
        };
        MaterialIcon searchIcon = new MaterialIcon
        {
            Kind = MaterialIconKind.Magnify,
            Foreground = EditorColor.FromRGB(140, 140, 140),
            Width = 16,
            Height = 16,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        iconSearchBox = new TextBox
        {
            InnerLeftContent = searchIcon,
            PlaceholderText = "Search icons...",
            Width = 300,
            Background = EditorColor.FromRGB(20, 20, 20),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        iconSearchBox.TextChanged += IconSearchBox_TextChanged;

        StackPanel sizePanel = new StackPanel // Size selector
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        sizePanel.Children.Add(new TextBlock
        {
            Text = "Size:",
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
        });

        iconSizeComboBox = new ComboBox
        {
            Width = 80,
            SelectedItem = "24",
            Background = EditorColor.FromRGB(20, 20, 20),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
        };
        iconSizeComboBox.Items.Add("16");
        iconSizeComboBox.Items.Add("24");
        iconSizeComboBox.Items.Add("32");
        iconSizeComboBox.Items.Add("48");
        iconSizeComboBox.Items.Add("64");
        iconSizeComboBox.Items.Add("128");
        iconSizeComboBox.SelectionChanged += IconSize_SelectionChanged;
        sizePanel.Children.Add(iconSizeComboBox);

        iconStatsText = new TextBlock
        {
            Text = "Loading...",
            Foreground = Brushes.Gray,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };

        controlsPanel.Children.Add(iconSearchBox);
        controlsPanel.Children.Add(sizePanel);
        controlsPanel.Children.Add(iconStatsText);

        iconScrollViewer = new ScrollViewer // Icon grid
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        iconPanel = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 8,
        };
        iconScrollViewer.Content = iconPanel;

        Grid.SetRow(controlsPanel, 0); // Add to grid
        Grid.SetRow(iconScrollViewer, 1);

        mainGrid.Children.Add(controlsPanel);
        mainGrid.Children.Add(iconScrollViewer);

        return mainGrid;
    }

    private void LoadAllColors(Action<string> updateStats)
    {
        Dispatcher.UIThread.Post(() =>
        {
            colorPanel?.Children.Clear();

            var colorProperties = typeof(ColorPalette)
                .GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => f.FieldType == typeof(float4))
                .ToList();
            updateStats($"Total colors: {colorProperties.Count}");

            foreach (FieldInfo prop in colorProperties)
            {
                if (colorPanel == null) break;
                float4 colorValue = (float4)prop.GetValue(null)!;
                Border colorControl = CreateColorDisplayControl(prop.Name, colorValue);
                colorPanel.Children.Add(colorControl);
            }
            ApplyColorFilter();
        });
    }

    private Border CreateColorDisplayControl(string name, float4 color)
    {
        Border border = new Border
        {
            Margin = new Thickness(0, 2),
            Padding = new Thickness(8, 6),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(0, 0, 2, 2),
            BorderBrush = EditorColor.FromRGB(10, 10, 10),
            Background = EditorColor.FromRGB(20, 20, 20),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        Grid panel = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(new GridLength(1, GridUnitType.Star)),
                new ColumnDefinition(GridLength.Auto),
            },
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
            }
        };
        Border swatch = new Border // Color swatch
        {
            Width = 60,
            Height = 30,
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Color.FromRgb(
                (byte)(color.x * 255),
                (byte)(color.y * 255),
                (byte)(color.z * 255))),
            BorderThickness = new Thickness(1),
            BorderBrush = EditorColor.FromRGB(100, 100, 100),
            Margin = new Thickness(0, 0, 12, 0),
        };
        TextBlock nameText = new TextBlock // Color name
        {
            Text = name,
            Foreground = EditorColor.FromRGB(200, 200, 200),
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeight.Medium,
        };
        TextBlock rgbText = new TextBlock // RGB values
        {
            Text = $"RGBA({(byte)(color.x * 255)}, {(byte)(color.y * 255)}, {(byte)(color.z * 255)}, {(byte)(color.w * 255)})",
            Foreground = EditorColor.FromRGB(180, 180, 180),
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 8, 0),
            FontFamily = "Consolas, monospace",
        };

        Grid.SetColumn(swatch, 0);
        Grid.SetColumn(nameText, 1);
        Grid.SetColumn(rgbText, 2);
        panel.Children.Add(swatch);
        panel.Children.Add(nameText);
        panel.Children.Add(rgbText);
        
        border.PointerPressed += (s, e) => // Copy to clipboard on click
        {
            IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard != null)
            {
                DataTransfer clipboardData = new DataTransfer(); // This new clipboard thing is hella annoying wtf
                clipboardData.Add(DataTransferItem.CreateText(name));
                TopLevel.GetTopLevel(this)?.Clipboard?.SetDataAsync(clipboardData);
                Debug.Info($"Copying color name: {name}");

                // Visual feedback
                IBrush originalBg = border.Background;
                border.Background = EditorColor.FromRGB(10, 10, 10);
                Dispatcher.UIThread.Post(() =>
                {
                    border.Background = originalBg;
                }, DispatcherPriority.Background);
            }
        };

        border.Child = panel;
        return border;
    }

    private void ApplyColorFilter()
    {
        if (colorPanel == null) return;
        foreach (Control child in colorPanel.Children)
        {
            if (child is Border border && border.Child is Grid grid && grid.Children.Count > 1)
            {
                if (grid.Children[1] is TextBlock nameText)
                {
                    bool matches = string.IsNullOrWhiteSpace(colorSearchFilter) ||
                                  nameText.Text!.Contains(colorSearchFilter, StringComparison.OrdinalIgnoreCase);
                    border.IsVisible = matches;
                }
            }
        }
    }

    private void ColorSearchBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        colorSearchFilter = colorSearchBox?.Text?.Trim() ?? string.Empty;
        ApplyColorFilter();
    }

    /// <summary>
    /// Builds the icon grid the first time the Icons tab is shown. Creating every card in
    /// one go used to freeze the editor for roughly a second whenever the window opened, so
    /// the cards are added in small background batches and the pane stays interactive.
    /// </summary>
    private void EnsureIconsLoaded()
    {
        if (iconsLoadStarted) return;
        iconsLoadStarted = true;

        iconPanel?.Children.Clear();
        iconCursor = 0;
        UpdateIconStats();
        QueueIconBatch();
    }

    private void QueueIconBatch()
    {
        if (iconBatchPending || iconsLoadComplete) return;

        iconBatchPending = true;
        Dispatcher.UIThread.Post(AddIconBatch, DispatcherPriority.Background);
    }

    private void AddIconBatch()
    {
        iconBatchPending = false;
        if (iconsLoadComplete || iconPanel == null) return;

        // The window was closed (or moved) while the grid was still filling in: stop here
        // and let OnAttachedToVisualTree resume, instead of building cards nobody sees.
        if (!IsLoaded) return;

        int end = System.Math.Min(iconCursor + IconBatchSize, IconKinds.Length);
        for (; iconCursor < end; iconCursor++)
        {
            Border control = CreateIconDisplayControl(IconKinds[iconCursor]);
            ApplyIconFilterTo(control);
            iconPanel.Children.Add(control);
        }

        iconsLoadComplete = iconCursor >= IconKinds.Length;
        UpdateIconStats();
        if (!iconsLoadComplete) QueueIconBatch();
    }

    private void UpdateIconStats()
    {
        if (iconStatsText == null) return;

        iconStatsText.Text = iconsLoadComplete
            ? $"{IconKinds.Length} icons"
            : $"{iconCursor} / {IconKinds.Length} icons";
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // A batch stopped while the window was detached; pick the list back up.
        if (iconsLoadStarted && !iconsLoadComplete) QueueIconBatch();
    }

    private static MaterialIconKind[] BuildIconKinds()
    {
        HashSet<MaterialIconKind> seen = [];
        List<MaterialIconKind> kinds = [];
        foreach (MaterialIconKind kind in Enum.GetValues<MaterialIconKind>())
            if (seen.Add(kind)) kinds.Add(kind);

        return [.. kinds];
    }

    private Border CreateIconDisplayControl(MaterialIconKind kind)
    {
        Border border = new Border
        {
            Margin = new Thickness(2),
            Padding = new Thickness(8, 6),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(0, 0, 2, 2),
            BorderBrush = EditorColor.FromRGB(10, 10, 10),
            Background = EditorColor.FromRGB(20, 20, 20),
            Cursor = new Cursor(StandardCursorType.Hand),
            MinWidth = 150,
        };
        StackPanel panel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        MaterialIcon icon = new MaterialIcon // Icon preview
        {
            Kind = kind,
            Width = currentIconSize,
            Height = currentIconSize,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        TextBlock nameText = new TextBlock // Icon name (formatted for readability)
        {
            Text = kind.ToString(),
            Foreground = Brushes.White,
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 130,
            TextAlignment = TextAlignment.Center,
        };
        ToolTip toolTip = new ToolTip // Raw name tooltip
        {
            Content = kind.ToString(),
        };
        ToolTip.SetTip(border, toolTip);

        panel.Children.Add(icon);
        panel.Children.Add(nameText);

        border.PointerPressed += (s, e) => // Copy name to clipboard on click
        {
            IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard != null)
            {
                DataTransfer clipboardData = new DataTransfer();
                clipboardData.Add(DataTransferItem.CreateText(kind.ToString()));
                TopLevel.GetTopLevel(this)?.Clipboard?.SetDataAsync(clipboardData);
                Debug.Info($"Copying material icon kind: {kind}");

                // Visual feedback
                IBrush originalBg = border.Background;
                border.Background = EditorColor.FromRGB(55, 55, 75);
                Dispatcher.UIThread.Post(() =>
                {
                    border.Background = originalBg;
                }, DispatcherPriority.Background);
            }
        };

        border.Child = panel;
        return border;
    }

    private void ApplyIconFilter()
    {
        if (iconPanel == null) return;
        foreach (Control child in iconPanel.Children) ApplyIconFilterTo(child);
    }

    /// <summary>
    /// Applies the current search text to one icon card. Called for every card as it is
    /// added, so a filter typed while the grid is still filling in applies to everything.
    /// </summary>
    private void ApplyIconFilterTo(Control child)
    {
        if (child is not Border border || border.Child is not StackPanel panel || panel.Children.Count < 2) return;
        if (panel.Children[1] is not TextBlock nameText) return;

        border.IsVisible = string.IsNullOrWhiteSpace(iconSearchFilter)
            || nameText.Text!.Contains(iconSearchFilter, StringComparison.OrdinalIgnoreCase);
    }

    private void IconSearchBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        iconSearchFilter = iconSearchBox?.Text?.Trim() ?? string.Empty;
        ApplyIconFilter();
    }

    private void IconSize_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (iconSizeComboBox?.SelectedItem != null && int.TryParse(iconSizeComboBox.SelectedItem.ToString(), out int newSize))
        {
            currentIconSize = newSize;
            if (iconPanel != null) // Update all icon sizes
            {
                foreach (Control child in iconPanel.Children)
                {
                    if (child is Border border && border.Child is StackPanel panel && panel.Children.Count > 0)
                    {
                        if (panel.Children[0] is MaterialIcon icon)
                        {
                            icon.Width = currentIconSize;
                            icon.Height = currentIconSize;
                        }
                    }
                }
            }
        }
    }
}