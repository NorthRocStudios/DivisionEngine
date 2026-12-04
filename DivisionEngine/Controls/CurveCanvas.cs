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
using DivisionEngine.MathUtilities;
using Material.Icons;
using System;
using System.Collections.Generic;
using System.Globalization;
using Math = System.Math;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Event data for an edit made through the curve field. <see cref="Curve"/> is always a
    /// snapshot: the canvas keeps editing its own working copy, so listeners can safely store
    /// or compare the value without it changing underneath them.
    /// </summary>
    /// <remarks>Creates event data for a curve snapshot.</remarks>
    /// <param name="curve">Snapshot of the edited curve.</param>
    public sealed class CurveChangedEventArgs(Curve curve) : EventArgs
    {
        /// <summary>Snapshot of the curve after the edit.</summary>
        public Curve Curve { get; } = curve;
    }

    /// <summary>
    /// Custom-drawn curve editor used by the Properties window. It renders a Unity-style
    /// animation curve graph and supports the interactions artists expect: dragging keys,
    /// dragging in/out tangent handles, double-clicking to add a key, a right-click menu for
    /// key operations, wheel zoom, and middle/empty-space dragging to pan.
    /// </summary>
    public sealed class CurveCanvas : Control
    {
        private enum DragMode
        {
            None,
            Key,
            InTangent,
            OutTangent,
            Pan,
        }

        private static readonly Typeface LabelTypeface = new(FontFamily.Default);
        private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);
        private static readonly Cursor CrossCursor = new(StandardCursorType.Cross);
        private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
        private static readonly Cursor PanCursor = new(StandardCursorType.SizeAll);

        private static readonly IBrush CanvasBackground = EditorColor.FromRGB(27, 27, 27);
        private static readonly IBrush MinorGrid = EditorColor.FromRGB(38, 38, 38);
        private static readonly IBrush MajorGrid = EditorColor.FromRGB(48, 48, 48);
        private static readonly IBrush AxisLine = EditorColor.FromRGB(62, 68, 70);
        private static readonly IBrush LabelBrush = EditorColor.FromRGB(112, 112, 112);
        private static readonly IBrush CurveAccent = EditorColor.FromRGB(92, 196, 224);
        private static readonly IBrush CurveGlow = new SolidColorBrush(Color.FromArgb(48, 84, 182, 214));
        private static readonly IBrush CurveFill = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(54, 76, 170, 200), 0),
                new GradientStop(Color.FromArgb(0, 76, 170, 200), 1),
            },
        };
        private static readonly IBrush KeyFill = EditorColor.FromRGB(222, 222, 222);
        private static readonly IBrush KeySelectedFill = EditorColor.FromRGB(255, 198, 84);
        private static readonly IBrush KeyBorder = EditorColor.FromRGB(12, 12, 12);
        private static readonly IBrush KeyGlow = new SolidColorBrush(Color.FromArgb(48, 255, 198, 84));
        private static readonly IBrush TangentOut = EditorColor.FromRGB(128, 182, 214);
        private static readonly IBrush TangentIn = EditorColor.FromRGB(214, 168, 128);
        private static readonly IBrush TangentLine = EditorColor.FromRGB(84, 96, 104);
        private static readonly IBrush EmptyText = EditorColor.FromRGB(120, 120, 120);
        private static readonly IBrush ExtrapolationTint = new SolidColorBrush(Color.FromArgb(26, 0, 0, 0));

        private Curve curve = new();
        private int selectedIndex = -1;
        private int hoverKeyIndex = -1;
        private DragMode dragMode;
        private Point dragStart;
        private Point pointerPosition;
        private double panStartMinTime, panStartMaxTime, panStartMinValue, panStartMaxValue;
        private float dragMinimumTime, dragMaximumTime;

        private float viewMinTime = 0f, viewMaxTime = 1f;
        private float viewMinValue = 0f, viewMaxValue = 1f;

        /// <summary>Creates a curve canvas with an empty curve.</summary>
        public CurveCanvas()
        {
            ClipToBounds = true;
            Focusable = true;
            Cursor = CrossCursor;
            Height = 150;
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            SizeChanged += (_, _) => InvalidateVisual();
            FrameAll();
        }

        /// <summary>Raised after the working curve is edited. Carries a snapshot.</summary>
        public event EventHandler<CurveChangedEventArgs>? CurveChanged;

        /// <summary>Raised when the selected key changes.</summary>
        public event EventHandler? SelectionChanged;

        /// <summary>
        /// The curve being edited. Assign through <see cref="SetCurve"/> so the canvas keeps
        /// an isolated copy instead of mutating the component's stored curve in place.
        /// </summary>
        public Curve Curve => curve;

        /// <summary>Index of the selected key, or -1 when nothing is selected.</summary>
        public int SelectedIndex => selectedIndex;

        /// <summary>
        /// Replaces the working copy. The incoming curve is cloned, so the caller can keep
        /// treating its instance as immutable.
        /// </summary>
        /// <param name="value">Curve to edit.</param>
        /// <param name="frame">True to reset the view around the new curve's keys.</param>
        public void SetCurve(Curve? value, bool frame = false)
        {
            curve = value?.Clone() ?? new Curve();
            selectedIndex = curve.Length == 0 ? -1 : Math.Clamp(selectedIndex, 0, curve.Length - 1);
            hoverKeyIndex = -1;
            if (frame) FrameAll();
            else InvalidateVisual();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Frames the view around every key.</summary>
        public void FrameAll()
        {
            if (curve.Length == 0)
            {
                viewMinTime = 0f;
                viewMaxTime = 1f;
                viewMinValue = 0f;
                viewMaxValue = 1f;
                InvalidateVisual();
                return;
            }

            float minTime = float.PositiveInfinity, maxTime = float.NegativeInfinity;
            float minValue = float.PositiveInfinity, maxValue = float.NegativeInfinity;
            for (int i = 0; i < curve.Length; i++)
            {
                CurveKey key = curve[i];
                minTime = MathF.Min(minTime, key.time);
                maxTime = MathF.Max(maxTime, key.time);
                minValue = MathF.Min(minValue, key.value);
                maxValue = MathF.Max(maxValue, key.value);
            }

            float timeRange = maxTime - minTime;
            if (timeRange < 1e-4f) timeRange = MathF.Max(1f, MathF.Abs(maxTime) * 0.5f);
            float timePadding = timeRange * 0.1f;
            viewMinTime = minTime - timePadding;
            viewMaxTime = maxTime + timePadding;

            float valueRange = maxValue - minValue;
            if (valueRange < 1e-4f) valueRange = MathF.Max(1f, MathF.Abs(maxValue) * 0.5f);
            float valuePadding = valueRange * 0.18f;
            viewMinValue = minValue - valuePadding;
            viewMaxValue = maxValue + valuePadding;

            InvalidateVisual();
        }

        /// <summary>Adds a key at the centre of the current view, on the curve's value there.</summary>
        public void AddKeyAtViewCenter()
        {
            if (curve.Length == 0)
            {
                AddKeyAtTime(0f, 0f);
                return;
            }

            float range = viewMaxTime - viewMinTime;
            float time = FindFreeTimeNear((viewMinTime + viewMaxTime) * 0.5f, range);
            AddKeyAtTime(time, curve.Evaluate(time));
        }

        private float FindFreeTimeNear(float time, float range)
        {
            // The centre of the frame can land exactly on an existing key (a single-key
            // curve frames the key at its own centre). Step sideways until a spot with
            // no key is found so pressing Add always adds a key.
            float step = MathF.Max(range * 0.06f, 1e-4f);
            for (int i = 0; i <= 8; i++)
            {
                float after = time + (step * i);
                if (!HasKeyNear(after, step * 0.5f)) return after;

                float before = time - (step * (i + 1));
                if (!HasKeyNear(before, step * 0.5f)) return before;
            }
            return time;
        }

        private bool HasKeyNear(float time, float tolerance)
        {
            for (int i = 0; i < curve.Length; i++)
                if (MathF.Abs(curve[i].time - time) <= tolerance) return true;
            return false;
        }

        /// <summary>Smooths the selected key, or every key when nothing is selected.</summary>
        public void SmoothSelected()
        {
            if (curve.Length == 0) return;

            if (selectedIndex >= 0 && selectedIndex < curve.Length)
            {
                curve.SmoothTangents(selectedIndex, 1f);
            }
            else
            {
                for (int i = 0; i < curve.Length; i++) curve.SmoothTangents(i, 1f);
            }
            RaiseCurveChanged();
        }

        /// <summary>Deletes the selected key, if any.</summary>
        public void RemoveSelected()
        {
            if (selectedIndex < 0 || selectedIndex >= curve.Length) return;

            int removed = selectedIndex;
            curve.RemoveKey(removed);
            selectedIndex = curve.Length == 0 ? -1 : Math.Min(removed, curve.Length - 1);
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            RaiseCurveChanged();
        }

        /// <summary>Replaces the curve with a preset, keeping the current wrap modes.</summary>
        /// <param name="preset">Preset keys to copy.</param>
        public void ApplyPreset(Curve preset)
        {
            CurveWrapMode pre = curve.PreWrapMode;
            CurveWrapMode post = curve.PostWrapMode;
            curve = preset.Clone();
            curve.PreWrapMode = pre;
            curve.PostWrapMode = post;
            selectedIndex = curve.Length == 0 ? -1 : curve.Length - 1;
            FrameAll();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            RaiseCurveChanged();
        }

        /// <inheritdoc />
        public override void Render(DrawingContext context)
        {
            base.Render(context);

            Rect bounds = new(Bounds.Size);
            context.FillRectangle(CanvasBackground, bounds);
            if (bounds.Width < 40 || bounds.Height < 40) return;

            Rect plot = GetPlotRect(bounds);
            DrawGrid(context, plot);
            DrawExtrapolation(context, plot);
            DrawCurve(context, plot);
            DrawKeys(context, plot);
        }

        #region drawing

        private static Rect GetPlotRect(Rect bounds) => new(36, 8,
            Math.Max(1, bounds.Width - 44), Math.Max(1, bounds.Height - 26));

        private void DrawGrid(DrawingContext context, Rect plot)
        {
            float timeRange = viewMaxTime - viewMinTime;
            float valueRange = viewMaxValue - viewMinValue;
            if (timeRange <= 0f || valueRange <= 0f || plot.Width <= 2 || plot.Height <= 2) return;

            float timeStep = NiceStep(timeRange, 5);
            float valueStep = NiceStep(valueRange, 4);

            float minorTime = timeStep / 5f;
            if (minorTime > 0f && (minorTime / timeRange) * plot.Width >= 5.5)
            {
                float start = MathF.Floor(viewMinTime / minorTime) * minorTime;
                int steps = Math.Clamp(
                    (int)MathF.Ceiling((viewMaxTime - start) / minorTime) + 1, 0, 512);
                for (int i = 0; i < steps; i++)
                {
                    float time = start + (minorTime * i);
                    double x = TimeToX(time, plot);
                    if (x < plot.Left - 1 || x > plot.Right + 1) continue;
                    bool major = MathF.Abs(time / timeStep - MathF.Round(time / timeStep)) < 1e-3f;
                    context.DrawLine(new Pen(major ? MajorGrid : MinorGrid, 1),
                        new Point(Math.Floor(x) + 0.5, plot.Top),
                        new Point(Math.Floor(x) + 0.5, plot.Bottom));
                }
            }

            float minorValue = valueStep / 5f;
            if (minorValue > 0f && (minorValue / valueRange) * plot.Height >= 5.5)
            {
                float start = MathF.Floor(viewMinValue / minorValue) * minorValue;
                int steps = Math.Clamp(
                    (int)MathF.Ceiling((viewMaxValue - start) / minorValue) + 1, 0, 512);
                for (int i = 0; i < steps; i++)
                {
                    float value = start + (minorValue * i);
                    double y = ValueToY(value, plot);
                    if (y < plot.Top - 1 || y > plot.Bottom + 1) continue;
                    bool major = MathF.Abs(value / valueStep - MathF.Round(value / valueStep)) < 1e-3f;
                    context.DrawLine(new Pen(major ? MajorGrid : MinorGrid, 1),
                        new Point(plot.Left, Math.Floor(y) + 0.5),
                        new Point(plot.Right, Math.Floor(y) + 0.5));
                }
            }

            // Zero axes are brighter so the reader can see sign at a glance.
            if (viewMinTime <= 0f && viewMaxTime >= 0f)
            {
                double x = TimeToX(0f, plot);
                context.DrawLine(new Pen(AxisLine, 1.2),
                    new Point(Math.Floor(x) + 0.5, plot.Top), new Point(Math.Floor(x) + 0.5, plot.Bottom));
            }
            if (viewMinValue <= 0f && viewMaxValue >= 0f)
            {
                double y = ValueToY(0f, plot);
                context.DrawLine(new Pen(AxisLine, 1.2),
                    new Point(plot.Left, Math.Floor(y) + 0.5), new Point(plot.Right, Math.Floor(y) + 0.5));
            }

            DrawTimeLabels(context, plot, timeStep);
            DrawValueLabels(context, plot, valueStep);
        }

        private void DrawTimeLabels(DrawingContext context, Rect plot, float step)
        {
            double lastRight = double.NegativeInfinity;
            float start = MathF.Ceiling(viewMinTime / step) * step;
            int steps = Math.Clamp((int)MathF.Ceiling((viewMaxTime - start) / step) + 1, 0, 64);
            for (int i = 0; i < steps; i++)
            {
                float time = start + (step * i);
                double x = TimeToX(time, plot);
                if (x < plot.Left + 6 || x > plot.Right - 6) continue;

                FormattedText text = FormatAxis(FormatAxisNumber(time));
                if (x - (text.Width / 2) < lastRight + 4) continue;

                context.DrawText(text,
                    new Point(x - (text.Width / 2), plot.Bottom + 3));
                lastRight = x + (text.Width / 2);
            }

            if (viewMinTime <= 0f && viewMaxTime >= 0f)
            {
                // Keep the origin labelled even when the regular step skipped it.
                double x = TimeToX(0f, plot);
                if (x > plot.Left + 6 && x < plot.Right - 6 && x < lastRight + 4)
                {
                    FormattedText origin = FormatAxis("0");
                    context.DrawText(origin, new Point(x - (origin.Width / 2), plot.Bottom + 3));
                }
            }
        }

        private void DrawValueLabels(DrawingContext context, Rect plot, float step)
        {
            double lastBottom = double.PositiveInfinity;
            float start = MathF.Ceiling(viewMinValue / step) * step;
            int steps = Math.Clamp((int)MathF.Ceiling((viewMaxValue - start) / step) + 1, 0, 64);
            for (int i = 0; i < steps; i++)
            {
                float value = start + (step * i);
                double y = ValueToY(value, plot);
                if (y < plot.Top + 6 || y > plot.Bottom - 6) continue;

                FormattedText text = FormatAxis(FormatAxisNumber(value));
                if (y + (text.Height / 2) > lastBottom - 2) continue;

                context.DrawText(text,
                    new Point(plot.Left - 5 - text.Width, y - (text.Height / 2)));
                lastBottom = y - (text.Height / 2);
            }
        }

        private void DrawExtrapolation(DrawingContext context, Rect plot)
        {
            if (curve.Length == 0) return;

            float firstTime = curve[0].time;
            float lastTime = curve[curve.Length - 1].time;
            double firstX = TimeToX(firstTime, plot);
            double lastX = TimeToX(lastTime, plot);

            if (firstX > plot.Left)
            {
                context.FillRectangle(ExtrapolationTint,
                    new Rect(plot.Left, plot.Top, Math.Min(firstX, plot.Right) - plot.Left, plot.Height));
                if (firstX <= plot.Right)
                {
                    context.DrawLine(new Pen(MajorGrid, 1, new DashStyle([3, 3], 0)),
                        new Point(Math.Floor(firstX) + 0.5, plot.Top),
                        new Point(Math.Floor(firstX) + 0.5, plot.Bottom));
                }
            }
            if (lastX < plot.Right)
            {
                context.FillRectangle(ExtrapolationTint,
                    new Rect(Math.Max(lastX, plot.Left), plot.Top, plot.Right - Math.Max(lastX, plot.Left), plot.Height));
                if (lastX >= plot.Left)
                {
                    context.DrawLine(new Pen(MajorGrid, 1, new DashStyle([3, 3], 0)),
                        new Point(Math.Floor(lastX) + 0.5, plot.Top),
                        new Point(Math.Floor(lastX) + 0.5, plot.Bottom));
                }
            }
        }

        private void DrawCurve(DrawingContext context, Rect plot)
        {
            if (curve.Length == 0)
            {
                double zeroY = ValueToY(0f, plot);
                if (zeroY >= plot.Top && zeroY <= plot.Bottom)
                {
                    context.DrawLine(new Pen(MajorGrid, 1, new DashStyle([4, 4], 0)),
                        new Point(plot.Left, Math.Floor(zeroY) + 0.5),
                        new Point(plot.Right, Math.Floor(zeroY) + 0.5));
                }

                FormattedText empty = FormatText("No keys", 11, EmptyText);
                FormattedText hint = FormatText("Double-click to add a key", 9.5,
                    EditorColor.FromRGB(92, 92, 92));
                context.DrawText(empty, new Point(
                    plot.Left + ((plot.Width - empty.Width) * 0.5),
                    plot.Top + ((plot.Height - empty.Height - hint.Height - 4) * 0.5)));
                context.DrawText(hint, new Point(
                    plot.Left + ((plot.Width - hint.Width) * 0.5),
                    plot.Top + ((plot.Height - empty.Height - hint.Height - 4) * 0.5) + empty.Height + 4));
                return;
            }

            int pointCount = (int)Math.Max(2, Math.Ceiling(plot.Width));
            float firstTime = curve[0].time;
            float lastTime = curve[curve.Length - 1].time;
            double firstX = TimeToX(firstTime, plot);
            double lastX = TimeToX(lastTime, plot);

            List<Point> mainPoints = [];
            List<Point> leftPoints = [];
            List<Point> rightPoints = [];
            for (int i = 0; i <= pointCount; i++)
            {
                double x = plot.Left + ((plot.Width * i) / pointCount);
                float time = XToTime(x, plot);
                Point point = new(x, ValueToY(curve.Evaluate(time), plot));
                if (x < firstX - 0.5) leftPoints.Add(point);
                else if (x > lastX + 0.5) rightPoints.Add(point);
                else mainPoints.Add(point);
            }

            // Pin the solid curve to the exact key positions, and end the extrapolation
            // runs there as well, so the keyed segment always reads as the authoritative one.
            if (firstX >= plot.Left - 0.5 && firstX <= plot.Right + 0.5)
                mainPoints.Insert(0, new Point(firstX, ValueToY(curve[0].value, plot)));
            if (lastX >= plot.Left - 0.5 && lastX <= plot.Right + 0.5)
                mainPoints.Add(new Point(lastX, ValueToY(curve[curve.Length - 1].value, plot)));
            if (leftPoints.Count > 0 && firstX >= plot.Left && firstX <= plot.Right)
                leftPoints.Add(new Point(firstX, ValueToY(curve[0].value, plot)));
            if (rightPoints.Count > 0 && lastX >= plot.Left && lastX <= plot.Right)
                rightPoints.Insert(0, new Point(lastX, ValueToY(curve[curve.Length - 1].value, plot)));

            using (context.PushClip(plot))
            {
                // Extrapolated segments are dashed and dim: they explain wrap behavior
                // without making a loop's boundary jump look like a flaw in the curve.
                IPen extrapolationPen = new Pen(
                    new SolidColorBrush(Color.FromArgb(96, 92, 196, 224)), 1.2,
                    new DashStyle([3, 3], 0));
                DrawPolyline(context, leftPoints, extrapolationPen);
                DrawPolyline(context, rightPoints, extrapolationPen);

                if (mainPoints.Count >= 2)
                {
                    StreamGeometry fill = new();
                    using (StreamGeometryContext fillContext = fill.Open())
                    {
                        fillContext.BeginFigure(new Point(mainPoints[0].X, plot.Bottom), true);
                        foreach (Point point in mainPoints) fillContext.LineTo(point);
                        fillContext.LineTo(new Point(mainPoints[^1].X, plot.Bottom));
                        fillContext.EndFigure(true);
                    }
                    context.DrawGeometry(CurveFill, null, fill);

                    StreamGeometry line = new();
                    using (StreamGeometryContext lineContext = line.Open())
                    {
                        lineContext.BeginFigure(mainPoints[0], false);
                        for (int i = 1; i < mainPoints.Count; i++) lineContext.LineTo(mainPoints[i]);
                        lineContext.EndFigure(false);
                    }

                    context.DrawGeometry(null, new Pen(CurveGlow, 4.5), line);
                    context.DrawGeometry(null, new Pen(CurveAccent, 1.8), line);
                }
            }
        }

        private static void DrawPolyline(DrawingContext context, List<Point> points, IPen pen)
        {
            if (points.Count < 2) return;

            StreamGeometry geometry = new();
            using (StreamGeometryContext geometryContext = geometry.Open())
            {
                geometryContext.BeginFigure(points[0], false);
                for (int i = 1; i < points.Count; i++) geometryContext.LineTo(points[i]);
                geometryContext.EndFigure(false);
            }
            context.DrawGeometry(null, pen, geometry);
        }

        private void DrawKeys(DrawingContext context, Rect plot)
        {
            if (curve.Length == 0) return;

            using (context.PushClip(plot))
            {
                if (selectedIndex >= 0 && selectedIndex < curve.Length)
                    DrawTangentHandles(context, plot, curve[selectedIndex], selectedIndex);

                for (int i = 0; i < curve.Length; i++)
                {
                    CurveKey key = curve[i];
                    Point center = new(TimeToX(key.time, plot), ValueToY(key.value, plot));
                    bool selected = i == selectedIndex;
                    bool hovered = i == hoverKeyIndex;
                    double radius = selected ? 5.2 : hovered ? 4.8 : 3.9;

                    if (selected)
                        context.DrawEllipse(KeyGlow, null, center, radius + 5, radius + 5);

                    context.DrawEllipse(selected ? KeySelectedFill : KeyFill,
                        new Pen(KeyBorder, 1.1), center, radius, radius);
                }
            }
        }

        private void DrawTangentHandles(DrawingContext context, Rect plot, CurveKey key, int index)
        {
            if (curve.Length < 2) return;

            Point center = new(TimeToX(key.time, plot), ValueToY(key.value, plot));
            if (index > 0)
            {
                Point handle = GetTangentHandlePoint(key, plot, incoming: true);
                context.DrawLine(new Pen(TangentLine, 1), center, handle);
                context.DrawEllipse(CanvasBackground, new Pen(TangentIn, 1.3), handle, 3.4, 3.4);
            }
            if (index < curve.Length - 1)
            {
                Point handle = GetTangentHandlePoint(key, plot, incoming: false);
                context.DrawLine(new Pen(TangentLine, 1), center, handle);
                context.DrawEllipse(CanvasBackground, new Pen(TangentOut, 1.3), handle, 3.4, 3.4);
            }
        }

        private Point GetTangentHandlePoint(CurveKey key, Rect plot, bool incoming)
        {
            float timeRange = viewMaxTime - viewMinTime;
            float valueRange = viewMaxValue - viewMinValue;
            float tangent = incoming ? key.inTangent : key.outTangent;
            float deltaTime = MathF.Max(timeRange * 0.12f, 1e-4f);

            // Keep steep handles on screen by shortening their time span; the handle still
            // maps back to the same slope when dragged.
            if (MathF.Abs(tangent) > 1e-5f && valueRange > 0f)
            {
                float maximumValueDelta = valueRange * 0.42f;
                float maximumTimeDelta = maximumValueDelta / MathF.Abs(tangent);
                deltaTime = MathF.Min(deltaTime, MathF.Max(maximumTimeDelta, 1e-4f));
            }

            float handleTime = incoming ? key.time - deltaTime : key.time + deltaTime;
            float handleValue = incoming
                ? key.value - (tangent * deltaTime)
                : key.value + (tangent * deltaTime);
            return new Point(TimeToX(handleTime, plot), ValueToY(handleValue, plot));
        }

        private static FormattedText FormatAxis(string text) => FormatText(text, 8.5, LabelBrush);

        private static FormattedText FormatText(string text, double size, IBrush brush) =>
            new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                LabelTypeface, size, brush);

        private static string FormatAxisNumber(float value)
        {
            float absolute = MathF.Abs(value);
            if (absolute < 5e-4f) return "0";
            if (absolute >= 10000f) return value.ToString("0.#E+0", CultureInfo.InvariantCulture);
            if (absolute >= 100f) return value.ToString("0", CultureInfo.InvariantCulture);
            if (absolute >= 10f) return value.ToString("0.#", CultureInfo.InvariantCulture);
            return value.ToString("0.##", CultureInfo.InvariantCulture);
        }

        private static float NiceStep(float range, int targetLines)
        {
            if (range <= 0f || float.IsNaN(range) || float.IsInfinity(range)) return 1f;

            float raw = range / Math.Max(1, targetLines);
            float magnitude = MathF.Pow(10f, MathF.Floor(MathF.Log10(raw)));
            float normalized = raw / magnitude;
            float nice = normalized switch
            {
                <= 1f => 1f,
                <= 2f => 2f,
                <= 5f => 5f,
                _ => 10f,
            };
            return nice * magnitude;
        }

        #endregion

        #region coordinates

        private double TimeToX(float time, Rect plot)
        {
            float range = viewMaxTime - viewMinTime;
            if (range <= 0f) return plot.Left;
            return plot.Left + (((time - viewMinTime) / range) * plot.Width);
        }

        private double ValueToY(float value, Rect plot)
        {
            float range = viewMaxValue - viewMinValue;
            if (range <= 0f) return plot.Bottom;
            return plot.Bottom - (((value - viewMinValue) / range) * plot.Height);
        }

        private float XToTime(double x, Rect plot)
        {
            if (plot.Width <= 0) return viewMinTime;
            return viewMinTime + (float)(((x - plot.Left) / plot.Width) * (viewMaxTime - viewMinTime));
        }

        private float YToValue(double y, Rect plot)
        {
            if (plot.Height <= 0) return viewMinValue;
            return viewMinValue + (float)(((plot.Bottom - y) / plot.Height) * (viewMaxValue - viewMinValue));
        }

        #endregion

        #region interaction

        /// <inheritdoc />
        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            Focus();

            Rect bounds = new(Bounds.Size);
            if (bounds.Width < 40 || bounds.Height < 40) return;
            Rect plot = GetPlotRect(bounds);
            pointerPosition = e.GetPosition(this);
            PointerPointProperties properties = e.GetCurrentPoint(this).Properties;

            if (properties.IsMiddleButtonPressed)
            {
                BeginPan(pointerPosition);
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }

            if (properties.IsRightButtonPressed)
            {
                ShowContextMenu(pointerPosition);
                e.Handled = true;
                return;
            }

            if (!properties.IsLeftButtonPressed) return;

            if (TryHitTangent(pointerPosition, plot, out bool incoming) && selectedIndex >= 0)
            {
                dragMode = incoming ? DragMode.InTangent : DragMode.OutTangent;
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }

            int keyIndex = HitTestKey(pointerPosition, plot);
            if (keyIndex >= 0)
            {
                Select(keyIndex);
                dragMode = DragMode.Key;
                dragMinimumTime = keyIndex > 0 ? curve[keyIndex - 1].time : float.NegativeInfinity;
                dragMaximumTime = keyIndex < curve.Length - 1 ? curve[keyIndex + 1].time : float.PositiveInfinity;
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }

            if (e.ClickCount >= 2)
            {
                // Double-clicking the graph inserts a key on the existing curve at that
                // time, so the shape is preserved instead of jumping to the cursor value.
                AddKeyAt(pointerPosition, plot, snapToCurve: true);
                e.Handled = true;
                return;
            }

            Select(-1);
            BeginPan(pointerPosition);
            e.Pointer.Capture(this);
            e.Handled = true;
        }

        /// <inheritdoc />
        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);

            Rect bounds = new(Bounds.Size);
            if (bounds.Width < 40 || bounds.Height < 40) return;
            Rect plot = GetPlotRect(bounds);
            pointerPosition = e.GetPosition(this);

            switch (dragMode)
            {
                case DragMode.Key:
                    DragSelectedKey(pointerPosition, plot);
                    break;
                case DragMode.InTangent:
                    DragSelectedTangent(pointerPosition, plot, incoming: true);
                    break;
                case DragMode.OutTangent:
                    DragSelectedTangent(pointerPosition, plot, incoming: false);
                    break;
                case DragMode.Pan:
                    UpdatePan(pointerPosition, plot);
                    break;
                default:
                    UpdateHover(pointerPosition, plot);
                    break;
            }

            e.Handled = true;
        }

        /// <inheritdoc />
        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            dragMode = DragMode.None;
            e.Pointer.Capture(null);
            e.Handled = true;
            InvalidateVisual();
        }

        /// <inheritdoc />
        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            dragMode = DragMode.None;
            Cursor = ArrowCursor;
            InvalidateVisual();
        }

        /// <inheritdoc />
        protected override void OnPointerExited(PointerEventArgs e)
        {
            base.OnPointerExited(e);
            if (dragMode != DragMode.None) return;
            if (hoverKeyIndex >= 0)
            {
                hoverKeyIndex = -1;
                InvalidateVisual();
            }
            Cursor = CrossCursor;
        }

        /// <inheritdoc />
        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);

            Rect bounds = new(Bounds.Size);
            if (bounds.Width < 40 || bounds.Height < 40) return;
            Rect plot = GetPlotRect(bounds);
            Point position = e.GetPosition(this);
            float factor = e.Delta.Y > 0 ? 1f / 1.18f : 1.18f;

            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                float anchor = YToValue(position.Y, plot);
                viewMinValue = anchor + ((viewMinValue - anchor) * factor);
                viewMaxValue = anchor + ((viewMaxValue - anchor) * factor);
            }
            else
            {
                float anchor = XToTime(position.X, plot);
                viewMinTime = anchor + ((viewMinTime - anchor) * factor);
                viewMaxTime = anchor + ((viewMaxTime - anchor) * factor);
            }

            ClampView();
            InvalidateVisual();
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
                    RemoveSelected();
                    e.Handled = true;
                    break;
                case Key.F:
                    FrameAll();
                    e.Handled = true;
                    break;
                case Key.Escape:
                    Select(-1);
                    e.Handled = true;
                    break;
            }
        }

        private void AddKeyAt(Point position, Rect plot, bool snapToCurve)
        {
            float time = XToTime(position.X, plot);
            float value = snapToCurve && curve.Length > 0
                ? curve.Evaluate(time)
                : YToValue(position.Y, plot);
            AddKeyAtTime(time, value);
        }

        private void AddKeyAtTime(float time, float value)
        {
            int index = curve.AddKey(time, value);
            if (curve.Length > 1) curve.SmoothTangents(index, 1f);
            selectedIndex = index;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            RaiseCurveChanged();
        }

        private void DragSelectedKey(Point position, Rect plot)
        {
            if (selectedIndex < 0 || selectedIndex >= curve.Length) return;

            float time = XToTime(position.X, plot);
            float value = YToValue(position.Y, plot);

            // Keep keys from passing through their neighbours: a key that shares a time
            // with another one would silently replace it in the ordered list.
            float margin = MathF.Max((viewMaxTime - viewMinTime) * 1e-4f, 1e-5f);
            if (dragMinimumTime < dragMaximumTime)
            {
                if (!float.IsNegativeInfinity(dragMinimumTime))
                    time = MathF.Max(time, dragMinimumTime + margin);
                if (!float.IsPositiveInfinity(dragMaximumTime))
                    time = MathF.Min(time, dragMaximumTime - margin);
            }

            CurveKey original = curve[selectedIndex];
            CurveKey moved = new(time, value, original.inTangent, original.outTangent,
                original.inWeight, original.outWeight, original.weightedMode);
            selectedIndex = curve.MoveKey(selectedIndex, moved);
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            RaiseCurveChanged();
        }

        private void DragSelectedTangent(Point position, Rect plot, bool incoming)
        {
            if (selectedIndex < 0 || selectedIndex >= curve.Length) return;

            CurveKey key = curve[selectedIndex];
            float pointerTime = XToTime(position.X, plot);
            float pointerValue = YToValue(position.Y, plot);
            float minimumDelta = MathF.Max((viewMaxTime - viewMinTime) * 0.004f, 1e-5f);

            float deltaTime = pointerTime - key.time;
            if (incoming) deltaTime = MathF.Min(deltaTime, -minimumDelta);
            else deltaTime = MathF.Max(deltaTime, minimumDelta);

            float tangent = (pointerValue - key.value) / deltaTime;
            if (incoming) key.inTangent = tangent;
            else key.outTangent = tangent;
            curve[selectedIndex] = key;
            RaiseCurveChanged();
        }

        private void BeginPan(Point position)
        {
            dragMode = DragMode.Pan;
            dragStart = position;
            panStartMinTime = viewMinTime;
            panStartMaxTime = viewMaxTime;
            panStartMinValue = viewMinValue;
            panStartMaxValue = viewMaxValue;
            Cursor = PanCursor;
        }

        private void UpdatePan(Point position, Rect plot)
        {
            double deltaX = position.X - dragStart.X;
            double deltaY = position.Y - dragStart.Y;
            float timeRange = (float)(panStartMaxTime - panStartMinTime);
            float valueRange = (float)(panStartMaxValue - panStartMinValue);

            float timeShift = (float)(-(deltaX / Math.Max(1, plot.Width)) * timeRange);
            float valueShift = (float)((deltaY / Math.Max(1, plot.Height)) * valueRange);
            viewMinTime = (float)panStartMinTime + timeShift;
            viewMaxTime = (float)panStartMaxTime + timeShift;
            viewMinValue = (float)panStartMinValue + valueShift;
            viewMaxValue = (float)panStartMaxValue + valueShift;
            ClampView();
            InvalidateVisual();
        }

        private void ClampView()
        {
            float timeRange = viewMaxTime - viewMinTime;
            if (timeRange < 1e-4f)
            {
                float middle = (viewMinTime + viewMaxTime) * 0.5f;
                viewMinTime = middle - 5e-5f;
                viewMaxTime = middle + 5e-5f;
            }
            if (timeRange > 1e9f)
            {
                float middle = (viewMinTime + viewMaxTime) * 0.5f;
                viewMinTime = middle - 5e8f;
                viewMaxTime = middle + 5e8f;
            }

            float valueRange = viewMaxValue - viewMinValue;
            if (valueRange < 1e-5f)
            {
                float middle = (viewMinValue + viewMaxValue) * 0.5f;
                viewMinValue = middle - 5e-6f;
                viewMaxValue = middle + 5e-6f;
            }
        }

        private void UpdateHover(Point position, Rect plot)
        {
            int keyIndex = HitTestKey(position, plot);
            if (keyIndex != hoverKeyIndex)
            {
                hoverKeyIndex = keyIndex;
                InvalidateVisual();
            }

            if (keyIndex >= 0 || TryHitTangent(position, plot, out _)) Cursor = HandCursor;
            else Cursor = CrossCursor;
        }

        private void Select(int index)
        {
            if (selectedIndex == index) return;
            selectedIndex = index;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            InvalidateVisual();
        }

        private int HitTestKey(Point position, Rect plot)
        {
            for (int i = curve.Length - 1; i >= 0; i--)
            {
                CurveKey key = curve[i];
                Point center = new(TimeToX(key.time, plot), ValueToY(key.value, plot));
                if (Distance(position, center) <= 7.5) return i;
            }
            return -1;
        }

        private bool TryHitTangent(Point position, Rect plot, out bool incoming)
        {
            incoming = false;
            if (selectedIndex < 0 || selectedIndex >= curve.Length || curve.Length < 2) return false;

            CurveKey key = curve[selectedIndex];
            if (selectedIndex > 0)
            {
                Point handle = GetTangentHandlePoint(key, plot, incoming: true);
                if (Distance(position, handle) <= 8)
                {
                    incoming = true;
                    return true;
                }
            }
            if (selectedIndex < curve.Length - 1)
            {
                Point handle = GetTangentHandlePoint(key, plot, incoming: false);
                if (Distance(position, handle) <= 8) return true;
            }
            return false;
        }

        private static double Distance(Point left, Point right)
        {
            double deltaX = left.X - right.X;
            double deltaY = left.Y - right.Y;
            return Math.Sqrt((deltaX * deltaX) + (deltaY * deltaY));
        }

        private void RaiseCurveChanged()
        {
            InvalidateVisual();
            CurveChanged?.Invoke(this, new CurveChangedEventArgs(curve.Clone()));
        }

        private void ShowContextMenu(Point position)
        {
            Rect bounds = new(Bounds.Size);
            Rect plot = GetPlotRect(bounds);
            int keyIndex = HitTestKey(position, plot);
            if (keyIndex >= 0) Select(keyIndex);

            ContextMenu menu = new()
            {
                Background = EditorColor.FromRGB(68, 68, 68),
                BorderBrush = EditorColor.FromRGB(128, 128, 128),
                Placement = PlacementMode.Pointer,
            };

            menu.Items.Add(EditorUI.CreateContextMenuItem("Add Key Here", MaterialIconKind.Plus,
                () => AddKeyAt(position, plot, snapToCurve: false)));

            if (keyIndex >= 0)
            {
                menu.Items.Add(EditorUI.CreateContextMenuItem("Delete Key", MaterialIconKind.Delete,
                    RemoveSelected, EditorColor.FromRGB(220, 120, 120)));
                menu.Items.Add(new Separator());
                menu.Items.Add(EditorUI.CreateContextMenuItem("Smooth Tangents", MaterialIconKind.TaskAuto,
                    () =>
                    {
                        if (selectedIndex >= 0 && selectedIndex < curve.Length)
                        {
                            curve.SmoothTangents(selectedIndex, 1f);
                            RaiseCurveChanged();
                        }
                    }));
                int flatIndex = keyIndex;
                menu.Items.Add(EditorUI.CreateContextMenuItem("Flat Tangents", MaterialIconKind.Restore,
                    () =>
                    {
                        if (flatIndex < 0 || flatIndex >= curve.Length) return;
                        CurveKey key = curve[flatIndex];
                        key.inTangent = 0f;
                        key.outTangent = 0f;
                        curve[flatIndex] = key;
                        RaiseCurveChanged();
                    }));
            }

            menu.Items.Add(new Separator());
            menu.Items.Add(EditorUI.CreateContextMenuItem("Frame All", MaterialIconKind.FitToScreen, FrameAll));
            menu.Open(this);
        }

        #endregion
    }
}
