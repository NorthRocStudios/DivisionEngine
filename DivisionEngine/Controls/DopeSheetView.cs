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
using Avalonia.Media;
using DivisionEngine.Animations;
using Material.Icons;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Math = System.Math;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Dope sheet for the clip selected in the timeline: one row per animated channel, with
    /// key diamonds on the shared timeline time axis so they line up under the clip above.
    /// </summary>
    /// <remarks>
    /// Edits are grouped through the window's <see cref="AnimationEditSession"/> exactly like
    /// the timeline's clip gestures. Value curves themselves are edited in the Curves tab, which
    /// hosts the existing <see cref="CurveCanvas"/>; this control is for timing and selection.
    /// </remarks>
    public sealed class DopeSheetView : Control
    {
        private const double ColumnHeaderHeight = 20;
        private const double GroupRowHeight = 22;
        private const double ChannelRowHeight = 18;
        private const double KeyRadius = 4;

        private static readonly Typeface LabelTypeface = new(FontFamily.Default);
        private static readonly Cursor DefaultCursor = new(StandardCursorType.Arrow);
        private static readonly Cursor LeftRightCursor = new(StandardCursorType.SizeWestEast);
        private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

        private static readonly IBrush BackgroundBrush = EditorPalette.Brush("Div.Timeline.DopeBackground", "#111111");
        private static readonly IBrush HeaderBrush = EditorPalette.Brush("Div.Timeline.HeaderBackground", "#1A1A1A");
        private static readonly IBrush HeaderTextBrush = EditorPalette.Brush("Div.Timeline.RulerText", "#9A9A9A");
        private static readonly IBrush RowBrush = EditorPalette.Brush("Div.Timeline.Lane", "#141414");
        private static readonly IBrush RowAlternateBrush = EditorPalette.Brush("Div.Timeline.LaneAlternate", "#171717");
        private static readonly IBrush GroupRowBrush = EditorPalette.Brush("Div.Timeline.GroupRow", "#1D1D1D");
        private static readonly IBrush SelectedRowBrush = EditorPalette.Brush("Div.Timeline.RowSelected", "#25313A");
        private static readonly IBrush TextBrush = EditorPalette.Brush("Div.Timeline.DopeText", "#D6D6D6");
        private static readonly IBrush TextDimBrush = EditorPalette.Brush("Div.Timeline.TrackMuted", "#7A7A7A");
        private static readonly IBrush KeyBrush = EditorPalette.Brush("Div.Timeline.Key", "#D8D8D8");
        private static readonly IBrush KeySelectedBrush = EditorPalette.Brush("Div.Timeline.KeySelected", "#FFC654");
        private static readonly IBrush KeyBorderBrush = EditorPalette.Brush("Div.Timeline.ClipBorder", "#0A0A0A");
        private static readonly IBrush GridBrush = EditorPalette.Brush("Div.Timeline.LaneGrid", "#242424");
        private static readonly IBrush PlayheadBrush = EditorPalette.Brush("Div.Timeline.Playhead", "#D96C4F");
        private static readonly IBrush OutOfRangeBrush = EditorPalette.Brush("Div.Timeline.OutOfRange", "#66000000");
        private static readonly IBrush EmptyTextBrush = EditorPalette.Brush("Div.Timeline.EmptyText", "#8A8A8A");
        private static readonly IBrush SeparatorBrush = EditorPalette.Brush("Div.Border.Subtle", "#222222");
        private static readonly IBrush KeyGlowBrush = new SolidColorBrush(Color.FromArgb(48, 255, 198, 84));

        private readonly List<Row> rows = [];
        private readonly HashSet<string> collapsedProperties = [];
        private readonly HashSet<KeyRef> selectedKeys = [];
        private readonly HashSet<KeyRef> dragSelection = [];
        private readonly Dictionary<AnimationChannel, MathUtilities.Curve> dragCurves = [];

        private AnimationSequence? sequence;
        private AnimationClip? clip;
        private AnimationTrack? track;
        private World? world;
        private double scrollY;
        private int hoveredRow = -1;
        private KeyRef? hoveredKey;
        private bool draggingKeys;
        private Point dragStartPoint;
        private float dragStartTime;
        private AnimationProperty? selectedProperty;
        private AnimationChannel? selectedChannel;

        /// <summary>Creates an empty dope sheet.</summary>
        public DopeSheetView()
        {
            ClipToBounds = true;
            Focusable = true;
            Cursor = DefaultCursor;
            SizeChanged += (_, _) =>
            {
                RebuildRows();
                InvalidateVisual();
            };
        }

        private readonly record struct KeyRef(AnimationChannel Channel, int Index);

        private sealed class Row
        {
            public bool IsGroup;
            public AnimationProperty Property = null!;
            public AnimationChannel? Channel;
            public string Label = string.Empty;
            public double Y;
            public double Height;
        }

        /// <summary>Occurs after keys were edited and the undo entry was pushed.</summary>
        public event Action? ContentChanged;

        /// <summary>Occurs when the selected row/channel changes.</summary>
        public event Action? SelectionChanged;

        /// <summary>Occurs when the user asks to edit a channel's curve in the Curves tab.</summary>
        public event Action<AnimationProperty, AnimationChannel>? CurveRequested;

        /// <summary>Occurs when a hint should be shown in the status strip.</summary>
        public event Action<string>? StatusMessage;

        /// <summary>Occurs when the selected keys need repainting.</summary>
        public event Action? ViewChanged;

        /// <summary>Shared horizontal zoom/scroll mapping.</summary>
        public AnimationTimelineState? State { get; set; }

        /// <summary>Undo grouping supplied by the window.</summary>
        public AnimationEditSession? EditSession { get; set; }

        /// <summary>Clip being edited, or null.</summary>
        public AnimationClip? ActiveClip => clip;

        /// <summary>Track that owns the edited clip.</summary>
        public AnimationTrack? Track => track;

        /// <summary>Currently selected property row, or null.</summary>
        public AnimationProperty? SelectedProperty => selectedProperty;

        /// <summary>Currently selected channel row, or null.</summary>
        public AnimationChannel? SelectedChannel => selectedChannel;

        /// <summary>World the sequence animates, used to read scene values when keying.</summary>
        public World? World
        {
            get => world;
            set => world = value;
        }

        /// <summary>Binds the clip whose keys are edited.</summary>
        /// <param name="newClip">Clip to edit, or null.</param>
        /// <param name="ownerTrack">Track that owns the clip.</param>
        public void SetClip(AnimationClip? newClip, AnimationTrack? ownerTrack)
        {
            clip = newClip;
            track = ownerTrack;
            selectedKeys.Clear();
            dragSelection.Clear();
            selectedProperty = null;
            selectedChannel = null;
            scrollY = 0;
            RebuildRows();
            SelectionChanged?.Invoke();
            InvalidateVisual();
        }

        /// <summary>Binds the sequence whose playhead and range are drawn.</summary>
        /// <param name="target">Sequence to draw, or null.</param>
        public void SetSequence(AnimationSequence? target)
        {
            sequence = target;
            InvalidateVisual();
        }

        /// <summary>Repaints after an undo/redo and drops selection entries that no longer exist.</summary>
        public void RefreshAfterUndo()
        {
            selectedKeys.Clear();
            dragSelection.Clear();
            RebuildRows();
            SelectionChanged?.Invoke();
            InvalidateVisual();
        }

        /// <summary>Repaints after the playhead moved.</summary>
        public void RefreshPlayhead() => InvalidateVisual();

        /// <summary>Re-reads the clip's property rows after a structural edit.</summary>
        public void RebuildRows()
        {
            rows.Clear();
            if (clip == null) return;

            double y = ColumnHeaderHeight;
            foreach (AnimationProperty property in clip.Properties)
            {
                bool collapsed = collapsedProperties.Contains(PropertyKey(property));
                rows.Add(new Row
                {
                    IsGroup = true,
                    Property = property,
                    Label = $"{AnimationFieldCatalog.GetComponentDisplayName(
                        AnimationFieldCatalog.ResolveComponentType(property.ComponentType) ?? typeof(object))}  ·  {property.DisplayName}",
                    Y = y,
                    Height = GroupRowHeight,
                });
                y += GroupRowHeight;

                if (collapsed) continue;
                foreach (AnimationChannel channel in property.Channels)
                {
                    rows.Add(new Row
                    {
                        IsGroup = false,
                        Property = property,
                        Channel = channel,
                        Label = channel.DisplayName,
                        Y = y,
                        Height = ChannelRowHeight,
                    });
                    y += ChannelRowHeight;
                }
            }
        }

        /// <summary>
        /// Keys the selected row, property or every property in the clip at the playhead.
        /// </summary>
        /// <returns>Number of properties keyed.</returns>
        public int KeySelected()
        {
            if (clip == null || track == null || sequence == null) return 0;
            if (!EnsureTrackUnlocked()) return 0;
            World? targetWorld = world ?? AnimationWorkspace.ResolveWorld(sequence);
            if (targetWorld == null || track.BoundEntityId is not { } entityId) return 0;

            List<AnimationProperty> targets = [];
            if (selectedProperty != null) targets.Add(selectedProperty);
            else targets.AddRange(clip.Properties);
            if (targets.Count == 0)
            {
                StatusMessage?.Invoke("Nothing to key yet: right-click a track and use Animate Property.");
                return 0;
            }

            BeginEdit();
            int keyed = 0;
            foreach (AnimationProperty property in targets)
            {
                if (!AnimationBinder.TryGetComponent(targetWorld, entityId, property, out IComponent? component) ||
                    component == null) continue;
                if (AnimationBinder.KeyProperty(clip, property, component, sequence.Playhead)) keyed++;
            }
            CommitEdit(keyed == 1 ? "Key property" : $"Key {keyed} properties");
            StatusMessage?.Invoke(keyed == 0
                ? "No keys written: the bound entity is missing its component."
                : $"Keyed {keyed} propert{(keyed == 1 ? "y" : "ies")} at {sequence.FormatTime(sequence.Playhead)}.");
            return keyed;
        }

        /// <summary>Adds a key at the playhead to every selected channel or property.</summary>
        /// <returns>True when at least one key was added.</returns>
        public bool AddKeyAtPlayhead()
        {
            if (sequence == null) return false;
            return AddKeyAtSequenceTime(sequence.Playhead);
        }

        /// <summary>Adds a key at a sequence time to the selected channel, property or every channel in the clip.</summary>
        /// <param name="sequenceTime">Sequence time of the new key.</param>
        /// <returns>True when at least one key was added.</returns>
        public bool AddKeyAtSequenceTime(float sequenceTime)
        {
            if (clip == null || sequence == null) return false;
            if (!EnsureTrackUnlocked()) return false;
            List<(AnimationProperty Property, AnimationChannel Channel)> targets = [];
            if (selectedChannel != null && selectedProperty != null)
            {
                targets.Add((selectedProperty, selectedChannel));
            }
            else if (selectedProperty != null)
            {
                foreach (AnimationChannel channel in selectedProperty.Channels)
                    targets.Add((selectedProperty, channel));
            }
            else
            {
                foreach (AnimationProperty property in clip.Properties)
                    foreach (AnimationChannel channel in property.Channels)
                        targets.Add((property, channel));
            }
            if (targets.Count == 0) return false;

            float localTime = clip.ToLocalTime(sequenceTime);
            BeginEdit();
            foreach ((AnimationProperty property, AnimationChannel channel) in targets)
            {
                float value = channel.Curve.Length > 0
                    ? channel.Curve.Evaluate(localTime)
                    : GetSceneValue(property, channel);
                AnimationBinder.AddKey(channel.Curve, localTime, value);
            }
            CommitEdit("Add key");
            InvalidateVisual();
            return true;
        }

        /// <summary>Deletes the selected keys as one undoable action.</summary>
        public void DeleteSelectedKeys()
        {
            if (selectedKeys.Count == 0) return;
            if (!EnsureTrackUnlocked()) return;
            BeginEdit();
            foreach (IGrouping<AnimationChannel, KeyRef> group in selectedKeys.GroupBy(key => key.Channel))
            {
                int[] indices = [.. group.Select(key => key.Index).OrderByDescending(index => index)];
                foreach (int index in indices)
                    if (index >= 0 && index < group.Key.Curve.Length) group.Key.Curve.RemoveKey(index);
            }
            selectedKeys.Clear();
            dragSelection.Clear();
            CommitEdit("Delete keys");
            InvalidateVisual();
        }

        /// <summary>Moves the selected keys by whole frames.</summary>
        /// <param name="frames">Frame delta; negative moves earlier.</param>
        public void NudgeSelectedKeys(int frames)
        {
            if (selectedKeys.Count == 0 || sequence == null) return;
            if (!EnsureTrackUnlocked()) return;
            float delta = frames * sequence.FrameDuration;
            BeginEdit();
            foreach (IGrouping<AnimationChannel, KeyRef> group in selectedKeys.GroupBy(key => key.Channel))
            {
                List<MathUtilities.CurveKey> keys = [];
                int[] indices = [.. group.Select(key => key.Index).OrderByDescending(index => index)];
                float[] newTimes = [.. group.Select(key => Math.Max(0f, group.Key.Curve[key.Index].time + delta))];
                HashSet<int> moving = [.. group.Select(key => key.Index)];
                for (int i = 0; i < group.Key.Curve.Length; i++)
                {
                    if (moving.Contains(i)) continue;
                    keys.Add(group.Key.Curve[i]);
                }
                List<MathUtilities.CurveKey> moved = [];
                foreach (MathUtilities.CurveKey key in group.Select(key => group.Key.Curve[key.Index]))
                {
                    MathUtilities.CurveKey copy = key;
                    copy.time = Math.Max(0f, copy.time + delta);
                    moved.Add(copy);
                }
                keys.AddRange(moved);
                group.Key.Curve.SetKeys(keys);
            }
            selectedKeys.Clear();
            dragSelection.Clear();
            CommitEdit("Nudge keys");
            RebuildRows();
            InvalidateVisual();
        }

        /// <summary>Begins an undo group for a key gesture.</summary>
        public void BeginEdit() => EditSession?.Begin();

        /// <summary>Commits the current undo group.</summary>
        /// <param name="description">Undo description.</param>
        public void CommitEdit(string description)
        {
            if (EditSession?.Commit(description) == true) ContentChanged?.Invoke();
            ViewChanged?.Invoke();
        }

        /// <inheritdoc />
        public override void Render(DrawingContext context)
        {
            base.Render(context);
            Rect bounds = new(Bounds.Size);
            context.FillRectangle(BackgroundBrush, bounds);

            double left = AnimationTimelineState.HeaderWidth;
            context.FillRectangle(HeaderBrush, new Rect(0, 0, left, bounds.Height));
            context.DrawLine(new Pen(SeparatorBrush, 1), new Point(left - 1, 0), new Point(left - 1, bounds.Height));

            FormattedText channelHeader = FormatText("KEY CHANNELS", 9, HeaderTextBrush);
            context.DrawText(channelHeader, new Point(10, 4));
            FormattedText valueHeader = FormatText("VALUE", 9, HeaderTextBrush);
            context.DrawText(valueHeader, new Point(left - 10 - valueHeader.Width, 4));
            FormattedText timeHeader = sequence == null
                ? FormatText(string.Empty, 9, HeaderTextBrush)
                : FormatText(sequence.FormatTime(sequence.Playhead), 9, HeaderTextBrush);
            context.DrawText(timeHeader, new Point(left + 8, 4));
            context.DrawLine(new Pen(SeparatorBrush, 1), new Point(0, ColumnHeaderHeight - 1),
                new Point(bounds.Width, ColumnHeaderHeight - 1));

            if (clip == null || sequence == null)
            {
                FormattedText empty = FormatText("Select a clip on the timeline to edit its keys.", 11, EmptyTextBrush);
                context.DrawText(empty, new Point(left + ((bounds.Width - left - empty.Width) * 0.5),
                    Math.Max(30, bounds.Height * 0.4)));
                return;
            }

            DrawTimeGrid(context, bounds, left);
            DrawRows(context, bounds, left);
            DrawPlayhead(context, bounds, left);
        }

        private void DrawTimeGrid(DrawingContext context, Rect bounds, double left)
        {
            double width = Math.Max(0, bounds.Width - left);
            if (width <= 1 || State == null || sequence == null) return;

            float step = ChooseTickStep();
            float first = (float)Math.Floor(State.ScrollSeconds / step) * step;
            float last = (float)(State.ScrollSeconds + State.PixelsToSeconds(width));
            Pen gridPen = new(GridBrush, 1);
            for (float time = first; time <= last + step; time += step)
            {
                double x = State.TimeToX(time);
                if (x < left || x > bounds.Width) continue;
                context.DrawLine(gridPen, new Point(x, ColumnHeaderHeight), new Point(x, bounds.Height));
            }

            // Highlight the clip's own window on the shared timeline.
            double clipStart = State.TimeToX(clip!.Start);
            double clipEnd = State.TimeToX(clip.End);
            context.FillRectangle(new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)),
                new Rect(Math.Max(left, clipStart), ColumnHeaderHeight,
                    Math.Max(0, Math.Min(bounds.Width, clipEnd) - Math.Max(left, clipStart)),
                    Math.Max(0, bounds.Height - ColumnHeaderHeight)));

            double inX = State.TimeToX(sequence.InPoint);
            double outX = State.TimeToX(sequence.OutPoint);
            double top = ColumnHeaderHeight;
            double height = Math.Max(0, bounds.Height - top);
            if (inX > left)
                context.FillRectangle(OutOfRangeBrush, new Rect(left, top, inX - left, height));
            if (outX < bounds.Width)
                context.FillRectangle(OutOfRangeBrush, new Rect(outX, top, bounds.Width - outX, height));
        }

        private void DrawRows(DrawingContext context, Rect bounds, double left)
        {
            if (State == null || clip == null || sequence == null) return;
            double top = ColumnHeaderHeight - scrollY;
            int rowIndex = 0;

            foreach (Row row in rows)
            {
                double y = top + row.Y;
                if (y + row.Height < ColumnHeaderHeight || y > bounds.Height) continue;
                bool selected = IsRowSelected(row);
                bool hovered = rowIndex == hoveredRow;

                IBrush background = selected ? SelectedRowBrush
                    : row.IsGroup ? GroupRowBrush
                    : (rowIndex % 2 == 0 ? RowBrush : RowAlternateBrush);
                context.FillRectangle(background, new Rect(0, y, bounds.Width, row.Height));
                if (hovered) context.FillRectangle(new SolidColorBrush(Color.FromArgb(16, 255, 255, 255)),
                    new Rect(left, y, Math.Max(0, bounds.Width - left), row.Height));

                if (row.IsGroup)
                {
                    bool collapsed = collapsedProperties.Contains(PropertyKey(row.Property));
                    DrawChevron(context, new Point(10, y + (row.Height * 0.5)), collapsed);
                    FormattedText label = FormatText(row.Label, 10, TextBrush, left - 40);
                    context.DrawText(label, new Point(24, y + ((row.Height - label.Height) * 0.5)));
                    int totalKeys = row.Property.Channels.Sum(channel => channel.Curve.Length);
                    FormattedText count = FormatText($"{totalKeys} keys", 9, TextDimBrush);
                    context.DrawText(count, new Point(left - 12 - count.Width, y + ((row.Height - count.Height) * 0.5)));

                    if (collapsed)
                    {
                        SortedSet<float> union = [];
                        foreach (AnimationChannel channel in row.Property.Channels)
                            for (int i = 0; i < channel.Curve.Length; i++)
                            {
                                float local = channel.Curve[i].time;
                                if (local >= clip.InPoint - 1e-4f && local <= clip.ContentEnd + 1e-4f)
                                    union.Add(clip.ToSequenceTime(local));
                            }
                        foreach (float time in union)
                            DrawKey(context, time, y + (row.Height * 0.5), false, false, 2.4);
                    }
                }
                else
                {
                    FormattedText label = FormatText(row.Label, 10,
                        selected ? TextBrush : TextDimBrush, left - 92);
                    context.DrawText(label, new Point(34, y + ((row.Height - label.Height) * 0.5)));
                    DrawChannelValue(context, row, left, y);
                    DrawChannelKeys(context, row, y);
                }

                context.DrawLine(new Pen(SeparatorBrush, 0.6), new Point(0, y + row.Height - 1),
                    new Point(bounds.Width, y + row.Height - 1));
                rowIndex++;
            }
        }

        private void DrawChannelValue(DrawingContext context, Row row, double left, double y)
        {
            if (row.Channel == null || clip == null || sequence == null) return;
            string text;
            if (row.Channel.Curve.Length == 0)
            {
                text = "-";
            }
            else
            {
                float local = clip.ToLocalTime(sequence.Playhead);
                float value = row.Channel.Curve.Evaluate(local);
                text = value.ToString("0.###", CultureInfo.InvariantCulture);
                if (row.Property.Kind == AnimationValueKind.EulerRotation && row.Property.Degrees)
                    text += "°";
            }
            FormattedText formatted = FormatText(text, 9, TextBrush);
            context.DrawText(formatted, new Point(left - 12 - formatted.Width, y + ((row.Height - formatted.Height) * 0.5)));
        }

        private void DrawChannelKeys(DrawingContext context, Row row, double y)
        {
            if (row.Channel == null || clip == null || State == null) return;
            double centreY = y + (row.Height * 0.5);
            MathUtilities.Curve curve = row.Channel.Curve;
            for (int i = 0; i < curve.Length; i++)
            {
                MathUtilities.CurveKey key = curve[i];
                float sequenceTime = clip.ToSequenceTime(key.time);
                bool outside = key.time < clip.InPoint - 1e-4f || key.time > clip.ContentEnd + 1e-4f;
                bool selected = selectedKeys.Contains(new KeyRef(row.Channel, i));
                bool hovered = hoveredKey is { } hover && ReferenceEquals(hover.Channel, row.Channel) && hover.Index == i;
                DrawKey(context, sequenceTime, centreY, selected, outside, KeyRadius, hovered);
            }
        }

        private void DrawKey(DrawingContext context, float sequenceTime, double centreY, bool selected,
            bool outside, double radius, bool hovered = false)
        {
            if (State == null) return;
            double x = State.TimeToX(sequenceTime);
            if (x < AnimationTimelineState.HeaderWidth - 4 || x > Bounds.Width + 4) return;
            if (hovered) context.DrawGeometry(KeyGlowBrush, null, Diamond(new Point(x, centreY), radius + 3));
            IBrush fill = selected ? KeySelectedBrush : outside ? TextDimBrush : KeyBrush;
            context.DrawGeometry(fill, new Pen(KeyBorderBrush, 1), Diamond(new Point(x, centreY), radius));
        }

        private void DrawPlayhead(DrawingContext context, Rect bounds, double left)
        {
            if (sequence == null || State == null) return;
            double x = State.TimeToX(sequence.Playhead);
            if (x < left || x > bounds.Width) return;
            context.DrawLine(new Pen(PlayheadBrush, 1.2), new Point(x, 0), new Point(x, bounds.Height));
        }

        private static void DrawChevron(DrawingContext context, Point centre, bool collapsed)
        {
            StreamGeometry geometry = new();
            using StreamGeometryContext shape = geometry.Open();
            if (collapsed)
            {
                shape.BeginFigure(new Point(centre.X - 2, centre.Y - 4), true);
                shape.LineTo(new Point(centre.X + 3, centre.Y));
                shape.LineTo(new Point(centre.X - 2, centre.Y + 4));
            }
            else
            {
                shape.BeginFigure(new Point(centre.X - 4, centre.Y - 2), true);
                shape.LineTo(new Point(centre.X + 4, centre.Y - 2));
                shape.LineTo(new Point(centre.X, centre.Y + 3));
            }
            shape.EndFigure(true);
            context.DrawGeometry(HeaderTextBrush, null, geometry);
        }

        private static StreamGeometry Diamond(Point centre, double radius)
        {
            StreamGeometry geometry = new();
            using StreamGeometryContext shape = geometry.Open();
            shape.BeginFigure(new Point(centre.X, centre.Y - radius), true);
            shape.LineTo(new Point(centre.X + radius, centre.Y));
            shape.LineTo(new Point(centre.X, centre.Y + radius));
            shape.LineTo(new Point(centre.X - radius, centre.Y));
            shape.EndFigure(true);
            return geometry;
        }

        // ================================ input ==================================

        /// <inheritdoc />
        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (clip == null || sequence == null) return;
            Focus();
            Point point = e.GetPosition(this);
            PointerPoint current = e.GetCurrentPoint(this);
            dragStartTime = State?.XToTime(point.X) ?? 0f;

            if (current.Properties.IsRightButtonPressed)
            {
                ShowContextMenu(point);
                e.Handled = true;
                return;
            }
            if (!current.Properties.IsLeftButtonPressed) return;

            int rowIndex = RowIndexAt(point);
            if (rowIndex < 0)
            {
                selectedKeys.Clear();
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            Row row = rows[rowIndex];
            if (row.IsGroup)
            {
                selectedProperty = row.Property;
                selectedChannel = null;
                if (e.ClickCount == 2)
                {
                    string key = PropertyKey(row.Property);
                    if (!collapsedProperties.Remove(key)) collapsedProperties.Add(key);
                    RebuildRows();
                }
                SelectionChanged?.Invoke();
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            if (row.Channel == null) return;
            selectedProperty = row.Property;
            selectedChannel = row.Channel;
            SelectionChanged?.Invoke();

            KeyRef? hit = FindKeyAt(row, point);
            bool control = (e.KeyModifiers & KeyModifiers.Control) != 0;
            if (hit is { } keyHit)
            {
                if (e.ClickCount == 2)
                {
                    CurveRequested?.Invoke(row.Property, row.Channel);
                    e.Handled = true;
                    return;
                }
                if (control)
                {
                    if (!selectedKeys.Add(keyHit)) selectedKeys.Remove(keyHit);
                }
                else if (!selectedKeys.Contains(keyHit))
                {
                    selectedKeys.Clear();
                    selectedKeys.Add(keyHit);
                }

                if (!EnsureTrackUnlocked())
                {
                    e.Handled = true;
                    InvalidateVisual();
                    return;
                }
                BeginKeyDrag(point);
                e.Pointer.Capture(this);
                e.Handled = true;
                InvalidateVisual();
                return;
            }

            if (e.ClickCount == 2)
            {
                AddKeyAtSequenceTime(State?.XToTime(point.X) ?? sequence.Playhead);
                e.Handled = true;
                return;
            }

            if (!control) selectedKeys.Clear();
            InvalidateVisual();
        }

        private void BeginKeyDrag(Point point)
        {
            if (selectedKeys.Count == 0) return;
            dragSelection.Clear();
            foreach (KeyRef key in selectedKeys) dragSelection.Add(key);
            dragCurves.Clear();
            foreach (KeyRef key in dragSelection)
            {
                if (!dragCurves.ContainsKey(key.Channel)) dragCurves[key.Channel] = key.Channel.Curve.Clone();
            }
            draggingKeys = true;
            dragStartPoint = point;
            BeginEdit();
        }

        /// <inheritdoc />
        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (clip == null || sequence == null || State == null) return;
            Point point = e.GetPosition(this);

            if (!draggingKeys)
            {
                hoveredRow = RowIndexAt(point);
                hoveredKey = hoveredRow >= 0 && hoveredRow < rows.Count && !rows[hoveredRow].IsGroup
                    ? FindKeyAt(rows[hoveredRow], point)
                    : null;
                Cursor = hoveredKey != null ? LeftRightCursor : hoveredRow >= 0 ? HandCursor : DefaultCursor;
                InvalidateVisual();
                return;
            }

            float pointerTime = State.XToTime(point.X);
            float delta = pointerTime - dragStartTime;
            if (dragSelection.Count > 0 &&
                (e.KeyModifiers & KeyModifiers.None) == KeyModifiers.None && Math.Abs(delta) > 0f)
            {
                // Snap the dragged keys to whole frames, matching the timeline ruler.
                KeyRef first = dragSelection.First();
                float reference = dragCurves.TryGetValue(first.Channel, out MathUtilities.Curve? originCurve) &&
                                  first.Index < originCurve.Length
                    ? clip.ToSequenceTime(originCurve[first.Index].time)
                    : SequenceTimeOfKey(first);
                float snappedReference = sequence.SnapToFrame(reference + delta);
                delta = snappedReference - reference;
            }

            foreach ((AnimationChannel channel, MathUtilities.Curve origin) in dragCurves)
            {
                List<MathUtilities.CurveKey> result = [];
                for (int i = 0; i < origin.Length; i++)
                {
                    bool moving = dragSelection.Any(key => ReferenceEquals(key.Channel, channel) && key.Index == i);
                    MathUtilities.CurveKey key = origin[i];
                    if (moving) key.time = Math.Max(0f, Math.Min(clip.ContentEnd, key.time + delta));
                    result.Add(key);
                }
                channel.Curve.SetKeys(result);
            }

            selectedKeys.Clear();
            foreach ((AnimationChannel channel, _) in dragCurves)
            {
                foreach (KeyRef original in dragSelection.Where(key => ReferenceEquals(key.Channel, channel)))
                {
                    float newLocal = Math.Max(0f, Math.Min(clip.ContentEnd,
                        dragCurves[channel][original.Index].time + delta));
                    int index = FindKeyIndex(channel.Curve, newLocal);
                    if (index >= 0) selectedKeys.Add(new KeyRef(channel, index));
                }
            }

            InvalidateVisual();
            e.Handled = true;
        }

        /// <inheritdoc />
        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (!draggingKeys) return;
            draggingKeys = false;
            dragSelection.Clear();
            dragCurves.Clear();
            e.Pointer.Capture(null);
            CommitEdit("Move keys");
            RebuildRows();
            InvalidateVisual();
        }

        /// <inheritdoc />
        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            if (State == null) return;
            Point point = e.GetPosition(this);
            if ((e.KeyModifiers & KeyModifiers.Control) != 0)
            {
                State.ZoomAt(point.X, e.Delta.Y > 0 ? 1.18 : 1 / 1.18);
            }
            else if ((e.KeyModifiers & KeyModifiers.Shift) != 0 || Math.Abs(e.Delta.X) > 0.001)
            {
                State.ScrollByPixels((e.Delta.X + e.Delta.Y) * 70);
            }
            else
            {
                double contentHeight = rows.Count == 0 ? 0 : rows[^1].Y + rows[^1].Height;
                double max = Math.Max(0, contentHeight - Math.Max(0, Bounds.Height - ColumnHeaderHeight));
                scrollY = Math.Clamp(scrollY - (e.Delta.Y * 48), 0, max);
                InvalidateVisual();
            }
            e.Handled = true;
        }

        /// <inheritdoc />
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            switch (e.Key)
            {
                case Key.Delete:
                case Key.Back:
                    DeleteSelectedKeys();
                    break;
                case Key.Left:
                    NudgeSelectedKeys(-1);
                    break;
                case Key.Right:
                    NudgeSelectedKeys(1);
                    break;
                case Key.Escape:
                    selectedKeys.Clear();
                    InvalidateVisual();
                    break;
                case Key.A when (e.KeyModifiers & KeyModifiers.Control) != 0:
                    AddKeyAtPlayhead();
                    break;
                default:
                    return;
            }
            e.Handled = true;
        }

        // ================================ helpers ================================

        private int RowIndexAt(Point point)
        {
            double y = point.Y - ColumnHeaderHeight + scrollY;
            for (int i = 0; i < rows.Count; i++)
            {
                Row row = rows[i];
                if (y >= row.Y && y < row.Y + row.Height) return i;
            }
            return -1;
        }

        private KeyRef? FindKeyAt(Row row, Point point)
        {
            if (row.Channel == null || clip == null || State == null) return null;
            double centreY = ColumnHeaderHeight - scrollY + row.Y + (row.Height * 0.5);
            if (Math.Abs(point.Y - centreY) > row.Height * 0.6) return null;

            MathUtilities.Curve curve = row.Channel.Curve;
            int best = -1;
            double bestDistance = 7;
            for (int i = 0; i < curve.Length; i++)
            {
                float sequenceTime = clip.ToSequenceTime(curve[i].time);
                double distance = Math.Abs(State.TimeToX(sequenceTime) - point.X);
                if (distance > bestDistance) continue;
                best = i;
                bestDistance = distance;
            }
            return best >= 0 ? new KeyRef(row.Channel, best) : null;
        }

        private void ShowContextMenu(Point point)
        {
            ContextMenu menu = EditorMenus.Create();
            bool locked = track?.Locked == true;
            void AddEdit(string header, MaterialIconKind icon, Action action, IBrush? foreground = null)
            {
                MenuItem editItem = EditorMenus.HeaderItem(header, icon, action, foreground);
                editItem.IsEnabled = !locked;
                menu.Items.Add(editItem);
            }
            int rowIndex = RowIndexAt(point);
            Row? row = rowIndex >= 0 ? rows[rowIndex] : null;
            KeyRef? hit = row != null ? FindKeyAt(row, point) : null;

            if (hit is { } key)
            {
                if (!selectedKeys.Contains(key))
                {
                    selectedKeys.Clear();
                    selectedKeys.Add(key);
                }
                selectedProperty = row!.Property;
                selectedChannel = row.Channel;
                AddEdit("Delete Keys", MaterialIconKind.Delete,
                    DeleteSelectedKeys, EditorColor.FromRGB(220, 120, 110));
                menu.Items.Add(new Separator());
                AddEdit("Smooth (Auto Tangents)", MaterialIconKind.ChartBellCurveCumulative,
                    () => SetSelectedInterpolation(InterpolationMode.Smooth));
                AddEdit("Flat", MaterialIconKind.Minus,
                    () => SetSelectedInterpolation(InterpolationMode.Flat));
                AddEdit("Linear", MaterialIconKind.ChartLine,
                    () => SetSelectedInterpolation(InterpolationMode.Linear));
                menu.Items.Add(new Separator());
                if (row.Channel != null)
                    menu.Items.Add(EditorMenus.HeaderItem("Edit Curve", MaterialIconKind.ChartLine,
                        () => CurveRequested?.Invoke(row.Property, row.Channel)));
            }
            else if (row != null)
            {
                selectedProperty = row.Property;
                selectedChannel = row.Channel;
                SelectionChanged?.Invoke();
                AddEdit("Add Key at Playhead", MaterialIconKind.KeyPlus,
                    () => AddKeyAtPlayhead());
                AddEdit("Key Current Value", MaterialIconKind.Keyboard,
                    () => KeySelected());
                menu.Items.Add(new Separator());
                AddEdit("Delete Channel", MaterialIconKind.Delete,
                    DeleteSelectedChannelRow, EditorColor.FromRGB(220, 120, 110));
                if (row.Channel != null)
                    menu.Items.Add(EditorMenus.HeaderItem("Edit Curve", MaterialIconKind.ChartLine,
                        () => CurveRequested?.Invoke(row.Property, row.Channel)));
            }
            else
            {
                AddEdit("Add Key at Playhead", MaterialIconKind.KeyPlus,
                    () => AddKeyAtPlayhead());
            }

            menu.Placement = PlacementMode.Pointer;
            menu.Open(this);
        }

        private enum InterpolationMode
        {
            Smooth,
            Flat,
            Linear,
        }

        private void SetSelectedInterpolation(InterpolationMode mode)
        {
            if (selectedKeys.Count == 0) return;
            if (!EnsureTrackUnlocked()) return;
            BeginEdit();
            foreach (IGrouping<AnimationChannel, KeyRef> group in selectedKeys.GroupBy(key => key.Channel))
            {
                MathUtilities.Curve curve = group.Key.Curve;
                foreach (KeyRef key in group)
                {
                    if (key.Index < 0 || key.Index >= curve.Length) continue;
                    MathUtilities.CurveKey value = curve[key.Index];
                    switch (mode)
                    {
                        case InterpolationMode.Flat:
                            value.inTangent = 0f;
                            value.outTangent = 0f;
                            break;
                        case InterpolationMode.Linear:
                        {
                            float previousSlope = 0f;
                            float nextSlope = 0f;
                            if (key.Index > 0)
                            {
                                MathUtilities.CurveKey previousKey = curve[key.Index - 1];
                                float span = value.time - previousKey.time;
                                if (Math.Abs(span) > 1e-5f)
                                    previousSlope = (value.value - previousKey.value) / span;
                            }
                            if (key.Index < curve.Length - 1)
                            {
                                MathUtilities.CurveKey nextKey = curve[key.Index + 1];
                                float span = nextKey.time - value.time;
                                if (Math.Abs(span) > 1e-5f)
                                    nextSlope = (nextKey.value - value.value) / span;
                            }
                            value.inTangent = previousSlope;
                            value.outTangent = nextSlope;
                            break;
                        }
                        default:
                            curve[key.Index] = value;
                            curve.SmoothTangents(key.Index, 1f);
                            continue;
                    }
                    curve[key.Index] = value;
                }
            }
            CommitEdit("Set key interpolation");
            InvalidateVisual();
        }

        private void DeleteSelectedChannelRow()
        {
            if (clip == null || selectedProperty == null) return;
            if (!EnsureTrackUnlocked()) return;
            BeginEdit();
            if (selectedChannel != null)
            {
                selectedProperty.Channels.Remove(selectedChannel);
                if (selectedProperty.Channels.Count == 0) clip.RemoveProperty(selectedProperty);
            }
            else
            {
                clip.RemoveProperty(selectedProperty);
            }
            selectedChannel = null;
            selectedProperty = null;
            CommitEdit("Delete animated property");
            RebuildRows();
            InvalidateVisual();
        }

        private float GetSceneValue(AnimationProperty property, AnimationChannel channel)
        {
            if (track?.BoundEntityId is not { } entityId || sequence == null) return 0f;
            World? targetWorld = world ?? AnimationWorkspace.ResolveWorld(sequence);
            if (targetWorld == null) return 0f;
            if (!AnimationBinder.TryGetComponent(targetWorld, entityId, property, out IComponent? component) ||
                component == null) return 0f;
            if (!AnimationBinder.TryGetField(property, out AnimatableField? field) || field == null) return 0f;
            return field.GetChannelValue(component, channel.Index);
        }

        /// <summary>
        /// Rejects an edit when the owning track is locked and reports it in the status strip.
        /// Selection and inspection stay available; every key/curve mutation goes through here.
        /// </summary>
        private bool EnsureTrackUnlocked()
        {
            if (track?.Locked != true) return true;
            StatusMessage?.Invoke("Track is locked.");
            return false;
        }

        private bool IsRowSelected(Row row)
        {
            if (row.IsGroup) return ReferenceEquals(selectedProperty, row.Property) && selectedChannel == null;
            return ReferenceEquals(selectedChannel, row.Channel);
        }

        private float SequenceTimeOfKey(KeyRef key) =>
            clip?.ToSequenceTime(key.Channel.Curve[key.Index].time) ?? 0f;

        private static int FindKeyIndex(MathUtilities.Curve curve, float time)
        {
            int best = -1;
            float bestDistance = 1e-4f;
            for (int i = 0; i < curve.Length; i++)
            {
                float distance = Math.Abs(curve[i].time - time);
                if (distance > bestDistance) continue;
                best = i;
                bestDistance = distance;
            }
            return best;
        }

        private static string PropertyKey(AnimationProperty property) =>
            $"{property.ComponentType}|{property.FieldName}";

        private float ChooseTickStep()
        {
            if (State == null || sequence == null) return 1f;
            float frame = sequence.FrameDuration;
            float[] candidates =
            [
                frame, frame * 2, frame * 5, frame * 10,
                0.1f, 0.25f, 0.5f, 1f, 2f, 5f, 10f, 15f, 30f, 60f, 120f, 300f, 600f, 1800f,
            ];
            foreach (float candidate in candidates)
            {
                if (candidate < frame * 0.5f) continue;
                if (candidate * State.PixelsPerSecond < 58) continue;
                return Math.Max(candidate, frame);
            }
            return Math.Max(candidates[^1], frame);
        }

        private static FormattedText FormatText(string text, double size, IBrush brush,
            double maxWidth = double.PositiveInfinity)
        {
            FormattedText formatted = new(
                text ?? string.Empty,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                LabelTypeface,
                Math.Max(1, size),
                brush)
            {
                MaxLineCount = 1
            };
            if (!double.IsInfinity(maxWidth) && maxWidth > 0)
            {
                formatted.MaxTextWidth = maxWidth;
                formatted.Trimming = TextTrimming.CharacterEllipsis;
            }
            return formatted;
        }
    }
}
