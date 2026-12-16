//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// `DivisionEngine.Editor.exe --cli compute featuretest` - GPU-vs-CPU probes for
// the DivisionCompute 0.9.0 feature set that the engine did not previously use:
//
//   wave-groupshared     SM 6.0 wave basics + groupshared reduction in 256-thread groups
//   groupshared-blocksum 8-barrier groupshared tree reduction (full and partial blocks)
//   sm65-gate            Wave.Match / Wave.MultiPrefix* must fail under the default SM 6.0
//   wave-sm65            Wave.Match + Wave.MultiPrefix* under a Model6_5 context
//   workgraph-doubling   work graph: broadcasting root -> thread child (lib_6_8)
//   workgraph-cpu-input  work graph: CPU input records dispatched on ComputeQueue
//   compute-queue        dispatch on context.ComputeQueue + automatic cross-queue ordering
//   command-list         two dispatches in one DivisionCommandList with a uniform update
//   fence-wait           GPU Signal + CPU DivisionFence.Wait before readback
//   partial-buffer       Buffer<float>.SetData(elementOffset, span) leaves neighbours untouched
//   partial-structured   StructuredBuffer<uint> partial update + pre-GPU bounds validation
//   device-health        device not removed after all of the above
//
// Every probe has a CPU reference and reports PASS, FAIL or SKIP (capability not
// supported by the adapter). Exit code is 0 when nothing failed; skipped probes
// are reported separately and do not fail the command.
//
// Wiring (owned by DivisionComputeCLI.cs):
//   case "featuretest": return FeatureTestRun.Run(args);
//
#pragma warning disable CA1416 // Validate platform compatibility

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using DivisionEngine.Editor.CLI;
using DivisionEngine.Graphics;
using Vortice.Direct3D12;

namespace DivisionEngine.Editor
{
    /// <summary>Outcome of one feature probe.</summary>
    public enum FeatureProbeStatus
    {
        /// <summary>The probe ran and matched its CPU reference.</summary>
        Passed,

        /// <summary>The probe ran and disagreed with its CPU reference or threw.</summary>
        Failed,

        /// <summary>The adapter does not support the feature; nothing was run.</summary>
        Skipped,
    }

    /// <summary>Result of one feature probe.</summary>
    public sealed class FeatureProbeResult
    {
        /// <summary>Probe name, e.g. <c>wave-sm65</c>.</summary>
        public required string Name { get; init; }

        /// <summary>Pass, fail or skip.</summary>
        public required FeatureProbeStatus Status { get; init; }

        /// <summary>Human-readable evidence, CPU reference notes or failure detail.</summary>
        public string Detail { get; init; } = string.Empty;

        /// <summary>Wall-clock time spent in the probe, in milliseconds.</summary>
        public double ElapsedMs { get; init; }
    }

    /// <summary>Aggregate result of a feature-probe run.</summary>
    public sealed class FeatureProbeSummary
    {
        /// <summary>Per-probe results in execution order.</summary>
        public required IReadOnlyList<FeatureProbeResult> Results { get; init; }

        /// <summary>Number of probes that ran (or were skipped for lack of hardware support).</summary>
        public int Total => Results.Count;

        /// <summary>Number of probes that passed.</summary>
        public int Passed => Results.Count(result => result.Status == FeatureProbeStatus.Passed);

        /// <summary>Number of probes that failed.</summary>
        public int Failed => Results.Count(result => result.Status == FeatureProbeStatus.Failed);

        /// <summary>Number of probes skipped because the adapter lacks the feature.</summary>
        public int Skipped => Results.Count(result => result.Status == FeatureProbeStatus.Skipped);

        /// <summary>True when no probe failed; skipped probes do not count as failures.</summary>
        public bool Succeeded => Failed == 0;
    }

    /// <summary>
    /// Runs the DivisionCompute 0.9.0 feature probes. Call <see cref="Run"/> from a
    /// CLI command to print the table and JSON summary, or <see cref="RunAll"/> to get
    /// the results programmatically.
    /// </summary>
    /// <remarks>
    /// The probes use two contexts: the default shader-model-6.0 context and, for
    /// <c>wave-sm65</c>, a second context created with
    /// <see cref="DivisionShaderModel.Model6_5"/>. Work graphs are gated on
    /// <see cref="DivisionDeviceFeatures.SupportsWorkGraphs"/> before anything is
    /// compiled, so unsupported adapters skip cleanly instead of paying for a
    /// <c>lib_6_8</c> compile and then failing in <c>CreateWorkGraph</c>.
    /// </remarks>
    public static class FeatureTestRun
    {
        private const string KernelName = "Execute";

        private static readonly string[] WaveGroupsharedFields =
        [
            "lane", "wavePos", "waveSize", "ActiveSum", "PrefixSum", "ReadLaneFirst",
            "ballot.x", "ballot.y", "ballot.z", "ballot.w",
        ];

