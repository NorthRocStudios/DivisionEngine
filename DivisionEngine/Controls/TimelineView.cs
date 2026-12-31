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
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Math = System.Math;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// The animation window's timeline: a DaVinci-Resolve-shaped track stack with a time
    /// ruler, clip strips, a scrubbable playhead, an in/out playback range, snapping, zoom and
    /// pan.
    /// </summary>
    /// <remarks>
    /// Everything inside the control is custom drawn (the codebase's node graph and curve
    /// canvases follow the same pattern) because the ruler ticks, clip strips, key markers and
    /// playhead all have to share one time-to-pixel mapping. The control owns no model of its
    /// own: it edits the live <see cref="AnimationSequence"/> and raises events the window uses
    /// to refresh the key editor, the timecode and the viewport preview.
    /// </remarks>
    public sealed partial class TimelineView : Control
    {
        /// <summary>Height of the ruler strip above the tracks.</summary>
        public const double RulerHeight = 30;

        /// <summary>Height of one track row.</summary>
        public const double TrackHeight = 34;

        private const double TrackPadding = 3;
        private const double TrimHandleWidth = 6;
        private const double SnapDistancePixels = 8;

        private static readonly Typeface LabelTypeface = new(FontFamily.Default);
        private static readonly Cursor DefaultCursor = new(StandardCursorType.Arrow);
        private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
        private static readonly Cursor TrimCursor = new(StandardCursorType.SizeWestEast);
        private static readonly Cursor PanCursor = new(StandardCursorType.SizeAll);

        private static readonly IBrush BackgroundBrush = EditorPalette.Brush("Div.Timeline.Background", "#101010");
        private static readonly IBrush RulerBrush = EditorPalette.Brush("Div.Timeline.RulerBackground", "#1B1B1B");
        private static readonly IBrush RulerTickBrush = EditorPalette.Brush("Div.Timeline.RulerTick", "#3A3A3A");
        private static readonly IBrush RulerTickMajorBrush = EditorPalette.Brush("Div.Timeline.RulerTickMajor", "#5A5A5A");
        private static readonly IBrush RulerTextBrush = EditorPalette.Brush("Div.Timeline.RulerText", "#9A9A9A");
        private static readonly IBrush HeaderBrush = EditorPalette.Brush("Div.Timeline.HeaderBackground", "#1A1A1A");
        private static readonly IBrush TrackBrush = EditorPalette.Brush("Div.Timeline.HeaderTrack", "#222222");
        private static readonly IBrush TrackSelectedBrush = EditorPalette.Brush("Div.Timeline.HeaderTrackSelected", "#2C2C2C");
        private static readonly IBrush LaneBrush = EditorPalette.Brush("Div.Timeline.Lane", "#141414");
        private static readonly IBrush LaneAlternateBrush = EditorPalette.Brush("Div.Timeline.LaneAlternate", "#171717");
        private static readonly IBrush LaneGridBrush = EditorPalette.Brush("Div.Timeline.LaneGrid", "#242424");
        private static readonly IBrush PlayheadBrush = EditorPalette.Brush("Div.Timeline.Playhead", "#D96C4F");
        private static readonly IBrush PlayheadHandleBrush = EditorPalette.Brush("Div.Timeline.PlayheadHandle", "#E8886A");
        private static readonly IBrush OutOfRangeBrush = EditorPalette.Brush("Div.Timeline.OutOfRange", "#66000000");
        private static readonly IBrush RangeHandleBrush = EditorPalette.Brush("Div.Timeline.InOutHandle", "#5B7FA6");
        private static readonly IBrush ClipBorderBrush = EditorPalette.Brush("Div.Timeline.ClipBorder", "#0A0A0A");
        private static readonly IBrush ClipSelectedBrush = EditorPalette.Brush("Div.Timeline.ClipSelected", "#FFFFFF");
        private static readonly IBrush ClipTextBrush = EditorPalette.Brush("Div.Timeline.ClipText", "#F2F2F2");
        private static readonly IBrush KeyBrush = EditorPalette.Brush("Div.Timeline.Key", "#E2E2E2");
        private static readonly IBrush SnapBrush = EditorPalette.Brush("Div.Timeline.SnapLine", "#7FA870");
        private static readonly IBrush EmptyTextBrush = EditorPalette.Brush("Div.Timeline.EmptyText", "#8A8A8A");
        private static readonly IBrush MutedTextBrush = EditorPalette.Brush("Div.Timeline.TrackMuted", "#7A7A7A");
        private static readonly IBrush ButtonHoverBrush = EditorPalette.Brush("Div.Surface.ControlHover", "#3D3D3D");
        private static readonly IBrush TrackSeparatorBrush = EditorPalette.Brush("Div.Border.Subtle", "#222222");
        private static readonly IBrush ToggleWarnBrush = EditorPalette.Brush("Div.Accent.SliderRail", "#646464");

        private static readonly IBrush[] TrackColors =
        [
            EditorPalette.Brush("Div.Timeline.Track1", "#2E8B8B"),
            EditorPalette.Brush("Div.Timeline.Track2", "#3F6E9E"),
            EditorPalette.Brush("Div.Timeline.Track3", "#7A5A9E"),
            EditorPalette.Brush("Div.Timeline.Track4", "#B06A35"),
            EditorPalette.Brush("Div.Timeline.Track5", "#5A8B4A"),
            EditorPalette.Brush("Div.Timeline.Track6", "#A04E5A"),
            EditorPalette.Brush("Div.Timeline.Track7", "#3C7E8C"),
            EditorPalette.Brush("Div.Timeline.Track8", "#8C8C4A"),
        ];

        private readonly AnimationTimelineState state = new();
        private readonly HashSet<string> selectedClipIds = [];
        private readonly List<AnimationClip> clipboardClips = [];

        private AnimationSequence? sequence;
        private World? world;
        private string? selectedTrackId;
        private double scrollY;
        private float snapIndicator = float.NaN;
        private bool showSnapIndicator;
        private int hoveredTrackIndex = -1;
        private string? hoveredClipId;
        private HoverPart hoveredPart = HoverPart.None;
        private Rect addTrackButtonRect;

        /// <summary>Creates an empty timeline view.</summary>
        public TimelineView()
        {
            ClipToBounds = true;
            Focusable = true;
            Cursor = DefaultCursor;
            state.ViewChanged += InvalidateVisual;
            SizeChanged += (_, _) => InvalidateVisual();
        }

        /// <summary>Occurs after the sequence content changed and the undo entry was pushed.</summary>
        public event Action? ContentChanged;

        /// <summary>Occurs when the playhead was moved by the timeline.</summary>
        public event Action? PlayheadChanged;

        /// <summary>Occurs when the selected track or clips change.</summary>
        public event Action? SelectionChanged;

        /// <summary>Occurs when a clip is activated (double clicked).</summary>
        public event Action<AnimationClip>? ClipActivated;

        /// <summary>Occurs when a short hint should be shown in the window's status strip.</summary>
        public event Action<string>? StatusMessage;

        /// <summary>Shared horizontal zoom/scroll mapping.</summary>
        public AnimationTimelineState State => state;

        /// <summary>Sequence being edited.</summary>
        public AnimationSequence? Sequence => sequence;

        /// <summary>World the sequence animates, used by context-menu actions.</summary>
        public World? World
        {
            get => world;
            set => world = value;
        }

        /// <summary>Undo grouping supplied by the window.</summary>
        public AnimationEditSession? EditSession { get; set; }

        /// <summary>Whether drags snap to frames, clip edges, keys and the playhead.</summary>
        public bool SnapEnabled { get; set; } = true;

        /// <summary>Whether clips draw a marker per key time.</summary>
        public bool ShowKeyMarkers { get; set; } = true;

        /// <summary>Selected track, or null.</summary>
        public AnimationTrack? SelectedTrack =>
            sequence?.Tracks.FirstOrDefault(track => track.Id == selectedTrackId);

        /// <summary>Selected clips in track draw order.</summary>
        public IReadOnlyList<AnimationClip> SelectedClips
        {
            get
            {
                if (sequence == null) return [];
                List<AnimationClip> clips = [];
                foreach (AnimationTrack track in sequence.Tracks)
                    foreach (AnimationClip clip in track.Clips)
                        if (selectedClipIds.Contains(clip.Id)) clips.Add(clip);
                return clips;
            }
        }

        /// <summary>Number of visible track rows.</summary>
        private int VisibleTrackCount => sequence?.Tracks.Count ?? 0;

        /// <summary>Binds a sequence and frames its playable range.</summary>
        /// <param name="newSequence">Sequence to edit, or null to clear.</param>
        public void SetSequence(AnimationSequence? newSequence)
        {
            sequence = newSequence;
            selectedClipIds.Clear();
            selectedTrackId = null;
            scrollY = 0;
            hoveredClipId = null;
            hoveredTrackIndex = -1;
            FrameAll();
            RaiseSelectionChanged();
            InvalidateVisual();
        }

        /// <summary>Frames the whole sequence in the visible lane area.</summary>
        public void FrameAll()
        {
            if (sequence == null) return;
            float end = Math.Max(sequence.OutPoint, Math.Max(sequence.Duration, sequence.ContentEnd));
            state.FrameRange(sequence.InPoint, Math.Max(sequence.InPoint + 1f, end), LaneWidth());
            InvalidateVisual();
        }

        /// <summary>Zooms in around the view centre.</summary>
        public void ZoomIn() => state.ZoomAt(Bounds.Width * 0.5, 1.35);

        /// <summary>Zooms out around the view centre.</summary>
        public void ZoomOut() => state.ZoomAt(Bounds.Width * 0.5, 1 / 1.35);

        /// <summary>Moves the playhead and optionally announces it.</summary>
        /// <param name="time">Target time in seconds.</param>
        /// <param name="snap">Whether to snap to a whole frame.</param>
        public void SetPlayhead(float time, bool snap = true)
        {
            if (sequence == null) return;
            float target = Math.Clamp(snap ? sequence.SnapToFrame(time) : time, 0f, sequence.Duration);
            if (Math.Abs(sequence.Playhead - target) < 1e-6f) return;
            sequence.Playhead = target;
            PlayheadChanged?.Invoke();
            InvalidateVisual();
        }

        /// <summary>Selects a clip and its track without moving the playhead.</summary>
        /// <param name="clip">Clip to select, or null to clear the clip selection.</param>
        public void SelectClip(AnimationClip? clip)
        {
            selectedClipIds.Clear();
            if (clip != null)
            {
                selectedClipIds.Add(clip.Id);
                selectedTrackId = TrackOf(clip)?.Id;
            }
            RaiseSelectionChanged();
            InvalidateVisual();
        }

        /// <summary>Selects a track and clears clip selection.</summary>
        /// <param name="track">Track to select, or null to clear.</param>
        public void SelectTrack(AnimationTrack? track)
        {
            selectedTrackId = track?.Id;
            selectedClipIds.Clear();
            RaiseSelectionChanged();
            InvalidateVisual();
        }

        /// <summary>Clears every selection.</summary>
        public void ClearSelection()
        {
            selectedClipIds.Clear();
            selectedTrackId = null;
            RaiseSelectionChanged();
            InvalidateVisual();
        }

        /// <summary>Re-validates selection ids and repaints after an undo/redo.</summary>
        public void RefreshAfterUndo()
        {
            if (sequence == null)
            {
                InvalidateVisual();
                return;
            }
            HashSet<string> clipIds = [.. sequence.Tracks.SelectMany(track => track.Clips).Select(clip => clip.Id)];
            selectedClipIds.RemoveWhere(id => !clipIds.Contains(id));
            if (selectedTrackId != null && sequence.FindTrack(selectedTrackId) == null) selectedTrackId = null;
            hoveredClipId = null;
            InvalidateVisual();
            RaiseSelectionChanged();
        }

        /// <summary>Adds a track bound to the current editor selection.</summary>
        /// <returns>The new track, or null when no entity is selected.</returns>
        public AnimationTrack? AddTrackFromSelectedEntity()
        {
            if (sequence == null) return null;
            World? targetWorld = world ?? AnimationWorkspace.ResolveWorld(sequence);
            uint entityId = Selection.Entity;
            if (targetWorld == null || entityId == uint.MaxValue || !targetWorld.EntityExists(entityId))
            {
                StatusMessage?.Invoke("Select an entity in the World window first.");
                return null;
            }

            BeginEdit();
            string entityName = targetWorld.TryGetEntityName(entityId);
            if (string.IsNullOrWhiteSpace(entityName)) entityName = $"Entity {entityId}";
            AnimationTrack track = sequence.AddTrack(entityName, entityId, entityName);
            CommitEdit("Add animation track");
            selectedTrackId = track.Id;
            RaiseSelectionChanged();
            InvalidateVisual();
            StatusMessage?.Invoke($"Added track bound to {entityName}.");
            return track;
        }

        /// <summary>Adds an empty track to be bound later.</summary>
        public void AddEmptyTrack()
        {
            if (sequence == null) return;
            BeginEdit();
            AnimationTrack track = sequence.AddTrack(null, null);
            CommitEdit("Add animation track");
            selectedTrackId = track.Id;
            RaiseSelectionChanged();
            InvalidateVisual();
        }

        /// <summary>Deletes the selected clips as one undoable action.</summary>
        public void DeleteSelectedClips()
        {
            if (sequence == null) return;
            List<AnimationClip> selected = [.. SelectedClips];
            if (selected.Count == 0) return;
            List<AnimationClip> clips = [.. selected.Where(clip => TrackOf(clip) is { Locked: false })];
            if (clips.Count == 0)
            {
                StatusMessage?.Invoke("Track is locked.");
                return;
            }
            BeginEdit();
            foreach (AnimationClip clip in clips)
                foreach (AnimationTrack track in sequence.Tracks)
                    if (track.Clips.Remove(clip)) break;
            selectedClipIds.Clear();
            CommitEdit(clips.Count == 1 ? "Delete clip" : $"Delete {clips.Count} clips");
            RaiseSelectionChanged();
            InvalidateVisual();
        }

        /// <summary>Duplicates the selected clips one second to the right.</summary>
        public void DuplicateSelectedClips()
        {
            if (sequence == null) return;
            List<AnimationClip> selected = [.. SelectedClips];
            if (selected.Count == 0) return;
            List<AnimationClip> clips = [.. selected.Where(clip => TrackOf(clip) is { Locked: false })];
            if (clips.Count == 0)
            {
                StatusMessage?.Invoke("Track is locked.");
                return;
            }
            BeginEdit();
            List<AnimationClip> copies = [];
            foreach (AnimationClip clip in clips)
            {
                AnimationTrack? track = TrackOf(clip);
                if (track == null) continue;
                float start = Math.Min(sequence.Duration - clip.Length, clip.Start + clip.Length);
                if (track.ClipOverlapping(start, start + clip.Length) != null) continue;
                AnimationClip copy = clip.Clone();
                copy.Id = Guid.CreateVersion7().ToString();
                copy.Name = $"{clip.Name} copy";
                copy.Start = start;
                track.Clips.Add(copy);
                copies.Add(copy);
            }
            foreach (AnimationTrack track in sequence.Tracks) track.SortClips();
            selectedClipIds.Clear();
            foreach (AnimationClip clip in copies) selectedClipIds.Add(clip.Id);
            CommitEdit(copies.Count == 1 ? "Duplicate clip" : $"Duplicate {copies.Count} clips");
            RaiseSelectionChanged();
            InvalidateVisual();
        }

        /// <summary>Splits the clip under the playhead in two.</summary>
        public void SplitSelectedAtPlayhead()
        {
            if (sequence == null) return;
            float time = sequence.Playhead;
            List<(AnimationTrack Track, AnimationClip Clip)> targets = [];
            List<AnimationClip> selected = [.. SelectedClips];
            foreach (AnimationClip clip in selected)
            {
                AnimationTrack? track = TrackOf(clip);
                if (track != null && !track.Locked && time > clip.Start + sequence.FrameDuration &&
                    time < clip.End - sequence.FrameDuration)
                {
                    targets.Add((track, clip));
                }
            }
            if (targets.Count == 0)
            {
                bool lockedUnderPlayhead = selected.Any(clip =>
                    TrackOf(clip) is { Locked: true } && time > clip.Start + sequence.FrameDuration &&
                    time < clip.End - sequence.FrameDuration);
                StatusMessage?.Invoke(lockedUnderPlayhead
                    ? "Track is locked."
                    : "Move the playhead inside a selected clip to split it.");
                return;
            }

            BeginEdit();
            foreach ((AnimationTrack track, AnimationClip clip) in targets)
            {
                AnimationClip right = clip.Clone();
                right.Id = Guid.CreateVersion7().ToString();
                right.Name = clip.Name;
                float leftLength = time - clip.Start;
                right.Start = time;
                right.Length = clip.Length - leftLength;
                right.InPoint = clip.InPoint + leftLength;
                clip.Length = leftLength;
                track.Clips.Add(right);
                selectedClipIds.Add(right.Id);
            }
            foreach (AnimationTrack track in sequence.Tracks) track.SortClips();
            CommitEdit("Split clip");
            InvalidateVisual();
        }

        /// <summary>Copies the selected clips into the timeline's clipboard.</summary>
        public void CopySelectedClips()
        {
            clipboardClips.Clear();
            clipboardClips.AddRange(SelectedClips.Select(clip => clip.Clone()));
            if (clipboardClips.Count > 0)
                StatusMessage?.Invoke($"Copied {clipboardClips.Count} clip(s).");
        }

        /// <summary>Pastes clipboard clips starting at the playhead on their original tracks.</summary>
        public void PasteClips()
        {
            if (sequence == null || clipboardClips.Count == 0) return;
            BeginEdit();
            float anchor = clipboardClips.Min(clip => clip.Start);
            float time = sequence.SnapToFrame(sequence.Playhead);
            List<AnimationClip> pasted = [];
            foreach (AnimationClip source in clipboardClips)
            {
                AnimationTrack? track = sequence.Tracks.FirstOrDefault(candidate =>
                    candidate.Clips.Any(clip => clip.Id == source.Id))
                    ?? SelectedTrack
                    ?? sequence.Tracks.FirstOrDefault();
                if (track == null || track.Locked) continue;

                AnimationClip clip = source.Clone();
                clip.Id = Guid.CreateVersion7().ToString();
                clip.Start = time + (source.Start - anchor);
                if (track.ClipOverlapping(clip.Start, clip.End) != null) continue;
                track.Clips.Add(clip);
                pasted.Add(clip);
            }
            foreach (AnimationTrack track in sequence.Tracks) track.SortClips();
            selectedClipIds.Clear();
            foreach (AnimationClip clip in pasted) selectedClipIds.Add(clip.Id);
            CommitEdit(pasted.Count == 1 ? "Paste clip" : $"Paste {pasted.Count} clips");
            InvalidateVisual();
        }

        /// <summary>Fits the playhead and in/out range to the sequence content.</summary>
        public void FitRangeToContent()
        {
            if (sequence == null) return;
            BeginEdit();
            sequence.InPoint = 0f;
            sequence.OutPoint = Math.Clamp(sequence.ContentEnd, sequence.FrameDuration, sequence.Duration);
            CommitEdit("Fit playback range");
            InvalidateVisual();
        }

        /// <summary>Adds a clip to the track under a point, used by double-click and menus.</summary>
        /// <param name="track">Track to add to.</param>
        /// <param name="time">Clip start in seconds.</param>
        /// <param name="length">Clip length in seconds.</param>
        public void AddClip(AnimationTrack track, float time, float length)
        {
            if (sequence == null) return;
            if (track.Locked)
            {
                StatusMessage?.Invoke("Track is locked.");
                return;
            }
            float start = Math.Clamp(sequence.SnapToFrame(time), 0f, Math.Max(0f, sequence.Duration - sequence.FrameDuration));
            float end = Math.Min(sequence.Duration, start + Math.Max(sequence.FrameDuration, length));
            if (track.ClipOverlapping(start, end) != null)
            {
                StatusMessage?.Invoke("There is already a clip at that time.");
                return;
            }
            BeginEdit();
            AnimationClip clip = track.AddClip(start, end - start);
            CommitEdit("Add clip");
            selectedClipIds.Clear();
            selectedClipIds.Add(clip.Id);
            RaiseSelectionChanged();
            InvalidateVisual();
        }

        /// <summary>Begins grouping edits into one undo entry.</summary>
        public void BeginEdit()
        {
            EditSession?.Begin();
        }

        /// <summary>Commits the current edit group.</summary>
        /// <param name="description">Undo description.</param>
        public void CommitEdit(string description)
        {
            bool changed = EditSession?.Commit(description) ?? false;
            if (changed)
            {
                ContentChanged?.Invoke();
                PlayheadChanged?.Invoke();
            }
        }

        /// <summary>Performs a one-shot edit with begin/commit around it.</summary>
        /// <param name="description">Undo description.</param>
        /// <param name="action">Edit to perform.</param>
        public void EditOnce(string description, Action action)
        {
            BeginEdit();
            action();
            CommitEdit(description);
        }

        /// <summary>Draws the timeline.</summary>
        /// <param name="context">Drawing context.</param>
        public override void Render(DrawingContext context)
        {
            base.Render(context);
            Rect bounds = new(Bounds.Size);
            context.FillRectangle(BackgroundBrush, bounds);

            if (sequence == null)
            {
                DrawEmptyState(context, bounds, "No animation sequence.");
                return;
            }

            DrawRuler(context, bounds);
            DrawTrackHeaders(context, bounds);
            DrawLanes(context, bounds);
            DrawPlayhead(context, bounds);
        }

        // ================================ drawing ================================

        private void DrawRuler(DrawingContext context, Rect bounds)
        {
            AnimationSequence target = sequence!;
            double left = AnimationTimelineState.HeaderWidth;
            double right = bounds.Width;
            Rect ruler = new(0, 0, bounds.Width, RulerHeight);
            context.FillRectangle(RulerBrush, ruler);

            // Header corner: tracks caption + add-track button.
            Rect corner = new(0, 0, left, RulerHeight);
            context.FillRectangle(HeaderBrush, corner);
            context.DrawLine(new Pen(TrackSeparatorBrush, 1), new Point(left - 1, 0), new Point(left - 1, bounds.Height));

            DrawRulerTicks(context);

            // Playable-range handles and dimming outside the range.
            double inX = state.TimeToX(target.InPoint);
            double outX = state.TimeToX(target.OutPoint);
            if (inX > left) context.FillRectangle(OutOfRangeBrush, new Rect(left, 0, inX - left, RulerHeight));
            if (outX < right) context.FillRectangle(OutOfRangeBrush, new Rect(outX, 0, right - outX, RulerHeight));
            context.FillRectangle(RangeHandleBrush, new Rect(inX - 3, 0, 6, RulerHeight));
            context.FillRectangle(RangeHandleBrush, new Rect(outX - 3, 0, 6, RulerHeight));

            FormattedText caption = FormatText("TRACKS", 9, RulerTextBrush);
            context.DrawText(caption, new Point(10, (RulerHeight - caption.Height) * 0.5));

            addTrackButtonRect = new Rect(left - 26, (RulerHeight - 18) * 0.5, 18, 18);
            context.FillRectangle(hoveredPart == HoverPart.AddTrack ? ButtonHoverBrush : TrackBrush, addTrackButtonRect);
            DrawPlus(context, addTrackButtonRect.Center, 5, RulerTextBrush);
        }

        private void DrawRulerTicks(DrawingContext context)
        {
            AnimationSequence target = sequence!;
            double left = AnimationTimelineState.HeaderWidth;
            double right = Bounds.Width;
            if (right <= left) return;

            float step = ChooseTickStep();
            if (step <= 0) return;

            float first = (float)Math.Floor(state.ScrollSeconds / step) * step;
            float last = (float)(state.ScrollSeconds + state.PixelsToSeconds(right - left));
            float minor = step / 5f;
            Pen minorPen = new(RulerTickBrush, 1);
            Pen majorPen = new(RulerTickMajorBrush, 1);

            for (float time = first; time <= last + step; time += minor)
            {
                if (time < 0f) continue;
                double x = state.TimeToX(time);
                if (x < left - 1 || x > right + 1) continue;
                bool isMajor = Math.Abs((time / step) - MathF.Round(time / step)) < 1e-3f;
                double tickHeight = isMajor ? 9 : 5;
                context.DrawLine(isMajor ? majorPen : minorPen,
                    new Point(x, RulerHeight - tickHeight), new Point(x, RulerHeight - 1));

                if (!isMajor) continue;
                FormattedText label = FormatText(target.FormatTime(time), 9, RulerTextBrush);
                if (x + 3 + label.Width < right)
                    context.DrawText(label, new Point(x + 3, 4));
            }

            // Dim the region outside the in/out range on the ruler handled by the caller; the
            // lane dimming is drawn in DrawLanes.
            double inX = state.TimeToX(target.InPoint);
            double outX = state.TimeToX(target.OutPoint);
            context.FillRectangle(OutOfRangeBrush, new Rect(left, RulerHeight - 3, Math.Max(0, inX - left), 3));
            if (outX < right)
                context.FillRectangle(OutOfRangeBrush, new Rect(outX, RulerHeight - 3, right - outX, 3));
        }

        private float ChooseTickStep()
        {
            AnimationSequence target = sequence!;
            double pps = state.PixelsPerSecond;
            float frame = target.FrameDuration;
            float[] candidates =
            [
                frame, frame * 2, frame * 5, frame * 10,
                0.1f, 0.25f, 0.5f, 1f, 2f, 5f, 10f, 15f, 30f, 60f, 120f, 300f, 600f, 1800f, 3600f,
            ];
            foreach (float candidate in candidates)
            {
                if (candidate < frame * 0.5f) continue;
                if (candidate * pps < 58) continue;
                return Math.Max(candidate, frame);
            }
            return Math.Max(candidates[^1], frame);
        }

        private void DrawTrackHeaders(DrawingContext context, Rect bounds)
        {
            AnimationSequence target = sequence!;
            double left = AnimationTimelineState.HeaderWidth;
            double top = RulerHeight;
            double height = Math.Max(0, bounds.Height - top);
            context.FillRectangle(HeaderBrush, new Rect(0, top, left, height));

            double y = top - scrollY;
            for (int index = 0; index < target.Tracks.Count; index++)
            {
                AnimationTrack track = target.Tracks[index];
                double rowHeight = TrackHeight;
                if (y + rowHeight >= top && y <= bounds.Height)
                {
                    Rect row = new(0, y, left, rowHeight);
                    bool selected = track.Id == selectedTrackId;
                    context.FillRectangle(selected ? TrackSelectedBrush : TrackBrush, row);

                    IBrush color = TrackColor(track);
                    context.FillRectangle(color, new Rect(0, y, 4, rowHeight - 1));

                    double textLeft = 12;
                    IBrush nameBrush = track.Muted ? MutedTextBrush : (selected ? ClipSelectedBrush : ClipTextBrush);
                    FormattedText name = FormatText(track.Name, 12, nameBrush, left - textLeft - 52);
                    context.DrawText(name, new Point(textLeft, y + 5));

                    string subtitle = track.BoundEntityId is { } entityId
                        ? (track.BoundEntityName ?? $"Entity {entityId}")
                        : "Unbound";
                    FormattedText binding = FormatText(subtitle, 9, RulerTextBrush, left - textLeft - 52);
                    context.DrawText(binding, new Point(textLeft, y + 19));

                    Rect muteRect = new(left - 44, y + (rowHeight - 16) * 0.5, 16, 16);
                    Rect lockRect = new(left - 22, y + (rowHeight - 16) * 0.5, 16, 16);
                    DrawToggle(context, muteRect, "M", track.Muted, ToggleWarnBrush);
                    DrawToggle(context, lockRect, "L", track.Locked, RangeHandleBrush);

                    context.DrawLine(new Pen(TrackSeparatorBrush, 1),
                        new Point(0, y + rowHeight - 1), new Point(left, y + rowHeight - 1));
                }
                y += rowHeight;
            }

            if (target.Tracks.Count == 0)
            {
                FormattedText hint = FormatText("No tracks", 10, EmptyTextBrush);
                context.DrawText(hint, new Point(12, top + 10));
            }
        }

        private void DrawLanes(DrawingContext context, Rect bounds)
        {
            AnimationSequence target = sequence!;
            double left = AnimationTimelineState.HeaderWidth;
            double top = RulerHeight;
            double width = Math.Max(0, bounds.Width - left);
            double height = Math.Max(0, bounds.Height - top);
            Rect lanes = new(left, top, width, height);
            context.FillRectangle(LaneBrush, lanes);

            if (target.Tracks.Count == 0)
            {
                DrawEmptyState(context, lanes, string.Empty);
                return;
            }

            // Vertical rule lines shared by every lane.
            float step = ChooseTickStep();
            if (step > 0)
            {
                float first = (float)Math.Floor(state.ScrollSeconds / step) * step;
                float last = (float)(state.ScrollSeconds + state.PixelsToSeconds(width));
                Pen gridPen = new(LaneGridBrush, 1);
                for (float time = first; time <= last + step; time += step)
                {
                    double x = state.TimeToX(time);
                    if (x < left || x > bounds.Width) continue;
                    context.DrawLine(gridPen, new Point(x, top), new Point(x, bounds.Height));
                }
            }

            double y = top - scrollY;
            for (int index = 0; index < target.Tracks.Count; index++)
            {
                AnimationTrack track = target.Tracks[index];
                double rowHeight = TrackHeight;
                if (y + rowHeight >= top && y <= bounds.Height)
                {
                    if (index % 2 == 0)
                        context.FillRectangle(LaneAlternateBrush, new Rect(left, y, width, rowHeight));
                    if (index == hoveredTrackIndex)
                        context.FillRectangle(new SolidColorBrush(Color.FromArgb(14, 255, 255, 255)),
                            new Rect(left, y, width, rowHeight));

                    DrawClips(context, track, y, rowHeight, index);

                    context.DrawLine(new Pen(TrackSeparatorBrush, 1),
                        new Point(left, y + rowHeight - 1), new Point(bounds.Width, y + rowHeight - 1));
                }
                y += rowHeight;
            }

            // Dim outside the playable range over the lanes.
            double inX = state.TimeToX(target.InPoint);
            double outX = state.TimeToX(target.OutPoint);
            if (inX > left) context.FillRectangle(OutOfRangeBrush, new Rect(left, top, inX - left, height));
            if (outX < bounds.Width)
                context.FillRectangle(OutOfRangeBrush, new Rect(outX, top, bounds.Width - outX, height));

            if (showSnapIndicator && !float.IsNaN(snapIndicator))
            {
                double snapX = state.TimeToX(snapIndicator);
                if (snapX >= left && snapX <= bounds.Width)
                    context.DrawLine(new Pen(SnapBrush, 1), new Point(snapX, top), new Point(snapX, bounds.Height));
            }
        }

        private void DrawClips(DrawingContext context, AnimationTrack track, double rowY, double rowHeight, int trackIndex)
        {
            IBrush color = TrackColor(track);
            double clipTop = rowY + TrackPadding;
            double clipHeight = rowHeight - (TrackPadding * 2);

            foreach (AnimationClip clip in track.Clips)
            {
                double x1 = state.TimeToX(clip.Start);
                double x2 = state.TimeToX(clip.End);
                if (x2 < AnimationTimelineState.HeaderWidth || x1 > Bounds.Width) continue;
                double drawX1 = Math.Max(x1, AnimationTimelineState.HeaderWidth);
                double drawX2 = Math.Min(x2, Bounds.Width);
                if (drawX2 - drawX1 < 1) continue;

                Rect rect = new(drawX1, clipTop, drawX2 - drawX1, clipHeight);
                bool selected = selectedClipIds.Contains(clip.Id);
                double opacity = track.Muted ? 0.28 : (selected ? 0.95 : 0.62);
                context.FillRectangle(WithOpacity(color, opacity), rect);
                context.DrawRectangle(new Pen(track.Muted ? TrackSeparatorBrush : ClipBorderBrush, 1), rect);

                if (selected)
                {
                    context.DrawRectangle(new Pen(ClipSelectedBrush, 2),
                        new Rect(rect.X + 1, rect.Y + 1,
                            Math.Max(0, rect.Width - 2), Math.Max(0, rect.Height - 2)));
                    if (rect.Width > TrimHandleWidth * 2 + 4)
                    {
                        context.FillRectangle(ClipSelectedBrush,
                            new Rect(rect.X + 2, rect.Y + 4, 2, rect.Height - 8));
                        context.FillRectangle(ClipSelectedBrush,
                            new Rect(rect.Right - 4, rect.Y + 4, 2, rect.Height - 8));
                    }
                }

                if (rect.Width > 18)
                {
                    FormattedText label = FormatText(clip.Name, 10,
                        track.Muted ? MutedTextBrush : ClipTextBrush, rect.Width - 10);
                    context.DrawText(label, new Point(rect.X + 6, rect.Y + 4));
                }

                if (ShowKeyMarkers && rect.Width > 30)
                {
                    foreach (float keyTime in clip.KeyTimes())
                    {
                        double keyX = state.TimeToX(keyTime);
                        if (keyX < rect.X + 3 || keyX > rect.Right - 3) continue;
                        double keyY = rect.Bottom - 5;
                        context.DrawGeometry(KeyBrush, null, Diamond(new Point(keyX, keyY), 2.5));
                    }
                }
            }
        }

        private void DrawPlayhead(DrawingContext context, Rect bounds)
        {
            AnimationSequence target = sequence!;
            double x = state.TimeToX(target.Playhead);
            if (x < AnimationTimelineState.HeaderWidth || x > bounds.Width) return;

            context.DrawLine(new Pen(PlayheadBrush, 1.4), new Point(x, 0), new Point(x, bounds.Height));

            StreamGeometry handle = new();
            using (StreamGeometryContext geometry = handle.Open())
            {
                geometry.BeginFigure(new Point(x - 7, 0), true);
                geometry.LineTo(new Point(x + 7, 0));
                geometry.LineTo(new Point(x + 7, RulerHeight - 10));
                geometry.LineTo(new Point(x, RulerHeight - 3));
                geometry.LineTo(new Point(x - 7, RulerHeight - 10));
                geometry.EndFigure(true);
            }
            context.DrawGeometry(PlayheadHandleBrush, new Pen(ClipBorderBrush, 1), handle);
        }

        private void DrawEmptyState(DrawingContext context, Rect area, string headline)
        {
            string primary = string.IsNullOrEmpty(headline) ? "Add a track to start animating" : headline;
            FormattedText title = FormatText(primary, 13, RulerTextBrush);
            FormattedText line1 = FormatText(
                "Select an entity in the World window, then click the + in the ruler corner.", 10, EmptyTextBrush);
            FormattedText line2 = FormatText(
                "Right-click a track to add a clip or animate a component property.", 10, EmptyTextBrush);
            double centreX = area.X + (area.Width * 0.5);
            double centreY = area.Y + (area.Height * 0.5);
            context.DrawText(title, new Point(centreX - (title.Width * 0.5), centreY - 30));
            context.DrawText(line1, new Point(centreX - (line1.Width * 0.5), centreY - 4));
            context.DrawText(line2, new Point(centreX - (line2.Width * 0.5), centreY + 14));
        }

        private static void DrawToggle(DrawingContext context, Rect rect, string letter, bool on, IBrush onBrush)
        {
            IBrush background = on ? onBrush : TrackBrush;
            context.DrawRectangle(background, null, new RoundedRect(rect, 3));
            FormattedText text = FormatText(letter, 9, on ? ClipSelectedBrush : RulerTextBrush);
            context.DrawText(text, new Point(rect.X + ((rect.Width - text.Width) * 0.5),
                rect.Y + ((rect.Height - text.Height) * 0.5)));
        }

        private static void DrawPlus(DrawingContext context, Point centre, double radius, IBrush brush)
        {
            Pen pen = new(brush, 1.6);
            context.DrawLine(pen, new Point(centre.X - radius, centre.Y), new Point(centre.X + radius, centre.Y));
            context.DrawLine(pen, new Point(centre.X, centre.Y - radius), new Point(centre.X, centre.Y + radius));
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

        private static IBrush TrackColor(AnimationTrack track)
        {
            int index = track.ColorIndex < 0 ? 0 : track.ColorIndex;
            return TrackColors[index % TrackColors.Length];
        }

        private static IBrush WithOpacity(IBrush brush, double opacity)
        {
            Color color = brush is SolidColorBrush solid ? solid.Color : Colors.Gray;
            return new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(opacity * 255, 0, 255), color.R, color.G, color.B));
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

        private double LaneWidth() => Math.Max(1, Bounds.Width - AnimationTimelineState.HeaderWidth);

        private double LaneHeight() => Math.Max(0, Bounds.Height - RulerHeight);

        private void RaiseSelectionChanged() => SelectionChanged?.Invoke();
    }
}
