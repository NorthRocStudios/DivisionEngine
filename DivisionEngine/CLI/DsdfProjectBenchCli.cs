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
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using DivisionEngine.Components;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Dsdf;
using DivisionEngine.MathUtilities;
using Math = System.Math;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Assets;
using DivisionEngine.Projects.Scripting;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Rendering;
using DivisionEngine.Settings;
using DivisionEngine.Systems;
using SkiaSharp;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Experimental headless benchmark for a saved project world (used for the DSDF
    /// Torii Gate investigation). Loads the project through the normal ProjectManager
    /// path, optionally toggles the DSDF instances, then runs bench / GPU timings /
    /// candidate-counter modes against that world.
    /// </summary>
    /// <remarks>
    /// This command only mutates the in-memory world; it never saves the project.
    /// Use --dsdf as-is to keep the saved Enabled state, enable / disable to toggle
    /// every DSDFInstance entity.
    /// </remarks>
    internal static class DsdfProjectBenchCli
    {
        private static readonly string[] PhaseNames =
            ["primary", "shadow", "ao", "area", "reflection", "refraction", "edge", "other"];
        private static readonly int[] PhaseModes = [24, 25, 26, 27, 28, 29, 30, 31];
        private const int RaysMode = 32;

        public static bool Run(string[] args)
        {
            string projectDir = GetString(args, "--project",
                @"D:\Division Projects\TestTexturesProject");
            int width = GetInt(args, "--width", 1280);
            int height = GetInt(args, "--height", 720);
            int frames = GetInt(args, "--frames", 30);
            int warmup = GetInt(args, "--warmup", 10);
            string dsdfMode = GetString(args, "--dsdf", "enable").ToLowerInvariant();
            string subBoundsArg = GetOptionalString(args, "--dsdf-subbounds")?.ToLowerInvariant() ?? "";
            if (subBoundsArg.Length > 0)
            {
                if (subBoundsArg is not ("on" or "off"))
                    throw new ArgumentException("--dsdf-subbounds must be on or off.");
                DsdfScenePrograms.SetSubBoundsEnabled(subBoundsArg == "on");
            }
            HashSet<string> wantModes = new(
                GetString(args, "--mode", "bench").ToLowerInvariant()
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            string counterModeArg = GetString(args, "--modes", "all").ToLowerInvariant();
            string? outPath = GetOptionalString(args, "--out");
            string? shotPath = GetOptionalString(args, "--shot");
            int debugMode = GetInt(args, "--debug-mode", 0);
            bool noShadows = HasFlag(args, "--no-shadows");
            bool deterministicShot = HasFlag(args, "--deterministic");
            bool noAo = HasFlag(args, "--no-ao");
            bool noReflections = HasFlag(args, "--no-reflections");
            bool noRefractions = HasFlag(args, "--no-refractions");
            bool showBounds = HasFlag(args, "--show-bounds");
            string selfAoArg = GetString(args, "--self-ao", "").ToLowerInvariant();
            string dsdfIdsArg = GetString(args, "--dsdf-ids", "");
            HashSet<uint>? allowedDsdfIds = null;
            if (!string.IsNullOrWhiteSpace(dsdfIdsArg))
            {
                allowedDsdfIds = [];
                foreach (string s in dsdfIdsArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    if (uint.TryParse(s, out uint v)) allowedDsdfIds.Add(v);
            }

            if (width <= 0 || height <= 0 || frames <= 0 || warmup < 0)
                throw new ArgumentException("--width, --height, --frames must be positive; --warmup >= 0.");
            if (dsdfMode is not ("enable" or "disable" or "as-is"))
                throw new ArgumentException("--dsdf must be enable, disable or as-is.");

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "divisioncli dsdfbench: {0}x{1}, {2} frames (+{3} warmup), project={4}, dsdf={5}, mode={6}",
                width, height, frames, warmup, projectDir, dsdfMode, string.Join(",", wantModes)));
            DivisionCLI.WarnIfShaderCacheCold();

            ScriptCompilationPipeline.SetCompiler(new RoslynScriptCompiler());
            if (WorldManager.CurrentWorld == null) WorldManager.EnsureDefaultWorld();
            if (!ProjectManager.LoadProject(projectDir))
            {
                Console.Error.WriteLine($"dsdfbench: could not load project '{projectDir}'.");
                DivisionCLI.SetExitCode(1);
                return true;
            }

            if (!WaitForScriptsToLoad())
            {
                Console.Error.WriteLine("dsdfbench: timed out waiting for project scripts to load.");
                DivisionCLI.SetExitCode(1);
                return true;
            }

            AssetDatabase.StopFileWatcher();

            World? world = WorldManager.CurrentWorld;
            if (world == null)
            {
                Console.Error.WriteLine("dsdfbench: project loaded no world.");
                DivisionCLI.SetExitCode(1);
                return true;
            }

            List<uint> dsdfIds = [];
            foreach ((uint id, DSDFInstance _) in world.QueryData<DSDFInstance>()) dsdfIds.Add(id);
            dsdfIds.Sort();

            if (dsdfMode != "as-is")
            {
                bool on = dsdfMode == "enable";
                foreach (uint id in dsdfIds)
                {
                    if (allowedDsdfIds != null && !allowedDsdfIds.Contains(id)) continue;
                    Enabled? enabled = world.GetComponent<Enabled>(id);
                    if (enabled != null) enabled.isEnabled = on;
                    else world.AddComponent(id, new Enabled(on));
                }
            }

            // The GUI viewer runs an EditorCamera; this CLI has none. Use the saved
            // scene camera transform/settings by making an inactive scene camera the
            // active camera (in memory only) so the benchmark sees the saved view.
            bool anyCameraActive = false;
            foreach ((uint _, Camera cam) in world.QueryData<Camera>())
                if (cam.isActive) anyCameraActive = true;
            if (!anyCameraActive)
            {
                foreach ((uint _, Camera cam) in world.QueryData<Camera>())
                    cam.isActive = true;
            }

            // Optional headless camera override for focused benchmarks (e.g. the Clockwork
            // Warden close-up): --cam-pos x,y,z and --cam-target x,y,z in world space.
            // Replaces the saved camera transform in memory only, exactly like the GUI's
            // EditorCamera would look around.
            string camPosArg = GetString(args, "--cam-pos", "");
            string camTargetArg = GetString(args, "--cam-target", "");
            if (!string.IsNullOrWhiteSpace(camPosArg) && !string.IsNullOrWhiteSpace(camTargetArg) &&
                TryParseFloat3(camPosArg, out float3 camPos) && TryParseFloat3(camTargetArg, out float3 camTarget))
            {
                float3 camDir = camTarget - camPos;
                if (camDir.x * camDir.x + camDir.y * camDir.y + camDir.z * camDir.z > 1e-12f)
                {
                    camDir = camDir.Normalize();
                    float camPitch = MathF.Asin(Math.Clamp(camDir.y, -1f, 1f));
                    float camYaw = MathF.Atan2(-camDir.x, -camDir.z);
                    foreach ((uint camId, Camera _) in world.QueryData<Camera>())
                    {
                        Transform? camTransform = world.GetComponent<Transform>(camId);
                        if (camTransform == null) continue;
                        camTransform.position = camPos;
                        camTransform.rotation = new float3(camPitch, camYaw, 0f).EulerToQuaternion().Normalize();
                        break;
                    }
                }
            }

            if (noShadows)
            {
                foreach ((uint _, Shadows shadows) in world.QueryData<Shadows>())
                {
                    shadows.shadowCaster = false;
                    shadows.shadowReceiver = false;
                }
            }
            if (noAo)
            {
                foreach ((uint _, SDFMaterial material) in world.QueryData<SDFMaterial>())
                    material.ambientOcclusion = 0f;
            }
            if (noReflections)
            {
                foreach ((uint _, Reflections reflections) in world.QueryData<Reflections>())
                    reflections.hasReflections = false;
            }
            if (noRefractions)
            {
                foreach ((uint _, Refractions refractions) in world.QueryData<Refractions>())
                    refractions.hasRefractions = false;
            }
            if (selfAoArg == "off") RenderPipeline.SelfAoModeOverride = SelfAoMode.Off;
            else if (selfAoArg == "sdf") RenderPipeline.SelfAoModeOverride = SelfAoMode.SdfSamples;
            else if (selfAoArg == "raymarch") RenderPipeline.SelfAoModeOverride = SelfAoMode.Raymarch;

            RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld())
                throw new InvalidOperationException("dsdfbench: BindCurrentWorld failed.");
            pipeline.ReadIdsOnOffscreen = false;

            var root = new Dictionary<string, object?>
            {
                ["tool"] = "dsdfbench",
                ["project"] = Path.GetFullPath(projectDir),
                ["world"] = world.Name,
                ["worldEntities"] = world.GetEntityIds().Length,
                ["width"] = width,
                ["height"] = height,
                ["frames"] = frames,
                ["warmup"] = warmup,
                ["dsdfMode"] = dsdfMode,
                ["dsdfSubBoundsEnabled"] = DsdfScenePrograms.SubBoundsEnabled,
                ["dsdfInstanceEntities"] = dsdfIds,
                ["dsdfInstancesEnabled"] = dsdfIds.Select(id =>
                    world.GetComponent<Enabled>(id)?.isEnabled ?? true).ToList(),
                ["gpu"] = pipeline.Context?.Features.AdapterName ?? "",
            };

            try
            {
                if (wantModes.Contains("bench") || wantModes.Contains("gputimings") ||
                    wantModes.Contains("counters"))
                {
                    RenderPipeline.BenchmarkResult bench;
                    if (wantModes.Contains("gputimings"))
                    {
                        using GpuTimingCapture capture = new(warmup + frames + 8);
                        pipeline.GpuTiming = capture;
                        try { bench = pipeline.Benchmark(width, height, frames, warmup); }
                        finally { pipeline.GpuTiming = null; }
                        capture.CompleteReadback();
                        root["gpuTimings"] = BuildGpuTimings(capture, frames);
                        root["bench"] = BenchJson(bench);
                    }
                    else
                    {
                        bench = pipeline.Benchmark(width, height, frames, warmup);
                        root["bench"] = BenchJson(bench);
                    }

                    // Frame state after the measured frames (for object / DSDF program stats).
                    root["sdfObjectCount"] = SDFRenderSystem.PreparedSDFObjectsDTO.Length;
                    Dictionary<string, int> typeCounts = new();
                    foreach (SDFObjectDTO o in SDFRenderSystem.PreparedSDFObjectsDTO)
                    {
                        string key = o.type.ToString(CultureInfo.InvariantCulture);
                        typeCounts[key] = typeCounts.GetValueOrDefault(key) + 1;
                    }
                    root["objectTypeCounts"] = typeCounts;

                    List<Dictionary<string, object?>> dsdfStats = [];
                    foreach (SDFObjectDTO o in SDFRenderSystem.PreparedSDFObjectsDTO)
                    {
                        if (o.type != 16) continue;
                        dsdfStats.Add(new Dictionary<string, object?>
                        {
                            ["entityID"] = o.entityID,
                            ["instructionOffset"] = o.dsdfInstructionOffset,
                            ["instructionCount"] = o.dsdfInstructionCount,
                            ["chainOffset"] = o.dsdfChainOffset,
                            ["materialOffset"] = o.dsdfMaterialOffset,
                            ["materialCount"] = o.dsdfMaterialCount,
                            ["boundsCenter"] = new[] { o.bounds.x, o.bounds.y, o.bounds.z },
                            ["boundsRadius"] = o.bounds.w,
                            ["certificationFlags"] = o.parameters.x,
                            ["leafWord"] = o.dsdfLeafWord,
                            ["leafBoundCount"] = o.dsdfLeafBoundCount,
                            ["leafBoundOffset"] = o.dsdfLeafBoundOffset,
                            ["unionInstructionCount"] = o.dsdfUnionCount,
                            ["distanceInstructionCount"] = o.dsdfDistanceCount,
                            ["distanceInstructionOffset"] = o.dsdfDistanceOffset,
                            ["spineStageCount"] = o.dsdfSpineStageCount,
                            ["spineOffset"] = o.dsdfSpineOffset,
                            ["subBoundCount"] = o.dsdfSubBoundCount,
                            ["subBoundOffset"] = o.dsdfSubBoundOffset,
                        });
                    }
                    root["dsdfObjects"] = dsdfStats;

                    // Local-space sub-bound cells (uncertified programs only; empty when the
                    // A/B gate is off). Handy for accepting the graph-derived envelope.
                    root["dsdfSubBounds"] = DsdfScenePrograms.Snapshot().SubBounds.Select(b =>
                        new Dictionary<string, object?>
                        {
                            ["cell"] = b.LeafIndex,
                            ["min"] = new[] { b.Min.x, b.Min.y, b.Min.z },
                            ["max"] = new[] { b.Max.x, b.Max.y, b.Max.z },
                        }).ToList();

                    // Flattened program stats from the first DSDF instance's asset.
                    if (dsdfIds.Count > 0)
                    {
                        DSDFInstance? first = world.GetComponent<DSDFInstance>(dsdfIds[0]);
                        string assetId = first?.asset.ID ?? "";
                        if (DsdfScenePrograms.TryGet(assetId, out DsdfSceneProgram? program) &&
                            program != null)
                        {
                            Dictionary<string, int> opHist = new();
                            List<Dictionary<string, object?>> nodeList = [];
                            foreach (DsdfPreviewNode node in program.Program.Nodes)
                            {
                                nodeList.Add(new Dictionary<string, object?>
                                {
                                    ["op"] = "0x" + node.Op.ToString("X4", CultureInfo.InvariantCulture),
                                    ["parameters"] = new[] { node.Parameters.x, node.Parameters.y, node.Parameters.z, node.Parameters.w },
                                    ["chainStart"] = node.ChainStart,
                                    ["chainCount"] = node.ChainCount,
                                    ["material"] = node.Material,
                                });
                                string op = "0x" + node.Op.ToString("X4", CultureInfo.InvariantCulture);
                                opHist[op] = opHist.GetValueOrDefault(op) + 1;
                            }
                            Dictionary<string, int> chainHist = new();
                            foreach (DsdfPreviewChainOp op in program.Program.ChainOps)
                            {
                                string key = "0x" + op.Op.ToString("X4", CultureInfo.InvariantCulture);
                                chainHist[key] = chainHist.GetValueOrDefault(key) + 1;
                            }
                            root["dsdfProgram"] = new Dictionary<string, object?>
                            {
                                ["assetId"] = assetId,
                                ["instructionCount"] = program.InstructionCount,
                                ["distanceInstructionCount"] = program.DistanceInstructionCount,
                                ["spineStageCount"] = program.SpineStageCount,
                                ["expandedNodeCount"] = program.Program.ExpandedNodeCount,
                                ["chainOpCount"] = program.Program.ChainOps.Length,
                                ["materialCount"] = program.MaterialCount,
                                ["maxStackDepth"] = program.Program.MaxStackDepth,
                                ["opHistogram"] = opHist,
                                ["chainOpHistogram"] = chainHist,
                                ["nodes"] = nodeList,
                                ["declaredBoundsMin"] = program.Bounds == null
                                    ? null : new[] { program.Bounds.Min.x, program.Bounds.Min.y, program.Bounds.Min.z },
                                ["declaredBoundsMax"] = program.Bounds == null
                                    ? null : new[] { program.Bounds.Max.x, program.Bounds.Max.y, program.Bounds.Max.z },
                            };
                        }
                    }

                    if (wantModes.Contains("counters"))
                        root["counters"] = RunCounters(pipeline, world, width, height, counterModeArg);
                }
            }
            finally
            {
                pipeline.CurrentDebugMode = RenderPipeline.DebugMode.None;
                RenderPipeline.DeterministicCapture = false;
                RenderPipeline.FrameCountOverride = null;
            }

            if (!string.IsNullOrWhiteSpace(shotPath))
            {
                pipeline.CurrentDebugMode = (RenderPipeline.DebugMode)debugMode;
                // Debug views must be captured without the checkerboard path: only one
                // column parity per row would hold debug values. (Beauty shots keep the
                // production checkerboard path so they stay comparable with earlier goldens.)
                bool wasDeterministic = RenderPipeline.DeterministicCapture;
                bool wasShowBounds = RenderPipeline.ShowBoundingBoxes;
                if (debugMode != 0 || deterministicShot) RenderPipeline.DeterministicCapture = true;
                if (showBounds) RenderPipeline.ShowBoundingBoxes = true;
                try { WriteShot(pipeline, width, height, shotPath!); }
                finally
                {
                    RenderPipeline.DeterministicCapture = wasDeterministic;
                    RenderPipeline.ShowBoundingBoxes = wasShowBounds;
                    pipeline.CurrentDebugMode = RenderPipeline.DebugMode.None;
                }
            }

            string json = JsonSerializer.Serialize(root,
                new JsonSerializerOptions { WriteIndented = false });
            Console.WriteLine("DSDFBENCH_JSON " + json);
            if (!string.IsNullOrWhiteSpace(outPath))
            {
                string full = Path.GetFullPath(outPath);
                string? dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(full, json + System.Environment.NewLine);
                Console.WriteLine("dsdfbench: wrote " + full);
            }

            DivisionCLI.SetExitCode(0);
            return true;
        }

        private static void WriteShot(RenderPipeline pipeline, int width, int height, string shotPath)
        {
            float4[]? pixels = pipeline.RenderFixedFrames(width, height, 1, 1.0 / 60.0);
            if (pixels is null) return;
            using SKBitmap bitmap = new(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
            byte[] bytes = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float4 p = pixels[(height - 1 - y) * width + x];
                    int i = (y * width + x) * 4;
                    bytes[i + 0] = (byte)System.Math.Clamp((int)(p.x * 255f), 0, 255);
                    bytes[i + 1] = (byte)System.Math.Clamp((int)(p.y * 255f), 0, 255);
                    bytes[i + 2] = (byte)System.Math.Clamp((int)(p.z * 255f), 0, 255);
                    // Debug views use alpha as data (e.g. mode 20's combined AO channel).
                    bytes[i + 3] = pipeline.CurrentDebugMode != RenderPipeline.DebugMode.None
                        ? (byte)System.Math.Clamp((int)(p.w * 255f), 0, 255)
                        : (byte)255;
                }
            }
            Marshal.Copy(bytes, 0, bitmap.GetPixels(), bytes.Length);
            string full = Path.GetFullPath(shotPath);
            string? dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData data = image.Encode(SKEncodedImageFormat.Png, 90);
            using FileStream fs = File.OpenWrite(full);
            data.SaveTo(fs);
            Console.WriteLine("dsdfbench: wrote shot " + full);
        }

        private static Dictionary<string, object?> BenchJson(RenderPipeline.BenchmarkResult b) => new()
        {
            ["width"] = b.Width,
            ["height"] = b.Height,
            ["frames"] = b.Frames,
            ["avgMs"] = Round(b.AverageMs),
            ["medianMs"] = Round(b.MedianMs),
            ["p95Ms"] = Round(b.P95Ms),
            ["fps"] = Round(b.Fps),
        };

        private static Dictionary<string, object?> BuildGpuTimings(GpuTimingCapture capture, int frames)
        {
            int usedCount = Math.Min(frames, capture.Frames.Count);
            GpuTimingFrame[] used = capture.Frames.Skip(capture.Frames.Count - usedCount).ToArray();

            Dictionary<string, List<double>> byKernel = new();
            List<double> sums = [];
            foreach (GpuTimingFrame f in used)
            {
                double sum = 0;
                foreach (GpuTimingKernelSample s in f.Kernels)
                {
                    if (!byKernel.TryGetValue(s.Kernel, out List<double>? list))
                    {
                        list = [];
                        byKernel[s.Kernel] = list;
                    }
                    list.Add(s.Milliseconds);
                    sum += s.Milliseconds;
                }
                sums.Add(sum);
            }

            Dictionary<string, object?> kernels = new();
            foreach (KeyValuePair<string, List<double>> kv in byKernel)
            {
                double mean = kv.Value.Average();
                kernels[kv.Key] = new Dictionary<string, object?>
                {
                    ["runs"] = kv.Value.Count,
                    ["meanMs"] = Round(mean),
                    ["medianMs"] = Round(Median(kv.Value)),
                    ["minMs"] = Round(kv.Value.Min()),
                    ["maxMs"] = Round(kv.Value.Max()),
                };
            }

            return new Dictionary<string, object?>
            {
                ["measuredFrames"] = used.Length,
                ["timestampFrequencyHz"] = capture.TimestampFrequency,
                ["kernels"] = kernels,
                ["kernelSumMeanMs"] = sums.Count > 0 ? Round(sums.Average()) : 0,
                ["kernelSumMedianMs"] = sums.Count > 0 ? Round(Median(sums)) : 0,
            };
        }

        private static Dictionary<string, object?> RunCounters(RenderPipeline pipeline, World world,
            int width, int height, string modeArg)
        {
            List<string> selected = [];
            if (modeArg == "all") selected.AddRange(PhaseNames);
            else selected.AddRange(modeArg.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim().ToLowerInvariant()));

            bool wantRays = selected.Contains("rays");
            if (wantRays) selected.Remove("rays");

            RenderPipeline.DeterministicCapture = true;
            RenderPipeline.FrameCountOverride = 0;
            double pixelCount = (double)width * height;
            Dictionary<string, object?> phases = new();

            foreach (string name in selected)
            {
                int idx = Array.IndexOf(PhaseNames, name);
                if (idx < 0) continue;
                pipeline.CurrentDebugMode = (RenderPipeline.DebugMode)PhaseModes[idx];
                float4[]? pixels = pipeline.RenderFixedFrames(width, height, 2, 1.0 / 60.0);
                if (pixels == null) continue;
                double bx = 0, by = 0, bz = 0, bw = 0;
                foreach (float4 p in pixels) { bx += p.x; by += p.y; bz += p.z; bw += p.w; }
                phases[name] = new Dictionary<string, object?>
                {
                    ["boundTestsPerPixel"] = Round(bx / pixelCount),
                    ["boundPassPerPixel"] = Round(by / pixelCount),
                    ["objectSdfEvalsPerPixel"] = Round(bz / pixelCount),
                    ["stepsPerPixel"] = Round(bw / pixelCount),
                    ["boundTests"] = bx,
                    ["objectSdfEvals"] = bz,
                    ["steps"] = bw,
                };
            }

            if (wantRays)
            {
                pipeline.CurrentDebugMode = (RenderPipeline.DebugMode)RaysMode;
                float4[]? pixels = pipeline.RenderFixedFrames(width, height, 2, 1.0 / 60.0);
                if (pixels != null)
                {
                    double r = 0, g = 0, b = 0, a = 0;
                    foreach (float4 p in pixels) { r += p.x; g += p.y; b += p.z; a += p.w; }
                    phases["rays"] = new Dictionary<string, object?>
                    {
                        ["primarySamples"] = r,
                        ["shadowQueries"] = g,
                        ["reflectionBounces"] = b,
                        ["refractionTraces"] = a,
                    };
                }
            }

            pipeline.CurrentDebugMode = RenderPipeline.DebugMode.None;
            RenderPipeline.DeterministicCapture = false;
            RenderPipeline.FrameCountOverride = null;
            return phases;
        }

        private static bool WaitForScriptsToLoad()
        {
            if (ScriptCompilationPipeline.CurrentLoadContext != null) return true;
            using ManualResetEventSlim loaded = new(false);
            void OnScriptsLoaded(ScriptLoadContext context) => loaded.Set();
            ScriptCompilationPipeline.ScriptsLoaded += OnScriptsLoaded;
            try
            {
                return loaded.Wait(TimeSpan.FromMinutes(2));
            }
            finally
            {
                ScriptCompilationPipeline.ScriptsLoaded -= OnScriptsLoaded;
            }
        }

        private static double Median(List<double> values)
        {
            if (values.Count == 0) return 0;
            double[] sorted = [.. values];
            Array.Sort(sorted);
            return sorted[sorted.Length / 2];
        }

        private static double Round(double value) => Math.Round(value, 4);
        private static bool HasFlag(string[] args, string name)
        {
            foreach (string a in args) if (string.Equals(a, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        private static string GetString(string[] args, string name, string fallback)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
        }
        private static bool TryParseFloat3(string text, out float3 value)
        {
            value = default;
            string[] parts = text.Split(',');
            if (parts.Length != 3) return false;
            if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) ||
                !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y) ||
                !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
                return false;
            value = new float3(x, y, z);
            return true;
        }

        private static string? GetOptionalString(string[] args, string name)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        private static int GetInt(string[] args, string name, int fallback)
        {
            int index = Array.IndexOf(args, name);
            if (index >= 0 && index + 1 < args.Length &&
                int.TryParse(args[index + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
                return v;
            return fallback;
        }
    }
}