        private static readonly string[] WaveMatchFields =
        [
            "Match.x", "Match.y", "Match.z", "Match.w", "wavePos", "waveSize",
            "MultiPrefixSum", "MultiPrefixProduct", "MultiPrefixCountBits", "lane",
        ];

        /// <summary>
        /// CLI entry point. Accepts the full argument list (starting with <c>--cli</c>),
        /// prints the per-probe table and a final JSON summary, and sets the process exit
        /// code through <see cref="DivisionCLI.SetExitCode"/>.
        /// </summary>
        /// <param name="args">The full argument list passed to the CLI.</param>
        /// <returns>True when the command was handled.</returns>
        public static bool Run(string[] args)
        {
            if (HasFlag(args, "--help") || HasFlag(args, "-h"))
            {
                PrintUsage();
                DivisionCLI.SetExitCode(0);
                return true;
            }

            bool verbose = HasFlag(args, "--verbose");
            bool debugLayer = HasFlag(args, "--debug-layer");
            bool warp = HasFlag(args, "--warp");
            string? filter = GetOption(args, "--filter");

            try
            {
                FeatureProbeSummary summary = RunAll(verbose, debugLayer, warp, filter);
                Console.WriteLine();
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{{\"featureprobes\":{0},\"passed\":{1},\"failed\":{2},\"skipped\":{3}}}",
                    summary.Total, summary.Passed, summary.Failed, summary.Skipped));
                DivisionCLI.SetExitCode(summary.Failed == 0 ? 0 : 1);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"featuretest: {ex.GetType().Name}: {ex.Message}");
                DivisionCLI.SetExitCode(1);
            }

            return true;
        }

