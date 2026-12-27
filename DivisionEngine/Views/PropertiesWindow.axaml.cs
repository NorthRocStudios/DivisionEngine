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
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using DivisionEngine.Components;
using DivisionEngine.Components.FieldAttributes;
using DivisionEngine.Components.Lights;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Dsdf;
using DivisionEngine.Editor.Controls;
using DivisionEngine.Editor.Editing;
using DivisionEngine.Editor.Systems;
using DivisionEngine.Editor.Undo;
using DivisionEngine.Editor.ViewModels;
using DivisionEngine.Rendering;
using DivisionEngine.Rendering.Atmosphere;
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

    // Inspector rows size labels to their content and let the editor take the rest. A
    // wrapping label is capped so the editor keeps at least this much room; the gutter
    // stays reserved whether or not a field has a tooltip, so every editor ends at the
    // same right edge.
    private const double MinFieldEditorWidth = 112;
    private const double MinFieldLabelWidth = 48;
    private const double FieldLabelGap = 4;
    private const double FieldTooltipGutter = 16;

    /// <summary>
    /// A field row whose wrapping label is capped against the width actually offered to the
    /// row. Grid measures Auto columns with infinite width, so without this the label would
    /// wrap only on a second layout pass, or squeeze the editor below its usable minimum.
    /// </summary>
    private sealed class FieldRowGrid : Grid
    {
        public TextBlock? Label { get; set; }

        protected override Size MeasureOverride(Size availableSize)
        {
            if (Label != null)
            {
                double maxWidth = double.IsFinite(availableSize.Width) && availableSize.Width > 0
                    ? System.Math.Max(MinFieldLabelWidth,
                        availableSize.Width - FieldTooltipGutter - FieldLabelGap - MinFieldEditorWidth)
                    : 160;
                if (Label.MaxWidth != maxWidth) Label.MaxWidth = maxWidth;
            }
            return base.MeasureOverride(availableSize);
        }
    }

    // Previews attached to the current panel. Tracked so they are disposed when the panel
    // is rebuilt or the window goes away instead of waiting for finalization.
    private readonly List<Bitmap> previewBitmaps = [];

    private readonly StackPanel propertiesPanel;
    private readonly ScrollViewer scrollViewer;
    private readonly TabControl worldTabs;
    private readonly StackPanel statsPanel, environmentPanel, renderingPanel;
    private readonly DockPanel header;
    private readonly TextBlock headerText;
    private readonly CheckBox enabledToggle;
    private readonly Button addComponentButton;
    private readonly Button lockButton;
    private readonly MaterialIcon lockIcon;

    private PropertiesWindowViewModel? viewModel;
    private bool eventsSubscribed;

    // Guards the header checkbox while its value is being pushed from the world, so mirroring
    // the value cannot loop back into EnabledToggle.Set.
    private bool suppressEnabledToggle;

    private object? currentSelection;

    // World that owns the entity currently displayed (and edited) by this window. Entity
    // IDs are world-local, so every entity-specific read/write goes through this cached
    // world instead of the active world; it is refreshed on each entity rebuild.
    private World? displayedEntityWorld;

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

    public PropertiesWindow()
    {
        InitializeComponent();
        currentSelection = null;

        propertiesPanel = new StackPanel { Margin = new Thickness(5) };
        scrollViewer = new ScrollViewer
        {
            Content = propertiesPanel,
            Classes = { "props-scroll" },
            VerticalAlignment = VerticalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top,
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

        // Header: the selected object's name on the left, the Unity-style inspector lock
        // on the right. A locked window ignores selection changes until it is unlocked.
        // Entities that own an Enabled component also get a checkbox left of the name, the
        // same shortcut the world window's eye gives.
        Border separator = new() { Classes = { "props-separator" } };
        header = new DockPanel { Classes = { "props-header" }, LastChildFill = false };
        enabledToggle = new CheckBox
        {
            Classes = { "props-header-toggle" },
            IsVisible = false,
        };
        AutomationProperties.SetName(enabledToggle, "Enabled");
        ToolTip.SetTip(enabledToggle, "Turn this object on or off");
        enabledToggle.IsCheckedChanged += OnEnabledToggleChanged;
        headerText = new TextBlock { Text = "No Selection", Classes = { "props-header-title" } };
        lockIcon = new MaterialIcon
        {
            Kind = MaterialIconKind.LockOpen,
            Width = 12,
            Height = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = EditorColor.FromRGB(190, 190, 190),
        };
        lockButton = new Button
        {
            Content = lockIcon,
            Classes = { "editor-tool-button", "icon" },
            Margin = new Thickness(0, 0, 5, 0),
            IsVisible = false,
        };
        AutomationProperties.SetName(lockButton, "Lock properties inspector");
        ToolTip.SetTip(lockButton, "Lock this Properties window to the current selection");
        lockButton.Click += (_, _) => ToggleLock();
        DockPanel.SetDock(enabledToggle, Dock.Left);
        DockPanel.SetDock(headerText, Dock.Left);
        DockPanel.SetDock(lockButton, Dock.Right);
        header.Children.Add(enabledToggle);
        header.Children.Add(headerText);
        header.Children.Add(lockButton);

        // Footer (add component button)
        Border separator2 = new() { Classes = { "props-separator" } };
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
            Classes = { "props-add-component" },
            IsVisible = false,
        };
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

        DataContextChanged += (_, _) => AttachViewModel(DataContext as PropertiesWindowViewModel);

        Loaded += (_, _) =>
        {
            AttachViewModel(DataContext as PropertiesWindowViewModel);
            if (!currentWindows.Contains(this)) currentWindows.Add(this);
            SubscribeEvents();

            // The window may have been detached (tab drag or layout change) and had its
            // image previews released while it was gone. Rebuild the panel so the current
            // selection (or the locked target) is shown again.
            InitializeForCurrentState();
        };

        Unloaded += (_, _) =>
        {
            renderInfoRefreshTimer?.Stop();
            // Release the preview images (and any decoded texture inside them) now that the
            // window is off the visual tree; Loaded rebuilds them if it is reattached.
            ReleasePreviewBitmaps();
            UnsubscribeEvents();
            currentWindows.Remove(this);
        };
    }

    /// <summary>True when this instance is pinned to a target instead of the live selection.</summary>
    private bool IsLocked => viewModel?.IsLocked == true;

    /// <summary>
    /// Binds the window to its view model. The content presenter assigns the DataContext
    /// after construction, so this can run before or after the window is loaded.
    /// </summary>
    private void AttachViewModel(PropertiesWindowViewModel? model)
    {
        if (ReferenceEquals(viewModel, model)) return;
        viewModel = model;
        UpdateLockChrome();

        // DataContext is normally assigned before Loaded, but a direct host may set it
        // afterwards. Restore the lock as soon as both pieces are available.
        if (IsLoaded) InitializeForCurrentState();
    }

    private void SubscribeEvents()
    {
        if (eventsSubscribed) return;
        eventsSubscribed = true;

        Selection.OnSelectionChanged += OnSelectedObject;
        EnabledToggle.Changed += OnEntityEnabledChanged;
        CustomPostProcessRegistry.Changed += OnCustomPostProcessRegistryChanged;
        CustomPostProcessRegistry.ShaderErrorChanged += OnCustomPostProcessRegistryChanged;
        ComponentEditorRegistry.Changed += OnComponentEditorRegistryChanged;
        AssetDatabase.AssetMoved += OnAssetPathChanged;
        AssetDatabase.AssetRenamed += OnAssetPathChanged;
        ScriptCompilationPipeline.CompilationCompleted += OnScriptCompilationCompleted;
        WorldManager.WorldsChanged += OnWorldsChanged;
    }

    private void UnsubscribeEvents()
    {
        if (!eventsSubscribed) return;
        eventsSubscribed = false;

        Selection.OnSelectionChanged -= OnSelectedObject;
        EnabledToggle.Changed -= OnEntityEnabledChanged;
        CustomPostProcessRegistry.Changed -= OnCustomPostProcessRegistryChanged;
        CustomPostProcessRegistry.ShaderErrorChanged -= OnCustomPostProcessRegistryChanged;
        ComponentEditorRegistry.Changed -= OnComponentEditorRegistryChanged;
        AssetDatabase.AssetMoved -= OnAssetPathChanged;
        AssetDatabase.AssetRenamed -= OnAssetPathChanged;
        ScriptCompilationPipeline.CompilationCompleted -= OnScriptCompilationCompleted;
        WorldManager.WorldsChanged -= OnWorldsChanged;
    }

    private void OnWorldsChanged()
        => Dispatcher.UIThread.Post(RefreshSelectedWorldAsset);

    private void RefreshSelectedWorldAsset()
    {
        if (currentSelection is string assetId &&
            AssetDatabase.GetAssetMetadataByID(assetId) is { Type: AssetType.World })
        {
            DisplayAssetProperties(assetId);
        }
    }

    /// <summary>
    /// Shows the locked target when the window has a lock, otherwise follows the current
    /// editor selection. Called whenever the tab is reattached, so a hidden window is
    /// up to date when it becomes visible again.
    /// </summary>
    private void InitializeForCurrentState()
    {
        viewModel ??= DataContext as PropertiesWindowViewModel;

        if (IsLocked)
        {
            ShowLockedTarget();
            return;
        }

        ApplySelection(Selection.SelectedObj);
    }

    private void OnCustomPostProcessRegistryChanged()
        => Dispatcher.UIThread.Post(ReloadSelectionForRegistryChange);

    /// <summary>
    /// Rebuilds the asset inspector when the displayed asset is moved or renamed, so
    /// its path row and any type-specific panel reflect the new location immediately.
    /// This follows the window's own target, not the global selection: a locked window
    /// must not jump to an asset the user selected elsewhere.
    /// </summary>
    private void OnAssetPathChanged(string assetId)
    {
        if (!IsLoaded) return;

        if (currentSelection is string displayedAsset && displayedAsset == assetId)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (IsLoaded && currentSelection is string stillDisplayed && stillDisplayed == assetId)
                    DisplayAssetProperties(assetId);
            });
            return;
        }

        // An entity's AssetRef fields show the referenced file name, so rebuild the
        // entity inspector after a referenced asset's path changes. Coalesce the
        // folder-rename case, which fires one event per contained asset.
        if (currentSelection is uint entityId)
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
            if (currentSelection is uint entityId &&
                displayedEntityWorld is { } world && world.EntityExists(entityId))
            {
                DisplayEntityComponents(world, entityId);
            }
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Rebuilds the displayed script's compilation panel after a compile finishes, so
    /// its status banner and diagnostics reflect the pass that just completed.
    /// </summary>
    private void OnScriptCompilationCompleted(ScriptCompileResult result)
    {
        if (!IsLoaded) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!IsLoaded || currentSelection is not string assetId) return;

            AssetMetadata? metadata = AssetDatabase.GetAssetMetadataByID(assetId);
            if (metadata?.Type == AssetType.Script)
                DisplayAssetProperties(assetId);
        });
    }

    private void OnComponentEditorRegistryChanged()
        => Dispatcher.UIThread.Post(ReloadSelectionForRegistryChange);

    /// <summary>
    /// Rebuilds the displayed entity after a script compile so newly registered effect
    /// components, shaders and custom editors show up without reopening the window.
    /// </summary>
    private void ReloadSelectionForRegistryChange()
    {
        if (!IsLoaded) return;
        if (currentSelection is uint entityId &&
            displayedEntityWorld is { } world && world.EntityExists(entityId))
        {
            DisplayEntityComponents(world, entityId);
        }
    }

    /// <summary>
    /// Handles a global selection change. A locked window deliberately ignores it and
    /// keeps showing (and editing) its pinned object instead.
    /// </summary>
    private void OnSelectedObject(object? selection)
    {
        if (!IsLoaded || IsLocked) return;
        ApplySelection(selection);
    }

    /// <summary>Displays whatever the current selection points at, or the World overview.</summary>
    private void ApplySelection(object? selection)
    {
        if (IsLocked) return;

        if (selection == null)
        {
            CreateWorldEditor(WorldManager.CurrentWorld);
            return;
        }

        if (Selection.SelectedType == SelectionType.Entity && selection is uint entityId)
        {
            // The selection carries its own world; only a legacy selection without one falls
            // back to the active world.
            if (ResolveSelectedEntityWorld() is { } world) DisplayEntityComponents(world, entityId);
            else CreateWorldEditor(WorldManager.CurrentWorld);
        }
        else if (Selection.SelectedType == SelectionType.Asset && selection is string assetId)
            DisplayAssetProperties(assetId);
        else if (selection is AssetMetadata assetMeta)
            DisplayAssetProperties(assetMeta.ID);
        else
            CreateWorldEditor(WorldManager.CurrentWorld);
    }

    /// <summary>
    /// World that owns the current entity selection. The selected entity can live in a
    /// loaded world that is not active, and entity IDs collide across worlds, so the
    /// active world is only a fallback for selections made before worlds were tracked.
    /// </summary>
    private static World? ResolveSelectedEntityWorld()
        => Selection.SelectedType == SelectionType.Entity
            ? Selection.EntityWorld ?? WorldManager.CurrentWorld
            : null;

    /// <summary>World that owns an arbitrary entity, preferring the current selection's world.</summary>
    private static World? ResolveEntityWorld(uint entityId)
        => Selection.SelectedType == SelectionType.Entity && Selection.Entity == entityId
            ? Selection.EntityWorld ?? WorldManager.CurrentWorld
            : WorldManager.CurrentWorld;

    #region inspectorLock

    /// <summary>
    /// Toggles the inspector lock. Locking captures the object currently displayed; the
    /// window then keeps editing that object while the global selection moves on.
    /// </summary>
    private void ToggleLock()
    {
        if (viewModel == null) return;

        if (viewModel.IsLocked)
        {
            viewModel.Unlock();
            UpdateLockChrome();
            ApplySelection(Selection.SelectedObj);
            return;
        }

        switch (currentSelection)
        {
            case uint entityId when entityId != uint.MaxValue:
            {
                // Pin the world that owns the displayed entity, not the active world: the
                // lock has to keep resolving after another world is activated.
                World? world = displayedEntityWorld ?? ResolveEntityWorld(entityId);
                if (world == null || !world.EntityExists(entityId)) return;

                string name = world.TryGetEntityName(entityId);
                viewModel.LockEntity(entityId, string.IsNullOrWhiteSpace(name)
                    ? $"Entity_{entityId}"
                    : name, world);
                break;
            }
            case string assetId when !string.IsNullOrWhiteSpace(assetId):
            {
                AssetMetadata? metadata = AssetDatabase.GetAssetMetadataByID(assetId);
                viewModel.LockAsset(assetId, metadata == null
                    ? "Missing Asset"
                    : Path.GetFileNameWithoutExtension(metadata.FileName));
                break;
            }
            default:
                // The World overview has no object to pin.
                return;
        }

        UpdateLockChrome();
    }

    /// <summary>Shows the pinned object, or a clear placeholder when it has gone away.</summary>
    private void ShowLockedTarget()
    {
        if (viewModel == null) return;

        switch (viewModel.LockKind)
        {
            case PropertiesLockKind.Entity:
            {
                uint entityId = viewModel.LockedEntityId;
                // A lock restored from a layout predates world-aware locks; adopt the world
                // that resolves the target so later activation changes cannot retarget it.
                World? world = viewModel.LockedEntityWorld ?? WorldManager.CurrentWorld;
                if (world != null && world.EntityExists(entityId))
                {
                    viewModel.SetLockedEntityWorld(world);
                    string name = world.TryGetEntityName(entityId);
                    viewModel.SetLockTargetName(string.IsNullOrWhiteSpace(name)
                        ? $"Entity_{entityId}"
                        : name);
                    DisplayEntityComponents(world, entityId);
                }
                else
                {
                    DisplayMissingLockedTarget(entityId,
                        $"Entity {entityId} no longer exists in its world.");
                }
                break;
            }
            case PropertiesLockKind.Asset:
            {
                string? assetId = viewModel.LockedAssetId;
                if (string.IsNullOrWhiteSpace(assetId))
                {
                    viewModel.Unlock();
                    ApplySelection(Selection.SelectedObj);
                    break;
                }

                AssetMetadata? metadata = AssetDatabase.GetAssetMetadataByID(assetId);
                if (metadata != null)
                {
                    viewModel.SetLockTargetName(Path.GetFileNameWithoutExtension(metadata.FileName));
                    DisplayAssetProperties(assetId);
                }
                else
                {
                    DisplayMissingLockedTarget(null,
                        "The locked asset no longer exists in this project.");
                }
                break;
            }
            default:
                viewModel.Unlock();
                ApplySelection(Selection.SelectedObj);
                break;
        }
    }

    /// <summary>
    /// Renders the placeholder shown when a layout restores a lock whose target has
    /// since been deleted. The window stays locked so the saved layout is not silently
    /// rewritten; the lock button unlocks it.
    /// </summary>
    private void DisplayMissingLockedTarget(uint? missingEntityId, string detail)
    {
        StopRenderInfoRefresh();
        worldTabs.IsVisible = false;
        scrollViewer.IsVisible = true;
        displayedEntityWorld = missingEntityId.HasValue ? viewModel?.LockedEntityWorld : null;

        ReleasePreviewBitmaps();
        propertiesPanel.Children.Clear();
        componentFieldPanels.Clear();

        // Keep a target in currentSelection so the lock button can still unlock, but
        // there is no live object to add components to while the target is missing.
        currentSelection = missingEntityId.HasValue
            ? missingEntityId.Value
            : viewModel?.LockedAssetId;
        SetAddComponentAvailable(false);
        headerText.Text = missingEntityId.HasValue ? "Missing Entity" : "Missing Asset";
        viewModel?.SetLockTargetName(missingEntityId.HasValue ? "Missing Entity" : "Missing Asset");
        UpdateEnabledToggle(null, null);

        StackPanel fields = new() { Margin = new Thickness(8, 4, 4, 8), Spacing = 6 };
        fields.Children.Add(new TextBlock
        {
            Text = detail,
            Classes = { "props-info-text" },
            TextWrapping = TextWrapping.Wrap,
        });
        fields.Children.Add(new TextBlock
        {
            Text = "This Properties window stays locked to its saved target. " +
                   "Click the lock button to follow the current selection again.",
            Classes = { "props-empty-note" },
            TextWrapping = TextWrapping.Wrap,
        });
        propertiesPanel.Children.Add(BuildCard("Locked Target", MaterialIconKind.LockAlert, fields));
        UpdateLockChrome();
    }

    /// <summary>Retargets the lock button's icon, tooltip and enabled state.</summary>
    private void UpdateLockChrome()
    {
        bool hasViewModel = viewModel != null;
        lockButton.IsVisible = hasViewModel;
        if (!hasViewModel) return;

        bool locked = viewModel!.IsLocked;
        lockIcon.Kind = locked ? MaterialIconKind.Lock : MaterialIconKind.LockOpen;
        lockIcon.Foreground = locked
            ? EditorColor.FromRGB(120, 225, 230)
            : EditorColor.FromRGB(200, 200, 200);

        if (locked)
        {
            if (!lockButton.Classes.Contains("locked")) lockButton.Classes.Add("locked");
            lockButton.Background = EditorColor.FromRGB(20, 72, 78);
        }
        else
        {
            lockButton.Classes.Remove("locked");
            // Clear the local value so the shared lock-button styles (including the
            // pointer-over tint) control the unlocked look.
            lockButton.ClearValue(Button.BackgroundProperty);
        }

        AutomationProperties.SetName(lockButton,
            locked ? "Unlock properties inspector" : "Lock properties inspector");
        ToolTip.SetTip(lockButton, locked
            ? "Unlock this Properties window so it follows the selection again"
            : "Lock this Properties window to the current selection");

        lockButton.IsEnabled = locked || currentSelection is uint or string;
    }

    #endregion
    #region enabledToggle

    /// <summary>
    /// Shows the header's Enabled checkbox only while the window displays an entity that owns
    /// an <see cref="Enabled"/> component, and mirrors the live value onto it.
    /// </summary>
    /// <param name="world">World that owns the displayed entity, or null when anything else is shown.</param>
    /// <param name="entityId">Displayed entity, or null when the window shows anything else.</param>
    private void UpdateEnabledToggle(World? world, uint? entityId)
    {
        bool show = entityId.HasValue &&
            EnabledToggle.CanToggle(world, entityId.Value);
        enabledToggle.IsVisible = show;
        if (!show) return;

        // Pushing the value must not look like a user click.
        suppressEnabledToggle = true;
        try
        {
            enabledToggle.IsChecked = EnabledToggle.IsEnabled(world, entityId!.Value);
        }
        finally
        {
            suppressEnabledToggle = false;
        }
    }

    /// <summary>
    /// Shows the Add Component command only while this window displays a live entity.
    /// Asset inspectors, the world overview and missing locked targets have nothing to
    /// add a component to, so the button is hidden rather than left disabled.
    /// </summary>
    private void SetAddComponentAvailable(bool available)
    {
        addComponentButton.IsVisible = available;
        addComponentButton.IsEnabled = available;
    }

    /// <summary>
    /// Applies the header checkbox. The field row inside the Enabled card shows the same value,
    /// so it is rebuilt from the world after the change.
    /// </summary>
    private void OnEnabledToggleChanged(object? sender, RoutedEventArgs e)
    {
        if (suppressEnabledToggle) return;
        if (currentSelection is not uint entityId) return;

        // The displayed entity may live in a non-active world; toggle it there.
        World? world = displayedEntityWorld ?? ResolveEntityWorld(entityId);
        if (world == null || !world.HasComponent<Enabled>(entityId)) return;
        EnabledToggle.Set(world, entityId, enabledToggle.IsChecked == true);
    }

    /// <summary>
    /// Catches up with a state change made elsewhere: another window's shortcut, or a direct
    /// edit of the component's field row. Posted so a card rebuild can never happen inside the
    /// event that is currently being dispatched.
    /// </summary>
    /// <param name="world">World that owns the entity whose enabled state changed.</param>
    /// <param name="entityId">Entity whose enabled state changed.</param>
    private void OnEntityEnabledChanged(World? world, uint entityId)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsLoaded) return;

            World? targetWorld = world ?? displayedEntityWorld;
            if (targetWorld == null) return;

            // Entity IDs are world-local: a same-ID entity in another world is unrelated, so
            // it must neither move this window's header checkbox nor rebuild its cards.
            if (displayedEntityWorld != null && !ReferenceEquals(targetWorld, displayedEntityWorld)) return;

            if (currentSelection is uint current && current == entityId)
                UpdateEnabledToggle(targetWorld, entityId);

            // Only the card that is actually on screen in this window is affected; the call is
            // a no-op everywhere else.
            RefreshComponent(targetWorld, entityId, typeof(Enabled));
        }, DispatcherPriority.Background);
    }

    #endregion

    private static TabItem CreateWorldTab(string title, out StackPanel content)
    {
        content = new StackPanel { Classes = { "props-world-tab" } };
        ScrollViewer scrollViewer = new ScrollViewer
        {
            Content = content,
            Classes = { "props-scroll" },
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

        if (currentSelection is uint curEntityId && displayedEntityWorld is { } entityWorld)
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
                    if (entityWorld.HasComponent(curEntityId, type)) return;
                    if (Activator.CreateInstance(type) is IComponent instance)
                    {
                        UndoManager.Execute(new AddComponentCommand(curEntityId, instance, entityWorld));
                        ReloadEntity(entityWorld, curEntityId);
                    }
                    else Debug.Warning($"Failed to add component of type {type.Name}");
                };
                compListPanel.Children.Add(compTypeButton);
            }
        }

        if (compListPanel.Children.Count == 0)
            compListPanel.Children.Add(new TextBlock { Text = "No components found", Classes = { "props-empty-note" }, 
                Margin = new Thickness(0, 20, 0, 20) });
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

    /// <summary>
    /// Every component type the Add Component menu can offer. Resolution lives in
    /// <see cref="ScriptAssemblyScope"/> so stale script assemblies from a previous
    /// compile cannot supply a deleted type or shadow a recompiled one.
    /// </summary>
    private static List<Type> GetComponentTypes() => ScriptAssemblyScope.GetComponentTypes();

    #endregion
    #region routing

    /// <summary>
    /// Load properties for an entity in every unlocked Properties window. Locked windows
    /// are deliberately skipped: a pinned inspector keeps its own object while the
    /// editor selection moves on.
    /// </summary>
    /// <param name="entityId">Entity ID to pull component data from</param>
    public static void LoadEntityComponents(uint entityId)
        => LoadEntityComponents(ResolveEntityWorld(entityId), entityId, null);

    /// <summary>
    /// Load properties for an entity in a specific world in every unlocked Properties
    /// window. Entity IDs are world-local, so the world is part of the target.
    /// </summary>
    /// <param name="world">World that owns the entity; null falls back to the active world.</param>
    /// <param name="entityId">Entity ID to pull component data from</param>
    public static void LoadEntityComponents(World? world, uint entityId)
        => LoadEntityComponents(world ?? WorldManager.CurrentWorld, entityId, null);

    /// <summary>
    /// Broadcasts an entity selection to unlocked windows, optionally skipping the
    /// window that initiated the refresh (it rebuilds itself directly).
    /// </summary>
    private static void LoadEntityComponents(World? world, uint entityId, PropertiesWindow? except)
    {
        ValidatePropertiesWindows();
        foreach (PropertiesWindow? window in currentWindows.ToArray())
        {
            if (window == null || ReferenceEquals(window, except) || window.IsLocked) continue;

            PropertiesWindow target = window;
            Dispatcher.UIThread.Post(() =>
            {
                if (target.IsLoaded && !target.IsLocked)
                    target.DisplayEntityComponents(world, entityId);
            });
        }
    }

    /// <summary>
    /// Load properties for a world. Unlocked windows show the World overview; locked
    /// windows revalidate their pinned target so a target removed with the old world
    /// turns into the missing-target placeholder instead of stale cards.
    /// </summary>
    /// <param name="world">World to pull data from</param>
    public static void LoadWorldData(World? world)
    {
        ValidatePropertiesWindows();
        foreach (PropertiesWindow? window in currentWindows.ToArray())
        {
            if (window == null) continue;

            PropertiesWindow target = window;
            Dispatcher.UIThread.Post(() =>
            {
                if (!target.IsLoaded) return;
                if (target.IsLocked) target.ShowLockedTarget();
                else target.CreateWorldEditor(world);
            });
        }
    }

    private static void ValidatePropertiesWindows()
    {
        foreach (PropertiesWindow? window in currentWindows.ToArray())
            if (window == null || !window.IsLoaded) currentWindows.Remove(window);
    }

    /// <summary>
    /// Rebuilds this window's panel for an entity regardless of its lock, then refreshes
    /// the other unlocked Properties windows that show the same entity.
    /// </summary>
    internal void ReloadEntity(World? world, uint entityId)
    {
        if (!IsLoaded) return;
        World? targetWorld = world ?? displayedEntityWorld ?? ResolveEntityWorld(entityId);
        DisplayEntityComponents(targetWorld, entityId);
        LoadEntityComponents(targetWorld, entityId, this);
    }

    /// <summary>Compatibility overload using the world this window already displays.</summary>
    internal void ReloadEntity(uint entityId) => ReloadEntity(displayedEntityWorld, entityId);

    private bool DisplayEntityComponents(World? world, uint entityId)
    {
        if (world == null || !world.EntityExists(entityId))
        {
            Debug.Warning("Could not load entity, world is null or entity does not exist");
            return false;
        }

        // A locked window only ever shows its pinned entity; an unrelated refresh must
        // not retarget it. The world check keeps a same-ID entity in another world out.
        if (IsLocked)
        {
            if (viewModel?.LockKind != PropertiesLockKind.Entity || viewModel.LockedEntityId != entityId)
                return false;
            if (viewModel.LockedEntityWorld is { } lockedWorld && !ReferenceEquals(lockedWorld, world))
                return false;

            // A lock restored from a layout may not know its world yet; adopt the resolved one.
            if (viewModel.LockedEntityWorld == null) viewModel.SetLockedEntityWorld(world);
        }

        StopRenderInfoRefresh();
        worldTabs.IsVisible = false;
        scrollViewer.IsVisible = true;
        SetAddComponentAvailable(true);

        displayedEntityWorld = world;
        if (!IsLocked) PropertiesRefreshSystem.OnEntitySelected(world, entityId);
        // Drop the previous panel's preview images (native Skia memory) before the cards
        // that reference them are discarded.
        ReleasePreviewBitmaps();
        propertiesPanel.Children.Clear();
        componentFieldPanels.Clear();

        string entityName = world.TryGetEntityName(entityId);
        string displayName = string.IsNullOrEmpty(entityName) ? $"Entity_{entityId}" : entityName;
        headerText.Text = displayName;
        currentSelection = entityId;
        if (IsLocked) viewModel?.SetLockTargetName(displayName);
        UpdateEnabledToggle(world, entityId);

        // Custom post-process components are drawn inside the PostProcessing card as
        // one ordered effect list, so suppress their standalone cards. If the entity
        // has no PostProcessing component (or its custom editor failed to load), they
        // stay visible as ordinary components and the renderer still ignores them.
        bool mergeCustomPostEffects =
            world.HasComponent<PostProcessing>(entityId) &&
            ComponentEditorRegistry.TryGet(typeof(PostProcessing), out _);

        foreach (IComponent component in world.GetAllComponents(entityId))
        {
            Type componentType = component.GetType();
            if (mergeCustomPostEffects && CustomPostProcessRegistry.IsCustomPostProcessComponent(componentType))
                continue;

            CreateComponentEditor(propertiesPanel, world, componentType, component, entityId);
        }
        UpdateLockChrome();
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
        if (IsLocked &&
            (viewModel?.LockKind != PropertiesLockKind.Asset || viewModel.LockedAssetId != assetId))
        {
            return;
        }

        StopRenderInfoRefresh();
        worldTabs.IsVisible = false;
        scrollViewer.IsVisible = true;
        SetAddComponentAvailable(false);

        ReleasePreviewBitmaps();
        propertiesPanel.Children.Clear();
        componentFieldPanels.Clear();
        currentSelection = assetId;
        displayedEntityWorld = null;

        AssetMetadata? metadata = AssetDatabase.GetAssetMetadataByID(assetId);
        if (metadata == null)
        {
            if (IsLocked)
            {
                DisplayMissingLockedTarget(null, "The locked asset no longer exists in this project.");
                return;
            }

            headerText.Text = "Unknown Asset";
            UpdateLockChrome();
            return;
        }

        Asset? loadedAsset = ProjectManager.AssetManager?.Get(metadata.ID);
        World? loadedWorld = metadata.Type == AssetType.World
            ? WorldManager.FindLoadedWorld(metadata.ID, metadata.RelativePath)
            : null;
        bool isLoaded = metadata.Type == AssetType.World
            ? loadedWorld != null
            : loadedAsset != null && loadedAsset.IsLoaded;
        string? fullPath = AssetDatabase.GetAssetFullPath(metadata.ID);

        string assetName = Path.GetFileNameWithoutExtension(metadata.FileName);
        headerText.Text = $"{assetName} (Asset)";
        if (IsLocked) viewModel?.SetLockTargetName(assetName);
        UpdateEnabledToggle(null, null);

        StackPanel assetPanel = new() { Margin = new Thickness(8, 4, 4, 8) };

        // ---- Type-specific top section (preview, dimensions, etc.) -----------
        if (metadata.Type == AssetType.Texture)
            await BuildTextureSectionAsync(assetPanel, metadata, fullPath);
        else if (metadata.Type == AssetType.DSDF)
            await BuildDsdfSectionAsync(assetPanel, metadata, fullPath);

        // ---- Common metadata rows -------------------------------------------
        AddLoadStateRow(assetPanel, metadata, isLoaded);
        AddPropertyRow(assetPanel, "Type", metadata.Type.ToString());
        if (loadedWorld != null)
        {
            AddPropertyRow(assetPanel, "Loaded World",
                ReferenceEquals(loadedWorld, WorldManager.CurrentWorld)
                    ? $"{loadedWorld.Name} (active)"
                    : loadedWorld.Name);
        }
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
        UpdateLockChrome();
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
        StackPanel loadingPanel = new() { Classes = { "props-preview-loading" } };
        loadingPanel.Children.Add(new TextBlock
        {
            Text = "Loading preview...",
            Classes = { "props-preview-status", "loading" },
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
                    Classes = { "props-preview-error" },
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
                Classes = { "props-preview-error" },
            });
        }
    }

    /// <summary>
    /// Builds the top section of a DSDF asset's properties panel: document counts and a
    /// rendered preview of the model. The document is read directly so the preview shows
    /// even before the asset has been loaded into the AssetManager.
    /// </summary>
    private async Task BuildDsdfSectionAsync(StackPanel panel, AssetMetadata metadata, string? fullPath)
    {
        if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath))
        {
            AddPropertyRow(panel, "Source", "File missing");
            return;
        }

        StackPanel loadingPanel = new() { Classes = { "props-preview-loading" } };
        loadingPanel.Children.Add(new TextBlock
        {
            Text = "Loading preview...",
            Classes = { "props-preview-status", "loading" },
        });
        panel.Children.Add(loadingPanel);

        try
        {
            Task<DsdfReadResult> readTask = Task.Run(() => DsdfReader.ReadFile(fullPath));
            Task<Bitmap?> renderTask = DsdfThumbnailRenderer.RenderAsync(fullPath, PreviewDecodeWidth, 420);
            DsdfReadResult read = await readTask;
            Bitmap? preview = await renderTask;

            int index = panel.Children.IndexOf(loadingPanel);
            if (index < 0)
            {
                preview?.Dispose();
                return;
            }

            panel.Children.RemoveAt(index);
            AddPropertyRow(panel, "Version", $"{read.Document.VersionMajor}.{read.Document.VersionMinor}");
            AddPropertyRow(panel, "Encoding", read.Form == DsdfPayloadForm.Json ? "JSON" : "Binary CBOR");
            AddPropertyRow(panel, "Nodes", read.Document.Nodes.Count.ToString(CultureInfo.InvariantCulture));
            AddPropertyRow(panel, "Materials", read.Document.Materials.Count.ToString(CultureInfo.InvariantCulture));
            AddPropertyRow(panel, "Controls", read.Document.Controls.Count.ToString(CultureInfo.InvariantCulture));
            if (read.Warnings.Count > 0)
            {
                string warning = read.Warnings.Count == 1
                    ? read.Warnings[0]
                    : $"{read.Warnings[0]} (+{read.Warnings.Count - 1} more)";
                AddPropertyRow(panel, "Warnings", warning);
            }

            if (preview != null)
            {
                previewBitmaps.Add(preview);
                AddDsdfPreview(panel, preview, metadata);
            }
            else
            {
                panel.Children.Add(new TextBlock
                {
                    Text = "Failed to render preview",
                    Classes = { "props-preview-error" },
                });
            }
        }
        catch (DsdfFormatException ex)
        {
            panel.Children.Remove(loadingPanel);
            panel.Children.Add(new TextBlock
            {
                Text = $"Invalid DSDF: {ex.Message}",
                Classes = { "props-preview-error" },
            });
        }
        catch (Exception ex)
        {
            Debug.Error($"Failed to load DSDF preview: {ex.Message}");
            panel.Children.Remove(loadingPanel);
            panel.Children.Add(new TextBlock
            {
                Text = "Error loading preview",
                Classes = { "props-preview-error" },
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
        TextBlock label = new() { Text = "State:", Classes = { "props-row-label" } };
        DockPanel.SetDock(label, Dock.Left);

        TextBlock val = new() { Text = value, Classes = { "props-row-value" }, Foreground = valueColor };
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
        if (metadata.Type == AssetType.World)
        {
            AddWorldAssetActionButtons(panel, metadata, assetId);
            return;
        }

        if (ProjectManager.AssetManager == null) return;

        StackPanel actions = new() { Classes = { "props-actions" }, Margin = new Thickness(0, 8, 0, 4) };

        if (metadata.Type == AssetType.Texture)
        {
            Button reloadButton = new()
            {
                Content = "Reload Textures",
                Classes = { "props-asset-action" },
                Background = EditorColor.FromRGB(40, 40, 60),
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
                Classes = { "props-asset-action" },
                Background = EditorColor.FromRGB(60, 40, 40),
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
                Classes = { "props-asset-action" },
                Background = EditorColor.FromRGB(40, 40, 40),
            };
            loadButton.Click += async (_, _) =>
            {
                loadButton.Content = "Loading...";
                loadButton.IsEnabled = false;

                Asset? loaded = metadata.Type switch
                {
                    AssetType.Script => await ProjectManager.AssetManager!.LoadAssetAsync<ScriptAsset>(assetId),
                    AssetType.DSDF => await ProjectManager.AssetManager!.LoadAssetAsync<DSDFAsset>(assetId),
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

    /// <summary>
    /// Worlds are not imported by the AssetManager; their load state is membership in the
    /// editor's loaded-world set. Loading adds the world additively (the same operation as
    /// double-clicking its asset); unloading saves and closes it through the World window
    /// path.
    /// </summary>
    private void AddWorldAssetActionButtons(StackPanel panel, AssetMetadata metadata, string assetId)
    {
        if (!ProjectManager.IsCurrentLoaded) return;

        StackPanel actions = new() { Classes = { "props-actions" }, Margin = new Thickness(0, 8, 0, 4) };
        World? loadedWorld = WorldManager.FindLoadedWorld(metadata.ID, metadata.RelativePath);

        if (loadedWorld != null)
        {
            Button unloadButton = new()
            {
                Content = "Unload World",
                Classes = { "props-asset-action" },
                Background = EditorColor.FromRGB(60, 40, 40),
            };
            AutomationProperties.SetName(unloadButton, "Unload World Asset");

            // The editor always keeps one world to edit; match the World window's rule.
            if (WorldManager.LoadedWorlds.Count <= 1)
            {
                unloadButton.IsEnabled = false;
                ToolTip.SetTip(unloadButton,
                    "The last loaded world cannot be unloaded. Open or create another world first.");
            }
            else
            {
                ToolTip.SetTip(unloadButton,
                    $"Save and unload '{loadedWorld.Name}'. The other loaded worlds stay open.");
            }

            unloadButton.Click += (_, _) =>
            {
                if (!EditorWorlds.CloseWorld(loadedWorld, out string? error))
                {
                    unloadButton.Content = "Unload Failed";
                    unloadButton.Background = EditorColor.FromRGB(80, 30, 30);
                    Debug.Warning($"Could not unload world '{metadata.FileName}': {error}");
                    return;
                }

                DisplayAssetProperties(assetId);
            };
            actions.Children.Add(unloadButton);
        }
        else
        {
            Button loadButton = new()
            {
                Content = "Load World",
                Classes = { "props-asset-action" },
                Background = EditorColor.FromRGB(40, 40, 40),
            };
            AutomationProperties.SetName(loadButton, "Load World Asset");
            ToolTip.SetTip(loadButton,
                "Load this world additively. The currently loaded worlds stay open.");

            loadButton.Click += (_, _) =>
            {
                loadButton.Content = "Loading...";
                loadButton.IsEnabled = false;

                if (EditorWorlds.OpenWorld(metadata.RelativePath, out string? error))
                {
                    DisplayAssetProperties(assetId);
                    return;
                }

                loadButton.Content = "Load Failed";
                loadButton.Background = EditorColor.FromRGB(80, 30, 30);
                loadButton.IsEnabled = true;
                Debug.Warning($"Could not load world '{metadata.FileName}': {error}");
            };
            actions.Children.Add(loadButton);
        }

        panel.Children.Add(actions);
    }

    #endregion
    #region worldEditor

    /// <summary>
    /// Builds the editor view when nothing is selected.
    /// </summary>
    /// <param name="curWorld">World to pull data from</param>
    public void CreateWorldEditor(World? curWorld)
    {
        if (IsLocked)
        {
            ShowLockedTarget();
            return;
        }

        currentSelection = null;
        displayedEntityWorld = null;
        componentFieldPanels.Clear();
        StopRenderInfoRefresh();
        SetAddComponentAvailable(false);

        scrollViewer.IsVisible = false;
        worldTabs.IsVisible = true;
        headerText.Text = curWorld?.Name ?? "World";
        UpdateEnabledToggle(null, null);
        UpdateLockChrome();

        statsPanel.Children.Clear();
        environmentPanel.Children.Clear();
        renderingPanel.Children.Clear();
        if (curWorld == null) return;

        BuildStatsTab(curWorld);
        BuildEnvironmentTab(curWorld);
        BuildRenderingTab(curWorld);
        StartRenderInfoRefresh();
    }

    private void BuildStatsTab(World curWorld)
    {
        StackPanel fields = new() { Margin = new Thickness(8, 4, 4, 8) };
        fields.Children.Add(new TextBlock { Text = $"Entities: {curWorld.entities.Count}", Classes = { "props-info-text" } });
        fields.Children.Add(new TextBlock { Text = $"Next Entity ID: {curWorld.NextEntityId}", Classes = { "props-info-text" } });
        statsPanel.Children.Add(BuildCard(curWorld.Name, MaterialIconKind.World, fields));
    }

    private void BuildEnvironmentTab(World world)
    {
        foreach (var (entityId, env) in W.QueryData<Environment>())
            CreateComponentEditor(environmentPanel, world, typeof(Environment), env, entityId, 
                CardTitleFor("Environment", entityId), allowRemove: false);
        foreach (var (entityId, fog) in W.QueryData<VolumetricFog>())
            CreateComponentEditor(environmentPanel, world, typeof(VolumetricFog), fog, entityId, 
                CardTitleFor("Volumetric Fog", entityId), allowRemove: false);
        foreach (var (entityId, sun) in W.QueryData<DirectionalLight>())
            CreateComponentEditor(environmentPanel, world, typeof(DirectionalLight), sun, entityId, 
                CardTitleFor("Directional Light", entityId), allowRemove: false);
        foreach (var (entityId, point) in W.QueryData<PointLight>())
            CreateComponentEditor(environmentPanel, world, typeof(PointLight), point, entityId, 
                CardTitleFor("Point Light", entityId), allowRemove: false);
        foreach (var (entityId, area) in W.QueryData<AreaLight>())
            CreateComponentEditor(environmentPanel, world, typeof(AreaLight), area, entityId, 
                CardTitleFor("Area Light", entityId), allowRemove: false);

        if (environmentPanel.Children.Count == 0)
            environmentPanel.Children.Add(new TextBlock { Text = "No environment or lighting components in this world.", 
                Foreground = Brushes.Gray, FontStyle = FontStyle.Italic, Margin = new Thickness(8) });
    }

    private void BuildRenderingTab(World world)
    {
        renderingPanel.Children.Add(BuildRenderInfoCard());
        foreach (var (entityId, _, cam) in W.QueryData<Transform, Camera>())
        {
            if (entityId == EditorCamera.EditorCameraId) continue;
            CreateComponentEditor(renderingPanel, world, typeof(Camera), cam, entityId, CardTitleFor("Camera", entityId), allowRemove: false);
            break; // Use first non-editor camera
        }
    }

    private static string CardTitleFor(string componentLabel, uint entityId)
    {
        string name = W.TryGetEntityName(entityId);
        return string.IsNullOrEmpty(name) ? $"{componentLabel} - Entity_{entityId}" : $"{componentLabel} - {name}";
    }

    private CardPanel BuildRenderInfoCard()
    {
        StackPanel fields = new() { Margin = new Thickness(8, 4, 4, 8), Spacing = 2 };
        renderInfoTextureText = new TextBlock { Classes = { "props-info-text" } };
        renderInfoSdfText = new TextBlock { Classes = { "props-info-text" } };
        renderInfoLightText = new TextBlock { Classes = { "props-info-text" } };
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
    private void CreateComponentEditor(StackPanel targetPanel, World world, Type compType,
        IComponent instance, uint entityId, string? cardTitle = null, bool allowRemove = true)
    {
        Control content;
        bool hasCustomEditor =
            ComponentEditorRegistry.TryGet(compType, out IComponentEditor? customEditor) &&
            customEditor is not null;

        if (hasCustomEditor)
        {
            ComponentEditorContext context = new(this, instance, entityId, world);
            try
            {
                content = customEditor!.BuildEditor(context);
            }
            catch (Exception ex)
            {
                Debug.Error($"Custom editor for {compType.Name} failed; using the default fields", ex);
                content = BuildDefaultFieldsPanel(world, compType, instance, entityId);
                hasCustomEditor = false;
            }
        }
        else
        {
            content = BuildDefaultFieldsPanel(world, compType, instance, entityId);
        }

        // Only default field panels can be rebuilt in place by RefreshComponent. A
        // custom editor owns its whole card and is rebuilt from the world instead.
        if (!hasCustomEditor && content is StackPanel fieldsPanel)
            componentFieldPanels[(entityId, compType)] = fieldsPanel;

        Action? onRemove = allowRemove ? () =>
        {
            IComponent? comp = world.GetComponent(entityId, compType);
            if (comp != null)
                UndoManager.Execute(new RemoveComponentCommand(entityId, compType, comp, world));
            componentFieldPanels.Remove((entityId, compType));
            string key = $"{compType.Name}_{entityId}";
            lock (stateLock) { cardExpandedState.Remove(key); }
            ReloadEntity(world, entityId);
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

    private StackPanel BuildDefaultFieldsPanel(World? world, Type compType, IComponent instance, uint entityId)
    {
        StackPanel fieldsPanel = new() { Margin = new Thickness(8, 4, 4, 8) };
        AddFieldsToPanel(world, fieldsPanel, GetEditableFields(compType), instance, entityId,
            () => RefreshComponent(world, entityId, compType));
        return fieldsPanel;
    }

    /// <summary>
    /// Builds a field list with <see cref="FoldoutAttribute"/> groups. Shared by the default
    /// component inspector and custom component editors so both present the same groups.
    /// </summary>
    private void AddFieldsToPanel(
        World? world,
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

            Control? fieldEditor = CreateFieldEditor(world, field, component, entityId, onReset);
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
        uint entityId,
        World? world = null)
    {
        StackPanel panel = new() { Spacing = 1 };
        AddFieldsToPanel(world, panel, fields, component, entityId, () => ReloadEntity(world, entityId));
        return panel;
    }

    /// <summary>
    /// Builds the default reflection-based field list for a component. Used by inspector
    /// previews and tests that need the normal component path without a selected entity.
    /// </summary>
    internal Control BuildDefaultFieldGroups(IComponent component, uint entityId, World? world = null)
    {
        StackPanel panel = new() { Spacing = 1 };
        AddFieldsToPanel(world, panel, GetEditableFields(component.GetType()), component, entityId, () => { });
        return panel;
    }

    /// <summary>
    /// Returns true if a field carries any of the attributes our inspector
    /// understands. Used to decide whether to surface a private field in the
    /// editor (public fields are always shown).
    /// </summary>
    private static bool HasEditorAttribute(FieldInfo field) =>
        field.GetCustomAttribute<RangeAttribute>() != null ||
        field.GetCustomAttribute<MinMaxRangeAttribute>() != null ||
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
            Classes = { "editor-card-header" },
            CornerRadius = new CornerRadius(4, 4, 0, 0),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        // Foldout groups sit flush with the panel edge, so their header must share the
        // body's zero margin or the fields below appear to stick out sideways.
        if (compact) headerBorder.Classes.Add("compact");
        DockPanel headerPanel = new();
        MaterialIcon? headerCompIcon = null;
        if (!compact)
        {
            headerCompIcon = new MaterialIcon
            {
                Kind = icon,
                Classes = { "props-card-icon" },
                Margin = new Thickness(6, 2, 6, 2),
            };
        }
        TextBlock titleText = new()
        {
            Text = title,
            Classes = { compact ? "props-card-title-compact" : "props-card-title" },
        };
        MaterialIcon chevronIcon = new()
        {
            Kind = expanded ? MaterialIconKind.ChevronDown : MaterialIconKind.ChevronRight,
            Classes = { "props-card-icon" },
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
            Classes = { compact ? "props-card-body-compact" : "props-card-body" },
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
            separatorBorder?.IsVisible = expanded;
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
        => RefreshComponent(displayedEntityWorld ?? ResolveEntityWorld(entityId), entityId, compType);

    /// <summary>
    /// Rebuilds a single component's field editors from a fresh instance in the world that
    /// owns the entity. A window only refreshes its own displayed (world, entity) target.
    /// </summary>
    public void RefreshComponent(World? world, uint entityId, Type compType)
    {
        if (world == null || !world.EntityExists(entityId)) return;

        if (IsLocked)
        {
            if (viewModel?.LockKind != PropertiesLockKind.Entity || viewModel.LockedEntityId != entityId)
                return;
            if (viewModel.LockedEntityWorld is { } lockedWorld && !ReferenceEquals(lockedWorld, world))
                return;
        }
        else if (!ReferenceEquals(world, displayedEntityWorld))
        {
            // Not the world this window shows, so the matching ID is a different entity.
            return;
        }

        // A custom editor is not a plain field panel; rebuild the entity so it can
        // re-query the world and recreate its own layout.
        if (ComponentEditorRegistry.TryGet(compType, out _))
        {
            ReloadEntity(world, entityId);
            return;
        }

        if (!componentFieldPanels.TryGetValue((entityId, compType), out StackPanel? fieldsPanel)) return;

        IComponent? fresh = world.GetAllComponents(entityId).FirstOrDefault(c => c.GetType() == compType);
        if (fresh == null) return;

        fieldsPanel.Children.Clear();
        AddFieldsToPanel(world, fieldsPanel, GetEditableFields(compType), fresh, entityId,
            () => RefreshComponent(world, entityId, compType));
    }

    /// <summary>
    /// Refreshes a component on the currently selected entity. Kept for external callers.
    /// </summary>
    /// <param name="compType">Component type to refresh</param>
    public void RefreshComponent(Type compType)
    {
        if (currentSelection is uint curEntityId)
            RefreshComponent(displayedEntityWorld ?? ResolveEntityWorld(curEntityId), curEntityId, compType);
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

    internal Control? BuildFieldEditorForCustomEditor(FieldInfo field, IComponent component, uint entityId,
        World? world = null)
        => CreateFieldEditor(world, field, component, entityId, () => ReloadEntity(world, entityId));

    internal Control BuildCardForCustomEditor(string title, MaterialIconKind icon, Control content,
        Action? onRemove, string? cardKey)
        => BuildCard(title, icon, content, onRemove, cardKey);

    internal static void ApplyFieldEditForCustomEditor(uint entityId, IComponent component,
        FieldInfo field, object? value)
        => ApplyFieldEdit(ResolveEntityWorld(entityId), entityId, component, field, value);

    internal static void ApplyFieldEditForCustomEditor(World? world, uint entityId, IComponent component,
        FieldInfo field, object? value)
        => ApplyFieldEdit(world, entityId, component, field, value);

    #endregion
    #endregion
    #region fieldEditors

    /// <summary>
    /// Applies a property-panel edit and records it on the undo stack, so Ctrl+Z restores the
    /// previous value instead of undoing an older structural action.
    /// </summary>
    private static void ApplyFieldEdit(World? world, uint entityId, IComponent component,
        FieldInfo field, object? newValue)
    {
        object? oldValue = field.GetValue(component);
        if (Equals(oldValue, newValue)) return;

        // Update the panel's instance first so its bound editors stay in sync, then record the
        // change; ModifyFieldCommand.Do() re-applies the same value to the live component.
        field.SetValue(component, newValue);

        // Switching a cloud layer's kind auto-applies that genus's profile (twelve fields).
        // Write the companions directly (not through ApplyFieldEdit, which UndoManager.IsExecuting
        // would skip) and push one command that carries kind + companions, so Ctrl+Z restores
        // the whole switch at once. The enum handler refreshes the other rows next frame.
        IReadOnlyList<CloudFieldEdit>? companions = null;
        if (component is CloudSettings clouds &&
            CloudKindProfiles.TryGetKindChangeEdits(clouds, field.Name, oldValue, newValue,
                out List<CloudFieldEdit> kindEdits))
        {
            foreach (CloudFieldEdit edit in kindEdits)
            {
                FieldInfo? companion = typeof(CloudSettings).GetField(edit.name,
                    BindingFlags.Public | BindingFlags.Instance);
                companion?.SetValue(clouds, edit.newValue);
            }
            companions = kindEdits;
        }

        UndoManager.Execute(new ModifyFieldCommand(entityId, component.GetType(), field.Name,
            oldValue, newValue, world, companions));

        // Auto-key: the animation window may be armed to record this field's new value at its
        // playhead. Kept out of the undo command path so the scene edit stays one undo entry.
        try
        {
            AnimationRecordService.OnFieldEdited(world, entityId, component, field, newValue);
        }
        catch (Exception ex)
        {
            Debug.Warning($"Animation auto-key failed for {component.GetType().Name}.{field.Name}: {ex.Message}");
        }
    }

    private static Control? CreateFieldEditor(World? world, FieldInfo field, IComponent component,
        uint entityId, Action onReset)
    {
        Type fieldType = field.FieldType;
        object? fieldValue = field.GetValue(component);

        float topMargin = 0f;
        foreach (SpaceAttribute space in field.GetCustomAttributes<SpaceAttribute>())
            topMargin += space.Space;
        HeaderAttribute? headerAttr = field.GetCustomAttribute<HeaderAttribute>();

        // Label on the left at its natural width, editor in a star column so it takes
        // whatever width is left. A horizontal StackPanel here measured its children with
        // infinite width, which is why narrow Properties windows used to clip fields instead
        // of shrinking them. Each row owns its label width, so editors start immediately
        // after their label and get wider when the label is short; the reserved gutter at
        // the end keeps every editor at the same right edge whether or not it has a tooltip.
        FieldRowGrid fieldPanel = new()
        {
            MinHeight = 20,
            Margin = new Thickness(0, topMargin, 2, 0),
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(new GridLength(1, GridUnitType.Star)),
                new ColumnDefinition(new GridLength(FieldTooltipGutter, GridUnitType.Pixel)),
            },
        };
        StackPanel superFieldPanel = new() { Orientation = Orientation.Vertical, MinHeight = 20, Margin = new Thickness(0, topMargin, 0, 0) };
        if (headerAttr != null)
        {
            fieldPanel.Margin = new Thickness(0);
            superFieldPanel.Children.Add(new TextBlock { Text = headerAttr.Header, Classes = { "props-field-heading" } });
            superFieldPanel.Children.Add(fieldPanel);
        }

        DisplayNameAttribute? displayNameAttr = field.GetCustomAttribute<DisplayNameAttribute>();
        string formattedFieldName = displayNameAttr?.Name
            ?? Thread.CurrentThread.CurrentCulture.TextInfo.ToTitleCase(FormattedFieldRegex().Replace(field.Name, "$1 $2"));
        TextBlock nameLabel = new()
        {
            Text = formattedFieldName,
            Classes = { "editor-label" },
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.None,
            Margin = new Thickness(0, 0, FieldLabelGap, 0),
            MaxWidth = 160,
        };
        fieldPanel.Label = nameLabel;
        fieldPanel.Children.Add(nameLabel);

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
            ApplyFieldEdit(world, entityId, component, field, defaultValue);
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
        MinMaxRangeAttribute? minMaxRangeAttr = field.GetCustomAttribute<MinMaxRangeAttribute>();

        Control editorControl = new();
        Control? minMaxRangeEditor = minMaxRangeAttr != null
            ? CreateMinMaxRangeEditor(world, field, component, entityId, minMaxRangeAttr)
            : null;
        if (minMaxRangeEditor != null)
        {
            editorControl = minMaxRangeEditor;
        }
        else if (fieldType == typeof(Curve)) // Compact curve thumbnail that opens the curve editor
        {
            editorControl = CreateCurvePreviewField(world, field, component, entityId);
        }
        else if (fieldValue != null && fieldType == typeof(float)) // Float fields and sliders
        {
            float value = (float)fieldValue;
            float lo = minAttr?.Min ?? -2000000000f, hi = maxAttr?.Max ?? 2000000000f;
            if (rangeAttr != null)
            {
                editorControl = CreateFloatRangeEditor(value, rangeAttr.Min, rangeAttr.Max,
                    f => ApplyFieldEdit(world, entityId, component, field, f));
            }
            else editorControl = CreateFloatNumericBox(value, f => ApplyFieldEdit(world, entityId, component, field, f), true, lo, hi);
        }
        else if (fieldValue != null && fieldType == typeof(int)) // Integer fields and sliders
        {
            int value = (int)fieldValue;
            int lo = minAttr != null ? (int)minAttr.Min : int.MinValue, hi = maxAttr != null ? (int)maxAttr.Max : int.MaxValue;
            if (rangeAttr != null)
            {
                editorControl = CreateIntegerRangeEditor(value, (int)rangeAttr.Min, (int)rangeAttr.Max,
                    i => ApplyFieldEdit(world, entityId, component, field, i));
            }
            else editorControl = CreateIntegerNumericBox(value, f => ApplyFieldEdit(world, entityId, component, field, f), true, lo, hi);
        }
        else if (fieldValue != null && fieldType == typeof(string)) // Text fields
        {
            TextBox textBox = new() { Classes = { "field-editor" }, Text = (string)fieldValue, 
                AcceptsReturn = field.GetCustomAttribute<MultilineAttribute>() != null };
            textBox.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) 
                { ApplyFieldEdit(world, entityId, component, field, textBox.Text); } };
            editorControl = textBox;
        }
        else if (fieldValue != null && fieldType == typeof(bool)) // Toggle fields
        {
            CheckBox checkBox = new() { Classes = { "field-editor" }, IsChecked = (bool)fieldValue, IsDefault = false };
            checkBox.IsCheckedChanged += (_, _) =>
            {
                ApplyFieldEdit(world, entityId, component, field, checkBox.IsChecked);

                // The Enabled field is mirrored by the windows' own shortcuts (the properties
                // header checkbox and the world window's eye), so tell them about the edit.
                if (component is Enabled && field.Name == nameof(Enabled.isEnabled))
                    EnabledToggle.NotifyEdited(world, entityId);
            };
            editorControl = checkBox;
        }
        else if (fieldValue != null && fieldType == typeof(float2)) // 2D vector fields
        {
            float2 state = (float2)fieldValue;
            editorControl = BuildAxisRow(["X", "Y"], [state.x, state.y], (axis, v) =>
            {
                if (axis == 0) state.x = v; else state.y = v;
                ApplyFieldEdit(world, entityId, component, field, state);
            }, out _);
        }
        else if (fieldValue != null && fieldType == typeof(float3)) // 3D vector fields and colors (no alpha)
        {
            float3 state = (float3)fieldValue;
            ColorAttribute? colorAttr = field.GetCustomAttribute<ColorAttribute>();

            // Can be color or vector field
            if (colorAttr != null) editorControl = CreateColorFieldEditorF3(world, field, component, entityId) ?? editorControl;
            else
            {
                editorControl = BuildAxisRow(["X", "Y", "Z"], [state.x, state.y, state.z], (axis, v) =>
                {
                    if (axis == 0) state.x = v; else if (axis == 1) state.y = v; else state.z = v;
                    ApplyFieldEdit(world, entityId, component, field, state);
                }, out _);
            }
        }
        else if (fieldValue != null && fieldType == typeof(float4)) // 4D vector fields and colors and quaternions
        {
            float4 state = (float4)fieldValue;
            ColorAttribute? colorAttr = field.GetCustomAttribute<ColorAttribute>();
            RotationAttribute? rotAttr = field.GetCustomAttribute<RotationAttribute>();

            // Can be color, rotation, or vector field
            if (colorAttr != null) editorControl = CreateColorFieldEditor(world, field, component, colorAttr, entityId) ?? editorControl;
            else if (rotAttr != null) editorControl = CreateRotationFieldEditor(world, field, component, rotAttr, entityId) ?? editorControl;
            else
            {
                editorControl = BuildAxisRow(["X", "Y", "Z", "W"], [state.x, state.y, state.z, state.w], (axis, v) =>
                {
                    switch (axis) { case 0: state.x = v; break; case 1: state.y = v; break; case 2: state.z = v; break; default: state.w = v; break; }
                    ApplyFieldEdit(world, entityId, component, field, state);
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
            picker.SelectedDateChanged += (_, _) => { ApplyFieldEdit(world, entityId, component, field, picker.SelectedDate); };
            editorControl = picker;
        }
        else if (fieldValue != null && fieldType == typeof(float4x4)) // 4D matrix fields
            editorControl = CreateMatrixEditor(world, (float4x4)fieldValue, field, component, entityId);
        else if (fieldType.IsEnum) // Dropdown enum fields
            editorControl = CreateEnumEditor(world, field, component, fieldType, fieldValue, entityId);
        else if (fieldType == typeof(AssetRef) || (fieldType.IsGenericType && fieldType.GetGenericTypeDefinition() == typeof(AssetRef<>))) // Asset fields
            editorControl = CreateAssetRefEditor(world, field, component, entityId);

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
        else
        {
            // Keep the editor column identical across rows that do and do not have a
            // tooltip, otherwise those rows' editors end at different widths.
            fieldPanel.Children.Add(new Border { Width = FieldTooltipGutter, Height = 1 });
            Grid.SetColumn(fieldPanel.Children[^1], 2);
        }

        return headerAttr != null ? superFieldPanel : fieldPanel;
    }

    /// <summary>
    /// Builds the compact curve field: a mini curve thumbnail that opens the larger
    /// curve editor in a popup. The field row stays the same height as every other
    /// inspector field; authorship happens in the popup.
    /// </summary>
    private static CurveFieldPreview CreateCurvePreviewField(World? world, FieldInfo field,
        IComponent component, uint entityId)
    {
        CurveFieldPreview curveField = new(field.GetValue(component) as Curve)
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        curveField.CurveChanged += (_, e) => ApplyFieldEdit(world, entityId, component, field, e.Curve);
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

    #region minMaxRangeEditor

    private enum MinMaxFieldKind
    {
        Float,
        Integer,
        UnsignedInteger,
        Half,
        Double,
    }

    private readonly record struct MinMaxFieldLimits(double Minimum, double Maximum,
        double StepFrequency, bool SnapToStep);

    /// <summary>
    /// Builds the two-handle slider plus its min/max value boxes for a vector field marked
    /// with <see cref="MinMaxRangeAttribute"/>. Returns null for unsupported field types so
    /// the caller can fall back to the normal editor.
    /// </summary>
    private static Control? CreateMinMaxRangeEditor(World? world, FieldInfo field,
        IComponent component, uint entityId, MinMaxRangeAttribute attribute)
    {
        if (!TryGetMinMaxFieldKind(field.FieldType, out MinMaxFieldKind kind)) return null;
        if (field.GetValue(component) is not { } fieldValue) return null;

        MinMaxFieldLimits limits = GetMinMaxFieldLimits(kind, attribute);
        (double initialLower, double initialUpper) = GetMinMaxFieldValue(fieldValue, kind);

        MinMaxSlider slider = new(limits.Minimum, limits.Maximum, initialLower, initialUpper,
            limits.StepFrequency, limits.SnapToStep)
        {
            Classes = { "field-editor" },
            Margin = new Thickness(0, 0, 6, 0),
        };

        double currentLower = slider.LowerValue;
        double currentUpper = slider.UpperValue;
        bool syncing = false;
        NumericUpDown lowerBox = null!;
        NumericUpDown upperBox = null!;

        void WriteField() => ApplyFieldEdit(world, entityId, component, field,
            CreateMinMaxFieldValue(kind, currentLower, currentUpper));

        void SyncBoxes()
        {
            syncing = true;
            SetMinMaxBoxRange(lowerBox, limits.Minimum, currentUpper);
            SetMinMaxBoxRange(upperBox, currentLower, limits.Maximum);
            SetMinMaxBoxValue(lowerBox, currentLower);
            SetMinMaxBoxValue(upperBox, currentUpper);
            syncing = false;
        }

        void OnBoxChanged(bool lowerChanged)
        {
            if (syncing) return;

            // A value box may only move as far as the other handle: the pair is always
            // written in lower-to-upper order, never swapped under the pointer.
            if (lowerChanged)
            {
                double value = lowerBox.Value is decimal lowerText ? (double)lowerText : currentLower;
                slider.SetValues(System.Math.Min(value, currentUpper), currentUpper);
            }
            else
            {
                double value = upperBox.Value is decimal upperText ? (double)upperText : currentUpper;
                slider.SetValues(currentLower, System.Math.Max(value, currentLower));
            }

            currentLower = slider.LowerValue;
            currentUpper = slider.UpperValue;
            SyncBoxes();
            WriteField();
        }

        lowerBox = CreateMinMaxValueBox(kind, currentLower, limits.Minimum, currentUpper,
            _ => OnBoxChanged(lowerChanged: true));
        upperBox = CreateMinMaxValueBox(kind, currentUpper, currentLower, limits.Maximum,
            _ => OnBoxChanged(lowerChanged: false));
        lowerBox.Classes.Add("props-range-box");
        upperBox.Classes.Add("props-range-box");
        lowerBox.Margin = new Thickness(0, 0, 2, 0);
        AutomationProperties.SetName(lowerBox, "Minimum");
        AutomationProperties.SetName(upperBox, "Maximum");

        lowerBox.LostFocus += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(lowerBox.Text)) SyncBoxes();
        };
        upperBox.LostFocus += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(upperBox.Text)) SyncBoxes();
        };

        slider.ValuesChanged += (_, _) =>
        {
            currentLower = slider.LowerValue;
            currentUpper = slider.UpperValue;
            SyncBoxes();
            WriteField();
        };

        Grid row = new()
        {
            VerticalAlignment = VerticalAlignment.Center,
            ColumnDefinitions =
            {
                new ColumnDefinition(new GridLength(1, GridUnitType.Star)),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Auto),
            },
        };
        Grid.SetColumn(slider, 0);
        Grid.SetColumn(lowerBox, 1);
        Grid.SetColumn(upperBox, 2);
        row.Children.Add(slider);
        row.Children.Add(lowerBox);
        row.Children.Add(upperBox);
        return row;
    }

    private static bool TryGetMinMaxFieldKind(Type fieldType, out MinMaxFieldKind kind)
    {
        if (fieldType == typeof(float2)) { kind = MinMaxFieldKind.Float; return true; }
        if (fieldType == typeof(int2)) { kind = MinMaxFieldKind.Integer; return true; }
        if (fieldType == typeof(uint2)) { kind = MinMaxFieldKind.UnsignedInteger; return true; }
        if (fieldType == typeof(half2)) { kind = MinMaxFieldKind.Half; return true; }
        if (fieldType == typeof(double2)) { kind = MinMaxFieldKind.Double; return true; }
        kind = default;
        return false;
    }

    private static MinMaxFieldLimits GetMinMaxFieldLimits(MinMaxFieldKind kind,
        MinMaxRangeAttribute attribute)
    {
        (double typeMin, double typeMax) = kind switch
        {
            MinMaxFieldKind.Float => (-float.MaxValue, float.MaxValue),
            MinMaxFieldKind.Integer => (int.MinValue, int.MaxValue),
            MinMaxFieldKind.UnsignedInteger => (0d, uint.MaxValue),
            MinMaxFieldKind.Half => (-65504d, 65504d),
            MinMaxFieldKind.Double => (-double.MaxValue, double.MaxValue),
            _ => (0d, 1d),
        };

        double min = attribute.Min, max = attribute.Max;
        if (!double.IsFinite(min) || !double.IsFinite(max))
        {
            min = 0;
            max = 1;
        }
        min = System.Math.Clamp(min, typeMin, typeMax);
        max = System.Math.Clamp(max, typeMin, typeMax);
        if (min > max) (min, max) = (max, min);

        bool integral = kind is MinMaxFieldKind.Integer or MinMaxFieldKind.UnsignedInteger;
        if (integral)
        {
            double wholeMin = System.Math.Ceiling(min);
            double wholeMax = System.Math.Floor(max);
            if (wholeMin <= wholeMax)
            {
                min = wholeMin;
                max = wholeMax;
            }
            else
            {
                double nearest = System.Math.Round((min + max) * 0.5);
                min = System.Math.Clamp(nearest, typeMin, typeMax);
                max = min;
            }
        }

        return new MinMaxFieldLimits(min, max, integral ? 1d : 0d, integral);
    }

    private static (double Lower, double Upper) GetMinMaxFieldValue(object value,
        MinMaxFieldKind kind)
    {
        switch (kind)
        {
            case MinMaxFieldKind.Float:
                float2 f2 = (float2)value;
                return (f2.x, f2.y);
            case MinMaxFieldKind.Integer:
                int2 i2 = (int2)value;
                return (i2.x, i2.y);
            case MinMaxFieldKind.UnsignedInteger:
                uint2 u2 = (uint2)value;
                return (u2.x, u2.y);
            case MinMaxFieldKind.Half:
                half2 h2 = (half2)value;
                return (h2.x, h2.y);
            case MinMaxFieldKind.Double:
                double2 d2 = (double2)value;
                return (d2.x, d2.y);
            default:
                return (0, 0);
        }
    }

    private static object CreateMinMaxFieldValue(MinMaxFieldKind kind, double lower,
        double upper)
    {
        switch (kind)
        {
            case MinMaxFieldKind.Float:
                return new float2((float)lower, (float)upper);
            case MinMaxFieldKind.Integer:
                return new int2(ToRoundedInt(lower), ToRoundedInt(upper));
            case MinMaxFieldKind.UnsignedInteger:
                return new uint2(ToRoundedUInt(lower), ToRoundedUInt(upper));
            case MinMaxFieldKind.Half:
                return new half2((float)lower, (float)upper);
            case MinMaxFieldKind.Double:
                return new double2(lower, upper);
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    private static int ToRoundedInt(double value)
    {
        value = System.Math.Clamp(value, int.MinValue, int.MaxValue);
        return (int)System.Math.Round(value, MidpointRounding.AwayFromZero);
    }

    private static uint ToRoundedUInt(double value)
    {
        value = System.Math.Clamp(value, 0d, uint.MaxValue);
        return (uint)System.Math.Round(value, MidpointRounding.AwayFromZero);
    }

    private static NumericUpDown CreateMinMaxValueBox(MinMaxFieldKind kind,
        double initialValue, double min, double max, Action<double> onValueChanged)
    {
        bool integral = kind is MinMaxFieldKind.Integer or MinMaxFieldKind.UnsignedInteger;
        NumericUpDown box = new()
        {
            Classes = { "field-editor" },
            Value = ToMinMaxBoxDecimal(initialValue),
            Minimum = ToMinMaxBoxDecimal(min),
            Maximum = ToMinMaxBoxDecimal(max),
            Increment = integral
                ? 1m
                : ToMinMaxBoxDecimal(math.max(System.Math.Abs(initialValue) / 10.0, 0.1)),
            ParsingNumberStyle = integral ? NumberStyles.Integer : NumberStyles.Float,
            ShowButtonSpinner = false,
        };
        if (kind == MinMaxFieldKind.Float || kind == MinMaxFieldKind.Half)
            box.FormatString = "0.##";
        else if (kind == MinMaxFieldKind.Double)
            box.FormatString = "0.####";

        box.ValueChanged += (_, _) =>
        {
            try { if (box.Value.HasValue) onValueChanged((double)box.Value); }
            catch (Exception ex) { Debug.Error("Numeric Box Error", ex); }
        };
        return box;
    }

    private static void SetMinMaxBoxRange(NumericUpDown box, double min, double max)
    {
        box.Minimum = ToMinMaxBoxDecimal(min);
        box.Maximum = ToMinMaxBoxDecimal(max);
    }

    private static void SetMinMaxBoxValue(NumericUpDown box, double value)
    {
        decimal decimalValue = ToMinMaxBoxDecimal(value);
        if (box.Value != decimalValue) box.Value = decimalValue;
    }

    private static decimal ToMinMaxBoxDecimal(double value)
    {
        // NumericUpDown is decimal-backed. Clamp only the display layer, keeping the
        // slider and the stored field value in full double precision.
        const double decimalLimit = 7.9e28;
        if (!double.IsFinite(value)) return 0m;
        return (decimal)System.Math.Clamp(value, -decimalLimit, decimalLimit);
    }

    #endregion

    #endregion
    #region enumEditor

    private static ComboBox CreateEnumEditor(World? world, FieldInfo field, IComponent component,
        Type enumType, object? currentValue, uint entityId)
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
            try { ApplyFieldEdit(world, entityId, component, field, selected.Value); PropertiesRefreshSystem.OnFieldChanged(world, entityId, component.GetType().FullName); }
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

    private static Button CreateMatrixEditor(World? world, float4x4 initialValue, FieldInfo field,
        IComponent component, uint entityId)
    {
        Button matrixButton = new()
        {
            Content = CreateMatrixButtonContent(),
            Classes = { "props-matrix-button" },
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
                Child = new TextBlock { Text = $"C{col + 1}", Classes = { "props-matrix-label" }, 
                    HorizontalAlignment = HorizontalAlignment.Center },
                Width = 32,
                Margin = new Thickness(2, 0, 2, 0),
            });
        gridContainer.Children.Add(columnHeaders);

        for (int row = 0; row < 4; row++)
        {
            DockPanel rowPanel = new();
            Border rowHeader = new()
            {
                Child = new TextBlock { Text = $"R{row + 1}", Classes = { "props-matrix-label" }, 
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
                    ApplyFieldEdit(world, entityId, component, field, current);
                    PropertiesRefreshSystem.OnFieldChanged(world, entityId, component.GetType().FullName);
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

    private static ColorPicker? CreateColorFieldEditor(World? world, FieldInfo field,
        IComponent component, ColorAttribute colorAttr, uint entityId)
    {
        if (field.GetValue(component) is not float4 colorValue) return null;

        ColorPicker colorPicker = new()
        {
            Classes = { "props-color-picker" },
            Color = EditorColor.FromColor(colorValue).Color,
            IsAlphaVisible = colorAttr.ShowAlpha,
            IsAlphaEnabled = colorAttr.ShowAlpha,
        };
        colorPicker.ColorChanged += (_, _) =>
        {
            Color c = colorPicker.Color;
            ApplyFieldEdit(world, entityId, component, field, new float4(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f));
            PropertiesRefreshSystem.OnFieldChanged(world, entityId, component.GetType().FullName);
        };
        return colorPicker;
    }

    private static ColorPicker? CreateColorFieldEditorF3(World? world, FieldInfo field,
        IComponent component, uint entityId)
    {
        if (field.GetValue(component) is not float3 colorValue) return null;

        ColorPicker colorPicker = new()
        {
            Classes = { "props-color-picker" },
            Color = EditorColor.FromColor(colorValue).Color,
            IsAlphaVisible = false,
            IsAlphaEnabled = false,
        };
        colorPicker.ColorChanged += (_, _) =>
        {
            Color c = colorPicker.Color;
            ApplyFieldEdit(world, entityId, component, field, new float3(c.R / 255f, c.G / 255f, c.B / 255f));
            PropertiesRefreshSystem.OnFieldChanged(world, entityId, component.GetType().FullName);
        };
        return colorPicker;
    }

    private static Grid? CreateRotationFieldEditor(World? world, FieldInfo field,
        IComponent component, RotationAttribute rotAttr, uint entityId)
    {
        if (field.GetValue(component) is not float4 quatValue) return null;

        float3 eulerState = MathUtilities.Math.QuaternionToEuler(quatValue);
        if (rotAttr.Degrees) eulerState = new float3(eulerState.x * math.Rad2Deg, eulerState.y * math.Rad2Deg, eulerState.z * math.Rad2Deg);

        Grid panel = BuildAxisRow(["X", "Y", "Z"], [eulerState.x, eulerState.y, eulerState.z], (axis, v) =>
        {
            switch (axis) { case 0: eulerState.x = v; break; case 1: eulerState.y = v; break; default: eulerState.z = v; break; }
            float3 radians = rotAttr.Degrees ? new float3(eulerState.x * math.Deg2Rad, 
                eulerState.y * math.Deg2Rad, eulerState.z * math.Deg2Rad) : eulerState;
            ApplyFieldEdit(world, entityId, component, field, MathUtilities.Math.EulerToQuaternion(radians));
            PropertiesRefreshSystem.OnFieldChanged(world, entityId, component.GetType().Name);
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
        bool hasSpinner = false, float min = -2000000000f, float max = 2000000000f,
        bool clipValueToMinMax = false, bool resetInvalidTextToZero = true,
        string formatString = "0.##")
    {
        NumericUpDown box = new()
        {
            Classes = { "field-editor" },
            FormatString = formatString,
            Value = (decimal)initialVal,
            Minimum = (decimal)min,
            Maximum = (decimal)max,
            Increment = (decimal)math.max(initialVal / 10f, 0.1f),
            ParsingNumberStyle = NumberStyles.Float,
            ShowButtonSpinner = hasSpinner,
            ClipValueToMinMax = clipValueToMinMax,
        };
        if (resetInvalidTextToZero)
            box.LostFocus += (_, _) => { if (string.IsNullOrWhiteSpace(box.Text) || !decimal.TryParse(box.Text, out _)) box.Value = 0; };
        box.ValueChanged += (_, _) =>
        {
            try { if (box.Value.HasValue) onValueChanged((float)(double)box.Value); }
            catch (Exception ex) { Debug.Error("Numeric Box Error", ex); }
        };
        return box;
    }

    private static NumericUpDown CreateIntegerNumericBox(int initialVal, Action<int> onValueChanged, 
        bool hasSpinner = false, int min = int.MinValue, int max = int.MaxValue,
        bool clipValueToMinMax = false, bool resetInvalidTextToZero = true)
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
            ClipValueToMinMax = clipValueToMinMax,
        };
        if (resetInvalidTextToZero)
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
    /// Builds a ranged float field: one slider and one number box that always show the same
    /// value. The box uses the slider's limits, so typed values are clamped to the range.
    /// </summary>
    private static Grid CreateFloatRangeEditor(float initialVal, float min, float max,
        Action<float> onValueChanged)
    {
        if (min > max) (min, max) = (max, min);
        float shown = System.Math.Clamp(initialVal, min, max);
        Slider slider = CreateFloatSlider(shown, min, max, _ => { });
        NumericUpDown box = CreateFloatNumericBox(shown, _ => { }, false, min, max,
            clipValueToMinMax: true, resetInvalidTextToZero: false,
            formatString: BuildFloatRangeFormat(min, max, shown));
        WireRangeBoxCommit(box, slider);
        LinkSliderAndBox(slider, box, value => onValueChanged((float)value));
        return BuildSliderRow(slider, box);
    }

    /// <summary>
    /// Picks a float box format with enough fractional digits for the range bounds and the
    /// starting value. Clamping to a bound like 0.001 must display 0.001, not 0, otherwise the
    /// formatted text reparses to a different (out-of-range) number.
    /// </summary>
    private static string BuildFloatRangeFormat(float min, float max, float initial)
    {
        // Four decimals covers the finest real range bounds (0.0005) and keeps small typed
        // values such as 0.004 readable after commit instead of collapsing them to 0.
        int decimals = System.Math.Max(4, System.Math.Max(
            DecimalPlaces(min), System.Math.Max(DecimalPlaces(max), DecimalPlaces(initial))));
        decimals = System.Math.Min(decimals, 6);
        return "0." + new string('#', decimals);
    }

    private static int DecimalPlaces(float value)
    {
        if (!float.IsFinite(value)) return 2;
        decimal scaled = (decimal)System.Math.Round((double)value, 6);
        if (scaled < 0) scaled = -scaled;
        int places = 0;
        while (places < 6 && scaled != decimal.Truncate(scaled))
        {
            scaled *= 10;
            places++;
        }
        return places;
    }

    /// <summary>
    /// Builds a ranged integer field. The box shares the slider's limits and the slider snaps
    /// to whole numbers, so both controls edit the same value.
    /// </summary>
    private static Grid CreateIntegerRangeEditor(int initialVal, int min, int max,
        Action<int> onValueChanged)
    {
        if (min > max) (min, max) = (max, min);
        int shown = System.Math.Clamp(initialVal, min, max);
        Slider slider = CreateIntegerSlider(shown, min, max, _ => { });
        NumericUpDown box = CreateIntegerNumericBox(shown, _ => { }, false, min, max,
            clipValueToMinMax: true, resetInvalidTextToZero: false);
        WireRangeBoxCommit(box, slider);
        LinkSliderAndBox(slider, box, value => onValueChanged((int)System.Math.Round(value)));
        return BuildSliderRow(slider, box);
    }

    /// <summary>
    /// Keeps a range slider and its number box in step in both directions. A syncing guard stops
    /// the mirroring event while the other control updates, so values cannot bounce. The text
    /// subscription covers text that clamps to the value the box already shows (or a non-canonical
    /// spelling): NumericUpDown may raise no ValueChanged, yet the edit still has to reach the
    /// live component.
    /// </summary>
    private static void LinkSliderAndBox(Slider slider, NumericUpDown box, Action<double> onValueChanged)
    {
        bool syncing = false;

        void ApplyFromSlider()
        {
            if (syncing) return;
            syncing = true;
            try
            {
                double value = slider.Value;
                if (box.Value is not decimal current || (double)current != value)
                    box.Value = (decimal)value;
                onValueChanged(value);
            }
            finally { syncing = false; }
        }

        void ApplyFromBox(double value)
        {
            if (syncing) return;
            syncing = true;
            try
            {
                if (slider.Value != value) slider.Value = value;
                onValueChanged(value);
            }
            finally { syncing = false; }
        }

        slider.ValueChanged += (_, _) =>
        {
            ApplyFromSlider();
        };
        box.ValueChanged += (_, _) =>
        {
            if (box.Value is not decimal typed) return;
            ApplyFromBox((double)typed);
        };
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property != NumericUpDown.TextProperty || syncing) return;
            // The initial Value -> Text sync (and any other canonical refresh) must not count
            // as an edit: a loaded value that was already clamped for display (for example
            // 1.02 in a [0,1] field) has to survive until the user actually changes the text.
            if (box.Value is decimal shown &&
                string.Equals(box.Text, FormatBoxValue(box, shown), StringComparison.Ordinal))
                return;
            if (!TryReadBoxValue(box, out double typed, out double value)) return;
            _ = typed;
            // ValueChanged has already run when the number actually changed (it applies
            // through ApplyFromBox above). Re-applying the same value is a no-op in
            // ApplyFieldEdit, while the case where the box was already at the clamp still
            // needs this path to write the typed value through to the component.
            if (slider.Value != value) slider.Value = value;
            else onValueChanged(value);
        };
    }

    /// <summary>
    /// Reads a number box's typed text and clamps it to its Minimum/Maximum. Returns false for
    /// blank or partial input so a half-typed number does not move the field.
    /// </summary>
    private static bool TryReadBoxValue(NumericUpDown box, out double typed, out double value)
    {
        typed = 0;
        value = 0;
        if (string.IsNullOrWhiteSpace(box.Text)) return false;
        if (!decimal.TryParse(box.Text, box.ParsingNumberStyle,
                box.NumberFormat ?? CultureInfo.CurrentCulture.NumberFormat, out decimal parsed))
            return false;
        double minimum = (double)box.Minimum;
        double maximum = (double)box.Maximum;
        if (minimum > maximum) (minimum, maximum) = (maximum, minimum);
        typed = (double)parsed;
        value = System.Math.Clamp(typed, minimum, maximum);
        return true;
    }

    private static string FormatBoxValue(NumericUpDown box, decimal value) =>
        value.ToString(box.FormatString, box.NumberFormat ?? CultureInfo.CurrentCulture.NumberFormat);

    /// <summary>
    /// Finishes a range-box edit on Enter or focus loss. A cleared box returns to the slider's
    /// value instead of zero (which can be outside the range, for example a minimum of 0.02),
    /// and Enter rewrites text clipped on the way in (for example 999 -> 10): Avalonia's
    /// NumericUpDown only forces that text refresh on focus loss, not on Enter.
    /// </summary>
    private static void WireRangeBoxCommit(NumericUpDown box, Slider slider)
    {
        void Restore()
        {
            if (!string.IsNullOrWhiteSpace(box.Text)) return;
            decimal previous = (decimal)slider.Value;
            if (box.Value != previous) box.Value = previous;
            string formatted = FormatBoxValue(box, previous);
            if (!string.Equals(box.Text, formatted, StringComparison.Ordinal))
                box.Text = formatted;
        }

        void RefreshClampedText()
        {
            if (box.Value is not decimal value) return;
            if (!TryReadBoxValue(box, out double typed, out _)) return;
            // In-range text needs no rewrite; formatting it here would feed a rounded value
            // back through NumericUpDown and lose precision (for example 0.004 -> "0").
            double minimum = (double)box.Minimum;
            double maximum = (double)box.Maximum;
            if (minimum > maximum) (minimum, maximum) = (maximum, minimum);
            if (typed >= minimum && typed <= maximum) return;
            string formatted = FormatBoxValue(box, value);
            if (!string.Equals(box.Text, formatted, StringComparison.Ordinal))
                box.Text = formatted;
        }

        box.LostFocus += (_, _) => Restore();
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            Restore();
            RefreshClampedText();
        };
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

    private static Control CreateAssetRefEditor(World? world, FieldInfo field, IComponent component,
        uint entityId)
    {
        object? fieldValue = field.GetValue(component);
        if (fieldValue == null) return new TextBlock { Text = "Error" };

        AssetType expectedType = GetExpectedTypeFromField(field, fieldValue);
        string currentId = GetAssetId(fieldValue);
        AssetMetadata? currentMeta = string.IsNullOrEmpty(currentId) ? null : AssetDatabase.GetAssetMetadataByID(currentId);
        string currentName = currentMeta != null ? Path.GetFileNameWithoutExtension(currentMeta.FileName) : (string.IsNullOrEmpty(currentId) ? "None" : "Missing");

        TextBlock assetRefButtonText = new() { Text = currentName, Classes = { "props-asset-ref-text" } };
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
            Classes = { "props-asset-ref" },
            Background = EditorColor.FromRGB(17, 17, 17),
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
            SetAssetValue(world, field, component, asset.ID, entityId);
            UpdateAssetDisplay(asset);
            PropertiesRefreshSystem.OnFieldChanged(world, entityId, component.GetType().FullName);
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
                SetAssetValue(world, field, component, asset?.ID, entityId);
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

    private static void SetAssetValue(World? world, FieldInfo field, IComponent component,
        string? assetId, uint entityId)
    {
        Type fieldType = field.FieldType;
        if (fieldType.IsGenericType && fieldType.GetGenericTypeDefinition() == typeof(AssetRef<>))
            ApplyFieldEdit(world, entityId, component, field, Activator.CreateInstance(fieldType, assetId ?? string.Empty));
        else if (fieldType == typeof(AssetRef))
        {
            object? current = field.GetValue(component);
            AssetType expectedType = current != null ? (AssetType)(fieldType.GetProperty("ExpectedType")?.GetValue(current) ?? AssetType.None) : AssetType.None;
            ApplyFieldEdit(world, entityId, component, field, Activator.CreateInstance(fieldType, assetId ?? string.Empty, expectedType));
        }
    }

    #endregion
    #region assetDisplay

    /// <summary>
    /// Adds a property row with label and value to a panel.
    /// </summary>
    private static void AddPropertyRow(StackPanel panel, string label, string value)
    {
        DockPanel row = new() { Classes = { "props-row" } };
        TextBlock labelBlock = new() { Text = label + ":", Classes = { "props-row-label" } };
        DockPanel.SetDock(labelBlock, Dock.Left);
        TextBlock valueBlock = new() { Text = value, Classes = { "props-row-value" },
            TextWrapping = TextWrapping.Wrap };
        DockPanel.SetDock(valueBlock, Dock.Left);

        // For long values like GUID, make them selectable
        if (label == "GUID")
        {
            SelectableTextBlock selectableValue = new() { Text = value, Classes = { "props-row-value" },
                TextWrapping = TextWrapping.Wrap };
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
        DockPanel row = new() { Classes = { "props-row" } };
        TextBlock labelBlock = new() { Text = "Path:", Classes = { "props-row-label" } };
        DockPanel.SetDock(labelBlock, Dock.Left);
        bool canOpen = !string.IsNullOrEmpty(fullPath) && File.Exists(fullPath);
        TextBlock linkBlock = new()
        {
            Text = relativePath,
            Classes = { "props-row-value" },
            Foreground = canOpen ? EditorColor.FromRGB(100, 180, 255) : Brushes.White,
            TextDecorations = canOpen ? TextDecorations.Underline : null,
            Cursor = canOpen ? new Cursor(StandardCursorType.Hand) : Cursor.Default,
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
            Classes = { "props-texture-preview" },
        };
        Image image = new Image // Create image control
        {
            Source = bitmap,
            Classes = { "props-texture-image" },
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
    /// Adds a rendered DSDF model preview to the asset panel. Right-clicking the image
    /// opens the same borderless full-screen preview used by textures.
    /// </summary>
    private void AddDsdfPreview(StackPanel panel, Bitmap bitmap, AssetMetadata metadata)
    {
        Border previewBorder = new()
        {
            Classes = { "props-dsdf-preview" },
        };
        Image image = new()
        {
            Source = bitmap,
            Classes = { "props-dsdf-image" },
        };
        ToolTip.SetTip(image,
            $"{Path.GetFileName(metadata.FileName)}\nDSDF model preview\n" +
            "Right-click to open the full preview");
        previewBorder.PointerPressed += (_, e) =>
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
            AssetDatabase.SaveAll();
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
            Classes = { "props-section-heading" },
        });

        StackPanel settingsPanel = new() { Margin = new Thickness(0, 0, 0, 8) };

        // Sampling
        DockPanel samplingRow = new() { Classes = { "props-row" } };
        TextBlock samplingLabel = new() { Text = "Sampling:", Classes = { "props-row-label" } };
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
        DockPanel texTypeRow = new() { Classes = { "props-row" } };
        TextBlock texTypeLabel = new() { Text = "Texture Type:", Classes = { "props-row-label" } };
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
        DockPanel layoutRow = new() { Classes = { "props-row" } };
        TextBlock layoutLabel = new() { Text = "Cubemap Layout:", Classes = { "props-row-label" } };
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
        DockPanel mipRow = new() { Classes = { "props-row" } };
        TextBlock mipLabel = new() { Text = "Max Mipmap:", Classes = { "props-row-label" } };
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
    /// Opens the full source of a script asset in a resizable, syntax-coloured window.
    /// The popup is owned by the editor window (not modal) so the inspector stays usable.
    /// </summary>
    private void OpenSourcePreviewWindow(ScriptAsset script, AssetMetadata metadata)
    {
        if (string.IsNullOrEmpty(script.SourceCode)) return;

        try
        {
            Window? owner = TopLevel.GetTopLevel(this) as Window;
            SourcePreviewWindow preview = new(script.SourceCode, metadata.FileName, owner);
            if (owner != null) preview.Show(owner);
            else preview.Show();
        }
        catch (Exception ex)
        {
            Debug.Error($"Failed to open source preview: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Adds a compilation-info panel to a selected script asset: which assembly it
    /// belongs to, whether it's currently part of the compiled manifest, any
    /// diagnostics reported for it by the last compile pass, and a source preview.
    /// </summary>
    private void AddScriptCompilationPanel(
        StackPanel panel, AssetMetadata metadata, ScriptAsset? script)
    {
        panel.Children.Add(new TextBlock
        {
            Text = "Script Compilation",
            Classes = { "props-section-heading" },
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

        DockPanel manifestRow = new() { Classes = { "props-row" } };
        TextBlock manifestLabel = new() { Text = "In Manifest:", Classes = { "props-row-label" } };
        DockPanel.SetDock(manifestLabel, Dock.Left);
        TextBlock manifestValue = new()
        {
            Text = inManifest ? "Yes" : "No",
            Classes = { "props-row-value" },
            Foreground = inManifest
                ? new SolidColorBrush(Color.FromRgb(76, 175, 80))
                : Brushes.Gray,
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
                Classes = { "props-status-banner" },
                BorderBrush = new SolidColorBrush(statusColor),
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
                        Classes = { "props-diagnostic" },
                        BorderBrush = new SolidColorBrush(diagColor),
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

            List<Inline> previewInlines = ScriptSyntaxHighlighter.CreateInlines(preview);
            if (lines.Length > MaxLines)
            {
                previewInlines.Add(new Run($"\n\n... ({lines.Length - MaxLines} more lines)")
                {
                    Foreground = ScriptSyntaxHighlighter.CommentBrush,
                });
            }

            SelectableTextBlock sourceText = new()
            {
                Classes = { "props-mono-text" },
                Foreground = ScriptSyntaxHighlighter.DefaultBrush,
            };
            foreach (Inline inline in previewInlines) sourceText.Inlines?.Add(inline);

            ScrollViewer sourceScroll = new()
            {
                Content = sourceText,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                MaxHeight = 320,
            };

            Button expandButton = new()
            {
                Content = new MaterialIcon
                {
                    Kind = MaterialIconKind.OpenInNew,
                    Width = 14,
                    Height = 14,
                    VerticalAlignment = VerticalAlignment.Center,
                },
                Classes = { "editor-tool-button", "icon" },
                Background = Brushes.Transparent,
                Padding = new Thickness(2),
                Margin = new Thickness(0, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTip.SetTip(expandButton, "Open the full source in a larger window");
            AutomationProperties.SetName(expandButton, "Open source in a larger window");
            expandButton.Click += (_, _) => OpenSourcePreviewWindow(script, metadata);

            // Keyed on the script's ID so each script remembers its own expanded
            // state across selection changes
            string stateKey = $"SourcePreview_{metadata.ID}";
            panel.Children.Add(BuildCollapsibleSection(
                "Source Preview",
                sourceScroll,
                stateKey,
                defaultExpanded: false,
                headerAction: expandButton));
        }

        // Actions
        StackPanel actions = new() { Classes = { "props-actions" }, Margin = new Thickness(0, 6, 0, 4) };

        Button recompileButton = new()
        {
            Content = "Recompile Project",
            Classes = { "props-asset-action" },
            Background = EditorColor.FromRGB(40, 60, 80),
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
    /// Wraps content in a collapsible section: a header row with a chevron and title
    /// that toggles the content's visibility. An optional action control is placed at
    /// the right edge of the header. State is persisted in the same static dictionary
    /// used by <see cref="BuildCard"/>, keyed on <paramref name="stateKey"/> so it
    /// survives panel rebuilds.
    /// </summary>
    private static StackPanel BuildCollapsibleSection(
        string title,
        Control content,
        string stateKey,
        bool defaultExpanded = false,
        Control? headerAction = null)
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
            Classes = { "props-section-header" },
            CornerRadius = expanded
                ? new CornerRadius(4, 4, 0, 0)
                : new CornerRadius(4, 4, 4, 4),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        MaterialIcon chevron = new()
        {
            Kind = expanded ? MaterialIconKind.ChevronDown : MaterialIconKind.ChevronRight,
            Classes = { "props-section-icon" },
            Margin = new Thickness(0, 0, 4, 0),
        };
        TextBlock titleText = new()
        {
            Text = title,
            Classes = { "props-section-title" },
        };
        headerBorder.Child = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { chevron, titleText },
        };

        // The action lives beside (not inside) the clickable header, so pressing it
        // does not also collapse or expand the section.
        Grid headerHost = new();
        headerHost.Children.Add(headerBorder);
        if (headerAction != null)
        {
            headerHost.Children.Add(new Border
            {
                Background = Brushes.Transparent,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0),
                Child = headerAction,
            });
        }

        Border contentBorder = new()
        {
            Classes = { "props-section-body" },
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
        return new StackPanel { Children = { headerHost, contentBorder } };
    }

    #endregion

    private static void ApplyTooltip(Control control, FieldInfo field)
    {
        TooltipAttribute? tooltipAttr = field.GetCustomAttribute<TooltipAttribute>();
        if (tooltipAttr == null) return;

        // Long field descriptions used to run off the edge of the popup because a
        // horizontal StackPanel measures its children with unlimited width, so the
        // text never wrapped. A DockPanel gives the text the remaining width under a
        // fixed ceiling, and TextWrapping breaks it into readable lines.
        TextBlock tooltipText = new()
        {
            Text = tooltipAttr.Tooltip,
            FontSize = 11,
            Foreground = Brushes.White,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 318,
        };
        MaterialIcon icon = new()
        {
            Kind = MaterialIconKind.InformationOutline,
            Width = 14,
            Height = 14,
            Foreground = EditorColor.FromRGB(148, 148, 148),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 4, 0),
        };
        DockPanel tooltipContent = new()
        {
            Margin = new Thickness(2),
            MaxWidth = 340,
            Children =
            {
                icon,
                tooltipText,
            },
        };
        DockPanel.SetDock(icon, Dock.Left);
        ToolTip.SetTip(control, tooltipContent);
        ToolTip.SetPlacement(control, PlacementMode.Top);
        ToolTip.SetShowDelay(control, 400);
        ToolTip.SetVerticalOffset(control, 4);
    }

    [GeneratedRegex(@"(\p{Ll})(\p{Lu})")]
    private static partial Regex FormattedFieldRegex();
}
