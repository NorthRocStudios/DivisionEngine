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
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using DivisionEngine.Components;
using DivisionEngine.Components.FieldAttributes;
using DivisionEngine.Components.Lights;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Editor.Editing;
using DivisionEngine.Editor.Systems;
using DivisionEngine.Editor.Undo;
using DivisionEngine.Rendering;
using DivisionEngine.MathLib;
using DivisionEngine.MathUtilities;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Assets;
using DivisionEngine.Projects.Scripting;
using DivisionEngine.Systems;
using Material.Icons;
using Material.Icons.Avalonia;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Button = Avalonia.Controls.Button;
using Environment = DivisionEngine.Components.Environment;
using Transform = DivisionEngine.Components.Transform;

namespace DivisionEngine.Editor;

/// <summary>
/// Represents the properties window in the Division editor.
/// </summary>
public partial class PropertiesWindow : EditorWindow
{
    private static readonly List<PropertiesWindow?> currentWindows = [];

    // Texture previews are shown in a 290x190 box, so decoding them at this width covers a
    // 2x DPI display. Decoding at native size cost 16-48 MB of native Skia memory per
    // selection (a 2048x2048 texture, or a 4096x3072 sky); this is ~1.6 MB at most.
    private const int PreviewDecodeWidth = 640;

    // Previews attached to the current panel. Tracked so they are disposed when the panel
    // is rebuilt or the window goes away instead of waiting for finalization.
    private readonly List<Bitmap> previewBitmaps = [];
    private bool previewBitmapsReleased;

    private readonly StackPanel propertiesPanel;
    private readonly ScrollViewer scrollViewer;
    private readonly TabControl worldTabs;
    private readonly StackPanel statsPanel, environmentPanel, renderingPanel;
    private readonly StackPanel header;
    private readonly TextBlock headerText;
    private readonly Button addComponentButton;

    private object? currentSelection;

    // Keyed by (entity, component type) so a field's "Reset to Default" can rebuild exactly
    // the card it lives in - whether that's the selected entity's panel or a World-view tab
    private readonly Dictionary<(uint EntityId, Type CompType), StackPanel> componentFieldPanels = [];

    // Static dictionary to persist expanded state across all instances and rebuilds
    private static readonly Dictionary<string, bool> cardExpandedState = [];
    private static readonly Lock stateLock = new();
    private bool entityRefreshQueued;

    // Rendering-info tab: live system stats, refreshed on a timer while the World view is open
    private DispatcherTimer? renderInfoRefreshTimer;
    private TextBlock? renderInfoTextureText, renderInfoSdfText, renderInfoLightText;

    /// <summary>
    /// Loads this entity when the properties window is opened.
    /// </summary>
    private static uint LastSelected { get; set; } = uint.MaxValue;

    public PropertiesWindow()
    {
        InitializeComponent();
        currentSelection = null;

        propertiesPanel = new StackPanel { Margin = new Thickness(5) };
        scrollViewer = new ScrollViewer
        {
            Content = propertiesPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalAlignment = VerticalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top,
            Background = EditorColor.FromRGB(34, 34, 34),
        };

        TabItem statsTab = CreateWorldTab("World Stats", out statsPanel);
        TabItem envTab = CreateWorldTab("Environment", out environmentPanel);
        TabItem renderTab = CreateWorldTab("Rendering", out renderingPanel);
        worldTabs = new TabControl
        { 
            IsVisible = false,
            Items = { statsTab, envTab, renderTab },
            Background = EditorColor.FromRGB(34, 34, 34),
        };

        Panel contentHost = new() { Children = { scrollViewer, worldTabs } };

        // Header
        Border separator = new() { Background = EditorColor.FromRGB(68, 68, 68), Height = 1 };
        header = new StackPanel { Orientation = Orientation.Horizontal, Background = EditorColor.FromRGB(28, 28, 28), 
            VerticalAlignment = VerticalAlignment.Top };
        headerText = new TextBlock { Text = "No Selection", FontSize = 12, FontWeight = FontWeight.Bold, 
            Foreground = Brushes.White, Margin = new Thickness(5), HorizontalAlignment = HorizontalAlignment.Left };
        header.Children.Add(headerText);

        // Footer (add component button)
        Border separator2 = new() { Background = EditorColor.FromRGB(68, 68, 68), Height = 1 };
        DockPanel buttonContent = new() { VerticalAlignment = VerticalAlignment.Stretch };
        MaterialIcon buttonIcon = new() { Kind = MaterialIconKind.BoxAdd, Margin = new Thickness(4), 
            Foreground = EditorColor.FromRGB(200, 255, 200), VerticalAlignment = VerticalAlignment.Center };
        TextBlock buttonText = new() { Text = "Add Component", VerticalAlignment = VerticalAlignment.Center, 
            HorizontalAlignment = HorizontalAlignment.Center };
        DockPanel.SetDock(buttonIcon, Dock.Left);
        DockPanel.SetDock(buttonText, Dock.Top);
        buttonContent.Children.Add(buttonIcon);
        buttonContent.Children.Add(buttonText);
        addComponentButton = new Button
        {
            Content = buttonContent,
            FontSize = 14,
            FontWeight = FontWeight.Medium,
            Foreground = EditorColor.FromRGB(200, 200, 200),
            Background = EditorColor.FromRGB(20, 20, 20),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(3),
            Height = 26,
            Margin = new Thickness(12, 5),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        Flyout addComponentFlyout = new() { Placement = PlacementMode.Top, ShowMode = FlyoutShowMode.Standard, Content = CreateAddComponentMenu() };
        addComponentButton.Click += (_, _) =>
        {
            // Build the menu fresh on every open so newly-compiled component types are picked up without requiring the window to be reopened
            Flyout flyout = new()
            {
                Placement = PlacementMode.Top,
                ShowMode = FlyoutShowMode.Standard,
                Content = CreateAddComponentMenu(),
            };
            flyout.ShowAt(addComponentButton);
        };

        Grid mainGrid = new()
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
            }
        };
        Grid.SetRow(header, 0);
        Grid.SetRow(separator, 1);
        Grid.SetRow(contentHost, 2);
        Grid.SetRow(separator2, 3);
        Grid.SetRow(addComponentButton, 4);
        mainGrid.Children.Add(header);
        mainGrid.Children.Add(separator);
        mainGrid.Children.Add(contentHost);
        mainGrid.Children.Add(separator2);
        mainGrid.Children.Add(addComponentButton);
        this.FindControl<Border>("MainBorder")!.Child = mainGrid;
        currentWindows.Add(this);

        // Both registries scan script assemblies lazily. Doing it here means the first
        // entity selection already sees custom editors and custom post-process effects;
        // their Changed events then keep the panel live across script recompiles.
        ComponentEditorRegistry.EnsureInitialized();
        CustomPostProcessRegistry.EnsureInitialized();
        CustomPostProcessRegistry.Changed += OnCustomPostProcessRegistryChanged;
        CustomPostProcessRegistry.ShaderErrorChanged += OnCustomPostProcessRegistryChanged;
        ComponentEditorRegistry.Changed += OnComponentEditorRegistryChanged;
        AssetDatabase.AssetMoved += OnAssetPathChanged;
        AssetDatabase.AssetRenamed += OnAssetPathChanged;

        Loaded += (_, _) =>
        {
            ScriptCompilationPipeline.CompilationCompleted += OnScriptCompilationCompleted;

            // The window may have been detached (tab drag or layout change) and had its
            // image previews released while it was gone. Rebuild the panel so the current
            // selection is shown again.
            if (!previewBitmapsReleased) return;
            previewBitmapsReleased = false;
            Dispatcher.UIThread.Post(() =>
            {
                if (IsLoaded) OnSelectedObject(Selection.SelectedObj);
            });
        };

        Unloaded += (_, _) =>
        {
            renderInfoRefreshTimer?.Stop();
            // Release the preview images (and any decoded texture inside them) now that the
            // window is off the visual tree; Loaded rebuilds them if it is reattached.
            ReleasePreviewBitmaps();
            previewBitmapsReleased = true;
            CustomPostProcessRegistry.Changed -= OnCustomPostProcessRegistryChanged;
            CustomPostProcessRegistry.ShaderErrorChanged -= OnCustomPostProcessRegistryChanged;
            ComponentEditorRegistry.Changed -= OnComponentEditorRegistryChanged;
            AssetDatabase.AssetMoved -= OnAssetPathChanged;
            AssetDatabase.AssetRenamed -= OnAssetPathChanged;
            ScriptCompilationPipeline.CompilationCompleted -= OnScriptCompilationCompleted;
        };

        if (W.EntityExists(LastSelected)) DisplayEntityComponents(LastSelected);
        else CreateWorldEditor(WorldManager.CurrentWorld);

