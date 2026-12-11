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
using Avalonia.Layout;
using Avalonia.Threading;
using DivisionEngine.Components;
using DivisionEngine.Editor.Editing;
using DivisionEngine.Editor.Undo;
using DivisionEngine.Projects;
using Material.Icons;
using Material.Icons.Avalonia;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DivisionEngine.Editor;

/// <summary>
/// Window for displaying the loaded worlds and the entities inside each one.
/// </summary>
public partial class WorldWindow : EditorWindow
{
    // How often each world is compared with its file. Serializing a world is not free and
    // the answer only changes when something edits it, so this runs far less often than the
    // entity refresh.
    private const int SaveStateTickInterval = 25; // 25 x 20 ms = 500 ms

    private readonly StackPanel worldsPanel;
    private readonly ScrollViewer scrollViewer;
    private readonly TextBlock entitiesHeader;
    private readonly TextBox headerSearchBox;
    private readonly StackPanel header;
    private readonly Grid mainGrid;

    private readonly DispatcherTimer worldWinUpdater;
    private readonly Dictionary<World, WorldItemControl> worldControls;

    private string searchFilter = string.Empty;
    private int saveStateTicks;

    /// <summary>
    /// Represents an item in the entity display list used by this window's stack panel, internal only.
    /// </summary>
    private class EntityItemControl : Border
    {
        private readonly uint entityId;
        private readonly World world;
        private readonly TextBlock idText;
        private readonly TextBlock nameText;
        private readonly Grid panel;
        private readonly ContextMenu contextMenu;
        private readonly TextBox renameTextBox;
        private readonly Button enabledButton;
        private readonly MaterialIcon enabledIcon;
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

        public EntityItemControl(uint entityId, World world)
        {
            this.entityId = entityId;
            this.world = world;

            // Set up visual appearance
            Classes.Add("world-row");
            // The surface carries the row's state (normal, hover, selected, renaming), so
            // it is assigned by UpdateBackground/StartRename/CancelRename instead of styled.
            // Entity rows are darker than the world header above them, like an engine
            // hierarchy that nests items under a scene row.
            Background = EditorColor.FromRGB(10, 10, 10);

            // Create content panel: a fixed id gutter, the name, and - only for entities that
            // own an Enabled component - the eye toggle pinned to the row's right edge.
            panel = new Grid
            {
                Classes = { "world-row-content" },
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Auto),
                },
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
            enabledIcon = new MaterialIcon
            {
                Kind = MaterialIconKind.EyeOutline,
                Classes = { "world-row-toggle-icon" },
            };
            enabledButton = new Button
            {
                Content = enabledIcon,
                Classes = { "world-row-toggle" },
                IsVisible = false,
            };
            AutomationProperties.SetName(enabledButton, "Toggle object enabled state");
            // Clicking the eye must not also select the row: rows select on PointerPressed, and
            // a handled press stops bubbling here.
            enabledButton.PointerPressed += (s, e) => e.Handled = true;
            enabledButton.Click += (s, e) => ToggleEnabled();

            Grid.SetColumn(idText, 0);
            Grid.SetColumn(nameText, 1);
            Grid.SetColumn(renameTextBox, 1);
            Grid.SetColumn(enabledButton, 2);
            panel.Children.Add(idText);
            panel.Children.Add(nameText);
            panel.Children.Add(renameTextBox);
            panel.Children.Add(enabledButton);
            Child = panel;

            // Handle rename textbox events
            renameTextBox.KeyDown += (s, e) =>
            {
                if (e.Key == Avalonia.Input.Key.Enter) FinishRename();
                else if (e.Key == Avalonia.Input.Key.Escape) CancelRename();
            };
            renameTextBox.LostFocus += (s, e) => FinishRename();

            contextMenu = CreateContextMenu(entityId); // Build context menu
            UpdateDisplay(); // Update world display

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
                if (world.EntityExists(entityId))
                    UndoManager.Execute(new DuplicateEntityCommand(entityId, world));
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
                if (world.EntityExists(entityId))
                    UndoManager.Execute(new RemoveEntityCommand(entityId, world));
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
                Background = EditorColor.FromRGB(24, 24, 24);
            else
                Background = EditorColor.FromRGB(10, 10, 10);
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
            Background = EditorColor.FromRGB(56, 56, 56);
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
            if (world.HasComponent<Name>(entityId))
            {
                Name? nameComp = world.GetComponent<Name>(entityId);
                nameComp!.name = newName;
            }
            else world.AddComponent(entityId, new Name(newName));

