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
using DivisionEngine.Editor.ViewModels;
using DivisionEngine.MathUtilities;
using System;
using System.Globalization;

namespace DivisionEngine.Editor.Controls
{
    /// <summary>
    /// Compact Euler-angle dial used by the Rotate node's inspector. Three circular
    /// controls edit X/Y/Z degrees directly; the resulting unit quaternion is reported
    /// through <see cref="RotationChanged"/>. Drag a dial to rotate it, or use the small
    /// Reset affordance to return to identity.
    /// </summary>
    /// <remarks>
    /// The inspector swaps this in for the raw quaternion component fields when the
    /// selected node is the geometry Rotate operator. The quaternion is still the stored
    /// port value; the dials are only an easier authoring surface over it.
    /// </remarks>
    public sealed class EulerRotationControl : Control
    {
        private const double DialAreaTop = 20;
        private const double DialTextHeight = 16;
        private const double ContentMargin = 4;
        private static readonly IBrush DialBackground = NodeEditorTheme.FieldBackground;
        private static readonly IBrush DialBorder = NodeEditorTheme.FieldBorder;
        private static readonly IBrush ResetText = NodeEditorTheme.TextDim;
        private static readonly IBrush CaptionText = NodeEditorTheme.TextDim;
        private static readonly Color[] AxisColors =
        [
            Color.FromRgb(0xE0, 0x6C, 0x75), // X
            Color.FromRgb(0x98, 0xC3, 0x79), // Y
            Color.FromRgb(0x61, 0xAF, 0xEF), // Z
        ];
        private static readonly string[] AxisNames = ["X", "Y", "Z"];

        private float3 eulerDegrees;
        private int activeAxis = -1;
        private Rect resetBounds;

        /// <summary>Creates a dial control for an initial quaternion.</summary>
        /// <param name="rotation">Initial quaternion in X/Y/Z/W order.</param>
        public EulerRotationControl(float4 rotation)
        {
            Height = 96;
            MinWidth = 180;
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            ToolTip.SetTip(this, "Drag a dial to rotate. Reset returns to zero.");
            SetRotation(rotation);
        }

        /// <summary>Raised with the new quaternion while the user drags or resets.</summary>
        public event Action<float4>? RotationChanged;

        /// <summary>Raised when a dial drag starts, so the host can open one undo transaction.</summary>
        public event Action? RotationDragStarted;

        /// <summary>Raised when a dial drag ends.</summary>
        public event Action? RotationDragEnded;

        /// <summary>Euler angles currently shown, in degrees.</summary>
        public float3 EulerDegrees => eulerDegrees;

        /// <summary>Updates the dials from a quaternion without raising a change event.</summary>
        /// <param name="rotation">Quaternion in X/Y/Z/W order.</param>
        public void SetRotation(float4 rotation)
        {
            float length = MathF.Sqrt(rotation.x * rotation.x + rotation.y * rotation.y +
                                      rotation.z * rotation.z + rotation.w * rotation.w);
            float4 normalized = length > 1e-8f
                ? new float4(rotation.x / length, rotation.y / length,
                    rotation.z / length, rotation.w / length)
                : new float4(0f, 0f, 0f, 1f);

            float3 radians = normalized.QuaternionToEuler();
            eulerDegrees = new float3(
                WrapDegrees(radians.x * DivisionEngine.MathUtilities.Math.Rad2Deg),
                WrapDegrees(radians.y * DivisionEngine.MathUtilities.Math.Rad2Deg),
                WrapDegrees(radians.z * DivisionEngine.MathUtilities.Math.Rad2Deg));
            InvalidateVisual();
        }

        /// <summary>Returns all angles to zero and reports the identity quaternion.</summary>
        public void ResetRotation()
        {
            eulerDegrees = new float3(0f, 0f, 0f);
            RaiseRotationChanged();
            InvalidateVisual();
        }