        Selection.OnSelectionChanged += OnSelectedObject;
    }

    private void OnCustomPostProcessRegistryChanged()
        => Dispatcher.UIThread.Post(ReloadSelectionForRegistryChange);

    /// <summary>
    /// Rebuilds the asset inspector when the selected asset is moved or renamed, so
    /// its path row and any type-specific panel reflect the new location immediately.
    /// </summary>
    private void OnAssetPathChanged(string assetId)
    {
        if (!IsLoaded) return;

        if (Selection.SelectedType == SelectionType.Asset && Selection.Asset == assetId)
        {
            Dispatcher.UIThread.Post(() => DisplayAssetProperties(assetId));
            return;
        }

        // An entity's AssetRef fields show the referenced file name, so rebuild the
        // entity inspector after a referenced asset's path changes. Coalesce the
        // folder-rename case, which fires one event per contained asset.
        if (Selection.SelectedType == SelectionType.Entity && Selection.Entity != uint.MaxValue)
            QueueEntityRefresh();
    }

    private void QueueEntityRefresh()
    {
        if (entityRefreshQueued) return;
        entityRefreshQueued = true;

        Dispatcher.UIThread.Post(() =>
        {
            entityRefreshQueued = false;
            if (!IsLoaded) return;
            if (Selection.SelectedType != SelectionType.Entity || Selection.Entity == uint.MaxValue) return;
            if (W.EntityExists(Selection.Entity)) DisplayEntityComponents(Selection.Entity);
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Rebuilds the selected script's compilation panel after a compile finishes, so
    /// its status banner and diagnostics reflect the pass that just completed.
    /// </summary>
    private void OnScriptCompilationCompleted(ScriptCompileResult result)
    {
        if (!IsLoaded) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!IsLoaded || Selection.SelectedType != SelectionType.Asset ||
                string.IsNullOrEmpty(Selection.Asset))
                return;

            AssetMetadata? metadata = AssetDatabase.GetAssetMetadataByID(Selection.Asset);
            if (metadata?.Type == AssetType.Script)
                DisplayAssetProperties(Selection.Asset);
        });
    }

    private void OnComponentEditorRegistryChanged()
        => Dispatcher.UIThread.Post(ReloadSelectionForRegistryChange);

    /// <summary>
    /// Rebuilds the selected entity after a script compile so newly registered effect
    /// components, shaders and custom editors show up without reopening the window.
    /// </summary>
    private void ReloadSelectionForRegistryChange()
    {
        if (!IsLoaded) return;
        if (currentSelection is uint entityId && W.EntityExists(entityId))
            DisplayEntityComponents(entityId);
    }

    // Add this method to handle asset selection
    private void OnSelectedObject(object? selection)
    {
        if (selection == null)
        {
            CreateWorldEditor(WorldManager.CurrentWorld);
            return;
        }

        if (Selection.SelectedType == SelectionType.Entity && selection is uint entityId) LoadEntityComponents(entityId);
        else if (Selection.SelectedType == SelectionType.Asset && selection is string assetId) DisplayAssetProperties(assetId);
        else if (selection is AssetMetadata assetMeta) DisplayAssetProperties(assetMeta.ID);
        else CreateWorldEditor(WorldManager.CurrentWorld);
    }

    private static TabItem CreateWorldTab(string title, out StackPanel content)
    {
        content = new StackPanel
        {
            Margin = new Thickness(0, 4, 0, 4),
            Background = EditorColor.FromRGB(34, 34, 34),
        };
        ScrollViewer scrollViewer = new ScrollViewer
        {
            Content = content,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = EditorColor.FromRGB(34, 34, 34),
        };
        return new TabItem { Header = title, Content = scrollViewer };
    }

    /// <summary>
    /// Gets all active properties windows.
    /// </summary>
    public static List<PropertiesWindow?> GetCurrentWindows()
    {
        ValidatePropertiesWindows();
        return currentWindows;
    }

    #region addComponentMenu

    private StackPanel CreateAddComponentMenu()
    {
        TextBox searchBox = new()
        {
            Classes = { "field-editor" },
            InnerLeftContent = new MaterialIcon { Kind = MaterialIconKind.Search, 
                Foreground = EditorColor.FromRGB(128, 128, 128), Margin = new Thickness(6, 0, 0, 0), Width = 12, Height = 12 },
            PlaceholderText = "Search Components...",
            MinWidth = 240,
        };

        StackPanel compListPanel = new();
        ScrollViewer scroll = new() { Content = compListPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 200 };

        List<Type> componentTypes = GetComponentTypes();
        PopulateComponentList(compListPanel, componentTypes, "");
        searchBox.TextChanged += (_, _) => PopulateComponentList(compListPanel, componentTypes, searchBox.Text ?? "");

        return new StackPanel { Spacing = 1, Children = { searchBox, scroll } };
    }

    private void PopulateComponentList(StackPanel compListPanel, List<Type> componentTypes, string searchText)
    {
        compListPanel.Children.Clear();
        string searchLower = searchText.ToLowerInvariant().Replace(" ", "");
        bool hasFilter = !string.IsNullOrWhiteSpace(searchText);

        if (currentSelection is uint curEntityId)
        {
            // Custom post-process components are added from the PostProcessing
            // inspector's "Add Effect" menu, which keeps them grouped and ordered
            // instead of scattering them through the generic component list. Only hide
            // them when that merged editor is actually available, so a failed custom
            // editor cannot make effects impossible to add.
            bool mergedPostProcessEditor =
                ComponentEditorRegistry.TryGet(typeof(PostProcessing), out _);

            foreach (Type compType in componentTypes)
            {
                if (mergedPostProcessEditor &&
                    CustomPostProcessRegistry.IsCustomPostProcessComponent(compType))
                {
                    continue;
                }

                string displayName = FormatComponentName(compType.Name);
                if (hasFilter && !(compType.Name + " " + displayName).Contains(searchLower, StringComparison.InvariantCultureIgnoreCase)) continue;

                Button compTypeButton = new() { Classes = { "menu-btn" }, Content = displayName, MinWidth = 240, Tag = compType };
                compTypeButton.Click += (sender, _) =>
                {
                    if (sender is not Button { Tag: Type type } || curEntityId == uint.MaxValue) return;
                    if (W.HasComponent(curEntityId, type)) return;
                    if (Activator.CreateInstance(type) is IComponent instance)
                    {
                        UndoManager.Execute(new AddComponentCommand(curEntityId, instance));
                        LoadEntityComponents(curEntityId);
                    }
                    else Debug.Warning($"Failed to add component of type {type.Name}");
                };
                compListPanel.Children.Add(compTypeButton);
            }
        }

        if (compListPanel.Children.Count == 0)
            compListPanel.Children.Add(new TextBlock { Text = "No components found", FontSize = 11, 
                Foreground = EditorColor.FromRGB(148, 148, 148), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 20, 0, 20) });
    }

    private static string FormatComponentName(string name)
    {
        string formatted = "";
        for (int i = 0; i < name.Length - 1; i++)
        {
            formatted += name[i];
            if (char.IsLower(name[i]) && char.IsUpper(name[i + 1])) formatted += ' ';
        }
        formatted += name[^1];
        return formatted.Replace("SDF", "SDF ");
    }

    private static List<Type> GetComponentTypes()
    {
        List<Type> componentTypes = [];
        HashSet<string> seen = new(StringComparer.Ordinal);

        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic) continue;

            Type[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex)
            {
                types = [.. ex.Types.Where(t => t != null).Cast<Type>()];
                Debug.Warning($"Could not load some component types from {assembly.FullName}");
            }
            catch (Exception ex)
            {
                Debug.Warning($"Error loading component types from {assembly.FullName}", ex);
                continue;
            }

            foreach (Type t in types)
            {
                if (!typeof(IComponent).IsAssignableFrom(t)) continue;
                if (t.IsAbstract || t.IsInterface || t == typeof(IComponent)) continue;

                string? fullName = t.FullName;
                if (fullName == null || !seen.Add(fullName)) continue;

                componentTypes.Add(t);
            }
        }
        return componentTypes;
    }

    #endregion
    #region routing

    /// <summary>
    /// Load properties for an entity.
    /// </summary>
    /// <param name="entityId">Entity ID to pull component data from</param>
    public static void LoadEntityComponents(uint entityId)
    {
        LastSelected = entityId;
        ValidatePropertiesWindows();
        foreach (PropertiesWindow? window in currentWindows) Dispatcher.UIThread.Post(() => window!.DisplayEntityComponents(entityId));
    }

    /// <summary>
    /// Load properties for a world.
    /// </summary>
    /// <param name="world">World to pull data from</param>
    public static void LoadWorldData(World? world)
    {
        LastSelected = uint.MaxValue;
        ValidatePropertiesWindows();
        foreach (PropertiesWindow? window in currentWindows) Dispatcher.UIThread.Post(() => window!.CreateWorldEditor(world));
    }

    private static void ValidatePropertiesWindows()
    {
        foreach (PropertiesWindow? window in currentWindows.ToArray())
            if (window == null || !window.IsLoaded) currentWindows.Remove(window);
    }

    private bool DisplayEntityComponents(uint entityId)
    {
        if (WorldManager.CurrentWorld == null || !W.EntityExists(entityId))
        {
            Debug.Warning("Could not load entity, world is null or entity does not exist");
            return false;
        }

        StopRenderInfoRefresh();
        worldTabs.IsVisible = false;
        scrollViewer.IsVisible = true;

        PropertiesRefreshSystem.OnEntitySelected(entityId);
        // Drop the previous panel's preview images (native Skia memory) before the cards
        // that reference them are discarded.
        ReleasePreviewBitmaps();
        propertiesPanel.Children.Clear();
        componentFieldPanels.Clear();

        string entityName = W.TryGetEntityName(entityId);
        headerText.Text = string.IsNullOrEmpty(entityName) ? $"Entity_{entityId}" : entityName;
        currentSelection = entityId;

        // Custom post-process components are drawn inside the PostProcessing card as
        // one ordered effect list, so suppress their standalone cards. If the entity
        // has no PostProcessing component (or its custom editor failed to load), they
        // stay visible as ordinary components and the renderer still ignores them.
        bool mergeCustomPostEffects =
            W.HasComponent(entityId, typeof(PostProcessing)) &&
            ComponentEditorRegistry.TryGet(typeof(PostProcessing), out _);

        foreach (IComponent component in W.GetAllComponents(entityId))
        {
            Type componentType = component.GetType();
            if (mergeCustomPostEffects && CustomPostProcessRegistry.IsCustomPostProcessComponent(componentType))
                continue;

            CreateComponentEditor(propertiesPanel, componentType, component, entityId);
        }
        return true;
    }

    /// <summary>
    /// Displays properties for a selected asset. The layout adapts to the asset
    /// type: textures get a preview and dimensions read from the file header
    /// (no full decode); scripts get compilation diagnostics and a source
    /// preview; other types fall back to metadata-only display.
    /// </summary>
    private async void DisplayAssetProperties(string assetId)
    {
        StopRenderInfoRefresh();
        worldTabs.IsVisible = false;
        scrollViewer.IsVisible = true;

        ReleasePreviewBitmaps();
        propertiesPanel.Children.Clear();
        componentFieldPanels.Clear();

        AssetMetadata? metadata = AssetDatabase.GetAssetMetadataByID(assetId);
        if (metadata == null)
        {
            headerText.Text = "Unknown Asset";
            return;
        }

        Asset? loadedAsset = ProjectManager.AssetManager?.Get(metadata.ID);
        bool isLoaded = loadedAsset != null && loadedAsset.IsLoaded;
        string? fullPath = AssetDatabase.GetAssetFullPath(metadata.ID);

        string assetName = Path.GetFileNameWithoutExtension(metadata.FileName);
        headerText.Text = $"{assetName} (Asset)";

        StackPanel assetPanel = new() { Margin = new Thickness(8, 4, 4, 8) };

        // ---- Type-specific top section (preview, dimensions, etc.) -----------
        if (metadata.Type == AssetType.Texture)
            await BuildTextureSectionAsync(assetPanel, metadata, fullPath);

        // ---- Common metadata rows -------------------------------------------
        AddLoadStateRow(assetPanel, metadata, isLoaded);
        AddPropertyRow(assetPanel, "Type", metadata.Type.ToString());
        AddPropertyRow(assetPanel, "File Size", EditorUI.FormatFileSize(metadata.FileSize));
        AddPropertyRow(assetPanel, "GUID", metadata.ID);
        AddPathPropertyRow(assetPanel, fullPath, metadata.RelativePath);
        AddPropertyRow(assetPanel, "Last Modified", metadata.LastModified.ToString("g"));

        // ---- Type-specific settings panels ----------------------------------
        if (metadata.Type == AssetType.Texture)
            AddTextureSettingsPanel(assetPanel, metadata);
        else if (metadata.Type == AssetType.Script)
            AddScriptCompilationPanel(assetPanel, metadata, loadedAsset as ScriptAsset);

        // ---- Action buttons (per type) --------------------------------------
        AddAssetActionButtons(assetPanel, metadata, isLoaded, assetId);

        // ---- Card -----------------------------------------------------------
        StackPanel card = BuildCard(
            assetName,
            EditorUI.GetIconForAssetType(metadata.Type),
            assetPanel,
            onRemove: null);

        propertiesPanel.Children.Add(card);
        scrollViewer.ScrollToHome();
    }

    /// <summary>
    /// Builds the top section of a texture's properties panel: dimensions (read
    /// from the file header - no full decode) and a preview thumbnail.
    /// </summary>
    private async Task BuildTextureSectionAsync(StackPanel panel, AssetMetadata metadata, string? fullPath)
    {
        if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath))
        {
            AddPropertyRow(panel, "Source", "File missing");
            return;
        }

        // Header-only read for dimensions. This is fast even for very large images
        // because SKCodec parses the file header without decoding pixels.
        (int width, int height)? dims = TryReadImageDimensions(fullPath);
        if (dims.HasValue)
        {
            AddPropertyRow(panel, "Dimensions", $"{dims.Value.width} × {dims.Value.height}");

            // Informational mip level count. The render pipeline computes the
            // actual count from these dimensions and the MaxMipmap setting, but
            // showing what's expected here is useful.
            int naturalMax = (int)math.floor(math.log2(math.max(dims.Value.width, dims.Value.height))) + 1;
            int effective = metadata.CustomProperties != null
                && metadata.CustomProperties.TryGetValue("MaxMipmap", out object? m)
                && int.TryParse(m.ToString(), out int mip)
                    ? math.clamp(mip, 1, naturalMax)
                    : naturalMax;
            AddPropertyRow(panel, "Mip Levels", $"{effective} of {naturalMax} possible");
        }

        // Preview with loading indicator
        StackPanel loadingPanel = new()
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 8),
        };
        loadingPanel.Children.Add(new TextBlock
        {
            Text = "Loading preview...",
            FontSize = 12,
            Foreground = Brushes.Gray,
            VerticalAlignment = VerticalAlignment.Center,
        });
        panel.Children.Add(loadingPanel);

        try
        {
            Bitmap? preview = await LoadTexturePreviewAsync(fullPath);

            // If the panel was rebuilt while we were decoding (user selected a
            // different asset), our loading indicator is no longer a child of this
            // panel and the preview is no longer needed - release it.
            int idx = panel.Children.IndexOf(loadingPanel);
            if (idx < 0)
            {
                preview?.Dispose();
                return;
            }

            if (preview != null)
            {
                previewBitmaps.Add(preview);
                panel.Children.RemoveAt(idx);
                AddTexturePreview(panel, preview, metadata);
            }
            else
            {
                loadingPanel.Children.Clear();
                loadingPanel.Children.Add(new TextBlock
                {
                    Text = "Failed to load preview",
                    FontSize = 12,
                    Foreground = EditorColor.FromRGB(200, 80, 80),
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
        }
        catch (Exception ex)
        {
            Debug.Error($"Failed to load texture preview: {ex.Message}");
            loadingPanel.Children.Clear();
            loadingPanel.Children.Add(new TextBlock
            {
                Text = "Error loading preview",
                FontSize = 12,
                Foreground = EditorColor.FromRGB(200, 80, 80),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
    }

    /// <summary>
    /// Reads the pixel dimensions of an image without decoding its pixels. Uses
    /// SKCodec, which parses only the file header - orders of magnitude faster
    /// than a full SKBitmap decode for large textures.
    /// </summary>
    private static (int Width, int Height)? TryReadImageDimensions(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            using SKCodec? codec = SKCodec.Create(stream);
            if (codec == null) return null;
            return (codec.Info.Width, codec.Info.Height);
        }
        catch (Exception ex)
        {
            Debug.Warning($"Failed to read image dimensions for {Path.GetFileName(path)}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Adds the load-state indicator. "Loaded" has a different meaning per type:
    /// for scripts it means the source text is resident in memory (needed for
    /// the compiler); for textures it means the asset is registered with the
    /// asset manager and available to the pipeline's decode-on-demand path; for
    /// other types it reflects whatever their LoadAsync populated.
    /// </summary>
    private static void AddLoadStateRow(StackPanel panel, AssetMetadata metadata, bool isLoaded)
    {
        string value;
        IBrush valueColor;

        if (!isLoaded)
        {
            value = "Unloaded";
            valueColor = Brushes.Gray;
        }
        else
        {
            // Textures don't hold pixel data in memory, so "Loaded" is misleading -
            // "Ready" conveys that the asset is prepared for use.
            value = metadata.Type == AssetType.Texture ? "Ready" : "Loaded";
            valueColor = new SolidColorBrush(Color.FromRgb(76, 175, 80));
        }

        DockPanel row = new() { Margin = new Thickness(0, 4, 0, 8) };
        TextBlock label = new()
        {
            Text = "State:",
            FontSize = 11,
            Foreground = EditorColor.FromRGB(180, 180, 180),
            MinWidth = 100,
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(label, Dock.Left);

        TextBlock val = new()
        {
            Text = value,
            FontSize = 11,
            Foreground = valueColor,
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(val, Dock.Left);

        row.Children.Add(label);
        row.Children.Add(val);
        panel.Children.Add(row);
    }

    /// <summary>
    /// Adds type-appropriate action buttons. Textures get a single "Reload
    /// Textures" button that triggers a full buffer rebuild - per-texture reimport
    /// is no longer supported now that the pixel cache is gone. Other asset types
    /// get the classic Load/Unload pair that manipulates AssetManager state.
    /// </summary>
    private void AddAssetActionButtons(StackPanel panel, AssetMetadata metadata, bool isLoaded, string assetId)
    {
        if (ProjectManager.AssetManager == null) return;

        StackPanel actions = new()
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 4),
        };

        if (metadata.Type == AssetType.Texture)
        {
            Button reloadButton = new()
            {
                Content = "Reload Textures",
                FontSize = 12,
                Padding = new Thickness(12, 6),
                Background = EditorColor.FromRGB(40, 40, 60),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(4),
            };
            ToolTip.SetTip(reloadButton,
                "Rebuilds the texture buffer. Because textures are decoded on demand "
              + "and not cached, this reimports all textures, not just this one.");
            reloadButton.Click += (_, _) =>
            {
                TextureSystem.MarkDirty();
                Debug.Info("Texture System: Reload requested from properties panel");
            };
            actions.Children.Add(reloadButton);
        }
        else if (isLoaded)
        {
            Button unloadButton = new()
            {
                Content = "Unload Asset",
                FontSize = 12,
                Padding = new Thickness(12, 6),
                Background = EditorColor.FromRGB(60, 40, 40),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(4),
            };
            unloadButton.Click += (_, _) =>
            {
                ProjectManager.AssetManager!.UnloadAsset(assetId);
                DisplayAssetProperties(assetId);
            };
            actions.Children.Add(unloadButton);
        }
        else
        {
            Button loadButton = new()
            {
                Content = "Load Asset",
                FontSize = 12,
                Padding = new Thickness(12, 6),
                Background = EditorColor.FromRGB(40, 40, 40),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(4),
            };
            loadButton.Click += async (_, _) =>
            {
                loadButton.Content = "Loading...";
                loadButton.IsEnabled = false;

                Asset? loaded = metadata.Type switch
                {
                    AssetType.Script => await ProjectManager.AssetManager!.LoadAssetAsync<ScriptAsset>(assetId),
                    AssetType.SDF => await ProjectManager.AssetManager!.LoadAssetAsync<SDFAsset>(assetId),
                    AssetType.Material => await ProjectManager.AssetManager!.LoadAssetAsync<MaterialAsset>(assetId),
                    AssetType.Audio => await ProjectManager.AssetManager!.LoadAssetAsync<AudioAsset>(assetId),
                    AssetType.Texture => await ProjectManager.AssetManager!.LoadAssetAsync<TextureAsset>(assetId),
                    AssetType.Font => await ProjectManager.AssetManager!.LoadAssetAsync<FontAsset>(assetId),
                    _ => await ProjectManager.AssetManager!.LoadAssetAsync<Asset>(assetId),
                };

                if (loaded != null && loaded.IsLoaded) DisplayAssetProperties(assetId);
                else
                {
                    loadButton.Content = "Load Failed";
                    loadButton.Background = EditorColor.FromRGB(80, 30, 30);
                    loadButton.IsEnabled = true;
                }
            };
            actions.Children.Add(loadButton);
        }

        if (actions.Children.Count > 0) panel.Children.Add(actions);
    }

    #endregion
    #region worldEditor

    /// <summary>
    /// Builds the editor view when nothing is selected.
    /// </summary>
    /// <param name="curWorld">World to pull data from</param>
    public void CreateWorldEditor(World? curWorld)
    {
        LastSelected = uint.MaxValue;
        currentSelection = null;
        componentFieldPanels.Clear();
        StopRenderInfoRefresh();

        scrollViewer.IsVisible = false;
        worldTabs.IsVisible = true;
        headerText.Text = curWorld?.Name ?? "World";

        statsPanel.Children.Clear();
        environmentPanel.Children.Clear();
        renderingPanel.Children.Clear();
        if (curWorld == null) return;

        BuildStatsTab(curWorld);
        BuildEnvironmentTab();
        BuildRenderingTab();
        StartRenderInfoRefresh();
    }

    private void BuildStatsTab(World curWorld)
    {
        StackPanel fields = new() { Margin = new Thickness(8, 4, 4, 8) };
        fields.Children.Add(new TextBlock { Text = $"Entities: {curWorld.entities.Count}", FontSize = 12, 
            Foreground = EditorColor.FromRGB(200, 200, 200) });
        fields.Children.Add(new TextBlock { Text = $"Next Entity ID: {curWorld.NextEntityId}", FontSize = 12, 
            Foreground = EditorColor.FromRGB(200, 200, 200) });
        statsPanel.Children.Add(BuildCard(curWorld.Name, MaterialIconKind.World, fields));
    }

    private void BuildEnvironmentTab()
    {
        foreach (var (entityId, env) in W.QueryData<Environment>())
            CreateComponentEditor(environmentPanel, typeof(Environment), env, entityId, 
                CardTitleFor("Environment", entityId), allowRemove: false);
        foreach (var (entityId, fog) in W.QueryData<VolumetricFog>())
            CreateComponentEditor(environmentPanel, typeof(VolumetricFog), fog, entityId, 
                CardTitleFor("Volumetric Fog", entityId), allowRemove: false);
        foreach (var (entityId, sun) in W.QueryData<DirectionalLight>())
            CreateComponentEditor(environmentPanel, typeof(DirectionalLight), sun, entityId, 
                CardTitleFor("Directional Light", entityId), allowRemove: false);
        foreach (var (entityId, point) in W.QueryData<PointLight>())
            CreateComponentEditor(environmentPanel, typeof(PointLight), point, entityId, 
                CardTitleFor("Point Light", entityId), allowRemove: false);
        foreach (var (entityId, area) in W.QueryData<AreaLight>())
            CreateComponentEditor(environmentPanel, typeof(AreaLight), area, entityId, 
                CardTitleFor("Area Light", entityId), allowRemove: false);

        if (environmentPanel.Children.Count == 0)
            environmentPanel.Children.Add(new TextBlock { Text = "No environment or lighting components in this world.", 
                Foreground = Brushes.Gray, FontStyle = FontStyle.Italic, Margin = new Thickness(8) });
    }

    private void BuildRenderingTab()
    {
        renderingPanel.Children.Add(BuildRenderInfoCard());
        foreach (var (entityId, _, cam) in W.QueryData<Transform, Camera>())
        {
            if (entityId == EditorCamera.EditorCameraId) continue;
            CreateComponentEditor(renderingPanel, typeof(Camera), cam, entityId, CardTitleFor("Camera", entityId), allowRemove: false);
            break; // Use first non-editor camera
        }
    }

    private static string CardTitleFor(string componentLabel, uint entityId)
    {
        string name = W.TryGetEntityName(entityId);
        return string.IsNullOrEmpty(name) ? $"{componentLabel} - Entity_{entityId}" : $"{componentLabel} - {name}";
    }

    private StackPanel BuildRenderInfoCard()
    {
        StackPanel fields = new() { Margin = new Thickness(8, 4, 4, 8), Spacing = 2 };
        renderInfoTextureText = new TextBlock { FontSize = 12, Foreground = EditorColor.FromRGB(200, 200, 200) };
        renderInfoSdfText = new TextBlock { FontSize = 12, Foreground = EditorColor.FromRGB(200, 200, 200) };
        renderInfoLightText = new TextBlock { FontSize = 12, Foreground = EditorColor.FromRGB(200, 200, 200) };
        fields.Children.Add(renderInfoTextureText);
        fields.Children.Add(renderInfoSdfText);
        fields.Children.Add(renderInfoLightText);
        RefreshRenderInfoLabels();
        return BuildCard("Render System Info", MaterialIconKind.ChartBoxOutline, fields);
    }

    private void RefreshRenderInfoLabels()
    {
        int texCount = TextureSystem.LastLoadedTextureCount;
        int texPixels = TextureSystem.LastLoadedTextureBufferSize;
        long totalBytes = texPixels * 4;
        string bytesText = EditorUI.FormatFileSize(totalBytes, 1);
        renderInfoTextureText?.Text = $"Textures: {texCount} ({texPixels:N0} px) ({bytesText})";
        renderInfoSdfText?.Text = $"SDF Objects: {SDFRenderSystem.PreparedSDFObjectsDTO.Length}";
        renderInfoLightText?.Text = $"Lights: {SDFRenderSystem.PreparedLightsDTO.Length}";
    }

    private void StartRenderInfoRefresh()
    {
        renderInfoRefreshTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        renderInfoRefreshTimer.Tick -= RenderInfoRefreshTimer_Tick;
        renderInfoRefreshTimer.Tick += RenderInfoRefreshTimer_Tick;
        renderInfoRefreshTimer.Start();
    }

    private void RenderInfoRefreshTimer_Tick(object? sender, EventArgs e) => RefreshRenderInfoLabels();
    private void StopRenderInfoRefresh() => renderInfoRefreshTimer?.Stop();

    #endregion
    #region componentCards

    /// <summary>
    /// Builds a foldout card for a component and registers its field panel so
    /// "Reset to Default" (and any other targeted refresh) can rebuild it later.
    /// </summary>
    private void CreateComponentEditor(StackPanel targetPanel, Type compType, IComponent instance,
        uint entityId, string? cardTitle = null, bool allowRemove = true)
    {
        Control content;
        bool hasCustomEditor =
            ComponentEditorRegistry.TryGet(compType, out IComponentEditor? customEditor) &&
            customEditor is not null;

        if (hasCustomEditor)
        {
            ComponentEditorContext context = new(this, instance, entityId);
            try
            {
                content = customEditor!.BuildEditor(context);
            }
            catch (Exception ex)
            {
                Debug.Error($"Custom editor for {compType.Name} failed; using the default fields", ex);
                content = BuildDefaultFieldsPanel(compType, instance, entityId);
                hasCustomEditor = false;
            }
        }
        else
        {
            content = BuildDefaultFieldsPanel(compType, instance, entityId);
        }

        // Only default field panels can be rebuilt in place by RefreshComponent. A
        // custom editor owns its whole card and is rebuilt from the world instead.
        if (!hasCustomEditor && content is StackPanel fieldsPanel)
            componentFieldPanels[(entityId, compType)] = fieldsPanel;

        Action? onRemove = allowRemove ? () =>
        {
            IComponent? comp = WorldManager.CurrentWorld?.GetComponent(entityId, compType);
            if (comp != null) UndoManager.Execute(new RemoveComponentCommand(entityId, compType, comp));
            componentFieldPanels.Remove((entityId, compType));
            string key = $"{compType.Name}_{entityId}";
            lock (stateLock) { cardExpandedState.Remove(key); }
            LoadEntityComponents(entityId);
        }
        : null;

        // Use a consistent key format
        string cardKey = $"{compType.Name}_{entityId}";
        targetPanel.Children.Add(BuildCard(
            cardTitle ?? compType.Name,
            MaterialIconKind.DataMatrixScan,
            content,
            onRemove,
            cardKey));
    }

    private StackPanel BuildDefaultFieldsPanel(Type compType, IComponent instance, uint entityId)
    {
        StackPanel fieldsPanel = new() { Margin = new Thickness(8, 4, 4, 8) };
        AddFieldsToPanel(fieldsPanel, GetEditableFields(compType), instance, entityId,
            () => RefreshComponent(entityId, compType));
        return fieldsPanel;
    }

    /// <summary>
    /// Builds a field list with <see cref="FoldoutAttribute"/> groups. Shared by the default
    /// component inspector and custom component editors so both present the same groups.
    /// </summary>
    private void AddFieldsToPanel(
        StackPanel panel,
        IEnumerable<FieldInfo> fields,
        IComponent component,
        uint entityId,
        Action onReset)
    {
        StackPanel? groupContent = null;
        string groupTitle = string.Empty;
        string groupKey = string.Empty;
        bool groupExpanded = false;
        int groupIndex = 0;

        void CloseGroup()
        {
            if (groupContent is null) return;

            if (groupContent.Children.Count > 0)
            {
                panel.Children.Add(BuildCard(
                    groupTitle,
                    MaterialIconKind.Tune,
                    groupContent,
                    cardKey: groupKey,
                    defaultExpanded: groupExpanded,
                    compact: true));
            }

            groupContent = null;
            groupTitle = string.Empty;
            groupKey = string.Empty;
            groupExpanded = false;
        }

        foreach (FieldInfo field in fields)
        {
            FoldoutAttribute? foldout = field.GetCustomAttribute<FoldoutAttribute>();
            if (foldout != null)
            {
                // A new foldout closes any group still open; groups do not nest.
                CloseGroup();
                groupContent = new StackPanel { Spacing = 1 };
                groupTitle = ResolveFoldoutTitle(field, foldout);
                groupExpanded = foldout.Expanded;
                groupKey = $"Foldout_{component.GetType().Name}_{entityId}_{groupIndex++}_{groupTitle}";
            }

            Control? fieldEditor = CreateFieldEditor(field, component, entityId, onReset);
            if (fieldEditor != null)
            {
                if (groupContent is not null) groupContent.Children.Add(fieldEditor);
                else panel.Children.Add(fieldEditor);
            }

            if (field.GetCustomAttribute<EndFoldoutAttribute>() != null)
                CloseGroup();
        }

        CloseGroup();
    }

    private static string ResolveFoldoutTitle(FieldInfo field, FoldoutAttribute foldout)
    {
        if (!string.IsNullOrWhiteSpace(foldout.Title)) return foldout.Title!;

        HeaderAttribute? header = field.GetCustomAttribute<HeaderAttribute>();
        if (header != null && !string.IsNullOrWhiteSpace(header.Header)) return header.Header;

        DisplayNameAttribute? displayName = field.GetCustomAttribute<DisplayNameAttribute>();
        if (displayName != null && !string.IsNullOrWhiteSpace(displayName.Name)) return displayName.Name;

        return Thread.CurrentThread.CurrentCulture.TextInfo.ToTitleCase(
            FormattedFieldRegex().Replace(field.Name, "$1 $2"));
    }

    /// <summary>
    /// Custom-editor entry point for the same foldout-aware field list used by the default
    /// component inspector.
    /// </summary>
    internal Control BuildFieldGroupsForCustomEditor(
        IReadOnlyList<FieldInfo> fields,
        IComponent component,
        uint entityId)
    {
        StackPanel panel = new() { Spacing = 1 };
        AddFieldsToPanel(panel, fields, component, entityId, () => LoadEntityComponents(entityId));
        return panel;
    }

    /// <summary>
    /// Builds the default reflection-based field list for a component. Used by inspector
    /// previews and tests that need the normal component path without a selected entity.
    /// </summary>
    internal Control BuildDefaultFieldGroups(IComponent component, uint entityId)
    {
        StackPanel panel = new() { Spacing = 1 };
        AddFieldsToPanel(panel, GetEditableFields(component.GetType()), component, entityId, () => { });
        return panel;
    }

    /// <summary>
    /// Returns true if a field carries any of the attributes our inspector
    /// understands. Used to decide whether to surface a private field in the
    /// editor (public fields are always shown).
    /// </summary>
    private static bool HasEditorAttribute(FieldInfo field) =>
        field.GetCustomAttribute<RangeAttribute>() != null ||
        field.GetCustomAttribute<MinAttribute>() != null ||
        field.GetCustomAttribute<MaxAttribute>() != null ||
        field.GetCustomAttribute<ColorAttribute>() != null ||
        field.GetCustomAttribute<RotationAttribute>() != null ||
        field.GetCustomAttribute<TooltipAttribute>() != null ||
        field.GetCustomAttribute<HeaderAttribute>() != null ||
        field.GetCustomAttribute<FoldoutAttribute>() != null ||
        field.GetCustomAttribute<EndFoldoutAttribute>() != null ||
        field.GetCustomAttribute<SpaceAttribute>() != null ||
        field.GetCustomAttribute<MultilineAttribute>() != null;

    /// <summary>
    /// A card returned by <see cref="BuildCard"/> that can be expanded or collapsed from
    /// code. The header click and the automated inspector test both use this same path.
    /// </summary>
    internal sealed class CardPanel : StackPanel
    {
        internal string Title { get; init; } = string.Empty;
        internal Border HeaderBorder { get; init; } = null!;
        internal DockPanel HeaderPanel { get; init; } = null!;
        internal Border ContentBorder { get; init; } = null!;
        internal Border? SeparatorBorder { get; init; }
        internal Action<bool>? SetExpandedAction { get; init; }

        /// <summary>Expands or collapses the card and persists the new state.</summary>
        public void SetExpanded(bool expanded) => SetExpandedAction?.Invoke(expanded);
    }

    /// <summary>
    /// Builds a collapsible card. Used for component editors and for the World-view info cards.
    /// </summary>
    private CardPanel BuildCard(string title, MaterialIconKind icon, Control content,
        Action? onRemove = null, string? cardKey = null, bool defaultExpanded = true,
        bool compact = false)
    {
        // Use the cardKey or generate one from the title and current selection
        string key = cardKey ?? $"{title}_{currentSelection ?? "world"}";

        // Get saved state or fall back to the caller's default
        bool expanded;
        lock (stateLock)
        {
            expanded = !cardExpandedState.TryGetValue(key, out bool state) ? defaultExpanded : state;
        }

        Border headerBorder = new()
        {
            BorderThickness = compact ? new Thickness(0, 0, 1, 0) : new Thickness(0, 0, 1, 1),
            BorderBrush = compact ? EditorColor.FromRGB(10, 10, 10) : EditorColor.FromRGB(17, 17, 17),
            Background = compact ? EditorColor.FromRGB(26, 26, 26) : EditorColor.FromRGB(44, 44, 44),
            CornerRadius = new CornerRadius(4, 4, 0, 0),
            Margin = compact ? new Thickness(0, 6, 0, 0) : new Thickness(4, 8, 12, 0),
            Padding = new Thickness(4, 4),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        DockPanel headerPanel = new();
        MaterialIcon? headerCompIcon = null;
        if (!compact)
        {
            headerCompIcon = new MaterialIcon
            {
                Kind = icon,
                Width = 16,
                Height = 16,
                Margin = new Thickness(6, 2, 6, 2),
                Foreground = EditorColor.FromRGB(148, 148, 148),
                VerticalAlignment = VerticalAlignment.Center,
            };
        }
        TextBlock titleText = new()
        {
            Text = title,
            FontSize = 14,
            Foreground = compact ? EditorColor.FromRGB(205, 205, 205) : EditorColor.FromRGB(200, 200, 200),
            VerticalAlignment = VerticalAlignment.Center,
        };
        MaterialIcon chevronIcon = new()
        {
            Kind = expanded ? MaterialIconKind.ChevronDown : MaterialIconKind.ChevronRight,
            Width = 16,
            Height = 16,
            Foreground = EditorColor.FromRGB(148, 148, 148),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 4, 0),
        };

        DockPanel.SetDock(titleText, Dock.Left);
        DockPanel.SetDock(chevronIcon, Dock.Left);
        headerPanel.Children.Add(chevronIcon);
        if (headerCompIcon != null)
        {
            DockPanel.SetDock(headerCompIcon, Dock.Left);
            headerPanel.Children.Add(headerCompIcon);
        }
        headerPanel.Children.Add(titleText);

        if (onRemove != null)
        {
            Button removeButton = new()
            {
                Classes = { "icon-btn" },
                Content = new MaterialIcon { Kind = MaterialIconKind.Close },
                HorizontalAlignment = HorizontalAlignment.Right
            };
            removeButton.Click += (_, _) => onRemove();
            DockPanel.SetDock(removeButton, Dock.Right);
            headerPanel.Children.Add(removeButton);
        }
        headerBorder.Child = headerPanel;

        Border contentBorder = new()
        {
            BorderThickness = new Thickness(0, 0, 1, 1),
            BorderBrush = compact ? EditorColor.FromRGB(6, 6, 6) : EditorColor.FromRGB(10, 10, 10),
            Background = compact ? EditorColor.FromRGB(12, 12, 12) : EditorColor.FromRGB(20, 20, 20),
            CornerRadius = new CornerRadius(0, 0, 4, 4),
            Margin = compact ? new Thickness(0, 0, 0, 0) : new Thickness(4, 0, 12, 0),
            Padding = compact ? new Thickness(6, 2, 2, 2) : new Thickness(8, 4, 4, 4),
            Child = content,
            IsVisible = expanded,
        };
        contentBorder.PointerEntered += (_, _) =>
        {
            contentBorder.BorderThickness = new Thickness(0, 0, 2, 2);
            contentBorder.BorderBrush = compact ? EditorColor.FromRGB(8, 8, 8) : EditorColor.FromRGB(12, 12, 12);
            contentBorder.Background = compact ? EditorColor.FromRGB(16, 16, 16) : EditorColor.FromRGB(24, 24, 24);
        };
        contentBorder.PointerExited += (_, _) =>
        {
            contentBorder.BorderThickness = new Thickness(0, 0, 1, 1);
            contentBorder.BorderBrush = compact ? EditorColor.FromRGB(6, 6, 6) : EditorColor.FromRGB(10, 10, 10);
            contentBorder.Background = compact ? EditorColor.FromRGB(12, 12, 12) : EditorColor.FromRGB(20, 20, 20);
        };

        // Compact foldouts get an extra-dark rule between the header and their settings,
        // so the group boundary stays legible after the header is darkened.
        Border? separatorBorder = compact
            ? new Border
            {
                Height = 1,
                Background = EditorColor.FromRGB(3, 3, 3),
                IsVisible = expanded,
            }
            : null;

        void ApplyExpanded(bool value, bool persist)
        {
            expanded = value;
            contentBorder.IsVisible = expanded;
            if (separatorBorder != null) separatorBorder.IsVisible = expanded;
            chevronIcon.Kind = expanded ? MaterialIconKind.ChevronDown : MaterialIconKind.ChevronRight;
            headerBorder.CornerRadius = expanded ? new CornerRadius(4, 4, 0, 0) : new CornerRadius(4, 4, 4, 4);

            if (persist)
            {
                lock (stateLock)
                {
                    cardExpandedState[key] = expanded;
                }
            }
        }

        ApplyExpanded(expanded, persist: false);
        headerBorder.Tapped += (_, _) => ApplyExpanded(!expanded, persist: true);

        CardPanel card = new()
        {
            Title = title,
            HeaderBorder = headerBorder,
            HeaderPanel = headerPanel,
            ContentBorder = contentBorder,
            SeparatorBorder = separatorBorder,
            SetExpandedAction = value => ApplyExpanded(value, persist: true),
        };
        card.Children.Add(headerBorder);
        if (separatorBorder != null) card.Children.Add(separatorBorder);
        card.Children.Add(contentBorder);
        return card;
    }

    /// <summary>
    /// Rebuilds a single component's field editors from a fresh component instance.
    /// </summary>
    public void RefreshComponent(uint entityId, Type compType)
    {
        if (WorldManager.CurrentWorld == null || !W.EntityExists(entityId)) return;

        // A custom editor is not a plain field panel; rebuild the entity so it can
        // re-query the world and recreate its own layout.
        if (ComponentEditorRegistry.TryGet(compType, out _))
        {
            LoadEntityComponents(entityId);
            return;
        }

        if (!componentFieldPanels.TryGetValue((entityId, compType), out StackPanel? fieldsPanel)) return;

        IComponent? fresh = W.GetAllComponents(entityId).FirstOrDefault(c => c.GetType() == compType);
        if (fresh == null) return;

        fieldsPanel.Children.Clear();
        AddFieldsToPanel(fieldsPanel, GetEditableFields(compType), fresh, entityId,
            () => RefreshComponent(entityId, compType));
    }

    /// <summary>
    /// Refreshes a component on the currently selected entity. Kept for external callers.
    /// </summary>
    /// <param name="compType">Component type to refresh</param>
    public void RefreshComponent(Type compType)
    {
        if (currentSelection is uint curEntityId) RefreshComponent(curEntityId, compType);
    }

    private static IEnumerable<FieldInfo> GetEditableFields(Type compType)
    {
        foreach (FieldInfo field in compType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        {
            if (field.GetCustomAttribute<HideInEditorAttribute>() != null) continue;
            if (!field.IsPublic && !HasEditorAttribute(field)) continue;
            if (field.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false)) continue;
            yield return field;
        }
    }

    #region customEditorBridge

    internal static IReadOnlyList<FieldInfo> GetEditableFieldsForCustomEditor(Type componentType)
        => [.. GetEditableFields(componentType)];

    internal Control? BuildFieldEditorForCustomEditor(FieldInfo field, IComponent component, uint entityId)
        => CreateFieldEditor(field, component, entityId, () => LoadEntityComponents(entityId));

    internal Control BuildCardForCustomEditor(string title, MaterialIconKind icon, Control content,
        Action? onRemove, string? cardKey)
        => BuildCard(title, icon, content, onRemove, cardKey);

    internal static void ApplyFieldEditForCustomEditor(uint entityId, IComponent component,
        FieldInfo field, object? value)
        => ApplyFieldEdit(entityId, component, field, value);

    #endregion
    #endregion
    #region fieldEditors

    /// <summary>
    /// Applies a property-panel edit and records it on the undo stack, so Ctrl+Z restores the
    /// previous value instead of undoing an older structural action.
    /// </summary>
    private static void ApplyFieldEdit(uint entityId, IComponent component, FieldInfo field, object? newValue)
    {
        object? oldValue = field.GetValue(component);
        if (Equals(oldValue, newValue)) return;

        // Update the panel's instance first so its bound editors stay in sync, then record the
        // change; ModifyFieldCommand.Do() re-applies the same value to the live component.
        field.SetValue(component, newValue);
        UndoManager.Execute(new ModifyFieldCommand(entityId, component.GetType(), field.Name, oldValue, newValue));
    }

    private static Control? CreateFieldEditor(FieldInfo field, IComponent component, uint entityId, Action onReset)
    {
        Type fieldType = field.FieldType;
        object? fieldValue = field.GetValue(component);

        float topMargin = field.GetCustomAttribute<SpaceAttribute>()?.Space ?? 0f;
        HeaderAttribute? headerAttr = field.GetCustomAttribute<HeaderAttribute>();

        // Label on the left, editor in a star column so it takes whatever width is left.
        // A horizontal StackPanel here measured its children with infinite width, which is
        // why narrow Properties windows used to clip fields instead of shrinking them.
        Grid fieldPanel = new()
        {
            MinHeight = 20,
            Margin = new Thickness(0, topMargin, 0, 0),
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(new GridLength(1, GridUnitType.Star)),
                new ColumnDefinition(GridLength.Auto),
            },
        };
        StackPanel superFieldPanel = new() { Orientation = Orientation.Vertical, MinHeight = 20, Margin = new Thickness(0, topMargin, 0, 0) };
        if (headerAttr != null)
        {
            fieldPanel.Margin = new Thickness(0);
            superFieldPanel.Children.Add(new TextBlock { Text = headerAttr.Header, FontSize = 14, 
                Foreground = Brushes.White, Margin = new Thickness(0, 12, 0, 6) });
            superFieldPanel.Children.Add(fieldPanel);
        }

        DisplayNameAttribute? displayNameAttr = field.GetCustomAttribute<DisplayNameAttribute>();
        string formattedFieldName = displayNameAttr?.Name
            ?? Thread.CurrentThread.CurrentCulture.TextInfo.ToTitleCase(FormattedFieldRegex().Replace(field.Name, "$1 $2"));
        TextBlock nameLabel = new() { Text = formattedFieldName, FontSize = 12, 
            Foreground = Brushes.LightGray, VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 150, TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 4, 0) };
        fieldPanel.Children.Add(nameLabel);

        // Never let the name take more than ~45% of the row: in a narrow pane the label
        // ellipsizes so the editor keeps enough room to actually show its value.
        fieldPanel.SizeChanged += (_, e) =>
        {
            nameLabel.MaxWidth = e.NewSize.Width > 0
                ? System.Math.Clamp(e.NewSize.Width * 0.45, 60, 160)
                : 150;
        };

        // Reset to default.
        object? defaultValue = GetDefaultFieldValue(component.GetType(), field.Name);
        ContextMenu fieldContextMenu = new();
        MenuItem resetMenuItem = new()
        {
            Header = "Reset to Default",
            Icon = new MaterialIcon { Kind = MaterialIconKind.Restore, Width = 16, Height = 16, 
                Foreground = EditorColor.FromRGB(200, 140, 120) },
            Foreground = Brushes.White,
        };
        resetMenuItem.Click += (_, _) =>
        {
            if (defaultValue == null) return;
            ApplyFieldEdit(entityId, component, field, defaultValue);
            onReset();
        };
        fieldContextMenu.Items.Add(resetMenuItem);

        // "Open Asset" - only meaningful for asset-reference fields
        bool isAssetRefField = fieldType == typeof(AssetRef) ||
            (fieldType.IsGenericType && fieldType.GetGenericTypeDefinition() == typeof(AssetRef<>));
        if (isAssetRefField)
        {
            MenuItem openAssetMenuItem = new()
            {
                Header = "Open Asset",
                Icon = new MaterialIcon
                {
                    Kind = MaterialIconKind.OpenInNew,
                    Width = 16,
                    Height = 16,
                    Foreground = EditorColor.FromRGB(140, 180, 220)
                },
                Foreground = Brushes.White,
            };
            openAssetMenuItem.Click += (_, _) =>
            {
                // Re-read the field rather than using the value captured when this editor was built
                object? liveValue = field.GetValue(component);
                string assetId = liveValue != null ? GetAssetId(liveValue) : "";
                if (string.IsNullOrEmpty(assetId) || AssetDatabase.GetAssetMetadataByID(assetId) == null) return;
                Selection.SelectAsset(assetId);
            };

            fieldContextMenu.Items.Add(new Separator());
            fieldContextMenu.Items.Add(openAssetMenuItem);

            // Enable/disable right before the menu shows, so it always reflects the live value
            fieldContextMenu.Opened += (_, _) =>
            {
                object? liveValue = field.GetValue(component);
                string assetId = liveValue != null ? GetAssetId(liveValue) : "";
                openAssetMenuItem.IsEnabled = !string.IsNullOrEmpty(assetId) && AssetDatabase.GetAssetMetadataByID(assetId) != null;
            };
        }
        fieldPanel.ContextMenu = fieldContextMenu;

        MinAttribute? minAttr = field.GetCustomAttribute<MinAttribute>();
        MaxAttribute? maxAttr = field.GetCustomAttribute<MaxAttribute>();
        RangeAttribute? rangeAttr = field.GetCustomAttribute<RangeAttribute>();

        Control editorControl = new();
        if (fieldType == typeof(Curve)) // Compact curve thumbnail that opens the curve editor
        {
            editorControl = CreateCurvePreviewField(field, component, entityId);
        }
        else if (fieldValue != null && fieldType == typeof(float)) // Float fields and sliders
        {
            float value = (float)fieldValue;
            float lo = minAttr?.Min ?? -2000000000f, hi = maxAttr?.Max ?? 2000000000f;
            if (rangeAttr != null)
            {
                NumericUpDown box = CreateFloatNumericBox(value, f => ApplyFieldEdit(entityId, component, field, f), false, lo, hi);
                editorControl = BuildSliderRow(CreateFloatSlider(value, rangeAttr.Min, rangeAttr.Max, f =>
                { ApplyFieldEdit(entityId, component, field, f); box.Value = (decimal)f; }), box);
            }
            else editorControl = CreateFloatNumericBox(value, f => ApplyFieldEdit(entityId, component, field, f), true, lo, hi);
        }
        else if (fieldValue != null && fieldType == typeof(int)) // Integer fields and sliders
        {
            int value = (int)fieldValue;
            int lo = minAttr != null ? (int)minAttr.Min : int.MinValue, hi = maxAttr != null ? (int)maxAttr.Max : int.MaxValue;
            if (rangeAttr != null)
            {
                NumericUpDown box = CreateIntegerNumericBox(value, f => ApplyFieldEdit(entityId, component, field, f), false, lo, hi);
                editorControl = BuildSliderRow(CreateIntegerSlider(value, (int)rangeAttr.Min, (int)rangeAttr.Max, i =>
                { ApplyFieldEdit(entityId, component, field, i); box.Value = i; }), box);
            }
            else editorControl = CreateIntegerNumericBox(value, f => ApplyFieldEdit(entityId, component, field, f), true, lo, hi);
        }
        else if (fieldValue != null && fieldType == typeof(string)) // Text fields
        {
            TextBox textBox = new() { Classes = { "field-editor" }, Text = (string)fieldValue, 
                AcceptsReturn = field.GetCustomAttribute<MultilineAttribute>() != null };
            textBox.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) 
                { ApplyFieldEdit(entityId, component, field, textBox.Text); } };
            editorControl = textBox;
        }
        else if (fieldValue != null && fieldType == typeof(bool)) // Toggle fields
        {
            CheckBox checkBox = new() { Classes = { "field-editor" }, IsChecked = (bool)fieldValue, IsDefault = false };
            checkBox.IsCheckedChanged += (_, _) => { ApplyFieldEdit(entityId, component, field, checkBox.IsChecked); };
            editorControl = checkBox;
        }
        else if (fieldValue != null && fieldType == typeof(float2)) // 2D vector fields
        {
            float2 state = (float2)fieldValue;
            editorControl = BuildAxisRow(["X", "Y"], [state.x, state.y], (axis, v) =>
            {
                if (axis == 0) state.x = v; else state.y = v;
                ApplyFieldEdit(entityId, component, field, state);
            }, out _);
        }
        else if (fieldValue != null && fieldType == typeof(float3)) // 3D vector fields and colors (no alpha)
        {
            float3 state = (float3)fieldValue;
            ColorAttribute? colorAttr = field.GetCustomAttribute<ColorAttribute>();

            // Can be color or vector field
            if (colorAttr != null) editorControl = CreateColorFieldEditorF3(field, component, entityId) ?? editorControl;
            else
            {
                editorControl = BuildAxisRow(["X", "Y", "Z"], [state.x, state.y, state.z], (axis, v) =>
                {
                    if (axis == 0) state.x = v; else if (axis == 1) state.y = v; else state.z = v;
                    ApplyFieldEdit(entityId, component, field, state);
                }, out _);
            }
        }
        else if (fieldValue != null && fieldType == typeof(float4)) // 4D vector fields and colors and quaternions
        {
            float4 state = (float4)fieldValue;
            ColorAttribute? colorAttr = field.GetCustomAttribute<ColorAttribute>();
            RotationAttribute? rotAttr = field.GetCustomAttribute<RotationAttribute>();

            // Can be color, rotation, or vector field
            if (colorAttr != null) editorControl = CreateColorFieldEditor(field, component, colorAttr, entityId) ?? editorControl;
            else if (rotAttr != null) editorControl = CreateRotationFieldEditor(field, component, rotAttr, entityId) ?? editorControl;
            else
            {
                editorControl = BuildAxisRow(["X", "Y", "Z", "W"], [state.x, state.y, state.z, state.w], (axis, v) =>
                {
                    switch (axis) { case 0: state.x = v; break; case 1: state.y = v; break; case 2: state.z = v; break; default: state.w = v; break; }
                    ApplyFieldEdit(entityId, component, field, state);
                }, out _);
            }
        }
        else if (fieldValue != null && fieldType == typeof(DateTime)) // Time and date fields
        {
            CalendarDatePicker picker = new()
            {
                SelectedDate = (DateTime)fieldValue,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(4),
                FontSize = 11,
                Background = EditorColor.FromRGB(32, 32, 32),
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            picker.SelectedDateChanged += (_, _) => { ApplyFieldEdit(entityId, component, field, picker.SelectedDate); };
            editorControl = picker;
        }
        else if (fieldValue != null && fieldType == typeof(float4x4)) // 4D matrix fields
            editorControl = CreateMatrixEditor((float4x4)fieldValue, field, component, entityId);
        else if (fieldType.IsEnum) // Dropdown enum fields
            editorControl = CreateEnumEditor(field, component, fieldType, fieldValue, entityId);
        else if (fieldType == typeof(AssetRef) || (fieldType.IsGenericType && fieldType.GetGenericTypeDefinition() == typeof(AssetRef<>))) // Asset fields
            editorControl = CreateAssetRefEditor(field, component, entityId);

        ApplyTooltip(editorControl, field);
        Grid.SetColumn(editorControl, 1);
        fieldPanel.Children.Add(editorControl);

        if (field.GetCustomAttribute<TooltipAttribute>() != null) // Adds tooltips to fields
        {
            MaterialIcon tooltipIcon = new() { Kind = MaterialIconKind.InformationOutline, Width = 12, Height = 12, 
                Margin = new Thickness(4, 0, 0, 0), Foreground = EditorColor.FromRGB(148, 148, 148), VerticalAlignment = VerticalAlignment.Center };
            ApplyTooltip(tooltipIcon, field);
            ApplyTooltip(nameLabel, field);
            Grid.SetColumn(tooltipIcon, 2);
            fieldPanel.Children.Add(tooltipIcon);
        }

        return headerAttr != null ? superFieldPanel : fieldPanel;
    }

    /// <summary>
    /// Builds the compact curve field: a mini curve thumbnail that opens the larger
    /// curve editor in a popup. The field row stays the same height as every other
    /// inspector field; authorship happens in the popup.
    /// </summary>
    private static Control CreateCurvePreviewField(FieldInfo field, IComponent component, uint entityId)
    {
        CurveFieldPreview curveField = new(field.GetValue(component) as Curve)
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        curveField.CurveChanged += (_, e) => ApplyFieldEdit(entityId, component, field, e.Curve);
        return curveField;
    }

    /// <summary>
    /// Builds a row of labeled NumericUpDown boxes - shared by float2/float3/float4/rotation.
    /// Each box sits in its own star column so the row divides the available width evenly
    /// instead of keeping fixed widths that overflow a narrow window.
    /// </summary>
    private static Grid BuildAxisRow(string[] labels, float[] initial, Action<int, float> onAxisChanged, out NumericUpDown[] boxes)
    {
        Grid panel = new()
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        boxes = new NumericUpDown[labels.Length];
        for (int i = 0; i < labels.Length; i++)
        {
            int axis = i;
            panel.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            panel.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));

            TextBlock axisLabel = new() { Text = labels[i], Foreground = Brushes.LightGray, FontSize = 9,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(i == 0 ? 2 : 4, 0, 2, 0) };
            NumericUpDown box = CreateFloatNumericBox(initial[i], v => onAxisChanged(axis, v));
            box.MinWidth = 30;
            boxes[i] = box;

            Grid.SetColumn(axisLabel, i * 2);
            Grid.SetColumn(box, i * 2 + 1);
            panel.Children.Add(axisLabel);
            panel.Children.Add(box);
        }
        return panel;
    }

    #endregion
    #region enumEditor

    private static Control CreateEnumEditor(FieldInfo field, IComponent component, Type enumType, object? currentValue, uint entityId)
    {
        List<EnumItem> items = [];
        int selectedIndex = 0, index = 0;
        foreach (object enumValue in Enum.GetValues(enumType))
        {
            items.Add(new EnumItem { Value = enumValue, DisplayName = FormatEnumName(enumValue.ToString()!) });
            if (currentValue != null && enumValue.Equals(currentValue)) selectedIndex = index;
            index++;
        }

        ComboBox comboBox = new()
        {
            Classes = { "field-editor" },
            MinWidth = 70,
            MaxWidth = 240,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = "Select value...",
            ItemsSource = items,
            SelectedIndex = selectedIndex,
            ItemTemplate = new FuncDataTemplate<EnumItem>((item, _) => new TextBlock { Text = item!.DisplayName, FontSize = 11, 
                FontWeight = FontWeight.Medium, Foreground = Brushes.White, Margin = new Thickness(2, 0, 2, 0) }),
        };
        comboBox.SelectionChanged += (_, _) =>
        {
            if (comboBox.SelectedItem is not EnumItem selected) return;
            try { ApplyFieldEdit(entityId, component, field, selected.Value); PropertiesRefreshSystem.OnFieldChanged(entityId, component.GetType().FullName); }
            catch (Exception ex) { Debug.Error($"Failed to set enum value for {field.Name}", ex); }
        };
        return comboBox;
    }

    private class EnumItem
    {
        public object Value { get; set; } = null!;
        public string DisplayName { get; set; } = string.Empty;
        public override string ToString() => DisplayName;
    }

    private static string FormatEnumName(string enumName)
    {
        if (string.IsNullOrEmpty(enumName)) return enumName;
        StringBuilder result = new();
        result.Append(char.ToUpperInvariant(enumName[0]));
        for (int i = 1; i < enumName.Length; i++)
        {
            if ((char.IsUpper(enumName[i]) || char.IsDigit(enumName[i])) && !char.IsUpper(enumName[i - 1])) result.Append(' ');
            result.Append(enumName[i]);
        }
        return result.ToString();
    }

    #endregion
    #region matrixEditor

    private static Button CreateMatrixEditor(float4x4 initialValue, FieldInfo field, IComponent component, uint entityId)
    {
        Button matrixButton = new()
        {
            Content = CreateMatrixButtonContent(),
            Padding = new Thickness(8, 4),
            BorderThickness = new Thickness(0),
            Background = EditorColor.FromRGB(32, 32, 32),
            Foreground = Brushes.White,
            CornerRadius = new CornerRadius(4),
            HorizontalContentAlignment = HorizontalAlignment.Left,
        };

        StackPanel mainPanel = new() { Spacing = 8 };
        Flyout flyout = new() { Placement = PlacementMode.BottomEdgeAlignedLeft, ShowMode = FlyoutShowMode.Standard, Content = mainPanel };

        DockPanel headerPanel = new();
        TextBlock headerText = new() { Text = "Edit Matrix", FontSize = 14, FontWeight = FontWeight.SemiBold, 
            Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 4), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(headerText, Dock.Left);
        Button closeButton = new() { Classes = { "icon-btn" }, Content = new MaterialIcon { Kind = MaterialIconKind.Close } };
        closeButton.Click += (_, _) => flyout.Hide();
        DockPanel.SetDock(closeButton, Dock.Right);
        headerPanel.Children.Add(headerText);
        headerPanel.Children.Add(closeButton);
        mainPanel.Children.Add(headerPanel);

        Border gridBorder = new() { CornerRadius = new CornerRadius(3), Background = EditorColor.FromRGB(52, 52, 52), Padding = new Thickness(2) };
        StackPanel gridContainer = new() { Spacing = 1 };
        StackPanel columnHeaders = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(20, 0, 0, 2) };
        for (int col = 0; col < 4; col++)
            columnHeaders.Children.Add(new Border
            {
                Child = new TextBlock { Text = $"C{col + 1}", Foreground = EditorColor.FromRGB(200, 200, 200), 
                    FontSize = 10, FontWeight = FontWeight.Medium, HorizontalAlignment = HorizontalAlignment.Center, 
                    VerticalAlignment = VerticalAlignment.Center },
                Width = 32,
                Margin = new Thickness(2, 0, 2, 0),
            });
        gridContainer.Children.Add(columnHeaders);

        for (int row = 0; row < 4; row++)
        {
            DockPanel rowPanel = new();
            Border rowHeader = new()
            {
                Child = new TextBlock { Text = $"R{row + 1}", Foreground = EditorColor.FromRGB(200, 200, 200), 
                    FontSize = 10, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center, 
                    HorizontalAlignment = HorizontalAlignment.Right },
                Width = 20,
                VerticalAlignment = VerticalAlignment.Center,
            };
            DockPanel.SetDock(rowHeader, Dock.Left);
            rowPanel.Children.Add(rowHeader);

            StackPanel rowCells = new() { Orientation = Orientation.Horizontal };
            for (int col = 0; col < 4; col++)
            {
                int r = row, c = col;
                NumericUpDown numBox = CreateFloatNumericBox(initialValue[r, c], val =>
                {
                    float4x4 current = (float4x4)field.GetValue(component)!;
                    // DivisionMath's indexer has a setter, so no home-grown SetVal is needed.
                    current[r, c] = val;
                    ApplyFieldEdit(entityId, component, field, current);
                    PropertiesRefreshSystem.OnFieldChanged(entityId, component.GetType().FullName);
                });
                numBox.Width = 24; numBox.Height = 20; numBox.Margin = new Thickness(2);
                rowCells.Children.Add(numBox);
            }
            rowPanel.Children.Add(rowCells);
            gridContainer.Children.Add(rowPanel);
        }

        gridBorder.Child = gridContainer;
        mainPanel.Children.Add(gridBorder);
        matrixButton.Click += (_, _) => flyout.ShowAt(matrixButton);
        return matrixButton;
    }

    private static StackPanel CreateMatrixButtonContent()
    {
        StackPanel textPanel = new() { Orientation = Orientation.Vertical, Spacing = 2, Children = { new TextBlock { Text = "4x4 Matrix", 
            FontSize = 11, FontWeight = FontWeight.Medium, Foreground = EditorColor.FromRGB(220, 220, 220) } } };
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new MaterialIcon { Kind = MaterialIconKind.Matrix, Width = 16, Height = 16, 
                    Foreground = EditorColor.FromRGB(100, 200, 255), VerticalAlignment = VerticalAlignment.Center },
                textPanel,
                new MaterialIcon { Kind = MaterialIconKind.ChevronRight, Width = 12, Height = 12, Foreground = Brushes.Gray, 
                    Margin = new Thickness(2, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center },
            }
        };
    }

    #endregion
    #region colorRotationEditors

    private static Control? CreateColorFieldEditor(FieldInfo field, IComponent component, ColorAttribute colorAttr, uint entityId)
    {
        if (field.GetValue(component) is not float4 colorValue) return null;

        ColorPicker colorPicker = new()
        {
            MinWidth = 110,
            Height = 20,
            Color = EditorColor.FromColor(colorValue).Color,
            Background = EditorColor.FromRGB(32, 32, 32),
            IsAlphaVisible = colorAttr.ShowAlpha,
            IsAlphaEnabled = colorAttr.ShowAlpha,
            IsColorSpectrumVisible = true,
            IsColorPreviewVisible = true,
            IsColorComponentsVisible = true,
            IsComponentTextInputVisible = false,
            IsComponentSliderVisible = true,
            IsHexInputVisible = true,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = 12,
        };
        colorPicker.ColorChanged += (_, _) =>
        {
            Color c = colorPicker.Color;
            ApplyFieldEdit(entityId, component, field, new float4(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f));
            PropertiesRefreshSystem.OnFieldChanged(entityId, component.GetType().FullName);
        };
        return colorPicker;
    }

    private static Control? CreateColorFieldEditorF3(FieldInfo field, IComponent component, uint entityId)
    {
        if (field.GetValue(component) is not float3 colorValue) return null;

        ColorPicker colorPicker = new()
        {
            MinWidth = 110,
            Height = 20,
            Color = EditorColor.FromColor(colorValue).Color,
            Background = EditorColor.FromRGB(32, 32, 32),
            IsAlphaVisible = false,
            IsAlphaEnabled = false,
            IsColorSpectrumVisible = true,
            IsColorPreviewVisible = true,
            IsColorComponentsVisible = true,
            IsComponentTextInputVisible = false,
            IsComponentSliderVisible = true,
            IsHexInputVisible = true,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = 12,
        };
        colorPicker.ColorChanged += (_, _) =>
        {
            Color c = colorPicker.Color;
            ApplyFieldEdit(entityId, component, field, new float3(c.R / 255f, c.G / 255f, c.B / 255f));
            PropertiesRefreshSystem.OnFieldChanged(entityId, component.GetType().FullName);
        };
        return colorPicker;
    }

    private static Control? CreateRotationFieldEditor(FieldInfo field, IComponent component, RotationAttribute rotAttr, uint entityId)
    {
        if (field.GetValue(component) is not float4 quatValue) return null;

        float3 eulerState = MathUtilities.Math.QuaternionToEuler(quatValue);
        if (rotAttr.Degrees) eulerState = new float3(eulerState.x * math.Rad2Deg, eulerState.y * math.Rad2Deg, eulerState.z * math.Rad2Deg);

        Grid panel = BuildAxisRow(["X", "Y", "Z"], [eulerState.x, eulerState.y, eulerState.z], (axis, v) =>
        {
            switch (axis) { case 0: eulerState.x = v; break; case 1: eulerState.y = v; break; default: eulerState.z = v; break; }
            float3 radians = rotAttr.Degrees ? new float3(eulerState.x * math.Deg2Rad, 
                eulerState.y * math.Deg2Rad, eulerState.z * math.Deg2Rad) : eulerState;
            ApplyFieldEdit(entityId, component, field, MathUtilities.Math.EulerToQuaternion(radians));
            PropertiesRefreshSystem.OnFieldChanged(entityId, component.GetType().Name);
        }, out NumericUpDown[] boxes);

        if (rotAttr.Degrees) foreach (NumericUpDown b in boxes) b.Increment = 5;

        MaterialIcon unitIcon = new()
        {
            Kind = rotAttr.Degrees ? MaterialIconKind.Rotate360 : MaterialIconKind.Pi,
            Foreground = Brushes.LightGray,
            Width = 12,
            Height = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 2, 0),
        };
        panel.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        Grid.SetColumn(unitIcon, panel.ColumnDefinitions.Count - 1);
        panel.Children.Add(unitIcon);
        return panel;
    }

    #endregion
    #region numericBoxesSliders

    private static NumericUpDown CreateFloatNumericBox(float initialVal, Action<float> onValueChanged, 
        bool hasSpinner = false, float min = -2000000000f, float max = 2000000000f)
    {
        NumericUpDown box = new()
        {
            Classes = { "field-editor" },
            FormatString = "0.##",
            Value = (decimal)initialVal,
            Minimum = (decimal)min,
            Maximum = (decimal)max,
            Increment = (decimal)math.max(initialVal / 10f, 0.1f),
            ParsingNumberStyle = NumberStyles.Float,
            ShowButtonSpinner = hasSpinner,
        };
        box.LostFocus += (_, _) => { if (string.IsNullOrWhiteSpace(box.Text) || !decimal.TryParse(box.Text, out _)) box.Value = 0; };
        box.ValueChanged += (_, _) =>
        {
            try { if (box.Value.HasValue) onValueChanged((float)(double)box.Value); }
            catch (Exception ex) { Debug.Error("Numeric Box Error", ex); }
        };
        return box;
    }

    private static NumericUpDown CreateIntegerNumericBox(int initialVal, Action<int> onValueChanged, 
        bool hasSpinner = false, int min = int.MinValue, int max = int.MaxValue)
    {
        NumericUpDown box = new()
        {
            Classes = { "field-editor" },
            Value = initialVal,
            Minimum = min,
            Maximum = max,
            Increment = 1,
            ParsingNumberStyle = NumberStyles.Integer,
            ShowButtonSpinner = hasSpinner,
        };
        box.LostFocus += (_, _) => { if (string.IsNullOrWhiteSpace(box.Text) || !decimal.TryParse(box.Text, out _)) box.Value = 0; };
        box.ValueChanged += (_, _) =>
        {
            try { if (box.Value.HasValue) onValueChanged((int)box.Value); }
            catch (Exception ex) { Debug.Error("Numeric Box Error", ex); }
        };
        return box;
    }

    private static Slider CreateFloatSlider(float initialVal, float min, float max, Action<float> onValueChanged)
    {
        Slider slider = new() { Classes = { "field-editor" }, Minimum = min, Maximum = max, Value = initialVal, MinWidth = 40 };
        slider.ValueChanged += (_, _) => onValueChanged((float)slider.Value);
        return slider;
    }

    private static Slider CreateIntegerSlider(int initialVal, int min, int max, Action<int> onValueChanged)
    {
        Slider slider = new() { Classes = { "field-editor" }, Minimum = min, Maximum = max, 
            Value = initialVal, MinWidth = 40, TickFrequency = 1, IsSnapToTickEnabled = true };
        slider.ValueChanged += (_, _) => onValueChanged((int)slider.Value);
        return slider;
    }

    /// <summary>
    /// Lays a slider and its value box side by side: the slider takes the leftover width
    /// while the box keeps a stable width, so ranged fields shrink instead of overflowing.
    /// </summary>
    private static Grid BuildSliderRow(Slider slider, NumericUpDown box)
    {
        Grid row = new()
        {
            VerticalAlignment = VerticalAlignment.Center,
            ColumnDefinitions =
            {
                new ColumnDefinition(new GridLength(1, GridUnitType.Star)),
                new ColumnDefinition(GridLength.Auto),
            },
        };
        slider.Margin = new Thickness(0, 0, 8, 0);
        box.MinWidth = 48;
        Grid.SetColumn(slider, 0);
        Grid.SetColumn(box, 1);
        row.Children.Add(slider);
        row.Children.Add(box);
        return row;
    }

    private static object? GetDefaultFieldValue(Type compType, string fieldName)
    {
        try
        {
            if (Activator.CreateInstance(compType) is IComponent freshInstance)
                return compType.GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(freshInstance);
        }
        catch (Exception ex) { Debug.Warning($"Failed to get default value for {compType.Name}.{fieldName}", ex); }
        return null;
    }

    #endregion
    #region assetReferences

    private static Control CreateAssetRefEditor(FieldInfo field, IComponent component, uint entityId)
    {
        object? fieldValue = field.GetValue(component);
        if (fieldValue == null) return new TextBlock { Text = "Error" };

        AssetType expectedType = GetExpectedTypeFromField(field, fieldValue);
        string currentId = GetAssetId(fieldValue);
        AssetMetadata? currentMeta = string.IsNullOrEmpty(currentId) ? null : AssetDatabase.GetAssetMetadataByID(currentId);
        string currentName = currentMeta != null ? Path.GetFileNameWithoutExtension(currentMeta.FileName) : (string.IsNullOrEmpty(currentId) ? "None" : "Missing");

        TextBlock assetRefButtonText = new() { Text = currentName, FontSize = 12, Foreground = EditorColor.FromRGB(200, 200, 200),
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        MaterialIcon typeIcon = EditorUI.CreateAssetTypeIcon(expectedType, 12);
        typeIcon.VerticalAlignment = VerticalAlignment.Center;
        typeIcon.Margin = new Thickness(0, 0, 5, 0);
        Grid buttonContent = new()
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(new GridLength(1, GridUnitType.Star)),
            },
        };
        Grid.SetColumn(typeIcon, 0);
        Grid.SetColumn(assetRefButtonText, 1);
        buttonContent.Children.Add(typeIcon);
        buttonContent.Children.Add(assetRefButtonText);
        Button assetRefButton = new()
        {
            Content = buttonContent,
            Background = EditorColor.FromRGB(17, 17, 17),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 4),
            MinWidth = 90,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };

        void UpdateAssetDisplay(AssetMetadata? metadata)
        {
            assetRefButtonText.Text = metadata != null
                ? Path.GetFileNameWithoutExtension(metadata.FileName)
                : "None";

            // Untyped AssetRef fields take their icon from the assigned asset; typed
            // fields keep the expected-type icon so an empty field still reads correctly.
            AssetType displayType = expectedType != AssetType.None
                ? expectedType
                : metadata?.Type ?? AssetType.None;
            typeIcon = EditorUI.CreateAssetTypeIcon(displayType, 12);
            buttonContent.Children[0] = typeIcon;
        }

        // Dropping an asset card on the field assigns it, filtered by the field's
        // expected asset type so a texture cannot land in an audio field.
        IBrush normalBackground = assetRefButton.Background ?? EditorColor.FromRGB(17, 17, 17);
        void SetDropHighlight(bool on)
        {
            assetRefButton.Background = on ? EditorColor.FromRGB(34, 58, 40) : normalBackground;
            assetRefButton.BorderThickness = on ? new Thickness(1) : new Thickness(0);
            if (on) assetRefButton.BorderBrush = EditorColor.FromRGB(96, 176, 112);
        }

        DragDrop.SetAllowDrop(assetRefButton, true);
        void OnAssetDragOver(object? sender, DragEventArgs e)
        {
            if (!AssetDragDrop.TryGetCompatibleAsset(e.DataTransfer, expectedType, out _))
            {
                e.DragEffects = DragDropEffects.None;
                SetDropHighlight(false);
                return;
            }

            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
            SetDropHighlight(true);
        }

        DragDrop.AddDragEnterHandler(assetRefButton, OnAssetDragOver);
        DragDrop.AddDragOverHandler(assetRefButton, OnAssetDragOver);
        DragDrop.AddDragLeaveHandler(assetRefButton, (_, _) => SetDropHighlight(false));
        DragDrop.AddDropHandler(assetRefButton, (_, e) =>
        {
            SetDropHighlight(false);

            if (!AssetDragDrop.TryGetCompatibleAsset(e.DataTransfer, expectedType, out AssetMetadata? asset) ||
                asset == null)
            {
                e.DragEffects = DragDropEffects.None;
                return;
            }

            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
            SetAssetValue(field, component, asset.ID, entityId);
            UpdateAssetDisplay(asset);
            PropertiesRefreshSystem.OnFieldChanged(entityId, component.GetType().FullName);
        });

        AssetRefPicker picker = new(
            assetRefButton,
            expectedType,
            () =>
            {
                object? liveValue = field.GetValue(component);
                return liveValue == null ? null : GetAssetId(liveValue);
            },
            asset =>
            {
                SetAssetValue(field, component, asset?.ID, entityId);
                UpdateAssetDisplay(asset);
            });
        assetRefButton.Click += (_, _) => picker.Toggle();
        assetRefButton.DetachedFromVisualTree += (_, _) => picker.Close();
        return assetRefButton;
    }

    private static AssetType GetExpectedTypeFromField(FieldInfo field, object fieldValue)
    {
        Type fieldType = field.FieldType;
        if (fieldType.IsGenericType && fieldType.GetGenericTypeDefinition() == typeof(AssetRef<>))
            return AssetDatabase.GetAssetType(fieldType.GetGenericArguments()[0]);
        if (fieldType == typeof(AssetRef))
            return (AssetType)(fieldType.GetProperty("ExpectedType")?.GetValue(fieldValue) ?? AssetType.None);
        return AssetType.None;
    }

    private static string GetAssetId(object fieldValue) => fieldValue.GetType().GetProperty("ID")?.GetValue(fieldValue) as string ?? "";

    private static void SetAssetValue(FieldInfo field, IComponent component, string? assetId, uint entityId)
    {
        Type fieldType = field.FieldType;
        if (fieldType.IsGenericType && fieldType.GetGenericTypeDefinition() == typeof(AssetRef<>))
            ApplyFieldEdit(entityId, component, field, Activator.CreateInstance(fieldType, assetId ?? string.Empty));
        else if (fieldType == typeof(AssetRef))
        {
            object? current = field.GetValue(component);
            AssetType expectedType = current != null ? (AssetType)(fieldType.GetProperty("ExpectedType")?.GetValue(current) ?? AssetType.None) : AssetType.None;
            ApplyFieldEdit(entityId, component, field, Activator.CreateInstance(fieldType, assetId ?? string.Empty, expectedType));
        }
    }

    private static void SaveAssetMetadata(AssetMetadata metadata)
    {
        // Replace with individual save in the future
        AssetDatabase.SaveAll();
    }

    #endregion
    #region assetDisplay

    /// <summary>
    /// Adds a property row with label and value to a panel.
    /// </summary>
    private static void AddPropertyRow(StackPanel panel, string label, string value)
    {
        DockPanel row = new()
        {
            Margin = new Thickness(0, 2, 0, 2),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        TextBlock labelBlock = new()
        {
            Text = label + ":",
            FontSize = 11,
            Foreground = EditorColor.FromRGB(180, 180, 180),
            MinWidth = 100,
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(labelBlock, Dock.Left);
        TextBlock valueBlock = new()
        {
            Text = value,
            FontSize = 11,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        DockPanel.SetDock(valueBlock, Dock.Left);

        // For long values like GUID, make them selectable
        if (label == "GUID")
        {
            SelectableTextBlock selectableValue = new()
            {
                Text = value,
                FontSize = 11,
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };
            row.Children.Add(labelBlock);
            row.Children.Add(selectableValue);
            panel.Children.Add(row);
        }
        else
        {
            row.Children.Add(labelBlock);
            row.Children.Add(valueBlock);
            panel.Children.Add(row);
        }
    }

    /// <summary>
    /// Adds a "Path" row whose value acts as a hyperlink - clicking it reveals the asset's
    /// file in the OS file explorer with the file pre-selected/highlighted.
    /// </summary>
    private static void AddPathPropertyRow(StackPanel panel, string? fullPath, string relativePath)
    {
        DockPanel row = new()
        {
            Margin = new Thickness(0, 2, 0, 2),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        TextBlock labelBlock = new()
        {
            Text = "Path:",
            FontSize = 11,
            Foreground = EditorColor.FromRGB(180, 180, 180),
            MinWidth = 100,
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(labelBlock, Dock.Left);
        bool canOpen = !string.IsNullOrEmpty(fullPath) && File.Exists(fullPath);
        TextBlock linkBlock = new()
        {
            Text = relativePath,
            FontSize = 11,
            Foreground = canOpen ? EditorColor.FromRGB(100, 180, 255) : Brushes.White,
            TextDecorations = canOpen ? TextDecorations.Underline : null,
            Cursor = canOpen ? new Cursor(StandardCursorType.Hand) : Cursor.Default,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };

        if (canOpen)
        {
            ToolTip.SetTip(linkBlock, "Click to reveal in File Explorer");
            linkBlock.Tapped += (_, e) =>
            {
                try { Process.Start("explorer.exe", $"/select,\"{fullPath}\""); }
                catch (Exception ex) { Debug.Error($"Failed to reveal file in explorer: {fullPath}", ex); }
            };
        }

        DockPanel.SetDock(linkBlock, Dock.Left);
        row.Children.Add(labelBlock);
        row.Children.Add(linkBlock);
        panel.Children.Add(row);
    }

    /// <summary>
    /// Loads a texture preview from a file path using Avalonia's Bitmap.
    /// </summary>
    private static async Task<Bitmap?> LoadTexturePreviewAsync(string filePath)
    {
        try
        {
            // Read the file asynchronously, decoding straight to the preview size instead of
            // the texture's native resolution (a 2048x2048 texture is a 16 MB bitmap at
            // native size, but only ~1.6 MB at the 640 px the panel can show).
            using var stream = File.OpenRead(filePath);
            return await Task.Run(() => Bitmap.DecodeToWidth(stream, PreviewDecodeWidth));
        }
        catch (Exception ex)
        {
            Debug.Error($"Failed to load texture preview: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Disposes every texture preview attached to the current panel. Called before the
    /// panel is rebuilt and when the window is unloaded so the decoded images (native
    /// Skia memory) do not outlive the cards that display them.
    /// </summary>
    private void ReleasePreviewBitmaps()
    {
        if (previewBitmaps.Count == 0) return;

        foreach (Bitmap preview in previewBitmaps) preview.Dispose();
        previewBitmaps.Clear();
    }

    /// <summary>
    /// Adds a texture preview to the asset panel. Right-clicking the thumbnail opens the
    /// full borderless preview window.
    /// </summary>
    private void AddTexturePreview(StackPanel panel, Bitmap bitmap, AssetMetadata metadata)
    {
        Border previewBorder = new Border // Create border with preview
        {
            Background = new SolidColorBrush(Color.FromRgb(32, 32, 32)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(64, 64, 64)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(0, 4, 0, 8),
            Padding = new Thickness(4),
            HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 300,
            MaxHeight = 200,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        Image image = new Image // Create image control
        {
            Source = bitmap,
            Stretch = Stretch.Uniform,
            MaxWidth = 290,
            MaxHeight = 190,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        // Add tooltip showing file info
        ToolTip.SetTip(image,
            $"{Path.GetFileName(metadata.FileName)}\n{bitmap.Size.Width} x {bitmap.Size.Height}\n" +
            "Right-click to open the full preview");

        // Keep the hover state to a colour change only: changing BorderThickness made
        // the thumbnail jump and flash under the cursor.
        previewBorder.PointerEntered += (s, e) =>
        {
            previewBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(100, 180, 255));
        };
        previewBorder.PointerExited += (s, e) =>
        {
            previewBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(64, 64, 64));
        };
        previewBorder.PointerPressed += (s, e) =>
        {
            if (!e.GetCurrentPoint(previewBorder).Properties.IsRightButtonPressed) return;
            e.Handled = true;
            OpenTexturePreview(bitmap, metadata);
        };
        previewBorder.Child = image;
        panel.Children.Add(previewBorder);
    }

    /// <summary>
    /// Opens a large, chrome-free copy of the texture thumbnail. The preview is modal
    /// while open and closes on click or Escape.
    /// </summary>
    private async void OpenTexturePreview(Bitmap bitmap, AssetMetadata metadata)
    {
        try
        {
            Window? owner = TopLevel.GetTopLevel(this) as Window;
            TexturePreviewWindow preview = new(bitmap, metadata.FileName, owner);
            if (owner != null) await preview.ShowDialog(owner);
            else preview.Show();
        }
        catch (Exception ex)
        {
            Debug.Error($"Failed to open texture preview: {ex.Message}", ex);
        }
    }

    private static void AddTextureSettingsPanel(StackPanel panel, AssetMetadata metadata)
    {
        // Ensure CustomProperties exists
        metadata.CustomProperties ??= [];

        void ReimportTexture()
        {
            SaveAssetMetadata(metadata);
            ProjectManager.AssetManager?.InvalidateAsset(metadata.ID);
            TextureSystem.MarkDirty();
        }

        const string samplingKey = "Sampling";
        const string texTypeKey = "TextureType";
        const string maxMipKey = "MaxMipmap";
        const string layoutKey = "CubemapLayout";

        // Read current values (or defaults)
        string? currentSampling = metadata.CustomProperties.TryGetValue(samplingKey, out object? sObj) ? sObj.ToString() : "Bilinear";
        string? currentTexType = metadata.CustomProperties.TryGetValue(texTypeKey, out object? tObj) ? tObj.ToString() : "Texture2D";
        int currentMaxMip = metadata.CustomProperties.TryGetValue(maxMipKey, out object? mObj) && int.TryParse(mObj.ToString(), out int m) ? m : 4;
        string? currentLayout = metadata.CustomProperties.TryGetValue(layoutKey, out object? lObj) ? lObj.ToString() : "None";

        // Header
        panel.Children.Add(new TextBlock
        {
            Text = "Texture Import Settings",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 12, 0, 4)
        });

        StackPanel settingsPanel = new() { Margin = new Thickness(0, 0, 0, 8) };

        // Sampling
        DockPanel samplingRow = new() { Margin = new Thickness(0, 2, 0, 2) };
        TextBlock samplingLabel = new()
        {
            Text = "Sampling:",
            FontSize = 11,
            Foreground = EditorColor.FromRGB(180, 180, 180),
            MinWidth = 100,
            VerticalAlignment = VerticalAlignment.Center
        };
        ComboBox samplingCombo = new()
        {
            ItemsSource = new[] { "Point", "Bilinear" },
            SelectedItem = currentSampling,
            Classes = { "field-editor" },
            MinWidth = 100
        };
        samplingCombo.SelectionChanged += (_, _) =>
        {
            metadata.CustomProperties[samplingKey] = samplingCombo.SelectedItem?.ToString() ?? "Bilinear";
            ReimportTexture();
        };
        DockPanel.SetDock(samplingLabel, Dock.Left);
        samplingRow.Children.Add(samplingLabel);
        samplingRow.Children.Add(samplingCombo);
        settingsPanel.Children.Add(samplingRow);

        // Texture type
        DockPanel texTypeRow = new() { Margin = new Thickness(0, 2, 0, 2) };
        TextBlock texTypeLabel = new()
        {
            Text = "Texture Type:",
            FontSize = 11,
            Foreground = EditorColor.FromRGB(180, 180, 180),
            MinWidth = 100,
            VerticalAlignment = VerticalAlignment.Center
        };
        ComboBox texTypeCombo = new()
        {
            ItemsSource = new[] { "Texture2D", "Texture3D", "Cubemap" },
            SelectedItem = currentTexType,
            Classes = { "field-editor" },
            MinWidth = 100
        };
        texTypeCombo.SelectionChanged += (_, _) =>
        {
            metadata.CustomProperties[texTypeKey] = texTypeCombo.SelectedItem?.ToString() ?? "Texture2D";
            ReimportTexture();
        };
        DockPanel.SetDock(texTypeLabel, Dock.Left);
        texTypeRow.Children.Add(texTypeLabel);
        texTypeRow.Children.Add(texTypeCombo);
        settingsPanel.Children.Add(texTypeRow);

        // Cubemap layout
        DockPanel layoutRow = new() { Margin = new Thickness(0, 2, 0, 2) };
        TextBlock layoutLabel = new()
        {
            Text = "Cubemap Layout:",
            FontSize = 11,
            Foreground = EditorColor.FromRGB(180, 180, 180),
            MinWidth = 100,
            VerticalAlignment = VerticalAlignment.Center
        };
        ComboBox layoutCombo = new()
        {
            ItemsSource = new[] { "None", "Equirectangular", "Cross", "VerticalCross" },
            SelectedItem = currentLayout,
            Classes = { "field-editor" },
            MinWidth = 100
        };
        layoutCombo.SelectionChanged += (_, _) =>
        {
            metadata.CustomProperties[layoutKey] = layoutCombo.SelectedItem?.ToString() ?? "None";
            ReimportTexture();
        };
        DockPanel.SetDock(layoutLabel, Dock.Left);
        layoutRow.Children.Add(layoutLabel);
        layoutRow.Children.Add(layoutCombo);
        settingsPanel.Children.Add(layoutRow);

        // Initially set visibility
        layoutRow.IsVisible = (texTypeCombo.SelectedItem?.ToString() == "Cubemap");

        // Toggle visibility when texture type changes
        texTypeCombo.SelectionChanged += (_, _) =>
        {
            bool isCubemap = (texTypeCombo.SelectedItem?.ToString() == "Cubemap");
            layoutRow.IsVisible = isCubemap;
            if (!isCubemap)
            {
                metadata.CustomProperties[layoutKey] = "None";
                layoutCombo.SelectedItem = "None";
                ReimportTexture();
            }
        };

        // Max mipmap
        DockPanel mipRow = new() { Margin = new Thickness(0, 2, 0, 2) };
        TextBlock mipLabel = new()
        {
            Text = "Max Mipmap:",
            FontSize = 11,
            Foreground = EditorColor.FromRGB(180, 180, 180),
            MinWidth = 100,
            VerticalAlignment = VerticalAlignment.Center
        };
        NumericUpDown mipBox = CreateIntegerNumericBox(
            currentMaxMip,
            val =>
            {
                metadata.CustomProperties[maxMipKey] = val;
                ReimportTexture();
            },
            false, 0, 16);
        DockPanel.SetDock(mipLabel, Dock.Left);
        mipRow.Children.Add(mipLabel);
        mipRow.Children.Add(mipBox);
        settingsPanel.Children.Add(mipRow);

        panel.Children.Add(settingsPanel);
    }

    /// <summary>
    /// Adds a compilation-info panel to a selected script asset: which assembly it
    /// belongs to, whether it's currently part of the compiled manifest, any
    /// diagnostics reported for it by the last compile pass, and a source preview.
    /// </summary>
    private static void AddScriptCompilationPanel(
        StackPanel panel, AssetMetadata metadata, ScriptAsset? script)
    {
        panel.Children.Add(new TextBlock
        {
            Text = "Script Compilation",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 12, 0, 4),
        });

        // Compile target + assembly name
        string targetLabel = script?.CompileTarget.ToString() ?? "Unknown";
        string projectName = ProjectManager.CurrentProjectName ?? "Project";
        string assemblyName = script?.CompileTarget == ScriptCompileTarget.Editor
            ? $"{projectName}.Editor"
            : $"{projectName}.Player";

        AddPropertyRow(panel, "Compile Target", targetLabel);
        AddPropertyRow(panel, "Assembly", assemblyName);

        // Manifest membership
        ScriptManifest? manifest = ScriptCompilationPipeline.CurrentManifest;
        bool inManifest = manifest != null &&
            (manifest.PlayerScripts.Any(s => s.ID == metadata.ID) ||
             manifest.EditorScripts.Any(s => s.ID == metadata.ID));

        DockPanel manifestRow = new() { Margin = new Thickness(0, 2, 0, 2) };
        TextBlock manifestLabel = new()
        {
            Text = "In Manifest:",
            FontSize = 11,
            Foreground = EditorColor.FromRGB(180, 180, 180),
            MinWidth = 100,
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(manifestLabel, Dock.Left);
        TextBlock manifestValue = new()
        {
            Text = inManifest ? "Yes" : "No",
            FontSize = 11,
            Foreground = inManifest
                ? new SolidColorBrush(Color.FromRgb(76, 175, 80))
                : Brushes.Gray,
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(manifestValue, Dock.Left);
        manifestRow.Children.Add(manifestLabel);
        manifestRow.Children.Add(manifestValue);
        panel.Children.Add(manifestRow);

        // Compilation status banner
        ScriptCompileResult? last = ScriptCompilationPipeline.LastResult;
        if (last != null)
        {
            int errorCount = last.Diagnostics.Count(d => d.Severity == ScriptDiagnosticSeverity.Error);
            int warnCount = last.Diagnostics.Count(d => d.Severity == ScriptDiagnosticSeverity.Warning);

            string statusText;
            Color statusColor;
            if (errorCount > 0)
            {
                statusText = $"Build failed - {errorCount} error(s)";
                statusColor = Color.FromRgb(220, 80, 80);
            }
            else if (warnCount > 0)
            {
                statusText = $"Build succeeded - {warnCount} warning(s)";
                statusColor = Color.FromRgb(220, 180, 60);
            }
            else
            {
                statusText = $"Build succeeded ({last.Duration.TotalMilliseconds:F0}ms)";
                statusColor = Color.FromRgb(76, 175, 80);
            }

            Border banner = new()
            {
                Background = new SolidColorBrush(Color.FromRgb(28, 28, 28)),
                BorderBrush = new SolidColorBrush(statusColor),
                BorderThickness = new Thickness(2, 0, 0, 0),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(8, 5),
                Margin = new Thickness(0, 6, 0, 6),
                Child = new TextBlock
                {
                    Text = statusText,
                    FontSize = 11,
                    Foreground = new SolidColorBrush(statusColor),
                },
            };
            panel.Children.Add(banner);

            // Diagnostics for this specific script
            List<ScriptDiagnostic> ownDiagnostics = [.. last.Diagnostics
                .Where(d => !string.IsNullOrEmpty(d.FilePath) &&
                            string.Equals(Path.GetFileName(d.FilePath), metadata.FileName,
                                          StringComparison.OrdinalIgnoreCase))];

            if (ownDiagnostics.Count > 0)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = "Diagnostics",
                    FontSize = 12,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = Brushes.White,
                    Margin = new Thickness(0, 8, 0, 4),
                });

                foreach (ScriptDiagnostic diag in ownDiagnostics)
                {
                    Color diagColor = diag.Severity switch
                    {
                        ScriptDiagnosticSeverity.Error => Color.FromRgb(220, 80, 80),
                        ScriptDiagnosticSeverity.Warning => Color.FromRgb(220, 180, 60),
                        _ => Color.FromRgb(150, 150, 150),
                    };

                    Border diagBorder = new()
                    {
                        Background = new SolidColorBrush(Color.FromRgb(24, 24, 24)),
                        BorderBrush = new SolidColorBrush(diagColor),
                        BorderThickness = new Thickness(2, 0, 0, 0),
                        CornerRadius = new CornerRadius(2),
                        Padding = new Thickness(6, 4),
                        Margin = new Thickness(0, 0, 0, 3),
                    };

                    StackPanel diagContent = new() { Spacing = 2 };
                    diagContent.Children.Add(new TextBlock
                    {
                        Text = diag.Line > 0 ? $"Line {diag.Line}, Col {diag.Column}" : "-",
                        FontSize = 10,
                        Foreground = new SolidColorBrush(diagColor),
                        FontFamily = new FontFamily("Consolas, Menlo, monospace"),
                    });
                    diagContent.Children.Add(new SelectableTextBlock
                    {
                        Text = diag.Message,
                        FontSize = 11,
                        Foreground = Brushes.White,
                        TextWrapping = TextWrapping.Wrap,
                    });
                    diagBorder.Child = diagContent;
                    panel.Children.Add(diagBorder);
                }
            }
        }

        // Source preview (collapsible)
        if (script != null && !string.IsNullOrEmpty(script.SourceCode))
        {
            const int MaxLines = 200;
            string[] lines = script.SourceCode.Replace("\r\n", "\n").Split('\n');
            int shown = math.min(lines.Length, MaxLines);
            string preview = string.Join('\n', lines.Take(shown));
            if (lines.Length > MaxLines)
                preview += $"\n\n... ({lines.Length - MaxLines} more lines)";

            SelectableTextBlock sourceText = new()
            {
                Text = preview,
                FontFamily = new FontFamily("Consolas, Menlo, monospace"),
                FontSize = 11,
                Foreground = EditorColor.FromRGB(200, 200, 200),
                TextWrapping = TextWrapping.NoWrap,
            };

            ScrollViewer sourceScroll = new()
            {
                Content = sourceText,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                MaxHeight = 320,
            };

            // Keyed on the script's ID so each script remembers its own expanded
            // state across selection changes
            string stateKey = $"SourcePreview_{metadata.ID}";
            panel.Children.Add(BuildCollapsibleSection(
                "Source Preview",
                sourceScroll,
                stateKey,
                icon: MaterialIconKind.CodeBraces,
                defaultExpanded: false));
        }

        // Actions
        StackPanel actions = new()
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 4),
        };

        Button recompileButton = new()
        {
            Content = "Recompile Project",
            FontSize = 12,
            Padding = new Thickness(12, 6),
            Background = EditorColor.FromRGB(40, 60, 80),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
        };
        recompileButton.Click += async (_, _) =>
        {
            recompileButton.Content = "Compiling...";
            recompileButton.IsEnabled = false;
            try { await ScriptCompilationPipeline.RefreshAndCompileAsync(); }
            finally
            {
                recompileButton.Content = "Recompile Project";
                recompileButton.IsEnabled = true;
            }
        };
        actions.Children.Add(recompileButton);
        panel.Children.Add(actions);
    }

    /// <summary>
    /// Wraps content in a collapsible section: a header row with a chevron and
    /// title that toggles the content's visibility. State is persisted in the
    /// same static dictionary used by <see cref="BuildCard"/>, keyed on
    /// <paramref name="stateKey"/> so it survives panel rebuilds.
    /// </summary>
    private static StackPanel BuildCollapsibleSection(
        string title,
        Control content,
        string stateKey,
        MaterialIconKind icon = MaterialIconKind.CodeBraces,
        bool defaultExpanded = false)
    {
        bool expanded;
        lock (stateLock)
        {
            expanded = cardExpandedState.TryGetValue(stateKey, out bool state)
                ? state
                : defaultExpanded;
        }
        Border headerBorder = new()
        {
            Background = EditorColor.FromRGB(36, 36, 36),
            BorderBrush = EditorColor.FromRGB(17, 17, 17),
            BorderThickness = new Thickness(0, 0, 1, 1),
            CornerRadius = expanded
                ? new CornerRadius(4, 4, 0, 0)
                : new CornerRadius(4, 4, 4, 4),
            Padding = new Thickness(6, 4),
            Margin = new Thickness(0, 8, 0, 0),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        MaterialIcon chevron = new()
        {
            Kind = expanded ? MaterialIconKind.ChevronDown : MaterialIconKind.ChevronRight,
            Width = 14,
            Height = 14,
            Foreground = EditorColor.FromRGB(148, 148, 148),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
        };
        MaterialIcon sectionIcon = new()
        {
            Kind = icon,
            Width = 14,
            Height = 14,
            Foreground = EditorColor.FromRGB(148, 148, 148),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        };
        TextBlock titleText = new()
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = EditorColor.FromRGB(200, 200, 200),
            VerticalAlignment = VerticalAlignment.Center,
        };
        headerBorder.Child = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { chevron, sectionIcon, titleText },
        };
        Border contentBorder = new()
        {
            Background = EditorColor.FromRGB(16, 16, 16),
            BorderBrush = EditorColor.FromRGB(10, 10, 10),
            BorderThickness = new Thickness(0, 0, 1, 1),
            CornerRadius = new CornerRadius(0, 0, 4, 4),
            Padding = new Thickness(6, 6, 6, 6),
            Child = content,
            IsVisible = expanded,
        };
        headerBorder.Tapped += (_, _) =>
        {
            expanded = !expanded;
            contentBorder.IsVisible = expanded;
            chevron.Kind = expanded ? MaterialIconKind.ChevronDown : MaterialIconKind.ChevronRight;
            headerBorder.CornerRadius = expanded
                ? new CornerRadius(4, 4, 0, 0)
                : new CornerRadius(4, 4, 4, 4);

            lock (stateLock) cardExpandedState[stateKey] = expanded;
        };
        return new StackPanel { Children = { headerBorder, contentBorder } };
    }

    #endregion

    private static void ApplyTooltip(Control control, FieldInfo field)
    {
        TooltipAttribute? tooltipAttr = field.GetCustomAttribute<TooltipAttribute>();
        if (tooltipAttr == null) return;

        StackPanel tooltipContent = new()
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            Margin = new Thickness(2),
            Children =
            {
                new MaterialIcon { Kind = MaterialIconKind.InformationOutline, Width = 14, Height = 14, 
                    Foreground = EditorColor.FromRGB(148, 148, 148), VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = tooltipAttr.Tooltip, FontSize = 11, 
                    Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center },
            }
        };
        ToolTip.SetTip(control, tooltipContent);
        ToolTip.SetPlacement(control, PlacementMode.Top);
        ToolTip.SetShowDelay(control, 400);
        ToolTip.SetVerticalOffset(control, 4);
    }

    [GeneratedRegex(@"(\p{Ll})(\p{Lu})")]
    private static partial Regex FormattedFieldRegex();
}
