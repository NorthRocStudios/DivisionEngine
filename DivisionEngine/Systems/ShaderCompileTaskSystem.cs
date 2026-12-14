//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Editor.Tasks;
using DivisionEngine.Rendering;
using Material.Icons;
using System;
using System.Collections.Generic;

namespace DivisionEngine.Editor.Systems
{
    /// <summary>
    /// Shows in-flight shader kernel compiles in the editor task list.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One task per kernel that is inside D3DCompile, named after the shader and with the
    /// elapsed time in the description. The task is indeterminate: a single D3DCompile
    /// call reports nothing until it returns, so the bar animates instead of sitting at
    /// 0% (or jumping to 100% only once the compile is already over, which is what made
    /// a long compile look like a hang).
    /// </para>
    /// <para>
    /// The descriptions are refreshed once per second; every task update rebuilds the
    /// task flyout, so refreshing per frame would be wasteful.
    /// </para>
    /// </remarks>
    internal class ShaderCompileTaskSystem : SystemBase
    {
        public override SystemScope Scope => SystemScope.App;

        /// <summary>
        /// Tasks by shader and kernel, shared by every instance.
        /// </summary>
        /// <remarks>
        /// The map is static because opening a project creates a new world with a new set of
        /// systems while the old world is being torn down. A per-instance map made the still
        /// running compile appear a second time: the old instance's rows froze at their last
        /// elapsed value and the new instance created fresh ones for the same kernels.
        /// </remarks>
        private static readonly Dictionary<string, EditorTask> tasks = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, int> lastWholeSecond = new(StringComparer.Ordinal);
        private static bool subscribed;

        /// <inheritdoc/>
        public override void EditorUpdate()
        {
            if (!subscribed)
            {
                subscribed = true;
                ShaderCompileMonitor.EnsureSubscribed();
            }

            IReadOnlyList<ShaderCompileSnapshot> active = ShaderCompileMonitor.Snapshot();

            if (tasks.Count > 0) RemoveFinished(active);
            foreach (ShaderCompileSnapshot snapshot in active) Report(snapshot);
        }

        private void RemoveFinished(IReadOnlyList<ShaderCompileSnapshot> active)
        {
            List<string> finished = [];
            foreach (string key in tasks.Keys)
            {
                bool running = false;
                for (int i = 0; i < active.Count; i++)
                {
                    if (Key(active[i]) != key) continue;
                    running = true;
                    break;
                }
                if (!running) finished.Add(key);
            }

            foreach (string key in finished)
            {
                EditorTask task = tasks[key];
                EditorTaskManager.Complete(task.Id);
                EditorTaskManager.Remove(task.Id);
                tasks.Remove(key);
                lastWholeSecond.Remove(key);
            }
        }

        /// <summary>Compiles shorter than this are cache hits or small shaders; showing them would flicker.</summary>
        private const double MinimumVisibleSeconds = 0.75;

        private void Report(ShaderCompileSnapshot snapshot)
        {
            string key = Key(snapshot);
            if (!tasks.TryGetValue(key, out EditorTask? task))
            {
                if (snapshot.ElapsedSeconds < MinimumVisibleSeconds) return;
                task = EditorTaskManager.Create(
                    Title(snapshot),
                    "Waiting for the graphics driver",
                    0f,
                    MaterialIconKind.Texture,
                    indeterminate: true);
                tasks[key] = task;
                lastWholeSecond[key] = -1;
            }

            int wholeSeconds = (int)snapshot.ElapsedSeconds;
            if (lastWholeSecond[key] == wholeSeconds) return;
            lastWholeSecond[key] = wholeSeconds;

            string title = Title(snapshot);
            if (task.Name != title) task.Name = title;
            string elapsed = FormatElapsed(snapshot.ElapsedSeconds);
            task.Description = IsOptimized(snapshot)
                ? $"kernel '{snapshot.Kernel}' - {elapsed} - background, rendering continues"
                : $"kernel '{snapshot.Kernel}' - {elapsed} elapsed";
            EditorTaskManager.Update(task.Id, 0f);
        }

        /// <summary>
        /// True when this is the background optimized build rather than the fast variant the
        /// renderer needs before it can draw a frame.
        /// </summary>
        private static bool IsOptimized(ShaderCompileSnapshot snapshot)
            => snapshot.Flags.Length > 0 &&
               !snapshot.Flags.Contains("SkipOptimization", StringComparison.Ordinal);

        /// <summary>
        /// Task title. The engine compiles the exact SDF shader twice: a fast variant on
        /// first use, then a one-time optimized variant in the background that is swapped in
        /// when ready. Marking the second one "(optimized)" stops it from reading as a
        /// compile the editor is still waiting on; the description says so as well.
        /// </summary>
        private static string Title(ShaderCompileSnapshot snapshot)
            => IsOptimized(snapshot)
                ? $"Compiling {snapshot.Shader} (optimized)"
                : $"Compiling {snapshot.Shader}";

        private static string Key(ShaderCompileSnapshot snapshot) => snapshot.Shader + "|" + snapshot.Kernel;

        private static string FormatElapsed(double seconds)
        {
            if (seconds < 60.0) return $"{seconds:F0}s";
            int minutes = (int)(seconds / 60.0);
            return $"{minutes}:{(int)(seconds - minutes * 60.0):00}";
        }
    }
}
