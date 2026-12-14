//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Horizontal zoom/scroll shared by the timeline and the key editor, so keys drawn in the
    /// lower pane line up with the clips they belong to.
    /// </summary>
    /// <remarks>
    /// The header column width is part of the mapping: both controls leave the same fixed
    /// label column on the left and map sequence seconds into the remaining lane area.
    /// </remarks>
    public sealed class AnimationTimelineState
    {
        /// <summary>Width of the track/channel label column, in device-independent pixels.</summary>
        public const double HeaderWidth = 224;

        /// <summary>Smallest zoom: a little under two pixels per second.</summary>
        public const double MinPixelsPerSecond = 2;

        /// <summary>Largest zoom: about one pixel per frame at 240 fps.</summary>
        public const double MaxPixelsPerSecond = 8000;

        /// <summary>Time at the left edge of the lane area, in seconds.</summary>
        public double ScrollSeconds { get; set; }

        /// <summary>Horizontal zoom.</summary>
        public double PixelsPerSecond { get; set; } = 120;

        /// <summary>Raised when the zoom/scroll changes.</summary>
        public event Action? ViewChanged;

        /// <summary>Maps a sequence time to an x coordinate inside a control.</summary>
        /// <param name="time">Sequence time in seconds.</param>
        /// <returns>Horizontal position in control pixels.</returns>
        public double TimeToX(float time) => HeaderWidth + ((time - ScrollSeconds) * PixelsPerSecond);

        /// <summary>Maps an x coordinate inside a control back to sequence time.</summary>
        /// <param name="x">Horizontal position in control pixels.</param>
        /// <returns>Sequence time in seconds.</returns>
        public float XToTime(double x) => (float)(ScrollSeconds + ((x - HeaderWidth) / PixelsPerSecond));

        /// <summary>Converts a pixel distance to a duration.</summary>
        /// <param name="pixels">Distance in pixels.</param>
        public double PixelsToSeconds(double pixels) => pixels / PixelsPerSecond;

        /// <summary>Converts a duration to a pixel distance.</summary>
        /// <param name="seconds">Duration in seconds.</param>
        public double SecondsToPixels(double seconds) => seconds * PixelsPerSecond;

        /// <summary>Zooms around a fixed anchor, keeping the time under the anchor still.</summary>
        /// <param name="anchorX">Control x the zoom should be centred on.</param>
        /// <param name="factor">Multiplier, greater than one zooms in.</param>
        public void ZoomAt(double anchorX, double factor)
        {
            double anchorTime = XToTime(anchorX);
            double next = Math.Clamp(PixelsPerSecond * factor, MinPixelsPerSecond, MaxPixelsPerSecond);
            if (Math.Abs(next - PixelsPerSecond) < 1e-9) return;
            PixelsPerSecond = next;
            ScrollSeconds = anchorTime - ((anchorX - HeaderWidth) / PixelsPerSecond);
            RaiseChanged();
        }

        /// <summary>Scrolls by a number of pixels.</summary>
        /// <param name="pixels">Positive scrolls later in time.</param>
        public void ScrollByPixels(double pixels)
        {
            if (Math.Abs(pixels) < 0.01) return;
            ScrollSeconds += PixelsToSeconds(pixels);
            RaiseChanged();
        }

        /// <summary>Frames a time range so it fills a lane width.</summary>
        /// <param name="start">Range start in seconds.</param>
        /// <param name="end">Range end in seconds.</param>
        /// <param name="laneWidth">Visible lane width in pixels.</param>
        /// <param name="padding">Extra space on both sides, as a fraction of the range.</param>
        public void FrameRange(float start, float end, double laneWidth, double padding = 0.04)
        {
            if (laneWidth <= 1) return;
            float span = Math.Max(0.1f, end - start);
            float paddedSpan = span * (float)(1 + (padding * 2));
            PixelsPerSecond = Math.Clamp(laneWidth / paddedSpan, MinPixelsPerSecond, MaxPixelsPerSecond);
            // Time before zero does not exist, so the range always frames from the sequence
            // start rather than leaving an empty band to the left of it.
            ScrollSeconds = Math.Max(0, start - (span * padding));
            RaiseChanged();
        }

        /// <summary>Keeps a time visible, scrolling by pages when the playhead leaves the view.</summary>
        /// <param name="time">Time to reveal.</param>
        /// <param name="laneWidth">Visible lane width in pixels.</param>
        public void EnsureVisible(float time, double laneWidth)
        {
            if (laneWidth <= 1) return;
            double viewSeconds = PixelsToSeconds(laneWidth);
            double x = time - ScrollSeconds;
            if (x >= 0 && x <= viewSeconds) return;

            // Put the playhead a tenth of a screen in from the edge rather than exactly on it,
            // so following playback does not stutter between pages at the same time.
            ScrollSeconds = Math.Max(0, time - (viewSeconds * 0.1));
            RaiseChanged();
        }

        /// <summary>Relays a change made by the owning control.</summary>
        public void RaiseChanged() => ViewChanged?.Invoke();
    }
}
