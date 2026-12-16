//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//

// Groupshared probe for `DivisionEngine.Editor.exe --cli compute featuretest`.
//
// `GroupsharedBlockSumProbe` is a 256-thread block reduction that stages every
// value in `[GroupShared(256)]` memory and reduces it with a tree of eight
// `Barriers.GroupMemoryBarrierWithGroupSync()` steps. It is deliberately
// different from the simpler single-barrier reduction in WaveProbes.cs: it
// exercises repeated barriers and a barrier-safe partial block, where threads
// past the element count contribute zero instead of returning early.
//
// `GroupsharedProbes.RunAll(context, iterations)` is the entry point the CLI
// feature test calls. It runs two cases and returns per-group expected and
// actual sums:
//
//  - `groupshared-blocksum`      — 64 full blocks (16,384 elements).
//  - `groupshared-blocksum-tail` — 8 blocks with a partial last block
//                                  (2,011 elements; 219 valid threads and
//                                  37 idle threads in the last group).
//
#pragma warning disable CA1416 // Validate platform compatibility

using System;
using System.Collections.Generic;
using System.Diagnostics;
using DivisionEngine.Graphics;

namespace DivisionEngine.Editor.CLI
{
    /// <summary>
    /// Sums one 256-element input block per thread group with a groupshared tree
    /// reduction. A partial final block is supported: threads whose index is past
    /// <see cref="count"/> contribute zero and still reach every barrier.
    /// </summary>
    [Shader]
    [FeatureProbe]
    public struct GroupsharedBlockSumProbe
    {
        /// <summary>Number of leading input elements to reduce.</summary>
        public int count;

        /// <summary>Input values; only the first <see cref="count"/> are read.</summary>
        [ShaderResource] public StructuredBuffer<uint> input;

        /// <summary>One sum per thread group; length is the dispatched group count.</summary>
        [ShaderResource] public RWStructuredBuffer<uint> output;

        /// <summary>Per-thread partial sums for one 256-thread block.</summary>
        [GroupShared(256)] public uint[] scratch;

        /// <summary>Reduces one 256-element block per thread group.</summary>
        [Kernel(256, 1, 1)]
        public void Execute(uint3 id)
        {
            int index = (int)id.x;
            int lane = index & 255;
            int group = index >> 8;

            // Nothing may return before the barriers below, so an incomplete block
            // has its idle threads contribute zero instead of exiting.
            uint value = 0u;
            if (index < count)
                value = input[index];

            scratch[lane] = value;
            Barriers.GroupMemoryBarrierWithGroupSync();

            for (int stride = 128; stride > 0; stride >>= 1)
            {
                if (lane < stride)
                    scratch[lane] = scratch[lane] + scratch[lane + stride];
                Barriers.GroupMemoryBarrierWithGroupSync();
            }

            if (lane == 0)
                output[group] = scratch[0];
        }
    }

    /// <summary>
    /// Result of one groupshared probe case: the GPU block sums, the independent
    /// CPU reference sums, and the measured dispatch cost.
    /// </summary>
    public sealed class GroupsharedProbeResult
    {
        /// <summary>Probe name; matches the names used by the other feature probes.</summary>
        public string Name { get; init; } = string.Empty;

        /// <summary>True when every group sum matched the CPU reference exactly.</summary>
        public bool Passed { get; init; }

        /// <summary>Number of thread groups dispatched (one output sum each).</summary>
        public int Groups { get; init; }

        /// <summary>Number of input elements reduced.</summary>
        public int Elements { get; init; }

        /// <summary>Wall time per dispatch in milliseconds, including submission and readback.</summary>
        public double GpuMs { get; init; }

        /// <summary>Number of groups whose sum differed from the CPU reference.</summary>
        public int Mismatches { get; init; }

        /// <summary>Human-readable description of the case or the first mismatch.</summary>
        public string Message { get; init; } = string.Empty;

        /// <summary>CPU reference sum for each group.</summary>
        public uint[] Expected { get; init; } = [];

        /// <summary>GPU sum for each group, read back from the output buffer.</summary>
        public uint[] Actual { get; init; } = [];
    }

    /// <summary>
    /// Runs the groupshared feature probes against a caller-owned compute context.
    /// </summary>
    public static class GroupsharedProbes
    {
        /// <summary>Threads per block in the reduction (matches <c>[Kernel(256, 1, 1)]</c>).</summary>
        public const int ThreadsPerGroup = 256;

        /// <summary>Full-block case: 64 groups, 16,384 elements.</summary>
        public const int FullGroups = 64;

        /// <summary>Tail case: 8 groups, with the last group partially filled.</summary>
        public const int TailGroups = 8;

        /// <summary>Tail case: number of missing elements in the last group.</summary>
        public const int TailMissingElements = 37;

        /// <summary>Runs every groupshared probe case and returns one result per case.</summary>
        /// <param name="context">Compute context to compile and dispatch on.</param>
        /// <param name="iterations">Number of timed dispatches per case (at least 1).</param>
        public static IReadOnlyList<GroupsharedProbeResult> RunAll(
            DivisionComputeContext context, int iterations = 20)
        {
            ArgumentNullException.ThrowIfNull(context);
            return
            [
                RunBlockSum(context, iterations),
                RunBlockSumTail(context, iterations),
            ];
        }

