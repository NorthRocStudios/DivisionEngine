//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System.Diagnostics;

namespace DivisionEngine.Rendering
{
    /// <summary>Which stage of a shader build a task is reporting.</summary>
    public enum ShaderCompilePhase
    {
        /// <summary>DXC is compiling one kernel's HLSL to DXIL.</summary>
        DxcCompile,
        /// <summary>The graphics driver is creating the D3D12 pipeline state(s).</summary>
        PipelineState,
    }

    /// <summary>
    /// One kernel compile that is currently inside DXC.
    /// </summary>
    /// <remarks>
    /// DXC has no progress callback: a kernel is one blocking call that can take
    /// minutes. A snapshot carries the stage and the elapsed time instead, which is what
    /// lets the editor show a live (indeterminate) task rather than a frozen one.
    /// </remarks>
    public readonly struct ShaderCompileSnapshot
    {
        /// <summary>Creates a snapshot.</summary>
        public ShaderCompileSnapshot(string shader, string kernel, string flags, double elapsedSeconds,
            ShaderCompilePhase phase = ShaderCompilePhase.DxcCompile)
        {
            Shader = shader;
            Kernel = kernel;
            Flags = flags;
            ElapsedSeconds = elapsedSeconds;
            Phase = phase;
        }

        /// <summary>Shader type name, e.g. <c>SDFShader3D</c>.</summary>
        public string Shader { get; }

        /// <summary>Kernel (entry point) being compiled.</summary>
        public string Kernel { get; }

        /// <summary>DXC flags the kernel is compiled with.</summary>
        public string Flags { get; }

        /// <summary>Seconds since this kernel's compile started.</summary>
        public double ElapsedSeconds { get; }

        /// <summary>DXC compile or pipeline-state creation.</summary>
        public ShaderCompilePhase Phase { get; }

        /// <summary>
        /// 1-based index of the kernel currently being turned into a pipeline state, or 0
        /// while the first one is starting / before any progress is known.
        /// </summary>
        public int KernelStep { get; init; }

        /// <summary>Number of kernels in the pipeline-state phase, or 0 when unknown.</summary>
        public int KernelTotal { get; init; }

        /// <summary>
        /// Number of pipeline-state creations currently in flight. Greater than 1 when the
        /// memory-budgeted parallel scheduler is running several kernels at once.
        /// </summary>
        public int InFlightKernels { get; init; }

        /// <summary>Seconds the current pipeline-state kernel has been running.</summary>
        public double KernelElapsedSeconds { get; init; }
    }

    /// <summary>
    /// Tracks in-flight shader kernel compiles so the editor can show them as tasks.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The monitor is fed by <see cref="DivisionShaderCompiler.Log"/>, so it covers every
    /// compile path - the renderer's first frame, the background preload, shader reload -
    /// without those call sites having to report anything. The editor polls
    /// <see cref="Snapshot"/> from its update thread; the compile happens on worker
    /// threads and the monitor is thread-safe.
    /// </para>
    /// <para>
    /// DXC kernel compiles are tracked from the compiler log; the driver's blocking
    /// pipeline-state creation is reported explicitly through <see cref="BeginPipelineState"/>.
    /// Translation is seconds (and is already visible in the log), so it gets no task.
    /// </para>
    /// </remarks>
    public static class ShaderCompileMonitor
    {
        private static readonly object Sync = new();
        // One entry per in-flight compile, keyed by shader/kernel (or shader/#pso). A list
        // is needed because a settings change can start a new compile of the same kernel
        // while the superseded compile is still inside DXC; the old one must not hide or
        // remove the new one's row.
        private static readonly Dictionary<string, List<ActiveCompile>> Active = new(StringComparer.Ordinal);
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly object SubscribeSync = new();
        private static bool subscribed;

        /// <summary>
        /// Compile-tracking epoch. <see cref="ResetActiveCompiles"/> advances it, hiding
        /// compiles that started before a shader-setting change or cache clear without
        /// trying to cancel the blocking DXC call. Their completion is still consumed so
        /// it cannot remove an entry from the new epoch.
        /// </summary>
        private static int epoch;

        /// <summary>Most recent finished compiles, newest last (bounded).</summary>
        private static readonly List<string> Recent = [];

