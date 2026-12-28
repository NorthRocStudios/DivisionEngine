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
using System;
using System.Collections.Generic;
using Math = System.Math;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Compact non-interactive history graph used by the Memory window. The newest sample
    /// sits at the right edge; the line scrolls left as the fixed-capacity history fills.
    /// </summary>
    public sealed class MemoryGraph : Control
    {
        private static readonly IBrush Background = EditorColor.FromRGB(24, 24, 24);
        private static readonly IPen GridPen = new Pen(EditorColor.FromRGB(48, 48, 48), 1);

        private readonly List<float> samples = [];
        private readonly int capacity;
        private readonly IPen linePen;
        private readonly IBrush fillBrush;

        public MemoryGraph(int capacity, Color lineColor)
        {
            this.capacity = Math.Max(2, capacity);
            var lineBrush = new SolidColorBrush(lineColor);
            linePen = new Pen(lineBrush, 1.5);
            fillBrush = new SolidColorBrush(Color.FromArgb(42, lineColor.R, lineColor.G, lineColor.B));
            Height = 88;
            ClipToBounds = true;
            IsHitTestVisible = false;
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        }

        /// <summary>Lowest value currently in the history window.</summary>
        public float Minimum { get; private set; }

        /// <summary>Highest value currently in the history window.</summary>
        public float Maximum { get; private set; }

        /// <summary>True once at least one sample has been recorded.</summary>
        public bool HasSamples => samples.Count > 0;

        /// <summary>Records one sample and redraws.</summary>
        public void Push(float value)
        {
            samples.Add(value);
            if (samples.Count > capacity) samples.RemoveAt(0);
            float min = float.MaxValue, max = float.MinValue;
            for (int i = 0; i < samples.Count; i++)
            {
                min = MathF.Min(min, samples[i]);
                max = MathF.Max(max, samples[i]);
            }
            Minimum = min;
            Maximum = max;
            InvalidateVisual();
        }

        /// <summary>Forgets the graph history.</summary>
        public void Clear()
        {
            samples.Clear();
            Minimum = Maximum = 0f;
            InvalidateVisual();
        }

        /// <inheritdoc />
        public override void Render(DrawingContext context)
        {
            base.Render(context);
            Rect bounds = new(Bounds.Size);
            context.FillRectangle(Background, bounds);
            if (bounds.Width < 4 || bounds.Height < 4) return;

            for (int i = 1; i <= 3; i++)
            {
                double y = Math.Round(bounds.Height * i / 4.0) + 0.5;
                context.DrawLine(GridPen, new Point(0, y), new Point(bounds.Width, y));
            }
            if (samples.Count < 2) return;

            float min = Minimum, max = Maximum;
            float range = max - min;
            if (range < 1e-3f) range = MathF.Max(1f, MathF.Abs(max) * 0.05f);
            float low = min - range * 0.08f;
            float high = max + range * 0.08f;
            double padTop = 6, padBottom = 6;
            double plotHeight = Math.Max(1, bounds.Height - padTop - padBottom);
            int offset = capacity - samples.Count;

            List<Point> points = new(samples.Count);
            for (int i = 0; i < samples.Count; i++)
            {
                double x = bounds.Width * (offset + i) / (capacity - 1);
                double y = padTop + (1.0 - (samples[i] - low) / (high - low)) * plotHeight;
                points.Add(new Point(x, y));
            }

            using (context.PushClip(new Rect(bounds.Size)))
            {
                StreamGeometry fill = new();
                using (StreamGeometryContext fillContext = fill.Open())
                {
                    fillContext.BeginFigure(new Point(points[0].X, bounds.Height), true);
                    for (int i = 0; i < points.Count; i++) fillContext.LineTo(points[i]);
                    fillContext.LineTo(new Point(points[^1].X, bounds.Height));
                    fillContext.EndFigure(true);
                }
                context.DrawGeometry(fillBrush, null, fill);

                StreamGeometry line = new();
                using (StreamGeometryContext lineContext = line.Open())
                {
                    lineContext.BeginFigure(points[0], false);
                    for (int i = 1; i < points.Count; i++) lineContext.LineTo(points[i]);
                    lineContext.EndFigure(false);
                }
                context.DrawGeometry(null, linePen, line);
            }
        }
    }
}
