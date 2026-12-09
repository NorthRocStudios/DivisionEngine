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
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DivisionEngine.Components;
using DivisionEngine.Editor.Undo;
using Material.Icons;
using Material.Icons.Avalonia;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DivisionEngine.Editor;

/// <summary>
/// Window for displaying an entity hierarchy view of the ECS world.
/// </summary>
public partial class WorldWindow : EditorWindow
{
    private readonly StackPanel entitiesPanel;
    private readonly ScrollViewer scrollViewer;
    private readonly TextBlock entitiesHeader;
    private readonly TextBox headerSearchBox;
    private readonly StackPanel header;
    private readonly Grid mainGrid;

    private readonly DispatcherTimer worldWinUpdater;
    private readonly Dictionary<uint, EntityItemControl> entityControls;

    private readonly HashSet<uint> curEntities;
    private string searchFilter = string.Empty;

    /// <summary>
    /// Represents an item in the entity display list used by this window's stack panel, internal only.
    /// </summary>
    private class EntityItemControl : Border
    {
        private readonly uint entityId;
        private readonly TextBlock idText;
        private readonly TextBlock nameText;
        private readonly StackPanel panel;
        private readonly ContextMenu contextMenu;
        private readonly TextBox renameTextBox;
        private bool isRenaming = false;
        private bool isSelected = false;
        private bool isPointerOver = false;

        public uint EntityId => entityId;
        public string? CurrentName => nameText.Text;

        /// <summary>
        /// Reports the base type as the style key. A row is a Border with extra behaviour,
        /// and type selectors match the concrete key, so this is what lets the row look in
        /// Styles/World.axaml be written as Border.world-row.
        /// </summary>
        protected override Type StyleKeyOverride => typeof(Border);

        public EntityItemControl(uint entityId, World? world)
        {
            this.entityId = entityId;

            // Set up visual appearance
            Classes.Add("world-row");
            // The surface carries the row's state (normal, hover, selected, renaming), so
            // it is assigned by UpdateBackground/StartRename/CancelRename instead of styled.
            Background = EditorColor.FromRGB(17, 17, 17);

            // Create content panel
            panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Classes = { "world-row-content" },
                IsHitTestVisible = true,
            };
            idText = new TextBlock
            {
                Text = $"{entityId}",
                Classes = { "world-row-id" },
                MinWidth = 20,
            };
            nameText = new TextBlock
            {
                Classes = { "world-row-name" },
            };
            renameTextBox = new TextBox
            {
                PlaceholderText = "Rename",
                Classes = { "world-row-rename" },
                IsVisible = false,
                MinWidth = 100,
                // The Fluent TextBox theme swaps Foreground on :focus, and a rename box is
                // focused for its whole life, so this one colour stays local.
                Foreground = EditorColor.FromRGB(220, 220, 220),
            };

            // Handle rename textbox events
            renameTextBox.KeyDown += (s, e) =>
            {
                if (e.Key == Avalonia.Input.Key.Enter) FinishRename();
                else if (e.Key == Avalonia.Input.Key.Escape) CancelRename();
            };
            renameTextBox.LostFocus += (s, e) => FinishRename();

            panel.Children.Add(idText);
            panel.Children.Add(nameText);
            panel.Children.Add(renameTextBox);
            Child = panel;

            contextMenu = CreateContextMenu(entityId); // Build context menu
            UpdateDisplay(world); // Update world display

            // Add handlers
            PointerPressed += (s, e) => 
            {
                if (!isRenaming) Selection.SelectEntity(entityId);
            };
            ContextRequested += (s, e) =>
            {
                if (!isRenaming)
                {
                    contextMenu?.Open(this);
                    e.Handled = true;
                }
            };
            PointerEntered += (s, e) =>
            {
                if (!isRenaming)
                {
                    isPointerOver = true;
                    UpdateBackground();
                }
            };
            PointerExited += (s, e) =>
            {
                if (!isRenaming)
                {
                    isPointerOver = false;
                    UpdateBackground();
                }
            };
        }

