//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DivisionEngine.Editor.ViewModels;
using Material.Icons;
using Material.Icons.Avalonia;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;

namespace DivisionEngine.Editor.Windowing
{
    /// <summary>
    /// One tab group in the docking system: an integrated tab strip with the open windows
    /// plus the group chrome (add window and maximize/minimize), the selected window's
    /// content, and the drag source logic that starts a docking drag. Instances are cached
    /// by the dock host and moved with their group when the layout is restructured.
    /// </summary>
    public sealed class DockGroupView : UserControl, IDisposable
    {
        private const double HeaderHeight = 28;

        private static readonly SolidColorBrush HeaderBrush = EditorColor.FromRGB(20, 20, 20);
        private static readonly SolidColorBrush ActiveTabBrush = EditorColor.FromRGB(34, 34, 34);
        private static readonly SolidColorBrush DimTabTextBrush = EditorColor.FromRGB(148, 148, 148);
        private static readonly SolidColorBrush DimTabIconBrush = EditorColor.FromRGB(108, 108, 108);
        private static readonly SolidColorBrush BrightTabIconBrush = EditorColor.FromRGB(222, 222, 222);

        private static readonly LinearGradientBrush AccentBrush = new()
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0, 0, 198, 210), 0),
                new GradientStop(Color.FromArgb(225, 0, 206, 218), 0.5),
                new GradientStop(Color.FromArgb(0, 0, 198, 210), 1),
            },
        };

        private static readonly LinearGradientBrush TabSheenBrush = new()
        {
            StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(24, 255, 255, 255), 0),
                new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.72),
            },
        };

        private readonly DockSurface surface;
        private readonly Border header;
        private readonly StackPanel tabStrip;
        private readonly ScrollViewer tabScroller;
        private readonly Canvas ghostLayer;
        private readonly List<TabHeaderView> tabHeaders = [];
        private readonly List<Control> tabHeaderControls = [];
        private readonly ContentControl contentHost;
        private readonly Border emptyState;
        private readonly Button addButton;
        private readonly Button maximizeButton;
        private readonly Button closeEmptyButton;
        private readonly MaterialIcon maximizeIcon;

        private EditorWindowViewModel? pressedTab;
        private TabHeaderView? pressedHeader;
        private IPointer? dragPointer;
        private PixelPoint pressScreen;
        private bool isDragging;
        private bool hasBuilt;
        private bool disposed;

        /// <summary>Creates the view for a tab group.</summary>
        public DockGroupView(DockSurface surface, DockGroupNode group)
        {
            this.surface = surface;
            Group = group;

            MinWidth = 60;
            MinHeight = 40;
            ClipToBounds = true;

            Grid root = new()
            {
                RowDefinitions = new RowDefinitions
                {
                    new RowDefinition(new GridLength(HeaderHeight)),
                    new RowDefinition(GridLength.Star),
                },
            };

            header = new Border
            {
                Background = HeaderBrush,
                Height = HeaderHeight,
            };

            Grid headerLayout = new()
            {
                ColumnDefinitions = new ColumnDefinitions
                {
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Auto),
                },
            };

            tabStrip = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Stretch,
            };

            tabScroller = new ScrollViewer
            {
                Content = tabStrip,
                // Hidden (not Disabled) keeps the header scrollable for narrow groups
                // without drawing a scrollbar over the tab labels.
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            tabScroller.PointerWheelChanged += OnTabStripWheel;
            headerLayout.Children.Add(tabScroller);

            // Removed tab headers are reparented here so they can dissolve while the
            // remaining tabs slide into place.
            ghostLayer = new Canvas
            {
                IsHitTestVisible = false,
                ClipToBounds = true,
            };
            Grid.SetColumn(ghostLayer, 0);
            headerLayout.Children.Add(ghostLayer);

            Border chrome = new()
            {
                Background = HeaderBrush,
                BorderBrush = EditorColor.FromRGB(17, 17, 17),
                BorderThickness = new Thickness(1, 0, 0, 0),
                Padding = new Thickness(2),
                VerticalAlignment = VerticalAlignment.Stretch,
            };

            StackPanel chromeButtons = new()
            {
                Orientation = Orientation.Horizontal,
                Spacing = 1,
                VerticalAlignment = VerticalAlignment.Center,
            };

            addButton = CreateChromeButton(MaterialIconKind.Plus,
                "Add a window to this tab group", out _);
            addButton.Flyout = CreateAddFlyout();

            maximizeButton = CreateChromeButton(MaterialIconKind.WindowMaximize,
                "Maximize tab group", out maximizeIcon);
            maximizeButton.Click += (_, _) => ToggleMaximize();

            closeEmptyButton = CreateChromeButton(MaterialIconKind.Close,
                "Close empty tab group", out _);
            closeEmptyButton.Click += (_, _) => CloseEmptyGroup();

            chromeButtons.Children.Add(addButton);
            chromeButtons.Children.Add(maximizeButton);
            chromeButtons.Children.Add(closeEmptyButton);
            chrome.Child = chromeButtons;
            Grid.SetColumn(chrome, 1);
            headerLayout.Children.Add(chrome);
            header.Child = headerLayout;
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            contentHost = new ContentControl
            {
                Content = group.SelectedTab,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            Border content = new()
            {
                Background = ActiveTabBrush,
                Child = contentHost,
            };
            Grid.SetRow(content, 1);
            root.Children.Add(content);

            emptyState = new Border
            {
                Name = "EmptyGroupOverlay",
                Background = EditorColor.FromRGB(27, 27, 27),
                IsHitTestVisible = false,
                IsVisible = group.Tabs.Count == 0,
                Child = new TextBlock
                {
                    Text = "Empty tab group\nDrag a tab here or use +",
                    FontSize = 11,
                    Foreground = EditorColor.FromRGB(120, 120, 120),
                    TextAlignment = TextAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            Grid.SetRow(emptyState, 1);
            root.Children.Add(emptyState);

            Content = root;

            // Pointer handlers live on the group view rather than the tab headers: once a
            // drag starts, the group view captures the pointer and captured events are
            // routed to the capture target (and its ancestors), not to its children.
            AddHandler(PointerPressedEvent, OnTabPointerPressed, RoutingStrategies.Tunnel);
            AddHandler(PointerMovedEvent, OnTabPointerMoved, RoutingStrategies.Tunnel);
            AddHandler(PointerReleasedEvent, OnTabPointerReleased, RoutingStrategies.Tunnel);
            AddHandler(ContextRequestedEvent, OnTabContextRequested, RoutingStrategies.Tunnel);
            // PointerCaptureLost is a Direct routed event in Avalonia; a Tunnel handler
            // would never run and a lost capture would leak the drag session/ghost.
            AddHandler(PointerCaptureLostEvent, OnPointerCaptureLost, RoutingStrategies.Direct);

            group.Tabs.CollectionChanged += OnTabsChanged;
            group.PropertyChanged += OnGroupPropertyChanged;

            BuildTabHeaders();
            RefreshChrome();
        }

        /// <summary>The model group rendered by this view.</summary>
        public DockGroupNode Group { get; }

        /// <summary>The realized tab header controls, in tab order.</summary>
        public IReadOnlyList<Control> TabHeaders => tabHeaderControls;

        /// <summary>Height of the tab strip row, used for drop-target geometry.</summary>
        public double TabStripHeight => header.Bounds.Height > 0 ? header.Bounds.Height : HeaderHeight;

        /// <summary>
        /// Refreshes the add/maximize chrome after the host's tree or maximize state changes.
        /// A single-group surface (a floating window) has nothing to maximize, so the
        /// maximize button is hidden there.
        /// </summary>
        public void RefreshChrome()
        {
            if (disposed) return;

            bool maximized = surface.Host.IsMaximized(Group);
            maximizeButton.IsVisible = surface.Host.CanMaximize(Group);
            maximizeIcon.Kind = maximized ? MaterialIconKind.WindowMinimize : MaterialIconKind.WindowMaximize;
            ToolTip.SetTip(maximizeButton, maximized
                ? "Minimize tab group and restore the layout"
                : "Maximize tab group");
            closeEmptyButton.IsVisible = surface.CanCloseEmptyGroup(Group);
        }

        private void ToggleMaximize()
        {
            if (disposed) return;
            surface.Host.ToggleMaximize(Group);
        }

        private void CloseEmptyGroup()
        {
            if (disposed || Group.Tabs.Count > 0) return;
            surface.CloseEmptyGroup(Group);
        }

        private static Button CreateChromeButton(MaterialIconKind kind, string tooltip, out MaterialIcon icon)
        {
            icon = new MaterialIcon
            {
                Kind = kind,
                Width = 12,
                Height = 12,
                Foreground = EditorColor.FromRGB(200, 200, 200),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            Button button = new()
            {
                Content = icon,
                Width = 24,
                Height = 22,
                Padding = new Thickness(0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(3),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            button.Classes.Add("dock-chrome-button");
            ToolTip.SetTip(button, tooltip);
            return button;
        }

        #region tab headers

        private void BuildTabHeaders()
        {
            tabHeaders.Clear();
            tabHeaderControls.Clear();
            tabStrip.Children.Clear();

            foreach (EditorWindowViewModel tab in Group.Tabs)
            {
                TabHeaderView headerView = CreateTabHeader(tab);
                tabHeaders.Add(headerView);
                tabHeaderControls.Add(headerView.Container);
                tabStrip.Children.Add(headerView.Container);
            }

            contentHost.Content = Group.SelectedTab;
            UpdateTabVisuals();
            ScrollSelectedIntoView();

            // The live tab content fades in when the strip changes; the very first build
            // stays instant so opening the editor does not flash every window.
            if (hasBuilt && Group.SelectedTab != null)
                DockAnimations.FadeIn(contentHost, 0.58, 1, 170);
            hasBuilt = true;
        }

        private void OnTabStripWheel(object? sender, PointerWheelEventArgs e)
        {
            if (Math.Abs(e.Delta.Y) < 0.001) return;

            double maxOffset = Math.Max(0, tabStrip.Bounds.Width - tabScroller.Bounds.Width);
            double offset = Math.Clamp(tabScroller.Offset.X - e.Delta.Y * 48, 0, maxOffset);
            tabScroller.Offset = new Vector(offset, 0);
            e.Handled = true;
        }

        private void ScrollSelectedIntoView()
        {
            EditorWindowViewModel? tab = Group.SelectedTab;
            if (tab == null) return;

            // Headers are recreated and laid out asynchronously; wait for the layout pass
            // so BringIntoView has real bounds to work with.
            Dispatcher.UIThread.Post(() =>
            {
                if (disposed) return;
                TabHeaderView? selected = tabHeaders.FirstOrDefault(
                    headerView => ReferenceEquals(headerView.Tab, tab));
                selected?.Container.BringIntoView();
            }, DispatcherPriority.Background);
        }

        private TabHeaderView CreateTabHeader(EditorWindowViewModel tab)
        {
            MaterialIcon icon = new()
            {
                Width = 12,
                Height = 12,
                Foreground = DimTabIconBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
            };
            icon.Bind(MaterialIcon.KindProperty, new Binding(nameof(EditorWindowViewModel.Icon)) { Source = tab });
            icon.Transitions = new Transitions
            {
                new BrushTransition
                {
                    Property = ForegroundProperty,
                    Duration = TimeSpan.FromMilliseconds(180),
                    Easing = new CubicEaseOut(),
                },
            };

            TextBlock title = new()
            {
                FontSize = 13,
                Foreground = DimTabTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            title.Bind(TextBlock.TextProperty, new Binding(nameof(EditorWindowViewModel.Title)) { Source = tab });
            title.Transitions = new Transitions
            {
                new BrushTransition
                {
                    Property = TextBlock.ForegroundProperty,
                    Duration = TimeSpan.FromMilliseconds(180),
                    Easing = new CubicEaseOut(),
                },
            };

            StackPanel label = new()
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(11, 0, 11, 0),
            };
            label.Children.Add(icon);
            label.Children.Add(title);

            // A small lock badge distinguishes pinned Properties tabs from inspectors
            // that still follow the editor selection.
            if (tab is PropertiesWindowViewModel)
            {
                MaterialIcon lockBadge = new()
                {
                    Kind = MaterialIconKind.Lock,
                    Width = 10,
                    Height = 10,
                    Margin = new Thickness(6, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = EditorColor.FromRGB(120, 225, 230),
                };
                lockBadge.Bind(Visual.IsVisibleProperty,
                    new Binding(nameof(PropertiesWindowViewModel.IsLocked)) { Source = tab });
                label.Children.Add(lockBadge);
            }

            // A very soft top sheen and a cyan light seam give the active tab the
            // luminous, SDF-like surface without interrupting the blend into content.
            Border sheen = new()
            {
                Background = TabSheenBrush,
                Opacity = 0,
                IsHitTestVisible = false,
            };
            sheen.Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(240),
                    Easing = new CubicEaseOut(),
                },
            };

            Border accent = new()
            {
                Height = 2,
                Margin = new Thickness(10, 0, 10, 0),
                Background = AccentBrush,
                CornerRadius = new CornerRadius(0),
                VerticalAlignment = VerticalAlignment.Top,
                Opacity = 0,
                IsHitTestVisible = false,
            };
            accent.Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(210),
                    Easing = new CubicEaseOut(),
                },
            };

            Grid layout = new();
            layout.Children.Add(sheen);
            layout.Children.Add(label);
            layout.Children.Add(accent);

            Border container = new()
            {
                Tag = tab,
                Height = HeaderHeight,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                ClipToBounds = true,
                Child = layout,
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            container.Transitions = new Transitions
            {
                new BrushTransition
                {
                    Property = Border.BackgroundProperty,
                    Duration = TimeSpan.FromMilliseconds(190),
                    Easing = new CubicEaseOut(),
                },
                new DoubleTransition
                {
                    Property = OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(90),
                    Easing = new CubicEaseOut(),
                },
            };

            // A tab must not react visually to hover: the strip stays completely still
            // under the pointer, which avoids the flicker a hover tint used to cause.

            TabHeaderView headerView = new(tab, container, accent, sheen, title, icon);
            container.LayoutUpdated += (_, _) =>
            {
                Rect bounds = container.Bounds;
                if (bounds.Width > 0 && bounds.Height > 0) headerView.LastBounds = bounds;
            };
            return headerView;
        }

        private void UpdateTabVisuals()
        {
            foreach (TabHeaderView headerView in tabHeaders)
            {
                bool selected = ReferenceEquals(headerView.Tab, Group.SelectedTab);
                headerView.Container.Background = selected ? ActiveTabBrush : Brushes.Transparent;
                headerView.Accent.Opacity = selected ? 0.9 : 0;
                headerView.Sheen.Opacity = selected ? 1 : 0;
                headerView.Title.Foreground = selected ? Brushes.White : DimTabTextBrush;
                headerView.Icon.Foreground = selected ? BrightTabIconBrush : DimTabIconBrush;
            }
        }

        private void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.Action == NotifyCollectionChangedAction.Remove && e.OldItems is { Count: > 0 })
                AnimateRemovedTab(e.OldStartingIndex);

            BuildTabHeaders();
            emptyState.IsVisible = Group.Tabs.Count == 0;
            RefreshChrome();
        }

        /// <summary>
        /// Keeps a copy of a removed tab in the header overlay for a moment so it can
        /// collapse and fade while the remaining tabs slide into place.
        /// </summary>
        private void AnimateRemovedTab(int oldIndex)
        {
            if (oldIndex < 0 || oldIndex >= tabHeaders.Count) return;

            TabHeaderView removed = tabHeaders[oldIndex];
            Border ghost = removed.Container;
            // The collection change can detach the header before this event runs, which
            // clears its live Bounds; fall back to the last laid-out bounds.
            Rect bounds = ghost.Bounds;
            if (bounds.Width <= 0 || bounds.Height <= 0) bounds = removed.LastBounds;
            Point? stripOrigin = tabStrip.TranslatePoint(new Point(0, 0), ghostLayer);
            if (stripOrigin == null || bounds.Width <= 0 || bounds.Height <= 0) return;

            double left = stripOrigin.Value.X + bounds.X;
            double top = stripOrigin.Value.Y + bounds.Y;

            if (ghost.Parent is Panel parent) parent.Children.Remove(ghost);
            ghost.Transitions = new Transitions();
            ghost.Width = bounds.Width;
            ghost.Height = bounds.Height;
            ghost.ClipToBounds = true;
            ghost.Opacity = 1;
            ghost.IsHitTestVisible = false;
            ghost.Background = EditorColor.FromRGB(32, 32, 32);
            ghost.BorderBrush = Brushes.Transparent;
            removed.Accent.Opacity = 0;
            removed.Sheen.Opacity = 0;

            Canvas.SetLeft(ghost, left);
            Canvas.SetTop(ghost, top);
            ghostLayer.Children.Add(ghost);

            DockAnimations.CollapseTab(ghost, () =>
            {
                if (ReferenceEquals(ghost.Parent, ghostLayer)) ghostLayer.Children.Remove(ghost);
            });
        }

        private void OnGroupPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(DockGroupNode.SelectedTab)) return;
            contentHost.Content = Group.SelectedTab;
            UpdateTabVisuals();
            ScrollSelectedIntoView();

            if (hasBuilt && Group.SelectedTab != null)
                DockAnimations.FadeIn(contentHost, 0.68, 1, 160);
        }

        private TabHeaderView? FindTabHeader(Control? source)
        {
            for (Control? control = source; control != null; control = control.Parent as Control)
            {
                if (control is Border border && border.Tag is EditorWindowViewModel)
                {
                    foreach (TabHeaderView headerView in tabHeaders)
                    {
                        if (ReferenceEquals(headerView.Container, border)) return headerView;
                    }
                }
            }
            return null;
        }

        private sealed class TabHeaderView
        {
            public TabHeaderView(EditorWindowViewModel tab, Border container, Border accent,
                Border sheen, TextBlock title, MaterialIcon icon)
            {
                Tab = tab;
                Container = container;
                Accent = accent;
                Sheen = sheen;
                Title = title;
                Icon = icon;
            }

            public EditorWindowViewModel Tab { get; }

            public Border Container { get; }

            public Border Accent { get; }

            public Border Sheen { get; }

            public TextBlock Title { get; }

            public MaterialIcon Icon { get; }

            public Rect LastBounds { get; set; }
        }

        #endregion

        #region add window flyout

        private Flyout CreateAddFlyout()
        {
            Flyout flyout = new()
            {
                Placement = PlacementMode.Bottom,
                ShowMode = FlyoutShowMode.TransientWithDismissOnPointerMoveAway,
            };

            StackPanel stackPanel = new();
            foreach (EditorWindowCatalogEntry entry in EditorWindowCatalog.ForZone(Group.Zone))
            {
                stackPanel.Children.Add(CreateWindowRow(entry, flyout));
            }

            if (stackPanel.Children.Count == 0)
            {
                stackPanel.Children.Add(new TextBlock
                {
                    Text = "No windows available",
                    FontSize = 11,
                    Foreground = EditorColor.FromRGB(150, 150, 150),
                    Margin = new Thickness(10, 6),
                });
            }

            flyout.Content = stackPanel;
            return flyout;
        }

        private StackPanel CreateWindowRow(EditorWindowCatalogEntry entry, Flyout flyout)
        {
            StackPanel row = new()
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0),
                Background = EditorColor.FromRGB(24, 24, 24),
            };

            MaterialIcon icon = new()
            {
                Kind = entry.Icon,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0),
                Padding = new Thickness(12, 4, 6, 4),
                CornerRadius = new CornerRadius(0),
                Foreground = EditorColor.FromRGB(200, 200, 200),
            };
            TextBlock label = new()
            {
                Text = entry.Title,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0),
                Padding = new Thickness(12, 4),
                Foreground = EditorColor.FromRGB(200, 200, 200),
            };
            row.Children.Add(icon);
            row.Children.Add(label);

            row.PointerPressed += (_, _) =>
            {
                if (EditorWindowCatalog.Create(entry.ViewModelType) is { } viewModel)
                    surface.AddWindowToGroup(viewModel, Group);
                flyout.Hide();
            };
            row.PointerEntered += (_, _) => row.Background = EditorColor.FromRGB(10, 10, 10);
            row.PointerExited += (_, _) => row.Background = EditorColor.FromRGB(24, 24, 24);
            return row;
        }

        #endregion

        #region tab context menu

        private void OnTabContextRequested(object? sender, ContextRequestedEventArgs e)
        {
            ResetDragState();
            if (FindTabHeader(e.Source as Control) is not TabHeaderView header) return;

            CreateTabContextMenu(header.Tab).Open(header.Container);
            e.Handled = true;
        }

        private ContextMenu CreateTabContextMenu(EditorWindowViewModel viewModel)
        {
            ContextMenu menu = EditorMenus.Create();

            menu.Items.Add(MenuItemFor("Close", () => surface.CloseTab(viewModel)));
            MenuItem duplicate = MenuItemFor("Duplicate Tab", () => surface.DuplicateTab(viewModel));
            menu.Items.Add(duplicate);
            menu.Items.Add(new Separator());

            if (surface.IsFloating)
            {
                menu.Items.Add(MenuItemFor("Dock Tab", () => surface.DockTab(viewModel)));
            }
            else
            {
                menu.Items.Add(MenuItemFor("Float Tab", () => surface.FloatTab(viewModel)));

                MenuItem moveToNewGroup = new()
                {
                    Header = "Move to New Group",
                    Foreground = Brushes.White,
                };
                moveToNewGroup.Items.Add(MenuItemFor("Left", () => surface.MoveTabToNewGroup(viewModel, DockZone.Left)));
                moveToNewGroup.Items.Add(MenuItemFor("Right", () => surface.MoveTabToNewGroup(viewModel, DockZone.Right)));
                moveToNewGroup.Items.Add(MenuItemFor("Above", () => surface.MoveTabToNewGroup(viewModel, DockZone.Top)));
                moveToNewGroup.Items.Add(MenuItemFor("Below", () => surface.MoveTabToNewGroup(viewModel, DockZone.Bottom)));
                menu.Items.Add(moveToNewGroup);
            }

            menu.Items.Add(new Separator());
            menu.Items.Add(MenuItemFor("Close Tab Group", () => surface.CloseGroup(Group)));
            return menu;
        }

        private static MenuItem MenuItemFor(string header, Action action)
        {
            MenuItem item = new()
            {
                Header = header,
                Foreground = Brushes.White,
            };
            item.Click += (_, _) => action();
            return item;
        }

        #endregion

        #region tab dragging

        private void OnTabPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (disposed) return;

            // A right/middle press (or any other button) ends any stale left-press state
            // left behind by a release that happened outside this view.
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                ResetDragState();
                return;
            }
            if (e.Source is not Control source) return;

            TabHeaderView? headerView = FindTabHeader(source);
            if (headerView == null) return;

            ResetDragState();
            pressedTab = headerView.Tab;
            pressedHeader = headerView;
            headerView.Container.Opacity = 0.82;
            dragPointer = e.Pointer;
            pressScreen = SafePointToScreen(e.GetPosition(this));
            isDragging = false;
        }

        private void OnTabPointerMoved(object? sender, PointerEventArgs e)
        {
            if (disposed || pressedTab == null || dragPointer == null) return;

            // If the button was released while the pointer was outside this view we never
            // saw the release. Do not turn the next ordinary mouse move into a drag.
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                ResetDragState();
                return;
            }

            PixelPoint screen = SafePointToScreen(e.GetPosition(this));
            if (!isDragging)
            {
                int dx = Math.Abs(screen.X - pressScreen.X);
                int dy = Math.Abs(screen.Y - pressScreen.Y);
                if (dx < 8 && dy < 8) return;

                isDragging = true;
                dragPointer.Capture(this);
                DockDragSession.Start(surface, Group, pressedTab, screen);
            }

            DockDragSession.Current?.Update(screen);
            e.Handled = true;
        }

        private void OnTabPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            if (disposed) return;

            if (isDragging)
            {
                PixelPoint screen = SafePointToScreen(e.GetPosition(this));
                DockDragSession? session = DockDragSession.Current;
                IPointer? pointer = dragPointer;

                // Mark the drag finished before releasing capture: releasing it raises
                // PointerCaptureLost, whose handler must not cancel the session we are
                // about to complete.
                ResetDragState();
                pointer?.Capture(null);
                session?.Complete(screen);
                e.Handled = true;
                return;
            }

            EditorWindowViewModel? clicked = pressedTab;
            ResetDragState();

            if (e.InitialPressMouseButton == MouseButton.Middle &&
                FindTabHeader(e.Source as Control) is TabHeaderView middleHeader)
            {
                surface.CloseTab(middleHeader.Tab);
                e.Handled = true;
                return;
            }

            // Plain left click selects the tab, replacing the selection behaviour the
            // stock TabControl used to provide.
            if (clicked != null && Group.Tabs.Contains(clicked))
                Group.SelectedTab = clicked;
        }

        private void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
        {
            if (!isDragging) return;
            DockDragSession.Current?.Cancel();
            ResetDragState();
        }

        private void ResetDragState()
        {
            pressedHeader?.Container.Opacity = 1;
            pressedHeader = null;

            pressedTab = null;
            dragPointer = null;
            isDragging = false;
        }

        private PixelPoint SafePointToScreen(Point point)
        {
            try
            {
                return this.PointToScreen(point);
            }
            catch
            {
                return new PixelPoint((int)point.X, (int)point.Y);
            }
        }

        #endregion

        /// <inheritdoc/>
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;

            Group.Tabs.CollectionChanged -= OnTabsChanged;
            Group.PropertyChanged -= OnGroupPropertyChanged;

            // Do not clear the model's selection. Detach the visual tree without mutating
            // the layout, so closing the editor cannot write a null selection back into
            // the project data while it is being saved.
            tabStrip.Children.Clear();
            tabHeaders.Clear();
            tabHeaderControls.Clear();
            ghostLayer.Children.Clear();
            Content = null;
        }
    }
}
