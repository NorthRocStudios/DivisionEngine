//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace DivisionEngine.Rendering
{
    /// <summary>
    /// One kernel compile that is currently inside D3DCompile.
    /// </summary>
    /// <remarks>
    /// D3DCompile has no progress callback: a kernel is one blocking call that can take
    /// minutes. A snapshot carries the stage and the elapsed time instead, which is what
    /// lets the editor show a live (indeterminate) task rather than a frozen one.
    /// </remarks>
    public readonly struct ShaderCompileSnapshot
    {
        /// <summary>Creates a snapshot.</summary>
        public ShaderCompileSnapshot(string shader, string kernel, string flags, double elapsedSeconds)
        {
            Shader = shader;
            Kernel = kernel;
            Flags = flags;
            ElapsedSeconds = elapsedSeconds;
        }

        /// <summary>Shader type name, e.g. <c>SDFShader3D</c>.</summary>
        public string Shader { get; }

        /// <summary>Kernel (entry point) being compiled.</summary>
        public string Kernel { get; }

        /// <summary>D3DCompile flags the kernel is compiled with.</summary>
        public string Flags { get; }

        /// <summary>Seconds since this kernel's compile started.</summary>
        public double ElapsedSeconds { get; }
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
    /// Only the D3DCompile stage is tracked, because that is the multi-minute one.
    /// Translation is seconds (and is already visible in the log), so it gets no task.
    /// </para>
    /// </remarks>
    public static class ShaderCompileMonitor
    {
        private static readonly object Sync = new();
        private static readonly Dictionary<string, ActiveCompile> Active = new(StringComparer.Ordinal);
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly object SubscribeSync = new();
        private static bool subscribed;

        /// <summary>Most recent finished compiles, newest last (bounded).</summary>
        private static readonly List<string> Recent = [];

        private sealed class ActiveCompile
        {
            public string Shader = string.Empty;
            public string Kernel = string.Empty;
            public string Flags = string.Empty;
            public double StartedSeconds;
        }

        private static string Key(string shader, string kernel) => shader + "|" + kernel;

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
        /// Kernel compiles that are running right now, oldest first.
        /// </summary>
        public static IReadOnlyList<ShaderCompileSnapshot> Snapshot()
        {
            lock (Sync)
            {
                if (Active.Count == 0) return [];

                List<ShaderCompileSnapshot> result = new(Active.Count);
                double now = Clock.Elapsed.TotalSeconds;
                foreach (ActiveCompile compile in Active.Values)
                {
                    result.Add(new ShaderCompileSnapshot(
                        compile.Shader, compile.Kernel, compile.Flags,
                        Math.Max(0.0, now - compile.StartedSeconds)));
                }
                result.Sort(static (a, b) => string.CompareOrdinal(a.Shader, b.Shader));
                return result;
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
            if (!TryParse(message, out string shader, out string kernel, out string flags, out bool starting))
                return;

            lock (Sync)
            {
                string key = Key(shader, kernel);
                if (starting)
                {
                    Active[key] = new ActiveCompile
                    {
                        Shader = shader,
                        Kernel = kernel,
                        Flags = flags,
                        StartedSeconds = Clock.Elapsed.TotalSeconds,
                    };
                    return;
                }

                if (!Active.Remove(key)) return;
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
            shader = message.Substring(shaderStart + 8, shaderEnd - (shaderStart + 8));

            int kernelStart = message.IndexOf("kernel '", shaderEnd, StringComparison.Ordinal);
            if (kernelStart < 0) return false;
            int kernelEnd = message.IndexOf('\'', kernelStart + 8);
            if (kernelEnd < 0) return false;
            kernel = message.Substring(kernelStart + 8, kernelEnd - (kernelStart + 8));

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
    }
}
