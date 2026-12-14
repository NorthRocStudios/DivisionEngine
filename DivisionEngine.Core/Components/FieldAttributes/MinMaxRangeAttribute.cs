//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Components.FieldAttributes
{
    /// <summary>
    /// Displays a two-component vector field as a two-handle range slider. The field's
    /// X component is the selected lower bound, Y is the selected upper bound, and the
    /// attribute arguments are the limits of the track.
    /// </summary>
    /// <remarks>
    /// Applies to <c>float2</c>, <c>int2</c>, <c>uint2</c>, <c>half2</c> and
    /// <c>double2</c> fields. Integer-backed fields snap to whole numbers.
    /// </remarks>
    [AttributeUsage(AttributeTargets.Field, Inherited = false, AllowMultiple = false)]
    public class MinMaxRangeAttribute : Attribute
    {
        /// <summary>
        /// Lowest value the range slider can reach.
        /// </summary>
        public double Min { get; }

        /// <summary>
        /// Highest value the range slider can reach.
        /// </summary>
        public double Max { get; }

        /// <summary>
        /// Applies a min/max range slider limited to <paramref name="min"/> and
        /// <paramref name="max"/>.
        /// </summary>
        /// <param name="min">Lowest value the range slider can reach.</param>
        /// <param name="max">Highest value the range slider can reach.</param>
        public MinMaxRangeAttribute(double min, double max)
        {
            Min = min;
            Max = max;
        }
    }
}
