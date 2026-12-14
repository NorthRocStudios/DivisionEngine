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
    /// Adds empty space above a field in the properties window, similar to Unity's
    /// <c>[Space]</c>. Multiple attributes on one field add their heights together.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field, Inherited = true, AllowMultiple = true)]
    public class SpaceAttribute : Attribute
    {
        /// <summary>
        /// Amount of space.
        /// </summary>
        public float Space { get; } = 10f;

        /// <summary>
        /// Applies a space of 10.0 pixels above the field.
        /// </summary>
        public SpaceAttribute() { }

        /// <summary>
        /// Applies the given amount of space above the field.
        /// </summary>
        /// <param name="space">Amount of space</param>
        public SpaceAttribute(float space)
        {
            Space = space;
        }
    }
}
