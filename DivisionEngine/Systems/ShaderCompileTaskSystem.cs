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
    /// One task per kernel that is inside DXC compilation, named after the shader and with
    /// the elapsed time in the description. A following indeterminate task covers the
    /// driver's D3D12 pipeline-state creation, so the list does not go blank during the
    /// longest cold-start phase. The task is indeterminate: a single kernel compile or
    /// pipeline-state call reports nothing until it returns, so the bar animates instead of
    /// sitting at 0% (or jumping to 100% only once the compile is already over, which is
    /// what made a long compile look like a hang). DXC compiles the kernels of one shader
    /// in parallel, so a shader can show several rows at once. The pipeline-state task
    /// names the kernel currently in the driver (kernel N/M) and how long that kernel has
    /// been running, so a multi-minute cold driver JIT is attributable in the task list
    /// as well as in the log.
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

            // Ignore compiles from a superseded optimization level. A worker that was already
            // inside translation when the setting changed can still emit new kernel log lines
            // after Reset(); its flags no longer match the live setting, so it never becomes a
            // task row. (The shader model is not part of the compiler log; a generation bump in
            // ShaderCompileMonitor plus the preload worker's own generation check cover that.)
            string defaultFlags = RenderPipeline.ResolveDefaultShaderFlags().ToString();
            string sdfFlags = RenderPipeline.ResolveShaderFlags(typeof(SDFShader3D)).ToString();
            List<ShaderCompileSnapshot> current = [];
            foreach (ShaderCompileSnapshot snapshot in active)
            {
                string expected = snapshot.Shader == nameof(SDFShader3D) ? sdfFlags : defaultFlags;
                if (snapshot.Flags == expected) current.Add(snapshot);
            }

            if (tasks.Count > 0) RemoveFinished(current);
            foreach (ShaderCompileSnapshot snapshot in current) Report(snapshot);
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
                EditorTaskManager.Remove(task.Id, force: true);
                tasks.Remove(key);
                lastWholeSecond.Remove(key);
            }
        }

        /// <summary>
        /// Drops every compile row and starts a new tracking epoch in the monitor. Called
        /// when the shader model/optimization changes or the cache is cleared, so tasks for
        /// obsolete compiles disappear immediately instead of lingering until the detached
        /// DXC call returns, and their completion cannot clear a newer compile's row.
        /// </summary>
        internal static void Reset()
        {
            ShaderCompileMonitor.ResetActiveCompiles();

            foreach (EditorTask task in tasks.Values)
                EditorTaskManager.Remove(task.Id, force: true);

            tasks.Clear();
            lastWholeSecond.Clear();
        }

        /// <summary>Compiles shorter than this are cache hits or small shaders; showing them would flicker.</summary>
        private const double MinimumVisibleSeconds = 0.25;

        private void Report(ShaderCompileSnapshot snapshot)
        {
            string key = Key(snapshot);
            if (!tasks.TryGetValue(key, out EditorTask? task))
            {
                if (snapshot.ElapsedSeconds < MinimumVisibleSeconds) return;
                task = EditorTaskManager.Create(
                    Title(snapshot),
                    snapshot.Phase == ShaderCompilePhase.PipelineState
                        ? snapshot.KernelTotal > 0
                            ? $"Creating {snapshot.KernelTotal} D3D12 pipeline state(s)"
                            : "Creating D3D12 pipeline states"
                        : "Compiling with DXC",
                    0f,
                    MaterialIconKind.Texture,
                    indeterminate: true,
                    automatic: true,
                    sortOrder: 1,
                    sortKey: SortKey(snapshot));
                tasks[key] = task;
                lastWholeSecond[key] = -1;
            }

            int wholeSeconds = (int)snapshot.ElapsedSeconds;
            if (lastWholeSecond[key] == wholeSeconds) return;
            lastWholeSecond[key] = wholeSeconds;

            string title = Title(snapshot);
            if (task.Name != title) task.Name = title;
            string elapsed = FormatElapsed(snapshot.ElapsedSeconds);
            task.Description = snapshot.Phase == ShaderCompilePhase.PipelineState
                ? PipelineStateDescription(snapshot, elapsed)
                : $"kernel '{snapshot.Kernel}' - {elapsed} elapsed";
            EditorTaskManager.Update(task.Id, 0f);
        }

        private static string PipelineStateDescription(ShaderCompileSnapshot snapshot, string elapsed)
        {
            if (snapshot.KernelTotal <= 0)
                return $"driver pipeline-state creation - {elapsed} elapsed";

            if (snapshot.KernelStep <= 0 || string.IsNullOrEmpty(snapshot.Kernel))
                return $"driver pipeline-state creation - {snapshot.KernelTotal} kernel(s) queued - {elapsed} elapsed";

            string description = $"driver pipeline-state creation - kernel {snapshot.KernelStep}/{snapshot.KernelTotal} '{snapshot.Kernel}'";
            if (snapshot.KernelElapsedSeconds >= 1.0)
                description += $" ({FormatElapsed(snapshot.KernelElapsedSeconds)})";
            description += $" - {elapsed} elapsed";
            if (snapshot.InFlightKernels > 1)
                description += $" ({snapshot.InFlightKernels} in flight)";
            return description;
        }

        /// <summary>
        /// Task title including the selected optimization level, e.g.
        /// <c>Compiling SDFShader3D (O2)</c> or <c>Building pipeline states for SDFShader3D (O2)</c>.
        /// </summary>
        private static string Title(ShaderCompileSnapshot snapshot)
            => snapshot.Phase == ShaderCompilePhase.PipelineState
                ? $"Building pipeline states for {snapshot.Shader} ({FormatLevel(snapshot.Flags)})"
                : $"Compiling {snapshot.Shader} ({FormatLevel(snapshot.Flags)})";

        private static string FormatLevel(string flags)
        {
            if (flags.Contains("OptimizationLevel1", StringComparison.Ordinal)) return "O1";
            if (flags.Contains("OptimizationLevel2", StringComparison.Ordinal)) return "O2";
            if (flags.Contains("OptimizationLevel3", StringComparison.Ordinal)) return "O3";
            if (flags.Contains("SkipOptimization", StringComparison.Ordinal)) return "Od";
            return "O3";
        }

        private static string Key(ShaderCompileSnapshot snapshot)
            => snapshot.Phase == ShaderCompilePhase.PipelineState
                ? snapshot.Shader + "|#pso"
                : snapshot.Shader + "|" + snapshot.Kernel;

        /// <summary>
        /// Display order for compile rows: shader name, then DXC kernels before the
        /// pipeline-state row, then kernel name. Mirrors <see cref="ShaderCompileMonitor"/>'s
        /// snapshot order so rows keep the same position regardless of which kernel started
        /// or finished first (DXC compiles the kernels in parallel).
        /// </summary>
        private static string SortKey(ShaderCompileSnapshot snapshot)
            => snapshot.Shader + "|" + (int)snapshot.Phase + "|" +
               (snapshot.Phase == ShaderCompilePhase.PipelineState ? "#pso" : snapshot.Kernel);

        private static string FormatElapsed(double seconds)
        {
            if (seconds < 60.0) return $"{seconds:F0}s";
            int minutes = (int)(seconds / 60.0);
            return $"{minutes}:{(int)(seconds - minutes * 60.0):00}";
        }
    }
}
