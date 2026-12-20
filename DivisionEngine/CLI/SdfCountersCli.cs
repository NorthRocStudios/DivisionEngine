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
using System.Text.Json.Nodes;
using DivisionEngine.Components;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Primitives;
using DivisionEngine.Rendering;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Next 0 debug-only candidate-count probe. Runs the deterministic benchmark scene
    /// through SDFShader3D's counter debug modes (24..32) and reports per-pixel/per-ray
    /// object-bound tests, bound-pass candidates, ObjectSDF evaluations and march steps.
    /// </summary>
    internal static class SdfCountersCli
    {
        // Counter debug modes (see the SDFShader3D.cs counter block for exact semantics):
        //   24 primary | 25 shadow | 26 inter-object AO | 27 area-light cone
        //   28 reflection | 29 refraction | 30 CTSS cone edge | 31 other ObjectSDF evals
        //   32 rays (R primary samples, G shadow queries, B reflection bounces, A refraction traces)
        private static readonly string[] PhaseNames =
            ["primary", "shadow", "ao", "area", "reflection", "refraction", "edge", "other"];
        private static readonly int[] PhaseModes = [24, 25, 26, 27, 28, 29, 30, 31];
        private const int RaysMode = 32;

        private sealed class PhaseAgg
        {
            public double BoundTests;
            public double BoundPass;
            public double ObjectSdfEvals;
            public double Steps;
            public readonly double[] Max = new double[4];
            public long PixelsWithAnyCounter;
            public long NonFinitePixels;
            public long NegativePixels;
        }

        /// <summary>
        /// CLI entry point. Runs the same default world and extra-sphere cloud as
        /// <c>--cli bench</c>, one or more counter debug modes, and prints a single JSON
        /// summary line (plus an optional --out file).
        /// </summary>
        public static bool Run(string[] args)
        {
            int width = GetInt(args, "--width", 1280);
            int height = GetInt(args, "--height", 720);
            int extraObjects = GetInt(args, "--extra-objects", 0);
            string modeArg = GetString(args, "--mode", "all").Trim().ToLowerInvariant();
            string? outPath = GetOptionalString(args, "--out");
            bool production = HasFlag(args, "--checkerboard") || HasFlag(args, "--production");
            int framesPerMode = GetInt(args, "--frames", production ? 3 : 2);

            if (width <= 0 || height <= 0)
                throw new ArgumentException("--width and --height must be positive.");
            if (extraObjects < 0)
                throw new ArgumentException("--extra-objects must be zero or positive.");
            if (framesPerMode <= 0)
                throw new ArgumentException("--frames must be positive.");

            List<string> selected = SelectPhases(modeArg);
            bool wantRays = selected.Contains("rays");

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "divisioncli counters: {0}x{1}, extraObjects={2}, mode={3}, capture={4}, framesPerMode={5}",
                width, height, extraObjects, modeArg,
                production ? "checkerboard+CTSS (production path)" : "deterministic full-frame + CTSS",
                framesPerMode));
            DivisionCLI.WarnIfShaderCacheCold();

            // Identical benchmark scene to --cli bench: default world + the same deterministic
            // extra sphere cloud (see DivisionCLI.AddBenchmarkObjects, duplicated below).
            WorldManager.CreateDefaultWorld(makeCurrent: true);
            if (extraObjects > 0) AddBenchmarkObjects(extraObjects);
            World world = WorldManager.CurrentWorld ?? throw new InvalidOperationException("No default world.");

            RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld())
                throw new InvalidOperationException("Failed to bind the current world.");
            pipeline.ReadIdsOnOffscreen = false;

            // Deterministic full-frame capture (default): checkerboard off so every pixel is
            // dispatched on every frame; CTSS + its SER flag stay at their production values.
            // A fixed frameCount makes the stochastic reflection sample sequence repeatable.
            // --checkerboard instead runs the production temporal path: half the pixels per
            // frame, so two alternating frames cover the whole image.
            RenderPipeline.DeterministicCapture = !production;
            RenderPipeline.CheckerboardOverride = production ? true : null;
            RenderPipeline.FrameCountOverride = production ? null : 0;
            bool checkerboardRan = RenderPipeline.CheckerboardRenderingEnabled;

            List<int> modesRun = [];
            Dictionary<string, PhaseAgg> aggs = new();
            try
            {
                foreach (string name in selected)
                {
                    int modeNumber = name == "rays" ? RaysMode : PhaseModes[Array.IndexOf(PhaseNames, name)];
                    pipeline.CurrentDebugMode = (RenderPipeline.DebugMode)modeNumber;
                    float4[]? pixels = pipeline.RenderFixedFrames(width, height, framesPerMode, 1.0 / 60.0);
                    if (pixels is null || pixels.Length != width * height)
                        throw new InvalidOperationException($"Counter mode {modeNumber} produced no {width}x{height} pixel buffer.");

                    PhaseAgg agg = new();
                    Aggregate(pixels, agg);
                    aggs[name] = agg;
                    modesRun.Add(modeNumber);

                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "counters: mode {0} ({1}) done: boundTests={2:F0} boundPass={3:F0} evals={4:F0} steps={5:F0}",
                        modeNumber, name, agg.BoundTests, agg.BoundPass, agg.ObjectSdfEvals, agg.Steps));
                }
            }
            finally
            {
                pipeline.CurrentDebugMode = RenderPipeline.DebugMode.None;
                RenderPipeline.DeterministicCapture = false;
                RenderPipeline.CheckerboardOverride = null;
                RenderPipeline.FrameCountOverride = null;
            }

            int objectCount = DivisionEngine.Systems.SDFRenderSystem.PreparedSDFObjectsDTO.Length;
            bool ctssEnabled = false;
            bool serEnabled = RenderPipeline.CtssSerEnabled;
            foreach ((uint _, Camera cam) in world.QueryData<Camera>()) { ctssEnabled = cam.enableCtss; break; }
            int samplesPerPixel = RenderPipeline.SampleCountOverride ?? 2;
            double pixelCount = (double)width * height;

            JsonObject root = new()
            {
                ["tool"] = "counters",
                ["width"] = width,
                ["height"] = height,
                ["extraObjects"] = extraObjects,
                ["sdfObjectCount"] = objectCount,
                ["mode"] = modeArg,
                ["deterministic"] = !production,
                ["checkerboard"] = checkerboardRan,
                ["ctss"] = ctssEnabled,
                ["ctssSerEnabled"] = serEnabled,
                ["samplesPerPixel"] = samplesPerPixel,
                ["framesPerMode"] = framesPerMode,
                ["capture"] = production
                    ? "checkerboard+CTSS production path; last two alternating frames cover both pixel parities"
                    : "DeterministicCapture=true (checkerboard off), full-frame CTSS; frameCount pinned to 0; SER skipped in debug modes",
            };
            if (!production) root["frameCountOverride"] = 0;
            JsonArray modesJson = new();
            foreach (int m in modesRun) modesJson.Add(m);
            root["modesRun"] = modesJson;

            JsonObject phasesJson = new();
            double totalBoundTests = 0, totalBoundPass = 0, totalEvals = 0, totalSteps = 0;
            foreach (string name in PhaseNames)
            {
                if (!aggs.TryGetValue(name, out PhaseAgg? a)) continue;
                phasesJson[name] = PhaseJson(a, pixelCount, width, height);
                totalBoundTests += a.BoundTests;
                totalBoundPass += a.BoundPass;
                totalEvals += a.ObjectSdfEvals;
                totalSteps += a.Steps;
            }
            root["phases"] = phasesJson;

            if (aggs.TryGetValue("rays", out PhaseAgg? rays))
            {
                JsonObject raysJson = new()
                {
                    ["primarySamples"] = rays.BoundTests,
                    ["shadowQueries"] = rays.BoundPass,
                    ["reflectionBounces"] = rays.ObjectSdfEvals,
                    ["refractionTraces"] = rays.Steps,
                    ["primarySamplesPerPixel"] = Round(rays.BoundTests / pixelCount),
                    ["shadowQueriesPerPixel"] = Round(rays.BoundPass / pixelCount),
                    ["reflectionBouncesPerPixel"] = Round(rays.ObjectSdfEvals / pixelCount),
                    ["refractionTracesPerPixel"] = Round(rays.Steps / pixelCount),
                    ["maxPerPixel"] = MaxArray(rays),
                };
                root["rays"] = raysJson;

                JsonObject perRay = new();
                AddPerRay(perRay, "primary", aggs, "primary", rays.BoundTests);
                AddPerRay(perRay, "shadow", aggs, "shadow", rays.BoundPass);
                AddPerRay(perRay, "reflection", aggs, "reflection", rays.ObjectSdfEvals);
                AddPerRay(perRay, "refraction", aggs, "refraction", rays.Steps);
                root["perRay"] = perRay;
            }

            if (aggs.Count > 1)
            {
                root["totals"] = new JsonObject
                {
                    ["boundTests"] = totalBoundTests,
                    ["boundPass"] = totalBoundPass,
                    ["objectSdfEvals"] = totalEvals,
                    ["steps"] = totalSteps,
                    ["boundTestsPerPixel"] = Round(totalBoundTests / pixelCount),
                    ["boundPassPerPixel"] = Round(totalBoundPass / pixelCount),
                    ["objectSdfEvalsPerPixel"] = Round(totalEvals / pixelCount),
                    ["stepsPerPixel"] = Round(totalSteps / pixelCount),
                    ["boundPassRate"] = totalBoundTests > 0 ? Round(totalBoundPass / totalBoundTests) : 0.0,
                };
            }

            JsonObject defs = new()
            {
                ["channels"] = "R=boundTests, G=boundPass, B=objectSdfEvals, A=marchSteps (ray counts mode 32 reuses the channels)",
                ["boundTests"] = "object bounding-volume tests evaluated in the phase's loops",
                ["boundPass"] = "bound tests that did not reject; objects that entered the SDF evaluation (includes non-cullable objects that are never bound-tested)",
                ["objectSdfEvals"] = "ObjectSDF calls in the phase's loops; mode 31 counts evals outside those loops (shading normals, self AO, ...)",
                ["steps"] = "main march-loop iterations (refinement / bisection scans count as bound tests and evals, not steps)",
                ["primary"] = "WorldSDF marches + refinement scans of TracePrimary; 24",
                ["shadow"] = "SoftShadow / SoftShadowColored / HardShadow / CalculateCausticShadow caster marches; 25",
                ["ao"] = "CalculateInterObjectAO scan; 26",
                ["area"] = "area-light minimal tangent cone -> ShadowCasterSDF; 27",
                ["reflection"] = "reflection bounce Raymarch scans; 28",
                ["refraction"] = "WorldSDFTransmission march + glass interior march; 29",
                ["edge"] = "ExecuteEdge CTSS cone classification (WorldSDF calls + silhouette normals); 30",
                ["other"] = "ObjectSDF evals outside the loops above (B channel): shading normals, self AO; 31",
                ["rays"] = "32: R=primary samples (TracePrimary calls), G=shadow queries (CalculateShadow calls), B=reflection bounces (reflection Raymarch calls), A=refraction traces (TraceRefractionRay calls)",
            };
            root["definitions"] = defs;

            string json = root.ToJsonString();
            Console.WriteLine(json);

            if (!string.IsNullOrWhiteSpace(outPath))
            {
                string full = Path.GetFullPath(outPath);
                string? dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(full, json + System.Environment.NewLine);
                Console.WriteLine("counters: wrote " + full);
            }

            DivisionCLI.SetExitCode(0);
            return true;
        }

        /// <summary>
        /// Adds the same deterministic cloud of small SDF spheres as the bench harness
        /// (DivisionCLI.AddBenchmarkObjects): same positions, radius, material and order.
        /// </summary>
        private static void AddBenchmarkObjects(int count)
        {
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

        private static List<string> SelectPhases(string modeArg)
        {
            List<string> selected = [];
            if (modeArg == "all")
            {
                selected.AddRange(PhaseNames);
                selected.Add("rays");
                return selected;
            }

            foreach (string raw in modeArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string n = raw.ToLowerInvariant();
                if (n == "rays") { if (!selected.Contains(n)) selected.Add(n); continue; }
                int index = Array.IndexOf(PhaseNames, n);
                if (index < 0)
                    throw new ArgumentException("--mode expects all, primary, shadow, ao, area, reflection, refraction, edge, other or rays (comma separated).");
                if (!selected.Contains(n)) selected.Add(n);
            }
            if (selected.Count == 0) throw new ArgumentException("--mode selected no phases.");
            return selected;
        }

        private static void Aggregate(float4[] pixels, PhaseAgg agg)
        {
            for (int i = 0; i < pixels.Length; i++)
            {
                float4 p = pixels[i];
                double x = p.x, y = p.y, z = p.z, w = p.w;
                if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z) || !double.IsFinite(w))
                {
                    agg.NonFinitePixels++;
                    continue;
                }
                if (x < 0 || y < 0 || z < 0 || w < 0) agg.NegativePixels++;
                agg.BoundTests += x;
                agg.BoundPass += y;
                agg.ObjectSdfEvals += z;
                agg.Steps += w;
                if (x > agg.Max[0]) agg.Max[0] = x;
                if (y > agg.Max[1]) agg.Max[1] = y;
                if (z > agg.Max[2]) agg.Max[2] = z;
                if (w > agg.Max[3]) agg.Max[3] = w;
                if (x + y + z + w > 0) agg.PixelsWithAnyCounter++;
            }
        }

        private static JsonObject PhaseJson(PhaseAgg a, double pixelCount, int width, int height)
        {
            JsonObject o = new()
            {
                ["boundTests"] = a.BoundTests,
                ["boundPass"] = a.BoundPass,
                ["objectSdfEvals"] = a.ObjectSdfEvals,
                ["steps"] = a.Steps,
                ["boundTestsPerPixel"] = Round(a.BoundTests / pixelCount),
                ["boundPassPerPixel"] = Round(a.BoundPass / pixelCount),
                ["objectSdfEvalsPerPixel"] = Round(a.ObjectSdfEvals / pixelCount),
                ["stepsPerPixel"] = Round(a.Steps / pixelCount),
                ["boundPassRate"] = a.BoundTests > 0 ? Round(a.BoundPass / a.BoundTests) : 0.0,
                ["objectSdfEvalsPerBoundPass"] = a.BoundPass > 0 ? Round(a.ObjectSdfEvals / a.BoundPass) : 0.0,
                ["maxPerPixel"] = MaxArray(a),
                ["pixelsWithAnyCounter"] = a.PixelsWithAnyCounter,
                ["nonFinitePixels"] = a.NonFinitePixels,
                ["negativePixels"] = a.NegativePixels,
                ["pixelsTotal"] = width * height,
            };
            return o;
        }

        private static JsonArray MaxArray(PhaseAgg a)
        {
            JsonArray arr = new();
            arr.Add(Round(a.Max[0]));
            arr.Add(Round(a.Max[1]));
            arr.Add(Round(a.Max[2]));
            arr.Add(Round(a.Max[3]));
            return arr;
        }

        private static void AddPerRay(JsonObject perRay, string key, Dictionary<string, PhaseAgg> aggs,
            string phase, double rays)
        {
            if (!aggs.TryGetValue(phase, out PhaseAgg? a) || rays <= 0) return;
            perRay[key] = new JsonObject
            {
                ["rays"] = rays,
                ["boundTests"] = Round(a.BoundTests / rays),
                ["boundPass"] = Round(a.BoundPass / rays),
                ["objectSdfEvals"] = Round(a.ObjectSdfEvals / rays),
                ["steps"] = Round(a.Steps / rays),
            };
        }

        private static double Round(double value) => Math.Round(value, 4);

        private static string GetString(string[] args, string name, string fallback)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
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
                int.TryParse(args[index + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                return value;
            return fallback;
        }

        private static bool HasFlag(string[] args, string name) => Array.IndexOf(args, name) >= 0;
    }
}
