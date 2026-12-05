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
    /// Starts a collapsible foldout group in the Properties window. Fields between the
    /// marked field and the matching <see cref="EndFoldoutAttribute"/> are placed inside
    /// the group.
    /// </summary>
    /// <remarks>
    /// The foldout title comes from <see cref="Title"/>; when it is omitted, the field's
    /// <see cref="HeaderAttribute"/>, <see cref="DisplayNameAttribute"/> or formatted name
    /// is used instead. A foldout is closed by <see cref="EndFoldoutAttribute"/>, by the
    /// next <see cref="FoldoutAttribute"/>, or at the end of the component's field list.
    /// Groups are not nested; use one level of foldouts per component.
    /// </remarks>
    [AttributeUsage(AttributeTargets.Field, Inherited = false, AllowMultiple = false)]
    public class FoldoutAttribute : Attribute
    {
        /// <summary>
        /// Foldout title, or null to derive it from the field.
        /// </summary>
        public string? Title { get; }

        /// <summary>
        /// Whether the group starts expanded. Collapsed by default so a component with many
        /// groups stays compact.
        /// </summary>
        public bool Expanded { get; }

        /// <summary>
        /// Starts a collapsed foldout using the field's name as its title.
        /// </summary>
        public FoldoutAttribute()
        {
            Expanded = false;
        }

        /// <summary>
        /// Starts a collapsed foldout with an explicit title.
        /// </summary>
        /// <param name="title">Title shown on the foldout header.</param>
        public FoldoutAttribute(string title)
        {
            Title = title;
            Expanded = false;
        }

        /// <summary>
        /// Starts a foldout with an explicit title and initial expansion state.
        /// </summary>
        /// <param name="title">Title shown on the foldout header.</param>
        /// <param name="expanded">True to start expanded.</param>
        public FoldoutAttribute(string title, bool expanded)
        {
            Title = title;
            Expanded = expanded;
        }
    }
}
