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
using System;

namespace DivisionEngine.Editor.Controls
{
    /// <summary>
    /// A compact two-handle slider for selecting a range. The track spans
    /// <see cref="Minimum"/> to <see cref="Maximum"/>, while the lower and upper handles
    /// select the field's X and Y values.
    /// </summary>
    /// <remarks>
    /// Pointer input is the primary interaction: drag either handle, click the track to
    /// move the nearest handle, or drag the selected middle bar to move both handles
    /// together. Left/Right (with Shift for a larger step) move the active handle; Up and
    /// Down switch between the handles. The visual is drawn directly into one control so
    /// the two handles share a single track without a nested control per thumb.
    /// </remarks>
    public sealed class MinMaxSlider : Control
    {
        private const double ThumbRadius = 5.5;
        private const double ThumbHitRadius = 8;
        private const double TrackHeight = 2;
        private const double SelectedTrackHeight = 4;

        // The selected track stops at the thumb centres, so the control leaves room at
        // both ends for a whole thumb. This keeps the first and last values visually
        // reachable instead of clipping the handles against the field bounds.
        private const double HorizontalInset = ThumbRadius + 1;

        private enum DragKind
        {
            None,
            Lower,
            Upper,
            Both,
        }

        private readonly IBrush trackBrush;
        private readonly IBrush accentBrush;
        private readonly IBrush focusBrush;

        private double minimum;
        private double maximum = 1;
        private double lowerValue;
        private double upperValue = 1;
        private double stepFrequency;
        private bool snapToStep;

        private DragKind dragKind;
        private int activeHandle = -1;
        private double dragStartLower;
        private double dragStartUpper;
        private double dragStartPointerX;

        /// <summary>Creates an empty range slider with a 0-1 range.</summary>
        public MinMaxSlider()
        {
            Focusable = true;
            trackBrush = EditorPalette.Brush("Div.Accent.SliderRail", "#646464");
            accentBrush = EditorPalette.Brush("Div.Accent.SliderThumb", "#0078D4");
            focusBrush = EditorPalette.Brush("Div.Text.Strong", "#FFFFFF");
        }

        /// <summary>Creates a range slider with explicit limits, selected values and step.</summary>
        /// <param name="minimum">Lowest value the track can represent.</param>
        /// <param name="maximum">Highest value the track can represent.</param>
        /// <param name="lowerValue">Initial selected lower bound (the field's X).</param>
        /// <param name="upperValue">Initial selected upper bound (the field's Y).</param>
        /// <param name="stepFrequency">Snap interval; zero means continuous.</param>
        /// <param name="snapToStep">Whether values snap to <paramref name="stepFrequency"/>.</param>
        public MinMaxSlider(double minimum, double maximum, double lowerValue, double upperValue,
            double stepFrequency = 0, bool snapToStep = false) : this()
        {
            SetStepFrequency(stepFrequency, snapToStep);
            SetLimits(minimum, maximum);
            SetValues(lowerValue, upperValue);
        }

        /// <summary>Raised when the user changes either handle.</summary>
        public event EventHandler? ValuesChanged;

        /// <summary>The lowest value the track can represent.</summary>
        public double Minimum => minimum;

        /// <summary>The highest value the track can represent.</summary>
        public double Maximum => maximum;

        /// <summary>The selected lower bound (the field's X).</summary>
        public double LowerValue => lowerValue;

        /// <summary>The selected upper bound (the field's Y).</summary>
        public double UpperValue => upperValue;

        /// <summary>The interval values snap to. Zero means continuous movement.</summary>
        public double StepFrequency => stepFrequency;

        /// <summary>Whether values snap to <see cref="StepFrequency"/>.</summary>
        public bool SnapToStep => snapToStep;

