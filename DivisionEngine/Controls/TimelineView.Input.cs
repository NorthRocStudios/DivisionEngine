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
using DivisionEngine.Animations;
using Material.Icons;
using System;
using System.Collections.Generic;
using System.Linq;
using Math = System.Math;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Input and context-menu half of <see cref="TimelineView"/>: ruler scrubbing, clip
    /// selection/move/trim, panning, snapping, zooming and the track/clip action menus.
    /// </summary>
    public sealed partial class TimelineView
    {
        private enum DragMode
        {
            None,
            Scrub,
            RangeIn,
            RangeOut,
            MoveClips,
            TrimLeft,
            TrimRight,
            Pan,
        }

        private enum HoverPart
        {
            None,
            Ruler,
            RangeIn,
            RangeOut,
            TrackHeader,
            Mute,
            Lock,
            AddTrack,
            Clip,
            ClipLeft,
            ClipRight,
            Lane,
        }

        private readonly record struct ClipOrigin(float Start, float Length, float InPoint);

        private DragMode dragMode = DragMode.None;
        private Point dragStartPoint;
        private double panStartScrollSeconds;
        private double panStartScrollY;
        private float dragAnchorTime;
        private AnimationTrack? dragTrack;
        private string? dragClipId;
        private readonly Dictionary<string, ClipOrigin> clipOrigins = [];

        /// <summary>Occurs when the user asks for play/pause with Space.</summary>
        public event Action? TogglePlaybackRequested;

        /// <summary>Occurs when the user asks to toggle snapping (S).</summary>
        public event Action? ToggleSnapRequested;

        /// <inheritdoc />
        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (sequence == null) return;

            Focus();
            Point point = e.GetPosition(this);
            PointerPoint current = e.GetCurrentPoint(this);
            PointerPointProperties properties = current.Properties;

            if (properties.IsMiddleButtonPressed)
            {
                BeginPan(point);
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }

            if (properties.IsRightButtonPressed)
            {
                ShowContextMenu(point);
                e.Handled = true;
                return;
            }

            if (!properties.IsLeftButtonPressed) return;
            dragStartPoint = point;
            dragAnchorTime = state.XToTime(point.X);

            if (point.Y < RulerHeight)
            {
                if (point.X < AnimationTimelineState.HeaderWidth)
                {
                    if (AddTrackButtonBounds().Contains(point)) ShowAddTrackMenu();
                    return;
                }
                HandleRulerPress(point);
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }

            if (point.X < AnimationTimelineState.HeaderWidth)
            {
                HandleTrackHeaderPress(point, e);
                return;
            }

            if (FindClip(point, out AnimationTrack? hitTrack, out AnimationClip? hitClip,
                    out bool leftEdge, out bool rightEdge) && hitTrack != null && hitClip != null)
            {
                if (e.ClickCount == 2 && !leftEdge && !rightEdge)
                {
                    SelectOnlyClip(hitTrack, hitClip);
                    ClipActivated?.Invoke(hitClip);
                    e.Handled = true;
                    return;
                }

                HandleClipPress(point, e, hitTrack, hitClip, leftEdge, rightEdge);
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }

            HandleEmptyLanePress(point, e);
            e.Pointer.Capture(this);
            e.Handled = true;
        }

        /// <inheritdoc />
        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (sequence == null) return;
            Point point = e.GetPosition(this);

            if (dragMode == DragMode.None)
            {
                UpdateHover(point);
                return;
            }

            switch (dragMode)
            {
                case DragMode.Scrub:
                    SetPlayhead(state.XToTime(point.X));
                    state.EnsureVisible(sequence.Playhead, LaneWidth());
                    break;

                case DragMode.RangeIn:
                    {
                        float time = SnapValue(state.XToTime(point.X));
                        float maxIn = Math.Max(0f, sequence.OutPoint - sequence.FrameDuration);
                        sequence.InPoint = Math.Clamp(time, 0f, maxIn);
                        PlayheadChanged?.Invoke();
                        InvalidateVisual();
                        break;
                    }

                case DragMode.RangeOut:
                    {
                        float time = SnapValue(state.XToTime(point.X));
                        float minOut = Math.Min(sequence.InPoint + sequence.FrameDuration, sequence.Duration);
                        sequence.OutPoint = Math.Clamp(time, minOut, sequence.Duration);
                        PlayheadChanged?.Invoke();
                        InvalidateVisual();
                        break;
                    }

                case DragMode.MoveClips:
                    MoveSelectedClips(point);
                    break;

                case DragMode.TrimLeft:
                    TrimSelectedClipLeft(point);
                    break;

                case DragMode.TrimRight:
                    TrimSelectedClipRight(point);
                    break;

                case DragMode.Pan:
                    {
                        double dx = point.X - dragStartPoint.X;
                        double dy = point.Y - dragStartPoint.Y;
                        state.ScrollSeconds = panStartScrollSeconds - state.PixelsToSeconds(dx);
                        scrollY = Math.Clamp(panStartScrollY - dy, 0, MaxScrollY());
                        state.RaiseChanged();
                        InvalidateVisual();
                        break;
                    }
            }

            e.Handled = true;
        }

        /// <inheritdoc />
        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (sequence == null) return;
            DragMode finished = dragMode;
            dragMode = DragMode.None;
            showSnapIndicator = false;
            e.Pointer.Capture(null);

            switch (finished)
            {
                case DragMode.MoveClips:
                    CommitEdit("Move clip");
                    break;
                case DragMode.TrimLeft:
                case DragMode.TrimRight:
                    CommitEdit("Trim clip");
                    break;
                case DragMode.RangeIn:
                case DragMode.RangeOut:
                    CommitEdit("Adjust playback range");
                    break;
            }

            clipOrigins.Clear();
            dragTrack = null;
            dragClipId = null;
            InvalidateVisual();
        }

        /// <inheritdoc />
        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            if (sequence == null) return;
            Point point = e.GetPosition(this);

            if ((e.KeyModifiers & KeyModifiers.Control) != 0)
            {
                state.ZoomAt(point.X, e.Delta.Y > 0 ? 1.18 : 1 / 1.18);
            }
            else if ((e.KeyModifiers & KeyModifiers.Shift) != 0 || Math.Abs(e.Delta.X) > 0.001)
            {
                state.ScrollByPixels((e.Delta.X + e.Delta.Y) * 70);
            }
            else
            {
                double total = VisibleTrackCount * TrackHeight;
                double view = LaneHeight();
                if (total > view + 1)
                {
                    scrollY = Math.Clamp(scrollY - (e.Delta.Y * 64), 0, MaxScrollY());
                    InvalidateVisual();
                }
                else
                {
                    state.ScrollByPixels(e.Delta.Y * 64);
                }
            }
            e.Handled = true;
        }

        /// <inheritdoc />
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (sequence == null) return;

            bool handled = true;
            switch (e.Key)
            {
                case Key.Delete:
                case Key.Back:
                    DeleteSelectedClips();
                    break;

                case Key.Left:
                    StepPlayhead(-1, (e.KeyModifiers & KeyModifiers.Shift) != 0);
                    break;

                case Key.Right:
                    StepPlayhead(1, (e.KeyModifiers & KeyModifiers.Shift) != 0);
                    break;

                case Key.Home:
                    SetPlayhead(sequence.InPoint);
                    state.EnsureVisible(sequence.Playhead, LaneWidth());
                    break;

                case Key.End:
                    SetPlayhead(sequence.OutPoint);
                    state.EnsureVisible(sequence.Playhead, LaneWidth());
                    break;

                case Key.Escape:
                    ClearSelection();
                    break;

                case Key.Space:
                    TogglePlaybackRequested?.Invoke();
                    break;

                case Key.S:
                    ToggleSnapRequested?.Invoke();
                    break;

                case Key.B:
                    SplitSelectedAtPlayhead();
                    break;

                case Key.C when (e.KeyModifiers & KeyModifiers.Control) != 0:
                    CopySelectedClips();
                    break;

                case Key.V when (e.KeyModifiers & KeyModifiers.Control) != 0:
                    PasteClips();
                    break;

                default:
                    handled = false;
                    break;
            }

            e.Handled = handled;
        }

        // ============================== press helpers ============================

        private void HandleRulerPress(Point point)
        {
            float inX = (float)state.TimeToX(sequence!.InPoint);
            float outX = (float)state.TimeToX(sequence.OutPoint);
            if (Math.Abs(point.X - inX) <= 5)
            {
                dragMode = DragMode.RangeIn;
                BeginEdit();
            }
            else if (Math.Abs(point.X - outX) <= 5)
            {
                dragMode = DragMode.RangeOut;
                BeginEdit();
            }
            else
            {
                dragMode = DragMode.Scrub;
                SetPlayhead(state.XToTime(point.X));
            }
        }

        private void HandleTrackHeaderPress(Point point, PointerPressedEventArgs e)
        {
            int trackIndex = TrackIndexAt(point.Y);
            if (trackIndex < 0 || trackIndex >= sequence!.Tracks.Count) return;
            AnimationTrack track = sequence.Tracks[trackIndex];
            double rowY = RulerHeight - scrollY + (trackIndex * TrackHeight);
            Rect muteRect = new(AnimationTimelineState.HeaderWidth - 44, rowY + ((TrackHeight - 16) * 0.5), 16, 16);
            Rect lockRect = new(AnimationTimelineState.HeaderWidth - 22, rowY + ((TrackHeight - 16) * 0.5), 16, 16);

            if (muteRect.Contains(point))
            {
                EditOnce(track.Muted ? "Unmute track" : "Mute track", () => track.Muted = !track.Muted);
                InvalidateVisual();
                return;
            }
            if (lockRect.Contains(point))
            {
                EditOnce(track.Locked ? "Unlock track" : "Lock track", () => track.Locked = !track.Locked);
                InvalidateVisual();
                return;
            }

            selectedTrackId = track.Id;
            selectedClipIds.Clear();
            RaiseSelectionChanged();
            InvalidateVisual();

            if (e.ClickCount == 2) ShowTrackMenu(track, point);
        }

        private void HandleClipPress(Point point, PointerPressedEventArgs e, AnimationTrack track,
            AnimationClip clip, bool leftEdge, bool rightEdge)
        {
            bool control = (e.KeyModifiers & KeyModifiers.Control) != 0;
            if (control)
            {
                if (!selectedClipIds.Add(clip.Id)) selectedClipIds.Remove(clip.Id);
            }
            else if (!selectedClipIds.Contains(clip.Id))
            {
                selectedClipIds.Clear();
                selectedClipIds.Add(clip.Id);
            }

            selectedTrackId = track.Id;
            RaiseSelectionChanged();
            InvalidateVisual();

            if (track.Locked)
            {
                StatusMessage?.Invoke("Track is locked.");
                return;
            }

            dragTrack = track;
            dragClipId = clip.Id;
            CaptureClipOrigins();
            BeginEdit();

            if (leftEdge)
            {
                dragMode = DragMode.TrimLeft;
            }
            else if (rightEdge)
            {
                dragMode = DragMode.TrimRight;
            }
            else
            {
                dragMode = DragMode.MoveClips;
            }
        }

        private void HandleEmptyLanePress(Point point, PointerPressedEventArgs e)
        {
            int trackIndex = TrackIndexAt(point.Y);
            AnimationTrack? track = trackIndex >= 0 && trackIndex < sequence!.Tracks.Count
                ? sequence.Tracks[trackIndex]
                : null;

            if (e.ClickCount == 2 && track != null)
            {
                AddClip(track, state.XToTime(point.X), 2f);
                return;
            }

            selectedTrackId = track?.Id;
            selectedClipIds.Clear();
            RaiseSelectionChanged();
            dragMode = DragMode.Scrub;
            SetPlayhead(state.XToTime(point.X));
            InvalidateVisual();
        }

        private void BeginPan(Point point)
        {
            dragMode = DragMode.Pan;
            dragStartPoint = point;
            panStartScrollSeconds = state.ScrollSeconds;
            panStartScrollY = scrollY;
            Cursor = PanCursor;
        }

        private void SelectOnlyClip(AnimationTrack track, AnimationClip clip)
        {
            selectedClipIds.Clear();
            selectedClipIds.Add(clip.Id);
            selectedTrackId = track.Id;
            RaiseSelectionChanged();
            InvalidateVisual();
        }

        private void StepPlayhead(int frames, bool seconds)
        {
            float delta = seconds ? MathF.Sign(frames) : frames * sequence!.FrameDuration;
            SetPlayhead(sequence!.Playhead + delta, snap: !seconds);
            state.EnsureVisible(sequence.Playhead, LaneWidth());
        }

        // ============================== clip dragging ============================

        private void CaptureClipOrigins()
        {
            clipOrigins.Clear();
            foreach (AnimationClip clip in SelectedClips)
                clipOrigins[clip.Id] = new ClipOrigin(clip.Start, clip.Length, clip.InPoint);
        }

        private void MoveSelectedClips(Point point)
        {
            if (sequence == null) return;
            float pointerTime = state.XToTime(point.X);
            float desiredDelta = pointerTime - dragAnchorTime;

            if (SnapEnabled && dragClipId != null && clipOrigins.TryGetValue(dragClipId, out ClipOrigin anchor) &&
                dragTrack != null)
            {
                float desiredStart = anchor.Start + desiredDelta;
                float snapped = SnapValue(desiredStart);
                desiredDelta = snapped - anchor.Start;
                showSnapIndicator = true;
            }
            else
            {
                showSnapIndicator = false;
                snapIndicator = float.NaN;
            }

            float allowedDelta = desiredDelta;
            foreach (AnimationTrack track in sequence.Tracks)
            {
                List<AnimationClip> moving = [.. track.Clips.Where(clip => clipOrigins.ContainsKey(clip.Id))];
                if (moving.Count == 0) continue;
                allowedDelta = ClampGroupDelta(track, moving, allowedDelta);
            }

            foreach (AnimationTrack track in sequence.Tracks)
            {
                foreach (AnimationClip clip in track.Clips)
                {
                    if (!clipOrigins.TryGetValue(clip.Id, out ClipOrigin origin)) continue;
                    clip.Start = Math.Max(0f, origin.Start + allowedDelta);
                }
            }
            foreach (AnimationTrack track in sequence.Tracks) track.SortClips();
            InvalidateVisual();
            PlayheadChanged?.Invoke();
        }

        private static float ClampGroupDelta(AnimationTrack track, List<AnimationClip> moving, float desiredDelta)
        {
            float minimum = float.NegativeInfinity;
            float maximum = float.PositiveInfinity;
            HashSet<string> movingIds = [.. moving.Select(clip => clip.Id)];

            foreach (AnimationClip clip in moving)
            {
                float previousEnd = 0f;
                float nextStart = float.PositiveInfinity;
                foreach (AnimationClip other in track.Clips)
                {
                    if (movingIds.Contains(other.Id)) continue;
                    if (other.End <= clip.Start + 1e-4f) previousEnd = Math.Max(previousEnd, other.End);
                    if (other.Start >= clip.End - 1e-4f) nextStart = Math.Min(nextStart, other.Start);
                }
                minimum = Math.Max(minimum, previousEnd - clip.Start);
                maximum = Math.Min(maximum, nextStart - clip.End);
                minimum = Math.Max(minimum, -clip.Start);
            }

            if (float.IsPositiveInfinity(maximum)) maximum = float.MaxValue;
            return Math.Clamp(desiredDelta, minimum, Math.Max(minimum, maximum));
        }

        private void TrimSelectedClipLeft(Point point)
        {
            if (sequence == null || dragClipId == null || dragTrack == null) return;
            if (!clipOrigins.TryGetValue(dragClipId, out ClipOrigin origin)) return;
            AnimationClip? clip = dragTrack.Clips.FirstOrDefault(candidate => candidate.Id == dragClipId);
            if (clip == null) return;

            float pointerTime = SnapEnabled ? SnapValue(state.XToTime(point.X)) : state.XToTime(point.X);
            float delta = pointerTime - dragAnchorTime;
            float previousEnd = 0f;
            foreach (AnimationClip other in dragTrack.Clips)
                if (other.Id != clip.Id && other.End <= origin.Start + 1e-4f)
                    previousEnd = Math.Max(previousEnd, other.End);

            float minimum = Math.Max(-origin.InPoint, Math.Max(previousEnd - origin.Start, -origin.Start));
            float maximum = origin.Length - sequence.FrameDuration;
            delta = Math.Clamp(delta, minimum, maximum);

            clip.Start = origin.Start + delta;
            clip.InPoint = origin.InPoint + delta;
            clip.Length = origin.Length - delta;
            InvalidateVisual();
            PlayheadChanged?.Invoke();
        }

        private void TrimSelectedClipRight(Point point)
        {
            if (sequence == null || dragClipId == null || dragTrack == null) return;
            if (!clipOrigins.TryGetValue(dragClipId, out ClipOrigin origin)) return;
            AnimationClip? clip = dragTrack.Clips.FirstOrDefault(candidate => candidate.Id == dragClipId);
            if (clip == null) return;

            float pointerTime = SnapEnabled ? SnapValue(state.XToTime(point.X)) : state.XToTime(point.X);
            float delta = pointerTime - dragAnchorTime;
            float nextStart = sequence.Duration;
            foreach (AnimationClip other in dragTrack.Clips)
                if (other.Id != clip.Id && other.Start >= origin.Start + origin.Length - 1e-4f)
                    nextStart = Math.Min(nextStart, other.Start);

            float minimum = sequence.FrameDuration - origin.Length;
            float maximum = nextStart - origin.Start - origin.Length;
            delta = Math.Clamp(delta, minimum, Math.Max(minimum, maximum));

            clip.Length = origin.Length + delta;
            InvalidateVisual();
            PlayheadChanged?.Invoke();
        }

        // ================================ snapping ===============================

        private float SnapValue(float time)
        {
            if (!SnapEnabled || sequence == null) return time;
            float best = float.NaN;
            float bestDistance = float.MaxValue;
            void Consider(float candidate)
            {
                if (candidate < 0f || candidate > sequence.Duration) return;
                float distance = (float)Math.Abs(state.TimeToX(candidate) - state.TimeToX(time));
                if (distance > SnapDistancePixels || distance >= bestDistance) return;
                best = candidate;
                bestDistance = distance;
            }

            Consider(Math.Clamp(sequence.SnapToFrame(time), 0f, sequence.Duration));
            Consider(sequence.Playhead);
            Consider(sequence.InPoint);
            Consider(sequence.OutPoint);
            foreach (AnimationTrack track in sequence.Tracks)
            {
                foreach (AnimationClip clip in track.Clips)
                {
                    Consider(clip.Start);
                    Consider(clip.End);
                }
            }

            if (float.IsNaN(best))
            {
                showSnapIndicator = false;
                snapIndicator = float.NaN;
                return time;
            }

            snapIndicator = best;
            showSnapIndicator = true;
            return best;
        }

        // ================================= hover =================================

        private void UpdateHover(Point point)
        {
            HoverPart part = HoverPart.None;
            int trackIndex = -1;
            string? clipId = null;
            Cursor cursor = DefaultCursor;

            if (point.Y < RulerHeight)
            {
                if (point.X < AnimationTimelineState.HeaderWidth)
                {
                    if (AddTrackButtonBounds().Contains(point))
                    {
                        part = HoverPart.AddTrack;
                        cursor = HandCursor;
                    }
                }
                else if (sequence != null)
                {
                    part = HoverPart.Ruler;
                    if (Math.Abs(point.X - state.TimeToX(sequence.InPoint)) <= 5) part = HoverPart.RangeIn;
                    else if (Math.Abs(point.X - state.TimeToX(sequence.OutPoint)) <= 5) part = HoverPart.RangeOut;
                    cursor = part == HoverPart.Ruler ? HandCursor : TrimCursor;
                }
            }
            else if (point.X < AnimationTimelineState.HeaderWidth)
            {
                trackIndex = TrackIndexAt(point.Y);
                if (trackIndex >= 0 && sequence != null && trackIndex < sequence.Tracks.Count)
                {
                    double rowY = RulerHeight - scrollY + (trackIndex * TrackHeight);
                    Rect muteRect = new(AnimationTimelineState.HeaderWidth - 44,
                        rowY + ((TrackHeight - 16) * 0.5), 16, 16);
                    Rect lockRect = new(AnimationTimelineState.HeaderWidth - 22,
                        rowY + ((TrackHeight - 16) * 0.5), 16, 16);
                    part = HoverPart.TrackHeader;
                    if (muteRect.Contains(point)) part = HoverPart.Mute;
                    else if (lockRect.Contains(point)) part = HoverPart.Lock;
                    if (part is HoverPart.Mute or HoverPart.Lock) cursor = HandCursor;
                }
            }
            else if (FindClip(point, out AnimationTrack? hoverTrack, out AnimationClip? hoverClip,
                         out bool leftEdge, out bool rightEdge) && hoverTrack != null && hoverClip != null)
            {
                trackIndex = sequence!.Tracks.IndexOf(hoverTrack);
                clipId = hoverClip.Id;
                part = leftEdge ? HoverPart.ClipLeft : rightEdge ? HoverPart.ClipRight : HoverPart.Clip;
                if (leftEdge || rightEdge) cursor = TrimCursor;
            }
            else
            {
                trackIndex = TrackIndexAt(point.Y);
                part = HoverPart.Lane;
                cursor = HandCursor;
            }

            bool changed = part != hoveredPart || trackIndex != hoveredTrackIndex || clipId != hoveredClipId;
            hoveredPart = part;
            hoveredTrackIndex = trackIndex;
            hoveredClipId = clipId;
            Cursor = cursor;
            if (changed) InvalidateVisual();
        }

        private int TrackIndexAt(double y)
        {
            if (sequence == null || y < RulerHeight || y > Bounds.Height) return -1;
            double local = (y - RulerHeight) + scrollY;
            int index = (int)Math.Floor(local / TrackHeight);
            return index >= 0 && index < sequence.Tracks.Count ? index : -1;
        }

        private bool FindClip(Point point, out AnimationTrack? track, out AnimationClip? clip,
            out bool leftEdge, out bool rightEdge)
        {
            track = null;
            clip = null;
            leftEdge = false;
            rightEdge = false;
            if (sequence == null || point.X < AnimationTimelineState.HeaderWidth) return false;

            int trackIndex = TrackIndexAt(point.Y);
            if (trackIndex < 0) return false;
            track = sequence.Tracks[trackIndex];

            // Later clips are drawn on top, so hit test from the end of the list.
            for (int i = track.Clips.Count - 1; i >= 0; i--)
            {
                AnimationClip candidate = track.Clips[i];
                double x1 = state.TimeToX(candidate.Start);
                double x2 = state.TimeToX(candidate.End);
                if (point.X < x1 || point.X > x2) continue;
                clip = candidate;
                leftEdge = point.X - x1 <= TrimHandleWidth;
                rightEdge = x2 - point.X <= TrimHandleWidth;
                return true;
            }
            return false;
        }

        private Rect AddTrackButtonBounds() =>
            new(AnimationTimelineState.HeaderWidth - 26, (RulerHeight - 18) * 0.5, 18, 18);

        private double MaxScrollY() =>
            Math.Max(0, (VisibleTrackCount * TrackHeight) - LaneHeight());

        private AnimationTrack? TrackOf(AnimationClip clip) =>
            sequence?.Tracks.FirstOrDefault(track => track.Clips.Contains(clip));

        // ================================ menus ==================================

        private void ShowContextMenu(Point point)
        {
            if (sequence == null) return;

            if (point.Y < RulerHeight)
            {
                ShowRulerMenu();
                return;
            }

            if (point.X < AnimationTimelineState.HeaderWidth)
            {
                int trackIndex = TrackIndexAt(point.Y);
                if (trackIndex >= 0 && trackIndex < sequence.Tracks.Count)
                {
                    AnimationTrack track = sequence.Tracks[trackIndex];
                    selectedTrackId = track.Id;
                    RaiseSelectionChanged();
                    InvalidateVisual();
                    ShowTrackMenu(track, point);
                }
                else
                {
                    ShowAddTrackMenu();
                }
                return;
            }

            if (FindClip(point, out AnimationTrack? hitTrack, out AnimationClip? hitClip,
                    out _, out _) && hitTrack != null && hitClip != null)
            {
                if (!selectedClipIds.Contains(hitClip.Id))
                {
                    selectedClipIds.Clear();
                    selectedClipIds.Add(hitClip.Id);
                    selectedTrackId = hitTrack.Id;
                    RaiseSelectionChanged();
                    InvalidateVisual();
                }
                ShowClipMenu();
                return;
            }

            int laneIndex = TrackIndexAt(point.Y);
            AnimationTrack? laneTrack = laneIndex >= 0 ? sequence.Tracks[laneIndex] : null;
            if (laneTrack != null) selectedTrackId = laneTrack.Id;
            ShowLaneMenu(laneTrack, point);
        }

        private void ShowAddTrackMenu()
        {
            ContextMenu menu = EditorMenus.Create();
            menu.Items.Add(EditorMenus.HeaderItem("Animation Track from Selection",
                MaterialIconKind.PlusBox, () => AddTrackFromSelectedEntity()));
            menu.Items.Add(EditorMenus.HeaderItem("Empty Animation Track",
                MaterialIconKind.PlaylistPlus, AddEmptyTrack));
            menu.Placement = PlacementMode.Pointer;
            menu.Open(this);
        }

        private void ShowRulerMenu()
        {
            ContextMenu menu = EditorMenus.Create();
            float playhead = sequence!.Playhead;
            menu.Items.Add(EditorMenus.HeaderItem("Set In at Playhead", MaterialIconKind.ArrowCollapseLeft,
                () => EditOnce("Set in point", () =>
                {
                    sequence.InPoint = Math.Min(playhead, sequence.OutPoint - sequence.FrameDuration);
                    sequence.InPoint = Math.Max(0f, sequence.InPoint);
                })));
            menu.Items.Add(EditorMenus.HeaderItem("Set Out at Playhead", MaterialIconKind.ArrowCollapseRight,
                () => EditOnce("Set out point", () =>
                {
                    sequence.OutPoint = Math.Max(playhead, sequence.InPoint + sequence.FrameDuration);
                    sequence.OutPoint = Math.Min(sequence.Duration, sequence.OutPoint);
                })));
            menu.Items.Add(new Separator());
            menu.Items.Add(EditorMenus.HeaderItem("Fit Range to Content", MaterialIconKind.FitToPage,
                FitRangeToContent));
            menu.Items.Add(EditorMenus.HeaderItem("Go to Start", MaterialIconKind.SkipPrevious,
                () => SetPlayhead(sequence.InPoint)));
            menu.Items.Add(EditorMenus.HeaderItem("Go to End", MaterialIconKind.SkipNext,
                () => SetPlayhead(sequence.OutPoint)));
            menu.Placement = PlacementMode.Pointer;
            menu.Open(this);
        }

        private void ShowTrackMenu(AnimationTrack track, Point point)
        {
            ContextMenu menu = EditorMenus.Create();
            bool locked = track.Locked;
            MenuItem addClipItem = EditorMenus.HeaderItem("Add Clip at Playhead", MaterialIconKind.MoviePlus,
                () => AddClip(track, sequence!.Playhead, 2f));
            addClipItem.IsEnabled = !locked;
            menu.Items.Add(addClipItem);

            MenuItem propertyMenu = new()
            {
                Header = "Animate Property",
                Icon = new Material.Icons.Avalonia.MaterialIcon
                {
                    Kind = MaterialIconKind.Animation,
                    Width = 16,
                    Height = 16,
                },
            };
            foreach (MenuItem entry in BuildPropertyMenuItems(track)) propertyMenu.Items.Add(entry);
            if (propertyMenu.Items.Count == 0)
                propertyMenu.Items.Add(new MenuItem { Header = "No animatable components", IsEnabled = false });
            menu.Items.Add(propertyMenu);
            MenuItem keyItem = EditorMenus.HeaderItem("Key Existing Properties", MaterialIconKind.KeyPlus,
                () => KeyTrackProperties(track));
            keyItem.IsEnabled = !locked;
            menu.Items.Add(keyItem);
            menu.Items.Add(EditorMenus.HeaderItem("Bind to Selected Entity", MaterialIconKind.Link,
                () => BindTrackToSelectedEntity(track)));
            if (track.BoundEntityId != null)
            {
                menu.Items.Add(EditorMenus.HeaderItem("Clear Binding", MaterialIconKind.Close,
                    () => EditOnce("Unbind track", () =>
                    {
                        track.BoundEntityId = null;
                        track.BoundEntityName = null;
                    })));
            }
            menu.Items.Add(new Separator());
            menu.Items.Add(EditorMenus.HeaderItem(track.Muted ? "Unmute Track" : "Mute Track",
                track.Muted ? MaterialIconKind.VolumeHigh : MaterialIconKind.VolumeOff,
                () => EditOnce(track.Muted ? "Unmute track" : "Mute track", () => track.Muted = !track.Muted)));
            menu.Items.Add(EditorMenus.HeaderItem(track.Locked ? "Unlock Track" : "Lock Track",
                track.Locked ? MaterialIconKind.LockOpen : MaterialIconKind.Lock,
                () => EditOnce(track.Locked ? "Unlock track" : "Lock track", () => track.Locked = !track.Locked)));
            menu.Items.Add(new Separator());
            MenuItem removeItem = EditorMenus.HeaderItem("Remove Track", MaterialIconKind.Delete,
                () =>
                {
                    if (track.Locked)
                    {
                        StatusMessage?.Invoke("Track is locked.");
                        return;
                    }
                    EditOnce("Remove track", () =>
                    {
                        sequence!.RemoveTrack(track);
                        if (selectedTrackId == track.Id) selectedTrackId = null;
                        selectedClipIds.Clear();
                    });
                }, EditorColor.FromRGB((byte)220, (byte)120, (byte)110));
            removeItem.IsEnabled = !locked;
            menu.Items.Add(removeItem);
            menu.Placement = PlacementMode.Pointer;
            menu.Open(this);
        }

        private void ShowClipMenu()
        {
            ContextMenu menu = EditorMenus.Create();
            menu.Items.Add(EditorMenus.HeaderItem("Split at Playhead", MaterialIconKind.ContentCut,
                SplitSelectedAtPlayhead));
            menu.Items.Add(EditorMenus.HeaderItem("Duplicate", MaterialIconKind.ContentDuplicate,
                DuplicateSelectedClips));
            menu.Items.Add(EditorMenus.HeaderItem("Copy", MaterialIconKind.ContentCopy, CopySelectedClips));
            menu.Items.Add(new Separator());
            menu.Items.Add(EditorMenus.HeaderItem("Go to Clip Start", MaterialIconKind.SkipPrevious,
                () => SetPlayhead(SelectedClips.FirstOrDefault()?.Start ?? 0f)));
            menu.Items.Add(EditorMenus.HeaderItem("Go to Clip End", MaterialIconKind.SkipNext,
                () => SetPlayhead(SelectedClips.FirstOrDefault()?.End ?? 0f)));
            menu.Items.Add(new Separator());
            menu.Items.Add(EditorMenus.HeaderItem("Delete", MaterialIconKind.Delete, DeleteSelectedClips,
                EditorColor.FromRGB((byte)220, (byte)120, (byte)110)));
            menu.Placement = PlacementMode.Pointer;
            menu.Open(this);
        }

        private void ShowLaneMenu(AnimationTrack? track, Point point)
        {
            ContextMenu menu = EditorMenus.Create();
            if (track != null)
            {
                float time = state.XToTime(point.X);
                MenuItem addHereItem = EditorMenus.HeaderItem("Add Clip Here", MaterialIconKind.MoviePlus,
                    () => AddClip(track, time, 2f));
                addHereItem.IsEnabled = !track.Locked;
                menu.Items.Add(addHereItem);
                menu.Items.Add(new Separator());
                if (track.BoundEntityId is uint)
                {
                    MenuItem keyHereItem = EditorMenus.HeaderItem("Key Existing Properties", MaterialIconKind.KeyPlus,
                        () => KeyTrackProperties(track));
                    keyHereItem.IsEnabled = !track.Locked;
                    menu.Items.Add(keyHereItem);
                }
                menu.Items.Add(new Separator());
            }
            menu.Items.Add(EditorMenus.HeaderItem("Animation Track from Selection",
                MaterialIconKind.PlusBox, () => AddTrackFromSelectedEntity()));
            menu.Items.Add(EditorMenus.HeaderItem("Empty Animation Track",
                MaterialIconKind.PlaylistPlus, AddEmptyTrack));
            if (clipboardClips.Count > 0)
            {
                menu.Items.Add(new Separator());
                menu.Items.Add(EditorMenus.HeaderItem("Paste", MaterialIconKind.ContentPaste, PasteClips));
            }
            menu.Placement = PlacementMode.Pointer;
            menu.Open(this);
        }

        private List<MenuItem> BuildPropertyMenuItems(AnimationTrack track)
        {
            List<MenuItem> items = [];
            if (sequence == null || track.BoundEntityId is not { } entityId) return items;
            World? targetWorld = world ?? AnimationWorkspace.ResolveWorld(sequence);
            if (targetWorld == null || !targetWorld.EntityExists(entityId)) return items;

            foreach (IComponent component in targetWorld.GetAllComponents(entityId))
            {
                IReadOnlyList<AnimatableField> fields = AnimationFieldCatalog.GetFields(component.GetType());
                if (fields.Count == 0) continue;

                MenuItem group = new()
                {
                    Header = AnimationFieldCatalog.GetComponentDisplayName(component.GetType()),
                };
                foreach (AnimatableField field in fields)
                {
                    string label = field.DisplayName;
                    MenuItem item = EditorMenus.HeaderItem(label, MaterialIconKind.Animation,
                        () => AddPropertyToClip(track, field));
                    item.IsEnabled = !track.Locked;
                    group.Items.Add(item);
                }
                items.Add(group);
            }
            return items;
        }

        /// <summary>Adds a property to the clip under the playhead and keys its current value.</summary>
        /// <param name="track">Track to animate.</param>
        /// <param name="field">Field to add.</param>
        public void AddPropertyToClip(AnimationTrack track, AnimatableField field)
        {
            if (sequence == null) return;
            if (track.Locked)
            {
                StatusMessage?.Invoke("Track is locked.");
                return;
            }
            World? targetWorld = world ?? AnimationWorkspace.ResolveWorld(sequence);
            if (targetWorld == null || track.BoundEntityId is not { } entityId) return;
            IComponent? component = targetWorld.GetComponent(entityId, field.ComponentType);
            if (component == null)
            {
                StatusMessage?.Invoke($"{field.ComponentDisplayName} is not on the bound entity.");
                return;
            }

            // Snapshot before the clip exists: otherwise undoing Animate Property would remove
            // the property and keys but leave the auto-created clip behind on the track.
            BeginEdit();
            AnimationClip? clip = track.ClipAtTime(sequence.Playhead) ?? CreateClipAtPlayhead(track);
            if (clip == null)
            {
                EditSession?.Cancel();
                return;
            }
            AnimationProperty property = AnimationBinder.GetOrCreateProperty(clip, field);
            AnimationBinder.KeyField(clip, field, component, sequence.Playhead);
            CommitEdit($"Animate {field.DisplayName}");
            selectedTrackId = track.Id;
            selectedClipIds.Clear();
            selectedClipIds.Add(clip.Id);
            RaiseSelectionChanged();
            StatusMessage?.Invoke($"Animating {field.ComponentDisplayName} · {field.DisplayName} on {track.Name}.");
            InvalidateVisual();
        }

        /// <summary>Keys every property already present in the clip under the playhead.</summary>
        /// <param name="track">Track to key.</param>
        public void KeyTrackProperties(AnimationTrack track)
        {
            if (sequence == null) return;
            if (track.Locked)
            {
                StatusMessage?.Invoke("Track is locked.");
                return;
            }
            World? targetWorld = world ?? AnimationWorkspace.ResolveWorld(sequence);
            if (targetWorld == null || track.BoundEntityId is not { } entityId) return;

            // Snapshot before creating the auto clip so undo removes the clip too.
            BeginEdit();
            AnimationClip? clip = track.ClipAtTime(sequence.Playhead);
            if (clip == null)
            {
                clip = CreateClipAtPlayhead(track);
                if (clip == null)
                {
                    EditSession?.Cancel();
                    StatusMessage?.Invoke("No clip at the playhead to key into.");
                    return;
                }
            }

            int keyed = 0;
            foreach (AnimationProperty property in clip.Properties)
            {
                if (!AnimationBinder.TryGetComponent(targetWorld, entityId, property, out IComponent? component) ||
                    component == null) continue;
                if (AnimationBinder.KeyProperty(clip, property, component, sequence.Playhead)) keyed++;
            }
            CommitEdit(keyed == 1 ? "Key property" : $"Key {keyed} properties");
            StatusMessage?.Invoke(keyed == 0
                ? "This track has no animated properties yet. Use Animate Property first."
                : $"Keyed {keyed} propert{(keyed == 1 ? "y" : "ies")} at {sequence.FormatTime(sequence.Playhead)}.");
            InvalidateVisual();
        }

        /// <summary>Binds a track to the entity selected in the World window.</summary>
        /// <param name="track">Track to bind.</param>
        public void BindTrackToSelectedEntity(AnimationTrack track)
        {
            if (sequence == null) return;
            World? targetWorld = world ?? AnimationWorkspace.ResolveWorld(sequence);
            uint entityId = Selection.Entity;
            if (targetWorld == null || entityId == uint.MaxValue || !targetWorld.EntityExists(entityId))
            {
                StatusMessage?.Invoke("Select an entity in the World window first.");
                return;
            }
            string name = targetWorld.TryGetEntityName(entityId);
            if (string.IsNullOrWhiteSpace(name)) name = $"Entity {entityId}";
            EditOnce("Bind track", () =>
            {
                track.BoundEntityId = entityId;
                track.BoundEntityName = name;
            });
            StatusMessage?.Invoke($"Bound {track.Name} to {name}.");
            InvalidateVisual();
        }

        private AnimationClip? CreateClipAtPlayhead(AnimationTrack track)
        {
            if (sequence == null) return null;
            float start = sequence.SnapToFrame(sequence.Playhead);
            float length = Math.Min(2f, sequence.Duration - start);
            if (length < sequence.FrameDuration) return null;
            if (track.ClipOverlapping(start, start + length) != null) return null;
            return track.AddClip(start, length);
        }
    }
}