        /// <summary>
        /// Creates the context menu for entities in the world window.
        /// </summary>
        /// <param name="entityId">Entity to create context menu for</param>
        /// <returns>Context menu control for entity</returns>
        private ContextMenu CreateContextMenu(uint entityId)
        {
            ContextMenu menu = EditorMenus.Create();
            List<MenuItem> menuItems = [];

            // Rename entity
            MenuItem renameItem = new MenuItem
            {
                Header = "Rename",
                Icon = new MaterialIcon { Kind = MaterialIconKind.Rename, Classes = { "world-menu-icon" } },
                Classes = { "world-entity-menu-item" },
            };
            renameItem.Click += (s, e) => StartRename();
            menuItems.Add(renameItem);

            // Duplicate entity
            MenuItem duplicateItem = new MenuItem
            {
                Header = "Duplicate",
                Icon = new MaterialIcon { Kind = MaterialIconKind.ContentDuplicate, Classes = { "world-menu-icon" } },
                Classes = { "world-entity-menu-item" },
            };
            duplicateItem.Click += (s, e) =>
            {
                World? w = WorldManager.CurrentWorld;
                if (w != null && w.EntityExists(entityId))
                    UndoManager.Execute(new DuplicateEntityCommand(entityId, w));
            };
            menuItems.Add(duplicateItem);

            // Delete entity
            MenuItem deleteItem = new MenuItem
            {
                Header = "Delete",
                Icon = new MaterialIcon { Kind = MaterialIconKind.Delete, Classes = { "world-menu-icon" } },
                Classes = { "world-entity-menu-item" },
                Foreground = EditorColor.FromRGB(220, 68, 68),
            };
            deleteItem.Click += (s, e) =>
            {
                World? w = WorldManager.CurrentWorld;
                if (w != null && w.EntityExists(entityId))
                    UndoManager.Execute(new RemoveEntityCommand(entityId, w));
            };
            menuItems.Add(deleteItem);
            menu.ItemsSource = menuItems;
            return menu;
        }

        public void SetSelected(bool selected)
        {
            if (isSelected == selected) return;
            isSelected = selected;
            UpdateBackground();
        }

        private void UpdateBackground()
        {
            if (isSelected)
                Background = EditorColor.FromRGB(40, 60, 100); // highlight color
            else if (isPointerOver)
                Background = EditorColor.FromRGB(32, 32, 32);
            else
                Background = EditorColor.FromRGB(17, 17, 17);
        }

        /// <summary>
        /// Starts the rename operation for entities.
        /// </summary>
        public void StartRename()
        {
            if (isRenaming) return;
            isRenaming = true;
            nameText.IsVisible = false;
            renameTextBox.IsVisible = true;
            renameTextBox.Text = nameText.Text?.Replace($"Entity_{entityId}", "");
            renameTextBox.Focus();
            renameTextBox.SelectAll();
            Background = EditorColor.FromRGB(68, 68, 68);
        }

        /// <summary>
        /// Finalizes the rename operation.
        /// </summary>
        public void FinishRename()
        {
            if (!isRenaming) return;
            string? newName = renameTextBox.Text?.Trim();
            if (string.IsNullOrWhiteSpace(newName)) newName = $"Entity_{entityId}";

            // Update the entity name in the world
            if (WorldManager.CurrentWorld != null)
            {
                if (W.HasComponent<Name>(entityId))
                {
                    Name? nameComp = W.GetComponent<Name>(entityId);
                    nameComp!.name = newName;
                }
                else W.AddComponent(entityId, new Name(newName));
            }

            CancelRename();
            UpdateDisplay(WorldManager.CurrentWorld);
        }

        /// <summary>
        /// Cancels the renaming operation.
        /// </summary>
        public void CancelRename()
        {
            if (!isRenaming) return;
            isRenaming = false;
            nameText.IsVisible = true;
            renameTextBox.IsVisible = false;
            Background = EditorColor.FromRGB(30, 30, 30);
            BorderBrush = EditorColor.FromRGB(30, 30, 30);
            BorderThickness = new Thickness(0);
        }

        /// <summary>
        /// Updates the display name during the world window tick.
        /// </summary>
        /// <param name="world">World to update names from</param>
        public void UpdateDisplay(World? world)
        {
            if (isRenaming) return;

            string displayName;
            if (world != null && world.HasComponent<Name>(entityId))
            {
                Name nameComp = world.GetComponent<Name>(entityId)!;
                displayName = string.IsNullOrWhiteSpace(nameComp.name) ? $"Entity_{entityId}" : nameComp.name;
            }
            else displayName = $"Entity_{entityId}";
            nameText.Text = displayName;
        }