        private sealed class ActiveCompile
        {
            public int Epoch;
            public string Shader = string.Empty;
            public string Kernel = string.Empty;
            public string Flags = string.Empty;
            public ShaderCompilePhase Phase;
            public double StartedSeconds;
            public int TotalKernels;
            public int CompletedKernels;
            public readonly Dictionary<string, InFlightKernel> InFlight = new(StringComparer.Ordinal);
        }

        private readonly struct InFlightKernel(string name, int step, double startedSeconds)
        {
            public string Name { get; } = name;
            public int Step { get; } = step;
            public double StartedSeconds { get; } = startedSeconds;
        }

        private static string Key(string shader, string kernel, ShaderCompilePhase phase) =>
            phase == ShaderCompilePhase.PipelineState ? shader + "|#pso" : shader + "|" + kernel;

        /// <summary>
        /// Subscribes to the shader compiler log. Idempotent and cheap; call it before
        /// the first compile (the editor calls it from its update loop).
        /// </summary>
        public static void EnsureSubscribed()
        {
            if (subscribed) return;
            lock (SubscribeSync)
            {
                if (subscribed) return;
                subscribed = true;
                try
                {
                    DivisionShaderCompiler.Log += OnShaderLog;
                }
                catch
                {
                    // Diagnostics must never prevent rendering.
                }
            }
        }

        /// <summary>
        /// Starts a new tracking epoch. Every compile running at this moment becomes stale:
        /// it is hidden from <see cref="Snapshot"/> immediately and its completion event
        /// cannot clear a newer compile of the same shader/kernel. Called when the shader
        /// model/optimization changes or the shader cache is cleared/restarted, so the
        /// editor task list drops obsolete rows at once while the old DXC calls wind down.
        /// </summary>
        public static void ResetActiveCompiles()
        {
            lock (Sync)
            {
                epoch++;
            }
        }

        /// <summary>
        /// Kernel compiles that are running right now, oldest first.
        /// </summary>
        public static IReadOnlyList<ShaderCompileSnapshot> Snapshot()
        {
            lock (Sync)
            {
                if (Active.Count == 0) return [];

                List<ShaderCompileSnapshot> result = new(Active.Count);
                double now = Clock.Elapsed.TotalSeconds;
                foreach (List<ActiveCompile> compiles in Active.Values)
                {
                    for (int index = 0; index < compiles.Count; index++)
                    {
                        ActiveCompile compile = compiles[index];
                        if (compile.Epoch != epoch) continue; // superseded compile, still winding down

                        if (compile.Phase == ShaderCompilePhase.PipelineState)
                        {
                            InFlightKernel current = default;
                            int inFlight = 0;
                            foreach (InFlightKernel kernel in compile.InFlight.Values)
                            {
                                inFlight++;
                                if (kernel.Step >= current.Step) current = kernel;
                            }

                            result.Add(new ShaderCompileSnapshot(
                                compile.Shader, current.Step > 0 ? current.Name : compile.Kernel, compile.Flags,
                                Math.Max(0.0, now - compile.StartedSeconds), compile.Phase)
                            {
                                KernelStep = current.Step > 0 ? current.Step : Math.Min(compile.CompletedKernels, compile.TotalKernels),
                                KernelTotal = compile.TotalKernels,
                                InFlightKernels = inFlight,
                                KernelElapsedSeconds = current.Step > 0 ? Math.Max(0.0, now - current.StartedSeconds) : 0.0,
                            });
                        }
                        else
                        {
                            result.Add(new ShaderCompileSnapshot(
                                compile.Shader, compile.Kernel, compile.Flags,
                                Math.Max(0.0, now - compile.StartedSeconds), compile.Phase));
                        }
                    }
                }
                result.Sort(static (a, b) =>
                {
                    int byShader = string.CompareOrdinal(a.Shader, b.Shader);
                    if (byShader != 0) return byShader;
                    int byPhase = a.Phase.CompareTo(b.Phase);
                    return byPhase != 0 ? byPhase : string.CompareOrdinal(a.Kernel, b.Kernel);
                });
                return result;
            }
        }