        /// <summary>
        /// Sets the track limits. Values outside the new limits are clamped and the handles
        /// are kept in lower-to-upper order.
        /// </summary>
        /// <param name="newMinimum">Lowest value the track can represent.</param>
        /// <param name="newMaximum">Highest value the track can represent.</param>
        public void SetLimits(double newMinimum, double newMaximum)
        {
            if (!double.IsFinite(newMinimum) || !double.IsFinite(newMaximum))
            {
                newMinimum = 0;
                newMaximum = 1;
            }
            if (newMinimum > newMaximum) (newMinimum, newMaximum) = (newMaximum, newMinimum);

            minimum = newMinimum;
            maximum = newMaximum;
            NormalizeValues(lowerValue, upperValue, out double lower, out double upper);
            ApplyValues(lower, upper, notify: false);
        }

        /// <summary>
        /// Sets the snapping interval and whether snapping is enabled. Current values are
        /// normalized against the new step immediately.
        /// </summary>
        /// <param name="frequency">Snap interval; zero means continuous.</param>
        /// <param name="snap">Whether to snap values to the interval.</param>
        public void SetStepFrequency(double frequency, bool snap)
        {
            stepFrequency = double.IsFinite(frequency) && frequency > 0 ? frequency : 0;
            snapToStep = snap && stepFrequency > 0;
            NormalizeValues(lowerValue, upperValue, out double lower, out double upper);
            ApplyValues(lower, upper, notify: false);
        }

        /// <summary>
        /// Updates both selected values. The values are clamped to the track limits and
        /// ordered lower-to-upper.
        /// </summary>
        /// <param name="lower">New lower bound.</param>
        /// <param name="upper">New upper bound.</param>
        /// <param name="notify">Whether to raise <see cref="ValuesChanged"/> when the value changes.</param>
        public void SetValues(double lower, double upper, bool notify = false)
        {
            NormalizeValues(lower, upper, out double normalizedLower, out double normalizedUpper);
            ApplyValues(normalizedLower, normalizedUpper, notify);
        }

        /// <inheritdoc />
        protected override Size MeasureOverride(Size availableSize)
        {
            double width = double.IsInfinity(availableSize.Width) ? 80 : availableSize.Width;
            return new Size(width, 20);
        }

        /// <inheritdoc />
        public override void Render(DrawingContext context)
        {
            base.Render(context);

            double width = Bounds.Width;
            double height = Bounds.Height;
            if (width < 2 * HorizontalInset + 1 || height < 8) return;

            double left = HorizontalInset;
            double right = width - HorizontalInset;
            double centerY = height * 0.5;
            double lowerX = ValueToX(lowerValue, left, right);
            double upperX = ValueToX(upperValue, left, right);

            // Gray rail across the whole track, then the selected span in the accent
            // colour. The selected span is slightly thicker so the chosen range reads as
            // one bar even when the handles are close together.
            context.DrawRectangle(trackBrush, null,
                new Rect(left, centerY - TrackHeight * 0.5, right - left, TrackHeight),
                TrackHeight * 0.5, TrackHeight * 0.5);

            if (upperX - lowerX > 0.5)
            {
                context.DrawRectangle(accentBrush, null,
                    new Rect(lowerX, centerY - SelectedTrackHeight * 0.5,
                        upperX - lowerX, SelectedTrackHeight),
                    SelectedTrackHeight * 0.5, SelectedTrackHeight * 0.5);
            }

            if (activeHandle == 0) DrawHalo(context, lowerX, centerY);
            if (activeHandle == 1) DrawHalo(context, upperX, centerY);

            DrawThumb(context, lowerX, centerY, focused: activeHandle == 0 && IsFocused);
            DrawThumb(context, upperX, centerY, focused: activeHandle == 1 && IsFocused);
        }

        /// <inheritdoc />
        protected override void OnGotFocus(FocusChangedEventArgs e)
        {
            base.OnGotFocus(e);
            if (activeHandle < 0 && dragKind != DragKind.Both) activeHandle = 0;
            InvalidateVisual();
        }

