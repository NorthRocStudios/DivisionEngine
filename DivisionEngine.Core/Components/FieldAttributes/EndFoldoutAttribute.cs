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
    /// Marks the last field of a <see cref="FoldoutAttribute"/> group. The marked field
    /// itself stays inside the group.
    /// </summary>
    /// <remarks>
    /// The attribute is optional: a group also closes when the next
    /// <see cref="FoldoutAttribute"/> starts or at the end of the component's field list.
    /// </remarks>
    [AttributeUsage(AttributeTargets.Field, Inherited = false, AllowMultiple = false)]
    public class EndFoldoutAttribute : Attribute
    {
    }
}
