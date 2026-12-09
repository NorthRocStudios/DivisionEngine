//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DivisionEngine.Editor.Controls;
using DivisionEngine.Editor.Settings;
using DivisionEngine.Editor.Systems;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering;
using DivisionEngine.Systems;
using Material.Icons;
using Material.Icons.Avalonia;
using System;
using System.Collections.Generic;

namespace DivisionEngine.Editor;

/// <summary>
/// Window responsible for displaying the render target, and renderer controls.
/// </summary>
public partial class EnvironmentWindow : EditorWindow
{
    private static readonly List<EnvironmentWindow?> currentWindows = [];

    private readonly DockPanel mainPanel;
    private readonly StackPanel headerPanel;
    private readonly ComboBox debugMode;
    private readonly ToggleButton? iconsToggle;
    private readonly DispatcherTimer fpsUpdateTimer;

    public readonly DivisionRenderView renderVisualizerFrame;
    public readonly TextBlock widthHeightText;

    public EnvironmentWindow()
    {
        InitializeComponent();

        // The grid belongs to the handles system; restore the editor's saved choice
        // before building the toolbar so the controls show the live state.
        Handles.ShowGrid = EditorSettings.Instance.ShowGridLines;
        Handles.GridPlane = (GridPlane)Math.Clamp(EditorSettings.Instance.GridPlane, 0, 2);

        // Create main dock panel
        mainPanel = new DockPanel
        {
            Classes = { "env-main" },
        };
        headerPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Classes = { "env-toolbar" },
        };
        debugMode = new ComboBox
        {
            ItemsSource = new[] { "None", "Depth", "World Normals", "Object ID", "Ray Steps", "Shadows", "BRDF", "Specular", "Diffuse", "Mip Cascades" },
            SelectedIndex = 0,
            Classes = { "editor-toolbar-combo", "env-combo" },
        };
        debugMode.SelectionChanged += (e, s) => UpdateRendererDebugMode();

        Border iconsSeparator = EditorUI.CreateToolbarDivider();
        iconsToggle = BuildToggleGroup(MaterialIconKind.Eye, IconRendererSystem.Enabled, "Show or hide editor icons");
        AutomationProperties.SetName(iconsToggle, "Toggle icons");
        iconsToggle.IsCheckedChanged += (e, s) =>
        {
            IconRendererSystem.Enabled = iconsToggle.IsChecked ?? true;
            if (!IconRendererSystem.Enabled) RenderPipeline.Instance?.ClearIcons();
        };

        Border boundsSeparator = EditorUI.CreateToolbarDivider();
        ToggleButton boundsToggle = BuildToggleGroup(MaterialIconKind.CubeOutline, RenderPipeline.ShowBoundingBoxes, "Show or hide object bounds");
        AutomationProperties.SetName(boundsToggle, "Toggle bounds");
        boundsToggle.IsCheckedChanged += (e, s) =>
        {
            RenderPipeline.ShowBoundingBoxes = boundsToggle.IsChecked ?? false;
        };

        Border gridSeparator = EditorUI.CreateToolbarDivider();
        ToggleButton gridToggle = BuildToggleGroup(MaterialIconKind.ViewGrid, Handles.ShowGrid, "Show or hide the editor gridlines");
        AutomationProperties.SetName(gridToggle, "Toggle gridlines");
        gridToggle.IsCheckedChanged += (e, s) =>
        {
            if (gridToggle.IsChecked ?? false) Handles.DrawGrid(Handles.GridPlane);
            else Handles.HideGrid();
            EditorSettings.Instance.ShowGridLines = Handles.ShowGrid;
        };

        ComboBox gridPlane = new ComboBox
        {
            ItemsSource = new[] { "XZ plane", "XY plane", "YZ plane" },
            SelectedIndex = (int)Handles.GridPlane,
            Classes = { "editor-toolbar-combo", "env-combo" },
        };
        ToolTip.SetTip(gridPlane, "Plane the gridlines are drawn on");
        AutomationProperties.SetName(gridPlane, "Grid plane");
        gridPlane.SelectionChanged += (e, s) =>
        {
            if (gridPlane.SelectedIndex < 0) return;
            Handles.GridPlane = (GridPlane)gridPlane.SelectedIndex;
            EditorSettings.Instance.GridPlane = gridPlane.SelectedIndex;
        };

        int width = 0, height = 0;
        if (App.Renderer != null && App.Renderer.RendererWindow != null)
        {
            width = App.Renderer.RendererWindow.Size.X;
            height = App.Renderer.RendererWindow.Size.Y;
        }
        widthHeightText = new TextBlock
        {
            Text = $"(Width {width}px,  Height {height}px,  FPS {math.round(TimeSystem.FPS)})",
            Classes = { "env-size-text" },
        };

        Border cameraSeparator = EditorUI.CreateToolbarDivider();
        Button resetCameraButton = new Button
        {
            Content = new MaterialIcon
            {
                Kind = MaterialIconKind.CameraRetake,
                Classes = { "env-camera-icon" },
            },
            Classes = { "editor-tool-button", "icon", "env-camera-button" },
        };
        ToolTip.SetTip(resetCameraButton, "Reset the editor camera rotation (levels the view, keeps its position)");
        // The button is icon-only, so give assistive tech (and UI tests) something to name.
        AutomationProperties.SetName(resetCameraButton, "Reset camera rotation");
        resetCameraButton.Click += (s, e) => EditorCameraSystem.ResetRotation();