        /// <summary>
        /// Reports the blocking D3D12 pipeline-state creation that follows DXC. The driver
        /// exposes no progress inside this call, so the task is indeterminate like the DXC
        /// kernels; it keeps the task list alive across the compile-to-PSO transition, which
        /// is the longest part of a cold optimized SDF build.
        /// </summary>
        /// <param name="shader">Shader type name.</param>
        /// <param name="flags">DXC flags string (used by the task title).</param>
        /// <param name="kernelCount">
        /// Number of kernels whose pipeline states will be created, so the task can show
        /// "kernel N/M" before the first kernel reports in.
        /// </param>
        public static IDisposable BeginPipelineState(string shader, string flags, int kernelCount = 0)
        {
            string key = Key(shader, "#pso", ShaderCompilePhase.PipelineState);
            ActiveCompile compile = new()
            {
                Shader = shader,
                Kernel = "pipeline state",
                Flags = flags,
                Phase = ShaderCompilePhase.PipelineState,
                StartedSeconds = Clock.Elapsed.TotalSeconds,
                TotalKernels = kernelCount,
            };
            lock (Sync)
            {
                compile.Epoch = epoch;
                AddActive(key, compile);
            }
            return new Scope(() =>
            {
                lock (Sync) RemoveActive(key, compile);
            });
        }

        private static void AddActive(string key, ActiveCompile compile)
        {
            if (!Active.TryGetValue(key, out List<ActiveCompile>? compiles))
                Active[key] = compiles = [];
            compiles.Add(compile);
        }

        private static bool RemoveActive(string key, ActiveCompile compile)
        {
            if (!Active.TryGetValue(key, out List<ActiveCompile>? compiles)) return false;
            bool removed = compiles.Remove(compile);
            if (compiles.Count == 0) Active.Remove(key);
            return removed;
        }

