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
using Avalonia.Layout;
using Avalonia.Media;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DivisionEngine.Editor.Windowing
{
    /// <summary>
    /// Renders a dock layout tree into ordinary grids and tab controls. Existing tab
    /// group views are reused when the tree is restructured, so moving a group (or
    /// docking another group next to it) does not recreate the window contents.
    /// </summary>
    public sealed class DockHost : UserControl, IDisposable
    {
        // The layout slot and visible line stay at one pixel. The splitter control is
        // wider than its slot so the grab target is comfortable; a template paints the
        // line in the middle of that transparent band.
        private const double SplitterThickness = 1;
        private const double SplitterHitThickness = 9;
        private const string SplitterHoverClass = "splitter-hovered";
        private static readonly IBrush SplitterBrush = EditorColor.FromRGB(68, 68, 68);
        private static readonly IBrush SplitterHoverBrush = EditorColor.FromRGB(76, 76, 76);

        private readonly Grid treeRoot = new();
        private readonly Dictionary<DockGroupNode, DockGroupView> groupViews = [];
        private readonly Dictionary<DockNode, (Grid Grid, int Index, bool Horizontal)> cells = [];

        private DockSurface? surface;
        private DockLayout? layout;
        private DockNode? node;
        private DockGroupNode? maximizedGroup;
        private bool disposed;

        /// <summary>Creates an empty dock host; call <see cref="Attach"/> to show a layout.</summary>
        public DockHost()
        {
            MinWidth = 0;
            MinHeight = 0;
            HorizontalAlignment = HorizontalAlignment.Stretch;
            VerticalAlignment = VerticalAlignment.Stretch;

            Grid container = new();
            container.Children.Add(treeRoot);
            Adorner = new DockDropAdorner
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            container.Children.Add(Adorner);
            Content = container;
        }

        /// <summary>The five-zone drop compass rendered above the tab groups.</summary>
        public DockDropAdorner Adorner { get; }

        /// <summary>The node rendered by this host.</summary>
        public DockNode? Node => node;

        /// <summary>The tab group currently filling this surface, or null in the normal tree.</summary>
        public DockGroupNode? MaximizedGroup => maximizedGroup;

        /// <summary>The surface this host belongs to.</summary>
        public DockSurface? Surface => surface;

        /// <summary>Binds the host to a surface and starts rendering the layout root.</summary>
        public void Attach(DockSurface dockSurface)
        {
            if (disposed) return;

            layout?.StructureChanged -= OnStructureChanged;
            surface = dockSurface;
            layout = dockSurface.Layout;
            layout.StructureChanged += OnStructureChanged;
            maximizedGroup = null;
            node = dockSurface.Floating?.Group ?? layout.Root;
            Rebuild(null);
        }

        private void OnStructureChanged(DockStructureChange change)
        {
            if (disposed || surface == null || layout == null) return;

            // Any structural change to the groups this host displays returns it to the
            // normal split tree. Changes in another window's surface leave a maximized
            // group alone.
            bool rebuild = ShouldRebuild(change);
            if (rebuild) maximizedGroup = null;

            node = surface.Floating?.Group ?? layout.Root;

            if (!rebuild) return;
            Rebuild(change);
        }

        private bool ShouldRebuild(DockStructureChange change)
        {
            if (node == null) return true;
            if (change.Kind == DockStructureChangeKind.Reset) return true;

            // Only rebuild when the change touches something this host displays. A
            // floating window elsewhere in the workspace must not force the main dock
            // to rebuild (which would recreate its visible window views).
            if (change.Split != null && node.Contains(change.Split)) return true;
            if (change.Group != null && groupViews.ContainsKey(change.Group)) return true;
            if (change.Group != null && node.Contains(change.Group)) return true;
            return false;
        }

        private void Rebuild(DockStructureChange? change)
        {
            // Detach the old visual tree first: group views may move to a new parent in
            // the rebuilt tree and a control cannot have two visual parents. Clearing the
            // root only detaches the outer grid, so each cached group view must also be
            // removed from the nested grid that directly owns it.
            foreach (DockGroupView view in groupViews.Values)
            {
                if (view.Parent is Panel panel) panel.Children.Remove(view);
            }
            treeRoot.Children.Clear();
            cells.Clear();

            if (node == null)
            {
                maximizedGroup = null;
                Adorner.Hide();
                return;
            }

            // A maximized group that is no longer part of this tree (closed, moved to a
            // floating window, or replaced by a layout reset) falls back to the normal tree.
            if (maximizedGroup != null && !node.Groups.Contains(maximizedGroup))
                maximizedGroup = null;

            Control visual = maximizedGroup != null
                ? GetOrCreateGroupView(maximizedGroup)
                : BuildView(node);
            treeRoot.Children.Add(visual);

            HashSet<DockGroupNode> usedGroups = [.. node.Groups];
            foreach (KeyValuePair<DockGroupNode, DockGroupView> pair in groupViews.ToList())
            {
                if (usedGroups.Contains(pair.Key)) continue;
                pair.Value.Dispose();
                groupViews.Remove(pair.Key);
            }

            // Maximize state and "can maximize" depend on the tree just built, so refresh
            // every cached view (hidden groups included) after a rebuild.
            foreach (DockGroupView view in groupViews.Values) view.RefreshChrome();

            if (change == null || change.Kind != DockStructureChangeKind.SplitInserted) return;

            if (change.Group != null && groupViews.TryGetValue(change.Group, out DockGroupView? newView))
                DockAnimations.FadeIn(newView, 0, 1, 150);

            if (change.Split != null && change.Child != null &&
                cells.TryGetValue(change.Child, out (Grid Grid, int Index, bool Horizontal) cell))
            {
                DockAnimations.GrowCell(cell.Grid, cell.Index, cell.Horizontal, change.Child.Size);
            }
        }

        private Control BuildView(DockNode current)
        {
            if (current is DockGroupNode group)
                return GetOrCreateGroupView(group);

            return BuildSplitView((DockSplitNode)current);
        }

        private DockGroupView GetOrCreateGroupView(DockGroupNode group)
        {
            if (groupViews.TryGetValue(group, out DockGroupView? view)) return view;
            if (surface == null) throw new InvalidOperationException("DockHost is not attached to a surface.");

            view = new DockGroupView(surface, group);
            groupViews[group] = view;
            return view;
        }

        private Control BuildSplitView(DockSplitNode split)
        {
            bool horizontal = split.Orientation == Orientation.Horizontal;
            Grid grid = new()
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };

            for (int i = 0; i < split.Children.Count; i++)
            {
                if (i > 0)
                {
                    int splitterIndex = i * 2 - 1;
                    GridSplitter splitter = CreateDockSplitter(split, grid, horizontal);
                    if (horizontal) Grid.SetColumn(splitter, splitterIndex);
                    else Grid.SetRow(splitter, splitterIndex);
                    grid.Children.Add(splitter);
                }

                DockNode child = split.Children[i];
                Control childView = BuildView(child);

                if (horizontal)
                {
                    grid.ColumnDefinitions.Add(new ColumnDefinition
                    {
                        Width = child.Size.ToGridLength(),
                        MinWidth = 60,
                    });
                    Grid.SetColumn(childView, i * 2);
                }
                else
                {
                    grid.RowDefinitions.Add(new RowDefinition
                    {
                        Height = child.Size.ToGridLength(),
                        MinHeight = 40,
                    });
                    Grid.SetRow(childView, i * 2);
                }

                grid.Children.Add(childView);
                cells[child] = (grid, i * 2, horizontal);
            }

            return grid;
        }

        /// <summary>
        /// Creates a splitter for the gap between two docked tab groups. The grid slot
        /// is one pixel, but the control itself is a wider transparent band with a
        /// one-pixel line centred over the slot, giving a large grab target without
        /// changing the visible separator width or reflowing the panels.
        /// </summary>
        private GridSplitter CreateDockSplitter(DockSplitNode split, Grid grid, bool horizontal)
        {
            if (horizontal)
            {
                grid.ColumnDefinitions.Add(
                    new ColumnDefinition(new GridLength(SplitterThickness, GridUnitType.Pixel)));
            }
            else
            {
                grid.RowDefinitions.Add(
                    new RowDefinition(new GridLength(SplitterThickness, GridUnitType.Pixel)));
            }

            GridSplitter splitter = new()
            {
                ResizeDirection = horizontal ? GridResizeDirection.Columns : GridResizeDirection.Rows,
                ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                Background = SplitterBrush,
                HorizontalAlignment = horizontal ? HorizontalAlignment.Center : HorizontalAlignment.Stretch,
                VerticalAlignment = horizontal ? VerticalAlignment.Stretch : VerticalAlignment.Center,
                Width = horizontal ? SplitterHitThickness : double.NaN,
                Height = horizontal ? double.NaN : SplitterHitThickness,
                Cursor = new Cursor(horizontal ? StandardCursorType.SizeWestEast : StandardCursorType.SizeNorthSouth),
            };
            splitter.Classes.Add(horizontal ? "dock-splitter-columns" : "dock-splitter-rows");

            // The transparent band overhangs both neighbouring panels, so keep it above
            // them; otherwise clicks near the separator would go to the wrong control.
            splitter.ZIndex = 1;

            bool dragging = false;

            void ApplyHover(bool hover)
            {
                if (hover)
                {
                    if (!splitter.Classes.Contains(SplitterHoverClass))
                        splitter.Classes.Add(SplitterHoverClass);
                }
                else
                {
                    splitter.Classes.Remove(SplitterHoverClass);
                }

                splitter.Background = hover ? SplitterHoverBrush : SplitterBrush;
            }

            splitter.PointerEntered += (_, _) => ApplyHover(true);
            splitter.PointerExited += (_, _) =>
            {
                if (!dragging) ApplyHover(false);
            };
            splitter.DragStarted += (_, _) =>
            {
                // Keep the line lit for the whole drag; the pointer commonly leaves the
                // visible line while resizing.
                dragging = true;
                ApplyHover(true);
            };
            splitter.DragCompleted += (_, _) =>
            {
                dragging = false;
                ApplyHover(splitter.IsPointerOver);
                CommitSplitSizes(split, grid, horizontal);
            };

            return splitter;
        }

        private void CommitSplitSizes(DockSplitNode split, Grid grid, bool horizontal)
        {
            if (layout == null) return;

            List<DockSize> sizes = [];
            for (int i = 0; i < split.Children.Count; i++)
            {
                GridLength length = horizontal
                    ? grid.ColumnDefinitions[i * 2].Width
                    : grid.RowDefinitions[i * 2].Height;
                sizes.Add(length.IsAbsolute ? DockSize.Pixels(length.Value) : DockSize.Star(length.Value));
            }
            layout.CommitSplitSizes(split, sizes);
        }

        /// <summary>True when this host currently displays the given group.</summary>
        public bool ContainsGroup(DockGroupNode group) =>
            groupViews.TryGetValue(group, out DockGroupView? view) && view.Parent != null;

        /// <summary>True when the group is the one currently filling this surface.</summary>
        public bool IsMaximized(DockGroupNode group) => ReferenceEquals(maximizedGroup, group);

        /// <summary>
        /// True when maximizing this group would show anything new: the surface must have
        /// more than one tab group. Floating windows host one group, so they do not offer it.
        /// </summary>
        public bool CanMaximize(DockGroupNode group) =>
            node != null && node.Groups.Count() > 1 && node.Groups.Contains(group);

        /// <summary>
        /// Maximizes the group to fill this surface, or restores the normal split tree when
        /// it is already maximized.
        /// </summary>
        public void ToggleMaximize(DockGroupNode group)
        {
            if (disposed || surface == null || node == null) return;
            if (!node.Groups.Contains(group)) return;

            bool restore = IsMaximized(group);
            if (!restore && !CanMaximize(group)) return;

            maximizedGroup = restore ? null : group;
            Adorner.Hide();
            Rebuild(null);
            surface.Activate();
        }

        /// <summary>
        /// Restores the normal tree when <paramref name="group"/> is hidden behind a
        /// maximized group. Used when a window is opened or focused programmatically.
        /// </summary>
        public void RevealGroup(DockGroupNode group)
        {
            if (disposed || node == null) return;
            if (!node.Groups.Contains(group)) return;
            if (maximizedGroup == null || ReferenceEquals(maximizedGroup, group)) return;

            maximizedGroup = null;
            Rebuild(null);
        }

        /// <summary>Finds the tab group under a screen point.</summary>
        public DockGroupNode? GroupAtScreenPoint(PixelPoint screenPoint)
        {
            try
            {
                Point local = this.PointToClient(screenPoint);
                return GroupAt(local);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Finds the tab group under a host-relative point.</summary>
        public DockGroupNode? GroupAt(Point point)
        {
            foreach (KeyValuePair<DockGroupNode, DockGroupView> pair in groupViews)
            {
                if (pair.Value.Parent == null) continue;
                Point? origin = pair.Value.TranslatePoint(new Point(0, 0), this);
                if (origin == null) continue;
                if (new Rect(origin.Value, pair.Value.Bounds.Size).Contains(point)) return pair.Key;
            }
            return null;
        }

        /// <summary>Gets a group's bounds in host coordinates.</summary>
        public Rect GetGroupBounds(DockGroupNode group)
        {
            if (!groupViews.TryGetValue(group, out DockGroupView? view)) return default;
            Point? origin = view.TranslatePoint(new Point(0, 0), this);
            return origin == null ? default : new Rect(origin.Value, view.Bounds.Size);
        }

        /// <summary>Height of a group's tab header strip.</summary>
        public double GetTabStripHeight(DockGroupNode group)
        {
            if (!groupViews.TryGetValue(group, out DockGroupView? view)) return 28;
            return view.TabStripHeight;
        }

        /// <summary>Gets the realized tab header bounds of a group in host coordinates.</summary>
        public List<Rect> GetTabHeaderBounds(DockGroupNode group)
        {
            List<Rect> bounds = [];
            if (!groupViews.TryGetValue(group, out DockGroupView? view)) return bounds;

            foreach (Control header in view.TabHeaders)
            {
                Point? origin = header.TranslatePoint(new Point(0, 0), this);
                if (origin == null) continue;
                bounds.Add(new Rect(origin.Value, header.Bounds.Size));
            }
            return bounds;
        }

        /// <summary>Shows the docking compass over a target group.</summary>
        public void ShowDropTarget(DockGroupNode group, DockZone zone, int insertionIndex)
        {
            Rect bounds = GetGroupBounds(group);
            double header = GetTabStripHeight(group);
            double? insertionX = null;

            if (zone == DockZone.Center)
            {
                List<Rect> headers = GetTabHeaderBounds(group);
                if (headers.Count > 0)
                {
                    insertionX = insertionIndex >= headers.Count
                        ? headers[^1].X + headers[^1].Width
                        : headers[Math.Clamp(insertionIndex, 0, headers.Count)].X;
                }
            }

            Adorner.Show(bounds, zone, insertionX, header);
        }

        /// <summary>Hides the docking compass.</summary>
        public void HideDropTarget() => Adorner.Hide();

        /// <inheritdoc/>
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            maximizedGroup = null;
            layout?.StructureChanged -= OnStructureChanged;
            foreach (DockGroupView view in groupViews.Values) view.Dispose();
            groupViews.Clear();
            cells.Clear();
            treeRoot.Children.Clear();
            Content = null;
        }
    }
}
