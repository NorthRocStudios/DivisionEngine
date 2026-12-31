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
using System.Reflection;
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
using DivisionEngine.Rendering.Atmosphere;
using DivisionEngine.Rendering.Ocean;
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
            OceanScenes.Apply(WorldManager.CurrentWorld!, args);
            FluidScenes.Apply(WorldManager.CurrentWorld!, args);
            OceanFluidScenes.Apply(WorldManager.CurrentWorld!, args);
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
            // Effective state of the measured frames (last rendered frame), not the pre-frame setting.
            bool checkerboard = pipeline.LastFrameCheckerboard;
            // additive keys only; all existing keys/order stay intact.
            string readbackMode = result.ReadbackTiming?.Mode ?? RenderPipeline.ReadbackModeName;
            bool readbackNoCopy = result.ReadbackTiming?.NoReadback ?? false;
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "{{\"width\":{0},\"height\":{1},\"frames\":{2},\"move\":{3:F3},\"avgMs\":{4:F3},\"medianMs\":{5:F3},\"p95Ms\":{6:F3},\"fps\":{7:F2},\"extraObjects\":{8},\"sdfObjectCount\":{9},\"gpuName\":{10},\"buildUtc\":{11},\"sourceUtc\":{12},\"checkerboard\":{13},\"readback\":{14},\"readbackNoCopy\":{15}}}",
                result.Width, result.Height, result.Frames, move,
                result.AverageMs, result.MedianMs, result.P95Ms, result.Fps,
                extraObjects, sdfObjectCount,
                JsonString(gpuName), JsonString(BuildTimestampUtc()), JsonString(SourceTimestampUtc()),
                checkerboard ? "true" : "false", JsonString(readbackMode), readbackNoCopy ? "true" : "false"));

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

            // Rotation ghosting test hook: --turn-per-frame yaws the active camera about
            // world +Y before every fixed frame; --shot-frames writes each rendered frame
            // (or every --shot-stride-th frame) to frame_0001.png, frame_0002.png, ...
            // Both need the deterministic --fixed-frame path; absent, nothing changes.
            float? turnPerFrame = GetOptionalFloat(args, "--turn-per-frame");
            if (turnPerFrame.HasValue && !fixedFrame.HasValue)
                throw new ArgumentException("--turn-per-frame requires --fixed-frame.");
            if (turnPerFrame.HasValue && !float.IsFinite(turnPerFrame.Value))
                throw new ArgumentException("--turn-per-frame must be a finite number of degrees.");
            // Translation ghosting test hook: --move-per-frame is either
            // a scalar (metres along the active camera's current Forward) or x,y,z world-space
            // metres. --move-from-frame N (1-based) makes the first N-1 fixed frames static
            // (default 1 = move before every frame, the original vector behaviour).
            string? movePerFrameText = GetOptionalString(args, "--move-per-frame");
            float3 movePerFrame = default;
            float moveForwardPerFrame = 0f;
            if (movePerFrameText is not null)
            {
                if (!fixedFrame.HasValue)
                    throw new ArgumentException("--move-per-frame requires --fixed-frame.");
                if (movePerFrameText.Contains(','))
                {
                    string[] mp = movePerFrameText.Split(',');
                    if (mp.Length != 3 ||
                        !float.TryParse(mp[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float mpx) ||
                        !float.TryParse(mp[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float mpy) ||
                        !float.TryParse(mp[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float mpz))
                        throw new ArgumentException("--move-per-frame expects a number (metres forward) or x,y,z metres.");
                    movePerFrame = new float3(mpx, mpy, mpz);
                }
                else
                {
                    if (!float.TryParse(movePerFrameText, NumberStyles.Float, CultureInfo.InvariantCulture, out float mf) ||
                        !float.IsFinite(mf))
                        throw new ArgumentException("--move-per-frame expects a number (metres forward) or x,y,z metres.");
                    moveForwardPerFrame = mf;
                }
            }
            int? moveFromFrameArg = GetOptionalInt(args, "--move-from-frame");
            int moveFromFrame = moveFromFrameArg ?? 1;
            if (moveFromFrame < 1)
                throw new ArgumentException("--move-from-frame must be at least 1 (it is a 1-based frame number).");
            if (moveFromFrameArg.HasValue && (!fixedFrame.HasValue || movePerFrameText is null))
                throw new ArgumentException("--move-from-frame requires --fixed-frame and --move-per-frame.");
            string? shotFramesDir = HasFlag(args, "--shot-frames")
                ? GetOptionalString(args, "--shot-frames") : null;
            if (shotFramesDir is not null && string.IsNullOrWhiteSpace(shotFramesDir))
                throw new ArgumentException("--shot-frames requires a directory path.");
            if (shotFramesDir is not null && !fixedFrame.HasValue)
                throw new ArgumentException("--shot-frames requires --fixed-frame.");
            if (shotFramesDir is not null) shotFramesDir = Path.GetFullPath(shotFramesDir);
            int shotStride = GetInt(args, "--shot-stride", 1);
            if (shotStride < 1)
                throw new ArgumentException("--shot-stride must be at least 1.");
            if (shotStride != 1 && shotFramesDir is null)
                throw new ArgumentException("--shot-stride requires --shot-frames.");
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
            // apply the optional scene presets before anything binds the world.
            OceanScenes.Apply(world, args);
            FluidScenes.Apply(world, args);
            // The ocean-fluid scene runs last so its stage/camera/sky win when scene flags combine.
            OceanFluidScenes.Apply(world, args);

            // Same terrain attribution/validation switch as gputimings: keep the default
            // world and camera but switch its terrain to the infinite clipmap.
            if (HasFlag(args, "--terrain-infinite"))
            {
                foreach ((uint _, SDFTerrain terrain) in world.QueryData<SDFTerrain>())
                    terrain.infinite = true;
            }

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

            // With no --sky switch, keep whatever the world template calls its default
            // (now Procedural with clouds off). --sky still explicitly overrides it.
            string sky = "default";
            string? skyArg = GetOptionalString(args, "--sky");
            if (skyArg is not null && Enum.TryParse(skyArg, ignoreCase: true, out EngineEnvironment.SkyType skyType))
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

            // Headless check for the Bounds toggle: object bounds, terrain bounds and the
            // terrain traversal footprint/grid that the Environment window shows.
            if (HasFlag(args, "--show-bounds"))
                RenderPipeline.ShowBoundingBoxes = true;

            // Editor overlay check: the grid is normally enabled by the Environment
            // window; the CLI switch lets a headless capture verify the same pass.
            if (HasFlag(args, "--grid"))
            {
                int gridPlane = GetInt(args, "--grid-plane", 0);
                pipeline.ShowGrid((GridPlane)System.Math.Clamp(gridPlane, 0, 2));
            }

            ApplyTestRenderOptions(args);
            // shot/deterministic captures always use the synchronous colour
            // readback; a --readback override is accepted but not used here (log it).
            if (GetOptionalString(args, "--readback") is string shotReadback)
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "readback: --readback {0} recorded; offscreen/deterministic captures always use the synchronous colour readback",
                    shotReadback));
            foreach ((uint _, EngineEnvironment environment) in WorldManager.CurrentWorld!.QueryData<EngineEnvironment>())
            {
                sky = environment.skyType.ToString().ToLowerInvariant();
                break;
            }
            WarnIfShaderCacheCold();
            float4[]? pixels;
            if (fixedFrame.HasValue)
            {
                // Rotation ghosting test hook: save the rendered sequence (1-based frame
                // numbers; --shot-stride 2 keeps frames 1, 3, 5, ...).
                int shotFrameNumber = 0;
                int shotFramesSaved = 0;
                float turn = turnPerFrame ?? 0f;
                Action<int, float4[]>? frameRendered = null;
                if (shotFramesDir is not null)
                {
                    Directory.CreateDirectory(shotFramesDir);
                    frameRendered = (_, framePixels) =>
                    {
                        shotFrameNumber++;
                        if ((shotFrameNumber - 1) % shotStride != 0) return;
                        string framePath = Path.Combine(shotFramesDir,
                            $"frame_{shotFrameNumber:D4}.png");
                        SavePng(framePath, framePixels, width, height);
                        shotFramesSaved++;
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "shot-frame: {0} (rendered frame {1}, cumulative turn {2:F3} deg)",
                            framePath, shotFrameNumber, shotFrameNumber * turn));
                    };
                }

                if (HasFlag(args, "--reload-shaders"))
                {
                    // Test hook for Edit > Reload All Shaders: drop the compiled shaders
                    // halfway through the capture and prove the rebuilt ones render the
                    // same pixels.
                    int first = System.Math.Max(1, fixedFrame.Value / 2);
                    pipeline.RenderFixedFrames(width, height, first, 1.0 / 60.0, turn, frameRendered, movePerFrame,
                        moveForwardPerFrame, moveFromFrame);
                    pipeline.ReloadShaders();
                    // The second call restarts local frame numbering at 1: offset moveFromFrame
                    // by `first` so a --move-from-frame gate still lands on the global frame.
                    pixels = pipeline.RenderFixedFrames(width, height, System.Math.Max(1, fixedFrame.Value - first), 1.0 / 60.0,
                        turn, frameRendered, movePerFrame, moveForwardPerFrame, System.Math.Max(1, moveFromFrame - first));
                }
                else
                {
                    pixels = pipeline.RenderFixedFrames(width, height, fixedFrame.Value, 1.0 / 60.0, turn, frameRendered,
                        movePerFrame, moveForwardPerFrame, moveFromFrame);
                }
                if (shotFramesDir is not null)
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "shot-frames: {0} of {1} frame(s) saved to {2} (stride={3}, turnPerFrame={4:F3} deg, moveFromFrame={5}, moveForwardPerFrame={6:F3} m, movePerFrame={7})",
                        shotFramesSaved, shotFrameNumber, shotFramesDir, shotStride, turn, moveFromFrame,
                        moveForwardPerFrame, movePerFrame));
            }
            else
            {
                pixels = pipeline.RenderSingleFrame(width, height);
            }
            if (pixels is null)
                throw new InvalidOperationException("Render produced no pixels.");
            // Test output belongs under artifacts/, which may not exist yet in a fresh
            // checkout; never write renders into the project root.
            SavePng(outPath, pixels, width, height);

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
                    "shot: {0} ({1}x{2}, sky={3}, fixedFrame={4}, seed={5}, deterministic, checkerboard={6}, frameCount={7}, time={8:F6}, sdfObjects={9}, extraObjects={10}, worldHash={11}, objectHash={12})",
                    outPath, width, height, sky, fixedFrame.Value, seed,
                    RenderPipeline.CheckerboardRenderingEnabled,
                    DivisionEngine.Systems.TimeSystem.FrameCount, RenderPipeline.Time,
                    DivisionEngine.Systems.SDFRenderSystem.PreparedSDFObjectsDTO.Length,
                    extraObjects,
                    HashBytes([DivisionEngine.Systems.SDFRenderSystem.PreparedWorldDTO]),
                    HashBytes(DivisionEngine.Systems.SDFRenderSystem.PreparedSDFObjectsDTO)));
                RenderPipeline.DeterministicCapture = false;
            }
            else
                Console.WriteLine($"shot: {outPath} ({width}x{height}, sky={sky}, extraObjects={extraObjects}, checkerboard={RenderPipeline.CheckerboardRenderingEnabled})");
            ExitCode = 0;
            return true;
        }

        /// <summary>
        /// Writes a frame buffer as a top-down RGBA PNG, creating the output directory.
        /// Shared by the final --out image and the --shot-frames sequence frames.
        /// </summary>
        private static void SavePng(string path, float4[] pixels, int width, int height)
        {
            if (pixels.Length != width * height)
                throw new InvalidOperationException(
                    $"Pixels buffer has {pixels.Length} entries, expected {width}x{height}.");

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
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

            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData data = image.Encode(SKEncodedImageFormat.Png, 90);
            using FileStream fs = File.Create(path);
            data.SaveTo(fs);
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

        /// <summary>CLI controls for the procedural atmosphere, cloud stack and sky presets.</summary>
        private static void ApplySkyAndCloudOptions(string[] args)
        {
            if (WorldManager.CurrentWorld is not { } world) return;

            string? preset = GetOptionalString(args, "--sky-preset");
            if (preset is not null) SkyPresets.Apply(world, preset);

            EngineEnvironment? env = null;
            uint environmentEntityId = uint.MaxValue;
            foreach ((uint id, EngineEnvironment e) in world.QueryData<EngineEnvironment>())
            {
                env = e;
                environmentEntityId = id;
                break;
            }
            if (env != null)
            {
                CloudSettings? clouds = null;
                foreach ((uint id, CloudSettings candidate) in world.QueryData<CloudSettings>())
                {
                    if (!world.IsEntityEnabled(id)) continue;
                    clouds = candidate;
                    break;
                }
                if (clouds == null)
                {
                    // A CLI world can predate the cloud component; give the cloud flags a home.
                    clouds = new CloudSettings();
                    world.AddComponent(environmentEntityId, clouds);
                }
                // Old worlds: fill the kind-profile fields from each layer's current kind
                // without overwriting the tuned legacy fields. Fresh settings are a no-op
                // because their literals already match the profiles.
                CloudKindProfiles.EnsureMigrated(clouds);
                int cloudIndex = Array.IndexOf(args, "--clouds");
                if (cloudIndex >= 0)
                {
                    bool enabled = true;
                    if (cloudIndex + 1 < args.Length && !args[cloudIndex + 1].StartsWith("--"))
                    {
                        enabled = args[cloudIndex + 1].Trim().ToLowerInvariant() switch
                        {
                            "on" or "true" or "1" or "yes" => true,
                            "off" or "false" or "0" or "no" => false,
                            _ => throw new ArgumentException("--clouds expects on or off."),
                        };
                    }
                    clouds.cloudsEnabled = enabled;
                }
                if (HasFlag(args, "--no-clouds")) clouds.cloudsEnabled = false;

                string? quality = GetOptionalString(args, "--cloud-quality");
                if (quality is not null)
                {
                    clouds.cloudQuality = quality.Trim().ToLowerInvariant() switch
                    {
                        "low" or "0" => CloudSettings.CloudQuality.Low,
                        "medium" or "med" or "1" => CloudSettings.CloudQuality.Medium,
                        "high" or "2" => CloudSettings.CloudQuality.High,
                        _ => throw new ArgumentException("--cloud-quality expects low, medium or high."),
                    };
                }

                // Cloud-lighting tuning (CloudSettings fields; defaults 4 octaves / 2x cone taps).
                int? msOctaves = GetOptionalInt(args, "--cloud-ms-octaves");
                if (msOctaves is not null) clouds.cloudMsOctaves = System.Math.Clamp(msOctaves.Value, 1, 8);
                int? lightConeTapMult = GetOptionalInt(args, "--cloud-light-cone-tap-mult");
                if (lightConeTapMult is not null) clouds.cloudLightConeTapMult = System.Math.Clamp(lightConeTapMult.Value, 1, 4);

                string? shadows = GetOptionalString(args, "--cloud-shadows");
                if (shadows is not null)
                {
                    clouds.cloudShadows = shadows.Trim().ToLowerInvariant() switch
                    {
                        "on" or "true" or "1" or "yes" => true,
                        "off" or "false" or "0" or "no" => false,
                        _ => throw new ArgumentException("--cloud-shadows expects on or off."),
                    };
                }

                int? count = GetOptionalInt(args, "--cloud-layer-count");
                if (count is not null) clouds.cloudLayerCount = System.Math.Clamp(count.Value, 1, 4);

                float? skyGain = GetOptionalFloat(args, "--sky-ambient-gain");
                if (skyGain is not null) RenderPipeline.SkyAmbientGain = System.Math.Clamp(skyGain.Value, 0f, 8f);

                // Kind pre-pass: an explicit kind flag replaces all thirteen profile-owned fields
                // for its layer first. Every other cloud flag is applied in the loop below, so
                // argument order does not change the result (--cloud0-coverage x --cloud0-kind K
                // and the reverse both end at K's profile with coverage x).
                for (int i = 0; i < 4; i++)
                {
                    string? kindText = GetOptionalString(args, $"--cloud{i}-kind");
                    if (kindText is null) continue;
                    if (!Enum.TryParse<CloudLayerKind>(kindText, true, out CloudLayerKind k) ||
                        !Enum.IsDefined(k))
                        throw new ArgumentException($"--cloud{i}-kind expects cumulus, stratocumulus, stratus, altocumulus, cirrus or cumulonimbus.");
                    SetCloudLayerKind(clouds, i, k);
                    CloudKindProfiles.Apply(clouds, i);
                }

                for (int i = 0; i < 4; i++)
                {
                    string? layerEnabled = GetOptionalString(args, $"--cloud{i}-enabled");
                    if (layerEnabled is not null)
                    {
                        bool le = layerEnabled.Trim().ToLowerInvariant() switch
                        {
                            "on" or "true" or "1" or "yes" => true,
                            "off" or "false" or "0" or "no" => false,
                            _ => throw new ArgumentException($"--cloud{i}-enabled expects on or off."),
                        };
                        SetCloudLayerEnabled(clouds, i, le);
                    }

                    // Legacy slot-0 shorthand: handled after the kind pre-pass so the profile
                    // cannot overwrite it; --cloud0-coverage below still wins when both appear.
                    if (i == 0)
                    {
                        float? coverage = GetOptionalFloat(args, "--cloud-coverage");
                        if (coverage is not null)
                            clouds.cloud0Coverage = System.Math.Clamp(coverage.Value, 0f, 1f);
                    }

                    foreach (var (flag, field, min, max) in CloudLayerFloatFlags)
                    {
                        float? layerValue = GetOptionalFloat(args, $"--cloud{i}-{flag}");
                        if (layerValue is null) continue;
                        SetCloudLayerField(clouds, i, field,
                            System.Math.Clamp(layerValue.Value, min, max));
                    }

                    int? layerSteps = GetOptionalInt(args, $"--cloud{i}-steps");
                    if (layerSteps is not null)
                        SetCloudLayerField(clouds, i, "Steps", System.Math.Clamp(layerSteps.Value, 0, 48));
                }

                string? cloudTemporal = GetOptionalString(args, "--cloud-temporal");
                if (cloudTemporal is not null)
                {
                    string ct = cloudTemporal.Trim().ToLowerInvariant();
                    clouds.cloudTemporalStrength = ct switch
                    {
                        "on" or "true" or "yes" => 1f,
                        "off" or "false" or "no" => 0f,
                        _ => float.TryParse(ct, NumberStyles.Float, CultureInfo.InvariantCulture, out float ctv)
                            ? System.Math.Clamp(ctv, 0f, 1f)
                            : throw new ArgumentException("--cloud-temporal expects 0..1 or on/off."),
                    };
                }
                if (HasFlag(args, "--no-cloud-temporal")) clouds.cloudTemporalStrength = 0f;

                float? detailWisp = GetOptionalFloat(args, "--cloud-detail-wisp");
                if (detailWisp is not null)
                    clouds.cloudDetailWisp = System.Math.Clamp(detailWisp.Value, 0f, 1f);
                if (HasFlag(args, "--no-cloud-detail-wisp")) clouds.cloudDetailWisp = 0f;

                string? orbitMode = GetOptionalString(args, "--orbit");
                if (orbitMode is not null)
                {
                    RenderPipeline.OrbitalViewOverride = orbitMode.Trim().ToLowerInvariant() switch
                    {
                        "auto" or "default" => null,
                        "on" or "true" or "1" => true,
                        "off" or "false" or "0" => false,
                        _ => throw new ArgumentException("--orbit expects auto, on or off."),
                    };
                }

                // Ambient-occlusion A/B switch: default on; off = the single-sample ambient
                // term exactly. Debug-only, not a CloudSettings field; hashed via CloudAoDebug().
                string? cloudAo = GetOptionalString(args, "--cloud-ao");
                if (cloudAo is not null)
                {
                    RenderPipeline.CloudAoOverride = cloudAo.Trim().ToLowerInvariant() switch
                    {
                        "1" or "on" or "true" or "yes" => true,
                        "0" or "off" or "false" or "no" => false,
                        _ => throw new ArgumentException("--cloud-ao expects on or off."),
                    };
                }

                // Cloud-shape-v2 A/B switch: default on; off = the earlier shape model
                // exactly. Debug-only, not a CloudSettings field; hashed via CloudShapeV2Debug().
                string? cloudShapeV2 = GetOptionalString(args, "--cloud-shape-v2");
                if (cloudShapeV2 is not null)
                {
                    RenderPipeline.CloudShapeV2Override = cloudShapeV2.Trim().ToLowerInvariant() switch
                    {
                        "1" or "on" or "true" or "yes" => true,
                        "0" or "off" or "false" or "no" => false,
                        _ => throw new ArgumentException("--cloud-shape-v2 expects on or off."),
                    };
                }

                // Shared-layer union A/B switch: default on; off = the 32A
                // mean-depth-sort path exactly. Debug-only, not a CloudSettings field;
                // hashed via CloudLayerUnionDebug().
                string? cloudLayerUnion = GetOptionalString(args, "--cloud-layer-union");
                if (cloudLayerUnion is not null)
                {
                    RenderPipeline.CloudLayerUnionOverride = cloudLayerUnion.Trim().ToLowerInvariant() switch
                    {
                        "1" or "on" or "true" or "yes" => true,
                        "0" or "off" or "false" or "no" => false,
                        _ => throw new ArgumentException("--cloud-layer-union expects on or off."),
                    };
                }

                // Cloud aerial-perspective A/B switch: default on; off = no cloud aerial perspective.
                // AP is applied after temporal, so this switch is not part of the history signature.
                string? cloudAerial = GetOptionalString(args, "--cloud-aerial");
                if (cloudAerial is not null)
                {
                    RenderPipeline.CloudAerialOverride = cloudAerial.Trim().ToLowerInvariant() switch
                    {
                        "1" or "on" or "true" or "yes" => true,
                        "0" or "off" or "false" or "no" => false,
                        _ => throw new ArgumentException("--cloud-aerial expects on or off."),
                    };
                }

                // Temporal 3x3 variance clip / mean-depth gate / legacy-kernel switches.
                // Defaults: clip on, depth gate on, split Trace->Resolve path (legacy off).
                string? cloudTemporalClip = GetOptionalString(args, "--cloud-temporal-clip");
                if (cloudTemporalClip is not null)
                {
                    RenderPipeline.CloudTemporalClipOverride = cloudTemporalClip.Trim().ToLowerInvariant() switch
                    {
                        "1" or "on" or "true" or "yes" => true,
                        "0" or "off" or "false" or "no" => false,
                        _ => throw new ArgumentException("--cloud-temporal-clip expects on or off."),
                    };
                }

                string? cloudTemporalDepth = GetOptionalString(args, "--cloud-temporal-depth");
                if (cloudTemporalDepth is not null)
                {
                    RenderPipeline.CloudTemporalDepthOverride = cloudTemporalDepth.Trim().ToLowerInvariant() switch
                    {
                        "1" or "on" or "true" or "yes" => true,
                        "0" or "off" or "false" or "no" => false,
                        _ => throw new ArgumentException("--cloud-temporal-depth expects on or off."),
                    };
                }

                // Depth-gate fallback trial knobs (clamped in the value helpers).
                float? cloudTemporalDepthTolerance = GetOptionalFloat(args, "--cloud-temporal-depth-tolerance");
                if (cloudTemporalDepthTolerance is not null)
                    RenderPipeline.CloudTemporalDepthToleranceOverride = cloudTemporalDepthTolerance.Value;

                float? cloudTemporalDepthWeight = GetOptionalFloat(args, "--cloud-temporal-depth-weight");
                if (cloudTemporalDepthWeight is not null)
                    RenderPipeline.CloudTemporalDepthWeightOverride = cloudTemporalDepthWeight.Value;

                float? cloudTemporalClipK = GetOptionalFloat(args, "--cloud-temporal-clip-k");
                if (cloudTemporalClipK is not null)
                    RenderPipeline.CloudTemporalClipKOverride = cloudTemporalClipK.Value;

                float? cloudHistoryWeightCap = GetOptionalFloat(args, "--cloud-history-weight-cap");
                if (cloudHistoryWeightCap is not null)
                    RenderPipeline.CloudHistoryWeightCapOverride = cloudHistoryWeightCap.Value;

                string? cloudSkyLegacy = GetOptionalString(args, "--cloud-sky-legacy");
                if (cloudSkyLegacy is not null)
                {
                    RenderPipeline.CloudSkyLegacyOverride = cloudSkyLegacy.Trim().ToLowerInvariant() switch
                    {
                        "1" or "on" or "true" or "yes" => true,
                        "0" or "off" or "false" or "no" => false,
                        _ => throw new ArgumentException("--cloud-sky-legacy expects on or off."),
                    };
                }

                // Cloud trace resolution scale. 1 = full-res (default); 0.5 traces at
                // ceil(W*.5) x ceil(H*.5). Resolve stays full-res.
                float? cloudRes = GetOptionalFloat(args, "--cloud-res");
                if (cloudRes is not null)
                    RenderPipeline.CloudResolutionScaleOverride = cloudRes.Value;

                // atmosphere LUT cadence (1 = rebuild every frame; 2/4 = reuse the
                // cloud-bearing sky-view/irradiance/shadow LUTs for up to N frames).
                int? lutCadence = GetOptionalInt(args, "--lut-cadence");
                if (lutCadence is not null)
                    RenderPipeline.AtmosphereLutCadenceOverride = System.Math.Clamp(lutCadence.Value, 1, 4);
            }

            // screen-space sun shafts. The Environment field is the source of truth;
            // this CLI override is applied after the preset (presets set golden-hour /
            // pink-sunset defaults). --sun-shafts 0 forces the exact pre-doc output.
            float? sunShafts = GetOptionalFloat(args, "--sun-shafts");
            if (sunShafts is not null && env != null)
                env.sunShaftStrength = System.Math.Clamp(sunShafts.Value, 0f, 1f);
            if (HasFlag(args, "--no-sun-shafts") && env != null)
                env.sunShaftStrength = 0f;

            string? sunDirText = GetOptionalString(args, "--sun-dir");
            if (sunDirText is not null)
            {
                string[] parts = sunDirText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length != 3 ||
                    !float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float sx) ||
                    !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float sy) ||
                    !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float sz))
                    throw new ArgumentException("--sun-dir expects x,y,z (direction toward the sun).");
                float3 dir = new float3(sx, sy, sz).Normalize();
                float pitch = MathF.Asin(System.Math.Clamp(dir.y, -1f, 1f));
                float yaw = MathF.Atan2(-dir.x, -dir.z);
                float4 rotation = new float3(pitch, yaw, 0f).EulerToQuaternion().Normalize();
                foreach ((uint id, Transform transform, DirectionalLight light) in world.QueryData<Transform, DirectionalLight>())
                {
                    if (!world.IsEntityEnabled(id)) continue;
                    transform.rotation = rotation;
                    break;
                }
            }

            // Look-dev atmosphere/sun overrides. These set existing Environment fields after
            // the sky preset so exposure/sun/glitter tuning can be A/B'd without rebuilding.
            // Defaults and presets are untouched when the flags are absent.
            if (env != null)
            {
                float? atmExposure = GetOptionalFloat(args, "--atmosphere-exposure");
                if (atmExposure is not null) env.atmosphereExposure = System.Math.Clamp(atmExposure.Value, 0.5f, 64f);
                float? atmAerosol = GetOptionalFloat(args, "--atmosphere-aerosol");
                if (atmAerosol is not null) env.atmosphereAerosol = System.Math.Clamp(atmAerosol.Value, 0f, 5f);
                float? atmOzone = GetOptionalFloat(args, "--atmosphere-ozone");
                if (atmOzone is not null) env.atmosphereOzone = System.Math.Clamp(atmOzone.Value, 0f, 5f);
                float? atmMulti = GetOptionalFloat(args, "--atmosphere-multiscatter");
                if (atmMulti is not null) env.atmosphereMultiScatter = System.Math.Clamp(atmMulti.Value, 0f, 3f);
                float? atmAlbedo = GetOptionalFloat(args, "--atmosphere-ground-albedo");
                if (atmAlbedo is not null) env.atmosphereGroundAlbedo = System.Math.Clamp(atmAlbedo.Value, 0f, 1f);
                float? sunIntensity = GetOptionalFloat(args, "--sun-intensity");
                if (sunIntensity is not null) env.sunIntensity = System.Math.Clamp(sunIntensity.Value, 0f, 64f);
                float? sunDisc = GetOptionalFloat(args, "--sun-disc-size");
                if (sunDisc is not null) env.sunDiscSize = System.Math.Clamp(sunDisc.Value, 0.001f, 0.2f);
                float? sunFalloff = GetOptionalFloat(args, "--sun-falloff");
                if (sunFalloff is not null) env.sunFalloff = System.Math.Clamp(sunFalloff.Value, 0.001f, 0.2f);
                string? sunColorText = GetOptionalString(args, "--sun-color");
                if (sunColorText is not null)
                {
                    string[] parts = sunColorText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (parts.Length != 3 ||
                        !float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float sr) ||
                        !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float sg) ||
                        !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float sb))
                        throw new ArgumentException("--sun-color expects r,g,b.");
                    env.sunColor = new float4(System.Math.Clamp(sr, 0f, 4f), System.Math.Clamp(sg, 0f, 4f), System.Math.Clamp(sb, 0f, 4f), 1f);
                }
            }
        }

        /// <summary>
        /// validation-only aerial-perspective A/B on the first Environment. These set
        /// the EXISTING Environment.atmosphereAerialPerspective / atmosphereAerialStrength
        /// fields (no OceanSettings field), applied after ApplySkyAndCloudOptions so a sky
        /// preset cannot undo them. They are not --ocean flags.
        /// </summary>
        private static void ApplyAtmosphereAerialOptions(string[] args)
        {
            if (WorldManager.CurrentWorld is not { } world) return;
            EngineEnvironment? env = null;
            foreach ((uint id, EngineEnvironment e) in world.QueryData<EngineEnvironment>())
            {
                if (!world.IsEntityEnabled(id)) continue;
                env = e;
                break;
            }
            if (env is null) return;

            string? aerialText = GetOptionalString(args, "--atmosphere-aerial");
            if (aerialText is not null)
                env.atmosphereAerialPerspective = ParseOceanToggle("--atmosphere-aerial", aerialText);
            string? strengthText = GetOptionalString(args, "--atmosphere-aerial-strength");
            if (strengthText is not null)
                env.atmosphereAerialStrength = ParseOceanFloat("--atmosphere-aerial-strength", strengthText, 0f, 2f);

            if (aerialText is not null || strengthText is not null)
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "atmosphere: aerial={0} strength={1:F2}",
                    env.atmosphereAerialPerspective ? "on" : "off", env.atmosphereAerialStrength));
        }

        /// <summary>
        /// Ocean flags accepted by the CLI. Any argument starting with <c>--ocean</c>
        /// that is not one of these (or a <c>--flag=value</c> form of one) is rejected so a
        /// misspelled flag cannot silently run with the ocean off.
        /// </summary>
        private static readonly string[] OceanFlagNames =
        [
            "--ocean", "--no-ocean", "--ocean-quality", "--ocean-seed", "--ocean-level",
            "--ocean-time-scale", "--ocean-wave-scale",
            "--ocean-wave-height", "--ocean-wind-speed", "--ocean-wind-direction-deg",
            "--ocean-preset", "--ocean-spectrum-model",
            "--ocean-fetch-m", "--ocean-swell-height", "--ocean-swell-period",
            "--ocean-swell-direction-deg", "--ocean-swell-spread-deg",
            "--ocean-alignment", "--ocean-turbulence", "--ocean-spectrum-chop",
            "--ocean-fold-start", "--ocean-fold-softness", "--ocean-fold-foam",
            "--ocean-gain-swell", "--ocean-gain-wind", "--ocean-gain-ripple", "--ocean-gain-detail",
            "--ocean-spectrum-horizontal-scale",
            "--ocean-wavelength-scale-0", "--ocean-wavelength-scale-1", "--ocean-wavelength-scale-2",
            "--ocean-wavelength-scale-3", "--ocean-wavelength-scale-4", "--ocean-wavelength-scale-5",
            "--ocean-width-scale-0", "--ocean-width-scale-1", "--ocean-width-scale-2",
            "--ocean-width-scale-3", "--ocean-width-scale-4", "--ocean-width-scale-5",
            "--ocean-amplitude-curve", "--ocean-wavelength-curve",
            "--ocean-lod-bias", "--ocean-shallow-wave-attenuation", "--ocean-shallows-max-depth",
            "--ocean-normal-gain",
            "--ocean-wave-ao", "--ocean-cloud-shadow",
            "--ocean-reflection", "--no-ocean-reflection", "--ocean-reflection-gain",
            "--ocean-fresnel-cap", "--ocean-reflection-roughness",
            "--ocean-ssr", "--no-ocean-ssr", "--ocean-ssr-strength", "--ocean-ssr-max-distance",
            "--ocean-deep-color", "--ocean-sun-highlight-strength", "--ocean-debug",
            "--ocean-scene", "--ocean-time",
            "--ocean-sea-state", "--ocean-gust-strength", "--ocean-gust-rate", "--ocean-foam-coverage",
            "--ocean-foam-coverage-curve",
            "--ocean-shallow-tint",
            "--ocean-shallow-depth", "--ocean-shallow-color", "--ocean-shore-fade",
            "--ocean-water-absorption", "--ocean-water-scattering", "--ocean-water-max-path",
            "--ocean-sss-strength", "--ocean-sss-tint", "--ocean-sss-base", "--ocean-sss-sun", "--ocean-sss-sun-falloff",
            "--ocean-depth-far",
            "--ocean-foam", "--no-ocean-foam", "--ocean-foam-threshold", "--ocean-foam-softness",
            "--ocean-foam-crest-start", "--ocean-foam-crest-span", "--ocean-foam-slope-start",
            "--ocean-foam-slope-full", "--ocean-foam-patch-scale", "--ocean-foam-detail-scale",
            "--ocean-foam-detail-strength",
            "--ocean-foam-wind-stretch", "--ocean-foam-bubbles", "--ocean-foam-residual",
            "--ocean-foam-cap-scale",
            "--ocean-shore-foam", "--ocean-contact-foam", "--ocean-foam-shore-depth", "--ocean-contact-reach",
            "--ocean-foam-fade", "--ocean-foam-drift",
            "--ocean-sun-glitter", "--ocean-glitter", "--no-ocean-sun-glitter", "--no-ocean-glitter",
            "--ocean-sun-glitter-strength", "--ocean-sun-glitter-clamp", "--ocean-wind-roughness",
        ];

        /// <summary>
        /// Ocean flags that were retired with the Seascape generator, Gerstner sets, Detail
        /// Normals, foam advection, dispersive/Airy layer, Subsurface Scattering, Horizon
        /// Blend and the 2D wave-shadow march. Old scripts get a targeted error instead of the generic unknown-flag one.
        /// </summary>
        private static readonly Dictionary<string, string> RetiredOceanFlags = new(StringComparer.Ordinal)
        {
            ["--ocean-wave-source"] = "the wave source is always the spectral FFT field; remove the flag (use --ocean-preset for authoring)",
            ["--ocean-chop"] = "Seascape chop was retired; use --ocean-spectrum-chop 0..2",
            ["--ocean-detail-strength"] = "Seascape detail normals were retired; use --ocean-gain-detail 0..4 and --ocean-normal-gain",
            ["--ocean-detail-scale"] = "Seascape detail normals were retired; use --ocean-gain-detail 0..4 and --ocean-normal-gain",
            ["--ocean-detail-octaves"] = "Seascape detail normals were retired; use --ocean-gain-detail 0..4 and --ocean-normal-gain",
            ["--no-ocean-detail"] = "Seascape detail normals were retired; use --ocean-gain-detail 0 (and --ocean-normal-gain 0) to disable spectral detail",
            ["--ocean-foam-decay"] = "foam advection was retired; stateless fold/crest foam remains",
            ["--ocean-foam-diffusion"] = "foam advection was retired; stateless fold/crest foam remains",
            ["--ocean-foam-wind-drift"] = "foam advection was retired; stateless fold/crest foam remains",
            ["--ocean-foam-orbital"] = "foam advection was retired; stateless fold/crest foam remains",
            ["--ocean-foam-domain"] = "foam advection was retired; stateless fold/crest foam remains",
            ["--ocean-foam-inject"] = "foam advection was retired; stateless fold/crest foam remains",
            ["--ocean-foam-state"] = "the separate Ocean Foam State path was retired; persistence is now part of Crest Foam (use --ocean-foam-fade / --ocean-foam-drift)",
            ["--no-ocean-foam-state"] = "the separate Ocean Foam State path was retired; disable foam with --ocean-foam 0",
            ["--ocean-foam-state-coverage"] = "use --ocean-foam-coverage (Sea State coverage target, 0..1)",
            ["--ocean-foam-state-fade"] = "use --ocean-foam-fade",
            ["--ocean-foam-state-strength"] = "Crest Foam injection is fixed; use --ocean-foam (master) and --ocean-foam-coverage",
            ["--ocean-foam-state-flow"] = "use --ocean-foam-drift",
            ["--ocean-foam-max-distance"] = "foam now renders at every distance; far lace scales with the pixel footprint instead of cutting off",
            ["--ocean-shore-depth"] = "depth-tested water adoption is always on; remove the flag",
            ["--no-ocean-shore-depth"] = "depth-tested water adoption is always on; remove the flag",
            ["--ocean-wave-shadow"] = "wave self-shadows were removed 2026-12-29; trough/lee AO remains the only wave self-shading",
            ["--ocean-water-optics"] = "Beer-Lambert water optics is always on; remove the flag (tune --ocean-deep-color / --ocean-water-absorption / --ocean-water-scattering / --ocean-shallow-color)",
            ["--ocean-water-deep-color"] = "the separate water deep colour was retired; use --ocean-deep-color",
        };

        /// <summary>Returns the retirement hint for a retired ocean flag (including family prefixes).</summary>
        private static bool TryGetRetiredOceanFlag(string arg, out string hint)
        {
            string name = arg;
            int equals = arg.IndexOf('=');
            if (equals > 0) name = arg[..equals];
            if (RetiredOceanFlags.TryGetValue(name, out string? known))
            {
                hint = known;
                return true;
            }
            if (name.StartsWith("--ocean-gerstner", StringComparison.Ordinal) ||
                name.StartsWith("--no-ocean-gerstner", StringComparison.Ordinal))
            {
                hint = "Gerstner wave sets were retired; the ocean is the spectral FFT cascade field (use --ocean-preset for authoring)";
                return true;
            }
            if (name.StartsWith("--ocean-foam-advect", StringComparison.Ordinal) ||
                name.StartsWith("--no-ocean-foam-advect", StringComparison.Ordinal))
            {
                hint = "foam advection was retired; stateless fold/crest foam remains";
                return true;
            }
            if (name.StartsWith("--ocean-sim", StringComparison.Ordinal) ||
                name.StartsWith("--no-ocean-sim", StringComparison.Ordinal))
            {
                hint = "the dispersive Airy/eWave residual layer was retired; Ocean Fluid feedback is transported internally";
                return true;
            }
            if (name.StartsWith("--ocean-sss", StringComparison.Ordinal) ||
                name.StartsWith("--no-ocean-sss", StringComparison.Ordinal))
            {
                hint = "Subsurface Scattering was retired";
                return true;
            }
            if (name.StartsWith("--ocean-horizon-blend", StringComparison.Ordinal))
            {
                hint = "Horizon Blend was retired";
                return true;
            }
            hint = string.Empty;
            return false;
        }

        /// <summary>CLI controls for the ocean settings component.</summary>
        private static void ApplyOceanOptions(string[] args)
        {
            foreach (string arg in args)
            {
                if (!arg.StartsWith("--ocean", StringComparison.Ordinal) &&
                    !arg.StartsWith("--no-ocean", StringComparison.Ordinal)) continue;
                // Ocean Fluid owns its own --ocean-fluid* / --no-ocean-fluid* namespace and
                // strict allowlist (OceanFluidCli); it is not part of the ocean-flag set.
                if (arg.StartsWith("--ocean-fluid", StringComparison.Ordinal) ||
                    arg.StartsWith("--no-ocean-fluid", StringComparison.Ordinal)) continue;
                if (Array.IndexOf(OceanFlagNames, arg) >= 0) continue;
                int equals = arg.IndexOf('=');
                if (equals > 0 && arg.Substring(0, equals) != "--no-ocean" &&
                    Array.IndexOf(OceanFlagNames, arg.Substring(0, equals)) >= 0) continue;
                // Retired-prefix hints (e.g. --ocean-sss*) run after the allowlist so new
                // active flags such as --ocean-sss-strength are not mistaken for retired ones.
                if (TryGetRetiredOceanFlag(arg, out string retiredHint))
                    throw new ArgumentException($"Ocean flag '{arg}' was retired: {retiredHint}.");
                throw new ArgumentException(
                    $"Unknown ocean flag '{arg}'. Valid: {string.Join(", ", OceanFlagNames)}");
            }

            if (WorldManager.CurrentWorld is not { } world) return;

            EngineEnvironment? env = null;
            uint environmentEntityId = uint.MaxValue;
            foreach ((uint id, EngineEnvironment candidate) in world.QueryData<EngineEnvironment>())
            {
                if (!world.IsEntityEnabled(id)) continue;
                env = candidate;
                environmentEntityId = id;
                break;
            }
            if (env == null) return;

            OceanSettings? ocean = null;
            foreach ((uint id, OceanSettings candidate) in world.QueryData<OceanSettings>())
            {
                if (!world.IsEntityEnabled(id)) continue;
                ocean = candidate;
                break;
            }
            if (ocean == null)
            {
                // A CLI world can predate the ocean component; give the ocean flags a home.
                ocean = new OceanSettings();
                world.AddComponent(environmentEntityId, ocean);
            }

            // Spectral presets are applied before the explicit flags so explicit values win.
            string presetEcho = "none";
            string? presetText = GetOceanOptionValue(args, "--ocean-preset");
            if (presetText is not null)
            {
                string normalizedPreset = OceanWavePresets.Normalize(presetText)
                    ?? throw new ArgumentException($"--ocean-preset expects one of {string.Join(", ", OceanWavePresets.Names)}, got '{presetText}'.");
                OceanWavePresets.Apply(ocean, normalizedPreset);
                presetEcho = normalizedPreset;
            }

            int oceanIndex = Array.IndexOf(args, "--ocean");
            if (oceanIndex >= 0)
            {
                string? oceanValue = null;
                if (oceanIndex + 1 < args.Length && !args[oceanIndex + 1].StartsWith("--", StringComparison.Ordinal))
                    oceanValue = args[oceanIndex + 1];
                ocean.oceanEnabled = ParseOceanToggle("--ocean", oceanValue ?? "on");
            }
            else
            {
                const string oceanEqualsPrefix = "--ocean=";
                for (int i = 0; i < args.Length; i++)
                {
                    if (!args[i].StartsWith(oceanEqualsPrefix, StringComparison.Ordinal)) continue;
                    ocean.oceanEnabled = ParseOceanToggle("--ocean", args[i].Substring(oceanEqualsPrefix.Length));
                    break;
                }
            }
            if (HasFlag(args, "--no-ocean")) ocean.oceanEnabled = false;

            string? quality = GetOceanOptionValue(args, "--ocean-quality");
            if (quality is not null)
            {
                ocean.oceanQuality = quality.Trim().ToLowerInvariant() switch
                {
                    "low" or "0" => OceanSettings.OceanQuality.Low,
                    "medium" or "med" or "1" => OceanSettings.OceanQuality.Medium,
                    "high" or "2" => OceanSettings.OceanQuality.High,
                    _ => throw new ArgumentException($"--ocean-quality expects low, medium or high, got '{quality}'."),
                };
            }

            string? seedText = GetOceanOptionValue(args, "--ocean-seed");
            if (seedText is not null)
            {
                if (!int.TryParse(seedText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seed))
                    throw new ArgumentException($"--ocean-seed expects an integer, got '{seedText}'.");
                ocean.oceanSeed = System.Math.Clamp(seed, 0, 1000000);
            }

            string? levelText = GetOceanOptionValue(args, "--ocean-level");
            if (levelText is not null)
                ocean.oceanLevel = ParseOceanFloat("--ocean-level", levelText, -1000f, 1000f);

            string? timeScaleText = GetOceanOptionValue(args, "--ocean-time-scale");
            if (timeScaleText is not null)
                ocean.oceanTimeScale = ParseOceanFloat("--ocean-time-scale", timeScaleText, 0f, 4f);

            string? waveScaleText = GetOceanOptionValue(args, "--ocean-wave-scale");
            if (waveScaleText is not null)
                ocean.oceanWaveScale = ParseOceanFloat("--ocean-wave-scale", waveScaleText, 0f, 4f);

            string? waveHeightText = GetOceanOptionValue(args, "--ocean-wave-height");
            if (waveHeightText is not null)
                ocean.oceanWaveHeight = ParseOceanFloat("--ocean-wave-height", waveHeightText, 0f, 6f);

            string? windDirectionText = GetOceanOptionValue(args, "--ocean-wind-direction-deg");
            if (windDirectionText is not null)
                ocean.oceanWindDirectionDeg = ParseOceanFloat("--ocean-wind-direction-deg", windDirectionText, 0f, 360f);

            // Spectral wave authoring. All fields are clamped to their OceanSettings
            // ranges; --ocean-preset above supplies the calibrated starting point.
            string? spectrumModelText = GetOceanOptionValue(args, "--ocean-spectrum-model");
            if (spectrumModelText is not null)
            {
                ocean.oceanSpectrumModel = spectrumModelText.Trim().ToLowerInvariant() switch
                {
                    "jonswap" => OceanSpectrumModel.Jonswap,
                    "pm" or "pierson-moskowitz" or "piersonmoskowitz" => OceanSpectrumModel.PiersonMoskowitz,
                    "phillips" => OceanSpectrumModel.Phillips,
                    _ => throw new ArgumentException($"--ocean-spectrum-model expects jonswap, pm or phillips, got '{spectrumModelText}'."),
                };
            }
            string? fetchText = GetOceanOptionValue(args, "--ocean-fetch-m");
            if (fetchText is not null)
                ocean.oceanFetchM = ParseOceanFloat("--ocean-fetch-m", fetchText, 1000f, 500000f);
            string? swellHeightText = GetOceanOptionValue(args, "--ocean-swell-height");
            if (swellHeightText is not null)
                ocean.oceanSwellHeightM = ParseOceanFloat("--ocean-swell-height", swellHeightText, 0f, 6f);
            string? swellPeriodText = GetOceanOptionValue(args, "--ocean-swell-period");
            if (swellPeriodText is not null)
                ocean.oceanSwellPeriodS = ParseOceanFloat("--ocean-swell-period", swellPeriodText, 2f, 30f);
            string? swellDirectionText = GetOceanOptionValue(args, "--ocean-swell-direction-deg");
            if (swellDirectionText is not null)
                ocean.oceanSwellDirectionDeg = ParseOceanFloat("--ocean-swell-direction-deg", swellDirectionText, 0f, 360f);
            string? swellSpreadText = GetOceanOptionValue(args, "--ocean-swell-spread-deg");
            if (swellSpreadText is not null)
                ocean.oceanSwellSpreadDeg = ParseOceanFloat("--ocean-swell-spread-deg", swellSpreadText, 5f, 90f);
            string? alignmentText = GetOceanOptionValue(args, "--ocean-alignment");
            if (alignmentText is not null)
                ocean.oceanSpectrumAlignment = ParseOceanFloat("--ocean-alignment", alignmentText, 0f, 1f);
            string? turbulenceText = GetOceanOptionValue(args, "--ocean-turbulence");
            if (turbulenceText is not null)
                ocean.oceanSpectrumTurbulence = ParseOceanFloat("--ocean-turbulence", turbulenceText, 0f, 1f);
            string? spectrumChopText = GetOceanOptionValue(args, "--ocean-spectrum-chop");
            if (spectrumChopText is not null)
                ocean.oceanSpectrumChop = ParseOceanFloat("--ocean-spectrum-chop", spectrumChopText, 0f, 2f);
            string? foldStartText = GetOceanOptionValue(args, "--ocean-fold-start");
            if (foldStartText is not null)
                ocean.oceanSpectrumFoldStart = ParseOceanFloat("--ocean-fold-start", foldStartText, -1f, 1f);
            string? foldSoftnessText = GetOceanOptionValue(args, "--ocean-fold-softness");
            if (foldSoftnessText is not null)
                ocean.oceanSpectrumFoldSoftness = ParseOceanFloat("--ocean-fold-softness", foldSoftnessText, 0.01f, 1f);
            string? foldFoamText = GetOceanOptionValue(args, "--ocean-fold-foam");
            if (foldFoamText is not null)
                ocean.oceanSpectrumFoldFoam = ParseOceanFloat("--ocean-fold-foam", foldFoamText, 0f, 1f);
            string? gainSwellText = GetOceanOptionValue(args, "--ocean-gain-swell");
            if (gainSwellText is not null)
                ocean.oceanSpectrumGainSwell = ParseOceanFloat("--ocean-gain-swell", gainSwellText, 0f, 4f);
            string? gainWindText = GetOceanOptionValue(args, "--ocean-gain-wind");
            if (gainWindText is not null)
                ocean.oceanSpectrumGainWind = ParseOceanFloat("--ocean-gain-wind", gainWindText, 0f, 4f);
            string? gainRippleText = GetOceanOptionValue(args, "--ocean-gain-ripple");
            if (gainRippleText is not null)
                ocean.oceanSpectrumGainRipple = ParseOceanFloat("--ocean-gain-ripple", gainRippleText, 0f, 4f);
            string? gainDetailText = GetOceanOptionValue(args, "--ocean-gain-detail");
            if (gainDetailText is not null)
                ocean.oceanSpectrumGainDetail = ParseOceanFloat("--ocean-gain-detail", gainDetailText, 0f, 4f);

            // Horizontal scale authoring: master along-travel wavelength multiplier plus
            // per-cascade wavelength (along) and width (across) scales. 1 = base.
            string? horizontalScaleText = GetOceanOptionValue(args, "--ocean-spectrum-horizontal-scale");
            if (horizontalScaleText is not null)
                ocean.oceanSpectrumHorizontalScale = ParseOceanFloat("--ocean-spectrum-horizontal-scale", horizontalScaleText, 0.25f, 4f);
            void ApplyCascadeScale(string flag, Action<float> setter)
            {
                string? text = GetOceanOptionValue(args, flag);
                if (text is not null) setter(ParseOceanFloat(flag, text, 0.25f, 4f));
            }
            ApplyCascadeScale("--ocean-wavelength-scale-0", v => ocean.oceanSpectrumWavelengthScale0 = v);
            ApplyCascadeScale("--ocean-wavelength-scale-1", v => ocean.oceanSpectrumWavelengthScale1 = v);
            ApplyCascadeScale("--ocean-wavelength-scale-2", v => ocean.oceanSpectrumWavelengthScale2 = v);
            ApplyCascadeScale("--ocean-wavelength-scale-3", v => ocean.oceanSpectrumWavelengthScale3 = v);
            ApplyCascadeScale("--ocean-wavelength-scale-4", v => ocean.oceanSpectrumWavelengthScale4 = v);
            ApplyCascadeScale("--ocean-wavelength-scale-5", v => ocean.oceanSpectrumWavelengthScale5 = v);
            ApplyCascadeScale("--ocean-width-scale-0", v => ocean.oceanSpectrumWidthScale0 = v);
            ApplyCascadeScale("--ocean-width-scale-1", v => ocean.oceanSpectrumWidthScale1 = v);
            ApplyCascadeScale("--ocean-width-scale-2", v => ocean.oceanSpectrumWidthScale2 = v);
            ApplyCascadeScale("--ocean-width-scale-3", v => ocean.oceanSpectrumWidthScale3 = v);
            ApplyCascadeScale("--ocean-width-scale-4", v => ocean.oceanSpectrumWidthScale4 = v);
            ApplyCascadeScale("--ocean-width-scale-5", v => ocean.oceanSpectrumWidthScale5 = v);

            // Cascade envelopes: Curve.Parse text with x = cascade/5 and y = multiplier; an
            // empty/cleared curve means identity 1.0. Invalid text is rejected rather than silently
            // turning into an empty curve (Curve.Parse would do that).
            string? amplitudeCurveText = GetOceanOptionValue(args, "--ocean-amplitude-curve");
            if (amplitudeCurveText is not null)
            {
                if (!Curve.TryParse(amplitudeCurveText, out Curve? amplitudeCurve) || amplitudeCurve is null)
                    throw new ArgumentException("--ocean-amplitude-curve expects Curve.Parse text, e.g. (Curve:Clamp:Clamp:0,1,0,0,0.33333334,0.33333334,None;1,2,0,0,0.33333334,0.33333334,None).");
                ocean.oceanSpectrumAmplitudeCurve = amplitudeCurve;
            }
            string? wavelengthCurveText = GetOceanOptionValue(args, "--ocean-wavelength-curve");
            if (wavelengthCurveText is not null)
            {
                if (!Curve.TryParse(wavelengthCurveText, out Curve? wavelengthCurve) || wavelengthCurve is null)
                    throw new ArgumentException("--ocean-wavelength-curve expects Curve.Parse text, e.g. (Curve:Clamp:Clamp:0,1,0,0,0.33333334,0.33333334,None;1,0.8,0,0,0.33333334,0.33333334,None).");
                ocean.oceanSpectrumWavelengthCurve = wavelengthCurve;
            }
            string? lodBiasText = GetOceanOptionValue(args, "--ocean-lod-bias");
            if (lodBiasText is not null)
                ocean.oceanSpectrumLodBias = ParseOceanFloat("--ocean-lod-bias", lodBiasText, 0.25f, 4f);
            string? normalGainText = GetOceanOptionValue(args, "--ocean-normal-gain");
            if (normalGainText is not null)
                ocean.oceanSpectrumNormalGain = ParseOceanFloat("--ocean-normal-gain", normalGainText, 0f, 3f);
            string? shallowAttenText = GetOceanOptionValue(args, "--ocean-shallow-wave-attenuation");
            if (shallowAttenText is not null)
                ocean.oceanShallowWaveAttenuation = ParseOceanFloat("--ocean-shallow-wave-attenuation", shallowAttenText, 0f, 1f);
            string? shallowsDepthText = GetOceanOptionValue(args, "--ocean-shallows-max-depth");
            if (shallowsDepthText is not null)
                ocean.oceanShallowsMaxDepthM = ParseOceanFloat("--ocean-shallows-max-depth", shallowsDepthText, 1f, 100f);
            string? waveAoText = GetOceanOptionValue(args, "--ocean-wave-ao");
            if (waveAoText is not null)
                ocean.oceanSpectrumWaveAo = ParseOceanFloat("--ocean-wave-ao", waveAoText, 0f, 1f);
            string? cloudShadowText = GetOceanOptionValue(args, "--ocean-cloud-shadow");
            if (cloudShadowText is not null)
                ocean.oceanSpectrumCloudShadow = ParseOceanFloat("--ocean-cloud-shadow", cloudShadowText, 0f, 1f);

            // Reflection block: --ocean-reflection on|off (or --no-ocean-reflection)
            // is the A/B switch; gain 0..2, deep colour rgb in 0..1, sun highlight 0..4.
            string? reflectionText = GetOceanOptionValue(args, "--ocean-reflection");
            if (reflectionText is not null)
                ocean.oceanReflectionEnabled = ParseOceanToggle("--ocean-reflection", reflectionText);
            if (HasFlag(args, "--no-ocean-reflection")) ocean.oceanReflectionEnabled = false;

            string? reflectionGainText = GetOceanOptionValue(args, "--ocean-reflection-gain");
            if (reflectionGainText is not null)
                ocean.oceanReflectionGain = ParseOceanFloat("--ocean-reflection-gain", reflectionGainText, 0f, 2f);

            string? fresnelCapText = GetOceanOptionValue(args, "--ocean-fresnel-cap");
            if (fresnelCapText is not null)
                ocean.oceanFresnelCap = ParseOceanFloat("--ocean-fresnel-cap", fresnelCapText, 0.1f, 1f);
            string? reflRoughText = GetOceanOptionValue(args, "--ocean-reflection-roughness");
            if (reflRoughText is not null)
                ocean.oceanReflectionRoughness = ParseOceanFloat("--ocean-reflection-roughness", reflRoughText, 0f, 1f);

            // SDF-depth screen-space reflection: on/off switch, hit strength and ray length.
            string? ssrText = GetOceanOptionValue(args, "--ocean-ssr");
            if (ssrText is not null) ocean.oceanSsrEnabled = ParseOceanToggle("--ocean-ssr", ssrText);
            if (HasFlag(args, "--no-ocean-ssr")) ocean.oceanSsrEnabled = false;
            string? ssrStrengthText = GetOceanOptionValue(args, "--ocean-ssr-strength");
            if (ssrStrengthText is not null)
                ocean.oceanSsrStrength = ParseOceanFloat("--ocean-ssr-strength", ssrStrengthText, 0f, 1f);
            string? ssrMaxDistanceText = GetOceanOptionValue(args, "--ocean-ssr-max-distance");
            if (ssrMaxDistanceText is not null)
                ocean.oceanSsrMaxDistanceM = ParseOceanFloat("--ocean-ssr-max-distance", ssrMaxDistanceText, 10f, 2000f);

            string? deepColorText = GetOceanOptionValue(args, "--ocean-deep-color");
            if (deepColorText is not null)
            {
                string[] parts = deepColorText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length != 3 && parts.Length != 4)
                    throw new ArgumentException($"--ocean-deep-color expects r,g,b (optionally a), got '{deepColorText}'.");
                float[] components = new float[3];
                for (int c = 0; c < 3; c++)
                {
                    if (!float.TryParse(parts[c], NumberStyles.Float, CultureInfo.InvariantCulture, out components[c]) ||
                        !float.IsFinite(components[c]))
                        throw new ArgumentException($"--ocean-deep-color expects numbers, got '{deepColorText}'.");
                    // The Beer-Lambert scatter colour is multiplied by the light term;
                    // linear scatter values above 1 are legitimate for bright/midday looks.
                    components[c] = System.Math.Clamp(components[c], 0f, 4f);
                }
                ocean.oceanDeepColor = new float4(components[0], components[1], components[2], 1f);
            }

            string? sunHighlightText = GetOceanOptionValue(args, "--ocean-sun-highlight-strength");
            if (sunHighlightText is not null)
                ocean.oceanSunHighlightStrength = ParseOceanFloat(
                    "--ocean-sun-highlight-strength", sunHighlightText, 0f, 4f);

            // Ocean debug view switch (views 1..6).
            string? oceanDebugText = GetOceanOptionValue(args, "--ocean-debug");
            if (oceanDebugText is not null)
            {
                if (!int.TryParse(oceanDebugText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int oceanDebugView))
            throw new ArgumentException($"--ocean-debug expects an integer 0..8 for the rebuilt ocean, got '{oceanDebugText}'.");
            RenderPipeline.OceanDebugView = System.Math.Clamp(oceanDebugView, 0, 8);
            }

            // --ocean-time pins the ocean clock and the sea-state gust; the static is
            // per-invocation (reset at the top of ApplyTestRenderOptions).
            string? oceanTimeText = GetOceanOptionValue(args, "--ocean-time");
            if (oceanTimeText is not null)
            {
                if (!float.TryParse(oceanTimeText, NumberStyles.Float, CultureInfo.InvariantCulture, out float oceanTimePin) ||
                    !float.IsFinite(oceanTimePin) || oceanTimePin < 0f)
                    throw new ArgumentException($"--ocean-time expects a finite number >= 0, got '{oceanTimeText}'.");
                RenderPipeline.OceanTimeOverride = oceanTimePin;
            }

            // validates --ocean-scene (throws for a missing/unknown value); the actual
            // scene transform is applied by OceanScenes.Apply before the world is bound.
            string sceneName = OceanScenes.ActiveName(args);

            // sea-state coupling fields.
            string? seaStateText = GetOceanOptionValue(args, "--ocean-sea-state");
            if (seaStateText is not null)
            {
                ocean.oceanSeaState = seaStateText.Trim().ToLowerInvariant() switch
                {
                    "auto" => OceanSeaStateMode.Auto,
                    "off" => OceanSeaStateMode.Off,
                    _ => throw new ArgumentException($"--ocean-sea-state expects auto or off, got '{seaStateText}'."),
                };
            }
            string? windSpeedText = GetOceanOptionValue(args, "--ocean-wind-speed");
            if (windSpeedText is not null)
                ocean.oceanWindSpeed = ParseOceanFloat("--ocean-wind-speed", windSpeedText, -1f, 40f);
            string? gustStrengthText = GetOceanOptionValue(args, "--ocean-gust-strength");
            if (gustStrengthText is not null)
                ocean.oceanGustStrength = ParseOceanFloat("--ocean-gust-strength", gustStrengthText, 0f, 1f);
            string? gustRateText = GetOceanOptionValue(args, "--ocean-gust-rate");
            if (gustRateText is not null)
                ocean.oceanGustRate = ParseOceanFloat("--ocean-gust-rate", gustRateText, 0.01f, 0.5f);
            string? foamCoverageText = GetOceanOptionValue(args, "--ocean-foam-coverage");
            if (foamCoverageText is not null)
                ocean.oceanFoamCoverage = ParseOceanFloat("--ocean-foam-coverage", foamCoverageText, -1f, 1f);
            string? foamCoverageCurveText = GetOceanOptionValue(args, "--ocean-foam-coverage-curve");
            if (foamCoverageCurveText is not null)
            {
                if (!Curve.TryParse(foamCoverageCurveText, out Curve? foamCoverageCurve) || foamCoverageCurve is null)
                    throw new ArgumentException("--ocean-foam-coverage-curve expects Curve.Parse text, e.g. (Curve:Clamp:Clamp:0,0,1,1,0,0,None;1,1,1,1,0,0,None).");
                ocean.oceanFoamCoverageCurve = foamCoverageCurve;
            }

            // Shoreline block: depth testing is always on; shallow tint and soft waterline.
            string? shallowTintText = GetOceanOptionValue(args, "--ocean-shallow-tint");
            if (shallowTintText is not null)
                ocean.oceanShallowTint = ParseOceanFloat("--ocean-shallow-tint", shallowTintText, 0f, 1f);
            string? shallowDepthText = GetOceanOptionValue(args, "--ocean-shallow-depth");
            if (shallowDepthText is not null)
                ocean.oceanShallowDepthM = ParseOceanFloat("--ocean-shallow-depth", shallowDepthText, 0.1f, 50f);
            string? shallowColorText = GetOceanOptionValue(args, "--ocean-shallow-color");
            if (shallowColorText is not null)
            {
                float3 shallowRgb = ParseOceanVector3("--ocean-shallow-color", shallowColorText, 0f, 1f);
                ocean.oceanShallowColor = new float4(shallowRgb.x, shallowRgb.y, shallowRgb.z, 1f);
            }
            string? shoreFadeText = GetOceanOptionValue(args, "--ocean-shore-fade");
            if (shoreFadeText is not null)
                ocean.oceanShoreFadeM = ParseOceanFloat("--ocean-shore-fade", shoreFadeText, 0f, 5f);

            // Water optics block: Beer-Lambert is always on; absorption/scattering/path are
            // the only tuning knobs and the single deep scatter colour is --ocean-deep-color.
            string? absorptionText = GetOceanOptionValue(args, "--ocean-water-absorption");
            if (absorptionText is not null)
                ocean.oceanWaterAbsorption = ParseOceanVector3("--ocean-water-absorption", absorptionText, 0f, 20f);
            string? scatteringText = GetOceanOptionValue(args, "--ocean-water-scattering");
            if (scatteringText is not null)
                ocean.oceanWaterScattering = ParseOceanVector3("--ocean-water-scattering", scatteringText, 0f, 20f);
            string? waterMaxPathText = GetOceanOptionValue(args, "--ocean-water-max-path");
            if (waterMaxPathText is not null)
                ocean.oceanWaterMaxPathM = ParseOceanFloat("--ocean-water-max-path", waterMaxPathText, 1f, 400f);
            string? sssStrengthText = GetOceanOptionValue(args, "--ocean-sss-strength");
            if (sssStrengthText is not null)
                ocean.oceanSssStrength = ParseOceanFloat("--ocean-sss-strength", sssStrengthText, 0f, 0.5f);
            string? sssTintText = GetOceanOptionValue(args, "--ocean-sss-tint");
            if (sssTintText is not null)
                ocean.oceanSssTint = new float4(ParseOceanVector3("--ocean-sss-tint", sssTintText, 0f, 4f), 1f);
            string? sssBaseText = GetOceanOptionValue(args, "--ocean-sss-base");
            if (sssBaseText is not null)
                ocean.oceanSssBase = ParseOceanFloat("--ocean-sss-base", sssBaseText, 0f, 4f);
            string? sssSunText = GetOceanOptionValue(args, "--ocean-sss-sun");
            if (sssSunText is not null)
                ocean.oceanSssSun = ParseOceanFloat("--ocean-sss-sun", sssSunText, 0f, 10f);
            string? sssFalloffText = GetOceanOptionValue(args, "--ocean-sss-sun-falloff");
            if (sssFalloffText is not null)
                ocean.oceanSssSunFallOff = ParseOceanFloat("--ocean-sss-sun-falloff", sssFalloffText, 1f, 16f);

            // Validation-only measurement aid: --ocean-depth-far <m> sets the active
            // camera's far clip for a depth-band capture. debug2 stores depth as 8-bit
            // G/B over (far - near): at far 10000 that quantises to 39 m/LSB and the 1-4 /
            // 4-16 m bands cannot be measured at all. Band captures use a closer far clip;
            // normal captures keep the default far clip.
            string? depthFarText = GetOceanOptionValue(args, "--ocean-depth-far");
            if (depthFarText is not null)
            {
                float depthFar = ParseOceanFloat("--ocean-depth-far", depthFarText, 1f, 10000f);
                Camera? depthCamera = FindFirstCamera();
                if (depthCamera is not null) depthCamera.farClip = depthFar;
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "depth-far: {0:F0} m (validation-only band capture; camera farClip override)", depthFar));
            }

            // Crest foam block: master 0..1 (--no-ocean-foam alias), threshold +
            // softness, crest/slope band, patch/detail noise scales and detail strength.
            string? foamText = GetOceanOptionValue(args, "--ocean-foam");
            if (foamText is not null)
                ocean.oceanFoam = ParseOceanFloat("--ocean-foam", foamText, 0f, 1f);
            if (HasFlag(args, "--no-ocean-foam")) ocean.oceanFoam = 0f;
            string? foamThresholdText = GetOceanOptionValue(args, "--ocean-foam-threshold");
            if (foamThresholdText is not null)
                ocean.oceanFoamThreshold = ParseOceanFloat("--ocean-foam-threshold", foamThresholdText, 0f, 1f);
            string? foamSoftnessText = GetOceanOptionValue(args, "--ocean-foam-softness");
            if (foamSoftnessText is not null)
                ocean.oceanFoamSoftness = ParseOceanFloat("--ocean-foam-softness", foamSoftnessText, 0.01f, 1f);
            string? foamCrestStartText = GetOceanOptionValue(args, "--ocean-foam-crest-start");
            if (foamCrestStartText is not null)
                ocean.oceanFoamCrestStart = ParseOceanFloat("--ocean-foam-crest-start", foamCrestStartText, 0f, 2f);
            string? foamCrestSpanText = GetOceanOptionValue(args, "--ocean-foam-crest-span");
            if (foamCrestSpanText is not null)
                ocean.oceanFoamCrestSpan = ParseOceanFloat("--ocean-foam-crest-span", foamCrestSpanText, 0.05f, 3f);
            string? foamSlopeStartText = GetOceanOptionValue(args, "--ocean-foam-slope-start");
            if (foamSlopeStartText is not null)
                ocean.oceanFoamSlopeStart = ParseOceanFloat("--ocean-foam-slope-start", foamSlopeStartText, 0f, 2f);
            string? foamSlopeFullText = GetOceanOptionValue(args, "--ocean-foam-slope-full");
            if (foamSlopeFullText is not null)
                ocean.oceanFoamSlopeFull = ParseOceanFloat("--ocean-foam-slope-full", foamSlopeFullText, 0.05f, 3f);
            string? foamPatchScaleText = GetOceanOptionValue(args, "--ocean-foam-patch-scale");
            if (foamPatchScaleText is not null)
                ocean.oceanFoamPatchScaleM = ParseOceanFloat("--ocean-foam-patch-scale", foamPatchScaleText, 5f, 200f);
            string? foamDetailScaleText = GetOceanOptionValue(args, "--ocean-foam-detail-scale");
            if (foamDetailScaleText is not null)
                ocean.oceanFoamDetailScaleM = ParseOceanFloat("--ocean-foam-detail-scale", foamDetailScaleText, 0.5f, 30f);
            string? foamDetailStrengthText = GetOceanOptionValue(args, "--ocean-foam-detail-strength");
            if (foamDetailStrengthText is not null)
                ocean.oceanFoamDetailStrength = ParseOceanFloat("--ocean-foam-detail-strength", foamDetailStrengthText, 0f, 1f);
            string? foamWindStretchText = GetOceanOptionValue(args, "--ocean-foam-wind-stretch");
            if (foamWindStretchText is not null)
                ocean.oceanFoamWindStretch = ParseOceanFloat("--ocean-foam-wind-stretch", foamWindStretchText, 1f, 8f);
            string? foamBubblesText = GetOceanOptionValue(args, "--ocean-foam-bubbles");
            if (foamBubblesText is not null)
                ocean.oceanFoamBubbles = ParseOceanFloat("--ocean-foam-bubbles", foamBubblesText, 0f, 1f);
            string? foamResidualText = GetOceanOptionValue(args, "--ocean-foam-residual");
            if (foamResidualText is not null)
                ocean.oceanFoamResidual = ParseOceanFloat("--ocean-foam-residual", foamResidualText, 0f, 1f);
            string? foamCapScaleText = GetOceanOptionValue(args, "--ocean-foam-cap-scale");
            if (foamCapScaleText is not null)
                ocean.oceanFoamCapScaleM = ParseOceanFloat("--ocean-foam-cap-scale", foamCapScaleText, 1f, 20f);
            string? shoreFoamText = GetOceanOptionValue(args, "--ocean-shore-foam")
                ?? GetOceanOptionValue(args, "--ocean-contact-foam");
            if (shoreFoamText is not null)
                ocean.oceanShoreFoam = ParseOceanFloat("--ocean-shore-foam", shoreFoamText, 0f, 1f);
            string? foamShoreDepthText = GetOceanOptionValue(args, "--ocean-foam-shore-depth")
                ?? GetOceanOptionValue(args, "--ocean-contact-reach");
            if (foamShoreDepthText is not null)
                ocean.oceanFoamShoreDepthM = ParseOceanFloat("--ocean-foam-shore-depth", foamShoreDepthText, 0.2f, 10f);
            // Unified Crest Foam persistence controls: how quickly history fades and how
            // strongly it drifts with the wind. The old opt-in state flags above are retired.
            string? foamFadeText = GetOceanOptionValue(args, "--ocean-foam-fade");
            if (foamFadeText is not null)
                ocean.oceanFoamFadePerS = ParseOceanFloat("--ocean-foam-fade", foamFadeText, 0.05f, 4f);
            string? foamDriftText = GetOceanOptionValue(args, "--ocean-foam-drift");
            if (foamDriftText is not null)
                ocean.oceanFoamDrift = ParseOceanFloat("--ocean-foam-drift", foamDriftText, 0f, 4f);

            // Sun glitter block: enabled switch (alias --ocean-glitter), strength and clamp.
            string? sunGlitterText = GetOceanOptionValue(args, "--ocean-sun-glitter");
            if (sunGlitterText is null) sunGlitterText = GetOceanOptionValue(args, "--ocean-glitter");
            if (sunGlitterText is not null)
                ocean.oceanSunGlitterEnabled = ParseOceanToggle("--ocean-sun-glitter", sunGlitterText);
            if (HasFlag(args, "--no-ocean-sun-glitter") || HasFlag(args, "--no-ocean-glitter"))
                ocean.oceanSunGlitterEnabled = false;
            string? sunGlitterStrengthText = GetOceanOptionValue(args, "--ocean-sun-glitter-strength");
            if (sunGlitterStrengthText is not null)
                ocean.oceanSunGlitterStrength = ParseOceanFloat("--ocean-sun-glitter-strength", sunGlitterStrengthText, 0f, 4f);
            string? sunGlitterClampText = GetOceanOptionValue(args, "--ocean-sun-glitter-clamp");
            if (sunGlitterClampText is not null)
                ocean.oceanSunGlitterClamp = ParseOceanFloat("--ocean-sun-glitter-clamp", sunGlitterClampText, 1f, 256f);
            string? windRoughText = GetOceanOptionValue(args, "--ocean-wind-roughness");
            if (windRoughText is not null)
                ocean.oceanWindRoughness = ParseOceanFloat("--ocean-wind-roughness", windRoughText, 0f, 1f);

            string timeEcho = RenderPipeline.OceanTimeOverride.HasValue
                ? RenderPipeline.OceanTimeOverride.Value.ToString("F3", CultureInfo.InvariantCulture)
                : "auto";
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "ocean: enabled={0} quality={1} level={2:F2} seed={3} timeScale={4:F3} waveScale={5:F3} waveHeight={6:F3} windDirectionDeg={7:F1} windSpeed={8:F1} reflection={9} reflectionGain={10:F3} deepColor={11:F3},{12:F3},{13:F3} sunHighlight={14:F3} scene={15} debug={16} time={17} shore={18} shallow={19:F2} shallowDepth={20:F1} shallowColor={21:F3},{22:F3},{23:F3} shoreFade={24:F2} abs={25:F3},{26:F3},{27:F3} scat={28:F3},{29:F3},{30:F3} maxPath={31:F0} foam={32:F2} thr={33:F2} soft={34:F2} crest={35:F2}..{36:F2} slope={37:F2}..{38:F2} patch={39:F0} detail={40:F1} detailStrength={41:F2} windStretch={42:F2} bubbles={43:F2} shoreFoam={44:F2} shoreDepth={45:F1} sunGlitter={46} strength={47:F2} clamp={48:F0} windRoughness={49:F2} fresnelCap={50:F2} reflRough={51:F2} sss={52:F2} ssr={53} ssrStrength={54:F2} ssrMaxDist={55:F0} foamResidual={56:F2} foamFade={57:F2} foamDrift={58:F2} sssTint={59:F3},{60:F3},{61:F3} sssBase={62:F2} sssSun={63:F2} sssFalloff={64:F2} foamCap={65:F1}",
                ocean.oceanEnabled ? "true" : "false", ocean.oceanQuality, ocean.oceanLevel,
                ocean.oceanSeed, ocean.oceanTimeScale, ocean.oceanWaveScale,
                ocean.oceanWaveHeight, ocean.oceanWindDirectionDeg, ocean.oceanWindSpeed,
                ocean.oceanReflectionEnabled ? "on" : "off", ocean.oceanReflectionGain,
                ocean.oceanDeepColor.x, ocean.oceanDeepColor.y, ocean.oceanDeepColor.z,
                ocean.oceanSunHighlightStrength, sceneName, RenderPipeline.OceanDebugView, timeEcho,
                "always", ocean.oceanShallowTint, ocean.oceanShallowDepthM,
                ocean.oceanShallowColor.x, ocean.oceanShallowColor.y, ocean.oceanShallowColor.z,
                ocean.oceanShoreFadeM,
                ocean.oceanWaterAbsorption.x, ocean.oceanWaterAbsorption.y, ocean.oceanWaterAbsorption.z,
                ocean.oceanWaterScattering.x, ocean.oceanWaterScattering.y, ocean.oceanWaterScattering.z,
                ocean.oceanWaterMaxPathM,
                ocean.oceanFoam, ocean.oceanFoamThreshold, ocean.oceanFoamSoftness,
                ocean.oceanFoamCrestStart, ocean.oceanFoamCrestSpan,
                ocean.oceanFoamSlopeStart, ocean.oceanFoamSlopeFull,
                ocean.oceanFoamPatchScaleM, ocean.oceanFoamDetailScaleM, ocean.oceanFoamDetailStrength,
                ocean.oceanFoamWindStretch, ocean.oceanFoamBubbles, ocean.oceanShoreFoam, ocean.oceanFoamShoreDepthM,
                ocean.oceanSunGlitterEnabled ? "on" : "off", ocean.oceanSunGlitterStrength, ocean.oceanSunGlitterClamp,
                ocean.oceanWindRoughness, ocean.oceanFresnelCap, ocean.oceanReflectionRoughness, ocean.oceanSssStrength,
                ocean.oceanSsrEnabled ? "on" : "off", ocean.oceanSsrStrength, ocean.oceanSsrMaxDistanceM,
                ocean.oceanFoamResidual,
                ocean.oceanFoamFadePerS, ocean.oceanFoamDrift,
                ocean.oceanSssTint.x, ocean.oceanSssTint.y, ocean.oceanSssTint.z,
                ocean.oceanSssBase, ocean.oceanSssSun, ocean.oceanSssSunFallOff,
                ocean.oceanFoamCapScaleM));

            // Evaluated sea-state block (at --ocean-time if pinned, otherwise t = 0), on its own
            // ocean: line. Auto prints the gusted U10 and amplitude scale; Off shows the manual wind.
            OceanSeaState seaStateEcho = OceanSeaState.Evaluate(ocean, env, RenderPipeline.OceanTimeOverride ?? 0f);
            float remappedFoamCoverage = OceanCurves.EvaluateCoverage(
                ocean.oceanFoamCoverageCurve, seaStateEcho.EffectiveFoamCoverage);
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "ocean: seastate={0} u10={1:F2} windDir={2:F1} amp={3:F3} foam={4:F3} gust={5:F3} foamTarget={6:F3} foamRemap={7:F3}",
                ocean.oceanSeaState == OceanSeaStateMode.Off ? "off" : "auto",
                seaStateEcho.U10, seaStateEcho.WindDirDeg, seaStateEcho.AmplitudeScale,
                seaStateEcho.FoamCoverage, seaStateEcho.Gust, seaStateEcho.EffectiveFoamCoverage,
                remappedFoamCoverage));

            string modelEcho = ocean.oceanSpectrumModel switch
            {
                OceanSpectrumModel.PiersonMoskowitz => "pm",
                OceanSpectrumModel.Phillips => "phillips",
                _ => "jonswap",
            };
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "ocean-spectrum: model={0} preset={1} windSpeed={2:F1} fetch={3:F0} swell={4:F2}/{5:F1}s/{6:F1}deg/{7:F1}deg chop={8:F2} fold={9:F2}/{10:F2} foldFoam={11:F2} gains={12:F2}/{13:F2}/{14:F2}/{15:F2} alignment={16:F2} turbulence={17:F2} lod={18:F2} shallows={19:F2}/{20:F0}m ao={21:F2} cloud={22:F2}",
                modelEcho, presetEcho, ocean.oceanWindSpeed, ocean.oceanFetchM,
                ocean.oceanSwellHeightM, ocean.oceanSwellPeriodS, ocean.oceanSwellDirectionDeg,
                ocean.oceanSwellSpreadDeg, ocean.oceanSpectrumChop, ocean.oceanSpectrumFoldStart,
                ocean.oceanSpectrumFoldSoftness, ocean.oceanSpectrumFoldFoam,
                ocean.oceanSpectrumGainSwell, ocean.oceanSpectrumGainWind,
                ocean.oceanSpectrumGainRipple, ocean.oceanSpectrumGainDetail,
                ocean.oceanSpectrumAlignment, ocean.oceanSpectrumTurbulence, ocean.oceanSpectrumLodBias,
                ocean.oceanShallowWaveAttenuation, ocean.oceanShallowsMaxDepthM,
                ocean.oceanSpectrumWaveAo, ocean.oceanSpectrumCloudShadow));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "ocean-spectrum-scales: horizontal={0:F2} wavelength={1:F2}/{2:F2}/{3:F2}/{4:F2}/{5:F2}/{6:F2} width={7:F2}/{8:F2}/{9:F2}/{10:F2}/{11:F2}/{12:F2} amplitudeCurve={13} wavelengthCurve={14}",
                ocean.oceanSpectrumHorizontalScale,
                ocean.oceanSpectrumWavelengthScale0, ocean.oceanSpectrumWavelengthScale1,
                ocean.oceanSpectrumWavelengthScale2, ocean.oceanSpectrumWavelengthScale3,
                ocean.oceanSpectrumWavelengthScale4, ocean.oceanSpectrumWavelengthScale5,
                ocean.oceanSpectrumWidthScale0, ocean.oceanSpectrumWidthScale1,
                ocean.oceanSpectrumWidthScale2, ocean.oceanSpectrumWidthScale3,
                ocean.oceanSpectrumWidthScale4, ocean.oceanSpectrumWidthScale5,
                ocean.oceanSpectrumAmplitudeCurve?.ToString() ?? string.Empty,
                ocean.oceanSpectrumWavelengthCurve?.ToString() ?? string.Empty));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "ocean-foam-coverage: curve={0}",
                ocean.oceanFoamCoverageCurve?.ToString() ?? string.Empty));
        }

        /// <summary>Parses an on/off token for an ocean switch flag.</summary>
        private static bool ParseOceanToggle(string flag, string text)
        {
            return text.Trim().ToLowerInvariant() switch
            {
                "on" or "true" or "1" or "yes" => true,
                "off" or "false" or "0" or "no" => false,
                _ => throw new ArgumentException($"{flag} expects on or off, got '{text}'."),
            };
        }

        /// <summary>
        /// Parses a comma-separated r,g,b ocean tuple (docs 06/10). A malformed, non-finite
        /// or wrong-arity value throws; each channel is clamped to [min, max].
        /// </summary>
        private static float3 ParseOceanVector3(string flag, string text, float min, float max)
        {
            string[] parts = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length != 3)
                throw new ArgumentException($"{flag} expects r,g,b, got '{text}'.");
            float[] values = new float[3];
            for (int c = 0; c < 3; c++)
            {
                if (!float.TryParse(parts[c], NumberStyles.Float, CultureInfo.InvariantCulture, out values[c]) ||
                    !float.IsFinite(values[c]))
                    throw new ArgumentException($"{flag} expects numbers, got '{text}'.");
                values[c] = System.Math.Clamp(values[c], min, max);
            }
            return new float3(values[0], values[1], values[2]);
        }

        /// <summary>Parses a comma-separated x,y ocean pair, clamped to [min, max].</summary>
        private static float2 ParseOceanVector2(string flag, string text, float min, float max)
        {
            string[] parts = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length != 2)
                throw new ArgumentException($"{flag} expects x,z, got '{text}'.");
            float[] values = new float[2];
            for (int c = 0; c < 2; c++)
            {
                if (!float.TryParse(parts[c], NumberStyles.Float, CultureInfo.InvariantCulture, out values[c]) ||
                    !float.IsFinite(values[c]))
                    throw new ArgumentException($"{flag} expects numbers, got '{text}'.");
                values[c] = System.Math.Clamp(values[c], min, max);
            }
            return new float2(values[0], values[1]);
        }

        /// <summary>Parses a clamped ocean float flag; a malformed or non-finite number throws.</summary>
        private static float ParseOceanFloat(string flag, string text, float min, float max)
        {
            if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ||
                !float.IsFinite(value))
                throw new ArgumentException($"{flag} expects a number, got '{text}'.");
            return System.Math.Clamp(value, min, max);
        }

        /// <summary>Reads an ocean option as either "--flag value" or "--flag=value"; null when absent.</summary>
        private static string? GetOceanOptionValue(string[] args, string flag)
        {
            string equalsPrefix = flag + "=";
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Equals(flag, StringComparison.Ordinal))
                {
                    if (i + 1 >= args.Length)
                        throw new ArgumentException($"{flag} expects a value.");
                    return args[i + 1];
                }
                if (args[i].StartsWith(equalsPrefix, StringComparison.Ordinal))
                    return args[i].Substring(equalsPrefix.Length);
            }
            return null;
        }

        /// <summary>
        /// Per-layer numeric cloud flags: CLI suffix, CloudSettings field suffix
        /// (cloud{layer}{Field}) and the editor's [Range] bounds, which the CLI clamps to.
        /// </summary>
        private static readonly (string Flag, string Field, float Min, float Max)[] CloudLayerFloatFlags =
        [
            ("coverage", "Coverage", 0f, 1f),
            ("density", "Density", 0f, 3f),
            ("altitude", "BaseAltitude", 0f, 20f),
            ("thickness", "Thickness", 0.2f, 12f),
            ("scale", "Scale", 2f, 120f),
            ("detail-scale", "DetailScale", 0.5f, 20f),
            ("speed", "Speed", 0f, 10f),
            ("anisotropy", "Anisotropy", 1f, 24f),
            ("erosion", "Erosion", 0f, 1f),
            ("warp", "Warp", 0f, 1f),
            ("lighting", "Lighting", 0f, 1f),
            ("anvil", "Anvil", 0f, 1f),
            ("seed", "Seed", -100f, 100f),
        ];

        private static void SetCloudLayerKind(CloudSettings clouds, int layer, CloudLayerKind kind)
        {
            switch (layer)
            {
                case 0: clouds.cloud0Kind = kind; break;
                case 1: clouds.cloud1Kind = kind; break;
                case 2: clouds.cloud2Kind = kind; break;
                case 3: clouds.cloud3Kind = kind; break;
                default: throw new ArgumentOutOfRangeException(nameof(layer));
            }
        }

        private static void SetCloudLayerEnabled(CloudSettings clouds, int layer, bool enabled)
        {
            switch (layer)
            {
                case 0: clouds.cloud0Enabled = enabled; break;
                case 1: clouds.cloud1Enabled = enabled; break;
                case 2: clouds.cloud2Enabled = enabled; break;
                case 3: clouds.cloud3Enabled = enabled; break;
                default: throw new ArgumentOutOfRangeException(nameof(layer));
            }
        }

        /// <summary>Sets cloud{layer}{fieldSuffix} by the shared flag table above.</summary>
        private static void SetCloudLayerField(CloudSettings clouds, int layer, string fieldSuffix, object value)
        {
            string fieldName = $"cloud{layer}{fieldSuffix}";
            FieldInfo field = typeof(CloudSettings).GetField(fieldName, BindingFlags.Public | BindingFlags.Instance)
                ?? throw new InvalidOperationException($"CloudSettings has no field {fieldName}.");
            field.SetValue(clouds, value);
        }

        internal static void ApplyTestRenderOptions(string[] args)
        {
            // the --ocean-debug and --ocean-time per-invocation overrides reset
            // with the rest; a prior shot's pin must not leak into the next capture.
            RenderPipeline.OceanDebugView = 0;
            RenderPipeline.OceanTimeOverride = null;
            // --ocean-fluid-diagnostics is per-invocation too; OceanFluidCli.Apply sets it
            // again below only when the flag is present.
            RenderPipeline.OceanFluidDiagnostics = false;
            // the checkerboard override is per-invocation too. Without this reset,
            // a previous --checkerboard or --no-checkerboard would leak into the next
            // command in the same process (bench/gputimings now share the override).
            RenderPipeline.CheckerboardOverride = null;
            // the colour readback mode override is per-invocation too; reset so a
            // previous --readback cannot leak into the next command in the same process.
            RenderPipeline.AsyncReadbackOverride = null;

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

            // The cloud AO override is per-invocation (a previous --cloud-ao must not leak
            // into a later capture in the same process).
            RenderPipeline.CloudAoOverride = null;
            RenderPipeline.CloudAerialOverride = null;
            RenderPipeline.CloudShapeV2Override = null;
            RenderPipeline.CloudLayerUnionOverride = null;
            // clip/depth/k/cap/legacy overrides are per-invocation as well.
            RenderPipeline.CloudTemporalClipOverride = null;
            RenderPipeline.CloudTemporalDepthOverride = null;
            RenderPipeline.CloudTemporalDepthToleranceOverride = null;
            RenderPipeline.CloudTemporalDepthWeightOverride = null;
            RenderPipeline.CloudTemporalClipKOverride = null;
            RenderPipeline.CloudHistoryWeightCapOverride = null;
            RenderPipeline.CloudSkyLegacyOverride = null;
            // cloud trace resolution scale is per-invocation too.
            RenderPipeline.CloudResolutionScaleOverride = null;
            // atmosphere LUT cadence override is per-invocation as well.
            RenderPipeline.AtmosphereLutCadenceOverride = null;
            ApplySkyAndCloudOptions(args);
            // validation-only aerial A/B, applied AFTER the sky preset so it wins.
            ApplyAtmosphereAerialOptions(args);
            ApplyOceanOptions(args);
            OceanFluidCli.Apply(WorldManager.CurrentWorld, args);
            FluidCli.Apply(WorldManager.CurrentWorld, args);
            // A positive --checkerboard on|off override for an
            // editor-like capture. CheckerboardOverride also wins over --fixed-frame's
            // DeterministicCapture = true (see CheckerboardRenderingEnabled), so a look
            // capture can run the real checkerboard path deterministically.
            // --no-checkerboard is the negative alias shared by shot, bench and
            // gputimings. It sets an explicit off override, so a benchmark can turn the
            // editor default off without pretending to be a deterministic capture.
            // Combining it with --checkerboard is rejected rather than silently resolved.
            string? checkerboardText = GetOptionalString(args, "--checkerboard");
            if (HasFlag(args, "--no-checkerboard") && checkerboardText is not null)
                throw new ArgumentException("--no-checkerboard and --checkerboard are mutually exclusive.");
            if (HasFlag(args, "--no-checkerboard"))
                RenderPipeline.CheckerboardOverride = false;
            else if (checkerboardText is not null)
                RenderPipeline.CheckerboardOverride = ParseOceanToggle("--checkerboard", checkerboardText);

            // --readback sync|async selects the colour readback path for the
            // embedded editor live loop and bench/gputimings (offline/deterministic captures
            // always stay synchronous). It is a per-invocation override; the compiled default
            // applies when the flag and DIVISION_READBACK are absent.
            string? readbackText = GetOptionalString(args, "--readback");
            if (readbackText is null && HasFlag(args, "--readback"))
                throw new ArgumentException("--readback expects sync or async.");
            if (readbackText is not null)
            {
                switch (readbackText.Trim().ToLowerInvariant())
                {
                    case "async": case "on": case "1": RenderPipeline.AsyncReadbackOverride = true; break;
                    case "sync": case "off": case "0": RenderPipeline.AsyncReadbackOverride = false; break;
                    default: throw new ArgumentException($"--readback expects sync or async (got '{readbackText}').");
                }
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
            // --ocean-debug reads linearly through the resolve's channel 3
            // (saturate(baseColor), no ACES) so Fresnel/depth masks are not tonemapped.
            if (RenderPipeline.OceanDebugView != 0) RenderPipeline.DenoiseChannelDebug = 3;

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

            // Standalone bloom override: --bloom (with optional intensity/threshold/knee/
            // radius/passes) enables just bloom, without --effects' blur/vignette/CA/grade.
            // It is per-run and opt-in, so deterministic fixed captures are untouched.
            if (WorldManager.CurrentWorld is not null)
            {
                bool bloomOnly = HasFlag(args, "--bloom");
                float? bloomIntensity = GetOptionalFloat(args, "--bloom-intensity");
                float? bloomThreshold = GetOptionalFloat(args, "--bloom-threshold");
                float? bloomKnee = GetOptionalFloat(args, "--bloom-knee");
                float? bloomRadius = GetOptionalFloat(args, "--bloom-radius");
                int? bloomPasses = GetOptionalInt(args, "--bloom-passes");
                if (bloomOnly || bloomIntensity is not null || bloomThreshold is not null ||
                    bloomKnee is not null || bloomRadius is not null || bloomPasses is not null)
                {
                    foreach ((uint _, PostProcessing postProcess) in WorldManager.CurrentWorld.QueryData<PostProcessing>())
                    {
                        if (bloomOnly) postProcess.enableBloom = true;
                        if (bloomIntensity is not null) postProcess.bloomIntensity = System.Math.Clamp(bloomIntensity.Value, 0f, 10f);
                        if (bloomThreshold is not null) postProcess.bloomThreshold = System.Math.Clamp(bloomThreshold.Value, 0f, 2f);
                        if (bloomKnee is not null) postProcess.bloomKnee = System.Math.Clamp(bloomKnee.Value, 0f, 1f);
                        if (bloomRadius is not null) postProcess.bloomRadius = System.Math.Clamp(bloomRadius.Value, 0f, 20f);
                        if (bloomPasses is not null) postProcess.bloomPasses = System.Math.Clamp(bloomPasses.Value, 1, 8);
                        break;
                    }
                }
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
            RenderPipeline renderPipeline = new();
            if (!renderPipeline.BindCurrentWorld())
                throw new InvalidOperationException("gateswitchtest: BindCurrentWorld failed.");

            // Warm up so the gate has real reflections to show before the switch.
            renderPipeline.RenderFixedFrames(width, height, 6, 1.0 / 60.0);
            RenderPipeline.DenoiseChannelDebug = 1;
            double before = MaxLuminance(renderPipeline.RenderFixedFrames(width, height, 2, 1.0 / 60.0));

            foreach ((uint _, Reflections reflections) in world.QueryData<Reflections>())
                reflections.hasReflections = false;
            foreach ((uint _, Refractions refractions) in world.QueryData<Refractions>())
                refractions.hasRefractions = false;

            // Re-render without any reflection/refraction rays. If the gate is correct the
            // stale targets are cleared, so their channel debug must now be black.
            double after = MaxLuminance(renderPipeline.RenderFixedFrames(width, height, 4, 1.0 / 60.0));
            RenderPipeline.DenoiseChannelDebug = 0;
            bool pass = before > 0.01 && after < 0.001;
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "gateswitchtest: reflection channel max before={0:F4}, after switch={1:F4} -> {2}",
                before, after, pass ? "PASS" : "FAIL"));
            RenderPipeline.FrameCountOverride = null;
            RenderPipeline.DeterministicCapture = false;
            SetExitCode(pass ? 0 : 1);
            return true;
        }

        private static double MaxLuminance(float4[]? pixels)
        {
            if (pixels == null) return 0.0;
            double max = 0.0;
            for (int i = 0; i < pixels.Length; i++)
            {
                float4 pixel = pixels[i];
                double lum = (pixel.x + pixel.y + pixel.z) / 3.0;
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