        private sealed class Scope(Action onDispose) : IDisposable
        {
            private int disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0) onDispose();
            }
        }

        /// <summary>Names of the compiles that finished since the last call, then clears them.</summary>
        public static IReadOnlyList<string> ConsumeFinished()
        {
            lock (Sync)
            {
                if (Recent.Count == 0) return [];
                string[] finished = [.. Recent];
                Recent.Clear();
                return finished;
            }
        }

        private static void OnShaderLog(ShaderLogLevel level, string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            if (TryParsePipelineState(message, out string psoShader, out string psoKernel,
                    out int step, out int total, out bool psoStarting, out bool psoFinished))
            {
                lock (Sync)
                {
                    string psoKey = Key(psoShader, "#pso", ShaderCompilePhase.PipelineState);
                    ActiveCompile? active = null;
                    if (Active.TryGetValue(psoKey, out List<ActiveCompile>? psoCompiles))
                    {
                        for (int index = psoCompiles.Count - 1; index >= 0; index--)
                            if (psoCompiles[index].Epoch == epoch) { active = psoCompiles[index]; break; }
                    }
                    if (active is null) return;

                    if (total > 0) active.TotalKernels = total;
                    if (psoStarting)
                    {
                        active.InFlight[psoKernel] = new InFlightKernel(
                            psoKernel, step, Clock.Elapsed.TotalSeconds);
                    }
                    else if (psoFinished)
                    {
                        if (active.InFlight.Remove(psoKernel) || step > 0)
                            active.CompletedKernels = Math.Max(active.CompletedKernels, step);
                    }
                }
                return;
            }

            if (!TryParse(message, out string shader, out string kernel, out string flags, out bool starting))
                return;

            lock (Sync)
            {
                string key = Key(shader, kernel, ShaderCompilePhase.DxcCompile);
                if (starting)
                {
                    AddActive(key, new ActiveCompile
                    {
                        Epoch = epoch,
                        Shader = shader,
                        Kernel = kernel,
                        Flags = flags,
                        Phase = ShaderCompilePhase.DxcCompile,
                        StartedSeconds = Clock.Elapsed.TotalSeconds,
                    });
                    return;
                }

                if (!Active.TryGetValue(key, out List<ActiveCompile>? compiles) || compiles.Count == 0) return;

                // Prefer retiring a superseded (hidden) compile: an old finish must not make
                // a newer compile's row disappear. In the common order (old compile started
                // first and finishes first) the two events pair up correctly; if the newer
                // compile finishes first the old row is retired instead and the new row stays
                // until the old compile ends, which is the safe failure mode.
                int finishedIndex = compiles.FindIndex(c => c.Epoch != epoch);
                if (finishedIndex < 0) finishedIndex = compiles.FindIndex(c => c.Epoch == epoch);
                if (finishedIndex < 0) return;

                ActiveCompile finished = compiles[finishedIndex];
                compiles.RemoveAt(finishedIndex);
                if (compiles.Count == 0) Active.Remove(key);
                if (finished.Epoch != epoch) return;

                string label = shader + " / " + kernel;
                if (Recent.Count == 32) Recent.RemoveAt(0);
                Recent.Add(label);
            }
        }

        /// <summary>
        /// Parses the compiler's structured log lines. They are the compiler's public
        /// diagnostics (see <see cref="DivisionShaderCompiler.Log"/>), so the format is
        /// stable: <c>Shader 'X' kernel 'Y': compiling HLSL (...)...</c> starts a kernel
        /// and <c>compiled in ... / cache hit ... / compilation failed</c> ends it.
        /// </summary>
        private static bool TryParse(string message, out string shader, out string kernel,
            out string flags, out bool starting)
        {
            shader = string.Empty;
            kernel = string.Empty;
            flags = string.Empty;
            starting = false;

            int shaderStart = message.IndexOf("Shader '", StringComparison.Ordinal);
            if (shaderStart < 0) return false;
            int shaderEnd = message.IndexOf('\'', shaderStart + 8);
            if (shaderEnd < 0) return false;
            shader = message[(shaderStart + 8)..shaderEnd];

            int kernelStart = message.IndexOf("kernel '", shaderEnd, StringComparison.Ordinal);
            if (kernelStart < 0) return false;
            int kernelEnd = message.IndexOf('\'', kernelStart + 8);
            if (kernelEnd < 0) return false;
            kernel = message[(kernelStart + 8)..kernelEnd];

            string rest = message.AsSpan(kernelEnd + 1).ToString();
            if (rest.StartsWith(": compiling HLSL", StringComparison.Ordinal))
            {
                starting = true;
                int open = rest.IndexOf('(');
                int close = rest.LastIndexOf(')');
                if (open >= 0 && close > open)
                    flags = rest.Substring(open + 1, close - open - 1);
                return true;
            }

            if (rest.StartsWith(": compiled in", StringComparison.Ordinal)) return true;
            if (rest.StartsWith(": cache hit", StringComparison.Ordinal)) return true;
            if (rest.StartsWith(": compilation failed", StringComparison.Ordinal)) return true;
            return false;
        }

        /// <summary>
        /// Parses the pipeline-state progress lines emitted by <c>DivisionShader</c>:
        /// <c>Shader 'X' kernel 'Y': creating pipeline state (2/6, ...)</c>,
        /// <c>... pipeline state created in 123 ms (2/6, ...)</c> and
        /// <c>... pipeline state failed after 12 ms: ...</c>. Starts and finishes are
        /// matched against an active <see cref="BeginPipelineState"/> scope, so the
        /// synchronous/no-task call paths are unaffected.
        /// </summary>
        private static bool TryParsePipelineState(string message, out string shader, out string kernel,
            out int step, out int total, out bool starting, out bool finished)
        {
            shader = string.Empty;
            kernel = string.Empty;
            step = 0;
            total = 0;
            starting = false;
            finished = false;

            int shaderStart = message.IndexOf("Shader '", StringComparison.Ordinal);
            if (shaderStart < 0) return false;
            int shaderEnd = message.IndexOf('\'', shaderStart + 8);
            if (shaderEnd < 0) return false;
            shader = message[(shaderStart + 8)..shaderEnd];

            int kernelStart = message.IndexOf("kernel '", shaderEnd, StringComparison.Ordinal);
            if (kernelStart < 0) return false;
            int kernelEnd = message.IndexOf('\'', kernelStart + 8);
            if (kernelEnd < 0) return false;
            kernel = message[(kernelStart + 8)..kernelEnd];

            string rest = message.AsSpan(kernelEnd + 1).ToString();
            if (rest.StartsWith(": creating pipeline state", StringComparison.Ordinal))
                starting = true;
            else if (rest.StartsWith(": pipeline state created in", StringComparison.Ordinal) ||
                     rest.StartsWith(": pipeline state failed after", StringComparison.Ordinal))
                finished = true;
            else
                return false;

            int open = rest.IndexOf('(');
            if (open >= 0)
            {
                int slash = rest.IndexOf('/', open + 1);
                int close = rest.IndexOfAny([',', ')'], Math.Max(slash + 1, open + 1));
                if (slash > open && close > slash &&
                    int.TryParse(rest.AsSpan(open + 1, slash - open - 1), out int s) &&
                    int.TryParse(rest.AsSpan(slash + 1, close - slash - 1), out int t))
                {
                    step = s;
                    total = t;
                }
            }

            return true;
        }
    }
}
