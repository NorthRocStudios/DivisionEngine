//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using DivisionEngine.Components;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Primitives;
using DivisionEngine.Rendering;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Debug-only per-kernel GPU timestamp probe for the SDF dispatch sequence (Next 0).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Records D3D12 timestamp queries around the SDF kernels (ExecuteEdge, Execute,
    /// ExecuteSer, ExecuteReflection, ExecuteRefraction and ExecuteDebug, when dispatched)
    /// and reports mean/median GPU milliseconds per kernel over the measured frames.
    /// </para>
    /// <para>
    /// This is not a benchmark replacement: it measures the SDF dispatch group only (the
    /// same group <c>bench</c> runs plus post-processing and readback). The <c>gputimings</c>
    /// command also reports the benchmark-style wall time of the same frames so the GPU
    /// kernel sum can be checked against it.
    /// </para>
    /// </remarks>
    internal static class GpuTimingsCli
    {
        private const int DefaultWidth = 1280;
        private const int DefaultHeight = 720;
        private const int DefaultFrames = 30;
        private const int DefaultWarmup = 10;

        private static readonly string[] KernelNames =
        [
            "ExecuteEdge", "Execute", "ExecuteSer",
            "ExecuteReflection", "ExecuteRefraction", "ExecuteDebug",
        ];

        public static bool Run(string[] args)
        {
            int width = GetInt(args, "--width", DefaultWidth);
            int height = GetInt(args, "--height", DefaultHeight);
            int frames = GetInt(args, "--frames", DefaultFrames);
            int warmup = GetInt(args, "--warmup", DefaultWarmup);
            int extraObjects = GetInt(args, "--extra-objects", 0);
            int debugMode = GetInt(args, "--debug-mode", 0);
            string? outPath = GetString(args, "--out");

            if (width <= 0 || height <= 0 || frames <= 0)
                throw new ArgumentException("--width, --height and --frames must be positive.");
            if (warmup < 0)
                throw new ArgumentException("--warmup must be zero or positive.");
            if (extraObjects < 0)
                throw new ArgumentException("--extra-objects must be zero or positive.");

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "divisioncli gputimings: {0}x{1}, {2} frames (+{3} warmup, extraObjects={4}, debugMode={5})",
                width, height, frames, warmup, extraObjects, debugMode));
            DivisionCLI.WarnIfShaderCacheCold();

            WorldManager.CreateDefaultWorld(makeCurrent: true);
            if (extraObjects > 0) AddBenchmarkObjects(extraObjects);

            RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld())
                throw new InvalidOperationException("Failed to bind the current world.");
            if (debugMode < 0 || debugMode > (int)RenderPipeline.DebugMode.BoundCandidates)
                throw new ArgumentException("--debug-mode is outside the known RenderPipeline.DebugMode range.");
            pipeline.CurrentDebugMode = (RenderPipeline.DebugMode)debugMode;
            // Apply the same bench toggles as RunBench (--no-ctss, --spp, --no-ser ...).
            // gputimings used to ignore them silently; CTSS attribution needs the A/B.
            DivisionCLI.ApplyTestRenderOptions(args);

            using GpuTimingCapture capture = new(warmup + frames + 8);
            pipeline.GpuTiming = capture;
            RenderPipeline.BenchmarkResult bench;
            try
            {
                bench = pipeline.Benchmark(width, height, frames, warmup);
            }
            finally
            {
                pipeline.GpuTiming = null;
            }

            capture.CompleteReadback();

            int capturedFrames = capture.CapturedFrameCount;
            if (capturedFrames == 0 || capture.Frames.Count == 0)
            {
                Console.Error.WriteLine("gputimings: no GPU timestamps were captured.");
                Console.Error.WriteLine("gputimings: fallback is unavailable - D3D12 timestamp queries or " +
                                       "the GpuTiming hook did not run in this build.");
                DivisionCLI.SetExitCode(3);
                return true;
            }

            int usedCount = Math.Min(frames, capture.Frames.Count);
            GpuTimingFrame[] usedFrames = capture.Frames.Skip(capture.Frames.Count - usedCount).ToArray();
            ulong frequency = capture.TimestampFrequency;

            var kernelSamples = new List<double>[KernelNames.Length];
            for (int i = 0; i < kernelSamples.Length; i++) kernelSamples[i] = [];

            var frameTotalMs = new List<double>();
            var frameKernelSumMs = new List<double>();
            var frameSamples = new List<Dictionary<string, object?>>();

            foreach (GpuTimingFrame frame in usedFrames)
            {
                var sampleMap = new Dictionary<string, object?>();
                double sum = 0;
                ulong minBegin = ulong.MaxValue, maxEnd = 0;
                foreach (GpuTimingKernelSample sample in frame.Kernels)
                {
                    kernelSamples[sample.Slot].Add(sample.Milliseconds);
                    sampleMap[sample.Kernel] = Round(sample.Milliseconds);
                    sum += sample.Milliseconds;
                    if (sample.BeginTicks < minBegin) minBegin = sample.BeginTicks;
                    if (sample.EndTicks > maxEnd) maxEnd = sample.EndTicks;
                }

                if (frame.Kernels.Count == 0) continue;
                double span = (double)(maxEnd - minBegin) * 1000.0 / frequency;
                frameTotalMs.Add(span);
                frameKernelSumMs.Add(sum);
                frameSamples.Add(new Dictionary<string, object?>
                {
                    ["frame"] = frame.Frame,
                    ["kernelsMs"] = sampleMap,
                    ["kernelSumMs"] = Round(sum),
                    ["sdfSpanMs"] = Round(span),
                    ["gapMs"] = Round(span - sum),
                });
            }

            if (frameTotalMs.Count == 0)
            {
                Console.Error.WriteLine("gputimings: timestamp queries were recorded but no measured frame had samples.");
                DivisionCLI.SetExitCode(3);
                return true;
            }

            var kernelRows = new List<Dictionary<string, object?>>();
            double kernelMeanSum = 0;
            for (int slot = 0; slot < KernelNames.Length; slot++)
            {
                List<double> values = kernelSamples[slot];
                if (values.Count == 0)
                {
                    kernelRows.Add(new Dictionary<string, object?>
                    {
                        ["kernel"] = KernelNames[slot],
                        ["runs"] = 0,
                        ["meanMs"] = null,
                        ["medianMs"] = null,
                        ["minMs"] = null,
                        ["maxMs"] = null,
                        ["shareOfKernelSumPercent"] = null,
                    });
                    continue;
                }

                double mean = Mean(values);
                kernelMeanSum += mean;
                kernelRows.Add(new Dictionary<string, object?>
                {
                    ["kernel"] = KernelNames[slot],
                    ["runs"] = values.Count,
                    ["meanMs"] = Round(mean),
                    ["medianMs"] = Round(Median(values)),
                    ["minMs"] = Round(values.Min()),
                    ["maxMs"] = Round(values.Max()),
                });
            }

            for (int slot = 0; slot < kernelRows.Count; slot++)
            {
                if (kernelSamples[slot].Count == 0) continue;
                double mean = Mean(kernelSamples[slot]);
                kernelRows[slot]["shareOfKernelSumPercent"] =
                    Round(kernelMeanSum > 0 ? mean * 100.0 / kernelMeanSum : 0);
            }

            var gapMs = frameTotalMs.Zip(frameKernelSumMs, (span, sum) => span - sum).ToList();

            var summary = new Dictionary<string, object?>
            {
                ["schema"] = "divisionengine.gputimings.v1",
                ["command"] = "gputimings",
                ["generatedUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["width"] = width,
                ["height"] = height,
                ["frames"] = usedCount,
                ["requestedFrames"] = frames,
                ["warmup"] = warmup,
                ["extraObjects"] = extraObjects,
                ["debugMode"] = debugMode,
                ["gpu"] = pipeline.Context?.Features.AdapterName ?? string.Empty,
                ["captureMethod"] = "D3D12 timestamp query heap (QueryType.Timestamp), one query before/after each SDF dispatch inside the timed dispatch batch",
                ["timestampFrequencyHz"] = frequency,
                ["capturedFrames"] = capturedFrames,
                ["measuredFrames"] = frameTotalMs.Count,
                ["wall"] = new Dictionary<string, object?>
                {
                    ["avgMs"] = Round(bench.AverageMs),
                    ["medianMs"] = Round(bench.MedianMs),
                    ["p95Ms"] = Round(bench.P95Ms),
                    ["fps"] = Round(bench.Fps),
                },
                ["kernels"] = kernelRows,
                ["perFrameKernelSumMs"] = new Dictionary<string, object?>
                {
                    ["meanMs"] = Round(Mean(frameKernelSumMs)),
                    ["medianMs"] = Round(Median(frameKernelSumMs)),
                    ["minMs"] = Round(frameKernelSumMs.Min()),
                    ["maxMs"] = Round(frameKernelSumMs.Max()),
                },
                ["sdfBatchSpanMs"] = new Dictionary<string, object?>
                {
                    ["meanMs"] = Round(Mean(frameTotalMs)),
                    ["medianMs"] = Round(Median(frameTotalMs)),
                    ["minMs"] = Round(frameTotalMs.Min()),
                    ["maxMs"] = Round(frameTotalMs.Max()),
                },
                ["unaccountedGapMs"] = new Dictionary<string, object?>
                {
                    ["meanMs"] = Round(Mean(gapMs)),
                    ["medianMs"] = Round(Median(gapMs)),
                    ["minMs"] = Round(gapMs.Min()),
                    ["maxMs"] = Round(gapMs.Max()),
                },
                ["kernelMeanSumMs"] = Round(kernelMeanSum),
                ["kernelMeanSumOverWallAvg"] = Round(bench.AverageMs > 0 ? kernelMeanSum / bench.AverageMs : 0),
                ["notes"] = new List<string>
                {
                    "The SDF spans include the resource barriers Dispatch2D records for each kernel.",
                    "The wall figures come from the same frames (default: colour readback on, exactly like bench).",
                    "The timed path batches the SDF kernel dispatches into one command list; the normal path submits each Dispatch2D separately.",
                },
                ["frameSamples"] = frameSamples,
            };

            PrintTable(kernelRows, summary);

            string json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = false });
            Console.WriteLine("GPU_TIMINGS_JSON " + json);

            if (!string.IsNullOrWhiteSpace(outPath))
            {
                string fullPath = Path.GetFullPath(outPath);
                string? directory = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                File.WriteAllText(fullPath, JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
                Console.WriteLine("gputimings: wrote " + fullPath);
            }

            DivisionCLI.SetExitCode(0);
            return true;
        }

        private static void PrintTable(List<Dictionary<string, object?>> kernelRows, Dictionary<string, object?> summary)
        {
            Console.WriteLine("kernel                 mean ms  median ms    min ms    max ms   runs    share");
            foreach (Dictionary<string, object?> row in kernelRows)
            {
                string name = (string)row["kernel"]!;
                if ((int)row["runs"]! == 0)
                {
                    Console.WriteLine($"{name,-22} not dispatched in these frames");
                    continue;
                }

                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{0,-22} {1,8:F3} {2,11:F3} {3,9:F3} {4,9:F3} {5,5} {6,7:F1}%",
                    name, row["meanMs"], row["medianMs"], row["minMs"], row["maxMs"], row["runs"],
                    row["shareOfKernelSumPercent"]));
            }

            var wall = (Dictionary<string, object?>)summary["wall"]!;
            var sum = (Dictionary<string, object?>)summary["perFrameKernelSumMs"]!;
            var span = (Dictionary<string, object?>)summary["sdfBatchSpanMs"]!;
            var gap = (Dictionary<string, object?>)summary["unaccountedGapMs"]!;
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "kernel mean sum: {0:F3} ms | per-frame kernel sum mean: {1:F3} ms (median {2:F3}) | SDF batch span mean: {3:F3} ms | gap mean: {4:F3} ms",
                summary["kernelMeanSumMs"], sum["meanMs"], sum["medianMs"], span["meanMs"], gap["meanMs"]));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "wall benchmark: avg {0:F3} ms, median {1:F3} ms, p95 {2:F3} ms, fps {3:F2} | kernel mean sum / wall avg = {4:P1}",
                wall["avgMs"], wall["medianMs"], wall["p95Ms"], wall["fps"], summary["kernelMeanSumOverWallAvg"]));
        }

        private static void AddBenchmarkObjects(int count)
        {
            // Mirrors DivisionCLI.AddBenchmarkObjects (private): the same deterministic
            // cloud of small SDF spheres, so gputimings measures the same scene as bench.
            World world = WorldManager.CurrentWorld
                ?? throw new InvalidOperationException("No world exists for the benchmark scene.");
            SDFMaterial material = new()
            {
                albedoColor = new float4(0.72f, 0.72f, 0.78f, 1f),
                roughness = 0.55f,
                metallic = 0f,
            };
            for (int i = 0; i < count; i++)
            {
                uint entity = world.CreateEntity($"BenchmarkSphere{i}");
                float x = -27f + ((i * 53) % 97) * (54f / 96f);
                float y = 7f + ((i * 37) % 17) * 0.8f;
                float z = -18f - ((i * 17) % 23) * 1.1f;
                world.AddComponent(entity, new Transform { position = new float3(x, y, z) });
                world.AddComponent(entity, new SDFSphere { radius = 0.42f });
                world.AddComponent(entity, material);
            }
        }

        private static double Round(double value) =>
            double.IsNaN(value) ? value : Math.Round(value, 4);

        private static double Mean(IReadOnlyList<double> values)
        {
            if (values.Count == 0) return 0;
            double sum = 0;
            for (int i = 0; i < values.Count; i++) sum += values[i];
            return sum / values.Count;
        }

        private static double Median(IReadOnlyList<double> values)
        {
            if (values.Count == 0) return 0;
            double[] sorted = values.ToArray();
            Array.Sort(sorted);
            int mid = sorted.Length / 2;
            return (sorted.Length & 1) == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) * 0.5;
        }

        private static string? GetString(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            return null;
        }

        private static int GetInt(string[] args, string name, int fallback)
        {
            string? text = GetString(args, name);
            if (text is null) return fallback;
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                throw new ArgumentException($"{name} expects an integer, got '{text}'.");
            return value;
        }
    }
}