        /// <inheritdoc />
        protected override void OnLostFocus(FocusChangedEventArgs e)
        {
            base.OnLostFocus(e);
            InvalidateVisual();
        }

        /// <inheritdoc />
        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (!IsEffectivelyEnabled) return;

            PointerPoint point = e.GetCurrentPoint(this);
            if (!point.Properties.IsLeftButtonPressed) return;

            double left = HorizontalInset;
            double right = Math.Max(left, Bounds.Width - HorizontalInset);
            double x = point.Position.X;
            double lowerX = ValueToX(lowerValue, left, right);
            double upperX = ValueToX(upperValue, left, right);
            bool nearLower = Math.Abs(x - lowerX) <= ThumbHitRadius;
            bool nearUpper = Math.Abs(x - upperX) <= ThumbHitRadius;

            if (nearLower && nearUpper)
            {
                // Collapsed handles occupy the same spot. The half of the thumb that was
                // clicked decides which one is grabbed, so both bounds remain reachable.
                dragKind = x <= lowerX ? DragKind.Lower : DragKind.Upper;
                activeHandle = dragKind == DragKind.Lower ? 0 : 1;
            }
            else if (nearLower)
            {
                dragKind = DragKind.Lower;
                activeHandle = 0;
            }
            else if (nearUpper)
            {
                dragKind = DragKind.Upper;
                activeHandle = 1;
            }
            else if (x > lowerX && x < upperX)
            {
                // Pressing the selected bar moves the whole range without changing its span.
                dragKind = DragKind.Both;
                activeHandle = -1;
                dragStartLower = lowerValue;
                dragStartUpper = upperValue;
                dragStartPointerX = x;
            }
            else
            {
                // A click on the bare rail moves the nearest handle to that position.
                if (Math.Abs(x - lowerX) <= Math.Abs(x - upperX))
                {
                    dragKind = DragKind.Lower;
                    activeHandle = 0;
                    SetLowerFromPointer(ValueFromX(x, left, right));
                }
                else
                {
                    dragKind = DragKind.Upper;
                    activeHandle = 1;
                    SetUpperFromPointer(ValueFromX(x, left, right));
                }
            }

            e.Pointer.Capture(this);
            Focus();
            e.Handled = true;
            InvalidateVisual();
        }

        /// <inheritdoc />
        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (dragKind == DragKind.None) return;

            PointerPoint point = e.GetCurrentPoint(this);
            if (!point.Properties.IsLeftButtonPressed)
            {
                EndDrag(e.Pointer);
                return;
            }

