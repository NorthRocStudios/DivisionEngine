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
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using DivisionEngine.Components;
using DivisionEngine.Editor.Editing;
using DivisionEngine.Editor.Undo;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Assets;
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
    private bool subscribedToEvents;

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
        public World World => world;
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
                // Entity IDs are world-local, so the row selects the entity in its own world;
                // the properties panel and undo stack follow that world.
                if (!isRenaming) Selection.SelectEntity(entityId, world);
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
                // The row's world, not the active one: a duplicate must land beside its
                // source even while another world is active.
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

            // Update the entity name in the row's own world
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
        /// selection alone: the click is a state shortcut, not a selection. The toggle is
        /// applied in the row's world, because entity IDs are world-local.
        /// </summary>
        private void ToggleEnabled()
        {
            if (!EnabledToggle.CanToggle(world, entityId)) return;

            EnabledToggle.Set(world, entityId, !EnabledToggle.IsEnabled(world, entityId));

            // The change is broadcast to every window; refresh this row immediately so the eye
            // flips under the pointer instead of on the next tick.
            UpdateDisplay();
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
    /// One world in the window's list: a header row with the world's name, active state and
    /// save state, its enable/close shortcuts, and the world's entities underneath it.
    /// </summary>
    private class WorldItemControl : Border
    {
        private readonly World world;
        private readonly Border accentBar;
        private readonly Border header;
        private readonly TextBlock nameText;
        private readonly Button expandButton;
        private readonly MaterialIcon chevronIcon;
        private readonly MaterialIcon dirtyIcon;
        private readonly Button enabledButton;
        private readonly MaterialIcon enabledIcon;
        private readonly Button closeButton;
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

            // The world-level eye is the world counterpart of the per-entity eye on the rows
            // below: it keeps the world loaded and editable but takes it out of rendering and
            // simulation, or puts it back.
            enabledIcon = new MaterialIcon
            {
                Kind = MaterialIconKind.EyeOutline,
                Classes = { "world-section-eye-icon" },
            };
            enabledButton = new Button
            {
                Content = enabledIcon,
                Classes = { "world-section-eye" },
            };
            AutomationProperties.SetName(enabledButton, "Toggle world enabled state");
            // Like the row eye, this is a state shortcut, not a way to activate the world.
            enabledButton.PointerPressed += (s, e) => e.Handled = true;
            enabledButton.Click += (s, e) => ToggleWorldEnabled();

            MaterialIcon closeIcon = new()
            {
                Kind = MaterialIconKind.Close,
                Classes = { "world-section-close-icon" },
            };
            closeButton = new Button
            {
                Content = closeIcon,
                Classes = { "world-section-close" },
                // The last loaded world cannot be closed; the button only exists while another
                // world is there to keep the editor populated.
                IsVisible = false,
            };
            AutomationProperties.SetName(closeButton, "Close world");
            ToolTip.SetTip(closeButton, "Close this world");
            closeButton.PointerPressed += (s, e) => e.Handled = true;
            closeButton.Click += (s, e) => RequestClose();

            Grid headerContent = new()
            {
                Classes = { "world-section-header-content" },
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Auto), // expand chevron
                    new ColumnDefinition(GridLength.Auto), // world icon
                    new ColumnDefinition(GridLength.Star), // world name
                    new ColumnDefinition(GridLength.Auto), // unsaved dot
                    new ColumnDefinition(GridLength.Auto), // enable eye
                    new ColumnDefinition(GridLength.Auto), // close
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
            Grid.SetColumn(enabledButton, 4);
            Grid.SetColumn(closeButton, 5);
            headerContent.Children.Add(expandButton);
            headerContent.Children.Add(worldIcon);
            headerContent.Children.Add(nameText);
            headerContent.Children.Add(dirtyIcon);
            headerContent.Children.Add(enabledButton);
            headerContent.Children.Add(closeButton);

            header = new Border
            {
                Classes = { "world-section-header" },
                Child = headerContent,
            };
            // Clicking the header anywhere outside the chevron and the two shortcuts makes this
            // world active. Those controls mark their own presses handled, so this does not fire.
            header.PointerPressed += (s, e) =>
            {
                if (e.Handled) return;
                e.Handled = true;
                Activate();
            };

            // The accent bar marks the active world. It sits outside the header border so it
            // runs the full height of the world row instead of inside the header's padding.
            accentBar = new Border
            {
                Classes = { "world-section-accent" },
                IsVisible = false,
            };
            Grid headerRow = new()
            {
                Classes = { "world-section-header-row" },
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Star),
                },
            };
            Grid.SetColumn(accentBar, 0);
            Grid.SetColumn(header, 1);
            headerRow.Children.Add(accentBar);
            headerRow.Children.Add(header);

            entityPanel = new StackPanel
            {
                Classes = { "world-section-entities" },
            };

            StackPanel section = new();
            section.Children.Add(headerRow);
            section.Children.Add(entityPanel);
            Child = section;

            UpdateSaveState(WorldStore.HasUnsavedChanges(world));
            UpdateWorldState(isActive: false, canClose: false);
            SetExpanded(true);

            // Dropping a DSDF asset on a world section instances it in that world, even
            // when a different world is currently active.
            DragDrop.SetAllowDrop(this, true);
            DragDrop.AddDragEnterHandler(this, OnDsdfDragEnter);
            DragDrop.AddDragOverHandler(this, OnDsdfDragOver);
            DragDrop.AddDragLeaveHandler(this, (_, _) => SetDropTargetState(false));
            DragDrop.AddDropHandler(this, OnDsdfDrop);
        }

        /// <summary>Highlights the world header while a DSDF asset is dragged over it.</summary>
        private void SetDropTargetState(bool active)
        {
            if (active)
            {
                if (!header.Classes.Contains("drop-target")) header.Classes.Add("drop-target");
            }
            else
            {
                header.Classes.Remove("drop-target");
            }
        }

        private void OnDsdfDragEnter(object? sender, DragEventArgs e) => OnDsdfDragOver(sender, e);

        private void OnDsdfDragOver(object? sender, DragEventArgs e)
        {
            if (!TryGetDsdfAsset(e.DataTransfer, out _))
            {
                SetDropTargetState(false);
                e.DragEffects = DragDropEffects.None;
                return;
            }

            SetDropTargetState(true);
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
        }

        private async void OnDsdfDrop(object? sender, DragEventArgs e)
        {
            SetDropTargetState(false);
            if (!TryGetDsdfAsset(e.DataTransfer, out AssetMetadata? asset) || asset == null)
            {
                e.DragEffects = DragDropEffects.None;
                return;
            }

            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
            await DSDFInstancing.InstantiateAsync(asset.ID, world);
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
        /// Mirrors the world's active, enabled and closable state in the header: the accent
        /// bar and the brighter surface mark the active world, the eye and the dimming mark an
        /// enabled or disabled one, and the close button only exists while another world is
        /// loaded to fall back to.
        /// </summary>
        /// <param name="isActive">Whether this is the world the editor is editing.</param>
        /// <param name="canClose">Whether another loaded world exists.</param>
        public void UpdateWorldState(bool isActive, bool canClose)
        {
            SetClass(header, "active", isActive);
            accentBar.IsVisible = isActive;

            // A disabled world stays listed and editable; it only dims.
            bool isEnabled = world.Enabled;
            SetClass(this, "disabled", !isEnabled);

            enabledIcon.Kind = isEnabled ? MaterialIconKind.EyeOutline : MaterialIconKind.EyeOffOutline;
            SetClass(enabledIcon, "on", isEnabled);
            ToolTip.SetTip(enabledButton, isEnabled ? "Disable this world" : "Enable this world");

            closeButton.IsVisible = canClose;
        }

        /// <summary>
        /// Makes this the active world. Activation runs through the editor helper so the
        /// project remembers which world is open.
        /// </summary>
        private void Activate()
        {
            if (ReferenceEquals(WorldManager.CurrentWorld, world)) return;
            EditorWorlds.ActivateWorld(world);
        }

        /// <summary>
        /// Flips the world's enabled state through the editor helper, which also persists the
        /// project. The world stays loaded and editable either way.
        /// </summary>
        private void ToggleWorldEnabled() => EditorWorlds.SetWorldEnabled(world, !world.Enabled);

        /// <summary>
        /// Saves and closes this world, logging the reason when it cannot be closed (for
        /// example while it is the last loaded world).
        /// </summary>
        private void RequestClose()
        {
            if (EditorWorlds.CloseWorld(world, out string? error)) return;
            Debug.Warning(error ?? $"The world '{world.Name}' could not be closed.");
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

        // Dropping outside a world section falls back to the active world. Sections
        // handle their own drops first so they can target a different loaded world.
        DragDrop.SetAllowDrop(mainGrid, true);
        DragDrop.AddDragEnterHandler(mainGrid, OnWindowDsdfDragOver);
        DragDrop.AddDragOverHandler(mainGrid, OnWindowDsdfDragOver);
        DragDrop.AddDropHandler(mainGrid, OnWindowDsdfDrop);

        worldWinUpdater = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(20),
        };
        worldWinUpdater.Tick += WorldWinUpdater_Tick;
        worldWinUpdater.Start();

        SubscribeToEvents();
        Loaded += (s, e) =>
        {
            // A docked window is unloaded while its tab is hidden, so re-subscribe and catch
            // up when it comes back instead of only doing that once in the constructor.
            SubscribeToEvents();
            worldWinUpdater.Start();
            RefreshEntityList();
        };
        Unloaded += (s, e) =>
        {
            UnsubscribeFromEvents();
            worldWinUpdater.Stop();
        };

    }

    private static bool TryGetDsdfAsset(IDataTransfer? dataTransfer, out AssetMetadata? asset)
    {
        asset = null;
        if (!AssetDragDrop.TryGetCompatibleAsset(dataTransfer, AssetType.DSDF, out AssetMetadata? found) ||
            found == null)
            return false;
        asset = found;
        return true;
    }

    private void OnWindowDsdfDragOver(object? sender, DragEventArgs e)
    {
        if (!TryGetDsdfAsset(e.DataTransfer, out _))
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }
        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private async void OnWindowDsdfDrop(object? sender, DragEventArgs e)
    {
        if (!TryGetDsdfAsset(e.DataTransfer, out AssetMetadata? asset) || asset == null)
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
        await DSDFInstancing.InstantiateAsync(asset.ID, WorldManager.CurrentWorld);
    }

    /// <summary>
    /// Starts listening for the editor state the window mirrors: the selection, entity enabled
    /// changes and the loaded-world set. Safe to call more than once.
    /// </summary>
    private void SubscribeToEvents()
    {
        if (subscribedToEvents) return;
        subscribedToEvents = true;

        Selection.OnSelectionChanged += OnSelectionChanged;
        EnabledToggle.Changed += OnEntityEnabledChanged;
        WorldManager.WorldsChanged += OnWorldsChanged;
    }

    /// <summary>Stops listening again when the window leaves the visual tree.</summary>
    private void UnsubscribeFromEvents()
    {
        if (!subscribedToEvents) return;
        subscribedToEvents = false;

        Selection.OnSelectionChanged -= OnSelectionChanged;
        EnabledToggle.Changed -= OnEntityEnabledChanged;
        WorldManager.WorldsChanged -= OnWorldsChanged;
    }

    private void OnSelectionChanged(object? selection) => UpdateEntityHighlight();

    /// <summary>
    /// Refreshes straight away when a world is added, closed, activated or enabled, since
    /// those changes are what this window presents. Script compiles can raise the event from a
    /// worker thread, so it is marshalled onto the UI thread when needed.
    /// </summary>
    private void OnWorldsChanged()
    {
        if (!subscribedToEvents) return;

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (subscribedToEvents) RefreshEntityList();
            }, DispatcherPriority.Background);
            return;
        }

        RefreshEntityList();
    }

    /// <summary>
    /// Keeps a row's eye in step when the state is changed from another window (the
    /// properties header checkbox, or the component's own field row).
    /// </summary>
    /// <param name="world">World that owns the entity; null for legacy callers.</param>
    /// <param name="entityId">Entity whose enabled state changed.</param>
    private void OnEntityEnabledChanged(World? world, uint entityId)
    {
        // Entity IDs are world-local, so only the row in the reported world may be refreshed.
        World? target = world ?? WorldManager.CurrentWorld;
        if (target == null) return;

        if (worldControls.TryGetValue(target, out WorldItemControl? worldControl) &&
            worldControl.TryGetEntity(entityId, out EntityItemControl? control) && control != null)
        {
            control.UpdateDisplay();
        }
    }

    private void UpdateEntityHighlight()
    {
        bool hasEntity = Selection.SelectedType == SelectionType.Entity;
        uint selectedId = hasEntity ? Selection.Entity : uint.MaxValue;
        World? selectedWorld = hasEntity ? Selection.EntityWorld : null;

        foreach (WorldItemControl worldControl in worldControls.Values)
        {
            // The same entity ID can exist in several loaded worlds, so the row only lights up
            // when the selection names both the ID and the world it belongs to.
            bool worldMatches = ReferenceEquals(selectedWorld, worldControl.World);
            foreach (EntityItemControl control in worldControl.Entities)
                control.SetSelected(worldMatches && control.EntityId == selectedId);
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

        // One catalog feeds this menu and the main window's Add menu, so the two
        // surfaces always offer the same categories with the same icons.
        foreach (EntityCreationCategory category in EntityCreationCatalog.Categories)
        {
            if (category.StartsSection) backgroundContextMenu.Items.Add(new Separator());
            backgroundContextMenu.Items.Add(EntityCreationCatalog.CreateCategoryMenu(category));
        }

        scrollViewer.ContextMenu = backgroundContextMenu;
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

        bool canClose = WorldManager.LoadedWorlds.Count > 1;
        World? activeWorld = WorldManager.CurrentWorld;

        foreach (WorldItemControl worldControl in worldControls.Values)
        {
            worldControl.RefreshEntities(searchFilter);
            worldControl.UpdateWorldState(
                isActive: ReferenceEquals(worldControl.World, activeWorld),
                canClose: canClose);
        }

        UpdateEntityCount();
        UpdateEntityHighlight();
    }

    /// <summary>
    /// Keeps the window's world sections in step with the worlds that are loaded: one section
    /// per <see cref="WorldManager.LoadedWorlds"/> entry, in load order. The single current
    /// world is only used when no world was loaded through the manager, which is how the
    /// headless CLI paths (and legacy tooling) make a world current.
    /// </summary>
    private void SyncWorlds()
    {
        List<World> live = [];
        if (WorldManager.LoadedWorlds.Count > 0)
        {
            live.AddRange(WorldManager.LoadedWorlds);
        }
        else if (WorldManager.CurrentWorld != null)
        {
            live.Add(WorldManager.CurrentWorld);
        }

        bool changed = false;

        foreach (World world in worldControls.Keys.ToList())
        {
            if (live.Contains(world)) continue;
            worldsPanel.Children.Remove(worldControls[world]);
            worldControls.Remove(world);
            changed = true;
        }

        List<WorldItemControl> ordered = new(live.Count);
        foreach (World world in live)
        {
            if (!worldControls.TryGetValue(world, out WorldItemControl? control))
            {
                control = new WorldItemControl(world);
                worldControls[world] = control;
                changed = true;
            }
            ordered.Add(control);
        }

        bool orderMatches = !changed && worldsPanel.Children.Count == ordered.Count;
        if (orderMatches)
        {
            for (int i = 0; i < ordered.Count; i++)
            {
                if (ReferenceEquals(worldsPanel.Children[i], ordered[i])) continue;
                orderMatches = false;
                break;
            }
        }

        if (orderMatches) return;

        // Only touch the visual tree when the set or order actually changed: clearing and
        // re-adding the sections every tick would detach and rebuild their visuals.
        worldsPanel.Children.Clear();
        foreach (WorldItemControl control in ordered) worldsPanel.Children.Add(control);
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

    /// <summary>Adds or removes a style class. Avalonia has no boolean class setter.</summary>
    private static void SetClass(StyledElement element, string name, bool present)
    {
        if (present)
        {
            if (!element.Classes.Contains(name)) element.Classes.Add(name);
        }
        else element.Classes.Remove(name);
    }
}
