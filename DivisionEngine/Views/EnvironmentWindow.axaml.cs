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
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using DivisionEngine.Components;
using DivisionEngine.Editor.Controls;
using DivisionEngine.Editor.Settings;
using DivisionEngine.Editor.Systems;
using DivisionEngine.MathLib;
using DivisionEngine.Projects.Assets;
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
    private readonly Border dropHighlight;
    private bool attached;

    // What the last drag-over resolved under the pointer. Drop reuses it so the texture
    // lands exactly where the preview was showing, even if the click is released before
    // the next object ID readback arrives.
    private EnvironmentTextureDrop.Target? hoveredTarget;
    private string? hoveredAssetId;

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
        string? debugModeCategory = null;
        ComboBoxItem? noneDebugModeItem = null;
        List<ComboBoxItem> debugModeItems = [];
        foreach (RenderPipeline.DebugModeOption option in RenderPipeline.DebugModeOptions)
        {
            if (!string.Equals(option.Category, debugModeCategory, StringComparison.Ordinal))
            {
                debugModeCategory = option.Category;
                debugModeItems.Add(new ComboBoxItem
                {
                    Content = option.Category,
                    IsEnabled = false,
                    IsHitTestVisible = false,
                    Focusable = false,
                    Opacity = 1d,
                    FontWeight = Avalonia.Media.FontWeight.Bold,
                    Foreground = EditorColor.FromRGB(130, 175, 210),
                    Classes = { "env-debug-category" },
                });
            }

            ComboBoxItem item = new()
            {
                Content = option.Label,
                Tag = option,
            };
            debugModeItems.Add(item);
            if (option.Mode == RenderPipeline.DebugMode.None) noneDebugModeItem = item;
        }
        debugMode = new ComboBox
        {
            ItemsSource = debugModeItems,
            SelectedItem = noneDebugModeItem,
            Classes = { "editor-toolbar-combo", "env-combo" },
        };
        AutomationProperties.SetName(debugMode, "Debug Mode");
        debugMode.SelectionChanged += (e, s) => UpdateRendererDebugMode();
        // A new Environment window has to show the renderer's live debug view (for
        // example when a second view is opened while one is already active). Project
        // transitions explicitly reset both sides through ResetDebugMode.
        if (App.Renderer != null)
            SelectDebugMode(App.Renderer.CurrentDebugMode);

        Border iconsSeparator = EditorUI.CreateToolbarDivider();
        iconsToggle = BuildToggleGroup(MaterialIconKind.Eye, IconRendererSystem.Enabled, "Show or hide editor icons");
        AutomationProperties.SetName(iconsToggle, "Toggle icons");
        iconsToggle.IsCheckedChanged += (e, s) =>
        {
            IconRendererSystem.Enabled = iconsToggle.IsChecked ?? true;
            if (!IconRendererSystem.Enabled) RenderPipeline.Instance?.ClearIcons();
        };

        Border boundsSeparator = EditorUI.CreateToolbarDivider();
        ToggleButton boundsToggle = BuildToggleGroup(MaterialIconKind.CubeOutline, RenderPipeline.ShowBoundingBoxes,
            "Show or hide object bounds and the fixed terrain bounding box");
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

        renderVisualizerFrame = new DivisionRenderView
        {
            // Stretch is the framework default for both alignments; the render target
            // simply fills whatever the dock leaves it.
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        AutomationProperties.SetName(renderVisualizerFrame, "Environment render view");
        renderVisualizerFrame.SizeChanged += (s, e) =>
        {
            UpdateSizeAndFPS();
        };

        // The texture drop preview sits over the render view. It never takes input, so
        // drag events keep reaching the render view underneath.
        dropHighlight = new Border
        {
            Classes = { "env-drop-highlight" },
            IsVisible = false,
        };

        Grid renderHost = new();
        renderHost.Children.Add(renderVisualizerFrame);
        renderHost.Children.Add(dropHighlight);
        mainPanel.Children.Add(renderHost);

        // Texture cards dragged out of the assets window can be dropped straight onto an
        // object: the object ID buffer says which entity is under the pointer, and that
        // entity's material decides which albedo field receives the texture.
        DragDrop.SetAllowDrop(renderVisualizerFrame, true);
        DragDrop.AddDragEnterHandler(renderVisualizerFrame, OnTextureDragEnter);
        DragDrop.AddDragOverHandler(renderVisualizerFrame, OnTextureDragOver);
        DragDrop.AddDragLeaveHandler(renderVisualizerFrame, (_, _) => HideDropPreview());
        DragDrop.AddDropHandler(renderVisualizerFrame, OnTextureDrop);

        this.FindControl<Border>("MainBorder")!.Child = mainPanel;
    }

    /// <summary>
    /// Starts the FPS timer and registers the window only while it is actually on screen.
    /// Dock tabs are unloaded whenever another tab is selected, so the constructor is not a
    /// safe place to start timers or register static state.
    /// </summary>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (attached) return;
        attached = true;
        if (!currentWindows.Contains(this)) currentWindows.Add(this);
        fpsUpdateTimer?.Start();
        UpdateDisplayText();
    }

    /// <summary>Stops the timer and drops the static registration while the tab is hidden.</summary>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (!attached) return;
        attached = false;
        fpsUpdateTimer?.Stop();
        currentWindows.Remove(this);
        HideDropPreview();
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
        ValidateEnvironmentWindows();
        for (int i = 0; i < currentWindows.Count; i++)
            currentWindows[i]?.UpdateRendererDebugMode();
    }

    /// <summary>
    /// Turns the renderer's debug view off and resets every Environment window's Debug
    /// Mode selector to None. Project transitions need this because a new project may
    /// rebuild the windows with a fresh dropdown while the renderer still holds the
    /// debug view selected for the previous project.
    /// </summary>
    public static void ResetDebugMode()
    {
        RenderPipeline? renderer = App.Renderer ?? RenderPipeline.Instance;
        if (renderer != null) renderer.CurrentDebugMode = RenderPipeline.DebugMode.None;
        ValidateEnvironmentWindows();
        foreach (EnvironmentWindow? window in currentWindows.ToArray())
            window?.SelectDebugMode(RenderPipeline.DebugMode.None);
    }

    /// <summary>Selects the drop-down entry for a debug mode without changing the renderer.</summary>
    private bool SelectDebugMode(RenderPipeline.DebugMode mode)
    {
        if (debugMode.ItemsSource is not IEnumerable<ComboBoxItem> items) return false;
        foreach (ComboBoxItem item in items)
        {
            if (item.Tag is RenderPipeline.DebugModeOption option && option.Mode == mode)
            {
                debugMode.SelectedItem = item;
                return true;
            }
        }
        return false;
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
        if (debugMode.SelectedItem is ComboBoxItem { Tag: RenderPipeline.DebugModeOption option } &&
            App.Renderer != null)
            App.Renderer.CurrentDebugMode = option.Mode;
    }

    /// <summary>
    /// Starts a texture drop: refreshes the object ID buffer and updates the preview.
    /// </summary>
    private void OnTextureDragEnter(object? sender, DragEventArgs e)
    {
        if (TryGetDsdfAsset(e.DataTransfer, out _))
        {
            OnTextureDragOver(sender, e);
            return;
        }
        // Picking buffers are copied back only on request. Refresh them as soon as the
        // drag enters so the first drag-over is not resolved against an old frame.
        App.Renderer?.RequestIdReadback();
        OnTextureDragOver(sender, e);
    }

    /// <summary>
    /// Resolves the entity under the pointer and previews the material field that would
    /// receive the dragged texture.
    /// </summary>
    private void OnTextureDragOver(object? sender, DragEventArgs e)
    {
        if (TryGetDsdfAsset(e.DataTransfer, out _))
        {
            hoveredTarget = null;
            hoveredAssetId = null;
            dropHighlight.IsVisible = true;
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
            return;
        }

        if (!AssetDragDrop.TryGetCompatibleAsset(e.DataTransfer, AssetType.Texture,
                out AssetMetadata? asset) || asset == null)
        {
            e.DragEffects = DragDropEffects.None;
            HideDropPreview();
            return;
        }

        RenderPipeline? renderer = App.Renderer;
        if (renderer?.ObjectIDs == null || renderer.EmbeddedWidth <= 0 || renderer.EmbeddedHeight <= 0)
        {
            e.DragEffects = DragDropEffects.None;
            HideDropPreview();
            return;
        }

        if (!renderer.HasIdReadback)
        {
            // Picking buffers are copied back on request. Ask now and resolve the entity
            // on the next drag-over, once the next rendered frame has landed.
            renderer.RequestIdReadback();
            e.DragEffects = DragDropEffects.None;
            HideDropPreview();
            return;
        }

        if (!TryGetEntityUnderPointer(renderer, e, out uint entityId) ||
            !EnvironmentTextureDrop.TryResolveTarget(entityId, out EnvironmentTextureDrop.Target target))
        {
            e.DragEffects = DragDropEffects.None;
            HideDropPreview();
            return;
        }

        hoveredTarget = target;
        hoveredAssetId = asset.ID;
        dropHighlight.IsVisible = true;

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    /// <summary>
    /// Applies the dragged texture to the material field the preview was highlighting.
    /// </summary>
    private async void OnTextureDrop(object? sender, DragEventArgs e)
    {
        EnvironmentTextureDrop.Target? target = hoveredTarget;
        string? assetId = hoveredAssetId;
        HideDropPreview();

        if (TryGetDsdfAsset(e.DataTransfer, out AssetMetadata? dsdfAsset) && dsdfAsset != null)
        {
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
            float3 position = ComputeDsdfDropPosition(e);
            await DSDFInstancing.InstantiateAsync(dsdfAsset.ID, WorldManager.CurrentWorld, position);
            return;
        }

        if (target == null || assetId == null ||
            !string.Equals(AssetDragDrop.GetAssetId(e.DataTransfer), assetId, StringComparison.Ordinal) ||
            !EnvironmentTextureDrop.Assign(target.Value, assetId))
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    /// <summary>
    /// Converts the pointer position over the render view into a pixel of the render
    /// target and reads the entity ID there.
    /// </summary>
    private bool TryGetEntityUnderPointer(RenderPipeline renderer, DragEventArgs e, out uint entityId)
    {
        entityId = uint.MaxValue;

        Point position = e.GetPosition(renderVisualizerFrame);
        double viewWidth = renderVisualizerFrame.Bounds.Width;
        double viewHeight = renderVisualizerFrame.Bounds.Height;
        if (viewWidth <= 0 || viewHeight <= 0) return false;

        // The render target can differ from the control's layout size when display
        // scaling is not 1:1, so map through the actual embedded viewport size.
        int pixelX = (int)(position.X * renderer.EmbeddedWidth / viewWidth);
        int pixelY = (int)(position.Y * renderer.EmbeddedHeight / viewHeight);
        return EnvironmentTextureDrop.TryGetEntityAtPixel(renderer.ObjectIDs,
            renderer.EmbeddedWidth, renderer.EmbeddedHeight, pixelX, pixelY, out entityId);
    }

    /// <summary>
    /// Clears the drop preview and the target it was showing.
    /// </summary>
    private void HideDropPreview()
    {
        hoveredTarget = null;
        hoveredAssetId = null;
        dropHighlight.IsVisible = false;
    }

    private static bool TryGetDsdfAsset(IDataTransfer? dataTransfer, out AssetMetadata? asset) =>
        AssetDragDrop.TryGetCompatibleAsset(dataTransfer, AssetType.DSDF, out asset) && asset != null;

    /// <summary>
    /// Finds where a DSDF dropped on the render view should spawn. The pointer is cast as
    /// the editor camera ray and intersected with the y = 0 ground plane; when the ray
    /// misses it (looking up, camera below ground) the model lands in front of the camera.
    /// </summary>
    private float3 ComputeDsdfDropPosition(DragEventArgs e)
    {
        World? world = WorldManager.CurrentWorld;
        if (world == null) return new float3(0f, 0f, 0f);

        Transform? cameraTransform = world.GetComponent<Transform>(EditorCamera.EditorCameraId);
        Camera? camera = world.GetComponent<Camera>(EditorCamera.EditorCameraId);
        if (cameraTransform == null || camera == null) return new float3(0f, 0f, 0f);

        double viewWidth = renderVisualizerFrame.Bounds.Width;
        double viewHeight = renderVisualizerFrame.Bounds.Height;
        if (viewWidth <= 0 || viewHeight <= 0) return new float3(0f, 0f, 0f);

        Point point = e.GetPosition(renderVisualizerFrame);
        float ndcX = (float)(point.X / viewWidth * 2.0 - 1.0);
        float ndcY = (float)(1.0 - point.Y / viewHeight * 2.0);
        float aspect = (float)(viewWidth / viewHeight);
        float screenDistance = CameraSystem.FovToScreenDistance(camera);
        float3 rayDirection = math.normalize(cameraTransform.Forward +
                               cameraTransform.Right * (ndcX * aspect * screenDistance) +
                               cameraTransform.Up * (ndcY * screenDistance));

        float3 origin = cameraTransform.position;
        if (math.abs(rayDirection.y) > 1e-4f)
        {
            float distance = -origin.y / rayDirection.y;
            if (distance > 0f && distance < 10000f)
                return origin + rayDirection * distance;
        }

        float3 ahead = origin + cameraTransform.Forward * 5f;
        return new float3(ahead.x, 0f, ahead.z);
    }

    /// <summary>
    /// Makes sure all environment windows in current list are active.
    /// </summary>
    private static void ValidateEnvironmentWindows()
    {
        foreach (EnvironmentWindow? window in currentWindows.ToArray()) // Don't forget to create iterator copy
            if (window == null || !window.IsLoaded || !window.attached)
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