        /// <summary>Runs the full-block reduction (64 groups, 16,384 elements).</summary>
        public static GroupsharedProbeResult RunBlockSum(
            DivisionComputeContext context, int iterations = 20)
            => RunBlockSumCase(context, "groupshared-blocksum",
                FullGroups, FullGroups * ThreadsPerGroup, iterations);

        /// <summary>
        /// Runs the partial-block reduction: 8 groups / 2,011 elements, so the last
        /// group has 219 live threads and 37 threads that must still reach the barriers.
        /// </summary>
        public static GroupsharedProbeResult RunBlockSumTail(
            DivisionComputeContext context, int iterations = 20)
            => RunBlockSumCase(context, "groupshared-blocksum-tail",
                TailGroups, TailGroups * ThreadsPerGroup - TailMissingElements, iterations);

        /// <summary>
        /// Convenience entry point: runs <see cref="RunAll"/>, writes one PASS/FAIL line
        /// per case through <paramref name="log"/>, and returns true when all passed.
        /// </summary>
        public static bool Run(
            DivisionComputeContext context, int iterations = 20, Action<string>? log = null)
        {
            IReadOnlyList<GroupsharedProbeResult> results = RunAll(context, iterations);
            bool passed = true;
            foreach (GroupsharedProbeResult result in results)
            {
                passed &= result.Passed;
                log?.Invoke($"  {(result.Passed ? "PASS" : "FAIL")} {result.Name}: " +
                            $"{result.Message} (gpu {result.GpuMs:F3} ms/dispatch)");
                log?.Invoke($"       expected: [{string.Join(", ", result.Expected)}]");
                log?.Invoke($"       actual  : [{string.Join(", ", result.Actual)}]");
            }
            return passed;
        }

        private static GroupsharedProbeResult RunBlockSumCase(
            DivisionComputeContext context, string name, int groups, int count, int iterations)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (iterations < 1)
                throw new ArgumentOutOfRangeException(nameof(iterations), iterations, "iterations must be at least 1.");
            if (groups < 1)
                throw new ArgumentOutOfRangeException(nameof(groups), groups, "groups must be at least 1.");
            if (count < 1 || count > groups * ThreadsPerGroup)
                throw new ArgumentOutOfRangeException(nameof(count), count, "count must fit in the dispatched groups.");

            // Deterministic per-element values: varied within a block and shifted per
            // group so a cross-group or lane-order bug cannot cancel out.
            uint[] input = new uint[count];
            for (int i = 0; i < count; i++)
                input[i] = ((uint)i * 37u + 11u) % 1000u + 1u + ((uint)i / ThreadsPerGroup) * 17u;

            // Independent CPU reference: plain running sum per 256-element block.
            uint[] expected = new uint[groups];
            for (int i = 0; i < count; i++)
                expected[i / ThreadsPerGroup] += input[i];

            using StructuredBuffer<uint> inputBuffer = context.CreateStructuredBuffer(input);
            using RWStructuredBuffer<uint> outputBuffer = context.CreateRWStructuredBuffer<uint>(groups);
            using DivisionShader shader = context.CompileShader(typeof(GroupsharedBlockSumProbe));

            shader.SetInt("count", count);
            shader.SetStructuredBuffer("input", inputBuffer);
            shader.SetRWStructuredBuffer("output", outputBuffer);

            int kernel = shader.FindKernel("Execute");
            if (kernel < 0)
                throw new InvalidOperationException("Kernel 'Execute' not found in GroupsharedBlockSumProbe.");

            // Warm up the pipeline state and GPU clocks before timing.
            for (int i = 0; i < 3; i++)
                shader.Dispatch(kernel, (uint)groups, 1, 1);

            Stopwatch watch = Stopwatch.StartNew();
            for (int i = 0; i < iterations; i++)
                shader.Dispatch(kernel, (uint)groups, 1, 1);
            uint[] actual = outputBuffer.GetData(); // forces completion
            watch.Stop();

            int mismatches = 0;
            int firstMismatch = -1;
            for (int group = 0; group < groups; group++)
            {
                if (group >= actual.Length || actual[group] != expected[group])
                {
                    mismatches++;
                    if (firstMismatch < 0) firstMismatch = group;
                }
            }

            string shape = count == groups * ThreadsPerGroup
                ? $"{groups} groups x {ThreadsPerGroup} threads, {count} elements"
                : $"{groups} groups, {count} elements (last group {count - (groups - 1) * ThreadsPerGroup}/{ThreadsPerGroup}, " +
                  $"{groups * ThreadsPerGroup - count} idle threads)";

            string message;
            if (mismatches == 0 && actual.Length == groups)
                message = $"8-barrier groupshared tree reduction; {shape}";
            else if (firstMismatch >= 0)
                message = $"first mismatch at group {firstMismatch}: expected {expected[firstMismatch]}, " +
                          $"got {(firstMismatch < actual.Length ? actual[firstMismatch] : 0u)} ({shape})";
            else
                message = $"expected {groups} group sums, got {actual.Length} ({shape})";

            return new GroupsharedProbeResult
            {
                Name = name,
                Passed = mismatches == 0 && actual.Length == groups,
                Groups = groups,
                Elements = count,
                GpuMs = watch.Elapsed.TotalMilliseconds / iterations,
                Mismatches = mismatches,
                Message = message,
                Expected = expected,
                Actual = actual,
            };
        }
    }
}