        // Add controls to header
        AddLabeled(headerPanel, "Debug Mode", debugMode);
        headerPanel.Children.Add(iconsSeparator);
        AddLabeled(headerPanel, "Icons", iconsToggle);
        headerPanel.Children.Add(boundsSeparator);
        AddLabeled(headerPanel, "Bounds", boundsToggle);
        headerPanel.Children.Add(gridSeparator);
        AddLabeled(headerPanel, "Grid", gridToggle);
        headerPanel.Children.Add(gridPlane);
        headerPanel.Children.Add(cameraSeparator);
        headerPanel.Children.Add(resetCameraButton);
        headerPanel.Children.Add(widthHeightText);        DockPanel.SetDock(headerPanel, Dock.Top);
        mainPanel.Children.Add(headerPanel);

        Border separator = new Border
        {
            Classes = { "env-separator" },
        };
        DockPanel.SetDock(separator, Dock.Top);
        mainPanel.Children.Add(separator);

        // Set up FPS update timer
        fpsUpdateTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(100) // Update 10 times per second for smooth display
        };
        fpsUpdateTimer.Tick += (s, e) => UpdateDisplayText();
        fpsUpdateTimer.Start();

        renderVisualizerFrame = new DivisionRenderView
        {
            // Stretch is the framework default for both alignments; the render target
            // simply fills whatever the dock leaves it.
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        renderVisualizerFrame.SizeChanged += (s, e) =>
        {
            UpdateSizeAndFPS();
        };
        mainPanel.Children.Add(renderVisualizerFrame);

        this.FindControl<Border>("MainBorder")!.Child = mainPanel;
        currentWindows.Add(this);
    }

    /// <summary>
    /// Syncs the environment window tool values to the renderer window.
    /// </summary>
    /// <summary>
    /// Builds the caption used by every toolbar entry, so they share size, colour and
    /// the gap before their control.
    /// </summary>
    /// <param name="text">Caption text.</param>
    /// <returns>The caption control.</returns>
    private static TextBlock BuildCaption(string text) => new()
    {
        Text = text,
        Classes = { "env-caption" },
    };

    /// <summary>
    /// Adds a caption and its control to the toolbar as one entry.
    /// </summary>
    /// <param name="toolbar">Toolbar to append to.</param>
    /// <param name="caption">Caption text.</param>
    /// <param name="control">Control that follows the caption.</param>
    private static void AddLabeled(StackPanel toolbar, string caption, Control control)
    {
        toolbar.Children.Add(BuildCaption(caption));
        toolbar.Children.Add(control);
    }

    /// <summary>
    /// Builds a debug overlay toggle, so all three stay identical in size and colour.
    /// </summary>
    /// <param name="icon">Icon painted in the toggle.</param>
    /// <param name="isChecked">Initial checked state.</param>
    /// <param name="tooltip">Tooltip explaining the toggle.</param>
    /// <returns>The created toggle.</returns>
    private static ToggleButton BuildToggleGroup(MaterialIconKind icon, bool isChecked, string tooltip)
    {
        ToggleButton toggle = new()
        {
            Content = new MaterialIcon
            {
                Kind = icon,
                Classes = { "env-toggle-icon" },
            },
            IsChecked = isChecked,
            Classes = { "env-toggle" },
        };
        ToolTip.SetTip(toggle, tooltip);
        return toggle;
    }
    public static void SyncToolValuesToRenderer()
    {
        for (int i = 0; i < currentWindows.Count; i++)
            currentWindows[i]?.UpdateRendererDebugMode();
    }

    private void UpdateDisplayText()
    {
        if (widthHeightText != null && renderVisualizerFrame != null)
        {
            Rect bounds = renderVisualizerFrame.Bounds;
            int width = (int)bounds.Width;
            int height = (int)bounds.Height;
            double fps = TimeSystem.FPS;

            widthHeightText.Text = $"(Width {width}px,  Height {height}px,  FPS {math.round(fps)})";
        }
    }

    public void UpdateSizeAndFPS()
    {
        if (renderVisualizerFrame != null)
        {
            // Get actual rendered size (considering DPI scaling)
            Rect bounds = renderVisualizerFrame.Bounds;
            TopLevel? topLevel = TopLevel.GetTopLevel(renderVisualizerFrame);
            double dpiScale = topLevel?.RenderScaling ?? 1.0;

            int physicalWidth = (int)(bounds.Width * dpiScale);
            int physicalHeight = (int)(bounds.Height * dpiScale);

            // Update the renderer's embedded viewport size
            if (App.Renderer != null && App.Renderer.Mode == RenderPipeline.RunMode.Embedded)
                App.Renderer.SetEmbeddedViewportSize(physicalWidth, physicalHeight);

            // Update display text
            UpdateDisplayText();
        }
    }

    /// <summary>
    /// Updates the render window's debug mode.
    /// </summary>
    private void UpdateRendererDebugMode()
    {
        RenderPipeline.DebugMode mode = (RenderPipeline.DebugMode)debugMode.SelectedIndex;
        if (App.Renderer != null) App.Renderer!.CurrentDebugMode = mode;
    }

    /// <summary>
    /// Makes sure all environment windows in current list are active.
    /// </summary>
    private static void ValidateEnvironmentWindows()
    {
        foreach (EnvironmentWindow? window in currentWindows.ToArray()) // Don't forget to create iterator copy
            if (window == null || !window.IsLoaded)
                currentWindows.Remove(window);
    }

    /// <summary>
    /// Gets the first active environment window.
    /// </summary>
    public static EnvironmentWindow? GetFirstActiveWindow()
    {
        ValidateEnvironmentWindows();
        return currentWindows.Count > 0 ? currentWindows[0] : null;
    }

    /// <summary>
    /// Gets all active environment windows.
    /// </summary>
    public static EnvironmentWindow?[] GetActiveWindows()
    {
        ValidateEnvironmentWindows();
        return [.. currentWindows];
    }
}