            CancelRename();
            UpdateDisplay();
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
            Background = EditorColor.FromRGB(10, 10, 10);
        }

        /// <summary>
        /// Updates the display name and the Enabled state during the world window tick.
        /// </summary>
        public void UpdateDisplay()
        {
            if (isRenaming) return;

            string displayName;
            if (world.HasComponent<Name>(entityId))
            {
                Name nameComp = world.GetComponent<Name>(entityId)!;
                displayName = string.IsNullOrWhiteSpace(nameComp.name) ? $"Entity_{entityId}" : nameComp.name;
            }
            else displayName = $"Entity_{entityId}";
            nameText.Text = displayName;

            UpdateEnabledState();
        }

        /// <summary>
        /// Mirrors the entity's Enabled state on the row. The eye only exists for entities that
        /// own an <see cref="Enabled"/> component, and a switched-off row dims its name so the
        /// state reads even when the icon is not being looked at.
        /// </summary>
        private void UpdateEnabledState()
        {
            bool hasEnabled = EnabledToggle.CanToggle(world, entityId);
            enabledButton.IsVisible = hasEnabled;

            if (!hasEnabled)
            {
                SetClass(nameText, "off", false);
                return;
            }

            bool enabled = EnabledToggle.IsEnabled(world, entityId);
            enabledIcon.Kind = enabled ? MaterialIconKind.EyeOutline : MaterialIconKind.EyeOffOutline;
            SetClass(enabledIcon, "on", enabled);
            SetClass(nameText, "off", !enabled);
            ToolTip.SetTip(enabledButton, enabled ? "Turn this object off" : "Turn this object on");
        }

        /// <summary>
        /// Switches the entity on or off from the row's eye button. Deliberately leaves the
        /// selection alone: the click is a state shortcut, not a selection.
        /// </summary>
        private void ToggleEnabled()
        {
            if (!EnabledToggle.CanToggle(world, entityId)) return;

            EnabledToggle.Set(entityId, !EnabledToggle.IsEnabled(world, entityId));

            // The change is broadcast to every window; refresh this row immediately so the eye
            // flips under the pointer instead of on the next tick.
            UpdateDisplay();
        }

        /// <summary>Adds or removes a style class. Avalonia has no boolean class setter.</summary>
        private static void SetClass(StyledElement element, string name, bool present)
        {
            if (present)
            {
                if (!element.Classes.Contains(name)) element.Classes.Add(name);
            }
            else element.Classes.Remove(name);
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
    /// One world in the window's list: a header row with the world name and save state, and
    /// the world's entities underneath it.
    /// </summary>
    private class WorldItemControl : Border
    {
        private readonly World world;
        private readonly Border header;
        private readonly TextBlock nameText;
        private readonly Button expandButton;
        private readonly MaterialIcon chevronIcon;
        private readonly MaterialIcon dirtyIcon;
        private readonly StackPanel entityPanel;
        private readonly Dictionary<uint, EntityItemControl> entityControls;
        private readonly HashSet<uint> knownEntities;

        private bool isExpanded = true;

        public World World => world;
        public IEnumerable<EntityItemControl> Entities => entityControls.Values;
        public int TotalEntities => entityControls.Count;
        public int VisibleEntities => entityControls.Values.Count(control => control.IsVisible);

        /// <summary>
        /// Rows are Borders with extra behaviour, so the type selector matches Border.
        /// </summary>
        protected override Type StyleKeyOverride => typeof(Border);

        public WorldItemControl(World world)
        {
            this.world = world;
            Classes.Add("world-section");
            entityControls = [];
            knownEntities = [];

            chevronIcon = new MaterialIcon
            {
                Kind = MaterialIconKind.ChevronDown,
                Classes = { "world-section-chevron" },
            };
            expandButton = new Button
            {
                Content = chevronIcon,
                Classes = { "world-section-toggle" },
            };
            // Expanding must not clear the selection through the window background handler.
            expandButton.PointerPressed += (s, e) => e.Handled = true;
            expandButton.Click += (s, e) => SetExpanded(!isExpanded);

            Grid headerContent = new()
            {
                Classes = { "world-section-header-content" },
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Auto),
                },
            };
            MaterialIcon worldIcon = new()
            {
                Kind = MaterialIconKind.WorldWideWeb,
                Classes = { "world-section-icon" },
            };
            nameText = new TextBlock
            {
                Classes = { "world-section-name" },
            };
            dirtyIcon = new MaterialIcon
            {
                Kind = MaterialIconKind.Circle,
                Classes = { "world-dirty" },
                IsVisible = false,
            };
            ToolTip.SetTip(dirtyIcon, "Unsaved changes");

            Grid.SetColumn(expandButton, 0);
            Grid.SetColumn(worldIcon, 1);
            Grid.SetColumn(nameText, 2);
            Grid.SetColumn(dirtyIcon, 3);
            headerContent.Children.Add(expandButton);
            headerContent.Children.Add(worldIcon);
            headerContent.Children.Add(nameText);
            headerContent.Children.Add(dirtyIcon);

            header = new Border
            {
                Classes = { "world-section-header" },
                Child = headerContent,
            };

            entityPanel = new StackPanel
            {
                Classes = { "world-section-entities" },
            };

            StackPanel section = new();
            section.Children.Add(header);
            section.Children.Add(entityPanel);
            Child = section;

            UpdateSaveState(WorldStore.HasUnsavedChanges(world));
            SetExpanded(true);
        }

