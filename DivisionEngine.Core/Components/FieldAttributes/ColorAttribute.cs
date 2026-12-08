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
    /// Marks a float4 field or property as a colour. The Properties window and the node
    /// editor side panel use this attribute to choose a colour picker instead of the
    /// numeric vector4 editor; a float4 without it is treated as four numbers.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, Inherited = true, AllowMultiple = false)]
    public class ColorAttribute : Attribute
    {
        /// <summary>
        /// Whether or not to show the alpha (transparency) channel.
        /// </summary>
        /// <remarks>Only applies to float4</remarks>
        public bool ShowAlpha { get; set; } = true;

        /// <summary>
        /// Creates a new ColorAttribute with default settings.
        /// </summary>
        public ColorAttribute() { }

        /// <summary>
        /// Creates a new ColorAttribute with specified alpha visibility.
        /// </summary>
        /// <param name="showAlpha">Whether to show alpha channel</param>
        public ColorAttribute(bool showAlpha)
        {
            ShowAlpha = showAlpha;
        }
    }
}
