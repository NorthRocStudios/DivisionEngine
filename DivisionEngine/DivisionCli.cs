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
using System.Runtime.InteropServices;
using EngineEnvironment = DivisionEngine.Components.Environment;
using DivisionEngine.Projects;
using DivisionEngine.Components;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Components.SDFs.Primitives;
using SkiaSharp;
using DivisionEngine.Components.Lights;
using DivisionEngine.MathUtilities;
using DivisionEngine.Rendering;
using DivisionEngine.Settings;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Command line interface for the engine, invoked as
    /// <c>DivisionEngine.Editor.exe --cli &lt;command&gt;</c>. Runs without opening
    /// the editor UI, which makes it usable from scripts and CI.
    /// </summary>
    internal static class DivisionCLI
    {
        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int processId);

        /// <summary>
        /// Process exit code for the last command.
        /// </summary>
        public static int ExitCode { get; private set; }

        /// <summary>
        /// Sets the process exit code for a command implemented in another file.
        /// </summary>
        /// <param name="exitCode">The exit code to report.</param>
        public static void SetExitCode(int exitCode) => ExitCode = exitCode;

        /// <summary>
        /// Runs a CLI command when the arguments start with <c>--cli</c>.
        /// </summary>
        /// <returns>True when the command was handled (the app should not start the UI).</returns>
        public static bool TryRun(string[] args)
        {
            if (args.Length == 0 || !string.Equals(args[0], "--cli", StringComparison.OrdinalIgnoreCase))
                return false;

            AttachConsole(-1); // GUI subsystem app: attach to the launching terminal

            // CLI commands bypass the editor's startup path but still need the
            // application-wide systems (textures, timing, settings).
            AppSystems.EnsureInitialized();

            string command = args.Length > 1 ? args[1].ToLowerInvariant() : "help";

            try
            {
                if (command is "help" or "--help" or "-h")
                {
                    // `--cli help <command>` filters the list, which keeps the full text
                    // discoverable without scrolling through every command.
                    PrintHelp(args.Length > 2 ? args[2] : null);
                    return true;
                }

                if (CliCommandCatalog.TryFind(command, out CliCommandInfo info))
                    return info.Run!(args);

                Console.Error.WriteLine($"Unknown command '{command}'.");
                PrintHelp();
                ExitCode = 1;
                return true;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"divisioncli: {ex}");
                ExitCode = 1;
                return true;
            }
        }

        /// <summary>
        /// Warns when the shader cache has no D3D12 <c>.dxil</c> bytecode. Compiling the
        /// raymarch shader takes minutes with DXC, and it happens inside the first rendered
        /// frame, so a cold run otherwise looks like a hang with no output. Stale D3D11
        /// <c>.dxbc</c> files do not count as a warm cache and are reported separately.
        /// </summary>
        internal static void WarnIfShaderCacheCold()
        {
            if (System.Environment.GetEnvironmentVariable("DIVISION_DISABLE_SHADER_CACHE") is "1" or "true" ||
                DivisionShaderCompiler.CacheDirectory is null)
            {
                Console.WriteLine("note: shader cache disabled (DIVISION_DISABLE_SHADER_CACHE) - every shader " +
                                  "is recompiled and the first frame can take several minutes");
                return;
            }

            // Same check as the renderer's startup warning: the D3D12 backend only counts
            // *.dxil, so an old D3D11 *.dxbc cache must not hide a cold D3D12 cache.
            bool cold = RenderPipeline.IsShaderCacheCold(out bool hasLegacyCache);

            if (cold)
                Console.WriteLine("note: cold shader cache - compiling shaders, the first frame can take " +
                                  "several minutes (this is normal on a fresh checkout or after a shader edit)");

            if (hasLegacyCache)
                Console.WriteLine("note: legacy D3D11 .dxbc shader cache files are present but ignored by the " +
                                  "D3D12 backend; delete them or use Edit > Clear Shader Cache to reclaim the space");
        }

        internal static bool RunBench(string[] args)
        {
            int width = GetInt(args, "--width", 1280);
            int height = GetInt(args, "--height", 720);
            int frames = GetInt(args, "--frames", 120);
            int warmup = GetInt(args, "--warmup", 10);
            float move = GetFloat(args, "--move", 0f);
            int extraObjects = GetInt(args, "--extra-objects", 0);

            if (width <= 0 || height <= 0 || frames <= 0)
                throw new ArgumentException("--width, --height and --frames must be positive.");
            if (extraObjects < 0)
                throw new ArgumentException("--extra-objects must be zero or positive.");

            Console.WriteLine($"divisioncli bench: {width}x{height}, {frames} frames (+{warmup} warmup, move={move:F3}, extraObjects={extraObjects})");
            WarnIfShaderCacheCold();

            WorldManager.CreateDefaultWorld(makeCurrent: true);
            if (extraObjects > 0) AddBenchmarkObjects(extraObjects);

            if (GetString(args, "--sky", "default").Equals("procedural", StringComparison.OrdinalIgnoreCase))
            {
                foreach ((uint _, EngineEnvironment environment) in WorldManager.CurrentWorld!.QueryData<EngineEnvironment>())
                {
                    environment.skyType = EngineEnvironment.SkyType.Procedural;
                    break;
                }
            }

            RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld())
                throw new InvalidOperationException("Failed to bind the current world.");

            ApplyTestRenderOptions(args);
            RenderPipeline.BenchmarkResult result = pipeline.Benchmark(width, height, frames, warmup, move);

            // This single line is the bench JSON contract. tools/run-complexity-gate.ps1
            // parses it, so keep it on one line, invariant-culture, and keep every existing
            // key. sdfObjectCount is read from the prepared frame (not inferred from N) so a
            // scene that silently drops objects fails the gate; gpuName is the real D3D12
            // adapter description.
            int sdfObjectCount = DivisionEngine.Systems.SDFRenderSystem.PreparedSDFObjectsDTO.Length;
            string gpuName = pipeline.Context?.Features.AdapterName ?? string.Empty;
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "{{\"width\":{0},\"height\":{1},\"frames\":{2},\"move\":{3:F3},\"avgMs\":{4:F3},\"medianMs\":{5:F3},\"p95Ms\":{6:F3},\"fps\":{7:F2},\"extraObjects\":{8},\"sdfObjectCount\":{9},\"gpuName\":{10},\"buildUtc\":{11},\"sourceUtc\":{12}}}",
                result.Width, result.Height, result.Frames, move,
                result.AverageMs, result.MedianMs, result.P95Ms, result.Fps,
                extraObjects, sdfObjectCount,
                JsonString(gpuName), JsonString(BuildTimestampUtc()), JsonString(SourceTimestampUtc())));

            ExitCode = 0;
            return true;
        }

        /// <summary>
        /// Formats a string as a JSON string literal for the one-line bench output.
        /// </summary>
        private static string JsonString(string value) => System.Text.Json.JsonSerializer.Serialize(value);

        /// <summary>
        /// UTC timestamp of the newest built assembly: the apphost exe, the editor assembly
        /// and the core assembly. An incremental build that only touches the Core project
        /// updates DivisionEngine.Core.dll and leaves the apphost exe's timestamp alone, so
        /// the exe time alone is not a reliable build timestamp.
        /// </summary>
        private static string BuildTimestampUtc()
        {
            try
            {
                DateTime newest = DateTime.MinValue;
                string?[] paths =
                [
                    System.Environment.ProcessPath,
                    typeof(DivisionCLI).Assembly.Location,
                    typeof(DivisionEngine.Systems.SDFRenderSystem).Assembly.Location,
                ];
                foreach (string? path in paths)
                {
                    if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;
                    DateTime stamp = File.GetLastWriteTimeUtc(path);
                    if (stamp > newest) newest = stamp;
                }
                if (newest != DateTime.MinValue)
                    return newest.ToString("O", CultureInfo.InvariantCulture);
            }
            catch
            {
                // Diagnostics must never break a benchmark.
            }
            return "unknown";
        }

        /// <summary>
        /// UTC time of the newest SDF rendering source file, found relative to the
        /// repository root (the directory holding DivisionEngine.sln). A source time later
        /// than buildUtc means the binary predates a shader/renderer edit; the complexity
        /// gate prints both so a stale build is obvious.
        /// </summary>
        private static string SourceTimestampUtc()
        {
            string[] files =
            [
                "DivisionEngine.Core/Rendering/SDFShader3D.cs",
                "DivisionEngine.Core/Rendering/RenderPipeline.cs",
                "DivisionEngine/DivisionCli.cs",
            ];
            try
            {
                DirectoryInfo? root = new(AppContext.BaseDirectory);
                while (root != null && !File.Exists(Path.Combine(root.FullName, "DivisionEngine.sln")))
                    root = root.Parent;
                if (root == null)
                {
                    root = new DirectoryInfo(Directory.GetCurrentDirectory());
                    while (root != null && !File.Exists(Path.Combine(root.FullName, "DivisionEngine.sln")))
                        root = root.Parent;
                }
                if (root == null) return "unknown";

                DateTime newest = DateTime.MinValue;
                foreach (string file in files)
                {
                    string path = Path.Combine(root.FullName, file);
                    if (!File.Exists(path)) continue;
                    DateTime stamp = File.GetLastWriteTimeUtc(path);
                    if (stamp > newest) newest = stamp;
                }
                return newest == DateTime.MinValue
                    ? "unknown"
                    : newest.ToString("O", CultureInfo.InvariantCulture);
            }
            catch
            {
                return "unknown";
            }
        }

        /// <summary>
        /// Adds a deterministic cloud of small SDF spheres for object-count scaling tests.
        /// The default world only has three SDF objects, which cannot show how per-object
        /// culling or a future acceleration structure behaves as a scene grows. These are
        /// placed in the upper half of the view, so the original terrain and primitives stay
        /// visible while the object loop and shadow rays get progressively more candidates.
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

        internal static bool RunShot(string[] args)
        {
            int width = GetInt(args, "--width", 1280);
            int height = GetInt(args, "--height", 720);
            string outPath = GetString(args, "--out", Path.Combine(System.Environment.CurrentDirectory, "artifacts", "shot.png"));

            // Deterministic capture: --fixed-frame N renders exactly N frames at a
            // fixed time step with the checkerboard (temporal) path disabled, and
            // seeds the RNG used while building the default world. Two runs then
            // produce identical pixels, which is what the golden renders compare to.
            int? fixedFrame = GetOptionalInt(args, "--fixed-frame");
            if (fixedFrame.HasValue && fixedFrame.Value < 1)
                throw new ArgumentException("--fixed-frame must be at least 1.");
            int seed = GetInt(args, "--seed", 12345);
            int debugMode = GetInt(args, "--debug-mode", 0);
            int extraObjects = GetInt(args, "--extra-objects", 0);
            if (extraObjects < 0)
                throw new ArgumentException("--extra-objects must be zero or positive.");
            bool noCheckerboard = HasFlag(args, "--no-checkerboard");
            if (fixedFrame.HasValue || noCheckerboard)
            {
                RenderPipeline.DeterministicCapture = true;
                if (fixedFrame.HasValue) MathUtilities.Random.Seed(seed);
            }

            WorldManager.CreateDefaultWorld(makeCurrent: true);
            World world = WorldManager.CurrentWorld!;

            // Same deterministic sphere cloud as `bench`, so a capture can be compared at
            // N>0 (e.g. before/after a culling or BVH change). Deterministic for --fixed-frame.
            if (extraObjects > 0) AddBenchmarkObjects(extraObjects);

            // Regression hook: remove the terrain so captures of the rest of the
            // default scene can be compared before and after terrain changes.
            if (HasFlag(args, "--no-terrain"))
            {
                List<uint> terrainEntities = [];
                foreach ((uint id, SDFTerrain _) in world.QueryData<SDFTerrain>())
                    terrainEntities.Add(id);
                foreach (uint id in terrainEntities) world.DestroyEntity(id);
            }

            // Terrain grass is opt-in on the material, so captures need an explicit switch.
            if (HasFlag(args, "--grass") || HasFlag(args, "--no-grass"))
            {
                bool grassEnabled = HasFlag(args, "--grass");
                foreach ((uint _, SDFTerrainMaterial material) in world.QueryData<SDFTerrainMaterial>())
                    material.grassEnabled = grassEnabled;
            }

            string sky = GetString(args, "--sky", "gradient");
            if (Enum.TryParse(sky, ignoreCase: true, out EngineEnvironment.SkyType skyType))
            {
                foreach ((uint _, EngineEnvironment environment) in world.QueryData<EngineEnvironment>())
                {
                    environment.skyType = skyType;
                    break;
                }
            }

            string position = GetString(args, "--pos", "");
            if (!string.IsNullOrWhiteSpace(position))
            {
                string[] parts = position.Split(',');
                if (parts.Length == 3 &&
                    float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float px) &&
                    float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float py) &&
                    float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float pz))
                {
                    foreach ((uint id, Transform transform) in world.QueryData<Transform>())
                    {
                        if (!world.HasComponent<Camera>(id)) continue;
                        transform.position = new float3(px, py, pz);
                        break;
                    }
                }
            }

            string look = GetString(args, "--look", "");
            if (!string.IsNullOrWhiteSpace(look))
            {
                string[] parts = look.Split(',');
                if (parts.Length == 3 &&
                    float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float lx) &&
                    float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float ly) &&
                    float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float lz))
                {
                    float3 dir = new float3(lx, ly, lz).Normalize();
                    float pitch = MathF.Asin(System.Math.Clamp(dir.y, -1f, 1f));
                    float yaw = MathF.Atan2(-dir.x, -dir.z);
                    foreach ((uint id, Transform transform) in world.QueryData<Transform>())
                    {
                        if (!world.HasComponent<Camera>(id)) continue;
                        transform.rotation = new float3(pitch, yaw, 0f).EulerToQuaternion().Normalize();
                        break;
                    }
                }
            }

            RenderPipeline pipeline = new();
            pipeline.BindCurrentWorld();
            pipeline.ReadIdsOnOffscreen = false; // golden captures only need the colour
            pipeline.CurrentDebugMode = (RenderPipeline.DebugMode)debugMode;

            // Editor overlay check: the grid is normally enabled by the Environment
            // window; the CLI switch lets a headless capture verify the same pass.
            if (HasFlag(args, "--grid"))
            {
                int gridPlane = GetInt(args, "--grid-plane", 0);
                pipeline.ShowGrid((GridPlane)System.Math.Clamp(gridPlane, 0, 2));
            }

            ApplyTestRenderOptions(args);
            WarnIfShaderCacheCold();
            float4[]? pixels;
            if (fixedFrame.HasValue)
            {
                if (HasFlag(args, "--reload-shaders"))
                {
                    // Test hook for Edit > Reload All Shaders: drop the compiled shaders
                    // halfway through the capture and prove the rebuilt ones render the
                    // same pixels.
                    int first = System.Math.Max(1, fixedFrame.Value / 2);
                    pipeline.RenderFixedFrames(width, height, first, 1.0 / 60.0);
                    pipeline.ReloadShaders();
                    pixels = pipeline.RenderFixedFrames(width, height, System.Math.Max(1, fixedFrame.Value - first), 1.0 / 60.0);
                }
                else
                {
                    pixels = pipeline.RenderFixedFrames(width, height, fixedFrame.Value, 1.0 / 60.0);
                }
            }
            else
            {
                pixels = pipeline.RenderSingleFrame(width, height);
            }
            if (pixels is null)
                throw new InvalidOperationException("Render produced no pixels.");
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
                    bytes[i + 3] = 255;
                }
            }
            Marshal.Copy(bytes, 0, bitmap.GetPixels(), bytes.Length);

            // Test output belongs under artifacts/, which may not exist yet in a fresh
            // checkout; never write renders into the project root.
            Directory.CreateDirectory(
                Path.GetDirectoryName(Path.GetFullPath(outPath))!);

            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData data = image.Encode(SKEncodedImageFormat.Png, 90);
            using FileStream fs = File.OpenWrite(outPath);
            data.SaveTo(fs);

            // Pixel statistics make a black/NaN frame obvious in headless runs.
            float minLum = float.MaxValue, maxLum = float.MinValue;
            double sumLum = 0;
            int nanPixels = 0, nonBlackPixels = 0;
            foreach (float4 pixel in pixels)
            {
                float lum = (pixel.x + pixel.y + pixel.z) / 3f;
                if (float.IsNaN(lum) || float.IsInfinity(lum)) { nanPixels++; continue; }
                minLum = System.Math.Min(minLum, lum);
                maxLum = System.Math.Max(maxLum, lum);
                sumLum += lum;
                if (lum > 0.001f) nonBlackPixels++;
            }
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "stats    : minLum={0:F4} maxLum={1:F4} meanLum={2:F4} nonBlack={3} nan={4} debugMode={5}",
                minLum, maxLum, sumLum / pixels.Length, nonBlackPixels, nanPixels, debugMode));

            if (fixedFrame.HasValue)
            {
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "shot: {0} ({1}x{2}, sky={3}, fixedFrame={4}, seed={5}, deterministic, frameCount={6}, time={7:F6}, sdfObjects={8}, extraObjects={9}, worldHash={10}, objectHash={11})",
                    outPath, width, height, sky, fixedFrame.Value, seed,
                    DivisionEngine.Systems.TimeSystem.FrameCount, RenderPipeline.Time,
                    DivisionEngine.Systems.SDFRenderSystem.PreparedSDFObjectsDTO.Length,
                    extraObjects,
                    HashBytes([DivisionEngine.Systems.SDFRenderSystem.PreparedWorldDTO]),
                    HashBytes(DivisionEngine.Systems.SDFRenderSystem.PreparedSDFObjectsDTO)));
                RenderPipeline.DeterministicCapture = false;
            }
            else Console.WriteLine($"shot: {outPath} ({width}x{height}, sky={sky}, extraObjects={extraObjects})");
            ExitCode = 0;
            return true;
        }

        /// <summary>
        /// Compares two PNG renders per channel and reports the maximum difference.
        /// Exit code is 1 when any pixel differs by more than <c>--tolerance</c> (in
        /// 8-bit LSBs), which is the golden-image gate.
        /// </summary>
        internal static bool RunCompare(string[] args)
        {
            string a = GetString(args, "--a", "");
            string b = GetString(args, "--b", "");
            int tolerance = GetInt(args, "--tolerance", 2);
            string? diffPath = GetOptionalString(args, "--diff");

            if (a.Length == 0 || b.Length == 0)
                throw new ArgumentException("compare requires --a <golden.png> and --b <candidate.png>.");

            using SKBitmap golden = DecodePng(a);
            using SKBitmap candidate = DecodePng(b);
            if (golden.Width != candidate.Width || golden.Height != candidate.Height)
                throw new InvalidOperationException(
                    $"Image sizes differ: {golden.Width}x{golden.Height} vs {candidate.Width}x{candidate.Height}.");

            int width = golden.Width, height = golden.Height;
            byte[] ga = ReadRgba(golden), ca = ReadRgba(candidate);
            int maxDiff = 0, badPixels = 0, over8 = 0, over32 = 0;
            double totalDiff = 0;
            byte[]? diff = diffPath is null ? null : new byte[ga.Length];

            for (int i = 0; i < ga.Length; i += 4)
            {
                int pixelDiff = 0;
                for (int c = 0; c < 3; c++)
                {
                    int d = System.Math.Abs(ga[i + c] - ca[i + c]);
                    if (d > pixelDiff) pixelDiff = d;
                }
                if (pixelDiff > maxDiff) maxDiff = pixelDiff;
                if (pixelDiff > tolerance) badPixels++;
                if (pixelDiff > 8) over8++;
                if (pixelDiff > 32) over32++;
                totalDiff += pixelDiff;
                if (diff is not null)
                {
                    for (int c = 0; c < 3; c++)
                        diff[i + c] = (byte)System.Math.Min(255, System.Math.Abs(ga[i + c] - ca[i + c]) * 16);
                    diff[i + 3] = 255;
                }
            }

            if (diff is not null)
            {
                using SKBitmap diffBitmap = new(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
                Marshal.Copy(diff, 0, diffBitmap.GetPixels(), diff.Length);
                using SKImage diffImage = SKImage.FromBitmap(diffBitmap);
                using SKData diffData = diffImage.Encode(SKEncodedImageFormat.Png, 100);
                using FileStream diffStream = File.Create(diffPath!);
                diffData.SaveTo(diffStream);
            }

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "{{\"golden\":\"{0}\",\"candidate\":\"{1}\",\"width\":{2},\"height\":{3},\"tolerance\":{4},\"maxDiff\":{5},\"badPixels\":{6},\"over8\":{7},\"over32\":{8},\"meanDiff\":{9:F4},\"totalPixels\":{10}}}",
                a.Replace("\\", "/"), b.Replace("\\", "/"), width, height, tolerance, maxDiff, badPixels,
                over8, over32, totalDiff / (width * height), width * height));

            if (badPixels > 0)
            {
                Console.Error.WriteLine($"compare: {badPixels} pixels exceed the {tolerance} LSB tolerance (max diff {maxDiff}).");
                ExitCode = 1;
            }
            else ExitCode = 0;
            return true;
        }

        /// <summary>
        /// FNV-1a 64 over the raw bytes of a value array, used to prove that two
        /// runs fed the GPU identical scene data.
        /// </summary>
        private static string HashBytes<T>(ReadOnlySpan<T> values) where T : unmanaged
        {
            ulong hash = 14695981039346656037UL;
            foreach (byte b in MemoryMarshal.AsBytes(values))
            {
                hash ^= b;
                hash *= 1099511628211UL;
            }
            return hash.ToString("x16", CultureInfo.InvariantCulture);
        }

        private static SKBitmap DecodePng(string path)
        {
            using SKImage image = SKImage.FromEncodedData(path)
                ?? throw new FileNotFoundException($"Could not decode image '{path}'.", path);
            SKBitmap bitmap = new(new SKImageInfo(image.Width, image.Height, SKColorType.Rgba8888, SKAlphaType.Opaque));
            if (!image.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0))
            {
                bitmap.Dispose();
                throw new InvalidOperationException($"Could not read pixels from '{path}'.");
            }
            return bitmap;
        }

        private static byte[] ReadRgba(SKBitmap bitmap)
        {
            byte[] bytes = new byte[bitmap.Width * bitmap.Height * 4];
            Marshal.Copy(bitmap.GetPixels(), bytes, 0, bytes.Length);
            return bytes;
        }

        internal static bool RunSkyProbe()
        {
            WorldManager.CreateDefaultWorld(makeCurrent: true);
            World world = WorldManager.CurrentWorld!;
            Console.WriteLine("skyprobe for default world:");

            foreach ((uint _, EngineEnvironment environment) in world.QueryData<EngineEnvironment>())
            {
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "  environment: skyType={0} skyIntensity={1:F2} sunIntensity={2:F2} sunColor=({3:F2},{4:F2},{5:F2}) discSize={6:F3} falloff={7:F3} planetR={8:F0} atmosH={9:F0} density={10:F2} exposure={11:F2}",
                    environment.skyType, environment.skyIntensity, environment.sunIntensity,
                    environment.sunColor.x, environment.sunColor.y, environment.sunColor.z,
                    environment.sunDiscSize, environment.sunFalloff, environment.planetRadius,
                    environment.atmosphereHeight, environment.atmosphereDensity, environment.atmosphereExposure));
                break;
            }

            foreach ((uint id, Transform transform) in world.QueryData<Transform>())
            {
                if (!world.HasComponent<DirectionalLight>(id)) continue;
                float3 dir = transform.rotation.RotateVector(new float3(0f, 0f, -1f)).Normalize();
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "  sun: entity={0} pos=({1:F2},{2:F2},{3:F2}) mainLightDir=({4:F3},{5:F3},{6:F3})",
                    id, transform.position.x, transform.position.y, transform.position.z,
                    dir.x, dir.y, dir.z));
                break;
            }

            ExitCode = 0;
            return true;
        }

        internal static bool RunInfo()
        {
            Console.WriteLine("Division Engine CLI");
            Console.WriteLine($"Runtime: {System.Environment.Version}");
            Console.WriteLine($"OS: {System.Environment.OSVersion}");
            Console.WriteLine($"Project loaded: {ProjectManager.IsCurrentLoaded}");
            ExitCode = 0;
            return true;
        }

        /// <summary>
        /// Prints the command list generated from <see cref="CliCommandCatalog"/>, so the
        /// help text, dispatch table and console command reference cannot drift apart.
        /// </summary>
        /// <param name="filter">Optional name/alias/summary filter.</param>
        private static void PrintHelp(string? filter = null)
        {
            Console.Write(CliCommandCatalog.BuildHelpText(filter));
            ExitCode = 0;
        }

        /// <summary>
        /// Finds the first camera in the current world, or null when there is none.
        /// </summary>
        private static Camera? FindFirstCamera()
        {
            if (WorldManager.CurrentWorld is null) return null;
            foreach ((uint _, Camera camera) in WorldManager.CurrentWorld.QueryData<Camera>())
                return camera;
            return null;
        }

        /// <summary>
        /// Applies the camera's CTSS switches for headless captures and benchmarks.
        /// </summary>
        private static void ApplyCtssOptions(string[] args)
        {
            if (HasFlag(args, "--sample-center")) RenderPipeline.ForceCenteredSampling = true;

            Camera? camera = FindFirstCamera();
            if (camera is null) return;

            if (HasFlag(args, "--ctss")) camera.enableCtss = true;
            if (HasFlag(args, "--no-ctss")) camera.enableCtss = false;

            float? coverage = GetOptionalFloat(args, "--ctss-coverage");
            if (coverage.HasValue && coverage.Value > 0f)
            {
                camera.enableCtss = true;
                camera.ctssConeCoverage = coverage.Value;
            }

            int? debug = GetOptionalInt(args, "--ctss-debug");
            if (debug.HasValue)
            {
                camera.enableCtss = true;
                camera.debugCTSS = debug.Value switch
                {
                    1 => Camera.AntiAliasingDebugMode.CtssSamples,
                    2 => Camera.AntiAliasingDebugMode.CtssCoverage,
                    _ => Camera.AntiAliasingDebugMode.Disabled,
                };
            }
        }

        /// <summary>
        /// Applies the camera's FXAA switches for headless captures and benchmarks.
        /// </summary>
        private static void ApplyFxaaOptions(string[] args)
        {
            Camera? camera = FindFirstCamera();
            if (camera is null) return;

            if (HasFlag(args, "--fxaa")) camera.enableFxaa = true;
            if (HasFlag(args, "--no-fxaa")) camera.enableFxaa = false;

            int? debug = GetOptionalInt(args, "--fxaa-debug");
            if (debug.HasValue)
            {
                camera.enableFxaa = true;
                camera.debugCTSS = debug.Value switch
                {
                    1 => Camera.AntiAliasingDebugMode.FxaaThreshold,
                    2 => Camera.AntiAliasingDebugMode.FxaaDirection,
                    _ => Camera.AntiAliasingDebugMode.Disabled,
                };
            }
        }

        /// <summary>
        /// Applies the camera's SMAA switches for headless captures and benchmarks.
        /// </summary>
        private static void ApplySmaaOptions(string[] args)
        {
            Camera? camera = FindFirstCamera();
            if (camera is null) return;

            if (HasFlag(args, "--smaa")) camera.enableSmaa = true;
            if (HasFlag(args, "--no-smaa")) camera.enableSmaa = false;

            float? threshold = GetOptionalFloat(args, "--smaa-threshold");
            if (threshold.HasValue)
            {
                camera.enableSmaa = true;
                camera.smaaThreshold = System.Math.Clamp(threshold.Value, 0.001f, 0.5f);
            }

            int? steps = GetOptionalInt(args, "--smaa-steps");
            if (steps.HasValue)
            {
                camera.enableSmaa = true;
                camera.smaaMaxSearchSteps = System.Math.Clamp(steps.Value, 0, 112);
            }

            int? diagonalSteps = GetOptionalInt(args, "--smaa-diag-steps");
            if (diagonalSteps.HasValue)
            {
                camera.enableSmaa = true;
                camera.smaaMaxSearchStepsDiag = System.Math.Clamp(diagonalSteps.Value, 0, 20);
            }

            int? cornerRounding = GetOptionalInt(args, "--smaa-corner");
            if (cornerRounding.HasValue)
            {
                camera.enableSmaa = true;
                camera.smaaCornerRounding = System.Math.Clamp(cornerRounding.Value, 0, 100);
            }

            if (HasFlag(args, "--smaa-no-predication"))
            {
                camera.enableSmaa = true;
                camera.smaaDepthPredication = false;
            }

            float? predicationThreshold = GetOptionalFloat(args, "--smaa-pred-threshold");
            if (predicationThreshold.HasValue)
            {
                camera.enableSmaa = true;
                camera.smaaPredicationThreshold = System.Math.Clamp(predicationThreshold.Value, 0.001f, 1f);
            }

            float? predicationScale = GetOptionalFloat(args, "--smaa-pred-scale");
            if (predicationScale.HasValue)
            {
                camera.enableSmaa = true;
                camera.smaaPredicationScale = System.Math.Clamp(predicationScale.Value, 1f, 5f);
            }

            float? predicationStrength = GetOptionalFloat(args, "--smaa-pred-strength");
            if (predicationStrength.HasValue)
            {
                camera.enableSmaa = true;
                camera.smaaPredicationStrength = System.Math.Clamp(predicationStrength.Value, 0f, 1f);
            }

            int? debug = GetOptionalInt(args, "--smaa-debug");
            if (debug.HasValue)
            {
                camera.enableSmaa = true;
                camera.debugCTSS = debug.Value switch
                {
                    1 => Camera.AntiAliasingDebugMode.SmaaEdges,
                    2 => Camera.AntiAliasingDebugMode.SmaaWeights,
                    _ => Camera.AntiAliasingDebugMode.Disabled,
                };
            }
        }

        /// <summary>
        /// Applies the camera's temporal anti-aliasing switches for headless captures and
        /// benchmarks.
        /// </summary>
        private static void ApplyTaaOptions(string[] args)
        {
            Camera? camera = FindFirstCamera();
            if (camera is null) return;

            if (HasFlag(args, "--taa")) camera.enableTaa = true;
            if (HasFlag(args, "--no-taa")) camera.enableTaa = false;

            float? jitter = GetOptionalFloat(args, "--taa-jitter");
            if (jitter.HasValue)
            {
                camera.enableTaa = true;
                camera.taaJitterScale = System.Math.Clamp(jitter.Value, 0f, 1f);
            }

            float? history = GetOptionalFloat(args, "--taa-history");
            if (history.HasValue)
            {
                camera.enableTaa = true;
                camera.taaHistoryWeight = System.Math.Clamp(history.Value, 0.5f, 0.99f);
            }

            float? clamp = GetOptionalFloat(args, "--taa-clamp");
            if (clamp.HasValue)
            {
                camera.enableTaa = true;
                camera.taaClampScale = System.Math.Clamp(clamp.Value, 0f, 4f);
            }

            float? sharpness = GetOptionalFloat(args, "--taa-sharpen");
            if (sharpness.HasValue)
            {
                camera.enableTaa = true;
                camera.taaSharpness = System.Math.Clamp(sharpness.Value, 0f, 1f);
            }

            float? motion = GetOptionalFloat(args, "--taa-motion");
            if (motion.HasValue)
            {
                camera.enableTaa = true;
                camera.taaMotionAdaptation = System.Math.Clamp(motion.Value, 0f, 1f);
            }

            float? depth = GetOptionalFloat(args, "--taa-depth");
            if (depth.HasValue)
            {
                camera.enableTaa = true;
                camera.taaDepthTolerance = System.Math.Clamp(depth.Value, 0.001f, 0.5f);
            }

            int? debug = GetOptionalInt(args, "--taa-debug");
            if (debug.HasValue)
            {
                camera.enableTaa = true;
                camera.debugCTSS = debug.Value switch
                {
                    1 => Camera.AntiAliasingDebugMode.TaaMotion,
                    2 => Camera.AntiAliasingDebugMode.TaaHistory,
                    _ => Camera.AntiAliasingDebugMode.Disabled,
                };
            }
        }

        internal static void ApplyTestRenderOptions(string[] args)
        {
            // Per-run shader compilation overrides for benchmarking: the editor settings
            // remain the persistent defaults, while these let one CLI run compare DXC
            // optimization levels or shader models without touching the saved settings.
            string? shaderOpt = GetOptionalString(args, "--shader-opt");
            if (shaderOpt is not null)
            {
                if (!RenderPipeline.TryParseOptimizationLevel(shaderOpt, out _))
                    throw new ArgumentException("--shader-opt expects od, o1, o2 or o3.");
                System.Environment.SetEnvironmentVariable("DIVISION_SHADER_OPT_LEVEL", shaderOpt);
            }

            string? shaderModel = GetOptionalString(args, "--shader-model");
            if (shaderModel is not null)
            {
                if (!RenderPipeline.TryParseShaderModel(shaderModel, out DivisionShaderModel model))
                    throw new ArgumentException("--shader-model expects cs_6_0 through cs_6_9.");
                System.Environment.SetEnvironmentVariable(
                    "DIVISION_COMPUTE_SHADER_MODEL", RenderPipeline.FormatShaderModel(model));
            }

            ApplyCtssOptions(args);
            ApplySmaaOptions(args);
            ApplyFxaaOptions(args);
            ApplyTaaOptions(args);

            // Reference renders raise the primary sample count so the stochastic
            // reflection estimate converges; denoise quality metrics compare against them.
            int spp = GetInt(args, "--spp", 0);
            if (spp > 0) RenderPipeline.SampleCountOverride = spp;

            // Test/debug hook: 1 = filtered reflection channel, 2 = filtered refraction,
            // 3 = base shading.
            int denoiseChannel = GetInt(args, "--denoise-channel", 0);
            if (denoiseChannel > 0) RenderPipeline.DenoiseChannelDebug = denoiseChannel;

            // CTSS sub-pixel edge reconstruction can be compared without rebuilding.
            if (HasFlag(args, "--no-ser")) RenderPipeline.CtssSerEnabled = false;

            // Self-AO estimator override for A/B captures. Values: off, sdf, raymarch
            // (or 0/1/2). With no flag the renderer uses EngineSettings.
            RenderPipeline.SelfAoModeOverride = null;
            string? selfAo = GetOptionalString(args, "--self-ao");
            if (selfAo is not null)
            {
                RenderPipeline.SelfAoModeOverride = selfAo.Trim().ToLowerInvariant() switch
                {
                    "0" or "off" or "none" => SelfAoMode.Off,
                    "1" or "sdf" or "samples" => SelfAoMode.SdfSamples,
                    "2" or "ray" or "rays" or "raymarch" or "raymarched" => SelfAoMode.Raymarch,
                    _ => throw new ArgumentException("--self-ao expects off, sdf or raymarch."),
                };
            }

            if (HasFlag(args, "--no-temporal") && WorldManager.CurrentWorld is not null)
            {
                foreach ((uint _, Camera camera) in WorldManager.CurrentWorld.QueryData<Camera>())
                {
                    camera.enableTemporalDenoise = false;
                    break;
                }
            }

            // --no-post disables every post-processing stage (denoisers, FXAA and the
            // colour effects) so a capture shows exactly what the SDF pass wrote.
            if (HasFlag(args, "--no-post") && WorldManager.CurrentWorld is not null)
            {
                foreach ((uint _, Camera camera) in WorldManager.CurrentWorld.QueryData<Camera>())
                {
                    // --no-post removes the post chain (including TAA, FXAA and SMAA) so a
                    // capture shows the raw SDF pass. CTSS runs inside that pass and stays on.
                    camera.enableFxaa = false;
                    camera.enableSmaa = false;
                    camera.enableTaa = false;
                    camera.enableDenoise = false;
                    break;
                }
                foreach ((uint _, PostProcessing postProcess) in WorldManager.CurrentWorld.QueryData<PostProcessing>())
                {
                    postProcess.enableDepthOfField = false;
                    postProcess.enableBlur = false;
                    postProcess.enableBloom = false;
                    postProcess.enableChromaticAberration = false;
                    postProcess.enableVignette = false;
                    postProcess.hueShift = 0f;
                    postProcess.saturation = 1f;
                    postProcess.lightness = 1f;
                    postProcess.contrast = 1f;
                    break;
                }
            }

            // Finer-grained isolation switches for the post chain.
            if (HasFlag(args, "--no-denoise") && WorldManager.CurrentWorld is not null)
            {
                foreach ((uint _, Camera camera) in WorldManager.CurrentWorld.QueryData<Camera>())
                {
                    camera.enableDenoise = false;
                    break;
                }
            }

            // Test-only effect toggles for the A1 dispatch gates (shot/bench/gputimings all
            // go through here): clear every Reflections / Refractions flag so the scene has
            // no reflection or refraction rays to trace.
            if (HasFlag(args, "--no-reflections") && WorldManager.CurrentWorld is not null)
            {
                foreach ((uint _, Reflections reflections) in WorldManager.CurrentWorld.QueryData<Reflections>())
                    reflections.hasReflections = false;
            }
            if (HasFlag(args, "--no-refractions") && WorldManager.CurrentWorld is not null)
            {
                foreach ((uint _, Refractions refractions) in WorldManager.CurrentWorld.QueryData<Refractions>())
                    refractions.hasRefractions = false;
            }

            if (!HasFlag(args, "--effects")) return;
            if (WorldManager.CurrentWorld is null) return;

            foreach ((uint _, PostProcessing postProcess) in WorldManager.CurrentWorld.QueryData<PostProcessing>())
            {
                postProcess.enableBlur = true;
                postProcess.blurRadius = 5f;
                postProcess.enableVignette = true;
                postProcess.vignetteIntensity = 0.6f;
                postProcess.enableChromaticAberration = true;
                postProcess.hueShift = 10f;
                postProcess.saturation = 1.1f;

                // Bloom stays opt-in for frame-to-frame comparisons because it is an
                // intentionally visible, multi-pass effect.
                postProcess.enableBloom = HasFlag(args, "--bloom");
                break;
            }
        }

        /// <summary>
        /// Regression for the A1 dispatch gate's stale-target clear: switch the default world's
        /// reflections/refractions off mid-run (same pipeline, same targets, no history reset)
        /// and confirm the reflection channel is cleared instead of keeping the last frame.
        /// </summary>
        internal static bool RunGateSwitchTest(string[] args)
        {
            int width = GetInt(args, "--width", 640);
            int height = GetInt(args, "--height", 360);
            RenderPipeline.DeterministicCapture = true;
            RenderPipeline.FrameCountOverride = 0;
            MathUtilities.Random.Seed(12345);
            WorldManager.CreateDefaultWorld(makeCurrent: true);
            World world = WorldManager.CurrentWorld!;

            RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld())
                throw new InvalidOperationException("gateswitchtest: BindCurrentWorld failed.");

            // 1. Render with both effects on so the secondary targets hold real radiance.
            pipeline.RenderFixedFrames(width, height, 6, 1.0 / 60.0);
            RenderPipeline.DenoiseChannelDebug = 1;
            float4[]? beforeChannel = pipeline.RenderFixedFrames(width, height, 2, 1.0 / 60.0);
            double beforeMax = MaxLuminance(beforeChannel);

            // 2. Turn the effects off in the same world, same pipeline, no ResetDenoiseHistory.
            foreach ((uint _, Reflections reflections) in world.QueryData<Reflections>())
                reflections.hasReflections = false;
            foreach ((uint _, Refractions refractions) in world.QueryData<Refractions>())
                refractions.hasRefractions = false;

            float4[]? afterChannel = pipeline.RenderFixedFrames(width, height, 4, 1.0 / 60.0);
            double afterMax = MaxLuminance(afterChannel);
            RenderPipeline.DenoiseChannelDebug = 0;

            bool pass = beforeMax > 0.01 && afterMax < 0.001;
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "gateswitchtest: reflection channel max before={0:F4}, after switch={1:F4} -> {2}",
                beforeMax, afterMax, pass ? "PASS" : "FAIL"));

            RenderPipeline.FrameCountOverride = null;
            RenderPipeline.DeterministicCapture = false;
            DivisionCLI.SetExitCode(pass ? 0 : 1);
            return true;
        }

        private static double MaxLuminance(float4[]? pixels)
        {
            if (pixels is null) return 0.0;
            double max = 0.0;
            foreach (float4 p in pixels)
            {
                double lum = (p.x + p.y + p.z) / 3.0;
                if (lum > max) max = lum;
            }
            return max;
        }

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

        private static int? GetOptionalInt(string[] args, string name)
        {
            int index = Array.IndexOf(args, name);
            if (index >= 0 && index + 1 < args.Length &&
                int.TryParse(args[index + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                return value;
            return null;
        }

        private static bool HasFlag(string[] args, string name) => Array.IndexOf(args, name) >= 0;

        private static int GetInt(string[] args, string name, int fallback)
        {
            int index = Array.IndexOf(args, name);
            if (index >= 0 && index + 1 < args.Length &&
                int.TryParse(args[index + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                return value;
            return fallback;
        }

        private static float GetFloat(string[] args, string name, float fallback)
        {
            int index = Array.IndexOf(args, name);
            if (index >= 0 && index + 1 < args.Length &&
                float.TryParse(args[index + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
                return value;
            return fallback;
        }

        private static float? GetOptionalFloat(string[] args, string name)
        {
            int index = Array.IndexOf(args, name);
            if (index >= 0 && index + 1 < args.Length &&
                float.TryParse(args[index + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
                return value;
            return null;
        }
    }
}