        /// <summary>Shows or hides the entities below the world header.</summary>
        public void SetExpanded(bool expanded)
        {
            isExpanded = expanded;
            entityPanel.IsVisible = expanded;
            chevronIcon.Kind = expanded ? MaterialIconKind.ChevronDown : MaterialIconKind.ChevronRight;
            AutomationProperties.SetName(expandButton,
                expanded ? $"Collapse world {world.Name}" : $"Expand world {world.Name}");
            ToolTip.SetTip(expandButton, expanded ? "Collapse world" : "Expand world");
        }

        /// <summary>
        /// Mirrors the world's saved state in the header: the name, the unsaved dot, and a
        /// tooltip naming the file the world is stored in.
        /// </summary>
        public void UpdateSaveState(bool needsSave)
        {
            nameText.Text = world.Name;
            dirtyIcon.IsVisible = needsSave;

            string path = world.File?.RelativePath ?? "Not saved yet";
            ToolTip.SetTip(header, needsSave ? $"{path}\nUnsaved changes" : path);
        }

        /// <summary>
        /// Rebuilds the entity rows for this world in place and applies the search filter.
        /// </summary>
        public void RefreshEntities(string filter)
        {
            HashSet<uint> current = [.. world.GetEntityIds()
                .Where(id => id != EditorCamera.EditorCameraId && !world.HasComponent<EditorCamera>(id))];

            foreach (uint entityId in knownEntities.ToList()) // Remove entities that no longer exist
            {
                if (current.Contains(entityId)) continue;
                if (entityControls.Remove(entityId, out EntityItemControl? control))
                    entityPanel.Children.Remove(control);
            }

            foreach (uint entityId in current) // Add new entities
            {
                if (entityControls.ContainsKey(entityId)) continue;

                EntityItemControl control = new(entityId, world);
                entityControls[entityId] = control;
                entityPanel.Children.Add(control);
            }

            foreach (EntityItemControl control in entityControls.Values) control.UpdateDisplay();

            knownEntities.Clear();
            knownEntities.UnionWith(current);
            ApplyFilter(filter);
        }

        /// <summary>Applies the header search box to this world's entity rows.</summary>
        public void ApplyFilter(string filter)
        {
            foreach (EntityItemControl control in entityControls.Values)
                control.IsVisible = control.IsVisibleWithFilter(filter);
        }

