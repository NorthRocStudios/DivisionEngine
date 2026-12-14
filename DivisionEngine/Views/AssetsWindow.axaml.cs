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
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DivisionEngine.MathLib;
using DivisionEngine.MathUtilities;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Assets;
using Material.Icons;
using Material.Icons.Avalonia;
using Microsoft.CodeAnalysis.CSharp;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Path = System.IO.Path;

namespace DivisionEngine.Editor;

/// <summary>
/// Represents all loaded assets windows.
/// </summary>
public partial class AssetsWindow : EditorWindow
{
    public enum ViewState { Tiles, List }

    /// <summary>Internal pages of the Assets window, shown as tabs above the toolbar.</summary>
    public enum AssetsTab { Assets, DemoLibrary }

    public static ViewState CurrentView { get; private set; } = ViewState.Tiles;

    private static readonly List<AssetsWindow?> currentWindows = [];

    // Tile thumbnails cover the full card width (~80 px); 160 covers high-DPI displays
    // and the 124px height matches the cover area's aspect. Decoding the source at full
    // resolution for every tile used to cost 16-48 MB per texture.
    private const int ThumbnailDecodeWidth = 160;
    private const int ThumbnailCoverHeight = 124;

    // Decoded thumbnails for the tiles currently on screen, tracked so their native Skia
    // memory is released as soon as the grid is rebuilt or the window is closed instead of
    // waiting for finalization.
    private readonly List<Bitmap> tileThumbnails = [];
    private bool tileThumbnailsReleased;

    // Display panels
    private readonly ScrollViewer scrollViewer;
    private readonly UniformGrid assetsTileGrid;
    private readonly TableView tableView;
    private readonly ObservableCollection<AssetRowItem> rowItems = [];
    private readonly StackPanel emptyStateOverlay;
    private readonly TextBlock emptyStateText;
    private readonly Border mainBorder;
    private ContextMenu? backgroundContextMenu;

    // Header
    private readonly StackPanel header;
    private readonly TextBox directoryField;
    private readonly TextBlock itemCountText;
    private readonly Button upDirButton;
    private readonly Button projectAssetsButton;
    private readonly Button viewButton;
    private readonly Button importDsdfButton;
    private readonly ComboBox filterDropdown;
    private readonly MaterialIcon viewButtonIcon;

    // Internal page tabs and the built-in DSDF Demo Library.
    private readonly Grid rootLayout;
    private readonly Grid assetsPage;
    private readonly Grid libraryPage;
    private readonly Button assetsTabButton;
    private readonly Button demoTabButton;
    private readonly WrapPanel libraryGrid;
    private readonly TextBox librarySearchField;
    private readonly TextBlock libraryCountText;
    private readonly TextBlock libraryEmptyText;
    private readonly ScrollViewer libraryScrollViewer;
    private readonly List<DemoLibraryEntry> libraryEntries = [];
    private readonly List<Border> libraryCards = [];
    private readonly Dictionary<Border, DemoLibraryEntry> libraryCardEntries = [];
    private readonly List<Bitmap> libraryThumbnails = [];
    private readonly List<Button> libraryAddButtons = [];
    private CancellationTokenSource? libraryThumbnailCancellation;
    private AssetsTab activeTab = AssetsTab.Assets;
    private bool libraryBuilt;
    private string? selectedLibraryPath;

    // Reuse the Assets window's own tile palette so the Demo Library does not introduce
    // a second, slightly cooler card colour. Selection matches an asset tile selection.
    // These are declared after TileDefaultBg/TintHover so the static initialisers see them.

    // Data vars
    private string currentPath;
    private AssetType currentFilter = AssetType.None;
    private static bool subscribedProjectEvents;
    private bool subscribedToFolderEvents;
    private bool subscribedToWorlds;
    private AssetManager? subscribedAssetManager;

    // Asset tint
    private readonly Dictionary<string, Action<IBrush>> assetTintSetters = [];
    // World assets are not owned by the AssetManager (they have no importer), but their
    // cards use the same tint path as every other asset. These IDs are the ones whose
    // load state is derived from the loaded-world set instead of AssetManager.
    private readonly HashSet<string> worldAssetTintIds = [];
    private static readonly IBrush TintLoaded = EditorColor.FromRGB(24, 48, 28);
    private static readonly IBrush TintLoading = EditorColor.FromRGB(22, 34, 58);
    private static readonly IBrush TintUnloaded = EditorColor.FromRGB(46, 24, 24);
    private static readonly IBrush TintHover = EditorColor.FromRGB(30, 30, 34);
    private static readonly IBrush TileDefaultBg = EditorColor.FromRGB(20, 20, 20);

    private static readonly IBrush LibraryCardBackground = TileDefaultBg;
    private static readonly IBrush LibraryCardHover = TintHover;
    private static readonly IBrush LibraryCardSelected = EditorColor.FromRGB(60, 90, 120);

    // Selection
    private string? selectedItemPath;
    private AssetRowItem? selectedRowItem;
    private readonly Dictionary<Border, string> tileIdentifiers = [];
    private readonly Dictionary<Border, bool> tileHovered = [];
    private readonly Dictionary<string, AssetRowItem> rowItemsByIdentifier = [];

    // Drag and drop
    private const double AssetDragThreshold = 4.0;
    private static readonly IBrush FolderDropHighlightBrush = EditorColor.FromRGB(96, 176, 112);
    private static readonly IBrush RowDropHighlightBrush = EditorColor.FromRGB(44, 82, 52);
    private PendingAssetDrag? pendingAssetDrag;
    private (SelectionType Type, object? Value) selectionBeforeTablePress;
    private AssetRowItem? activeTableDropRow;
    private IBrush? activeTableDropRowBackground;
    private IBrush? externalDropBorderBrush;
    private Thickness externalDropBorderThickness;
    private bool externalDropHighlighted;

    // Slow double-click (click an already-selected item again) renames it, but only
    // after a deliberate pause and only when the name text itself was hit. This keeps a
    // normal double-click on a folder card from turning into a rename attempt.
    private const double SlowDoubleClickMinMs = 1200;
    private const double SlowDoubleClickMaxMs = 3500;
    private string? lastTileTapIdentifier;
    private long lastTileTapTimestamp;

    static AssetsWindow() => SubscribeToProjectEvents();

    private static void SubscribeToProjectEvents()
    {
        if (subscribedProjectEvents) return;
        ProjectManager.ProjectLoaded += OnProjectLoaded;
        ProjectManager.ProjectClosing += OnProjectClosing;
        ProjectManager.ProjectClosed += OnProjectClosed;
        subscribedProjectEvents = true;
    }

    public AssetsWindow()
    {
        InitializeComponent();

        // Tiles panel
        assetsTileGrid = new UniformGrid
        {
            Columns = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top,
        };
        scrollViewer = new ScrollViewer
        {
            Content = assetsTileGrid,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        scrollViewer.SizeChanged += (s, e) =>
        {
            if (CurrentView == ViewState.Tiles) Dispatcher.UIThread.Post(UpdateTileColumns);
        };

        // Table (list) panel - TableView handles its own virtualized scrolling
        tableView = new TableView
        {
            IsVisible = false,
            ItemsSource = rowItems,
            Columns =
            {
                new TableViewColumn
                {
                    Header = "Name",
                    Width = new GridLength(1, GridUnitType.Star),
                    CellTemplate = new FuncDataTemplate<AssetRowItem>((item, _) => BuildNameCell(item!)),
                },
                new TableViewColumn { Header = "Type", Width = new GridLength(140), Binding = new Binding(nameof(AssetRowItem.TypeLabel)) },
                new TableViewColumn { Header = "Size", Width = new GridLength(110), Binding = new Binding(nameof(AssetRowItem.SizeLabel)) },
            },
        };
        tableView.SelectionChanged += TableView_SelectionChanged;
        tableView.DoubleTapped += TableView_DoubleTapped;
        tableView.AddHandler(TappedEvent, TableView_Tapped, RoutingStrategies.Bubble,
            handledEventsToo: true);

        // Table rows act as drag sources too. The handlers need to run even when the
        // TableView has already handled the pointer event for its own selection logic.
        tableView.AddHandler(PointerPressedEvent, TableView_PointerPressedCapture,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        tableView.AddHandler(PointerPressedEvent, TableView_PointerPressed,
            RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnAssetDragPointerMoved,
            RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnAssetDragPointerReleased,
            RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, OnAssetDragPointerCaptureLost,
            RoutingStrategies.Bubble, handledEventsToo: true);

        // Asset cards can be dropped on folder rows in the list view.
        DragDrop.SetAllowDrop(tableView, true);
        DragDrop.AddDragEnterHandler(tableView, TableView_DragOver);
        DragDrop.AddDragOverHandler(tableView, TableView_DragOver);
        DragDrop.AddDragLeaveHandler(tableView, (_, _) => ClearTableDropHighlight());
        DragDrop.AddDropHandler(tableView, TableView_Drop);

        // Empty-state overlay (shown/hidden regardless of which view is active)
        emptyStateOverlay = new StackPanel
        {
            Classes = { "asset-empty-state" },
            IsHitTestVisible = false,
            IsVisible = false,
            Children =
            {
                new MaterialIcon
                {
                    Kind = MaterialIconKind.FolderOpenOutline,
                    Width = 64,
                    Height = 64,
                    Classes = { "asset-empty-icon" },
                },
                (emptyStateText = new TextBlock { Classes = { "asset-empty-text" } }),
            }
        };

        // Header setup
        header = new StackPanel
        {
            Classes = { "editor-toolbar" },
            Orientation = Orientation.Horizontal,
            Spacing = 2,
        };
        directoryField = new TextBox
        {
            Text = string.Empty,
            PlaceholderText = "No Project Loaded",
            Classes = { "asset-path" },
        };
        itemCountText = new TextBlock
        {
            Text = "0 items",
            Classes = { "asset-count" },
        };
        upDirButton = new Button
        {
            Content = new MaterialIcon
            {
                Kind = MaterialIconKind.FolderUpload,
                Width = 18,
                Height = 18,
                Classes = { "asset-tool-icon" },
            },
            Classes = { "editor-tool-button", "icon" },
            Margin = new Thickness(8, 2, 2, 2),
        };
        projectAssetsButton = new Button
        {
            Content = new MaterialIcon
            {
                Kind = MaterialIconKind.FolderOpen,
                Width = 18,
                Height = 18,
                Classes = { "asset-tool-icon" },
            },
            Classes = { "editor-tool-button", "icon" },
            Margin = new Thickness(2, 2, 2, 2),
            IsEnabled = ProjectManager.IsCurrentLoaded,
        };
        ToolTip.SetTip(projectAssetsButton, "Go to the project Assets folder");
        AutomationProperties.SetName(projectAssetsButton, "Go to project Assets folder");
        viewButtonIcon = new MaterialIcon
        {
            Kind = MaterialIconKind.FormatListBulleted,
            Width = 18,
            Height = 18,
            Classes = { "asset-tool-icon" },
            VerticalAlignment = VerticalAlignment.Center,
        };
        viewButton = new Button
        {
            Content = viewButtonIcon,
            Classes = { "editor-tool-button", "icon" },
            Margin = new Thickness(2, 2, 2, 2),
        };
        importDsdfButton = new Button
        {
            Content = new MaterialIcon
            {
                Kind = MaterialIconKind.CubeOutline,
                Width = 18,
                Height = 18,
                Classes = { "asset-tool-icon" },
            },
            Classes = { "editor-tool-button", "icon" },
            Margin = new Thickness(2, 2, 2, 2),
            IsEnabled = ProjectManager.IsCurrentLoaded,
        };
        ToolTip.SetTip(importDsdfButton, "Import a .dsdf model into this folder");

        filterDropdown = new ComboBox
        {
            MinWidth = 80,
            Classes = { "editor-toolbar-combo" },
        };
        filterDropdown.Items.Add(new ComboBoxItem { Content = "All Assets", Tag = AssetType.None });
        filterDropdown.Items.Add(new ComboBoxItem { Content = "Textures", Tag = AssetType.Texture });
        filterDropdown.Items.Add(new ComboBoxItem { Content = "DSDF", Tag = AssetType.DSDF });
        filterDropdown.Items.Add(new ComboBoxItem { Content = "Materials", Tag = AssetType.Material });
        filterDropdown.Items.Add(new ComboBoxItem { Content = "Scripts", Tag = AssetType.Script });
        filterDropdown.Items.Add(new ComboBoxItem { Content = "Audio", Tag = AssetType.Audio });
        filterDropdown.Items.Add(new ComboBoxItem { Content = "Fonts", Tag = AssetType.Font });
        filterDropdown.Items.Add(new ComboBoxItem { Content = "Worlds", Tag = AssetType.World });
        filterDropdown.SelectionChanged += (s, e) =>
        {
            if (s is not ComboBox combo || combo.SelectedItem is not ComboBoxItem item) return;
            currentFilter = (AssetType)item.Tag!;
            if (!string.IsNullOrEmpty(currentPath)) Dispatcher.UIThread.Post(() => LoadAssetsAtPathNew(currentPath));
        };
        filterDropdown.SelectedIndex = 0;

        directoryField.TextChanged += DirectoryField_TextChanged;
        upDirButton.Click += (s, e) => NavigateUpOneLevel();
        projectAssetsButton.Click += (s, e) => NavigateToProjectAssets();
        viewButton.Click += (s, e) => ToggleViewState();
        importDsdfButton.Click += (s, e) => _ = ImportDsdfFilesAsync();
        header.Children.Add(upDirButton);
        header.Children.Add(projectAssetsButton);
        header.Children.Add(viewButton);
        header.Children.Add(importDsdfButton);
        header.Children.Add(filterDropdown);
        header.Children.Add(directoryField);
        header.Children.Add(itemCountText);

        Border separatorBorder = new Border { Classes = { "asset-separator" } };
        Panel contentArea = new Panel { Children = { scrollViewer, tableView, emptyStateOverlay } };
        contentArea.PointerPressed += (s, e) =>
        {
            if (e.Source is not Control source) return; // Get source control

            Control? current = source;
            while (current != null)
            {
                // Check if it's a tile (a Border in tileIdentifiers)
                if (current is Border border && tileIdentifiers.ContainsKey(border)) return;
                if (current is TableViewRow || current is TableViewCell) return;
                current = current.Parent as Control;
            }
            
            ClearSelection(); // Clicked on empty background
            if (Selection.SelectedType == SelectionType.Asset)
                Selection.Clear();
        };
        Grid grid = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(32, GridUnitType.Pixel),
                new RowDefinition(1, GridUnitType.Pixel),
                new RowDefinition(1, GridUnitType.Star),
            }
        };
        Grid.SetRow(header, 0);
        Grid.SetRow(separatorBorder, 1);
        Grid.SetRow(contentArea, 2);
        grid.Children.Add(header);
        grid.Children.Add(separatorBorder);
        grid.Children.Add(contentArea);

        // Demo Library page. It is built before a project is opened, so its cards and
        // thumbnails must not depend on the asset database or the current folder.
        StackPanel libraryHeader = new()
        {
            Classes = { "editor-toolbar" },
            Orientation = Orientation.Horizontal,
            Spacing = 6,
        };
        libraryHeader.Children.Add(new MaterialIcon
        {
            Kind = MaterialIconKind.CubeOutline,
            Width = 18,
            Height = 18,
            Foreground = EditorColor.FromColor(ColorPalette.LightSeaGreen),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        });
        libraryHeader.Children.Add(new TextBlock
        {
            Text = "Demo Library",
            Classes = { "asset-library-heading" },
        });
        MaterialIcon librarySearchIcon = new()
        {
            Kind = MaterialIconKind.Search,
            Width = 13,
            Height = 13,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = EditorColor.FromRGB(128, 128, 128),
        };
        librarySearchField = new TextBox
        {
            Width = 210,
            Height = 24,
            PlaceholderText = "Search models",
            Classes = { "asset-path" },
            InnerLeftContent = librarySearchIcon,
            TextAlignment = TextAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        librarySearchField.TextChanged += (_, _) => ApplyLibraryFilter();
        libraryHeader.Children.Add(librarySearchField);
        libraryCountText = new TextBlock
        {
            Text = "0 models",
            Classes = { "asset-count" },
        };
        libraryHeader.Children.Add(libraryCountText);

        Border librarySeparator = new() { Classes = { "asset-separator" } };
        libraryGrid = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        libraryScrollViewer = new ScrollViewer
        {
            Content = libraryGrid,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        libraryEmptyText = new TextBlock
        {
            Classes = { "asset-empty-text" },
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24),
        };
        Panel libraryContent = new() { Children = { libraryScrollViewer, libraryEmptyText } };
        libraryPage = new Grid
        {
            IsVisible = false,
            RowDefinitions =
            {
                new RowDefinition(32, GridUnitType.Pixel),
                new RowDefinition(1, GridUnitType.Pixel),
                new RowDefinition(1, GridUnitType.Star),
            },
        };
        Grid.SetRow(libraryHeader, 0);
        Grid.SetRow(librarySeparator, 1);
        Grid.SetRow(libraryContent, 2);
        libraryPage.Children.Add(libraryHeader);
        libraryPage.Children.Add(librarySeparator);
        libraryPage.Children.Add(libraryContent);

        // Internal page rail. It runs down the left edge so the folder toolbar and the
        // page content keep the full width and the two pages cannot stack two toolbars.
        StackPanel rail = new()
        {
            Orientation = Orientation.Vertical,
            // No side margin or spacing: the selected page's background must reach both
            // edges of the rail and the buttons must sit directly against each other.
            Spacing = 0,
            Margin = new Thickness(0),
        };
        assetsTabButton = CreateWindowTab("Assets", MaterialIconKind.FolderMedia, AssetsTab.Assets);
        demoTabButton = CreateWindowTab("Demo Library", MaterialIconKind.CubeOutline, AssetsTab.DemoLibrary);
        rail.Children.Add(assetsTabButton);
        rail.Children.Add(demoTabButton);
        Border railBorder = new()
        {
            Classes = { "asset-tab-bar" },
            Child = rail,
        };

        rootLayout = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(42, GridUnitType.Pixel),
                new ColumnDefinition(1, GridUnitType.Star),
            },
        };
        Grid.SetColumn(railBorder, 0);
        Grid.SetColumn(grid, 1);
        Grid.SetColumn(libraryPage, 1);
        rootLayout.Children.Add(railBorder);
        rootLayout.Children.Add(grid);
        rootLayout.Children.Add(libraryPage);

