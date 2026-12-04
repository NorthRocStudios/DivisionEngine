//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using DivisionEngine.MathUtilities;
using System;
using System.Globalization;
using Math = System.Math;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Small, non-interactive curve thumbnail used by the compact Properties-window field.
    /// It mirrors the graph editor's colours and shape without axes or interaction, so the
    /// field row stays as short as every other inspector field.
    /// </summary>
    public sealed class CurvePreview : Control
    {
        private static readonly Typeface Typeface = new(FontFamily.Default);
        private static readonly IBrush Background = EditorColor.FromRGB(27, 27, 27);
        private static readonly IBrush Baseline = EditorColor.FromRGB(45, 45, 45);
        private static readonly IBrush CurveBrush = EditorColor.FromRGB(92, 196, 224);
        private static readonly IBrush CurveGlow = new SolidColorBrush(Color.FromArgb(40, 84, 182, 214));
        private static readonly IBrush CurveFill = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(44, 76, 170, 200), 0),
                new GradientStop(Color.FromArgb(0, 76, 170, 200), 1),
            },
        };
        private static readonly IBrush KeyBrush = EditorColor.FromRGB(224, 224, 224);
        private static readonly IBrush KeyBorder = EditorColor.FromRGB(12, 12, 12);
        private static readonly IBrush HintBrush = EditorColor.FromRGB(105, 105, 105);

        private Curve curve = new();

        /// <summary>Creates an empty curve thumbnail.</summary>
        public CurvePreview()
        {
            Height = 18;
            IsHitTestVisible = false;
            ClipToBounds = true;
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
        }

        /// <summary>Gets or sets the curve shown in the thumbnail.</summary>
        public Curve Curve
        {
            get => curve;
            set
            {
                curve = value?.Clone() ?? new Curve();
                InvalidateVisual();
            }
        }

        /// <inheritdoc />
        public override void Render(DrawingContext context)
        {
            base.Render(context);

            Rect bounds = new(Bounds.Size);
            context.FillRectangle(Background, bounds);
            if (bounds.Width < 4 || bounds.Height < 4) return;

            double middle = Math.Floor(bounds.Height * 0.5) + 0.5;
            if (curve.Length == 0)
            {
                context.DrawLine(new Pen(Baseline, 1, new DashStyle([2, 2], 0)),
                    new Point(2, middle), new Point(bounds.Width - 2, middle));
                FormattedText empty = FormatText("No keys", 7.5, HintBrush);
                context.DrawText(empty,
                    new Point((bounds.Width - empty.Width) * 0.5, (bounds.Height - empty.Height) * 0.5));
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
            if (timeRange < 1e-4f) timeRange = 1f;
            float valueRange = maxValue - minValue;
            if (valueRange < 1e-4f) valueRange = MathF.Max(1f, MathF.Abs(maxValue) * 0.5f);

            minTime -= timeRange * 0.04f;
            maxTime += timeRange * 0.04f;
            minValue -= valueRange * 0.12f;
            maxValue += valueRange * 0.12f;

            Rect plot = new(2, 2, Math.Max(1, bounds.Width - 4), Math.Max(1, bounds.Height - 4));
            double TimeToX(float time) =>
                plot.Left + (((time - minTime) / (maxTime - minTime)) * plot.Width);
            double ValueToY(float value) =>
                plot.Bottom - (((value - minValue) / (maxValue - minValue)) * plot.Height);

            context.DrawLine(new Pen(Baseline, 1), new Point(plot.Left, middle), new Point(plot.Right, middle));

            int pointCount = (int)Math.Max(2, Math.Ceiling(plot.Width));
            Point[] points = new Point[pointCount + 1];
            for (int i = 0; i <= pointCount; i++)
            {
                double x = plot.Left + ((plot.Width * i) / pointCount);
                float time = minTime + (float)(((x - plot.Left) / plot.Width) * (maxTime - minTime));
                points[i] = new Point(x, ValueToY(curve.Evaluate(time)));
            }

            using (context.PushClip(plot))
            {
                StreamGeometry fill = new();
                using (StreamGeometryContext fillContext = fill.Open())
                {
                    fillContext.BeginFigure(new Point(points[0].X, plot.Bottom), true);
                    foreach (Point point in points) fillContext.LineTo(point);
                    fillContext.LineTo(new Point(points[^1].X, plot.Bottom));
                    fillContext.EndFigure(true);
                }
                context.DrawGeometry(CurveFill, null, fill);

                StreamGeometry line = new();
                using (StreamGeometryContext lineContext = line.Open())
                {
                    lineContext.BeginFigure(points[0], false);
                    for (int i = 1; i < points.Length; i++) lineContext.LineTo(points[i]);
                    lineContext.EndFigure(false);
                }
                context.DrawGeometry(null, new Pen(CurveGlow, 2.5), line);
                context.DrawGeometry(null, new Pen(CurveBrush, 1.3), line);

                for (int i = 0; i < curve.Length; i++)
                {
                    CurveKey key = curve[i];
                    Point center = new(TimeToX(key.time), ValueToY(key.value));
                    context.DrawEllipse(KeyBrush, new Pen(KeyBorder, 0.8), center, 1.7, 1.7);
                }
            }
        }

        private static FormattedText FormatText(string text, double size, IBrush brush) =>
            new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                Typeface, size, brush);
    }
}
