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
using System.Security.Cryptography;
using System.Text.Json;
using DivisionEngine.Components;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Primitives;
using DivisionEngine.Rendering;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Debug-only per-pass GPU timestamp probe for the whole frame.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Records D3D12 timestamp queries around the SDF kernels and the passes that were
    /// previously invisible in gputimings: every atmosphere LUT rebuild, the sky detail
    /// pass, the sun-shaft chain, the reflection/refraction denoiser and the resolve.
    /// Reports per-pass mean/median/p95 and the total bench wall time from the same frames.
    /// </para>
    /// <para>
    /// This is not a benchmark replacement. Timestamps are debug-only: normal rendering
    /// leaves <see cref="RenderPipeline.GpuTiming"/> null, which takes the untouched
    /// untimed dispatch path. While enabled, measured passes record one query pair per
    /// pass, and multi-dispatch blocks (the spatial denoise loop) use a section pair.
    /// Pass times plus the reported "other" row close against the bench wall time.
    /// </para>
    /// </remarks>
    internal static class GpuTimingsCli
    {
        private const int DefaultWidth = 1280;
        private const int DefaultHeight = 720;
        private const int DefaultFrames = 30;
        private const int DefaultWarmup = 5;

        public static bool Run(string[] args)
        {
            int width = GetInt(args, "--width", DefaultWidth);
            int height = GetInt(args, "--height", DefaultHeight);
            int frames = GetInt(args, "--frames", DefaultFrames);
            int warmup = GetInt(args, "--warmup", DefaultWarmup);
            int extraObjects = GetInt(args, "--extra-objects", 0);
            int debugMode = GetInt(args, "--debug-mode", 0);
            float move = GetFloat(args, "--move", 0f);
            string? outPath = GetString(args, "--out");
            bool terrainInfinite = Array.IndexOf(args, "--terrain-infinite") >= 0;

            if (width <= 0 || height <= 0 || frames <= 0)
                throw new ArgumentException("--width, --height and --frames must be positive.");
            if (warmup < 0)
                throw new ArgumentException("--warmup must be zero or positive.");
            if (extraObjects < 0)
                throw new ArgumentException("--extra-objects must be zero or positive.");
            if (!float.IsFinite(move))
                throw new ArgumentException("--move must be a finite number of world units per frame.");

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "divisioncli gputimings: {0}x{1}, {2} frames (+{3} warmup, move={4:F3}, extraObjects={5}, debugMode={6})",
                width, height, frames, warmup, move, extraObjects, debugMode));
            DivisionCLI.WarnIfShaderCacheCold();

            WorldManager.CreateDefaultWorld(makeCurrent: true);
            if (terrainInfinite)
            {
                foreach ((uint _, SDFTerrain terrain) in WorldManager.CurrentWorld!.QueryData<SDFTerrain>())
                    terrain.infinite = true;
            }
            OceanScenes.Apply(WorldManager.CurrentWorld!, args);
            FluidScenes.Apply(WorldManager.CurrentWorld!, args);
            OceanFluidScenes.Apply(WorldManager.CurrentWorld!, args);
            // Terrain attribution hook: matches shot's --no-terrain removal so the same
            // default scene can be measured with and without the terrain subsystem.
            if (Array.IndexOf(args, "--no-terrain") >= 0)
            {
                List<uint> terrainEntities = [];
                foreach ((uint id, SDFTerrain _) in WorldManager.CurrentWorld!.QueryData<SDFTerrain>())
                    terrainEntities.Add(id);
                foreach (uint id in terrainEntities) WorldManager.CurrentWorld!.DestroyEntity(id);
            }
            if (extraObjects > 0) AddBenchmarkObjects(extraObjects);

            RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld())
                throw new InvalidOperationException("Failed to bind the current world.");
            if (debugMode < 0 || debugMode > (int)RenderPipeline.DebugMode.TerrainTraversal)
                throw new ArgumentException("--debug-mode is outside the known RenderPipeline.DebugMode range.");
            pipeline.CurrentDebugMode = (RenderPipeline.DebugMode)debugMode;
            // Apply the same bench toggles as RunBench (--no-ctss, --spp, --no-ser, --sky-preset,
            // --clouds, --cloud-quality ...). gputimings used to ignore them silently.
            DivisionCLI.ApplyTestRenderOptions(args);

            string preset = GetString(args, "--sky-preset") ?? "default";
            (string clouds, string cloudQuality, int cloudLayerCount, float sunShaftStrength) =
                ReadEffectiveSkyState();

            using GpuTimingCapture capture = new(warmup + frames + 8);
            pipeline.GpuTiming = capture;
            DivisionEngine.Systems.TerrainSystem.ResetStreamDiagnostics();
            RenderPipeline.BenchmarkResult bench;
            try
            {
                bench = pipeline.Benchmark(width, height, frames, warmup, move);
            }
            finally
            {
                pipeline.GpuTiming = null;
            }

            // Report the checkerboard state the measured frames actually
            // rendered with. Sampling CheckerboardRenderingEnabled before the first frame can
            // be wrong when per-frame state changes; LastFrameCheckerboard is captured in
            // RenderFrame once the frame's parity has been resolved.
            bool checkerboard = pipeline.LastFrameCheckerboard;
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "gputimings: checkerboard={0} (effective state of the measured frames; --no-checkerboard / --checkerboard override the editor setting)",
                checkerboard));

            RenderPipeline.ReadbackTimingStats? readbackTiming = bench.ReadbackTiming;
            string readbackMode = readbackTiming?.Mode ?? "sync";
            bool readbackNoCopy = readbackTiming?.NoReadback ?? false;
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "gputimings: readback={0} (noReadback={1}; Readback slot: {2})",
                readbackMode, readbackNoCopy ? "true" : "false",
                readbackMode == "async"
                    ? "GPU copy only; CPU wait/copy-out split in readback.cpu"
                    : "combined copy+wait+map block as baseline"));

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

            // Per-frame sum for each slot (a slot can fire more than once only for the
            // section brackets, which record exactly one sample per frame). Summing first
            // makes "avg_ms" mean the per-frame cost of that pass.
            var slotSeries = new List<double>[GpuTimingCapture.SlotCount];
            var slotSamples = new int[GpuTimingCapture.SlotCount];
            for (int i = 0; i < slotSeries.Length; i++) slotSeries[i] = [];

            var framePassSumMs = new List<double>();
            var frameSpanMs = new List<double>();
            var frameSamples = new List<Dictionary<string, object?>>();

            foreach (GpuTimingFrame frame in usedFrames)
            {
                if (frame.Kernels.Count == 0) continue;

                var perSlot = new Dictionary<int, double>();
                var samplesByName = new Dictionary<string, object?>();
                double passSum = 0;
                ulong minBegin = ulong.MaxValue, maxEnd = 0;
                foreach (GpuTimingKernelSample sample in frame.Kernels)
                {
                    perSlot[sample.Slot] = perSlot.GetValueOrDefault(sample.Slot) + sample.Milliseconds;
                    slotSamples[sample.Slot]++;
                    passSum += sample.Milliseconds;
                    if (sample.BeginTicks < minBegin) minBegin = sample.BeginTicks;
                    if (sample.EndTicks > maxEnd) maxEnd = sample.EndTicks;
                }

                foreach ((int slot, double ms) in perSlot)
                {
                    slotSeries[slot].Add(ms);
                    samplesByName[GpuTimingCapture.SlotNameList[slot]] = Round(ms);
                }

                double span = (double)(maxEnd - minBegin) * 1000.0 / frequency;
                int measuredIndex = frame.Frame - warmup;
                double? frameWallMs = measuredIndex >= 0 && measuredIndex < bench.FrameTimesMs.Length
                    ? Round(bench.FrameTimesMs[measuredIndex])
                    : null;
                framePassSumMs.Add(passSum);
                frameSpanMs.Add(span);
                frameSamples.Add(new Dictionary<string, object?>
                {
                    ["frame"] = frame.Frame,
                    ["wallMs"] = frameWallMs,
                    ["passSumMs"] = Round(passSum),
                    ["spanMs"] = Round(span),
                    ["passesMs"] = samplesByName,
                });
            }

            if (framePassSumMs.Count == 0)
            {
                Console.Error.WriteLine("gputimings: timestamp queries were recorded but no measured frame had samples.");
                DivisionCLI.SetExitCode(3);
                return true;
            }

            double passMeanSum = 0;
            foreach (List<double> series in slotSeries) passMeanSum += Mean(series);

            var numericRows = new List<(int Slot, string Name, int Runs, int Samples, double Mean, double Median,
                double P95, double Min, double Max)>();
            for (int slot = 0; slot < GpuTimingCapture.SlotCount; slot++)
            {
                List<double> series = slotSeries[slot];
                if (series.Count == 0) continue;
                double[] sorted = series.OrderBy(v => v).ToArray();
                numericRows.Add((slot, GpuTimingCapture.SlotNameList[slot], series.Count, slotSamples[slot],
                    Mean(series), Median(sorted), P95(sorted), sorted[0], sorted[^1]));
            }
            numericRows.Sort((a, b) => b.Mean.CompareTo(a.Mean));

            var passRows = new List<Dictionary<string, object?>>();
            foreach (var row in numericRows)
            {
                passRows.Add(new Dictionary<string, object?>
                {
                    ["name"] = row.Name,
                    ["slot"] = row.Slot,
                    ["runs"] = row.Runs,
                    ["samples"] = row.Samples,
                    ["avgMs"] = Round(row.Mean),
                    ["medianMs"] = Round(row.Median),
                    ["p95Ms"] = Round(row.P95),
                    ["minMs"] = Round(row.Min),
                    ["maxMs"] = Round(row.Max),
                    ["shareOfWallPercent"] = Round(bench.AverageMs > 0 ? row.Mean * 100.0 / bench.AverageMs : 0),
                    ["shareOfPassSumPercent"] = Round(passMeanSum > 0 ? row.Mean * 100.0 / passMeanSum : 0),
                });
            }

            // Additive readback detail: existing schema/keys and the Readback pass
            // row are unchanged; this object only adds the copy-vs-wait split.
            bool rbSplit = readbackTiming?.SplitAvailable ?? false;
            int rbFrames = readbackTiming?.Frames ?? 0;
            double? gpuCopySlotAvgMs = null, gpuCopySlotP95Ms = null;
            foreach (Dictionary<string, object?> passRow in passRows)
            {
                if ((string?)passRow["name"] == "Readback")
                {
                    gpuCopySlotAvgMs = (double)passRow["avgMs"]!;
                    gpuCopySlotP95Ms = (double)passRow["p95Ms"]!;
                    break;
                }
            }
            var readbackSummary = new Dictionary<string, object?>
            {
                ["mode"] = readbackMode,
                ["noReadback"] = readbackNoCopy,
                ["gpuCopySlotAvgMs"] = gpuCopySlotAvgMs,
                ["gpuCopySlotP95Ms"] = gpuCopySlotP95Ms,
                ["gpuSlotNote"] = "sync mode: passes[Readback] is the legacy combined copy+wait+map GPU span; " +
                    "async mode: passes[Readback] is the GPU copy only (begin query -> async copy -> end query, no CPU wait inside); " +
                    "noReadback: the slot covers no colour copy.",
                ["cpu"] = new Dictionary<string, object?>
                {
                    ["frames"] = rbFrames,
                    ["splitAvailable"] = rbSplit,
                    ["waitAvgMs"] = rbSplit ? Round(readbackTiming!.WaitAvgMs) : null,
                    ["waitP95Ms"] = rbSplit ? Round(readbackTiming!.WaitP95Ms) : null,
                    ["copyOutAvgMs"] = rbSplit ? Round(readbackTiming!.CopyOutAvgMs) : null,
                    ["copyOutP95Ms"] = rbSplit ? Round(readbackTiming!.CopyOutP95Ms) : null,
                    ["recordAvgMs"] = rbSplit ? Round(readbackTiming!.RecordAvgMs) : null,
                    ["recordP95Ms"] = rbSplit ? Round(readbackTiming!.RecordP95Ms) : null,
                    ["consumeTotalAvgMs"] = rbFrames > 0 ? Round(readbackTiming!.ConsumeTotalAvgMs) : null,
                    ["consumeTotalP95Ms"] = rbFrames > 0 ? Round(readbackTiming!.ConsumeTotalP95Ms) : null,
                },
                ["note"] = "CPU split from TextureReadback.ReadbackTiming over the measured frames: wait = CPU blocked on the frame N-1 " +
                    "copy fence only; copyOut = Map+row-copy+Unmap; record = CPU record+submit of the frame N copy; " +
                    "consumeTotal = wait+copyOut (sync mode: whole GetData Stopwatch). In sync mode GetData bundles producer wait + " +
                    "copy + WaitIdle + map, so wait/copyOut are null and only consumeTotal plus the combined GPU slot are available; " +
                    "the sync path is intentionally unchanged.",
            };

            double otherMs = bench.AverageMs - passMeanSum;
            double spanMean = Mean(frameSpanMs);
            double otherSpanMs = spanMean - passMeanSum;
            TerrainDTO traversalMeta = DivisionEngine.Systems.TerrainSystem.AllTerrainMetadata is { Length: > 0 } traversalMetas
                ? traversalMetas[0]
                : default;

            var summary = new Dictionary<string, object?>
            {
                ["schema"] = "divisionengine.gputimings.v2",
                ["slotCount"] = GpuTimingCapture.SlotCount,
                ["command"] = "gputimings",
                ["generatedUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["width"] = width,
                ["height"] = height,
                ["frames"] = usedCount,
                ["requestedFrames"] = frames,
                ["warmup"] = warmup,
                ["move"] = Round(move),
                ["extraObjects"] = extraObjects,
                ["terrainInfinite"] = terrainInfinite,
                ["terrain"] = new Dictionary<string, object?>
                {
                    ["loadedChunks"] = DivisionEngine.Systems.TerrainSystem.LoadedChunkCount,
                    ["desiredChunks"] = DivisionEngine.Systems.TerrainSystem.DesiredChunkCount,
                    ["pendingChunks"] = DivisionEngine.Systems.TerrainSystem.PendingChunkCount,
                    ["gpuStreamedChunks"] = DivisionEngine.Systems.TerrainSystem.GpuStreamedChunkCount,
                    ["cpuStreamedChunks"] = DivisionEngine.Systems.TerrainSystem.CpuStreamedChunkCount,
                    ["gatherTotalMs"] = Round(DivisionEngine.Systems.TerrainSystem.StreamGatherTotalMs),
                    ["gatherMaxMs"] = Round(DivisionEngine.Systems.TerrainSystem.StreamGatherMaxMs),
                    ["bakeTotalMs"] = Round(DivisionEngine.Systems.TerrainSystem.StreamBakeTotalMs),
                    ["bakeMaxMs"] = Round(DivisionEngine.Systems.TerrainSystem.StreamBakeMaxMs),
                    ["applyTotalMs"] = Round(DivisionEngine.Systems.TerrainSystem.StreamApplyTotalMs),
                    ["applyMaxMs"] = Round(DivisionEngine.Systems.TerrainSystem.StreamApplyMaxMs),
                    ["bakeOperations"] = DivisionEngine.Systems.TerrainSystem.StreamBakeOperations,
                    ["traversalReady"] = traversalMeta.traversalParams.y >= 2f,
                    ["traversalResolution"] = (int)traversalMeta.traversalParams.y,
                    ["traversalCellSize"] = Round(traversalMeta.traversalParams.z),
                    ["traversalOriginLocalX"] = Round(traversalMeta.traversalGridOrigin.x),
                    ["traversalOriginLocalZ"] = Round(traversalMeta.traversalGridOrigin.y),
                    ["traversalWorldSpace"] = traversalMeta.worldSpace,
                    ["traversalRebuildCount"] = DivisionEngine.Systems.TerrainSystem.TraversalRebuildCount,
                    ["traversalRebuildTotalMs"] = Round(DivisionEngine.Systems.TerrainSystem.TraversalRebuildTotalMs),
                    ["traversalRebuildMaxMs"] = Round(DivisionEngine.Systems.TerrainSystem.TraversalRebuildMaxMs),
                },
                ["debugMode"] = debugMode,
                ["checkerboard"] = checkerboard,
                ["preset"] = preset,
                ["clouds"] = clouds,
                ["cloudQuality"] = cloudQuality,
                ["cloudLayerCount"] = cloudLayerCount,
                ["sunShaftStrength"] = Round(sunShaftStrength),
                ["gpu"] = pipeline.Context?.Features.AdapterName ?? string.Empty,
                ["build"] = BuildIdentity(),
                ["captureMethod"] = "D3D12 timestamp query heap (QueryType.Timestamp): one begin/end query pair " +
                    "around every SDF kernel, atmosphere LUT dispatch, sky detail, sun-shaft pass, ocean pass, ocean fluid pass, " +
                    "fire/smoke pass, denoise and resolve; one span pair around the multi-dispatch spatial denoise block, " +
                    "ocean snapshot copies, ocean foam steps, the Ocean Fluid sim/SDF/feedback blocks and optional post chain",
                ["timestampFrequencyHz"] = frequency,
                ["capturedFrames"] = capturedFrames,
                ["measuredFrames"] = framePassSumMs.Count,
                ["wall"] = new Dictionary<string, object?>
                {
                    ["avgMs"] = Round(bench.AverageMs),
                    ["medianMs"] = Round(bench.MedianMs),
                    ["p95Ms"] = Round(bench.P95Ms),
                    ["fps"] = Round(bench.Fps),
                },
                ["passes"] = passRows,
                ["readback"] = readbackSummary,
                ["passMeanSumMs"] = Round(passMeanSum),
                ["passMeanSumOverWallAvg"] = Round(bench.AverageMs > 0 ? passMeanSum / bench.AverageMs : 0),
                ["otherMs"] = Round(otherMs),
                ["otherPercentOfWall"] = Round(bench.AverageMs > 0 ? otherMs * 100.0 / bench.AverageMs : 0),
                ["gpuSpanMs"] = new Dictionary<string, object?>
                {
                    ["meanMs"] = Round(spanMean),
                    ["medianMs"] = Round(Median(frameSpanMs.OrderBy(v => v).ToArray())),
                    ["minMs"] = Round(frameSpanMs.Min()),
                    ["maxMs"] = Round(frameSpanMs.Max()),
                },
                ["untimedGpuSpanMs"] = Round(otherSpanMs),
                ["frameSamples"] = frameSamples,
                ["notes"] = new List<string>
                {
                    "all values are GPU milliseconds from the same D3D12 timestamp heap, except wall (Stopwatch around RenderFrame).",
                    "otherMs = wall.avgMs - sum(pass avgMs): CPU setup, submit gaps inside sections, and the colour readback.",
                    "gpuSpanMs is first begin to last end timestamp of the frame; untimedGpuSpanMs is gaps between measured passes.",
                    "the timed path records one command list per pass (as the normal dispatch path already does) plus the timestamp queries.",
                    "wall is measured with timings on; a separate --cli bench run is the un-instrumented reference.",
                    "readback.mode: async consumes frame N-1's copy then enqueues frame N's copy (one-frame latency); sync is the legacy blocking GetData path (--readback sync / default sync).",
                    "readback.mode=async: passes[Readback] is the GPU copy only; CPU wait/copy-out/record are in readback.cpu. readback.mode=sync: passes[Readback] is the combined copy+wait+map block and only CPU consumeTotal is reported.",
                    "checkerboard is the effective state of the measured frames (last-frame value captured in RenderFrame), not the pre-frame setting.",
                    "Ocean.* rows are append-only onto the fixed 0-44 slot map; reserved slots emit no row until their pass runs. Ocean.Snapshots spans the three pre-water copies; Ocean.SimUpload and Ocean.Foam are reserved (the Airy residual upload and foam advection are retired); Ocean.WetBand is the pre-water wet-band pass; Ocean.Surface is the spectral ocean surface dispatch; SDF.OceanProximity is the nearest-object SDF distance query at water hits; Ocean.Shore is the unified foam/source evaluator. OceanFluid.Sim covers the outer field, init and FLIP/APIC substeps; OceanFluid.Sdf the particle-to-SDF pass; OceanFluid.Feedback the local coupling update; OceanFluid.Render the sphere-traced liquid surface.",
                },
            };

            PrintTable(passRows, summary);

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

        private static (string Clouds, string Quality, int LayerCount, float SunShaftStrength) ReadEffectiveSkyState()
        {
            CloudSettings? clouds = null;
            if (WorldManager.CurrentWorld is { } world)
            {
                foreach ((uint id, CloudSettings candidate) in world.QueryData<CloudSettings>())
                {
                    if (!world.IsEntityEnabled(id)) continue;
                    clouds = candidate;
                    break;
                }
            }

            float sunShaftStrength = 0f;
            if (WorldManager.CurrentWorld is { } w2)
            {
                foreach ((uint id, Components.Environment env) in w2.QueryData<Components.Environment>())
                {
                    if (!w2.IsEntityEnabled(id)) continue;
                    sunShaftStrength = env.sunShaftStrength;
                    break;
                }
            }

            if (clouds is null) return ("off", "unknown", 0, sunShaftStrength);
            return (clouds.cloudsEnabled ? "on" : "off", clouds.cloudQuality.ToString(), clouds.cloudLayerCount,
                sunShaftStrength);
        }

        /// <summary>
        /// Build identity for the measured binaries: the Core and Editor assemblies' SHA-256
        /// and mtimes. The apphost .exe hash never changes, so it is not used.
        /// </summary>
        private static Dictionary<string, object?> BuildIdentity()
        {
            var identity = new Dictionary<string, object?>
            {
                ["coreDllSha256"] = "",
                ["coreDllMtimeUtc"] = "",
                ["editorDllSha256"] = "",
                ["editorDllMtimeUtc"] = "",
                ["buildUtc"] = "",
            };
            try
            {
                string? corePath = typeof(RenderPipeline).Assembly.Location;
                string? editorPath = typeof(DivisionCLI).Assembly.Location;
                if (!string.IsNullOrEmpty(corePath) && File.Exists(corePath))
                {
                    identity["coreDllSha256"] = Sha256(corePath);
                    identity["coreDllMtimeUtc"] = File.GetLastWriteTimeUtc(corePath).ToString("O", CultureInfo.InvariantCulture);
                }
                if (!string.IsNullOrEmpty(editorPath) && File.Exists(editorPath))
                {
                    identity["editorDllSha256"] = Sha256(editorPath);
                    identity["editorDllMtimeUtc"] = File.GetLastWriteTimeUtc(editorPath).ToString("O", CultureInfo.InvariantCulture);
                }
                DateTime newest = DateTime.MinValue;
                foreach (string path in new[] { corePath, editorPath, System.Environment.ProcessPath })
                {
                    if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;
                    DateTime stamp = File.GetLastWriteTimeUtc(path);
                    if (stamp > newest) newest = stamp;
                }
                if (newest != DateTime.MinValue)
                    identity["buildUtc"] = newest.ToString("O", CultureInfo.InvariantCulture);
            }
            catch
            {
                // Diagnostics must never break a benchmark.
            }
            return identity;
        }

        private static string Sha256(string path)
        {
            using FileStream stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }

        private static void PrintTable(List<Dictionary<string, object?>> passRows, Dictionary<string, object?> summary)
        {
            Console.WriteLine("pass                        avg ms  median ms    p95 ms    min ms    max ms   runs   % wall");
            foreach (Dictionary<string, object?> row in passRows)
            {
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{0,-24} {1,8:F3} {2,10:F3} {3,9:F3} {4,9:F3} {5,9:F3} {6,6} {7,7:F1}%",
                    row["name"], row["avgMs"], row["medianMs"], row["p95Ms"], row["minMs"], row["maxMs"],
                    row["runs"], row["shareOfWallPercent"]));
            }

            var wall = (Dictionary<string, object?>)summary["wall"]!;
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "pass mean sum: {0:F3} ms | other (wall - passes): {1:F3} ms ({2:F1}%) | GPU span mean: {3:F3} ms | untimed gap: {4:F3} ms",
                summary["passMeanSumMs"], summary["otherMs"], summary["otherPercentOfWall"],
                ((Dictionary<string, object?>)summary["gpuSpanMs"]!)["meanMs"], summary["untimedGpuSpanMs"]));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "wall benchmark (timings on): avg {0:F3} ms, median {1:F3} ms, p95 {2:F3} ms, fps {3:F2} | pass mean sum / wall avg = {4:P1}",
                wall["avgMs"], wall["medianMs"], wall["p95Ms"], wall["fps"], summary["passMeanSumOverWallAvg"]));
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

        private static double Median(double[] sorted)
        {
            if (sorted.Length == 0) return 0;
            int mid = sorted.Length / 2;
            return (sorted.Length & 1) == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) * 0.5;
        }

        private static double P95(double[] sorted)
        {
            if (sorted.Length == 0) return 0;
            // Same nearest-rank convention as RenderPipeline.Benchmark's P95.
            return sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.95))];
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

        private static float GetFloat(string[] args, string name, float fallback)
        {
            string? text = GetString(args, name);
            if (text is null) return fallback;
            if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
                throw new ArgumentException($"{name} expects a number, got '{text}'.");
            return value;
        }
    }
}
