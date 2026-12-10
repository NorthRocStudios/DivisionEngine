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
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DivisionEngine.Editor.Controls;
using DivisionEngine.Editor.ViewModels;
using DivisionEngine.Nodes;
using DivisionEngine.Nodes.Geometry;
using Material.Icons;
using Material.Icons.Avalonia;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;

namespace DivisionEngine.Editor;

/// <summary>
/// Shared view for node editor windows. The graph itself is drawn by
/// <see cref="NodeGraphCanvas"/>; this class builds the inspector sidebar and context
/// menus from the view model, so a derived editor only has to supply a view model.
/// </summary>
public partial class NodeEditorWindow : EditorWindow
{
    private NodeEditorWindowViewModel? viewModel;
    private NodeGraphCanvas? graphCanvas;
    private StackPanel? inspectorPanel;
    private TextBox? nodeSearchBox;
    private Border? nodeSearchOverlay;
    private bool rebuildingInspector;
    private bool inspectorInteractionActive;
    private bool previewDragging;
    private Point lastPreviewPoint;

    /// <summary>Creates the node editor view.</summary>
    public NodeEditorWindow()
    {
        InitializeComponent();

        graphCanvas = this.FindControl<NodeGraphCanvas>("GraphCanvas");
        inspectorPanel = this.FindControl<StackPanel>("InspectorPanel");
        nodeSearchBox = this.FindControl<TextBox>("NodeSearchBox");
        nodeSearchOverlay = this.FindControl<Border>("NodeSearchOverlay");

        if (graphCanvas is not null)
        {
            graphCanvas.GraphContextRequested += OnGraphContextRequested;
            graphCanvas.SaveRequested += (_, _) => SaveGraph();
            graphCanvas.LoadRequested += (_, _) => OpenGraph();
        }

        DataContextChanged += (_, _) => AttachViewModel(DataContext as NodeEditorWindowViewModel);
        Loaded += (_, _) => SyncViewAfterLayout();

        // Clicking the canvas dismisses the add-node search overlay. The overlay sits
        // above the canvas, so its own clicks never reach this handler.
        graphCanvas?.AddHandler(PointerPressedEvent, (_, _) =>
            {
                if (viewModel?.IsNodeSearchOpen == true) viewModel.CloseNodeSearch();
            }, RoutingStrategies.Tunnel);
    }

