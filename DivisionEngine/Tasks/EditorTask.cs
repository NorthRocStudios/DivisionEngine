//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Material.Icons;
using System;

namespace DivisionEngine.Editor.Tasks
{
    /// <summary>
    /// Represents a task in the editor.
    /// </summary>
    /// <remarks>
    /// Creates a new editor task object.
    /// </remarks>
    /// <param name="name">Name of task</param>
    /// <param name="description">Description of task</param>
    /// <param name="initProgress">Initial progress of task from 0 - 1</param>
    /// <param name="icon">Icon to represent task</param>
    internal class EditorTask(string name, string description, float initProgress = 0f, MaterialIconKind icon = MaterialIconKind.TaskAuto)
    {
        /// <summary>
        /// Name of this task.
        /// </summary>
        public string Name { get; set; } = name;

        /// <summary>
        /// ID of this task.
        /// </summary>
        public Guid Id { get; set; } = Guid.CreateVersion7();

        /// <summary>
        /// Description of this task.
        /// </summary>
        public string Description { get; set; } = description;

        /// <summary>
        /// Progress of this task.
        /// </summary>
        public float Progress { get; set; } = initProgress;

        /// <summary>
        /// Icon representing this task.
        /// </summary>
        public MaterialIconKind Icon { get; set; } = icon;

        /// <summary>
        /// Called when the task is completed.
        /// </summary>
        public Action? OnComplete { get; set; }

        /// <summary>
        /// If the task has been completed.
        /// </summary>
        public bool IsComplete => Progress >= 1.0f;

        /// <summary>
        /// Creation order assigned by <see cref="EditorTaskManager"/>. Used as the
        /// deterministic tie-breaker for the task list, so rows never jump around when the
        /// flyout is rebuilt from the task dictionary.
        /// </summary>
        public long Sequence { get; internal set; }

        /// <summary>
        /// Sort group for the task list. Most tasks use <c>0</c> and are ordered by creation
        /// sequence; per-kernel shader compile rows use a later group and a stable key so
        /// they stay grouped and alphabetically ordered regardless of which kernel started or
        /// finished first.
        /// </summary>
        public int SortOrder { get; internal set; }

        /// <summary>
        /// Secondary sort key inside <see cref="SortOrder"/>; empty for ordinary tasks.
        /// </summary>
        public string SortKey { get; internal set; } = string.Empty;

        /// <summary>
        /// True for tasks that the editor creates and completes on its own (shader compile
        /// and preload rows, texture loading, script compilation, shader reload/cache tools).
        /// Their lifetime belongs to the owning system: they cannot be dismissed from the
        /// task list while active and are not removed by "Clear completed".
        /// </summary>
        public bool IsAutomatic { get; internal set; }

        /// <summary>True when the user may dismiss this task with the trash button.</summary>
        public bool CanUserRemove => !IsAutomatic;

        /// <summary>
        /// True when the work is one blocking call that cannot report progress (a
        /// shader compile, for example). The UI animates the bar instead of showing a
        /// value that would not move until the call returns.
        /// </summary>
        public bool IsIndeterminate { get; set; }
    }
}