            double left = HorizontalInset;
            double right = Math.Max(left, Bounds.Width - HorizontalInset);
            double x = point.Position.X;
            switch (dragKind)
            {
                case DragKind.Lower:
                    SetLowerFromPointer(ValueFromX(x, left, right));
                    break;
                case DragKind.Upper:
                    SetUpperFromPointer(ValueFromX(x, left, right));
                    break;
                case DragKind.Both:
                    MoveBothFromPointer(x, left, right);
                    break;
            }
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
            dragKind = DragKind.None;
            InvalidateVisual();
        }

        /// <inheritdoc />
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (!IsEffectivelyEnabled) return;

            if (e.Key == Key.Up || e.Key == Key.Down)
            {
                activeHandle = e.Key == Key.Up ? 1 : 0;
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            if (activeHandle < 0) activeHandle = 0;
            double step = stepFrequency > 0 ? stepFrequency : (maximum - minimum) / 100;
            if (!double.IsFinite(step) || step <= 0) step = 1;
            if ((e.KeyModifiers & KeyModifiers.Shift) != 0) step *= 10;

            double lower = lowerValue;
            double upper = upperValue;
            bool handled = true;
            switch (e.Key)
            {
                case Key.Left:
                    if (activeHandle == 0) lower = Math.Max(minimum, lower - step);
                    else upper = Math.Max(lower, upper - step);
                    break;
                case Key.Right:
                    if (activeHandle == 0) lower = Math.Min(upper, lower + step);
                    else upper = Math.Min(maximum, upper + step);
                    break;
                case Key.Home:
                    if (activeHandle == 0) lower = minimum;
                    else upper = lower;
                    break;
                case Key.End:
                    if (activeHandle == 0) lower = upper;
                    else upper = maximum;
                    break;
                default:
                    handled = false;
                    break;
            }

            if (!handled) return;
            NormalizeValues(lower, upper, out lower, out upper);
            ApplyValues(lower, upper, notify: true);
            e.Handled = true;
        }

        private void SetLowerFromPointer(double value)
        {
            double lower = Math.Min(ClampAndSnap(value), upperValue);
            ApplyValues(lower, upperValue, notify: true);
        }

        private void SetUpperFromPointer(double value)
        {
            double upper = Math.Max(ClampAndSnap(value), lowerValue);
            ApplyValues(lowerValue, upper, notify: true);
        }

        private void MoveBothFromPointer(double x, double left, double right)
        {
            double width = right - left;
            if (width <= 0) return;

            double range = maximum - minimum;
            double span = dragStartUpper - dragStartLower;
            double pointerDelta = (x - dragStartPointerX) / width * range;
            double maxLower = Math.Max(minimum, maximum - span);
            double lower = Math.Clamp(dragStartLower + pointerDelta, minimum, maxLower);
            lower = Math.Clamp(ClampAndSnap(lower), minimum, maxLower);
            double upper = Math.Min(maximum, lower + span);
            ApplyValues(lower, upper, notify: true);
        }

        private void EndDrag(IPointer pointer)
        {
            if (dragKind == DragKind.None) return;
            dragKind = DragKind.None;
            pointer.Capture(null);
            InvalidateVisual();
        }

        private void NormalizeValues(double lower, double upper, out double normalizedLower,
            out double normalizedUpper)
        {
            normalizedLower = ClampAndSnap(lower);
            normalizedUpper = ClampAndSnap(upper);
            if (normalizedLower > normalizedUpper)
                (normalizedLower, normalizedUpper) = (normalizedUpper, normalizedLower);
        }

        private double ClampAndSnap(double value)
        {
            if (!double.IsFinite(value)) value = minimum;
            value = Math.Clamp(value, minimum, maximum);
            if (snapToStep && stepFrequency > 0 && maximum > minimum)
            {
                double steps = Math.Round((value - minimum) / stepFrequency);
                value = Math.Clamp(minimum + steps * stepFrequency, minimum, maximum);
            }
            return value;
        }

        private void ApplyValues(double lower, double upper, bool notify)
        {
            bool changed = lower != lowerValue || upper != upperValue;
            lowerValue = lower;
            upperValue = upper;
            if (changed)
            {
                InvalidateVisual();
                if (notify) ValuesChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private double ValueToX(double value, double left, double right)
        {
            if (maximum <= minimum) return left;
            double fraction = Math.Clamp((value - minimum) / (maximum - minimum), 0, 1);
            return left + fraction * (right - left);
        }

        private double ValueFromX(double x, double left, double right)
        {
            double width = right - left;
            if (width <= 0 || maximum <= minimum) return minimum;
            double fraction = Math.Clamp((x - left) / width, 0, 1);
            return minimum + fraction * (maximum - minimum);
        }

        private void DrawHalo(DrawingContext context, double x, double centerY)
        {
            using (context.PushOpacity(0.24))
                context.DrawEllipse(accentBrush, null, new Point(x, centerY),
                    ThumbRadius + 3, ThumbRadius + 3);
        }

        private void DrawThumb(DrawingContext context, double x, double centerY, bool focused)
        {
            Point center = new(x, centerY);
            context.DrawEllipse(accentBrush, null, center, ThumbRadius, ThumbRadius);
            if (focused)
                context.DrawEllipse(null, new Pen(focusBrush, 1.2), center,
                    ThumbRadius + 2, ThumbRadius + 2);
        }
    }
}