        /// <summary>Finds the row for an entity in this world.</summary>
        public bool TryGetEntity(uint entityId, out EntityItemControl? control) =>
            entityControls.TryGetValue(entityId, out control);
    }

    /// <summary>
    /// Creates a new instance of the world window.
    /// </summary>
    public WorldWindow()
    {
        InitializeComponent();
        worldControls = [];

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

        worldsPanel = new StackPanel
        {
            Classes = { "world-list" },
        };
        Border separator = new Border
        {
            Classes = { "world-separator" },
        };
        scrollViewer = new ScrollViewer
        {
            Content = worldsPanel,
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
        EnabledToggle.Changed += OnEntityEnabledChanged;
        Unloaded += (s, e) =>
        {
            Selection.OnSelectionChanged -= OnSelectionChanged;
            EnabledToggle.Changed -= OnEntityEnabledChanged;
        };

        worldWinUpdater = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(20),
        };
        worldWinUpdater.Tick += WorldWinUpdater_Tick;
        worldWinUpdater.Start();
    }

    private void OnSelectionChanged(object? selection) => UpdateEntityHighlight();

    /// <summary>
    /// Keeps a row's eye in step when the state is changed from another window (the
    /// properties header checkbox, or the component's own field row).
    /// </summary>
    /// <param name="entityId">Entity whose enabled state changed.</param>
    private void OnEntityEnabledChanged(uint entityId)
    {
        foreach (WorldItemControl worldControl in worldControls.Values)
        {
            if (worldControl.TryGetEntity(entityId, out EntityItemControl? control) && control != null)
                control.UpdateDisplay();
        }
    }

    private void UpdateEntityHighlight()
    {
        uint selectedId = Selection.SelectedType == SelectionType.Entity
            ? Selection.Entity
            : uint.MaxValue;

        foreach (WorldItemControl worldControl in worldControls.Values)
        {
            foreach (EntityItemControl control in worldControl.Entities)
                control.SetSelected(control.EntityId == selectedId);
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
        foreach (WorldItemControl worldControl in worldControls.Values)
            worldControl.ApplyFilter(searchFilter);

        UpdateEntityCount();
    }

    /// <summary>
    /// Called when the world window updates.
    /// </summary>
    private void WorldWinUpdater_Tick(object? sender, EventArgs e)
    {
        RefreshWorlds();
        if (++saveStateTicks < SaveStateTickInterval) return;

        saveStateTicks = 0;
        RefreshSaveStates();
    }

    /// <summary>
    /// Rebuilds the window in place: world rows, their entity rows, the selection highlight
    /// and the save-state dots. The window's timer drives it every tick; the headless CLI
    /// checks call it directly because they run without a dispatcher loop.
    /// </summary>
    internal void RefreshEntityList()
    {
        RefreshWorlds();
        RefreshSaveStates();
    }

    private void RefreshWorlds()
    {
        SyncWorlds();

        foreach (WorldItemControl worldControl in worldControls.Values)
            worldControl.RefreshEntities(searchFilter);

        UpdateEntityCount();
        UpdateEntityHighlight();
    }

    /// <summary>
    /// Keeps the window's world sections in step with the worlds that are loaded. Only live
    /// worlds are listed: the editor has one current world today, and stacked worlds will
    /// join it here when WorldManager gains them.
    /// </summary>
    private void SyncWorlds()
    {
        List<World> live = [];
        if (WorldManager.CurrentWorld != null) live.Add(WorldManager.CurrentWorld);

        foreach (World world in worldControls.Keys.ToList())
        {
            if (live.Contains(world)) continue;
            worldsPanel.Children.Remove(worldControls[world]);
            worldControls.Remove(world);
        }

        foreach (World world in live)
        {
            if (worldControls.ContainsKey(world)) continue;

            WorldItemControl control = new(world);
            worldControls[world] = control;
            worldsPanel.Children.Add(control);
        }
    }

    private void RefreshSaveStates()
    {
        foreach (WorldItemControl worldControl in worldControls.Values)
            worldControl.UpdateSaveState(WorldStore.HasUnsavedChanges(worldControl.World));
    }

    private void UpdateEntityCount()
    {
        int total = 0;
        int visible = 0;
        foreach (WorldItemControl worldControl in worldControls.Values)
        {
            total += worldControl.TotalEntities;
            visible += worldControl.VisibleEntities;
        }

        entitiesHeader.Text = $"{visible} / {total}";
    }
}