        /// <summary>
        /// Runs the feature probes, printing the device header, per-probe table and
        /// (when verbose) DivisionCompute compiler logs. Does not print the JSON line or
        /// set the exit code; use <see cref="Run"/> for the complete CLI command.
        /// </summary>
        /// <param name="verbose">Forward shader compiler logs to the console.</param>
        /// <param name="debugLayer">Create the probe contexts with the D3D12 debug layer.</param>
        /// <param name="warp">Use the WARP software adapter.</param>
        /// <param name="filter">Run only probes whose name contains this text (case-insensitive).</param>
        /// <returns>The per-probe results.</returns>
        public static FeatureProbeSummary RunAll(
            bool verbose = false,
            bool debugLayer = false,
            bool warp = false,
            string? filter = null)
        {
            DivisionShader.Verbose = verbose;
            object consoleLock = new();
            Action<ShaderLogLevel, string>? logHandler = null;

            if (verbose)
            {
                logHandler = (level, message) =>
                {
                    lock (consoleLock)
                        Console.WriteLine($"  [{level}] {message}");
                };
                DivisionShaderCompiler.Log += logHandler;
            }

            try
            {
                var options = new DivisionComputeContextOptions
                {
                    EnableDebugLayer = debugLayer,
                    UseWarp = warp,
                };

                using DivisionComputeContext context = new(options);
                DivisionDeviceFeatures features = context.Features;
                PrintHeader(features, debugLayer);

                var results = new List<FeatureProbeResult>();

                void Add(string name, Func<ProbeOutcome> body)
                {
                    if (filter is not null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                        return;

                    FeatureProbeResult result = ExecuteProbe(name, body);
                    results.Add(result);
                    PrintResult(result);
                }

                Add("wave-groupshared", () => WaveGroupsharedProbe(context));
                Add("groupshared-blocksum", () => GroupsharedBlockSumProbe(context));
                Add("sm65-gate", () => Sm65GateProbe(context));
                Add("wave-sm65", () => Wave65Probe(features, debugLayer, warp));
                Add("workgraph-doubling", () => WorkGraphDoublingProbe(context, features));
                Add("workgraph-cpu-input", () => WorkGraphCpuInputProbe(context, features));
                Add("compute-queue", () => ComputeQueueProbe(context));
                Add("command-list", () => CommandListProbe(context));
                Add("fence-wait", () => FenceWaitProbe(context));
                Add("partial-buffer", () => PartialBufferProbe(context));
                Add("partial-structured", () => PartialStructuredProbe(context));
                Add("device-health", () => DeviceHealthProbe(context));

                if (results.Count == 0)
                    Console.WriteLine($"No probes matched filter '{filter}'.");

                return new FeatureProbeSummary { Results = results };
            }
            finally
            {
                if (logHandler is not null)
                    DivisionShaderCompiler.Log -= logHandler;
            }
        }

        #region probes

        /// <summary>
        /// 256-thread groups using GetLaneIndex/GetLaneCount, ActiveSum, PrefixSum,
        /// ReadLaneFirst and ActiveBallot, plus a groupshared block sum behind a group
        /// barrier. Two groups are dispatched with different value ranges.
        /// </summary>
        private static ProbeOutcome WaveGroupsharedProbe(DivisionComputeContext context)
        {
            const int groupSize = 256;
            const int groupCount = 2;
            const int fieldsPerThread = 10;
            const int threadCount = groupSize * groupCount;

            if (!context.Features.SupportsWaveOps)
                return ProbeOutcome.Skip(
                    $"device does not report wave ops; {nameof(FeatureWaveGroupsharedProbe)} needs shader model 6.0 wave support");

            using RWStructuredBuffer<uint> output = context.CreateRWStructuredBuffer<uint>(threadCount * fieldsPerThread);
            using RWStructuredBuffer<uint> blocks = context.CreateRWStructuredBuffer<uint>(groupCount);
            using DivisionShader shader = context.CompileShader(typeof(FeatureWaveGroupsharedProbe));

            shader.SetRWStructuredBuffer("output", output);
            shader.SetRWStructuredBuffer("blocks", blocks);
            shader.Dispatch(shader.FindKernel(KernelName), groupCount, 1, 1);

            uint[] actual = output.GetData();
            uint[] actualBlocks = blocks.GetData();
            uint waveSize = actual[2];
            if (waveSize == 0u || waveSize > 128u || groupSize % (int)waveSize != 0)
                return ProbeOutcome.Fail(
                    $"probe assumes a wave size that divides {groupSize} and fits the 128-bit ballot (device reported {waveSize})");

            uint[] expected = new uint[threadCount * fieldsPerThread];
            uint[] expectedBlocks = new uint[groupCount];

            for (int group = 0; group < groupCount; group++)
            {
                uint groupBias = (uint)group * 1000u;
                ulong blockSum = 0;

                for (int lane = 0; lane < groupSize; lane++)
                {
                    uint value = (uint)lane + 1u + groupBias;
                    blockSum += value;

                    int thread = group * groupSize + lane;
                    int b = thread * fieldsPerThread;
                    uint wavePos = (uint)lane % waveSize;
                    uint waveStart = (uint)lane - wavePos;

                    uint waveSum = 0u;
                    uint prefix = 0u;
                    uint ballotX = 0u, ballotY = 0u, ballotZ = 0u, ballotW = 0u;
                    for (uint j = 0u; j < waveSize; j++)
                    {
                        uint laneValue = waveStart + j + 1u + groupBias;
                        waveSum += laneValue;
                        if (j < wavePos)
                            prefix += laneValue;

                        if (laneValue % 2u == 0u)
                        {
                            uint bit = 1u << (int)(j % 32u);
                            if (j < 32u)
                                ballotX |= bit;
                            else if (j < 64u)
                                ballotY |= bit;
                            else if (j < 96u)
                                ballotZ |= bit;
                            else
                                ballotW |= bit;
                        }
                    }

                    expected[b + 0] = (uint)lane;
                    expected[b + 1] = wavePos;
                    expected[b + 2] = waveSize;
                    expected[b + 3] = waveSum;
                    expected[b + 4] = prefix;
                    expected[b + 5] = waveStart + 1u + groupBias;
                    expected[b + 6] = ballotX;
                    expected[b + 7] = ballotY;
                    expected[b + 8] = ballotZ;
                    expected[b + 9] = ballotW;
                }

                expectedBlocks[group] = (uint)blockSum;
            }

            string? mismatch = DescribeUIntMismatches(expected, actual, WaveGroupsharedFields, fieldsPerThread);
            if (mismatch is not null)
                return ProbeOutcome.Fail(mismatch);

            mismatch = DescribeUIntMismatches(expectedBlocks, actualBlocks);
            if (mismatch is not null)
                return ProbeOutcome.Fail($"groupshared block sums: {mismatch}");

            return ProbeOutcome.Pass(
                $"{groupCount}x{groupSize}-thread groups, wave size {waveSize}: GetLaneIndex/GetLaneCount, ActiveSum, PrefixSum, " +
                $"ReadLaneFirst and ActiveBallot matched; groupshared block sums {actualBlocks[0]}/{actualBlocks[1]} matched");
        }

        /// <summary>
        /// Runs the multi-barrier groupshared tree reduction cases (64 full blocks and an
        /// 8-block partial tail) and checks every group sum against its CPU reference.
        /// </summary>
        private static ProbeOutcome GroupsharedBlockSumProbe(DivisionComputeContext context)
        {
            var watch = Stopwatch.StartNew();
            IReadOnlyList<GroupsharedProbeResult> results = GroupsharedProbes.RunAll(context, 20);
            watch.Stop();

            foreach (GroupsharedProbeResult result in results)
            {
                if (result.Passed) continue;
                return ProbeOutcome.Fail($"{result.Name}: {result.Message}");
            }

            GroupsharedProbeResult full = results[0];
            GroupsharedProbeResult tail = results[1];
            return ProbeOutcome.Pass(
                $"8-barrier groupshared tree reduction; {full.Elements} elements / {full.Groups} groups " +
                $"({full.GpuMs:F3} ms/dispatch) and partial tail {tail.Elements} elements / {tail.Groups} groups " +
                $"({tail.GpuMs:F3} ms/dispatch, last block 219 live + 37 idle threads) matched the CPU sums");
        }

        /// <summary>
        /// The default context is shader model 6.0. Compiling the 6.5-only shader there
        /// must fail at DXC time with a diagnostic naming the shader model or opcode.
        /// </summary>
        private static ProbeOutcome Sm65GateProbe(DivisionComputeContext context)
        {
            try
            {
                using DivisionShader shader = context.CompileShader(typeof(FeatureWaveMatchProbe));
                return ProbeOutcome.Fail(
                    $"the {context.Options.ShaderModel} context compiled {nameof(FeatureWaveMatchProbe)}; " +
                    "Wave.Match and Wave.MultiPrefix* must require shader model 6.5");
            }
            catch (InvalidOperationException ex)
            {
                string diagnostic = Summarize(ex.Message, 360);
                bool clear = diagnostic.Contains("shader model", StringComparison.OrdinalIgnoreCase)
                    || diagnostic.Contains("WaveMatch", StringComparison.OrdinalIgnoreCase)
                    || diagnostic.Contains("WaveMultiPrefix", StringComparison.OrdinalIgnoreCase)
                    || diagnostic.Contains("cs_6_0", StringComparison.OrdinalIgnoreCase);

                return clear
                    ? ProbeOutcome.Pass($"SM 6.0 context rejects the 6.5-only shader: {diagnostic}")
                    : ProbeOutcome.Fail($"SM 6.0 compile failed without a shader-model or opcode diagnostic: {diagnostic}");
            }
        }

        /// <summary>
        /// Runs the 6.5-only shader in a context created with
        /// <see cref="DivisionShaderModel.Model6_5"/> and verifies Match masks and the
        /// MultiPrefix family against a CPU reference.
        /// </summary>
        private static ProbeOutcome Wave65Probe(DivisionDeviceFeatures features, bool debugLayer, bool warp)
        {
            if (!features.SupportsWaveOps || features.HighestShaderModel < ShaderModel.Model6_5)
                return ProbeOutcome.Skip(
                    $"device reports {features.HighestShaderModel} with wave ops {features.SupportsWaveOps}; " +
                    "Wave.Match and Wave.MultiPrefix* need shader model 6.5 with wave ops");

            using DivisionComputeContext context65 = new(new DivisionComputeContextOptions
            {
                EnableDebugLayer = debugLayer,
                UseWarp = warp,
                ShaderModel = DivisionShaderModel.Model6_5,
            });

            const int laneTotal = 64;
            const int fieldsPerLane = 10;

            using RWStructuredBuffer<uint> output = context65.CreateRWStructuredBuffer<uint>(laneTotal * fieldsPerLane);
            using DivisionShader shader = context65.CompileShader(typeof(FeatureWaveMatchProbe));
            shader.SetRWStructuredBuffer("output", output);
            shader.Dispatch(shader.FindKernel(KernelName), 1, 1, 1);

            uint[] actual = output.GetData();
            uint waveSize = actual[5];
            if (waveSize == 0u || waveSize > (uint)laneTotal || laneTotal % (int)waveSize != 0)
                return ProbeOutcome.Fail(
                    $"probe assumes a wave size that divides {laneTotal} (device reported {waveSize})");

            uint[] expected = new uint[laneTotal * fieldsPerLane];
            for (uint lane = 0u; lane < laneTotal; lane++)
            {
                uint wavePos = lane % waveSize;
                uint group = wavePos / 4u;

                uint[] matchWords = new uint[4];
                for (uint j = 0u; j < waveSize; j++)
                {
                    if (j / 4u == group)
                        matchWords[j / 32u] |= 1u << (int)(j % 32u);
                }

                uint sum = 0u;
                uint product = 1u;
                for (uint j = 1u; j <= wavePos; j++)
                {
                    sum = unchecked(sum + j);
                    product = unchecked(product * j);
                }

                int b = (int)lane * fieldsPerLane;
                expected[b + 0] = matchWords[0];
                expected[b + 1] = matchWords[1];
                expected[b + 2] = matchWords[2];
                expected[b + 3] = matchWords[3];
                expected[b + 4] = wavePos;
                expected[b + 5] = waveSize;
                expected[b + 6] = sum;
                expected[b + 7] = product;
                expected[b + 8] = wavePos;
                expected[b + 9] = lane;
            }

            string? mismatch = DescribeUIntMismatches(expected, actual, WaveMatchFields, fieldsPerLane);
            return mismatch is null
                ? ProbeOutcome.Pass(
                    $"Model6_5 context: Wave.Match masks in groups of 4 and MultiPrefixSum/Product/CountBits over {waveSize}-lane waves, " +
                    "64 threads; CPU reference matched")
                : ProbeOutcome.Fail(mismatch);
        }

        /// <summary>
        /// Broadcasting root (64 threads) spawns one thread-node record per thread; the
        /// child writes <c>value * 2</c> to <c>output[value - 1]</c>.
        /// </summary>
        private static ProbeOutcome WorkGraphDoublingProbe(DivisionComputeContext context, DivisionDeviceFeatures features)
        {
            if (!features.SupportsWorkGraphs)
                return WorkGraphSkip(features);

            const int count = 64;
            using RWStructuredBuffer<uint> output = context.CreateRWStructuredBuffer<uint>(count);
            using DivisionWorkGraph graph = context.CompileWorkGraph(typeof(FeatureDoublingWorkGraph));
            graph.SetRWStructuredBuffer("output", output);

            if (!graph.EntrypointNames.Contains("Root"))
                return ProbeOutcome.Fail($"expected entrypoint 'Root'; found [{string.Join(", ", graph.EntrypointNames)}]");

            graph.Dispatch("Root");

            uint[] actual = output.GetData();
            uint[] expected = new uint[count];
            for (int i = 0; i < count; i++)
                expected[i] = (uint)(i + 1) * 2u;

            string? mismatch = DescribeUIntMismatches(expected, actual);
            return mismatch is null
                ? ProbeOutcome.Pass(
                    $"lib_6_8 broadcasting->thread graph: {count} root threads spawn thread records; output[i]=(i+1)*2 matched")
                : ProbeOutcome.Fail(mismatch);
        }

        /// <summary>
        /// Dispatches four CPU input records (out of order) to the entry node on
        /// <see cref="DivisionComputeContext.ComputeQueue"/>; each record writes
        /// <c>value * 2</c> to its own slot.
        /// </summary>
        private static ProbeOutcome WorkGraphCpuInputProbe(DivisionComputeContext context, DivisionDeviceFeatures features)
        {
            if (!features.SupportsWorkGraphs)
                return WorkGraphSkip(features);

            // Out-of-order values prove each record is routed by its payload, not launch order.
            FeatureCpuInputPayload[] records =
            [
                new() { value = 3u },
                new() { value = 1u },
                new() { value = 4u },
                new() { value = 2u },
            ];
            uint[] expected = [2u, 4u, 6u, 8u];

            using RWStructuredBuffer<uint> output = context.CreateRWStructuredBuffer<uint>(records.Length);
            using DivisionWorkGraph graph = context.CompileWorkGraph(typeof(FeatureCpuInputWorkGraph));
            graph.SetRWStructuredBuffer("output", output);

            if (!graph.EntrypointNames.Contains("Root"))
                return ProbeOutcome.Fail($"expected entrypoint 'Root'; found [{string.Join(", ", graph.EntrypointNames)}]");

            graph.Dispatch<FeatureCpuInputPayload>("Root", records, context.ComputeQueue);

            uint[] actual = output.GetData();
            string? mismatch = DescribeUIntMismatches(expected, actual);
            return mismatch is null
                ? ProbeOutcome.Pass(
                    "CPU input records (values 3,1,4,2) dispatched on ComputeQueue: output[value-1]=value*2 -> [2,4,6,8] matched")
                : ProbeOutcome.Fail(mismatch);
        }

        /// <summary>
        /// Uploads zeros on the default queue, dispatches on
        /// <see cref="DivisionComputeContext.ComputeQueue"/> and reads back. Verifies
        /// automatic cross-queue ordering (upload -> compute -> readback) as well as the
        /// compute queue itself.
        /// </summary>
        private static ProbeOutcome ComputeQueueProbe(DivisionComputeContext context)
        {
            const int count = 64;
            const uint add = 7u;

            using RWStructuredBuffer<uint> output = context.CreateRWStructuredBuffer<uint>(count);
            using DivisionShader shader = context.CompileShader(typeof(FeatureIncrementProbe));

            // SetData submits an upload on DirectQueue; the ComputeQueue dispatch must wait
            // for it because AutoSynchronizeQueues is on by default. GetData then waits for
            // the ComputeQueue producer before reading back.
            output.SetData(new uint[count]);
            shader.SetUInt("add", add);
            shader.SetRWStructuredBuffer("output", output);
            shader.Dispatch(context.ComputeQueue, shader.FindKernel(KernelName), 1, 1, 1);

            uint[] actual = output.GetData();
            uint[] expected = new uint[count];
            Array.Fill(expected, add);

            string? mismatch = DescribeUIntMismatches(expected, actual);
            return mismatch is null
                ? ProbeOutcome.Pass(
                    $"ComputeQueue dispatch after DirectQueue upload; readback {count} x {add} (auto-sync upload->compute->readback)")
                : ProbeOutcome.Fail(mismatch);
        }

        /// <summary>
        /// Records two dispatches with different uniform values into one
        /// <see cref="DivisionCommandList"/> and submits it once.
        /// </summary>
        private static ProbeOutcome CommandListProbe(DivisionComputeContext context)
        {
            const int count = 64;

            using RWStructuredBuffer<uint> output = context.CreateRWStructuredBuffer<uint>(count);
            using DivisionShader shader = context.CompileShader(typeof(FeatureIncrementProbe));
            output.SetData(new uint[count]);
            shader.SetRWStructuredBuffer("output", output);
            int kernel = shader.FindKernel(KernelName);

            using (DivisionCommandList list = context.DirectQueue.CreateCommandList())
            {
                shader.SetUInt("add", 10u);
                shader.Dispatch(list, kernel, 1, 1, 1);
                shader.SetUInt("add", 5u);
                shader.Dispatch(list, kernel, 1, 1, 1);
                list.Submit();
            }

            uint[] actual = output.GetData();
            uint[] expected = new uint[count];
            Array.Fill(expected, 15u);

            string? mismatch = DescribeUIntMismatches(expected, actual);
            return mismatch is null
                ? ProbeOutcome.Pass(
                    $"one DivisionCommandList, two dispatches (+10 then +5) with per-dispatch uniform update; readback {count} x 15")
                : ProbeOutcome.Fail(mismatch);
        }

        /// <summary>
        /// Dispatches on the default queue, signals a <see cref="DivisionFence"/> and waits
        /// for it on the CPU before reading the result.
        /// </summary>
        private static ProbeOutcome FenceWaitProbe(DivisionComputeContext context)
        {
            const int count = 64;
            const uint add = 3u;

            using RWStructuredBuffer<uint> output = context.CreateRWStructuredBuffer<uint>(count);
            using DivisionShader shader = context.CompileShader(typeof(FeatureIncrementProbe));
            using DivisionFence fence = context.CreateFence();

            output.SetData(new uint[count]);
            shader.SetUInt("add", add);
            shader.SetRWStructuredBuffer("output", output);
            shader.Dispatch(context.DirectQueue, shader.FindKernel(KernelName), 1, 1, 1);
            context.DirectQueue.Signal(fence, 1);
            fence.Wait(1, 30_000);

            var failures = new List<string>();
            if (fence.CompletedValue < 1)
                failures.Add($"fence.CompletedValue is {fence.CompletedValue} after Wait(1, 30s)");

            uint[] actual = output.GetData();
            uint[] expected = new uint[count];
            Array.Fill(expected, add);
            string? mismatch = DescribeUIntMismatches(expected, actual);
            if (mismatch is not null)
                failures.Add(mismatch);

            return failures.Count == 0
                ? ProbeOutcome.Pass(
                    $"DirectQueue dispatch -> Signal(fence, 1) -> CPU Wait(1) completed at {fence.CompletedValue}; readback {count} x {add}")
                : ProbeOutcome.Fail(string.Join("; ", failures));
        }

        /// <summary>
        /// Updates a sub-range of a typed <c>Buffer&lt;float&gt;</c> with
        /// <c>SetData(elementOffset, span)</c> and verifies that elements before and after
        /// the range are unchanged.
        /// </summary>
        private static ProbeOutcome PartialBufferProbe(DivisionComputeContext context)
        {
            const int count = 32;
            const int offset = 7;
            float[] initial = new float[count];
            for (int i = 0; i < count; i++)
                initial[i] = i * 0.5f;

            float[] updates = [-1.5f, 42.25f, 7.0f, 100.125f, -0.25f];

            using Buffer<float> buffer = context.CreateBuffer(initial);
            buffer.SetData(offset, updates);
            float[] actual = buffer.GetData();

            float[] expected = (float[])initial.Clone();
            Array.Copy(updates, 0, expected, offset, updates.Length);

            string? mismatch = DescribeFloatMismatches(expected, actual);
            return mismatch is null
                ? ProbeOutcome.Pass(
                    $"Buffer<float>.SetData(offset={offset}, {updates.Length} elements): leading {offset} and trailing " +
                    $"{count - offset - updates.Length} elements untouched; updated range matched")
                : ProbeOutcome.Fail(mismatch);
        }

        /// <summary>
        /// Updates a sub-range of a <c>StructuredBuffer&lt;uint&gt;</c> and checks that the
        /// bounds validation for negative offsets and oversized spans throws before any
        /// GPU work and leaves the buffer unchanged.
        /// </summary>
        private static ProbeOutcome PartialStructuredProbe(DivisionComputeContext context)
        {
            const int count = 16;
            const int offset = 4;
            uint[] initial = new uint[count];
            for (int i = 0; i < count; i++)
                initial[i] = (uint)(i + 100);

            uint[] updates = [7u, 8u, 9u];

            using StructuredBuffer<uint> buffer = context.CreateStructuredBuffer(initial);
            buffer.SetData(offset, updates);
            uint[] actual = buffer.GetData();

            uint[] expected = (uint[])initial.Clone();
            Array.Copy(updates, 0, expected, offset, updates.Length);

            var failures = new List<string>();
            string? mismatch = DescribeUIntMismatches(expected, actual);
            if (mismatch is not null)
                failures.Add(mismatch);

            try
            {
                buffer.SetData(-1, [1u]);
                failures.Add("SetData(-1, span) did not throw");
            }
            catch (ArgumentOutOfRangeException)
            {
                // Expected: offset validation happens before any GPU work.
            }
            catch (Exception ex)
            {
                failures.Add($"SetData(-1, span) threw {ex.GetType().Name}, expected ArgumentOutOfRangeException");
            }

            try
            {
                buffer.SetData(count - 1, [1u, 2u]);
                failures.Add($"SetData({count - 1}, 2 elements) did not throw");
            }
            catch (ArgumentException)
            {
                // Expected: oversized span validation happens before any GPU work.
            }
            catch (Exception ex)
            {
                failures.Add($"SetData({count - 1}, 2 elements) threw {ex.GetType().Name}, expected ArgumentException");
            }

            if (failures.Count > 0)
                return ProbeOutcome.Fail(string.Join("; ", failures));

            // The rejected calls must not have modified the buffer.
            uint[] after = buffer.GetData();
            string? changed = DescribeUIntMismatches(expected, after);
            if (changed is not null)
                return ProbeOutcome.Fail($"buffer changed after rejected SetData: {changed}");

            return ProbeOutcome.Pass(
                $"StructuredBuffer<uint>.SetData(offset={offset}, {updates.Length} elements): leading {offset} and trailing " +
                $"{count - offset - updates.Length} untouched; negative offset and oversized span rejected without changing data");
        }

        /// <summary>
        /// Confirms the device was not removed while running the probes above.
        /// </summary>
        private static ProbeOutcome DeviceHealthProbe(DivisionComputeContext context)
        {
            bool lost = context.CheckDeviceLost();
            if (lost || context.IsDeviceLost)
                return ProbeOutcome.Fail(
                    $"device removed ({context.Device.DeviceRemovedReason}); CheckDeviceLost={lost}, IsDeviceLost={context.IsDeviceLost}");

            return ProbeOutcome.Pass(
                "device healthy after wave, groupshared, work-graph, compute-queue, fence and partial-upload probes");
        }

        #endregion probes

        #region output

        private static void PrintUsage()
        {
            Console.WriteLine("""
                Division CLI - compute feature probes (DivisionCompute 0.9.0)

                Usage:
                  DivisionEngine.Editor.exe --cli compute featuretest [options]

                Probes:
                  wave-groupshared     SM 6.0 wave basics + groupshared block sum (256-thread groups)
                  groupshared-blocksum 8-barrier groupshared tree reduction, full and partial blocks
                  sm65-gate            Wave.Match / Wave.MultiPrefix* rejected under the default SM 6.0
                  wave-sm65            Wave.Match + Wave.MultiPrefix* under a Model6_5 context
                  workgraph-doubling   broadcasting root -> thread child work graph (lib_6_8)
                  workgraph-cpu-input  CPU input records dispatched to an entry node
                  compute-queue        ComputeQueue dispatch + automatic cross-queue ordering
                  command-list         two dispatches batched in one DivisionCommandList
                  fence-wait           GPU fence signal + CPU fence wait before readback
                  partial-buffer       Buffer<float> element-offset partial upload
                  partial-structured   StructuredBuffer<uint> partial upload + bounds validation
                  device-health        device not removed after the probes

                Options:
                  --filter <text>   Only run probes whose name contains <text>
                  --verbose         Forward DivisionCompute shader compiler logs
                  --debug-layer     Create the probe contexts with the D3D12 debug layer
                  --warp            Use the WARP software adapter
                  --help            Show this message

                Probes print PASS, FAIL or SKIP; SKIP means the adapter lacks the feature
                (wave ops, shader model 6.5, or work graphs). Exit code is 0 when nothing
                failed. The final line is JSON: {"featureprobes":N,"passed":P,"failed":F,"skipped":S}.
                """);
        }

        private static void PrintHeader(DivisionDeviceFeatures features, bool debugLayer)
        {
            Console.WriteLine("DivisionCompute 0.9.0 feature probes");
            Console.WriteLine($"Adapter     : {features.AdapterName}{(features.IsWarp ? " (WARP)" : string.Empty)}");
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "Device      : {0}, highest shader {1}, wave ops {2} (lanes {3}..{4}), work graphs {5} ({6})",
                features.FeatureLevel, features.HighestShaderModel, features.SupportsWaveOps,
                features.WaveLaneCountMin, features.WaveLaneCountMax,
                features.SupportsWorkGraphs, features.WorkGraphsTier));
            Console.WriteLine($"Debug layer : {(debugLayer ? "enabled" : "disabled (pass --debug-layer to enable)")}");
            Console.WriteLine();
            Console.WriteLine($"{"probe",-24} {"result",-6} {"ms",7}  detail");
        }

        private static FeatureProbeResult ExecuteProbe(string name, Func<ProbeOutcome> body)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            ProbeOutcome outcome;
            try
            {
                outcome = body();
            }
            catch (Exception ex)
            {
                outcome = ProbeOutcome.Fail(Summarize($"{ex.GetType().Name}: {ex.Message}", 500));
            }

            stopwatch.Stop();
            return new FeatureProbeResult
            {
                Name = name,
                Status = outcome.Status,
                Detail = outcome.Detail,
                ElapsedMs = stopwatch.Elapsed.TotalMilliseconds,
            };
        }

        private static void PrintResult(FeatureProbeResult result)
        {
            string status = result.Status switch
            {
                FeatureProbeStatus.Passed => "PASS",
                FeatureProbeStatus.Failed => "FAIL",
                _ => "SKIP",
            };

            string[] lines = result.Detail.Split('\n');
            Console.WriteLine($"{result.Name,-24} {status,-6} {result.ElapsedMs,7:F0}  {lines[0].TrimEnd()}");
            for (int i = 1; i < lines.Length; i++)
                Console.WriteLine($"{"",-24} {"",-6} {"",7}  {lines[i].TrimEnd()}");
        }

        #endregion output

        #region helpers

        private static ProbeOutcome WorkGraphSkip(DivisionDeviceFeatures features)
            => ProbeOutcome.Skip(
                $"device reports {features.HighestShaderModel} / work graphs {features.WorkGraphsTier}; " +
                "work graphs need shader model 6.8 and Work Graphs Tier 1.0");

        private static string? DescribeUIntMismatches(
            uint[] expected,
            uint[] actual,
            string[]? fieldNames = null,
            int fieldsPerRecord = 1,
            int maxReport = 4)
        {
            if (expected.Length != actual.Length)
                return $"length mismatch: expected {expected.Length} values, got {actual.Length}";

            int mismatches = 0;
            var samples = new List<string>();
            for (int i = 0; i < expected.Length; i++)
            {
                if (expected[i] == actual[i])
                    continue;

                mismatches++;
                if (samples.Count >= maxReport)
                    continue;

                if (fieldNames is not null && fieldsPerRecord > 0)
                {
                    int record = i / fieldsPerRecord;
                    int field = i % fieldsPerRecord;
                    string fieldName = field < fieldNames.Length ? fieldNames[field] : $"field {field}";
                    samples.Add($"thread {record} {fieldName}: expected {expected[i]}, got {actual[i]}");
                }
                else
                {
                    samples.Add($"index {i}: expected {expected[i]}, got {actual[i]}");
                }
            }

            if (mismatches == 0)
                return null;

            return $"{mismatches} mismatch(es): {string.Join("; ", samples)}{(mismatches > samples.Count ? "; ..." : string.Empty)}";
        }

        private static string? DescribeFloatMismatches(float[] expected, float[] actual, int maxReport = 4)
        {
            if (expected.Length != actual.Length)
                return $"length mismatch: expected {expected.Length} values, got {actual.Length}";

            int mismatches = 0;
            var samples = new List<string>();
            for (int i = 0; i < expected.Length; i++)
            {
                if (actual[i].Equals(expected[i]))
                    continue;

                mismatches++;
                if (samples.Count < maxReport)
                    samples.Add($"index {i}: expected {expected[i]}, got {actual[i]}");
            }

            if (mismatches == 0)
                return null;

            return $"{mismatches} mismatch(es): {string.Join("; ", samples)}{(mismatches > samples.Count ? "; ..." : string.Empty)}";
        }

        private static string Summarize(string message, int maxChars)
        {
            string[] lines = message
                .Replace("\r\n", "\n")
                .Replace('\r', '\n')
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string single = string.Join(" | ", lines);
            if (single.Length > maxChars)
                single = single[..(maxChars - 3)] + "...";
            return single;
        }

        private static bool HasFlag(string[] args, string flag)
        {
            foreach (string arg in args)
            {
                if (string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static string? GetOption(string[] args, string option)
        {
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if (string.Equals(args[i], option, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            }
            return null;
        }

        private readonly record struct ProbeOutcome(FeatureProbeStatus Status, string Detail)
        {
            public static ProbeOutcome Pass(string detail) => new(FeatureProbeStatus.Passed, detail);

            public static ProbeOutcome Fail(string detail) => new(FeatureProbeStatus.Failed, detail);

            public static ProbeOutcome Skip(string detail) => new(FeatureProbeStatus.Skipped, detail);
        }

        #endregion helpers
    }
}