    private void AttachViewModel(NodeEditorWindowViewModel? vm)
    {
        if (ReferenceEquals(viewModel, vm)) return;

        if (viewModel is not null)
        {
            viewModel.SelectionChanged -= OnSelectionChanged;
            viewModel.GraphStructureChanged -= OnGraphStructureChanged;
            viewModel.NodeValueChanged -= OnNodeValueChanged;
            viewModel.NodeSearchRequested -= OnNodeSearchRequested;
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        viewModel = vm;
        if (viewModel is not null)
        {
            viewModel.SelectionChanged += OnSelectionChanged;
            viewModel.GraphStructureChanged += OnGraphStructureChanged;
            viewModel.NodeValueChanged += OnNodeValueChanged;
            viewModel.NodeSearchRequested += OnNodeSearchRequested;
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }

        RebuildInspector();
        SyncViewAfterLayout();
        viewModel?.OnViewAttached();
    }

    private void SyncViewAfterLayout()
    {
        Dispatcher.UIThread.Post(() =>
        {
            viewModel?.RefreshView();
            RebuildInspector();
        }, DispatcherPriority.Background);
    }

    private void OnSelectionChanged(object? sender, EventArgs e) => RebuildInspector();

    private void OnGraphStructureChanged(object? sender, EventArgs e) => RebuildInspector();

    /// <summary>
    /// Keeps the inspector in sync while values are dragged directly on the canvas.
    /// Changes made from inspector controls are deliberately ignored, otherwise the
    /// focused editor would be recreated on every keystroke.
    /// </summary>
    private void OnNodeValueChanged(object? sender, NodeViewModel node)
    {
        // A custom inspector editor (the rotation dials) updates the node on every
        // pointer move. Rebuilding the inspector mid-drag would destroy the control
        // that owns pointer capture, so leave the live editor in place until the
        // interaction ends.
        if (inspectorInteractionActive) return;
        if (viewModel is null || !ReferenceEquals(viewModel.SelectedNode, node)) return;
        if (graphCanvas?.IsFocused == true) RebuildInspector();
    }

    private void OnNodeSearchRequested(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            nodeSearchBox?.Focus();
            nodeSearchBox?.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NodeEditorWindowViewModel.IsNodeSearchOpen) &&
            viewModel?.IsNodeSearchOpen == false)
        {
            Dispatcher.UIThread.Post(() => graphCanvas?.Focus(), DispatcherPriority.Input);
        }
        else if (e.PropertyName == nameof(NodeEditorWindowViewModel.ZoomText) &&
                 viewModel is not null &&
                 viewModel.SelectedNodes.Count == 0 &&
                 viewModel.SelectedConnection is null)
        {
            RebuildInspector();
        }
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (viewModel is null) return;
        if (e.Key == Key.Enter)
        {
            viewModel.AddFirstSearchResult();
            graphCanvas?.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            viewModel.CloseNodeSearch();
            graphCanvas?.Focus();
            e.Handled = true;
        }
    }

    private void OnSearchResultClick(object? sender, RoutedEventArgs e)
    {
        if (viewModel is null || sender is not Button { DataContext: NodeCatalogEntryViewModel entry }) return;
        viewModel.AddCatalogEntry(entry);
        graphCanvas?.Focus();
        e.Handled = true;
    }

    private void OnSaveGraphClick(object? sender, RoutedEventArgs e) => SaveGraph();

    private void OnOpenGraphClick(object? sender, RoutedEventArgs e) => OpenGraph();

    private async void SaveGraph()
    {
        if (viewModel is null) return;
        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;

        try
        {
            string safeName = string.Concat(viewModel.Graph.Name.Select(c =>
                Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            if (string.IsNullOrWhiteSpace(safeName)) safeName = "nodegraph";

            IStorageFile? file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save Node Graph",
                SuggestedFileName = $"{safeName}.nodegraph.json",
                DefaultExtension = "nodegraph.json",
                FileTypeChoices = [NodeGraphFileType],
            });
            if (file is null) return;

            await File.WriteAllTextAsync(file.Path.LocalPath, viewModel.SerializeGraph());
            viewModel.MarkSaved();
            viewModel.StatusText = $"Saved '{Path.GetFileName(file.Path.LocalPath)}'.";
        }
        catch (Exception ex)
        {
            viewModel.StatusText = $"Could not save graph: {ex.Message}";
        }
    }

    private async void OpenGraph()
    {
        if (viewModel is null) return;
        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;

        try
        {
            IReadOnlyList<IStorageFile> files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open Node Graph",
                AllowMultiple = false,
                FileTypeFilter = [NodeGraphFileType],
            });
            if (files.Count == 0) return;

            string json = await File.ReadAllTextAsync(files[0].Path.LocalPath);
            if (viewModel.LoadGraph(json))
            {
                viewModel.StatusText = $"Opened '{Path.GetFileName(files[0].Path.LocalPath)}'.";
                graphCanvas?.Focus();
            }
        }
        catch (Exception ex)
        {
            viewModel.StatusText = $"Could not open graph: {ex.Message}";
        }
    }

    private static readonly FilePickerFileType NodeGraphFileType = new("Node Graph")
    {
        Patterns = ["*.nodegraph.json", "*.json"],
    };

    private static readonly FilePickerFileType DsdfFileType = new("DSDF scene")
    {
        Patterns = ["*.dsdf"],
        MimeTypes = ["model/vnd.dsdf+json"],
    };

    private async void OnImportDocumentClick(object? sender, RoutedEventArgs e) => await ImportDocumentAsync();

    private async void OnExportDocumentClick(object? sender, RoutedEventArgs e) => await ExportDocumentAsync();

    private async System.Threading.Tasks.Task ImportDocumentAsync()
    {
        if (viewModel is null || !viewModel.HasDocumentTransfer) return;
        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;

        try
        {
            IReadOnlyList<IStorageFile> files = await topLevel.StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = "Import DSDF scene",
                    AllowMultiple = false,
                    FileTypeFilter = [DsdfFileType],
                });
            if (files.Count == 0) return;
            if (viewModel.ImportDocument(files[0].Path.LocalPath)) graphCanvas?.Focus();
        }
        catch (Exception ex)
        {
            viewModel?.StatusText = $"Could not import the DSDF scene: {ex.Message}";
        }
    }

    private async System.Threading.Tasks.Task ExportDocumentAsync()
    {
        if (viewModel is null || !viewModel.HasDocumentTransfer) return;
        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;

        try
        {
            string safeName = string.Concat(viewModel.Graph.Name.Select(c =>
                Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            if (string.IsNullOrWhiteSpace(safeName)) safeName = "geometry";
            IStorageFile? file = await topLevel.StorageProvider.SaveFilePickerAsync(
                new FilePickerSaveOptions
                {
                    Title = "Export DSDF scene",
                    SuggestedFileName = $"{safeName}.dsdf",
                    DefaultExtension = "dsdf",
                    FileTypeChoices = [DsdfFileType],
                });
            if (file is null) return;
            if (viewModel.ExportDocument(file.Path.LocalPath)) graphCanvas?.Focus();
        }
        catch (Exception ex)
        {
            viewModel?.StatusText = $"Could not export the DSDF scene: {ex.Message}";
        }
    }

    private void OnPreviewWheel(object? sender, PointerWheelEventArgs e)
    {
        viewModel?.OnPreviewPointerWheel(e.Delta.Y);
        e.Handled = true;
    }

    private void OnPreviewSurfaceSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (sender is not Control control) return;
        double scaling = TopLevel.GetTopLevel(control)?.RenderScaling ?? 1.0;
        viewModel?.OnPreviewSizeChanged(e.NewSize.Width, e.NewSize.Height, scaling);
    }

    private void OnPreviewPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control control) return;
        PointerPoint point = e.GetCurrentPoint(control);
        if (!point.Properties.IsLeftButtonPressed && !point.Properties.IsMiddleButtonPressed) return;
        previewDragging = true;
        lastPreviewPoint = point.Position;
        e.Pointer.Capture(control);
        e.Handled = true;
    }

    private void OnPreviewPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!previewDragging || sender is not Control control) return;
        Point current = e.GetPosition(control);
        double deltaX = current.X - lastPreviewPoint.X;
        double deltaY = current.Y - lastPreviewPoint.Y;
        lastPreviewPoint = current;
        viewModel?.OnPreviewPointerDrag(deltaX, deltaY);
        e.Handled = true;
    }

    private void OnPreviewPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!previewDragging) return;
        previewDragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnPreviewPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        previewDragging = false;
    }

    private void OnPreviewResetClick(object? sender, RoutedEventArgs e)
    {
        viewModel?.OnPreviewReset();
        graphCanvas?.Focus();
    }

    private void OnGraphContextRequested(object? sender, NodeCanvasContextRequestedEventArgs e)
    {
        if (viewModel is null || graphCanvas is null) return;

        ContextMenu menu = EditorMenus.Create();
        menu.Placement = PlacementMode.Pointer;

        if (e.Node is not null || e.Port is not null)
        {
            menu.Items.Add(EditorMenus.HeaderItem("Duplicate", MaterialIconKind.ContentDuplicate,
                viewModel.DuplicateSelection));
            menu.Items.Add(EditorMenus.HeaderItem("Delete", MaterialIconKind.Delete,
                viewModel.DeleteSelection, EditorColor.FromRGB(220, 120, 120)));
            menu.Items.Add(new Separator());
            menu.Items.Add(EditorMenus.HeaderItem("Frame Selection", MaterialIconKind.FitToScreen,
                viewModel.FrameSelection));
        }
        else if (e.Connection is not null)
        {
            menu.Items.Add(EditorMenus.HeaderItem("Delete Connection", MaterialIconKind.Delete,
                () => viewModel.RemoveConnection(e.Connection), EditorColor.FromRGB(220, 120, 120)));
            menu.Items.Add(EditorMenus.HeaderItem("Select Source Node", MaterialIconKind.GraphOutline,
                () => viewModel.SelectNode(e.Connection.Output.Node)));
            menu.Items.Add(EditorMenus.HeaderItem("Select Target Node", MaterialIconKind.GraphOutline,
                () => viewModel.SelectNode(e.Connection.Input.Node)));
        }
        else
        {
            menu.Items.Add(EditorMenus.HeaderItem("Add Node…", MaterialIconKind.Plus,
                () => viewModel.OpenNodeSearch(e.WorldPoint.X, e.WorldPoint.Y)));
            menu.Items.Add(new Separator());

            foreach (NodeCatalogGroupViewModel group in viewModel.CatalogGroups)
                AddCatalogGroup(menu, group, viewModel, e.WorldPoint.X, e.WorldPoint.Y);
        }

        menu.Open(graphCanvas);
    }

    /// <summary>
    /// Adds one top-level catalog category as a submenu, nesting the node menu paths
    /// below it (for example Geometry → Primitives → Sphere) instead of flattening every
    /// geometry operator into one long list.
    /// </summary>
    private void AddCatalogGroup(ContextMenu menu, NodeCatalogGroupViewModel group,
        NodeEditorWindowViewModel viewModel, double worldX, double worldY)
    {
        List<NodeCatalogEntryViewModel> direct = [];
        Dictionary<string, List<NodeCatalogEntryViewModel>> subcategories =
            new(StringComparer.OrdinalIgnoreCase);

        foreach (NodeCatalogEntryViewModel entry in group.Entries)
        {
            string[] parts = entry.MenuPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3)
            {
                if (!subcategories.TryGetValue(parts[1], out List<NodeCatalogEntryViewModel>? list))
                {
                    list = [];
                    subcategories[parts[1]] = list;
                }
                list.Add(entry);
            }
            else
            {
                direct.Add(entry);
            }
        }

        List<MenuItem> children = [];
        foreach (NodeCatalogEntryViewModel entry in direct.OrderBy(e => e.DisplayName,
                     StringComparer.OrdinalIgnoreCase))
        {
            NodeCatalogEntryViewModel captured = entry;
            children.Add(EditorMenus.HeaderItem(entry.DisplayName, entry.Icon,
                () => viewModel.AddNode(captured.Registration, worldX, worldY)));
        }

        foreach ((string name, List<NodeCatalogEntryViewModel> entries) in subcategories
                     .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            List<MenuItem> subItems = [];
            foreach (NodeCatalogEntryViewModel entry in entries.OrderBy(e => e.DisplayName,
                         StringComparer.OrdinalIgnoreCase))
            {
                NodeCatalogEntryViewModel captured = entry;
                subItems.Add(EditorMenus.HeaderItem(entry.DisplayName, entry.Icon,
                    () => viewModel.AddNode(captured.Registration, worldX, worldY)));
            }
            children.Add(EditorUI.CreateSubmenu(name, MaterialIconKind.Shape, subItems));
        }

        if (children.Count > 0)
            menu.Items.Add(EditorUI.CreateSubmenu(group.Name, MaterialIconKind.Shape, children));
    }

    private void RebuildInspector()
    {
        if (inspectorPanel is null || rebuildingInspector) return;
        rebuildingInspector = true;
        try
        {
            inspectorPanel.Children.Clear();
            if (viewModel is null)
            {
                inspectorPanel.Children.Add(TextBlock("No graph.", 11, NodeEditorTheme.TextDim));
                return;
            }

            if (viewModel.SelectedConnection is not null)
                BuildConnectionInspector(viewModel, viewModel.SelectedConnection);
            else if (viewModel.SelectedNodes.Count > 1)
                BuildMultiSelectionInspector(viewModel);
            else if (viewModel.SelectedNode is not null)
                BuildNodeInspector(viewModel, viewModel.SelectedNode);
            else
                BuildGraphInspector(viewModel);
        }
        finally
        {
            rebuildingInspector = false;
        }
    }

    private void BuildGraphInspector(NodeEditorWindowViewModel vm)
    {
        inspectorPanel!.Children.Add(TextBlock(vm.Graph.Name, 17, NodeEditorTheme.TextPrimary, FontWeight.SemiBold));

        inspectorPanel.Children.Add(Separator());
        inspectorPanel.Children.Add(KeyValueRow("Nodes", vm.Nodes.Count.ToString(CultureInfo.InvariantCulture)));
        inspectorPanel.Children.Add(KeyValueRow("Connections", vm.Connections.Count.ToString(CultureInfo.InvariantCulture)));
        inspectorPanel.Children.Add(KeyValueRow("Node types", vm.CatalogGroups.Sum(g => g.Entries.Count).ToString(CultureInfo.InvariantCulture)));

        inspectorPanel.Children.Add(Separator());
        inspectorPanel.Children.Add(TextBlock("Select a node to edit its parameters.", 10.5, NodeEditorTheme.TextDim));
    }

    private void BuildMultiSelectionInspector(NodeEditorWindowViewModel vm)
    {
        AddSectionHeader("Selection");
        inspectorPanel!.Children.Add(TextBlock($"{vm.SelectedNodes.Count} nodes selected", 16,
            NodeEditorTheme.TextPrimary, FontWeight.SemiBold));

        StackPanel names = new() { Spacing = 1, Margin = new Thickness(0, 4, 0, 4) };
        foreach (NodeViewModel node in vm.SelectedNodes.Take(10))
            names.Children.Add(TextBlock(node.Name, 10.5, NodeEditorTheme.TextSecondary));
        if (vm.SelectedNodes.Count > 10)
            names.Children.Add(TextBlock($"and {vm.SelectedNodes.Count - 10} more…", 10, NodeEditorTheme.TextDim));
        inspectorPanel.Children.Add(names);

        inspectorPanel.Children.Add(Separator());
        inspectorPanel.Children.Add(ActionButton("Duplicate", MaterialIconKind.ContentDuplicate, vm.DuplicateSelection));
        inspectorPanel.Children.Add(ActionButton("Delete", MaterialIconKind.Delete, vm.DeleteSelection,
            EditorColor.FromRGB(220, 120, 120)));
        inspectorPanel.Children.Add(ActionButton("Frame Selection", MaterialIconKind.FitToScreen, vm.FrameSelection));
    }

    private void BuildConnectionInspector(NodeEditorWindowViewModel vm, ConnectionViewModel connection)
    {
        AddSectionHeader("Connection");
        inspectorPanel!.Children.Add(TextBlock("Wire", 16, NodeEditorTheme.TextPrimary, FontWeight.SemiBold));
        inspectorPanel.Children.Add(TextBlock(connection.Output.TypeName, 10, NodeEditorTheme.TextDim));

        StackPanel endpoints = new() { Spacing = 2, Margin = new Thickness(0, 6, 0, 2) };
        endpoints.Children.Add(TextBlock($"{connection.Output.Node.Name} · {connection.Output.Name}",
            10.5, NodeEditorTheme.TextPrimary));
        endpoints.Children.Add(TextBlock("â†“", 11, NodeEditorTheme.TextDim));
        endpoints.Children.Add(TextBlock($"{connection.Input.Node.Name} · {connection.Input.Name}",
            10.5, NodeEditorTheme.TextPrimary));
        inspectorPanel.Children.Add(endpoints);

        inspectorPanel.Children.Add(Separator());
        inspectorPanel.Children.Add(ActionButton("Delete Connection", MaterialIconKind.Delete,
            () => vm.RemoveConnection(connection), EditorColor.FromRGB(220, 120, 120)));
        inspectorPanel.Children.Add(ActionButton("Select Source", MaterialIconKind.GraphOutline,
            () => vm.SelectNode(connection.Output.Node)));
        inspectorPanel.Children.Add(ActionButton("Select Target", MaterialIconKind.GraphOutline,
            () => vm.SelectNode(connection.Input.Node)));
    }

    private void BuildNodeInspector(NodeEditorWindowViewModel vm, NodeViewModel node)
    {
        Grid header = new()
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 7,
        };
        MaterialIcon icon = new()
        {
            Kind = node.Icon,
            Width = 18,
            Height = 18,
            Foreground = node.AccentBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(icon, 0);
        header.Children.Add(icon);

        // Node names describe the operation and are not editable. Future node groups
        // are the intended place for user-authored labels.
        TextBlock nameBlock = TextBlock(node.Name, 15, NodeEditorTheme.TextPrimary,
            FontWeight.SemiBold, "Node names describe the operation and cannot be renamed.");
        nameBlock.VerticalAlignment = VerticalAlignment.Center;
        nameBlock.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(nameBlock, 1);
        header.Children.Add(nameBlock);
        inspectorPanel!.Children.Add(header);

        inspectorPanel.Children.Add(TextBlock(node.MenuPath, 9.5, NodeEditorTheme.TextDim));
        if (!string.IsNullOrWhiteSpace(node.Description))
            inspectorPanel.Children.Add(TextBlock(node.Description!, 10, NodeEditorTheme.TextSecondary));

        if (node.Inputs.Count > 0)
        {
            AddSectionHeader("Inputs");
            foreach (NodePortViewModel port in node.Inputs)
                BuildPortEditor(vm, node, port);
        }

        if (node.Properties.Count > 0)
        {
            AddSectionHeader("Properties");
            foreach (NodePropertyViewModel property in node.Properties)
                BuildPropertyEditor(vm, node, property);
        }

        if (node.Outputs.Count > 0)
        {
            AddSectionHeader("Outputs");
            foreach (NodePortViewModel port in node.Outputs)
            {
                Grid row = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                row.Children.Add(TextBlock(port.Name, 10.5, NodeEditorTheme.TextSecondary));
                TextBlock type = TextBlock(port.TypeName, 9.5, NodeEditorTheme.TextDim);
                Grid.SetColumn(type, 1);
                row.Children.Add(type);
                inspectorPanel.Children.Add(row);
            }
        }

        inspectorPanel.Children.Add(Separator());
        inspectorPanel.Children.Add(ActionButton("Duplicate Node", MaterialIconKind.ContentDuplicate, vm.DuplicateSelection));
        inspectorPanel.Children.Add(ActionButton("Delete Node", MaterialIconKind.Delete, vm.DeleteSelection,
            EditorColor.FromRGB(220, 120, 120)));
    }

    private void BuildPortEditor(NodeEditorWindowViewModel vm, NodeViewModel node, NodePortViewModel port)
    {
        NodeConnection? connection = vm.Graph.GetInputConnection(port.Model);
        if (connection is not null)
        {
            BuildConnectedPortRow(vm, port, connection);
            return;
        }

        object? value = port.Model.DefaultValue;
        if (IsEulerRotationPort(node, port))
        {
            BuildEulerRotationEditor(vm, node, port);
            return;
        }

        Control editor = CreateValueEditor(
            value?.GetType() ?? port.Model.ValueType ?? typeof(object),
            value,
            port.Model.Min,
            port.Model.Max,
            port.Model.Step > 0 ? port.Model.Step : null,
            newValue => vm.RecordChange($"Edit {node.Name}.{port.Name}",
                () => vm.SetPortDefault(port, newValue)),
            port.Kind == NodeValueKind.Color);
        inspectorPanel!.Children.Add(LabeledRow(port.Name, editor, port.Tooltip));
    }

    /// <summary>
    /// A connected input keeps its port name on the left and the source wire on the
    /// right, in one row. The wire can be detached without opening a separate section.
    /// </summary>
    private void BuildConnectedPortRow(NodeEditorWindowViewModel vm, NodePortViewModel port,
        NodeConnection connection)
    {
        Grid row = new()
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Margin = new Thickness(0, 0, 0, 4),
            MinHeight = 24,
        };

        TextBlock label = TextBlock(port.Name, 10.5, NodeEditorTheme.TextSecondary,
            tooltip: port.Tooltip);
        label.VerticalAlignment = VerticalAlignment.Center;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        row.Children.Add(label);

        StackPanel source = new()
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        Border dot = new()
        {
            Width = 7,
            Height = 7,
            CornerRadius = new CornerRadius(4),
            Background = port.Brush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        source.Children.Add(dot);
        TextBlock sourceName = TextBlock($"{connection.Output.Node.Name} · {connection.Output.Name}",
            10, NodeEditorTheme.TextPrimary);
        sourceName.TextTrimming = TextTrimming.CharacterEllipsis;
        sourceName.MaxWidth = 126;
        sourceName.VerticalAlignment = VerticalAlignment.Center;
        source.Children.Add(sourceName);
        Button disconnect = SmallButton("×", () =>
        {
            vm.DetachInput(port, out _);
            RebuildInspector();
        });
        ToolTip.SetTip(disconnect, "Disconnect");
        source.Children.Add(disconnect);
        Grid.SetColumn(source, 1);
        row.Children.Add(source);
        inspectorPanel!.Children.Add(row);
    }

    /// <summary>
    /// Places a field label and its editor in the same two-column row. Labels get the
    /// flexible column so long names ellipsize rather than pushing the editor down.
    /// </summary>
    private static Grid LabeledRow(string label, Control editor, string? tooltip = null)
    {
        Grid row = new()
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Margin = new Thickness(0, 0, 0, 2),
            MinHeight = 24,
        };

        TextBlock labelBlock = TextBlock(label, 10.5, NodeEditorTheme.TextSecondary,
            tooltip: tooltip);
        labelBlock.VerticalAlignment = VerticalAlignment.Center;
        labelBlock.TextWrapping = TextWrapping.NoWrap;
        labelBlock.TextTrimming = TextTrimming.CharacterEllipsis;
        row.Children.Add(labelBlock);

        editor.HorizontalAlignment = HorizontalAlignment.Right;
        editor.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(editor, 1);
        row.Children.Add(editor);
        return row;
    }

    private static bool IsEulerRotationPort(NodeViewModel node, NodePortViewModel port) =>
        node.Model is DsdfRotateNode &&
        port.Name.Equals("Rotation", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The Rotate node stores a quaternion, which is hard to author as four raw
    /// components. Its side-panel editor is instead three Euler dials; the quaternion is
    /// still the stored port value, so connections and .dsdf export are unchanged.
    /// </summary>
    private void BuildEulerRotationEditor(NodeEditorWindowViewModel vm, NodeViewModel node,
        NodePortViewModel port)
    {
        float4 initial = port.Model.DefaultValue is float4 value ? value : new float4(0f, 0f, 0f, 1f);
        EulerRotationControl control = new(initial);
        bool dragging = false;

        // One undo step per dial drag rather than one per pointer move.
        control.RotationDragStarted += () =>
        {
            if (dragging) return;
            dragging = true;
            inspectorInteractionActive = true;
            vm.BeginChange($"Rotate {node.Name}");
        };
        control.RotationDragEnded += () =>
        {
            if (!dragging) return;
            dragging = false;
            inspectorInteractionActive = false;
            vm.EndChange();
        };
        control.RotationChanged += rotation =>
        {
            if (dragging)
                vm.SetPortDefault(port, rotation);
            else
                vm.RecordChange($"Rotate {node.Name}", () => vm.SetPortDefault(port, rotation));
        };

        inspectorPanel!.Children.Add(control);
    }

    private void BuildPropertyEditor(NodeEditorWindowViewModel vm, NodeViewModel node, NodePropertyViewModel property)
    {
        Control editor = CreateValueEditor(
            property.ValueType,
            property.Value,
            property.Min,
            property.Max,
            property.Step,
            newValue => vm.RecordChange($"Edit {node.Name}.{property.DisplayName}",
                () => vm.SetNodeProperty(property, newValue)),
            property.IsColor);
        inspectorPanel!.Children.Add(LabeledRow(property.DisplayName, editor, property.Tooltip));
    }

    private Control CreateValueEditor(Type valueType, object? value, double? min, double? max,
        double? step, Action<object?> apply, bool isColor = false)
    {
        if (valueType == typeof(bool))
        {
            CheckBox check = new() { IsChecked = value is true, Classes = { "field-editor" } };
            check.Click += (_, _) => apply(check.IsChecked == true);
            return check;
        }

        if (valueType == typeof(string))
        {
            TextBox text = new()
            {
                Text = value?.ToString() ?? string.Empty,
                FontSize = 11,
                Classes = { "field-editor" },
                Width = 150,
            };
            void Commit()
            {
                if (!Equals(text.Text, value?.ToString())) apply(text.Text);
            }
            text.LostFocus += (_, _) => Commit();
            text.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                Commit();
                graphCanvas?.Focus();
                e.Handled = true;
            };
            return text;
        }

        if (valueType.IsEnum)
        {
            ComboBox combo = new() { Classes = { "field-editor" }, Width = 150 };
            foreach (string name in Enum.GetNames(valueType)) combo.Items.Add(name);
            combo.SelectedItem = value?.ToString();
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedItem is string selected)
                    apply(Enum.Parse(valueType, selected));
            };
            return combo;
        }

        if (valueType == typeof(float4))
        {
            if (!isColor) return CreateVectorEditor(valueType, value, apply);
            float4 color = value is float4 vector ? vector : new float4(1, 1, 1, 1);
            ColorPicker picker = new()
            {
                Color = Color.FromArgb(ToByte(color.w), ToByte(color.x), ToByte(color.y), ToByte(color.z)),
                Height = 22,
                Width = 70,
                IsAlphaVisible = true,
                IsAlphaEnabled = true,
                IsColorSpectrumVisible = true,
                IsColorPreviewVisible = true,
                IsColorComponentsVisible = false,
                IsComponentTextInputVisible = false,
                IsComponentSliderVisible = false,
                IsHexInputVisible = false,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                FontSize = 11,
            };
            picker.ColorChanged += (_, _) =>
            {
                Color selected = picker.Color;
                apply(new float4(selected.R / 255f, selected.G / 255f, selected.B / 255f, selected.A / 255f));
            };
            return picker;
        }

        if (valueType == typeof(float2) || valueType == typeof(float3))
        {
            return CreateVectorEditor(valueType, value, apply);
        }

        if (IsNumericType(valueType))
        {
            double number = Convert.ToDouble(value ?? 0, CultureInfo.InvariantCulture);
            NumericUpDown numeric = new()
            {
                Value = (decimal)number,
                Minimum = (decimal)(min ?? -1000000000),
                Maximum = (decimal)(max ?? 1000000000),
                Increment = (decimal)(step ?? (valueType == typeof(int) ? 1 : 0.01)),
                FormatString = valueType == typeof(int) ? "0" : "0.###",
                Classes = { "field-editor" },
                Width = 150,
                ShowButtonSpinner = false,
                HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            numeric.ValueChanged += (_, _) =>
            {
                if (numeric.Value is not decimal captured) return;
                object converted = ConvertNumeric(captured, valueType);
                if (!Equals(converted, value)) apply(converted);
            };
            return numeric;
        }

        TextBox readOnly = new()
        {
            Text = value?.ToString() ?? "—",
            IsReadOnly = true,
            FontSize = 10,
            Classes = { "field-editor" },
            Width = 150,
        };
        return readOnly;
    }

    private Control CreateVectorEditor(Type valueType, object? value, Action<object?> apply)
    {
        int components = valueType == typeof(float2) ? 2 : valueType == typeof(float3) ? 3 : 4;
        float[] values = new float[components];
        if (value is float2 v2) { values[0] = v2.x; values[1] = v2.y; }
        else if (value is float3 v3) { values[0] = v3.x; values[1] = v3.y; values[2] = v3.z; }
        else if (value is float4 v4) { values[0] = v4.x; values[1] = v4.y; values[2] = v4.z; values[3] = v4.w; }

        StackPanel panel = new() { Orientation = Orientation.Horizontal, Spacing = 3, HorizontalAlignment = HorizontalAlignment.Right };
        NumericUpDown[] boxes = new NumericUpDown[components];
        string[] labels = ["X", "Y", "Z", "W"];

        for (int i = 0; i < components; i++)
        {
            int index = i;
            TextBlock label = new() { Text = labels[i], FontSize = 9, Foreground = NodeEditorTheme.TextDim, VerticalAlignment = VerticalAlignment.Center };
            NumericUpDown box = new()
            {
                Value = (decimal)values[i],
                Minimum = -1000000,
                Maximum = 1000000,
                Increment = 0.01m,
                FormatString = "0.###",
                Classes = { "field-editor" },
                Width = 38,
                ShowButtonSpinner = false,
                Margin = new Thickness(0),
            };
            box.ValueChanged += (_, _) =>
            {
                if (box.Value is not decimal captured) return;
                values[index] = (float)captured;
                object vector = components switch
                {
                    2 => new float2(values[0], values[1]),
                    3 => new float3(values[0], values[1], values[2]),
                    _ => new float4(values[0], values[1], values[2], values[3]),
                };
                apply(vector);
            };
            boxes[i] = box;
            panel.Children.Add(label);
            panel.Children.Add(box);
        }

        return panel;
    }

    private static bool IsNumericType(Type type)
        => type == typeof(float) || type == typeof(double) || type == typeof(int) ||
           type == typeof(long) || type == typeof(short) || type == typeof(byte) ||
           type == typeof(uint) || type == typeof(ulong);

    private static object ConvertNumeric(decimal value, Type type)
    {
        if (type == typeof(float)) return (float)value;
        if (type == typeof(double)) return (double)value;
        if (type == typeof(int)) return (int)value;
        if (type == typeof(long)) return (long)value;
        if (type == typeof(short)) return (short)value;
        if (type == typeof(byte)) return (byte)value;
        if (type == typeof(uint)) return (uint)value;
        if (type == typeof(ulong)) return (ulong)value;
        return Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
    }

    private static byte ToByte(float value) => (byte)Math.Clamp((int)(value * 255f), 0, 255);

    private void AddSectionHeader(string text)
    {
        TextBlock header = new()
        {
            Text = text.ToUpperInvariant(),
            FontSize = 9,
            FontWeight = FontWeight.SemiBold,
            Foreground = NodeEditorTheme.TextDim,
            Margin = new Thickness(0, 8, 0, 1),
        };
        inspectorPanel!.Children.Add(header);
    }

    private static TextBlock TextBlock(string text, double fontSize, IBrush brush,
        FontWeight weight = FontWeight.Normal, string? tooltip = null)
    {
        TextBlock block = new()
        {
            Text = text,
            FontSize = fontSize,
            Foreground = brush,
            FontWeight = weight,
            TextWrapping = TextWrapping.Wrap,
        };
        if (tooltip is not null) ToolTip.SetTip(block, tooltip);
        return block;
    }

    private static Border Separator() => new()
    {
        Height = 1,
        Background = NodeEditorTheme.ToolbarBorder,
        Margin = new Thickness(0, 7, 0, 2),
    };

    private static Grid KeyValueRow(string key, string value)
    {
        Grid row = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        row.Children.Add(TextBlock(key, 10.5, NodeEditorTheme.TextSecondary));
        TextBlock valueBlock = TextBlock(value, 10.5, NodeEditorTheme.TextPrimary);
        Grid.SetColumn(valueBlock, 1);
        row.Children.Add(valueBlock);
        return row;
    }

    private static Button ActionButton(string text, MaterialIconKind icon, Action action, IBrush? foreground = null)
    {
        StackPanel content = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(new MaterialIcon
        {
            Kind = icon,
            Width = 13,
            Height = 13,
            Foreground = foreground ?? NodeEditorTheme.TextPrimary,
            VerticalAlignment = VerticalAlignment.Center,
        });
        content.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            Foreground = foreground ?? NodeEditorTheme.TextPrimary,
            VerticalAlignment = VerticalAlignment.Center,
        });
        Button button = new()
        {
            Content = content,
            Background = EditorColor.FromRGB(52, 52, 52),
            Foreground = foreground ?? NodeEditorTheme.TextPrimary,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(7, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 1, 0, 1),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        button.Click += (_, _) => action();
        return button;
    }

    private static Button SmallButton(string text, Action action)
    {
        Button button = new()
        {
            Content = text,
            FontSize = 12,
            Width = 20,
            Height = 18,
            Padding = new Thickness(0),
            Background = EditorColor.FromRGB(40, 40, 40),
            Foreground = NodeEditorTheme.TextSecondary,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(2),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        button.Click += (_, _) => action();
        return button;
    }
}