        /// <inheritdoc />
        public override void Render(DrawingContext context)
        {
            base.Render(context);

            double width = Bounds.Width;
            double height = Bounds.Height;
            if (width < 80 || height < 48) return;

            FormattedText caption = Format("ROTATION · EULER XYZ", 8.5, CaptionText,
                FontWeight.SemiBold);
            context.DrawText(caption, new Point(ContentMargin, 1));

            FormattedText reset = Format("Reset", 9.5, ResetText);
            resetBounds = new Rect(width - reset.Width - 9, 0, reset.Width + 5, 16);
            context.DrawText(reset, new Point(width - reset.Width - 4, 0));

            double columnWidth = width / 3.0;
            double radius = System.Math.Min(28, System.Math.Max(12, (columnWidth - 18) / 2));
            double centerY = DialAreaTop + radius;
            double textY = centerY + radius + 2;

            for (int axis = 0; axis < 3; axis++)
            {
                double centerX = columnWidth * (axis + 0.5);
                Color axisColor = AxisColors[axis];
                IBrush axisBrush = new SolidColorBrush(axisColor);
                double angle = AxisValue(axis);

                context.DrawEllipse(DialBackground, new Pen(DialBorder, 1),
                    new Point(centerX, centerY), radius, radius);

                // Compass ticks: 12 around the circle, stronger every 90 degrees.
                for (int tick = 0; tick < 12; tick++)
                {
                    double tickAngle = tick * 30.0 * System.Math.PI / 180.0;
                    double inner = radius - (tick % 3 == 0 ? 5.0 : 3.0);
                    double sin = System.Math.Sin(tickAngle);
                    double cos = System.Math.Cos(tickAngle);
                    context.DrawLine(
                        new Pen(tick % 3 == 0 ? NodeEditorTheme.TextDim : DialBorder, 1),
                        new Point(centerX + sin * (radius - 1), centerY - cos * (radius - 1)),
                        new Point(centerX + sin * inner, centerY - cos * inner));
                }

                // Arc from the top to the current angle.
                if (System.Math.Abs(angle) > 0.5)
                {
                    StreamGeometry arc = new();
                    using (StreamGeometryContext arcContext = arc.Open())
                    {
                        double sweep = angle * System.Math.PI / 180.0;
                        int segments = System.Math.Max(2, (int)(System.Math.Abs(angle) / 6.0));
                        double arcRadius = radius - 4.5;
                        arcContext.BeginFigure(new Point(centerX,
                            centerY - arcRadius), isFilled: false);
                        for (int segment = 1; segment <= segments; segment++)
                        {
                            double step = sweep * segment / segments;
                            arcContext.LineTo(new Point(
                                centerX + System.Math.Sin(step) * arcRadius,
                                centerY - System.Math.Cos(step) * arcRadius));
                        }
                    }
                    context.DrawGeometry(null, new Pen(axisBrush, 2.4), arc);
                }

                // Pointer line and knob.
                double pointerAngle = angle * System.Math.PI / 180.0;
                double pointerLength = radius - 6;
                Point pointer = new(
                    centerX + System.Math.Sin(pointerAngle) * pointerLength,
                    centerY - System.Math.Cos(pointerAngle) * pointerLength);
                context.DrawLine(new Pen(axisBrush, 2), new Point(centerX, centerY), pointer);
                context.DrawEllipse(axisBrush, null, pointer, 4.2, 4.2);
                context.DrawEllipse(DialBackground, new Pen(axisBrush, 1.2),
                    new Point(centerX, centerY), 2.4, 2.4);

                string label = AxisNames[axis] + " " +
                               angle.ToString("0", CultureInfo.InvariantCulture) + "°";
                FormattedText valueText = Format(label, 9.5, axisBrush, FontWeight.SemiBold);
                context.DrawText(valueText, new Point(centerX - valueText.Width / 2, textY));
            }
        }

        /// <inheritdoc />
        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            PointerPoint point = e.GetCurrentPoint(this);
            if (!point.Properties.IsLeftButtonPressed) return;