        assetsPage = grid;
        mainBorder = this.FindControl<Border>("MainBorder")!;
        mainBorder.Child = rootLayout;
        SelectAssetsTab(AssetsTab.Assets, force: true);

        AttachBackgroundContextMenu();
        AttachExternalDropTarget();

        currentPath = string.Empty;
        currentWindows.Add(this);

        // ProjectLoaded may have already fired before this window existed -
        // subscribe now instead of waiting for an event that already happened
        if (ProjectManager.IsCurrentLoaded)
        {
            SubscribeToFolderEventsIfNeeded();
            SyncAssetManagerSubscription();
        }
        SyncWorldSubscription();

        Selection.OnSelectionChanged += OnGlobalSelectionChanged; // subscribe to selection

        // Docked windows are detached when their tab moves or the layout changes. Drop the
        // decoded thumbnails then and rebuild them if the same instance is reattached, so
        // a discarded window does not keep native image memory alive.
        Loaded += (_, _) =>
        {
            if (!tileThumbnailsReleased) return;

            tileThumbnailsReleased = false;
            if (!currentWindows.Contains(this)) currentWindows.Add(this);
            if (!ProjectManager.IsCurrentLoaded) return;

            SubscribeToFolderEventsIfNeeded();
            SyncAssetManagerSubscription();
            SyncWorldSubscription();
            if (!string.IsNullOrEmpty(currentPath))
                Dispatcher.UIThread.Post(() => { if (IsLoaded) LoadAssetsAtPathNew(currentPath); });
            if (activeTab == AssetsTab.DemoLibrary) Dispatcher.UIThread.Post(EnsureDemoLibraryBuilt);
        };
        Unloaded += (_, _) =>
        {
            UnsubscribeAll();
            ReleaseTileThumbnails();
            ReleaseLibraryThumbnails();
            libraryBuilt = false;
            tileThumbnailsReleased = true;
        };