        /// <summary>
        /// Checks if the entity is still visible with a search filter enabled.
        /// </summary>
        /// <param name="filter">Search filter</param>
        /// <returns>If the entity is still visible</returns>
        public bool IsVisibleWithFilter(string filter)
        {
            if (string.IsNullOrWhiteSpace(filter) ||
                entityId.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase) || // Search in entity ID
                CurrentName!.Contains(filter, StringComparison.OrdinalIgnoreCase)) // Search in entity name
                return true;
            return false;
        }
    }

    /// <summary>
    /// Creates a new instance of the world window.
    /// </summary>
    public WorldWindow()
    {
        InitializeComponent();
        curEntities = [];
        entityControls = [];

        header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Classes = { "world-header" },
        };
        entitiesHeader = new TextBlock
        {
            Text = "0",
            Classes = { "world-count" },
        };
        MaterialIcon searchIcon = new MaterialIcon
        {
            Kind = MaterialIconKind.Search,
            Classes = { "world-search-icon" },
        };
        headerSearchBox = new TextBox
        {
            InnerLeftContent = searchIcon,
            Text = "",
            PlaceholderText = "Search Entities...",
            Classes = { "world-search" },
            // Same reason as the rename box: the field keeps one colour while hovered or
            // focused, so Foreground stays local.
            Foreground = EditorColor.FromRGB(220, 220, 220),
        };
        headerSearchBox.TextChanged += OnSearchTextChanged;
        header.Children.Add(entitiesHeader);
        header.Children.Add(headerSearchBox);

        entitiesPanel = new StackPanel
        {
            Classes = { "world-list" },
        };
        Border separator = new Border
        {
            Classes = { "world-separator" },
        };
        scrollViewer = new ScrollViewer
        {
            Content = entitiesPanel,
            Classes = { "world-scroll" },
        };

        // Attach context menu
        AttachBackgroundContextMenu();

        // Create main grid with row definitions
        mainGrid = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
            },
            IsHitTestVisible = true,
        };
        mainGrid.PointerPressed += (s, e) =>
        {
            AvaloniaObject? source = e.Source as AvaloniaObject;
            while (source != null)
            {
                // Click was on an entity or its child elements, don't trigger background click
                if (source is EntityItemControl) return;
                source = (source as StyledElement)?.Parent;
            }

            Selection.Clear();
            PropertiesWindow.LoadWorldData(WorldManager.CurrentWorld);
        };

        Grid.SetRow(header, 0);
        Grid.SetRow(separator, 1);
        Grid.SetRow(scrollViewer, 2);
        mainGrid.Children.Add(header);
        mainGrid.Children.Add(separator);
        mainGrid.Children.Add(scrollViewer);
        this.FindControl<Border>("MainBorder")!.Child = mainGrid;

        Selection.OnSelectionChanged += OnSelectionChanged;
        Unloaded += (s, e) => Selection.OnSelectionChanged -= OnSelectionChanged;

        worldWinUpdater = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(20),
        };
        worldWinUpdater.Tick += WorldWinUpdater_Tick;
        worldWinUpdater.Start();
    }

    private void OnSelectionChanged(object? selection) => UpdateEntityHighlight();

    private void UpdateEntityHighlight()
    {
        if (Selection.SelectedType == SelectionType.Entity)
        {
            uint selectedId = Selection.Entity;
            foreach (var kv in entityControls) kv.Value.SetSelected(kv.Key == selectedId);
        }
        else
        {
            foreach (var kv in entityControls) kv.Value.SetSelected(kv.Key == uint.MaxValue);
        }
    }

    /// <summary>
    /// Attaches a context menu to the background of the world window. Entries are grouped
    /// into one submenu per kind of entity so the list stays readable as the engine grows.
    /// </summary>
    private void AttachBackgroundContextMenu()
    {
        ContextMenu backgroundContextMenu = EditorMenus.Create();

        // Bare entities first: they are the building blocks every other entry is made of.
        backgroundContextMenu.Items.Add(
            EditorUI.CreateContextMenuItem("Empty Entity", MaterialIconKind.DotsGrid,
                () => EditorUI.CreateEntityStatic("empty")));
        backgroundContextMenu.Items.Add(
            EditorUI.CreateContextMenuItem("Empty Transform", MaterialIconKind.Axis,
                () => EditorUI.CreateEntityStatic("emptyTransform")));

        backgroundContextMenu.Items.Add(new Separator());

        backgroundContextMenu.Items.Add(CreateEntityTypeSubmenu("Lights", MaterialIconKind.Lightbulb,
        [
            ("Directional Light", MaterialIconKind.WeatherSunny, "directionalLight"),
            ("Point Light", MaterialIconKind.LightbulbOn, "pointLight"),
            ("Area Light", MaterialIconKind.CeilingLight, "areaLight"),
        ]));

        backgroundContextMenu.Items.Add(CreateEntityTypeSubmenu("Scene", MaterialIconKind.Grass,
        [
            ("Environment", MaterialIconKind.Grass, "environment"),
            ("Camera", MaterialIconKind.Camera, "camera"),
        ]));

        backgroundContextMenu.Items.Add(new Separator());

        backgroundContextMenu.Items.Add(CreateEntityTypeSubmenu("SDF Primitives", MaterialIconKind.Shape,
        [
            ("Sphere", MaterialIconKind.Circle, "sphere"),
            ("Box", MaterialIconKind.Square, "box"),
            ("Rounded Box", MaterialIconKind.SquareRounded, "roundedBox"),
            ("Donut", MaterialIconKind.CircleDouble, "torus"),
            ("Pyramid", MaterialIconKind.Pyramid, "pyramid"),
            ("Plane", MaterialIconKind.SquareOutline, "plane"),
            ("Cylinder", MaterialIconKind.Cylinder, "cylinder"),
            ("Capsule", MaterialIconKind.Capsule, "capsule"),
            ("Cone", MaterialIconKind.Cone, "cone"),
            ("Terrain", MaterialIconKind.Terrain, "terrain"),
        ]));

        backgroundContextMenu.Items.Add(CreateEntityTypeSubmenu("SDF Fractals", MaterialIconKind.Star,
        [
            ("Mandelbulb", MaterialIconKind.Star, "mandelbulb"),
            ("Menger Sponge", MaterialIconKind.Grain, "mengersponge"),
            ("Mandelbox", MaterialIconKind.Cube, "mandelbox"),
        ]));

        backgroundContextMenu.Items.Add(new Separator());

        backgroundContextMenu.Items.Add(CreateEntityTypeSubmenu("Audio", MaterialIconKind.VolumeHigh,
        [
            ("Audio Source", MaterialIconKind.VolumeHigh, "audioSource"),
            ("Audio Listener", MaterialIconKind.Headphones, "audioListener"),
        ]));

        scrollViewer.ContextMenu = backgroundContextMenu;
    }

    /// <summary>
    /// Builds one "type of entity" submenu for the world window's create menu.
    /// </summary>
    /// <param name="title">Submenu label, e.g. "Lights".</param>
    /// <param name="icon">Icon shown on the submenu header.</param>
    /// <param name="entries">Display name, entry icon and entity type key for each item.</param>
    /// <returns>Populated submenu.</returns>
    private static MenuItem CreateEntityTypeSubmenu(string title, MaterialIconKind icon,
        (string DisplayName, MaterialIconKind Icon, string Key)[] entries)
    {
        List<MenuItem> items = [];
        foreach ((string displayName, MaterialIconKind entryIcon, string key) in entries)
            items.Add(EditorUI.CreateContextMenuItem(displayName, entryIcon,
                () => EditorUI.CreateEntityStatic(key)));
        return EditorUI.CreateSubmenu(title, icon, items);
    }

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        searchFilter = headerSearchBox.Text?.Trim() ?? string.Empty;
        ApplySearchFilter();
    }

    /// <summary>
    /// Applies a search filter from the header search field.
    /// </summary>
    private void ApplySearchFilter()
    {
        if (string.IsNullOrWhiteSpace(searchFilter))
        {
            foreach (EntityItemControl control in entityControls.Values)
                control.IsVisible = true;
        }
        else
        {
            foreach (EntityItemControl control in entityControls.Values)
                control.IsVisible = control.IsVisibleWithFilter(searchFilter);
        }

        // Update entity count display
        int visibleCount = entityControls.Values.Count(c => c.IsVisible);
        entitiesHeader.Text = $"{visibleCount} / {entityControls.Count}";
    }

    /// <summary>
    /// Called when the world window updates.
    /// </summary>
    private void WorldWinUpdater_Tick(object? sender, EventArgs e)
    {
        if (WorldManager.CurrentWorld == null) return;
        World w = WorldManager.CurrentWorld;

        // Update existing entity displays
        foreach (uint entityId in curEntities.ToList())
            if (entityControls.TryGetValue(entityId, out EntityItemControl? control))
                control.UpdateDisplay(w);

        UpdateListEntries();
    }

    /// <summary>
    /// Called when the entity list must be updated in-place.
    /// </summary>
    private void UpdateListEntries()
    {
        if (WorldManager.CurrentWorld == null) return;
        HashSet<uint> newEntities = [.. WorldManager.CurrentWorld.entities
            .Where(id => id != EditorCamera.EditorCameraId)];

        foreach (uint entityId in curEntities.ToList()) // Remove entities that no longer exist
        {
            if (!newEntities.Contains(entityId))
            {
                if (entityControls.TryGetValue(entityId, out EntityItemControl? control))
                {
                    entitiesPanel.Children.Remove(control);
                    entityControls.Remove(entityId);
                }
            }
        }

        foreach (uint entityId in newEntities) // Add new entities
        {
            if (!curEntities.Contains(entityId))
            {
                EntityItemControl control = new EntityItemControl(entityId, WorldManager.CurrentWorld);
                entityControls[entityId] = control;
                entitiesPanel.Children.Add(control);
            }
        }

        // Update current entities set
        curEntities.Clear();
        curEntities.UnionWith(newEntities);
        ApplySearchFilter(); // Apply search filter after updating entities
        UpdateEntityHighlight(); // Update selection highlighting

        // Update entity count display
        int visibleCount = entityControls.Values.Count(c => c.IsVisible);
        entitiesHeader.Text = $"{visibleCount} / {entityControls.Count}";
    }
}