            Point position = point.Position;
            if (resetBounds.Contains(position))
            {
                ResetRotation();
                e.Handled = true;
                return;
            }

            int axis = HitTestDial(position);
            if (axis < 0) return;

            activeAxis = axis;
            RotationDragStarted?.Invoke();
            SetAxisFromPointer(axis, position);
            e.Pointer.Capture(this);
            e.Handled = true;
        }

        /// <inheritdoc />
        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (activeAxis < 0) return;
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

            SetAxisFromPointer(activeAxis, e.GetPosition(this));
            e.Handled = true;
        }

        /// <inheritdoc />
        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            EndDrag(e.Pointer);
        }

        /// <inheritdoc />
        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            if (activeAxis < 0) return;
            activeAxis = -1;
            RotationDragEnded?.Invoke();
        }

        private void EndDrag(IPointer pointer)
        {
            if (activeAxis < 0) return;
            activeAxis = -1;
            pointer.Capture(null);
            RotationDragEnded?.Invoke();
        }

        private void SetAxisFromPointer(int axis, Point position)
        {
            (double centerX, double centerY, double radius) = GetDialGeometry(axis);
            if (radius <= 0) return;
            // 0 degrees is up, positive is clockwise.
            double angle = System.Math.Atan2(position.X - centerX, centerY - position.Y) *
                           180.0 / System.Math.PI;
            angle = System.Math.Round(WrapDegrees(angle));
            eulerDegrees = axis switch
            {
                0 => new float3((float)angle, eulerDegrees.y, eulerDegrees.z),
                1 => new float3(eulerDegrees.x, (float)angle, eulerDegrees.z),
                _ => new float3(eulerDegrees.x, eulerDegrees.y, (float)angle),
            };
            RaiseRotationChanged();
            InvalidateVisual();
        }

        private int HitTestDial(Point position)
        {
            for (int axis = 0; axis < 3; axis++)
            {
                (double centerX, double centerY, double radius) = GetDialGeometry(axis);
                double dx = position.X - centerX;
                double dy = position.Y - centerY;
                if (dx * dx + dy * dy <= (radius + 4) * (radius + 4)) return axis;
            }
            return -1;
        }

        private (double CenterX, double CenterY, double Radius) GetDialGeometry(int axis)
        {
            double columnWidth = Bounds.Width / 3.0;
            double radius = System.Math.Min(28, System.Math.Max(12, (columnWidth - 18) / 2));
            return (columnWidth * (axis + 0.5), DialAreaTop + radius, radius);
        }

        private void RaiseRotationChanged()
        {
            float3 radians = new(
                eulerDegrees.x * DivisionEngine.MathUtilities.Math.Deg2Rad,
                eulerDegrees.y * DivisionEngine.MathUtilities.Math.Deg2Rad,
                eulerDegrees.z * DivisionEngine.MathUtilities.Math.Deg2Rad);
            RotationChanged?.Invoke(radians.EulerToQuaternion());
        }

        private float AxisValue(int axis) => axis switch
        {
            0 => eulerDegrees.x,
            1 => eulerDegrees.y,
            _ => eulerDegrees.z,
        };

        private static float WrapDegrees(double degrees)
        {
            double wrapped = degrees % 360.0;
            if (wrapped > 180.0) wrapped -= 360.0;
            if (wrapped <= -180.0) wrapped += 360.0;
            return (float)wrapped;
        }

        private static FormattedText Format(string text, double size, IBrush brush,
            FontWeight weight = FontWeight.Normal)
        {
            Typeface typeface = weight == FontWeight.Normal
                ? NodeEditorTheme.Typeface
                : new Typeface(NodeEditorTheme.Typeface.FontFamily, FontStyle.Normal, weight);
            FormattedText formatted = new(text, CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, typeface, System.Math.Max(1, size), brush)
            {
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis,
            };
            return formatted;
        }
    }
}