        Dispatcher.UIThread.Post(() => Setup(GetDefaultAssetsPath()));
    }

    #region assetManager

    private static string? GetDefaultAssetsPath()
    {
        if (!ProjectManager.IsCurrentLoaded) return null;
        string assetsPath = Path.Combine(ProjectManager.CurrentProjectPath!, "Assets");
        return Directory.Exists(assetsPath) ? assetsPath : ProjectManager.CurrentProjectPath;
    }

    private void SyncAssetManagerSubscription()
    {
        AssetManager? current = ProjectManager.AssetManager;
        if (ReferenceEquals(subscribedAssetManager, current)) return;

        subscribedAssetManager?.AssetLoadStateChanged -= OnAssetLoadStateChanged;
        subscribedAssetManager = current;
        subscribedAssetManager?.AssetLoadStateChanged += OnAssetLoadStateChanged;
    }

    private void UnsubscribeAssetManager()
    {
        if (subscribedAssetManager == null) return;
        subscribedAssetManager.AssetLoadStateChanged -= OnAssetLoadStateChanged;
        subscribedAssetManager = null;
    }

    private void SyncWorldSubscription()
    {
        if (subscribedToWorlds) return;
        WorldManager.WorldsChanged += OnWorldsChanged;
        subscribedToWorlds = true;
    }

    private void UnsubscribeWorlds()
    {
        if (!subscribedToWorlds) return;
        WorldManager.WorldsChanged -= OnWorldsChanged;
        subscribedToWorlds = false;
    }

    private void OnWorldsChanged() => Dispatcher.UIThread.Post(RefreshWorldAssetStates);

    /// <summary>
    /// Re-applies the standard loaded/unloaded tint to visible world cards after the loaded
    /// set changes (load, unload, active switch, project transition). Non-world assets keep
    /// using their AssetManager load-state event.
    /// </summary>
    private void RefreshWorldAssetStates()
    {
        foreach (string assetId in worldAssetTintIds)
        {
            if (assetTintSetters.TryGetValue(assetId, out Action<IBrush>? setter))
                setter(GetTintForState(GetAssetLoadState(assetId)));
        }
    }

    /// <summary>
    /// Resolves the tint state for one asset. Worlds do not have an AssetManager importer,
    /// so their "loaded" state is membership in the editor's loaded-world set; every other
    /// asset keeps the normal AssetManager state.
    /// </summary>
    private static AssetLoadState GetAssetLoadState(string assetId)
    {
        AssetMetadata? metadata = AssetDatabase.GetAssetMetadataByID(assetId);
        if (metadata?.Type == AssetType.World)
        {
            return IsWorldAssetLoaded(metadata)
                ? AssetLoadState.Loaded
                : AssetLoadState.Unloaded;
        }

        return ProjectManager.AssetManager?.GetLoadState(assetId) ?? AssetLoadState.Unloaded;
    }

    private static bool IsWorldAsset(string assetId) =>
        AssetDatabase.GetAssetMetadataByID(assetId)?.Type == AssetType.World;

    private void OnAssetLoadStateChanged(string assetId, AssetLoadState state) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (assetTintSetters.TryGetValue(assetId, out Action<IBrush>? setter))
                setter(GetTintForState(GetAssetLoadState(assetId)));
        });

    private static IBrush GetTintForState(AssetLoadState state) => state switch
    {
        AssetLoadState.Loaded => TintLoaded,
        AssetLoadState.Loading => TintLoading,
        _ => TintUnloaded,
    };

    private void ApplyAssetTint(string assetId, Action<IBrush> setter)
    {
        assetTintSetters[assetId] = setter;
        if (IsWorldAsset(assetId)) worldAssetTintIds.Add(assetId);
        setter(GetTintForState(GetAssetLoadState(assetId)));
    }

    private static bool IsWorldAssetLoaded(AssetMetadata asset)
    {
        if (asset.Type != AssetType.World) return false;
        return WorldManager.FindLoadedWorld(asset.ID, asset.RelativePath) != null;
    }

    /// <summary>
    /// Loads a texture preview bitmap from disk, for thumbnailing texture asset tiles.
    /// The image is decoded at <see cref="ThumbnailDecodeWidth"/>, not at native size, so a
    /// large texture costs kilobytes of native memory instead of tens of megabytes.
    /// </summary>
    private static async Task<Bitmap?> LoadTexturePreviewAsync(string filePath)
    {
        try
        {
            using FileStream stream = File.OpenRead(filePath);
            return await Task.Run(() => Bitmap.DecodeToWidth(stream, ThumbnailDecodeWidth));
        }
        catch (Exception ex)
        {
            Debug.Error($"Failed to load texture preview: {ex.Message}");
            return null;
        }
    }

    #endregion

    #region demoLibrary

    private Button CreateWindowTab(string tooltip, MaterialIconKind iconKind, AssetsTab tab)
    {
        Button button = new()
        {
            Classes = { "asset-window-tab" },
            Content = new MaterialIcon
            {
                Kind = iconKind,
                Width = 17,
                Height = 17,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(button, tooltip);
        AutomationProperties.SetName(button, tooltip + " page");
        button.Click += (_, _) => SelectAssetsTab(tab);
        return button;
    }

    private void SelectAssetsTab(AssetsTab tab, bool force = false)
    {
        if (activeTab == tab && !force) return;
        activeTab = tab;
        assetsPage.IsVisible = tab == AssetsTab.Assets;
        libraryPage.IsVisible = tab == AssetsTab.DemoLibrary;
        SetTabSelected(assetsTabButton, tab == AssetsTab.Assets);
        SetTabSelected(demoTabButton, tab == AssetsTab.DemoLibrary);
        if (tab == AssetsTab.DemoLibrary) EnsureDemoLibraryBuilt();
    }

    private static void SetTabSelected(Button button, bool selected)
    {
        if (selected) button.Classes.Add("selected");
        else button.Classes.Remove("selected");

        IBrush brush = selected ? Brushes.White : EditorColor.FromRGB(150, 150, 150);
        button.Foreground = brush;
        if (button.Content is MaterialIcon icon) icon.Foreground = brush;
    }

    /// <summary>
    /// Loads the built-in library once per window. Cards are built even when a project is
    /// not loaded; only the "add to project" action depends on one.
    /// </summary>
    private void EnsureDemoLibraryBuilt()
    {
        if (libraryBuilt) return;
        libraryBuilt = true;

        libraryEntries.Clear();
        libraryEntries.AddRange(DemoLibraryCatalog.Load());
        BuildLibraryCards();
        ApplyLibraryFilter();
        UpdateLibraryProjectState();
    }

    private void BuildLibraryCards()
    {
        ReleaseLibraryThumbnails();
        libraryGrid.Children.Clear();
        libraryCards.Clear();
        libraryCardEntries.Clear();
        libraryAddButtons.Clear();
        selectedLibraryPath = null;
        libraryThumbnailCancellation = new CancellationTokenSource();
        CancellationToken token = libraryThumbnailCancellation.Token;

        foreach (DemoLibraryEntry entry in libraryEntries)
        {
            Border card = BuildLibraryCard(entry, token);
            libraryCards.Add(card);
            libraryGrid.Children.Add(card);
        }

        if (libraryEntries.Count == 0)
        {
            libraryEmptyText.Text = $"No DSDF models were found in '{DemoLibraryCatalog.RootPath}'.";
            libraryEmptyText.IsVisible = true;
        }
        else
        {
            libraryEmptyText.IsVisible = false;
        }
    }

    private Border BuildLibraryCard(DemoLibraryEntry entry, CancellationToken token)
    {
        Border card = new()
        {
            Width = 123,
            Height = 178,
            Margin = new Thickness(5),
            Background = LibraryCardBackground,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            BoxShadow = BoxShadows.Parse("0 6 16 0 #A0000000"),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        ToolTip.SetTip(card, entry.Description);
        AutomationProperties.SetName(card, "Demo model: " + entry.Name);

        Grid layout = new()
        {
            RowDefinitions =
            {
                new RowDefinition(104, GridUnitType.Pixel),
                new RowDefinition(1, GridUnitType.Star),
                new RowDefinition(27, GridUnitType.Pixel),
            },
        };

        Border thumbnailHost = new()
        {
            Margin = new Thickness(5, 5, 5, 0),
            Background = EditorColor.FromRGB(14, 14, 14),
            CornerRadius = new CornerRadius(4),
            ClipToBounds = true,
        };
        Grid thumbnailLayer = new();
        thumbnailHost.Child = thumbnailLayer;
        Grid.SetRow(thumbnailHost, 0);
        layout.Children.Add(thumbnailHost);

        StackPanel text = new()
        {
            Margin = new Thickness(8, 3, 8, 0),
            Spacing = 0,
        };
        text.Children.Add(new TextBlock
        {
            Text = entry.Name,
            Classes = { "asset-library-name" },
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        text.Children.Add(new TextBlock
        {
            Text = entry.CategoryLabel,
            Classes = { "asset-library-category" },
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetRow(text, 1);
        layout.Children.Add(text);

        Grid footer = new()
        {
            Margin = new Thickness(8, 0, 5, 3),
        };
        footer.Children.Add(new TextBlock
        {
            Text = entry.NodeCountLabel,
            Classes = { "asset-library-meta" },
            VerticalAlignment = VerticalAlignment.Center,
        });
        Button addButton = new()
        {
            Content = new TextBlock
            {
                Text = "Import",
                Classes = { "asset-library-import-text" },
            },
            Classes = { "asset-library-add" },
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = ProjectManager.IsCurrentLoaded,
        };
        ToolTip.SetTip(addButton, "Import this model into the project");
        AutomationProperties.SetName(addButton, "Import demo: " + entry.Name);
        addButton.Click += (_, _) => _ = AddDemoToProjectAsync(entry);
        footer.Children.Add(addButton);
        libraryAddButtons.Add(addButton);
        Grid.SetRow(footer, 2);
        layout.Children.Add(footer);

        card.Child = layout;
        card.Tapped += (_, e) =>
        {
            if (IsLibraryAddButtonSource(e.Source)) return;
            SelectLibraryCard(entry);
        };
        card.DoubleTapped += (_, e) =>
        {
            if (IsLibraryAddButtonSource(e.Source)) return;
            OpenDemoEntry(entry);
        };
        card.PointerEntered += (_, _) =>
        {
            if (!string.Equals(selectedLibraryPath, entry.FilePath, StringComparison.Ordinal))
                card.Background = LibraryCardHover;
        };
        card.PointerExited += (_, _) =>
        {
            if (!string.Equals(selectedLibraryPath, entry.FilePath, StringComparison.Ordinal))
                card.Background = LibraryCardBackground;
        };

        ContextMenu menu = EditorMenus.Create();
        menu.Items.Add(EditorMenus.HeaderItem("Open in Geometry Editor", MaterialIconKind.GraphOutline,
            () => OpenDemoEntry(entry)));
        menu.Items.Add(EditorMenus.HeaderItem("Import to Project", MaterialIconKind.Plus,
            () => _ = AddDemoToProjectAsync(entry)));
        menu.Items.Add(new Separator());
        menu.Items.Add(EditorMenus.HeaderItem("Copy Path", MaterialIconKind.ContentCopy,
            () => CopyToClipboard(entry.FilePath)));
        menu.Items.Add(EditorMenus.HeaderItem("Show in Explorer", MaterialIconKind.FolderOpen,
            () => Process.Start("explorer.exe", $"/select,\"{entry.FilePath}\"")));
        card.ContextMenu = menu;

        libraryCardEntries[card] = entry;
        _ = LoadLibraryThumbnailAsync(thumbnailLayer, entry, token);
        return card;
    }

    private void SelectLibraryCard(DemoLibraryEntry entry)
    {
        selectedLibraryPath = entry.FilePath;
        foreach ((Border card, DemoLibraryEntry candidate) in libraryCardEntries)
        {
            bool selected = string.Equals(candidate.FilePath, entry.FilePath, StringComparison.Ordinal);
            card.Background = selected ? LibraryCardSelected : LibraryCardBackground;
        }
    }

    private async Task LoadLibraryThumbnailAsync(Grid thumbnailLayer, DemoLibraryEntry entry,
        CancellationToken token)
    {
        Bitmap? bitmap;
        try
        {
            bitmap = await DsdfThumbnailRenderer.RenderAsync(entry.FilePath, 124, 104, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (bitmap == null) return;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (token.IsCancellationRequested || !libraryBuilt)
            {
                bitmap.Dispose();
                return;
            }

            // Keep the badge above the image by inserting at the back of the layer.
            libraryThumbnails.Add(bitmap);
            thumbnailLayer.Children.Insert(0, new Image
            {
                Source = bitmap,
                Stretch = Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            });
        });
    }

    private void ApplyLibraryFilter()
    {
        if (!libraryBuilt) return;
        string filter = librarySearchField.Text?.Trim() ?? string.Empty;
        int visible = 0;
        foreach (Border card in libraryCards)
        {
            if (!libraryCardEntries.TryGetValue(card, out DemoLibraryEntry? entry)) continue;
            bool match = filter.Length == 0 ||
                         entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                         entry.Description.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                         entry.CategoryLabel.Contains(filter, StringComparison.OrdinalIgnoreCase);
            card.IsVisible = match;
            if (match) visible++;
        }

        libraryCountText.Text = $"{visible} model{(visible == 1 ? string.Empty : "s")}";
        if (libraryEntries.Count > 0 && visible == 0)
        {
            libraryEmptyText.Text = $"No models match \"{filter}\".";
            libraryEmptyText.IsVisible = true;
        }
        else
        {
            libraryEmptyText.IsVisible = false;
        }
    }

    private void ReleaseLibraryThumbnails()
    {
        libraryThumbnailCancellation?.Cancel();
        libraryThumbnailCancellation?.Dispose();
        libraryThumbnailCancellation = null;
        foreach (Bitmap bitmap in libraryThumbnails) bitmap.Dispose();
        libraryThumbnails.Clear();
    }

    private void UpdateLibraryProjectState()
    {
        bool loaded = ProjectManager.IsCurrentLoaded;
        importDsdfButton.IsEnabled = loaded;
        foreach (Button button in libraryAddButtons) button.IsEnabled = loaded;
    }

    private void OpenDemoEntry(DemoLibraryEntry entry)
    {
        if (GeometryEditorLauncher.OpenDocument(entry.FilePath) is null)
            Debug.Warning($"Demo Library: could not open '{entry.Name}'");
    }

    private async Task AddDemoToProjectAsync(DemoLibraryEntry entry)
    {
        DsdfAssetImportResult result = await DsdfAssetImport.ImportDemoAsync(entry);
        if (!result.Success)
        {
            Debug.Warning($"Demo Library: could not add '{entry.Name}': {result.Error}");
            return;
        }

        Debug.Info(result.Copied
            ? $"Demo Library: added '{entry.Name}' to Assets/{DsdfAssetImport.DemoLibraryFolderName}"
            : $"Demo Library: '{entry.Name}' is already in the project");
        if (currentPath.Contains(AssetDatabase.AssetsPath, StringComparison.OrdinalIgnoreCase))
            Dispatcher.UIThread.Post(() => LoadAssetsAtPathNew(currentPath));
    }

    private static bool IsLibraryAddButtonSource(object? source)
    {
        Control? current = source as Control;
        while (current != null)
        {
            if (current is Button button && button.Classes.Contains("asset-library-add")) return true;
            current = current.Parent as Control;
        }
        return false;
    }

    /// <summary>
    /// Opens the file picker and imports one or more DSDF models into the current folder.
    /// Invalid files are reported and skipped; the asset database is refreshed for the
    /// files that pass validation.
    /// </summary>
    private async Task ImportDsdfFilesAsync()
    {
        if (!ProjectManager.IsCurrentLoaded || string.IsNullOrEmpty(currentPath))
        {
            Debug.Warning("DSDF import: open a project and a folder before importing models.");
            return;
        }

        IStorageProvider? provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider == null) return;
        IReadOnlyList<IStorageFile> files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import DSDF models",
            AllowMultiple = true,
            FileTypeFilter = [DsdfAssetImport.DsdfFileType],
        });
        if (files.Count == 0) return;

        int imported = 0;
        foreach (IStorageFile file in files)
        {
            string? source = TryGetLocalPath(file);
            if (source == null)
            {
                Debug.Warning($"DSDF import: '{file.Name}' is not a local file.");
                continue;
            }

            DsdfAssetImportResult result = await DsdfAssetImport.ImportFileAsync(source, currentPath);
            if (!result.Success)
            {
                Debug.Warning($"DSDF import: '{file.Name}': {result.Error}");
                continue;
            }
            imported++;
        }

        if (imported > 0)
        {
            Debug.Info($"DSDF import: {imported} model{(imported == 1 ? string.Empty : "s")} imported.");
            Dispatcher.UIThread.Post(() => LoadAssetsAtPathNew(currentPath));
        }
    }

    private static string? TryGetLocalPath(IStorageFile file)
    {
        try
        {
            Uri path = file.Path;
            return path.IsFile ? path.LocalPath : null;
        }
        catch
        {
            return null;
        }
    }

    #endregion
    #region contextMenu

    private void AttachBackgroundContextMenu()
    {
        ContextMenu menu = EditorMenus.Create();
        backgroundContextMenu = menu;
        menu.Items.Add(EditorMenus.HeaderItem("Import .dsdf model…", MaterialIconKind.CubeOutline,
            () => _ = ImportDsdfFilesAsync()));
        menu.Items.Add(new Separator());
        menu.Items.Add(EditorMenus.HeaderItem("Show in Explorer", MaterialIconKind.FolderOpen, () =>
        {
            if (!string.IsNullOrEmpty(currentPath) && Directory.Exists(currentPath)) Process.Start("explorer.exe", currentPath);
        }));
        menu.Items.Add(new Separator());
        menu.Items.Add(EditorMenus.HeaderItem("New Folder", MaterialIconKind.FolderPlus, () => CreateNewAsset(true)));
        menu.Items.Add(EditorMenus.HeaderItem("New World", MaterialIconKind.WorldWideWeb, () => _ = CreateNewWorldAsync()));
        menu.Items.Add(new Separator());
        menu.Items.Add(EditorMenus.HeaderItem("New Component", MaterialIconKind.CodeBraces, () =>
            CreateNewAsset(false, "cs", ComponentTemplate, "NewComponent", "NewComponent")));
        menu.Items.Add(EditorMenus.HeaderItem("New System", MaterialIconKind.Cog, () =>
            CreateNewAsset(false, "cs", SystemTemplate, "NewSystem", "NewSystem")));
        menu.Items.Add(EditorMenus.HeaderItem("New Singleton", MaterialIconKind.Numeric1Circle, () =>
            CreateNewAsset(false, "cs", SingletonTemplate, "NewSingleton", "NewSingleton")));
        menu.Items.Add(EditorMenus.HeaderItem("New Script", MaterialIconKind.FileCode, () =>
            CreateNewAsset(false, "cs", BlankTemplate, "NewScript")));
        menu.Items.Add(EditorMenus.HeaderItem("New Compute Shader", MaterialIconKind.Chip, () =>
            CreateNewAsset(false, "cs", ComputeShaderTemplate, "NewShader", "NewShader")));
        menu.Items.Add(EditorMenus.HeaderItem("New Post Process Shader", MaterialIconKind.Image, () =>
            CreateNewAsset(false, "cs", PostProcessShaderTemplate, "NewPostProcessShader", "NewPostProcessShader")));
        menu.Items.Add(EditorMenus.HeaderItem("New Post Process Effect", MaterialIconKind.Image, () =>
            CreateNewAsset(false, "cs", PostProcessEffectTemplate, "NewPostProcessEffect", "NewPostProcessEffect")));
        menu.Items.Add(new Separator());
        menu.Items.Add(EditorMenus.HeaderItem("New Text File", MaterialIconKind.FileDocument, () => CreateNewAsset(false, "txt", "")));
        menu.Items.Add(EditorMenus.HeaderItem("New JSON File", MaterialIconKind.CodeJson, () => CreateNewAsset(false, "json", "{\n    \n}")));

        // Shared between tile mode and table mode - a ContextMenu isn't part of the
        // visual tree until opened, so one instance can serve both owner controls.
        scrollViewer.ContextMenu = menu;
        tableView.ContextMenu = menu;
    }

    private async Task CreateNewWorldAsync()
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        await EditorWorlds.CreateWorldInteractiveAsync(owner, currentPath);
    }

    private void CreateNewAsset(
        bool isFolder,
        string extension = "",
        string defaultContent = "",
        string? defaultName = null,
        string? classNameToken = null)
    {
        // Creating assets without a project has no valid destination folder and
        // used to throw from the file watcher - refuse instead.
        if (!ProjectManager.IsCurrentLoaded || string.IsNullOrEmpty(currentPath) || !Directory.Exists(currentPath))
        {
            Debug.Warning("Cannot create assets: no project is loaded");
            return;
        }

        string targetPath = currentPath;

        Border tempItem = new Border { Classes = { "asset-tile-editor" } };
        StackPanel itemStack = new() { Classes = { "asset-tile-editor-stack" } };
        itemStack.Children.Add(isFolder
            ? new MaterialIcon { Kind = MaterialIconKind.Folder, Width = 48, Height = 48, Foreground = EditorColor.FromColor(ColorPalette.Mint) }
            : CreateFileIcon($".{extension}", 48));

        TextBox nameBox = new()
        {
            // Use the caller-supplied default name when provided (e.g. "NewSystem"
            // for the system template) instead of the generic "NewCSFile".
            Text = isFolder ? "New Folder" : (defaultName ?? $"New{extension.ToUpper()}File"),
            MaxLength = 50,
            Classes = { "asset-rename-box" },
        };
        itemStack.Children.Add(nameBox);
        if (!isFolder && !string.IsNullOrEmpty(extension))
            itemStack.Children.Add(new TextBlock { Text = $".{extension.ToUpper()}", Classes = { "asset-tile-subtitle" } });

        tempItem.Child = itemStack;
        assetsTileGrid.Children.Insert(0, tempItem); // Note: temp creation UI only renders in Tiles view (matches prior behavior)
        nameBox.Focus();
        nameBox.SelectAll();

        bool completed = false;
        void CompleteCreation(bool cancel)
        {
            if (completed) return;
            completed = true;
            if (!cancel)
            {
                string newName = SanitizeFileName(nameBox.Text ?? string.Empty);
                if (!string.IsNullOrEmpty(newName))
                {
                    Task.Run(() => CreateFileOrFolderAsync(
                        newName, isFolder, extension, defaultContent, targetPath, classNameToken));
                }
            }
            assetsTileGrid.Children.Remove(tempItem);
        }

        nameBox.KeyDown += (s, e) =>
        {
            if (e.Key == Key.Enter) { CompleteCreation(false); e.Handled = true; }
            else if (e.Key == Key.Escape) { CompleteCreation(true); e.Handled = true; }
        };
        nameBox.LostFocus += (s, e) => Dispatcher.UIThread.Post(() => CompleteCreation(true), DispatcherPriority.Background);

        UpdateTileColumns();
    }

    private static async void CreateFileOrFolderAsync(
        string name,
        bool isFolder,
        string extension,
        string defaultContent,
        string targetPath,
        string? classNameToken = null)
    {
        try
        {
            // Re-check: the project may have been closed while the inline rename
            // box was open, in which case targetPath is no longer valid.
            if (!ProjectManager.IsCurrentLoaded || string.IsNullOrEmpty(targetPath) || !Directory.Exists(targetPath))
            {
                Debug.Warning("Cannot create assets: no project is loaded");
                return;
            }

            if (isFolder)
            {
                string folderPath = Path.Combine(targetPath, name);
                if (Directory.Exists(folderPath))
                {
                    Debug.Warning($"Cannot create folder '{name}': it already exists");
                    return;
                }
                Directory.CreateDirectory(folderPath);
            }
            else
            {
                string fileName = extension == "cs" ? name : $"{name}.{extension}";
                if (!fileName.EndsWith($".{extension}")) fileName += $".{extension}";

                string filePath = Path.Combine(targetPath, fileName);
                // Never replace an existing file with the template - that silently destroys
                // whatever the user had in it.
                if (File.Exists(filePath))
                {
                    Debug.Warning($"Cannot create '{fileName}': a file with that name already exists");
                    return;
                }

                string content = defaultContent;
                if (classNameToken != null)
                {
                    string className = BuildClassName(
                        Path.GetFileNameWithoutExtension(fileName), classNameToken);
                    content = content.Replace(classNameToken, className, StringComparison.Ordinal);
                    Debug.Info($"Created script type '{className}' from '{fileName}'");
                }

                await File.WriteAllTextAsync(filePath, content);
            }
            Debug.Info($"Created {(isFolder ? "folder" : "file")}: {name}");

            // Explicitly refresh the folder. The file watcher normally handles
            // this, but on a fresh project (or on some Windows filesystem configs)
            // the Created event can be delayed or missed entirely, leaving the
            // file invisible until the user navigates away and back.
            await Dispatcher.UIThread.InvokeAsync(() => AssetDatabase.RefreshFolder(targetPath));
        }
        catch (Exception ex)
        {
            Debug.Error($"Failed to create {(isFolder ? "folder" : "file")}: {name}", ex);
        }
    }

    /// <summary>
    /// Converts the script file name into a valid C# type identifier. Characters that
    /// cannot appear in an identifier (spaces, punctuation) become underscores, a
    /// leading digit is prefixed with an underscore, and a keyword is escaped so the
    /// generated template always compiles.
    /// </summary>
    private static string BuildClassName(string rawName, string fallback)
    {
        string trimmed = rawName.Trim();
        System.Text.StringBuilder builder = new(trimmed.Length);
        foreach (char character in trimmed)
        {
            builder.Append(char.IsLetterOrDigit(character) || character == '_'
                ? character
                : '_');
        }

        string identifier = builder.ToString();
        if (identifier.Length == 0) return fallback;

        if (!char.IsLetter(identifier[0]) && identifier[0] != '_')
            identifier = "_" + identifier;

        if (SyntaxFacts.GetKeywordKind(identifier) != SyntaxKind.None ||
            SyntaxFacts.GetContextualKeywordKind(identifier) != SyntaxKind.None)
        {
            identifier = "_" + identifier;
        }

        return identifier;
    }

    #endregion
    #region scriptTemplates

    private const string ComponentTemplate =
        "using DivisionEngine;\n" +
        "using DivisionEngine.Components;\n" +
        "using DivisionEngine.Components.FieldAttributes;\n" +
        "using DivisionEngine.MathUtilities;\n\n" +
        "public class NewComponent : IComponent\n" +
        "{\n" +
        "    [Range(0f, 1f)] public float demoValue;\n\n" +
        "    public NewComponent()\n" +
        "    {\n" +
        "        demoValue = 1f;\n" +
        "    }\n\n" +
        "    public IComponent Clone() => new NewComponent\n" +
        "    {\n" +
        "        demoValue = demoValue,\n" +
        "    };\n" +
        "}\n";

    private const string SystemTemplate =
        "using DivisionEngine;\n\n" +
        "public class NewSystem : SystemBase\n" +
        "{\n" +
        "    public override void Update()\n" +
        "    {\n" +
        "        // Called once per frame.\n" +
        "    }\n" +
        "}\n";

    private const string SingletonTemplate =
        "using DivisionEngine;\n" +
        "using DivisionEngine.Components;\n\n" +
        "/// <summary>\n" +
        "/// A globally-accessible component. Only one instance should exist per world.\n" +
        "/// </summary>\n" +
        "public class NewSingleton : IComponent\n" +
        "{\n" +
        "    public static NewSingleton? Instance { get; private set; }\n\n" +
        "    public NewSingleton()\n" +
        "    {\n" +
        "        Instance = this;\n" +
        "    }\n\n" +
        "    public IComponent Clone() => new NewSingleton();\n" +
        "}\n";

    private const string BlankTemplate =
        "using DivisionEngine;\n" +
        "using DivisionEngine.Components;\n" +
        "using DivisionEngine.Components.FieldAttributes;\n" +
        "using DivisionEngine.MathUtilities;\n\n" +
        "// Add your code here.\n";

    // DivisionCompute shaders: plain fields become uniforms, [ShaderResource] fields
    // become GPU resources, and the [Kernel] method runs once per thread.
    private const string ComputeShaderTemplate =
        "using DivisionEngine.Graphics;\n" +
        "using U3 = DivisionEngine.MathLib.uint3;\n\n" +
        "[Shader]\n" +
        "public struct NewShader\n" +
        "{\n" +
        "    [ShaderResource] public RWBuffer<float> Buffer;\n\n" +
        "    [Kernel(8, 8, 1)]\n" +
        "    public void Execute(U3 id)\n" +
        "    {\n" +
        "        Buffer[id.x] = id.x;\n" +
        "    }\n" +
        "}\n";

    // Custom post-process shader: the input/output fields and Execute kernel are the
    // contract. width/height/time/deltaTime/frameCount/aspect are filled in by the
    // renderer; every other uniform comes from the matching component field.
    private const string PostProcessShaderTemplate = """
        using DivisionEngine;
        using DivisionEngine.Graphics;
        using DivisionEngine.MathLib;
        using DivisionEngine.Rendering;

        [Shader]
        [CustomPostProcess]
        public struct NewPostProcessShader
        {
            public float width;
            public float height;
            public float intensity;

            [ShaderResource] public RWTexture2D<float4> inputTexture;
            [ShaderResource] public RWTexture2D<float4> outputTexture;

            [Kernel(8, 8, 1)]
            public void Execute(uint3 id)
            {
                int2 pixel = new int2((int)id.x, (int)id.y);
                if (pixel.x >= width || pixel.y >= height) return;

                // Replace this with the effect. The result is the next effect's input.
                float3 color = inputTexture[pixel].xyz * intensity;
                outputTexture[pixel] = new float4(color, 1f);
            }
        }
        """;

    private const string PostProcessEffectTemplate = """
        using DivisionEngine.Components.FieldAttributes;
        using DivisionEngine.Components.SDFs.Effects;
        using DivisionEngine.Rendering;

        [CustomPostProcess(typeof(NewPostProcessShader))]
        public class NewPostProcessEffect : CustomPostProcessComponent
        {
            [Range(0f, 2f)] public float intensity = 1f;
        }
        """;

    #endregion
    #region navigation

    private void DirectoryField_TextChanged(object? sender, TextChangedEventArgs e)
    {
        string? newPath = directoryField.Text;
        if (string.IsNullOrEmpty(newPath) || !Directory.Exists(newPath)) return;
        currentPath = newPath;
        Debug.Info($"Directory field updating assets path to: {currentPath}");
        Dispatcher.UIThread.Post(() => LoadAssetsAtPathNew(newPath));
    }

    public static void LoadAssetsForCurrentProject()
    {
        ValidateWindows();
        foreach (AssetsWindow? window in currentWindows)
        {
            string? path = string.IsNullOrEmpty(window!.currentPath) ? GetDefaultAssetsPath() : window.currentPath;
            window.Setup(path);
        }
    }

    public static void LoadAssets(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        ValidateWindows();
        foreach (AssetsWindow? window in currentWindows) window!.Setup(path);
    }

    private static void ValidateWindows()
    {
        foreach (AssetsWindow? window in currentWindows.ToArray())
        {
            if (window == null || !window.IsLoaded)
            {
                window?.UnsubscribeAll();
                currentWindows.Remove(window);
            }
        }
    }

    private void UnsubscribeAll()
    {
        if (subscribedToFolderEvents)
        {
            AssetDatabase.FolderChanged -= OnAssetFolderChanged;
            subscribedToFolderEvents = false;
        }
        UnsubscribeAssetManager();
        UnsubscribeWorlds();
    }

    private void SubscribeToFolderEventsIfNeeded()
    {
        if (subscribedToFolderEvents) return;
        AssetDatabase.FolderChanged += OnAssetFolderChanged;
        subscribedToFolderEvents = true;
    }

    private bool Setup(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            Debug.Warning("Assets window: no project loaded, showing empty state");
            ShowNoProjectState();
            return false;
        }
        SetAssetContextMenuEnabled(true);
        projectAssetsButton.IsEnabled = true;
        currentPath = path;
        if (path == directoryField.Text) Dispatcher.UIThread.Post(() => LoadAssetsAtPathNew(path));
        else directoryField.Text = path;
        return true;
    }

    /// <summary>
    /// Puts the window into the "no project loaded" state: clears the asset grid,
    /// shows the empty-state folder icon and disables asset creation, which would
    /// otherwise write into an empty path and crash.
    /// </summary>
    private void ShowNoProjectState()
    {
        currentPath = string.Empty;
        directoryField.PlaceholderText = "No Project Loaded";
        directoryField.Text = string.Empty;
        itemCountText.Text = "0 items";

        assetTintSetters.Clear();
        worldAssetTintIds.Clear();
        ReleaseTileThumbnails();
        assetsTileGrid.Children.Clear();
        rowItems.Clear();
        tileIdentifiers.Clear();
        tileHovered.Clear();
        rowItemsByIdentifier.Clear();
        ClearSelection();

        ShowEmptyState("No Project Loaded");
        SetAssetContextMenuEnabled(false);
        projectAssetsButton.IsEnabled = false;
        UpdateLibraryProjectState();
    }

    /// <summary>
    /// Enables or disables the asset background context menu (create file/folder),
    /// so creation actions are unreachable while no project is loaded.
    /// </summary>
    private void SetAssetContextMenuEnabled(bool enabled)
    {
        if (backgroundContextMenu == null) return;
        scrollViewer.ContextMenu = enabled ? backgroundContextMenu : null;
        tableView.ContextMenu = enabled ? backgroundContextMenu : null;
    }

    /// <summary>
    /// Jumps back to the current project's Assets folder from anywhere in the tree.
    /// The button is disabled while no project is loaded.
    /// </summary>
    private void NavigateToProjectAssets()
    {
        string? assetsPath = GetDefaultAssetsPath();
        if (assetsPath == null) return;

        Setup(assetsPath);
    }

    private bool NavigateUpOneLevel()
    {
        if (string.IsNullOrEmpty(currentPath)) return false;
        DirectoryInfo? parent = new DirectoryInfo(currentPath).Parent;
        if (parent == null) return false;
        Dispatcher.UIThread.Post(() => Setup(parent.FullName));
        return true;
    }

    private void ToggleViewState()
    {
        CurrentView = CurrentView == ViewState.Tiles ? ViewState.List : ViewState.Tiles;
        viewButtonIcon.Kind = CurrentView == ViewState.Tiles ? MaterialIconKind.FormatListBulleted : MaterialIconKind.ViewGrid;
        Setup(currentPath);
    }

    private void LoadAssetsAtPathNew(string path)
    {
        try
        {
            assetTintSetters.Clear();
            worldAssetTintIds.Clear();
            // Free the previous tiles' thumbnails before the grid (and their Image
            // controls) are discarded.
            ReleaseTileThumbnails();
            assetsTileGrid.Children.Clear();
            rowItems.Clear();
            tileIdentifiers.Clear();
            tileHovered.Clear();
            rowItemsByIdentifier.Clear();
            HideEmptyState();

            string assetsRoot = Path.Combine(ProjectManager.CurrentProjectPath!, "Assets");
            if (path.StartsWith(assetsRoot)) LoadAssetsUsingDatabase(path);
            else LoadAssetsUsingFileSystem(path);

            ClearSelection();
        }
        catch (Exception ex)
        {
            Debug.Error("Failed to load assets", ex);
            ShowEmptyState($"Error: {ex.Message}");
            itemCountText.Text = "Error";
        }
    }

    private void LoadAssetsUsingDatabase(string path)
    {
        if (!ProjectManager.IsCurrentLoaded || AssetDatabase.Folders.Count == 0) { LoadAssetsUsingFileSystem(path); return; }

        DirectoryInfo pathInfo = new(path);
        if (!pathInfo.Exists) { ShowEmptyState("Directory does not exist"); itemCountText.Text = "0 items"; return; }

        string relativePath = AssetDatabase.GetProjectRelativePath(path);
        if (relativePath == ".") relativePath = "";

        DirectoryInfo[] folders = pathInfo.GetDirectories();
        List<AssetMetadata> assets = [.. AssetDatabase.GetAssetsInFolder(relativePath)];
        if (currentFilter != AssetType.None) assets = [.. assets.Where(a => a.Type == currentFilter)];

        PopulateItems(folders, null, assets);

        int total = folders.Length + assets.Count;
        itemCountText.Text = $"{total} item{(total != 1 ? "s" : "")}";
        if (total == 0) ShowEmptyState("No Assets");
    }

    private void LoadAssetsUsingFileSystem(string path)
    {
        DirectoryInfo pathInfo = new(path);
        if (!pathInfo.Exists) { ShowEmptyState("Directory does not exist"); itemCountText.Text = "0 items"; return; }

        DirectoryInfo[] folders = pathInfo.GetDirectories();
        FileInfo[] files = pathInfo.GetFiles();
        PopulateItems(folders, files, null);

        int total = folders.Length + files.Length;
        itemCountText.Text = $"{total} item{(total != 1 ? "s" : "")}";
        if (total == 0) ShowEmptyState("No Items");
    }

    private void PopulateItems(IEnumerable<DirectoryInfo> folders, IEnumerable<FileInfo>? files, IEnumerable<AssetMetadata>? assets)
    {
        scrollViewer.IsVisible = CurrentView == ViewState.Tiles;
        tableView.IsVisible = CurrentView == ViewState.List;

        if (CurrentView == ViewState.Tiles)
        {
            foreach (DirectoryInfo folder in folders) CreateFolderTile(folder);
            if (files != null) foreach (FileInfo file in files) CreateFileTile(file);
            if (assets != null) foreach (AssetMetadata asset in assets) CreateAssetTile(asset);
            UpdateTileColumns();
        }
        else
        {
            foreach (DirectoryInfo folder in folders) AddFolderRow(folder);
            if (files != null) foreach (FileInfo file in files) AddFileRow(file);
            if (assets != null) foreach (AssetMetadata asset in assets) AddAssetRow(asset);
        }
    }

    private static async Task<long> AccumulateFolderSize(DirectoryInfo pathInfo)
    {
        long totalSize = 0;
        int taskDelayTracker = 10;
        EnumerationOptions options = new() { IgnoreInaccessible = true, MaxRecursionDepth = int.MaxValue, RecurseSubdirectories = true };

        foreach (FileInfo file in pathInfo.EnumerateFiles("*", options))
        {
            totalSize += file.Length;
            if (--taskDelayTracker < 0) { await Task.Delay(1); taskDelayTracker = 10; }
        }
        return totalSize;
    }

    private void UpdateTileColumns()
    {
        if (CurrentView != ViewState.Tiles) return;
        double availableWidth = scrollViewer.Bounds.Width;
        if (scrollViewer.VerticalScrollBarVisibility == ScrollBarVisibility.Auto) availableWidth -= 18;
        if (availableWidth <= 0) return;
        int newColumns = math.max(1, (int)(availableWidth / 90));
        if (assetsTileGrid.Columns != newColumns) assetsTileGrid.Columns = newColumns;
    }

    #endregion
    #region selection

    private void OnGlobalSelectionChanged(object? selection)
    {
        if (selection is string assetId && AssetDatabase.GetAssetMetadataByID(assetId) != null)
            SelectItem(assetId); // Asset selected from elsewhere
        else ClearSelection();
    }

    private void SelectItem(string path)
    {
        selectedItemPath = path;
        UpdateTileHighlights();
        UpdateListSelection(path);
    }

    private void ClearSelection()
    {
        selectedItemPath = null;
        selectedRowItem = null;
        UpdateTileHighlights();
        tableView.SelectedItem = null;
    }

    private void UpdateTileHighlights()
    {
        foreach (var kv in tileIdentifiers) UpdateTileBackground(kv.Key);
    }

    private void UpdateListSelection(string identifier)
    {
        if (rowItemsByIdentifier.TryGetValue(identifier, out AssetRowItem? row))
        {
            tableView.SelectedItem = row;
            selectedRowItem = row;
        }
        else
        {
            tableView.SelectedItem = null;
            selectedRowItem = null;
        }
    }

    #endregion
    #region dragAndDrop

    /// <summary>
    /// One asset whose pointer is down but which has not yet moved far enough to
    /// start a platform drag.
    /// </summary>
    private sealed class PendingAssetDrag
    {
        /// <summary>GUID for an asset drag; null for a folder drag.</summary>
        public string? AssetId { get; init; }
        public required string FullPath { get; init; }
        public bool IsFolder { get; init; }
        public required PointerPressedEventArgs PressArgs { get; init; }
        public required Point StartPosition { get; init; }

        /// <summary>
        /// Selection from before a table row press. The TableView selects a row on
        /// pointer-down; if that turn into a drag we restore this so the properties
        /// panel stays on the entity whose AssetRef field is the drop target.
        /// </summary>
        public (SelectionType Type, object? Value)? PreviousSelection { get; init; }
    }

    private void OnAssetTilePointerPressed(PointerPressedEventArgs e, AssetMetadata asset, string fullPath,
        Border tile)
    {
        if (!e.GetCurrentPoint(tile).Properties.IsLeftButtonPressed || e.ClickCount != 1) return;

        pendingAssetDrag = new PendingAssetDrag
        {
            AssetId = asset.ID,
            FullPath = fullPath,
            IsFolder = false,
            PressArgs = e,
            StartPosition = e.GetPosition(this),
        };
        e.Pointer.Capture(tile);
    }

    private void OnFolderTilePointerPressed(PointerPressedEventArgs e, string folderPath, Border tile)
    {
        if (!e.GetCurrentPoint(tile).Properties.IsLeftButtonPressed || e.ClickCount != 1) return;

        pendingAssetDrag = new PendingAssetDrag
        {
            FullPath = folderPath,
            IsFolder = true,
            PressArgs = e,
            StartPosition = e.GetPosition(this),
        };
        e.Pointer.Capture(tile);
    }

    /// <summary>
    /// Captures the selection from before the TableView handles the press. Runs on the
    /// tunnel route, ahead of the control's own selection logic.
    /// </summary>
    private void TableView_PointerPressedCapture(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(tableView).Properties.IsLeftButtonPressed)
            selectionBeforeTablePress = (Selection.SelectedType, Selection.SelectedObj);
    }

    private void TableView_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(tableView).Properties.IsLeftButtonPressed || e.ClickCount != 1) return;

        AssetRowItem? row = GetRowFromEvent(e);
        if (row == null || row.IsEditing) return;
        if (row.AssetId == null && !row.IsFolder) return;

        pendingAssetDrag = new PendingAssetDrag
        {
            AssetId = row.AssetId,
            FullPath = row.FullPath,
            IsFolder = row.IsFolder,
            PressArgs = e,
            StartPosition = e.GetPosition(this),
            PreviousSelection = selectionBeforeTablePress,
        };
    }

    /// <summary>
    /// Restores the selection that was active before a table row press changed it. A
    /// drag from the list then behaves like a drag from a tile: the properties panel
    /// keeps showing the selected entity and its AssetRef fields remain droppable.
    /// </summary>
    private static void RestoreSelectionBeforeDrag(PendingAssetDrag drag)
    {
        if (drag.PreviousSelection is not { } previous) return;
        if (Selection.SelectedType == previous.Type && Equals(Selection.SelectedObj, previous.Value)) return;

        switch (previous.Type)
        {
            case SelectionType.Entity when previous.Value is uint entityId:
                Selection.SelectEntity(entityId);
                break;
            case SelectionType.Asset when previous.Value is string assetId:
                Selection.SelectAsset(assetId);
                break;
            case SelectionType.Other when previous.Value != null:
                Selection.SelectObject(previous.Value);
                break;
            default:
                Selection.Clear();
                break;
        }
    }

    /// <summary>
    /// Starts the platform drag once the pointer has moved past the click/drag
    /// threshold. Keeping the original press event lets Avalonia capture and hand
    /// the operation to the OS drag loop, which also makes drags work between the
    /// docked assets window and floating properties windows.
    /// </summary>
    private async void OnAssetDragPointerMoved(object? sender, PointerEventArgs e)
    {
        PendingAssetDrag? drag = pendingAssetDrag;
        if (drag == null) return;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            pendingAssetDrag = null;
            return;
        }

        Point position = e.GetPosition(this);
        double dx = position.X - drag.StartPosition.X;
        double dy = position.Y - drag.StartPosition.Y;
        if ((dx * dx) + (dy * dy) < AssetDragThreshold * AssetDragThreshold) return;

        pendingAssetDrag = null;
        e.Pointer.Capture(null);
        RestoreSelectionBeforeDrag(drag);

        // Hand Explorer a staged hard-link/copy so dropping outside the editor can never
        // move the project's real file, and folder exports don't include .divmeta files.
        using AssetExportStage stage = await AssetExportStage.CreateAsync(drag.FullPath, drag.IsFolder);

        // Staging a large folder can take long enough for the user to release the
        // button; starting OLE's modal drag loop after that would leave it stuck.
        if (!drag.PressArgs.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        IStorageItem? storageItem = await TryCreateStorageItemAsync(
            stage.StagedPath ?? drag.FullPath, drag.IsFolder);
        DataTransfer data = AssetDragDrop.CreateDragData(drag.AssetId, storageItem,
            drag.IsFolder ? "folder" : "asset");
        try
        {
            await DragDrop.DoDragDropAsync(drag.PressArgs, data,
                DragDropEffects.Move | DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            Debug.Error("Assets window: drag operation failed", ex);
        }
        finally
        {
            ((IDisposable)data).Dispose();
        }
    }

    /// <summary>
    /// Resolves a local path through the window's storage provider so the drag payload
    /// exposes a real file/folder to Explorer and other external applications.
    /// </summary>
    private async Task<IStorageItem?> TryCreateStorageItemAsync(string fullPath, bool isFolder)
    {
        try
        {
            TopLevel? topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return null;

            return isFolder
                ? await topLevel.StorageProvider.TryGetFolderFromPathAsync(fullPath)
                : await topLevel.StorageProvider.TryGetFileFromPathAsync(fullPath);
        }
        catch (Exception ex)
        {
            Debug.Warning($"Assets window: could not expose '{fullPath}' to external drop targets", ex);
            return null;
        }
    }

    private void OnAssetDragPointerReleased(object? sender, PointerReleasedEventArgs e) =>
        pendingAssetDrag = null;

    private void OnAssetDragPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) =>
        pendingAssetDrag = null;

    /// <summary>
    /// Reads the row under a routed event. TableView virtualizes rows, so the row is
    /// resolved from the hit element's visual ancestors instead of cached state.
    /// </summary>
    private static AssetRowItem? GetRowFromEvent(RoutedEventArgs e)
    {
        if (e.Source is not Visual source) return null;

        foreach (Visual visual in source.GetSelfAndVisualAncestors())
        {
            if (visual is TableViewRow row) return row.DataContext as AssetRowItem;
        }
        return null;
    }

    /// <summary>
    /// Makes a folder card a drop target for asset drags. The card highlights while
    /// the drag is over it and only accepts drops that <see cref="AssetDatabase"/>
    /// says can actually be performed.
    /// </summary>
    private void AttachFolderDropTarget(Border border, string folderPath)
    {
        IBrush originalBorderBrush = border.BorderBrush ?? TileDefaultBg;
        Thickness originalBorderThickness = border.BorderThickness;
        bool highlighted = false;

        void SetHighlight(bool on)
        {
            if (highlighted == on) return;
            highlighted = on;
            border.BorderBrush = on ? FolderDropHighlightBrush : originalBorderBrush;
            border.BorderThickness = on ? new Thickness(2) : originalBorderThickness;
        }

        DragDrop.SetAllowDrop(border, true);

        void OnDragOver(object? sender, DragEventArgs e)
        {
            if (TryGetFolderDropAsset(e, folderPath, out _))
            {
                e.DragEffects = DragDropEffects.Move;
                e.Handled = true;
                SetHighlight(true);
                return;
            }

            // Files dragged in from Explorer (or another app) are imported into this
            // folder. Invalid external folders claim the event so the window-level
            // handler cannot silently redirect the drop to the current folder.
            bool external = IsExternalDrop(e.DataTransfer);
            if (external && AssetDatabase.IsAssetFolderPath(folderPath))
            {
                e.DragEffects = DragDropEffects.Copy;
                e.Handled = true;
                SetHighlight(true);
                return;
            }

            e.DragEffects = DragDropEffects.None;
            SetHighlight(false);
            if (external) e.Handled = true;
        }

        DragDrop.AddDragEnterHandler(border, OnDragOver);
        DragDrop.AddDragOverHandler(border, OnDragOver);
        DragDrop.AddDragLeaveHandler(border, (_, _) => SetHighlight(false));
        DragDrop.AddDropHandler(border, async (_, e) =>
        {
            SetHighlight(false);
            if (TryGetFolderDropAsset(e, folderPath, out string? assetId) && assetId != null)
            {
                e.DragEffects = DragDropEffects.Move;
                e.Handled = true;
                MoveAssetToFolder(assetId, folderPath);
                return;
            }

            bool external = IsExternalDrop(e.DataTransfer);
            if (external && AssetDatabase.IsAssetFolderPath(folderPath))
            {
                e.DragEffects = DragDropEffects.Copy;
                e.Handled = true;
                await ImportExternalDropAsync(e.DataTransfer, folderPath);
                return;
            }

            e.DragEffects = DragDropEffects.None;
            if (external) e.Handled = true;
        });
    }

    private static bool TryGetFolderDropAsset(DragEventArgs e, string folderPath, out string? assetId)
    {
        assetId = AssetDragDrop.GetAssetId(e.DataTransfer);
        if (assetId == null) return false;

        AssetMoveResult result = AssetDatabase.CanMoveAsset(assetId, folderPath);
        return result.Success && result.Moved;
    }

    private void TableView_DragOver(object? sender, DragEventArgs e)
    {
        AssetRowItem? row = GetRowFromEvent(e);
        if (TryGetFolderRowDrop(e, row, out _, out _))
        {
            e.DragEffects = DragDropEffects.Move;
            e.Handled = true;
            SetTableDropHighlight(row);
            return;
        }

        if (IsExternalDrop(e.DataTransfer) && row is { IsFolder: true } &&
            AssetDatabase.IsAssetFolderPath(row.FullPath))
        {
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
            SetTableDropHighlight(row);
            return;
        }

        e.DragEffects = DragDropEffects.None;
        ClearTableDropHighlight();
    }

    private async void TableView_Drop(object? sender, DragEventArgs e)
    {
        ClearTableDropHighlight();

        AssetRowItem? row = GetRowFromEvent(e);
        if (TryGetFolderRowDrop(e, row, out string? assetId, out string? folderPath) &&
            assetId != null && folderPath != null)
        {
            e.DragEffects = DragDropEffects.Move;
            e.Handled = true;
            MoveAssetToFolder(assetId, folderPath);
            return;
        }

        if (IsExternalDrop(e.DataTransfer) && row is { IsFolder: true } &&
            AssetDatabase.IsAssetFolderPath(row.FullPath))
        {
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
            await ImportExternalDropAsync(e.DataTransfer, row.FullPath);
            return;
        }

        e.DragEffects = DragDropEffects.None;
        if (IsExternalDrop(e.DataTransfer) && row is { IsFolder: true }) e.Handled = true;
    }

    private static bool TryGetFolderRowDrop(DragEventArgs e, AssetRowItem? row,
        out string? assetId, out string? folderPath)
    {
        assetId = null;
        folderPath = null;

        if (row is not { IsFolder: true }) return false;

        string? id = AssetDragDrop.GetAssetId(e.DataTransfer);
        if (id == null) return false;

        AssetMoveResult result = AssetDatabase.CanMoveAsset(id, row.FullPath);
        if (!result.Success || !result.Moved) return false;

        assetId = id;
        folderPath = row.FullPath;
        return true;
    }

    private void SetTableDropHighlight(AssetRowItem? row)
    {
        if (ReferenceEquals(activeTableDropRow, row)) return;

        ClearTableDropHighlight();
        if (row == null) return;

        activeTableDropRow = row;
        activeTableDropRowBackground = row.RowBackground;
        row.RowBackground = RowDropHighlightBrush;
    }

    private void ClearTableDropHighlight()
    {
        if (activeTableDropRow == null) return;

        activeTableDropRow.RowBackground = activeTableDropRowBackground ?? TileDefaultBg;
        activeTableDropRow = null;
        activeTableDropRowBackground = null;
    }

    private static void MoveAssetToFolder(string assetId, string folderPath)
    {
        AssetMetadata? asset = AssetDatabase.GetAssetMetadataByID(assetId);
        string name = asset != null ? Path.GetFileNameWithoutExtension(asset.FileName) : assetId;

        AssetMoveResult result = AssetDatabase.MoveAsset(assetId, folderPath);
        if (!result.Success)
        {
            Debug.Warning($"Could not move asset '{name}': {result.Error}");
            return;
        }

        if (result.Moved) Debug.Info($"Moved asset '{name}' into '{folderPath}'");
    }

    /// <summary>
    /// Makes the whole assets window accept file/folder drags from outside the editor.
    /// Folder cards and folder rows override this with a more specific destination;
    /// drops on the background import into the folder currently being viewed.
    /// </summary>
    private void AttachExternalDropTarget()
    {
        externalDropBorderBrush = mainBorder.BorderBrush;
        externalDropBorderThickness = mainBorder.BorderThickness;

        DragDrop.SetAllowDrop(this, true);
        DragDrop.AddDragEnterHandler(this, OnExternalDragOver);
        DragDrop.AddDragOverHandler(this, OnExternalDragOver);
        DragDrop.AddDragLeaveHandler(this, (_, _) => SetExternalDropHighlight(false));
        DragDrop.AddDropHandler(this, OnExternalDrop);
    }

    /// <summary>
    /// Whether a transfer is a file/folder or image drop from another application.
    /// Internal drags also expose files (so they can be dropped on Explorer), so the
    /// internal marker has to be excluded here.
    /// </summary>
    private static bool IsExternalDrop(IDataTransfer dataTransfer) =>
        !AssetDragDrop.IsInternalDrag(dataTransfer) &&
        (dataTransfer.Contains(DataFormat.File) || dataTransfer.Contains(DataFormat.Bitmap));

    private static bool IsExternalImageDrop(IDataTransfer dataTransfer) =>
        !AssetDragDrop.IsInternalDrag(dataTransfer) &&
        !dataTransfer.Contains(DataFormat.File) && dataTransfer.Contains(DataFormat.Bitmap);

    private static IStorageItem[]? GetExternalItems(IDataTransfer dataTransfer)
    {
        if (!IsExternalDrop(dataTransfer) || IsExternalImageDrop(dataTransfer)) return null;

        IStorageItem[]? items = dataTransfer.TryGetFiles();
        return items is { Length: > 0 } ? items : null;
    }

    private static Bitmap? GetExternalImage(IDataTransfer dataTransfer) =>
        IsExternalImageDrop(dataTransfer) ? dataTransfer.TryGetValue(DataFormat.Bitmap) : null;

    private void OnExternalDragOver(object? sender, DragEventArgs e)
    {
        if (e.Handled) return;

        // The window-level target also catches drags over tiles/rows whose specific
        // handler rejected them. Clear the source's effect there instead of leaving
        // a misleading "drop allowed" cursor for an internal asset/folder drag.
        if (!IsExternalDrop(e.DataTransfer))
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        if (!AssetDatabase.IsAssetFolderPath(currentPath))
        {
            e.DragEffects = DragDropEffects.None;
            SetExternalDropHighlight(false);
            e.Handled = true;
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
        SetExternalDropHighlight(true);
    }

    private async void OnExternalDrop(object? sender, DragEventArgs e)
    {
        SetExternalDropHighlight(false);
        if (e.Handled) return;

        if (!IsExternalDrop(e.DataTransfer))
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        AssetRowItem? row = GetRowFromEvent(e);
        string destination = row is { IsFolder: true } ? row.FullPath : currentPath;
        bool hasPayload = GetExternalItems(e.DataTransfer) != null || GetExternalImage(e.DataTransfer) != null;

        if (!hasPayload || !AssetDatabase.IsAssetFolderPath(destination))
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            Debug.Warning(!hasPayload
                ? "Asset import: the drop did not contain any files, folders or images."
                : $"Asset import: cannot import into '{destination}'.");
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
        await ImportExternalDropAsync(e.DataTransfer, destination);
    }

    private void SetExternalDropHighlight(bool on)
    {
        if (externalDropHighlighted == on) return;
        externalDropHighlighted = on;

        mainBorder.BorderBrush = on ? FolderDropHighlightBrush : externalDropBorderBrush;
        mainBorder.BorderThickness = on ? new Thickness(2) : externalDropBorderThickness;
    }

    private static async Task ImportExternalDropAsync(IDataTransfer dataTransfer, string destinationFolder)
    {
        IStorageItem[]? items = GetExternalItems(dataTransfer);
        if (items != null)
        {
            await ImportExternalItemsAsync(items, destinationFolder);
            return;
        }

        Bitmap? image = GetExternalImage(dataTransfer);
        if (image != null) ImportExternalBitmap(image, destinationFolder);
    }

    private static async Task ImportExternalItemsAsync(IStorageItem[] items, string destinationFolder)
    {
        try
        {
            AssetImportResult result = await AssetImport.ImportAsync(items, destinationFolder);
            LogImportResult(result, destinationFolder);
        }
        catch (Exception ex)
        {
            Debug.Error($"Asset import: failed to import into '{destinationFolder}'", ex);
        }
    }

    private static void ImportExternalBitmap(Bitmap bitmap, string destinationFolder)
    {
        AssetImportResult result = AssetImport.ImportBitmap(bitmap, destinationFolder);
        LogImportResult(result, destinationFolder);
    }

    private static void LogImportResult(AssetImportResult result, string destinationFolder)
    {
        foreach (string error in result.Errors)
            Debug.Warning($"Asset import: {error}");

        if (result.Imported > 0)
            Debug.Info($"Imported {result.Imported} item(s) into '{destinationFolder}'");
    }

    #endregion
    #region tileView

    private Border BuildTile(Func<double, MaterialIcon> iconFactory, string name, string? subtitle,
        Action onTap, Action onDoubleTap, ContextMenu contextMenu,
        string? tintAssetId = null, string? identifier = null,
        Func<Task<Bitmap?>>? thumbnailLoader = null,
        string? badgeText = null, IBrush? badgeBrush = null,
        Color? accentColor = null, Action? onSlowRename = null)
    {
        Border border = CreateTileBorder();

        // Accent the border for scripts
        if (accentColor.HasValue)
        {
            border.BorderBrush = new SolidColorBrush(accentColor.Value);
            border.BorderThickness = new Thickness(2, 2, 2, 2);
        }

        // Apply tint (sets Tag and Background)
        if (tintAssetId != null) ApplyAssetTint(tintAssetId, brush => SetTileBaseBackground(border, brush));

        string id = identifier ?? tintAssetId ?? Guid.NewGuid().ToString();
        tileIdentifiers[border] = id;
        tileHovered[border] = false;

        border.PointerEntered += (_, _) =>
        {
            tileHovered[border] = true;
            UpdateTileBackground(border);
        };
        border.PointerExited += (_, _) =>
        {
            tileHovered[border] = false;
            UpdateTileBackground(border);
        };

        // Every card uses the same cover layout: a preview icon or thumbnail fills the
        // card width from the top edge and the name/type caption sits in a strip below it.
        string display = name.Length > 12 ? string.Concat(name.AsSpan(0, 10), "..") : name;
        TextBlock nameLabel = new() { Text = display, Classes = { "asset-tile-label" } };
        Grid contentGrid = new();
        MaterialIcon coverIcon = iconFactory(40);
        Grid coverHost = new() { Classes = { "asset-tile-cover-host" } };
        coverHost.Children.Add(coverIcon);
        // Sits above the icon or decoded thumbnail so hovering the preview still gives
        // the same tint cue as the rest of the card. The loader replaces the icon at
        // index 0, so this overlay stays the last child.
        coverHost.Children.Add(new Border { Classes = { "asset-tile-cover-hover" } });

        StackPanel captionText = new() { Classes = { "asset-tile-caption-text" } };
        captionText.Children.Add(nameLabel);
        if (subtitle != null)
            captionText.Children.Add(new TextBlock { Text = subtitle, Classes = { "asset-tile-subtitle" } });
        Border caption = new() { Classes = { "asset-tile-caption" }, Child = captionText };

        DockPanel cover = new();
        DockPanel.SetDock(caption, Dock.Bottom);
        cover.Children.Add(caption);
        cover.Children.Add(coverHost);
        contentGrid.Children.Add(cover);

        if (thumbnailLoader != null)
            _ = LoadAndApplyCoverThumbnailAsync(thumbnailLoader, coverHost, coverIcon);

        if (!string.IsNullOrEmpty(badgeText))
        {
            Border badge = new()
            {
                Background = badgeBrush ?? EditorColor.FromRGB(60, 60, 60),
                Classes = { "asset-tile-badge" },
                Child = new TextBlock { Text = badgeText, Classes = { "asset-tile-badge-text" } },
            };
            contentGrid.Children.Add(badge);
        }

        border.Child = contentGrid;
        border.Tapped += (_, e) =>
        {
            if (onSlowRename != null && IsDescendantOf(e.Source, nameLabel) &&
                TryBeginSlowDoubleClickRename(id, onSlowRename))
            {
                e.Handled = true;
                return;
            }
            onTap();
        };
        border.DoubleTapped += (_, _) => ResetSlowDoubleClick();
        border.DoubleTapped += (_, _) => onDoubleTap();
        border.ContextMenu = contextMenu;

        return border;
    }

    /// <summary>
    /// Loads a cover thumbnail and swaps it in for the placeholder icon, filling the grid
    /// that owns the top of the asset card.
    /// </summary>
    private async Task LoadAndApplyCoverThumbnailAsync(Func<Task<Bitmap?>> loader, Grid coverHost,
        MaterialIcon icon)
    {
        Bitmap? bitmap;
        try { bitmap = await loader(); }
        catch { bitmap = null; }
        if (bitmap == null) return;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            int index = coverHost.Children.IndexOf(icon);
            if (index < 0)
            {
                bitmap.Dispose();
                return;
            }

            tileThumbnails.Add(bitmap);
            coverHost.Children[index] = new Image
            {
                Source = bitmap,
                Classes = { "asset-tile-cover-image" },
            };
        });
    }

    /// <summary>
    /// Releases every decoded tile thumbnail. Called before the tile grid is rebuilt and
    /// when the window is unloaded, so native image memory never outlives the tiles.
    /// </summary>
    private void ReleaseTileThumbnails()
    {
        if (tileThumbnails.Count == 0) return;

        foreach (Bitmap thumbnail in tileThumbnails) thumbnail.Dispose();
        tileThumbnails.Clear();
    }

    private void UpdateTileBackground(Border border)
    {
        if (!tileIdentifiers.TryGetValue(border, out string? id)) return;

        bool isSelected = id == selectedItemPath;
        bool isHovered = tileHovered.TryGetValue(border, out bool hover) && hover;

        IBrush background;
        if (isSelected) background = EditorColor.FromRGB(60, 90, 120); // selection color
        else if (isHovered) background = TintHover;
        else background = (IBrush)border.Tag!; // base background (tint or default)
        border.Background = background;

        if (isSelected)
        {
            if (!border.Classes.Contains("selected")) border.Classes.Add("selected");
        }
        else border.Classes.Remove("selected");
    }

    private void CreateFolderTile(DirectoryInfo folder)
    {
        Border border = null!;
        border = BuildTile(
            size => new MaterialIcon
            {
                Kind = MaterialIconKind.Folder,
                Width = size,
                Height = size,
                Foreground = EditorColor.FromColor(ColorPalette.Mint),
            },
            folder.Name, null,
            onTap: () => SelectItem(folder.FullName),
            () => Dispatcher.UIThread.Post(() => Setup(folder.FullName)),
            BuildFolderContextMenu(folder, () => ShowInPlaceRename(border, folder.Name, folder.FullName, true)),
            onSlowRename: () => ShowInPlaceRename(border, folder.Name, folder.FullName, true));

        // Folder cards can be dragged out to Explorer (and other apps) as real folders.
        // They are not moved between folders inside the editor yet.
        border.PointerPressed += (_, e) => OnFolderTilePointerPressed(e, folder.FullName, border);
        AttachFolderDropTarget(border, folder.FullName);
        assetsTileGrid.Children.Add(border);
    }

    private void CreateFileTile(FileInfo file)
    {
        Border border = null!;
        border = BuildTile(
            size => CreateFileIcon(file.Extension, size),
            Path.GetFileNameWithoutExtension(file.Name), file.Extension.ToUpperInvariant(),
            onTap: () => SelectItem(file.FullName),
            () =>
            {
                if (file.Extension.Equals(".dsdf", StringComparison.OrdinalIgnoreCase) &&
                    GeometryEditorLauncher.OpenDocument(file.FullName) is not null) return;
                EditorUI.OpenFile(file);
            },
            BuildFileContextMenu(file, () => 
            ShowInPlaceRename(border, Path.GetFileNameWithoutExtension(file.Name), file.FullName, false, file.Extension)),
            onSlowRename: () => ShowInPlaceRename(border, Path.GetFileNameWithoutExtension(file.Name),
                file.FullName, false, file.Extension));
        assetsTileGrid.Children.Add(border);
    }

    private void CreateAssetTile(AssetMetadata asset)
    {
        string fullPath = Path.Combine(ProjectManager.CurrentProjectPath ?? "", asset.RelativePath);

        Func<Task<Bitmap?>>? thumbnailLoader = null;
        if (asset.Type == AssetType.Texture && File.Exists(fullPath))
            thumbnailLoader = () => LoadTexturePreviewAsync(fullPath);
        else if (asset.Type == AssetType.DSDF &&
                 File.Exists(fullPath))
            thumbnailLoader = () => DsdfThumbnailRenderer.RenderAsync(fullPath,
                ThumbnailDecodeWidth, ThumbnailCoverHeight);

        // Script assets get an accent border + corner badge showing their target
        string? badgeText = null;
        IBrush? badgeBrush = null;
        Color? accentColor = null;
        if (asset.Type == AssetType.Script)
        {
            bool isEditorScript = asset.RelativePath
                .Replace('/', '\\')
                .Contains(@"\Editor\", StringComparison.OrdinalIgnoreCase);

            if (isEditorScript)
            {
                accentColor = Color.FromRgb(180, 120, 50);   // warm amber
                badgeBrush = new SolidColorBrush(Color.FromRgb(140, 90, 40));
                badgeText = "EDITOR";
            }
            else
            {
                accentColor = Color.FromRgb(60, 120, 190);   // cool blue
                badgeBrush = new SolidColorBrush(Color.FromRgb(40, 80, 130));
                badgeText = "PLAYER";
            }
        }

        Border border = null!;
        border = BuildTile(
            size => EditorUI.CreateAssetTypeIcon(asset.Type, size),
            Path.GetFileNameWithoutExtension(asset.FileName), GetAssetTypeDisplayName(asset.Type),
            onTap: () =>
            {
                Selection.SelectAsset(asset.ID);
                SelectItem(asset.ID);
            },
            () => OpenAssetDoubleTap(asset),
            BuildAssetContextMenu(asset, () => ShowInPlaceRename(border,
                Path.GetFileNameWithoutExtension(asset.FileName), fullPath, false,
                Path.GetExtension(asset.FileName), asset.ID)),
            asset.ID,
            thumbnailLoader: thumbnailLoader,
            badgeText: badgeText,
            badgeBrush: badgeBrush,
            accentColor: accentColor,
            onSlowRename: () => ShowInPlaceRename(border, Path.GetFileNameWithoutExtension(asset.FileName),
                fullPath, false, Path.GetExtension(asset.FileName), asset.ID));

        // Treat a press-and-drag on the card as the start of a drag. The platform drag
        // begins once the pointer clears the threshold, so ordinary clicks and
        // double-clicks keep selecting/opening the asset through the existing handlers.
        // The selection is intentionally not changed on press: otherwise dragging to an
        // AssetRef field would replace the properties panel with the asset's inspector
        // and the field being targeted would vanish mid-drag.
        border.PointerPressed += (_, e) => OnAssetTilePointerPressed(e, asset, fullPath, border);
        assetsTileGrid.Children.Add(border);
    }

    private static void OpenAssetDoubleTap(AssetMetadata asset)
    {
        if (asset.Type == AssetType.World && ProjectManager.IsCurrentLoaded)
        {
            OpenWorldAsset(asset);
            return;
        }

        if (asset.Type == AssetType.Script && ProjectManager.IsCurrentLoaded)
        {
            string fullPath = Path.Combine(ProjectManager.CurrentProjectPath!, asset.RelativePath);
            VisualStudioLauncher.OpenSolution(ProjectManager.CurrentProjectPath!, fullPath);
            return;
        }

        if (asset.Type == AssetType.DSDF &&
            ProjectManager.IsCurrentLoaded)
        {
            string fullPath = Path.Combine(ProjectManager.CurrentProjectPath!, asset.RelativePath);
            if (GeometryEditorLauncher.OpenDocument(fullPath) is not null) return;
        }

        EditorUI.OpenAsset(asset);
    }

    private static void OpenWorldAsset(AssetMetadata asset)
    {
        if (EditorWorlds.OpenWorld(asset, out string? error)) return;
        Debug.Warning($"Could not open world '{asset.FileName}': {error}");
    }

    private static Border CreateTileBorder(double width = 80, double height = 90) => new()
    {
        Width = width,
        Height = height,
        // AttachFolderDropTarget() reads the card's edge before the card joins the tree,
        // so the edge cannot come from the asset-tile style.
        BorderThickness = new Thickness(0, 0, 1, 1),
        BorderBrush = EditorColor.FromRGB(10, 10, 10),
        Background = TileDefaultBg,
        Tag = TileDefaultBg,
        Classes = { "asset-tile" },
    };

    private static void SetTileBaseBackground(Border border, IBrush background)
    {
        border.Tag = background;
        border.Background = background;
    }

    #endregion
    #region tableView

    private void AddFolderRow(DirectoryInfo folder)
    {
        AssetRowItem row = new()
        {
            Name = folder.Name,
            IconFactory = size => new MaterialIcon
            {
                Kind = MaterialIconKind.Folder,
                Width = size,
                Height = size,
                Foreground = EditorColor.FromColor(ColorPalette.Mint),
            },
            IsFolder = true,
            FullPath = folder.FullName,
            TypeLabel = "Folder",
            SizeLabel = "...",
        };
        row.RowContextMenu = BuildFolderContextMenu(folder, () => row.IsEditing = true);
        rowItems.Add(row);
        rowItemsByIdentifier[folder.FullName] = row;
        _ = UpdateFolderSizeAsync(folder, row);
    }

    private void AddFileRow(FileInfo file)
    {
        AssetRowItem row = new()
        {
            Name = Path.GetFileNameWithoutExtension(file.Name),
            IconFactory = size => CreateFileIcon(file.Extension, size),
            IsFolder = false,
            FullPath = file.FullName,
            TypeLabel = file.Extension.ToUpperInvariant(),
            SizeLabel = EditorUI.FormatFileSize(file.Length),
        };
        row.RowContextMenu = BuildFileContextMenu(file, () => row.IsEditing = true);
        rowItems.Add(row);
        rowItemsByIdentifier[file.FullName] = row;
    }

    private void AddAssetRow(AssetMetadata asset)
    {
        // Script badges
        string badgeText = string.Empty;
        IBrush? badgeBrush = null;
        if (asset.Type == AssetType.Script)
        {
            bool isEditorScript = asset.RelativePath
                .Replace('/', '\\')
                .Contains(@"\Editor\", StringComparison.OrdinalIgnoreCase);

            if (isEditorScript)
            {
                badgeText = "E";
                badgeBrush = new SolidColorBrush(Color.FromRgb(140, 90, 40));
            }
            else
            {
                badgeText = "P";
                badgeBrush = new SolidColorBrush(Color.FromRgb(40, 80, 130));
            }
        }

        AssetRowItem row = new()
        {
            Name = Path.GetFileNameWithoutExtension(asset.FileName),
            IconFactory = size => EditorUI.CreateAssetTypeIcon(asset.Type, size),
            IsFolder = false,
            FullPath = Path.Combine(ProjectManager.CurrentProjectPath ?? "", asset.RelativePath),
            AssetId = asset.ID,
            AssetMetadata = asset,
            TypeLabel = GetAssetTypeDisplayName(asset.Type),
            SizeLabel = EditorUI.FormatFileSize(asset.FileSize),
            BadgeText = badgeText,
            BadgeBrush = badgeBrush,
        };
        row.RowContextMenu = BuildAssetContextMenu(asset, () => row.IsEditing = true);
        rowItems.Add(row);
        rowItemsByIdentifier[asset.ID] = row;
        ApplyAssetTint(asset.ID, brush => row.RowBackground = brush);
    }

    private static async Task UpdateFolderSizeAsync(DirectoryInfo folder, AssetRowItem row)
    {
        long size = await AccumulateFolderSize(folder);
        await Dispatcher.UIThread.InvokeAsync(() => row.SizeLabel = EditorUI.FormatFileSize(size));
    }

    private static StackPanel BuildNameCell(AssetRowItem item)
    {
        MaterialIcon icon = item.IconFactory(20);
        icon.Margin = new Thickness(0);

        TextBlock displayText = new() { Classes = { "asset-row-name" } };
        displayText.Bind(TextBlock.TextProperty, new Binding(nameof(AssetRowItem.Name)));
        displayText.Bind(IsVisibleProperty, new Binding(nameof(AssetRowItem.IsEditing))
        {
            Converter = InvertBoolConverter.Instance,
        });

        // Badge for scripts - small "P" / "E" tag next to the icon
        Border? badge = null;
        if (!string.IsNullOrEmpty(item.BadgeText))
        {
            badge = new Border
            {
                Background = item.BadgeBrush ?? EditorColor.FromRGB(60, 60, 60),
                Classes = { "asset-row-badge" },
                Child = new TextBlock { Text = item.BadgeText, Classes = { "asset-row-badge-text" } },
            };
        }

        TextBox editBox = new()
        {
            MaxLength = 50,
            Classes = { "asset-row-edit-box" },
        };
        editBox.Bind(TextBox.TextProperty, new Binding(nameof(AssetRowItem.Name)));
        editBox.Bind(IsVisibleProperty, new Binding(nameof(AssetRowItem.IsEditing)));
        editBox.KeyDown += (s, e) =>
        {
            if (e.Key == Key.Enter && s is TextBox box) { item.CommitRename(box.Text ?? string.Empty); e.Handled = true; }
            else if (e.Key == Key.Escape) { item.IsEditing = false; e.Handled = true; }
        };
        editBox.LostFocus += (_, _) => item.IsEditing = false;
        editBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && editBox.IsVisible)
                Dispatcher.UIThread.Post(() => { editBox.Focus(); editBox.SelectAll(); });
        };

        StackPanel panel = new()
        {
            Classes = { "asset-row-cell" },
            Children = { icon },
        };
        if (badge != null) panel.Children.Add(badge);
        panel.Children.Add(displayText);
        panel.Children.Add(editBox);
        return panel;
    }

    private void TableView_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (tableView.SelectedItem is not AssetRowItem item || item.IsEditing) return;
        if (item.AssetId != null)
        {
            Selection.SelectAsset(item.AssetId);
            SelectItem(item.AssetId);
        }
        else if (item.IsFolder) SelectItem(item.FullPath);
        else SelectItem(item.FullPath);
    }

    private void TableView_DoubleTapped(object? sender, TappedEventArgs e)
    {
        ResetSlowDoubleClick();
        if (tableView.SelectedItem is not AssetRowItem item || item.IsEditing) return;
        if (item.IsFolder) Dispatcher.UIThread.Post(() => Setup(item.FullPath));
        else if (item.AssetMetadata?.Type == AssetType.Script && ProjectManager.IsCurrentLoaded)
        {
            string fullPath = Path.Combine(ProjectManager.CurrentProjectPath!, item.AssetMetadata.RelativePath);
            VisualStudioLauncher.OpenSolution(ProjectManager.CurrentProjectPath!, fullPath);
        }
        else if (item.AssetMetadata?.Type == AssetType.DSDF &&
                 GeometryEditorLauncher.OpenDocument(item.FullPath) is not null)
        {
            // DSDF models open in the Geometry Editor instead of the shell.
        }
        else if (item.AssetMetadata?.Type == AssetType.World && ProjectManager.IsCurrentLoaded)
        {
            OpenWorldAsset(item.AssetMetadata);
        }
        else EditorUI.OpenFile(new FileInfo(item.FullPath));
    }

    private void TableView_Tapped(object? sender, TappedEventArgs e)
    {
        AssetRowItem? row = GetRowFromEvent(e);
        if (row == null || row.IsEditing) return;
        // Rename only when the row's name text was hit; a second click on the row
        // background/icon selects again instead of starting an inline editor.
        if (e.Source is not TextBlock name || !name.Classes.Contains("asset-row-name")) return;

        string identifier = row.AssetId ?? row.FullPath;
        if (TryBeginSlowDoubleClickRename(identifier, () => row.IsEditing = true))
            e.Handled = true;
    }

    /// <summary>
    /// Windows Explorer-style slow double-click: clicking the name of an already-selected
    /// item again after a deliberate pause renames it. The pause must be at least
    /// <see cref="SlowDoubleClickMinMs"/> and at most <see cref="SlowDoubleClickMaxMs"/>,
    /// which keeps ordinary double-clicks (folder navigation, opening assets) safe even
    /// when the platform reports a slow double-click.
    /// </summary>
    private bool TryBeginSlowDoubleClickRename(string identifier, Action beginRename)
    {
        long now = Environment.TickCount64;
        long elapsed = now - lastTileTapTimestamp;
        bool wasSelected = string.Equals(selectedItemPath, identifier, StringComparison.Ordinal);
        bool sameItem = string.Equals(lastTileTapIdentifier, identifier, StringComparison.Ordinal);

        lastTileTapIdentifier = identifier;
        lastTileTapTimestamp = now;

        double doubleTapMs = GetDoubleTapMilliseconds();
        double minimum = System.Math.Max(SlowDoubleClickMinMs, doubleTapMs + 50);
        if (!wasSelected || !sameItem || elapsed < minimum || elapsed > SlowDoubleClickMaxMs)
            return false;

        lastTileTapIdentifier = null;
        // Run after the click's focus processing so the inline TextBox does not lose
        // focus immediately to the tile/row that was just clicked.
        Dispatcher.UIThread.Post(beginRename, DispatcherPriority.ApplicationIdle);
        return true;
    }

    private static bool IsDescendantOf(object? source, Control ancestor)
    {
        Control? current = source as Control;
        while (current != null)
        {
            if (ReferenceEquals(current, ancestor)) return true;
            current = current.Parent as Control;
        }
        return false;
    }

    private void ResetSlowDoubleClick()
    {
        lastTileTapIdentifier = null;
        lastTileTapTimestamp = 0;
    }

    private double GetDoubleTapMilliseconds()
    {
        try
        {
            IPlatformSettings? settings = this.GetPlatformSettings();
            return settings?.GetDoubleTapTime(PointerType.Mouse).TotalMilliseconds ?? 500;
        }
        catch
        {
            return 500;
        }
    }

    #endregion
    #region contextMenus

    private static ContextMenu BuildFolderContextMenu(DirectoryInfo folder, Action requestRename)
    {
        ContextMenu menu = EditorMenus.Create();
        menu.Items.Add(EditorMenus.HeaderItem("Open", MaterialIconKind.FolderOpen, 
            () => Process.Start("explorer.exe", folder.FullName)));
        menu.Items.Add(EditorMenus.HeaderItem("Rename", MaterialIconKind.Pencil, requestRename));
        menu.Items.Add(new Separator());
        menu.Items.Add(EditorMenus.HeaderItem("Delete", MaterialIconKind.Delete, async () =>
        {
            if (!await ConfirmDeletion(folder.Name, "Folder", true)) return;
            try { Directory.Delete(folder.FullName, true); Debug.Info($"Deleted folder: {folder.Name}"); }
            catch (Exception ex) { Debug.Error($"Failed to delete folder: {folder.Name}", ex); }
        }, Brushes.Red));
        return menu;
    }

    private ContextMenu BuildFileContextMenu(FileInfo file, Action requestRename)
    {
        ContextMenu menu = EditorMenus.Create();
        menu.Items.Add(EditorMenus.HeaderItem("Open", MaterialIconKind.FileDocument, 
            () => EditorUI.OpenFile(file)));
        menu.Items.Add(EditorMenus.HeaderItem("Rename", MaterialIconKind.Pencil, requestRename));
        menu.Items.Add(EditorMenus.HeaderItem("Copy Path", MaterialIconKind.ContentCopy, 
            () => CopyToClipboard(file.FullName)));
        menu.Items.Add(new Separator());
        menu.Items.Add(EditorMenus.HeaderItem("Delete", MaterialIconKind.Delete, async () =>
        {
            if (!await ConfirmDeletion(file.Name, "File")) return;
            try { File.Delete(file.FullName); Debug.Info($"Deleted file: {file.Name}"); }
            catch (Exception ex) { Debug.Error($"Failed to delete file: {file.Name}", ex); }
        }, Brushes.Red));
        return menu;
    }

    private ContextMenu BuildAssetContextMenu(AssetMetadata asset, Action requestRename)
    {
        string fullPath = Path.Combine(ProjectManager.CurrentProjectPath ?? "", asset.RelativePath);
        bool isDsdf = asset.Type == AssetType.DSDF;
        ContextMenu menu = EditorMenus.Create();
        menu.Items.Add(EditorMenus.HeaderItem("Open", MaterialIconKind.FileDocument, () => 
        {
            if (File.Exists(fullPath)) EditorUI.OpenFile(new FileInfo(fullPath));
        }));
        if (isDsdf)
        {
            menu.Items.Add(EditorMenus.HeaderItem("Open in Geometry Editor", MaterialIconKind.GraphOutline,
                () => GeometryEditorLauncher.OpenDocument(fullPath)));
        }
        menu.Items.Add(EditorMenus.HeaderItem("Show in Explorer", MaterialIconKind.FolderOpen, () =>
        {
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) Process.Start("explorer.exe", dir);
        }));
        menu.Items.Add(EditorMenus.HeaderItem("Copy GUID", MaterialIconKind.Identifier, 
            () => CopyToClipboard(asset.ID)));
        menu.Items.Add(EditorMenus.HeaderItem("Copy Path", MaterialIconKind.ContentCopy, 
            () => CopyToClipboard(asset.RelativePath)));
        menu.Items.Add(new Separator());
        menu.Items.Add(EditorMenus.HeaderItem("Rename", MaterialIconKind.Pencil, () =>
        {
            if (File.Exists(fullPath)) requestRename();
        }));
        menu.Items.Add(new Separator());
        menu.Items.Add(EditorMenus.HeaderItem("Delete", MaterialIconKind.Delete, async () =>
        {
            if (!File.Exists(fullPath) || !await ConfirmDeletion(asset.FileName, "Asset")) return;
            try { File.Delete(fullPath); Debug.Info($"Deleted asset: {asset.FileName}"); }
            catch (Exception ex) { Debug.Error($"Failed to delete asset: {asset.FileName}", ex); }
        }, Brushes.Red));
        return menu;
    }

    private void CopyToClipboard(string text)
    {
        IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null) return;
        DataTransfer data = new();
        data.Add(DataTransferItem.CreateText(text));
        clipboard.SetDataAsync(data);
    }

    private static async Task<bool> ConfirmDeletion(string itemName, string itemType, bool isFolder = false)
    {
        string message = isFolder
            ? $"Are you sure you want to delete '{itemName}' and ALL its contents?\n\nThis action cannot be undone."
            : $"Are you sure you want to delete '{itemName}'?\n\nThis action cannot be undone.";
        return await new ConfirmationDialog($"Delete {itemType}", message).ShowDialog<bool>(App.MainWindow!);
    }

    private static void ShowInPlaceRename(Border targetBorder, string currentName, string currentFullPath,
        bool isFolder, string extension = "", string? assetId = null)
    {
        Control? originalContent = targetBorder.Child;
        TextBox nameBox = new()
        {
            Text = currentName,
            MaxLength = 50,
            Classes = { "asset-rename-box" },
        };

        StackPanel editStack = new() { Classes = { "asset-tile-editor-stack" } };
        editStack.Children.Add(isFolder ? new MaterialIcon
            {
                Kind = MaterialIconKind.Folder,
                Width = 48,
                Height = 48,
                Foreground = EditorColor.FromColor(ColorPalette.Mint),
            } : CreateFileIcon(extension, 48));
        editStack.Children.Add(nameBox);
        if (!isFolder && !string.IsNullOrEmpty(extension))
            editStack.Children.Add(new TextBlock { Text = extension.ToUpper(), Classes = { "asset-tile-subtitle" } });

        targetBorder.Child = new Border
        {
            Classes = { "asset-tile-editor" },
            Child = editStack,
        };
        nameBox.Focus();
        nameBox.SelectAll();

        bool completed = false;
        void Complete(bool cancel)
        {
            if (completed) return;
            completed = true;
            if (!cancel)
            {
                if (!isFolder && assetId != null)
                    TryRenameAsset(assetId, nameBox.Text ?? string.Empty, extension);
                else
                    TryRenameOnDisk(currentFullPath, nameBox.Text ?? string.Empty, isFolder, extension);
            }
            targetBorder.Child = originalContent;
        }

        nameBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Complete(false); e.Handled = true; }
            else if (e.Key == Key.Escape) { Complete(true); e.Handled = true; }
        };
        nameBox.LostFocus += (_, _) =>
            Dispatcher.UIThread.Post(() => Complete(true), DispatcherPriority.Background);
    }

    private static bool TryRenameAsset(string assetId, string rawNewName, string extension)
    {
        string newName = SanitizeFileName(rawNewName);
        if (string.IsNullOrEmpty(newName)) return false;

        // The rename box edits only the base name, but be forgiving if the typed name
        // already includes the extension shown next to the box.
        if (!string.IsNullOrEmpty(extension) &&
            newName.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
        {
            newName = newName[..^extension.Length].TrimEnd();
            if (newName.Length == 0) return false;
        }

        AssetRenameResult result = AssetDatabase.RenameAsset(assetId, newName + extension);
        if (!result.Success)
        {
            Debug.Warning($"Could not rename asset: {result.Error}");
            return false;
        }
        return true;
    }

    private static bool TryRenameOnDisk(string currentFullPath, string rawNewName, bool isFolder, string extension)
    {
        string newName = SanitizeFileName(rawNewName);
        if (string.IsNullOrEmpty(newName)) return false;

        if (isFolder && AssetDatabase.IsAssetFolderPath(currentFullPath))
        {
            string assetsRoot = Path.TrimEndingDirectorySeparator(AssetDatabase.AssetsPath);
            string currentFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentFullPath));
            if (string.Equals(assetsRoot, currentFolder, StringComparison.OrdinalIgnoreCase))
            {
                Debug.Warning("The project Assets root folder cannot be renamed.");
                return false;
            }

            AssetRenameResult folderResult = AssetDatabase.RenameFolder(currentFullPath, newName);
            if (!folderResult.Success)
            {
                Debug.Warning($"Could not rename folder: {folderResult.Error}");
                return false;
            }
            return true;
        }

        string directory = Path.GetDirectoryName(currentFullPath)!;
        string newPath = Path.Combine(directory, isFolder ? newName : newName + extension);
        if (newPath == currentFullPath) return false;

        try
        {
            if (isFolder) Directory.Move(currentFullPath, newPath);
            else File.Move(currentFullPath, newPath);
            return true;
        }
        catch (Exception ex)
        {
            Debug.Error($"Failed to rename {(isFolder ? "folder" : "file")}: {Path.GetFileName(currentFullPath)}", ex);
            return false;
        }
    }

    private static string SanitizeFileName(string name)
    {
        name = name.Trim();
        foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c.ToString(), "");
        return name;
    }

    #endregion
    #region iconsAndLabels

    private static MaterialIcon CreateFileIcon(string extension, double size)
    {
        MaterialIconKind iconKind = extension.ToLower() switch
        {
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tga" or ".tiff" or ".ico" => MaterialIconKind.Image,
            ".obj" or ".fbx" or ".gltf" or ".glb" or ".stl" => MaterialIconKind.CubeOutline,
            ".wav" or ".mp3" or ".ogg" or ".flac" => MaterialIconKind.Audio,
            ".cs" or ".js" or ".ts" or ".cpp" or ".h" or ".manifest" => MaterialIconKind.CodeBraces,
            ".dll" => MaterialIconKind.Library,
            ".json" or ".xml" or ".yml" or ".yaml" or ".axaml" => MaterialIconKind.CodeJson,
            ".txt" or ".md" or ".rtf" or ".csproj" or ".gitignore" or ".gitattributes" or ".sln" => MaterialIconKind.TextBox,
            ".shader" or ".hlsl" => MaterialIconKind.Eyedropper,
            ".mat" => MaterialIconKind.Palette,
            ".wld" => MaterialIconKind.WorldWideWeb,
            _ => MaterialIconKind.FileDocument,
        };
        float4 iconColor = extension.ToLower() switch
        {
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tga" or ".tiff" or ".ico" => ColorPalette.SkyBlue,
            ".obj" or ".fbx" or ".gltf" or ".glb" or ".stl" => ColorPalette.LightSeaGreen,
            ".wav" or ".mp3" or ".ogg" or ".flac" => ColorPalette.Coral,
            ".cs" or ".js" or ".ts" or ".cpp" or ".h" or ".manifest" => ColorPalette.Khaki,
            ".dll" => ColorPalette.SandyBrown,
            ".json" or ".xml" or ".yml" or ".yaml" or ".axaml" => ColorPalette.PaleGreen,
            ".txt" or ".md" or ".rtf" or ".csproj" or ".gitignore" or ".gitattributes" or ".sln" => ColorPalette.Khaki,
            ".shader" or ".hlsl" => ColorPalette.SalmonPink,
            ".mat" => ColorPalette.Orange,
            ".wld" => ColorPalette.PaleGreen,
            _ => ColorPalette.Gray,
        };
        return new MaterialIcon
        {
            Kind = iconKind,
            Width = size,
            Height = size,
            Foreground = EditorColor.FromColor(iconColor),
        };
    }

    private static string GetAssetTypeDisplayName(AssetType type) => type switch
    {
        AssetType.Texture => "Texture",
        AssetType.DSDF => "DSDF",
        AssetType.Material => "Material",
        AssetType.Script => "Script",
        AssetType.Audio => "Audio",
        AssetType.Font => "Font",
        AssetType.World => "World",
        _ => "Asset",
    };

    #endregion
    #region emptyState

    private void ShowEmptyState(string message)
    {
        emptyStateText.Text = message;
        emptyStateOverlay.IsVisible = true;
    }

    private void HideEmptyState() => emptyStateOverlay.IsVisible = false;

    #endregion
    #region projectFolderEvents

    private static void OnProjectLoaded()
    {
        ValidateWindows();
        foreach (AssetsWindow? window in currentWindows) window?.OnProjectLoadedInternal();
    }

    private static void OnProjectClosing()
    {
        ValidateWindows();
        foreach (AssetsWindow? window in currentWindows) window?.OnProjectClosingInternal();
    }

    private static void OnProjectClosed()
    {
        ValidateWindows();
        foreach (AssetsWindow? window in currentWindows) window?.OnProjectClosedInternal();
    }

    private void OnProjectLoadedInternal()
    {
        SubscribeToFolderEventsIfNeeded();
        SyncAssetManagerSubscription();
        UpdateLibraryProjectState();
        string assetsPath = Path.Combine(ProjectManager.CurrentProjectPath!, "Assets");
        if (Directory.Exists(assetsPath)) Dispatcher.UIThread.Post(() => LoadAssets(assetsPath));
    }

    private void OnProjectClosingInternal() => UnsubscribeAssetManager();

    private void OnProjectClosedInternal()
    {
        if (subscribedToFolderEvents)
        {
            AssetDatabase.FolderChanged -= OnAssetFolderChanged;
            subscribedToFolderEvents = false;
        }
        Dispatcher.UIThread.Post(ShowNoProjectState);
    }

    private void OnAssetFolderChanged(string folderPath)
    {
        if (string.IsNullOrEmpty(currentPath) || !IsSameOrAncestorPath(currentPath, folderPath)) return;
        Dispatcher.UIThread.Post(() => LoadAssetsAtPathNew(currentPath), DispatcherPriority.Background);
    }

    private static bool IsSameOrAncestorPath(string viewedPath, string changedPath)
    {
        string a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(viewedPath));
        string b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(changedPath));
        if (a.Equals(b, StringComparison.OrdinalIgnoreCase)) return true;
        return b.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    #endregion

    /// <summary>
    /// Row data model backing the TableView. INotifyPropertyChanged so bound cells
    /// (name, type, size, tint, edit state) update live without rebuilding rows.
    /// </summary>
    private sealed class AssetRowItem : INotifyPropertyChanged
    {
        public required string Name { get; set; }
        public required Func<double, MaterialIcon> IconFactory { get; init; }
        public required bool IsFolder { get; init; }
        public required string FullPath { get; init; }
        public string? AssetId { get; init; }
        public AssetMetadata? AssetMetadata { get; init; }
        public ContextMenu? RowContextMenu { get; set; }

        private string typeLabel = string.Empty;
        public string TypeLabel { get => typeLabel; set => SetField(ref typeLabel, value); }

        private string sizeLabel = string.Empty;
        public string SizeLabel { get => sizeLabel; set => SetField(ref sizeLabel, value); }

        private IBrush rowBackground = TileDefaultBg;
        public IBrush RowBackground { get => rowBackground; set => SetField(ref rowBackground, value); }

        /// <summary>
        /// Short badge text shown next to the icon in table view (e.g. "P" or "E").
        /// Empty string for non-script assets.
        /// </summary>
        public string BadgeText { get; init; } = string.Empty;

        /// <summary>
        /// Accent color for the badge background. Ignored if BadgeText is empty.
        /// </summary>
        public IBrush? BadgeBrush { get; init; }

        private bool isEditing;
        public bool IsEditing { get => isEditing; set => SetField(ref isEditing, value); }

        public void CommitRename(string rawNewName)
        {
            if (!IsFolder && AssetId != null)
                TryRenameAsset(AssetId, rawNewName, Path.GetExtension(FullPath));
            else
                TryRenameOnDisk(FullPath, rawNewName, IsFolder,
                    IsFolder ? string.Empty : Path.GetExtension(FullPath));

            IsEditing = false;
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
        {
            if (Equals(field, value)) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    private sealed class InvertBoolConverter : IValueConverter
    {
        public static readonly InvertBoolConverter Instance = new();
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is bool b ? !b : value;
        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is bool b ? !b : value;
    }
}
