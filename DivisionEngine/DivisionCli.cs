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
            // Effective state of the measured frames (post ocean full-width gate), not the pre-frame setting.
            bool checkerboard = pipeline.LastFrameCheckerboard;
            // Doc 06 P0.2: additive keys only; all existing keys/order stay intact.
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
            // Translation ghosting test hook (doc 31 follow-up): --move-per-frame is either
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
            // Doc 08: apply the optional scene preset before anything binds the world.
            OceanScenes.Apply(world, args);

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

            // Editor overlay check: the grid is normally enabled by the Environment
            // window; the CLI switch lets a headless capture verify the same pass.
            if (HasFlag(args, "--grid"))
            {
                int gridPlane = GetInt(args, "--grid-plane", 0);
                pipeline.ShowGrid((GridPlane)System.Math.Clamp(gridPlane, 0, 2));
            }

            ApplyTestRenderOptions(args);
            // Doc 06 P0.2: shot/deterministic captures always use the synchronous colour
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
                // Old worlds: fill the five round-3 fields from each layer's current kind
                // without overwriting the tuned classic fields. Fresh settings are a no-op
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

                // Doc 04 ambient-occlusion A/B switch: default on; off = the pre-04 ambient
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

                // Doc 31 cloud-shape-v2 A/B switch: default on; off = the pre-31 shape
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

                // Doc 32B shared-layer union A/B switch: default on; off = the 32A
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

                // Doc 05 cloud aerial-perspective A/B switch: default on; off = pre-05 output.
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

                // Doc 08 temporal 3x3 variance clip / mean-depth gate / legacy-kernel switches.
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

                // Doc 08 depth-gate fallback trial knobs (clamped in the value helpers).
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

                // Doc 09: cloud trace resolution scale. 1 = full-res (default, byte-identical
                // to doc 08); 0.5 traces at ceil(W*.5) x ceil(H*.5). Resolve stays full-res.
                float? cloudRes = GetOptionalFloat(args, "--cloud-res");
                if (cloudRes is not null)
                    RenderPipeline.CloudResolutionScaleOverride = cloudRes.Value;

                // Doc 12: atmosphere LUT cadence (1 = rebuild every frame; 2/4 = reuse the
                // cloud-bearing sky-view/irradiance/shadow LUTs for up to N frames).
                int? lutCadence = GetOptionalInt(args, "--lut-cadence");
                if (lutCadence is not null)
                    RenderPipeline.AtmosphereLutCadenceOverride = System.Math.Clamp(lutCadence.Value, 1, 4);
            }

            // Doc 18: screen-space sun shafts. The Environment field is the source of truth;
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
        }

        /// <summary>
        /// Doc 12: validation-only aerial-perspective A/B on the first Environment. These set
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
        /// Ocean flags accepted by the CLI (docs 01-05). Any argument starting with <c>--ocean</c>
        /// that is not one of these (or a <c>--flag=value</c> form of one) is rejected so a
        /// misspelled flag cannot silently run with the ocean off.
        /// </summary>
        private static readonly string[] OceanFlagNames =
        [
            "--ocean", "--no-ocean", "--ocean-quality", "--ocean-seed", "--ocean-level",
            "--ocean-time-scale", "--ocean-wave-scale",
            "--ocean-wave-count", "--ocean-wave-min-wavelength", "--ocean-wave-max-wavelength",
            "--ocean-wave-height", "--ocean-wind-direction-deg", "--ocean-wind-spread-deg",
            "--ocean-chop",
            "--ocean-reflection", "--no-ocean-reflection", "--ocean-reflection-gain",
            "--ocean-deep-color", "--ocean-sun-highlight-strength", "--ocean-debug",
            "--ocean-detail-strength", "--ocean-detail-scale", "--ocean-detail-octaves",
            "--no-ocean-detail",
            "--ocean-scene", "--ocean-time",
            "--ocean-sea-state", "--ocean-wind-speed", "--ocean-gust-strength",
            "--ocean-gust-rate", "--ocean-foam-coverage",
            "--ocean-shore-depth", "--no-ocean-shore-depth", "--ocean-shallow-tint",
            "--ocean-shallow-depth", "--ocean-shallow-color", "--ocean-shore-fade",
            "--ocean-water-optics", "--ocean-water-absorption", "--ocean-water-scattering",
            "--ocean-water-deep-color", "--ocean-water-max-path",
            "--ocean-horizon-blend", "--ocean-horizon-blend-start", "--ocean-horizon-blend-end",
            "--ocean-depth-far",
            "--ocean-foam", "--no-ocean-foam", "--ocean-foam-threshold", "--ocean-foam-softness",
            "--ocean-foam-crest-start", "--ocean-foam-crest-span", "--ocean-foam-slope-start",
            "--ocean-foam-slope-full", "--ocean-foam-patch-scale", "--ocean-foam-detail-scale",
            "--ocean-foam-detail-strength",
            "--ocean-sun-glitter", "--ocean-glitter", "--no-ocean-sun-glitter", "--no-ocean-glitter",
            "--ocean-sun-glitter-strength", "--ocean-sun-glitter-clamp", "--ocean-wind-roughness",
            "--ocean-sss", "--no-ocean-sss", "--ocean-sss-crest-start", "--ocean-sss-crest-span",
            "--ocean-sss-thickness", "--ocean-sss-view-power", "--ocean-sss-gain",
            "--ocean-fft", "--no-ocean-fft", "--ocean-fft-resolution", "--ocean-fft-wind-speed",
            "--ocean-fft-choppiness", "--ocean-fft-amplitude", "--ocean-fft-tile-size", "--ocean-fft-view",
            "--ocean-fft-lod-bias", "--ocean-fft-band-scale", "--ocean-fft-foam",
            "--ocean-foam-advect", "--no-ocean-foam-advect", "--ocean-foam-decay", "--ocean-foam-diffusion",
            "--ocean-foam-wind-drift", "--ocean-foam-orbital", "--ocean-foam-domain", "--ocean-foam-inject",
            "--ocean-temporal", "--no-ocean-temporal", "--ocean-temporal-strength", "--ocean-temporal-debug",
            "--ocean-sim", "--no-ocean-sim", "--ocean-sim-domain", "--ocean-sim-depth",
            "--ocean-sim-amplitude",
        ];

        /// <summary>CLI controls for the ocean settings component (docs 01-05).</summary>
        private static void ApplyOceanOptions(string[] args)
        {
            foreach (string arg in args)
            {
                if (!arg.StartsWith("--ocean", StringComparison.Ordinal) &&
                    !arg.StartsWith("--no-ocean", StringComparison.Ordinal)) continue;
                if (Array.IndexOf(OceanFlagNames, arg) >= 0) continue;
                int equals = arg.IndexOf('=');
                if (equals > 0 && arg.Substring(0, equals) != "--no-ocean" &&
                    Array.IndexOf(OceanFlagNames, arg.Substring(0, equals)) >= 0) continue;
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

            string? waveCountText = GetOceanOptionValue(args, "--ocean-wave-count");
            if (waveCountText is not null)
            {
                if (!int.TryParse(waveCountText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int waveCount))
                    throw new ArgumentException($"--ocean-wave-count expects an integer, got '{waveCountText}'.");
                ocean.oceanWaveCount = System.Math.Clamp(waveCount, 4, 16);
            }

            string? waveMinText = GetOceanOptionValue(args, "--ocean-wave-min-wavelength");
            if (waveMinText is not null)
                ocean.oceanWaveMinWavelength = ParseOceanFloat("--ocean-wave-min-wavelength", waveMinText, 0.5f, 64f);

            string? waveMaxText = GetOceanOptionValue(args, "--ocean-wave-max-wavelength");
            if (waveMaxText is not null)
                ocean.oceanWaveMaxWavelength = ParseOceanFloat("--ocean-wave-max-wavelength", waveMaxText, 8f, 512f);

            if (ocean.oceanWaveMinWavelength > ocean.oceanWaveMaxWavelength)
            {
                (ocean.oceanWaveMinWavelength, ocean.oceanWaveMaxWavelength) =
                    (ocean.oceanWaveMaxWavelength, ocean.oceanWaveMinWavelength);
                ocean.oceanWaveMinWavelength = System.Math.Clamp(ocean.oceanWaveMinWavelength, 0.5f, 64f);
                ocean.oceanWaveMaxWavelength = System.Math.Clamp(ocean.oceanWaveMaxWavelength, 8f, 512f);
            }

            string? waveHeightText = GetOceanOptionValue(args, "--ocean-wave-height");
            if (waveHeightText is not null)
                ocean.oceanWaveHeight = ParseOceanFloat("--ocean-wave-height", waveHeightText, 0f, 6f);

            string? windDirectionText = GetOceanOptionValue(args, "--ocean-wind-direction-deg");
            if (windDirectionText is not null)
                ocean.oceanWindDirectionDeg = ParseOceanFloat("--ocean-wind-direction-deg", windDirectionText, 0f, 360f);

            string? windSpreadText = GetOceanOptionValue(args, "--ocean-wind-spread-deg");
            if (windSpreadText is not null)
                ocean.oceanWindSpreadDeg = ParseOceanFloat("--ocean-wind-spread-deg", windSpreadText, 0f, 90f);

            string? chopText = GetOceanOptionValue(args, "--ocean-chop");
            if (chopText is not null)
                ocean.oceanChop = ParseOceanFloat("--ocean-chop", chopText, 0f, 1f);

            // Doc 04 reflection block: --ocean-reflection on|off (or --no-ocean-reflection)
            // is the A/B switch; gain 0..2, deep colour rgb in 0..1, sun highlight 0..4.
            string? reflectionText = GetOceanOptionValue(args, "--ocean-reflection");
            if (reflectionText is not null)
                ocean.oceanReflectionEnabled = ParseOceanToggle("--ocean-reflection", reflectionText);
            if (HasFlag(args, "--no-ocean-reflection")) ocean.oceanReflectionEnabled = false;

            string? reflectionGainText = GetOceanOptionValue(args, "--ocean-reflection-gain");
            if (reflectionGainText is not null)
                ocean.oceanReflectionGain = ParseOceanFloat("--ocean-reflection-gain", reflectionGainText, 0f, 2f);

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
                    components[c] = System.Math.Clamp(components[c], 0f, 1f);
                }
                ocean.oceanDeepColor = new float4(components[0], components[1], components[2], 1f);
            }

            string? sunHighlightText = GetOceanOptionValue(args, "--ocean-sun-highlight-strength");
            if (sunHighlightText is not null)
                ocean.oceanSunHighlightStrength = ParseOceanFloat(
                    "--ocean-sun-highlight-strength", sunHighlightText, 0f, 4f);

            // Doc 05 detail normals: strength 0..1, scale 0.25..4 and octaves 0..8.
            // --no-ocean-detail is the A/B switch and zeroes strength after the explicit parse.
            string? detailStrengthText = GetOceanOptionValue(args, "--ocean-detail-strength");
            if (detailStrengthText is not null)
                ocean.oceanDetailStrength = ParseOceanFloat("--ocean-detail-strength", detailStrengthText, 0f, 1f);

            string? detailScaleText = GetOceanOptionValue(args, "--ocean-detail-scale");
            if (detailScaleText is not null)
                ocean.oceanDetailScale = ParseOceanFloat("--ocean-detail-scale", detailScaleText, 0.25f, 4f);

            string? detailOctavesText = GetOceanOptionValue(args, "--ocean-detail-octaves");
            if (detailOctavesText is not null)
            {
                if (!int.TryParse(detailOctavesText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int detailOctaves))
                    throw new ArgumentException($"--ocean-detail-octaves expects an integer, got '{detailOctavesText}'.");
                ocean.oceanDetailOctaves = System.Math.Clamp(detailOctaves, 0, 8);
            }
            if (HasFlag(args, "--no-ocean-detail")) ocean.oceanDetailStrength = 0f;

            // Doc 04 minimal 08 section 4.5 debug switch (views 1 and 2; 08 extends it).
            string? oceanDebugText = GetOceanOptionValue(args, "--ocean-debug");
            if (oceanDebugText is not null)
            {
                if (!int.TryParse(oceanDebugText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int oceanDebugView))
                throw new ArgumentException($"--ocean-debug expects an integer 0..2 for the rebuilt ocean, got '{oceanDebugText}'.");
                RenderPipeline.OceanDebugView = System.Math.Clamp(oceanDebugView, 0, 2);
            }

            // Doc 08: --ocean-time pins the ocean clock and the sea-state gust; the static is
            // per-invocation (reset at the top of ApplyTestRenderOptions).
            string? oceanTimeText = GetOceanOptionValue(args, "--ocean-time");
            if (oceanTimeText is not null)
            {
                if (!float.TryParse(oceanTimeText, NumberStyles.Float, CultureInfo.InvariantCulture, out float oceanTimePin) ||
                    !float.IsFinite(oceanTimePin) || oceanTimePin < 0f)
                    throw new ArgumentException($"--ocean-time expects a finite number >= 0, got '{oceanTimeText}'.");
                RenderPipeline.OceanTimeOverride = oceanTimePin;
            }

            // Doc 08: validates --ocean-scene (throws for a missing/unknown value); the actual
            // scene transform is applied by OceanScenes.Apply before the world is bound.
            string sceneName = OceanScenes.ActiveName(args);

            // Doc 09: sea-state coupling fields.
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
                ocean.oceanWindSpeed = ParseOceanFloat("--ocean-wind-speed", windSpeedText, 0f, 40f);
            string? gustStrengthText = GetOceanOptionValue(args, "--ocean-gust-strength");
            if (gustStrengthText is not null)
                ocean.oceanGustStrength = ParseOceanFloat("--ocean-gust-strength", gustStrengthText, 0f, 1f);
            string? gustRateText = GetOceanOptionValue(args, "--ocean-gust-rate");
            if (gustRateText is not null)
                ocean.oceanGustRate = ParseOceanFloat("--ocean-gust-rate", gustRateText, 0.01f, 0.5f);
            string? foamCoverageText = GetOceanOptionValue(args, "--ocean-foam-coverage");
            if (foamCoverageText is not null)
                ocean.oceanFoamCoverage = ParseOceanFloat("--ocean-foam-coverage", foamCoverageText, 0f, 1f);

            // Doc 06 shoreline block: depth adoption, shallow tint and soft waterline.
            string? shoreDepthText = GetOceanOptionValue(args, "--ocean-shore-depth");
            if (shoreDepthText is not null)
                ocean.oceanShoreDepth = ParseOceanToggle("--ocean-shore-depth", shoreDepthText);
            if (HasFlag(args, "--no-ocean-shore-depth")) ocean.oceanShoreDepth = false;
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

            // Doc 10 water absorption + scattering block (the 0..1 master is the A/B).
            string? waterOpticsText = GetOceanOptionValue(args, "--ocean-water-optics");
            if (waterOpticsText is not null)
                ocean.oceanWaterOptics = ParseOceanFloat("--ocean-water-optics", waterOpticsText, 0f, 1f);
            string? absorptionText = GetOceanOptionValue(args, "--ocean-water-absorption");
            if (absorptionText is not null)
                ocean.oceanWaterAbsorption = ParseOceanVector3("--ocean-water-absorption", absorptionText, 0f, 20f);
            string? scatteringText = GetOceanOptionValue(args, "--ocean-water-scattering");
            if (scatteringText is not null)
                ocean.oceanWaterScattering = ParseOceanVector3("--ocean-water-scattering", scatteringText, 0f, 20f);
            string? waterDeepColorText = GetOceanOptionValue(args, "--ocean-water-deep-color");
            if (waterDeepColorText is not null)
            {
                float3 waterDeepRgb = ParseOceanVector3("--ocean-water-deep-color", waterDeepColorText, 0f, 4f);
                ocean.oceanWaterDeepColor = new float4(waterDeepRgb.x, waterDeepRgb.y, waterDeepRgb.z, 1f);
            }
            string? waterMaxPathText = GetOceanOptionValue(args, "--ocean-water-max-path");
            if (waterMaxPathText is not null)
                ocean.oceanWaterMaxPathM = ParseOceanFloat("--ocean-water-max-path", waterMaxPathText, 1f, 400f);

            // Phase 1A validation-only measurement aid: --ocean-depth-far <m> sets the active
            // camera's far clip for a depth-band capture. debug2 stores depth as 8-bit
            // G/B over (far - near): at far 10000 that quantises to 39 m/LSB and the 1-4 /
            // 4-16 m bands cannot be measured at all. Band captures use a closer far clip;
            // the acceptance screenshot and every look gate keep the default far 10000.
            string? depthFarText = GetOceanOptionValue(args, "--ocean-depth-far");
            if (depthFarText is not null)
            {
                float depthFar = ParseOceanFloat("--ocean-depth-far", depthFarText, 1f, 10000f);
                Camera? depthCamera = FindFirstCamera();
                if (depthCamera is not null) depthCamera.farClip = depthFar;
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "depth-far: {0:F0} m (validation-only band capture; camera farClip override)", depthFar));
            }

            // Doc 12 horizon blend (conditional in the doc; shipped default 1 because the
            // 08 seam gate failed at 6.05% outlier columns). 0 = pre-blend bytes.
            string? horizonBlendText = GetOceanOptionValue(args, "--ocean-horizon-blend");
            if (horizonBlendText is not null)
                ocean.oceanHorizonBlend = ParseOceanFloat("--ocean-horizon-blend", horizonBlendText, 0f, 1f);
            string? horizonBlendStartText = GetOceanOptionValue(args, "--ocean-horizon-blend-start");
            if (horizonBlendStartText is not null)
                ocean.oceanHorizonBlendStartM = ParseOceanFloat("--ocean-horizon-blend-start", horizonBlendStartText, 0f, 20000f);
            string? horizonBlendEndText = GetOceanOptionValue(args, "--ocean-horizon-blend-end");
            if (horizonBlendEndText is not null)
                ocean.oceanHorizonBlendEndM = ParseOceanFloat("--ocean-horizon-blend-end", horizonBlendEndText, 1f, 40000f);

            // Doc 07 crest foam block: master 0..1 (--no-ocean-foam alias), threshold +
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

            // Doc 16 sun glitter block: enabled switch (alias --ocean-glitter), strength and clamp.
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

            // Doc 11 subsurface scattering block: master 0..1 (--no-ocean-sss alias),
            // crest band, thickness proxy, view power and gain.
            string? sssText = GetOceanOptionValue(args, "--ocean-sss");
            if (sssText is not null) ocean.oceanSss = ParseOceanFloat("--ocean-sss", sssText, 0f, 1f);
            if (HasFlag(args, "--no-ocean-sss")) ocean.oceanSss = 0f;
            string? sssCrestStartText = GetOceanOptionValue(args, "--ocean-sss-crest-start");
            if (sssCrestStartText is not null)
                ocean.oceanSssCrestStartM = ParseOceanFloat("--ocean-sss-crest-start", sssCrestStartText, 0f, 2f);
            string? sssCrestSpanText = GetOceanOptionValue(args, "--ocean-sss-crest-span");
            if (sssCrestSpanText is not null)
                ocean.oceanSssCrestSpanM = ParseOceanFloat("--ocean-sss-crest-span", sssCrestSpanText, 0.05f, 3f);
            string? sssThicknessText = GetOceanOptionValue(args, "--ocean-sss-thickness");
            if (sssThicknessText is not null)
                ocean.oceanSssThicknessM = ParseOceanFloat("--ocean-sss-thickness", sssThicknessText, 0.02f, 4f);
            string? sssViewPowerText = GetOceanOptionValue(args, "--ocean-sss-view-power");
            if (sssViewPowerText is not null)
                ocean.oceanSssViewPower = ParseOceanFloat("--ocean-sss-view-power", sssViewPowerText, 0.5f, 8f);
            string? sssGainText = GetOceanOptionValue(args, "--ocean-sss-gain");
            if (sssGainText is not null)
                ocean.oceanSssGain = ParseOceanFloat("--ocean-sss-gain", sssGainText, 0f, 4f);

            // Doc 20/21: FFT spectrum, cascade LOD and the analytic fallback switch.
            string? fftText = GetOceanOptionValue(args, "--ocean-fft");
            if (fftText is not null) ocean.oceanFftEnabled = ParseOceanToggle("--ocean-fft", fftText);
            if (HasFlag(args, "--no-ocean-fft")) ocean.oceanFftEnabled = false;
            string? fftResolutionText = GetOceanOptionValue(args, "--ocean-fft-resolution");
            if (fftResolutionText is not null)
            {
                if (!int.TryParse(fftResolutionText, NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out int fftResolution) || (fftResolution != 128 && fftResolution != 256 && fftResolution != 512))
                    throw new ArgumentException("--ocean-fft-resolution expects 128, 256 or 512.");
                ocean.oceanFftResolution = fftResolution;
            }
            string? fftWindText = GetOceanOptionValue(args, "--ocean-fft-wind-speed");
            if (fftWindText is not null)
                ocean.oceanFftWindSpeed = ParseOceanFloat("--ocean-fft-wind-speed", fftWindText, 0f, 40f);
            string? fftChopText = GetOceanOptionValue(args, "--ocean-fft-choppiness");
            if (fftChopText is not null)
                ocean.oceanFftChoppiness = ParseOceanFloat("--ocean-fft-choppiness", fftChopText, 0f, 1.5f);
            string? fftAmpText = GetOceanOptionValue(args, "--ocean-fft-amplitude");
            if (fftAmpText is not null)
                ocean.oceanFftAmplitude = ParseOceanFloat("--ocean-fft-amplitude", fftAmpText, 0f, 4f);
            string? fftTileText = GetOceanOptionValue(args, "--ocean-fft-tile-size");
            if (fftTileText is not null)
                ocean.oceanFftTileSize = ParseOceanFloat("--ocean-fft-tile-size", fftTileText, 8f, 1024f);
            string? fftViewText = GetOceanOptionValue(args, "--ocean-fft-view");
            if (fftViewText is not null)
            {
                if (!int.TryParse(fftViewText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fftView))
                    throw new ArgumentException("--ocean-fft-view expects an integer 0..4.");
                ocean.oceanFftDebugView = System.Math.Clamp(fftView, 0, 4);
            }
            string? fftLodText = GetOceanOptionValue(args, "--ocean-fft-lod-bias");
            if (fftLodText is not null)
                ocean.oceanFftLodBias = ParseOceanFloat("--ocean-fft-lod-bias", fftLodText, 0.25f, 4f);
            string? fftBandText = GetOceanOptionValue(args, "--ocean-fft-band-scale");
            if (fftBandText is not null)
                ocean.oceanFftBandScale = ParseOceanFloat("--ocean-fft-band-scale", fftBandText, 0.25f, 4f);
            string? fftFoamText = GetOceanOptionValue(args, "--ocean-fft-foam");
            if (fftFoamText is not null)
                ocean.oceanFftFoamStrength = ParseOceanFloat("--ocean-fft-foam", fftFoamText, 0f, 2f);

            // Doc 15: world-space foam advection / persistence.
            string? foamAdvectText = GetOceanOptionValue(args, "--ocean-foam-advect");
            if (foamAdvectText is not null)
                ocean.oceanFoamAdvectEnabled = ParseOceanToggle("--ocean-foam-advect", foamAdvectText);
            if (HasFlag(args, "--no-ocean-foam-advect")) ocean.oceanFoamAdvectEnabled = false;
            string? foamDecayText = GetOceanOptionValue(args, "--ocean-foam-decay");
            if (foamDecayText is not null)
                ocean.oceanFoamDecaySeconds = ParseOceanFloat("--ocean-foam-decay", foamDecayText, 0.5f, 20f);
            string? foamDiffusionText = GetOceanOptionValue(args, "--ocean-foam-diffusion");
            if (foamDiffusionText is not null)
                ocean.oceanFoamDiffusion = ParseOceanFloat("--ocean-foam-diffusion", foamDiffusionText, 0f, 2f);
            string? foamWindDriftText = GetOceanOptionValue(args, "--ocean-foam-wind-drift");
            if (foamWindDriftText is not null)
                ocean.oceanFoamWindDrift = ParseOceanFloat("--ocean-foam-wind-drift", foamWindDriftText, 0f, 0.1f);
            string? foamOrbitalText = GetOceanOptionValue(args, "--ocean-foam-orbital");
            if (foamOrbitalText is not null)
                ocean.oceanFoamOrbital = ParseOceanFloat("--ocean-foam-orbital", foamOrbitalText, 0f, 2f);
            string? foamDomainText = GetOceanOptionValue(args, "--ocean-foam-domain");
            if (foamDomainText is not null)
                ocean.oceanFoamDomainM = ParseOceanFloat("--ocean-foam-domain", foamDomainText, 32f, 512f);
            string? foamInjectText = GetOceanOptionValue(args, "--ocean-foam-inject");
            if (foamInjectText is not null)
                ocean.oceanFoamInject = ParseOceanFloat("--ocean-foam-inject", foamInjectText, 0f, 4f);

            // Doc 19: pre-AP water temporal history. --ocean-temporal accepts on/off or 0..1.
            string? temporalText = GetOceanOptionValue(args, "--ocean-temporal");
            if (temporalText is not null)
            {
                string tv = temporalText.Trim().ToLowerInvariant();
                if (tv is "on" or "true" or "yes") ocean.oceanTemporalStrength = 1f;
                else if (tv is "off" or "false" or "no") ocean.oceanTemporalStrength = 0f;
                else ocean.oceanTemporalStrength = ParseOceanFloat("--ocean-temporal", temporalText, 0f, 1f);
            }
            if (HasFlag(args, "--no-ocean-temporal")) ocean.oceanTemporalStrength = 0f;
            string? temporalStrengthText = GetOceanOptionValue(args, "--ocean-temporal-strength");
            if (temporalStrengthText is not null)
                ocean.oceanTemporalStrength = ParseOceanFloat("--ocean-temporal-strength", temporalStrengthText, 0f, 1f);
            string? temporalDebugText = GetOceanOptionValue(args, "--ocean-temporal-debug");
            if (temporalDebugText is not null)
            {
                if (!int.TryParse(temporalDebugText, NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out int tdbg)) throw new ArgumentException("--ocean-temporal-debug expects an integer 0..4.");
                ocean.oceanTemporalDebug = System.Math.Clamp(tdbg, 0, 4);
            }

            // Ocean rebuild: world-space dispersive Airy/eWave residual layer.
            string? simText = GetOceanOptionValue(args, "--ocean-sim");
            if (simText is not null)
                ocean.oceanSimEnabled = ParseOceanToggle("--ocean-sim", simText);
            if (HasFlag(args, "--no-ocean-sim")) ocean.oceanSimEnabled = false;
            string? simDomainText = GetOceanOptionValue(args, "--ocean-sim-domain");
            if (simDomainText is not null)
                ocean.oceanSimDomainM = ParseOceanFloat("--ocean-sim-domain", simDomainText, 32f, 512f);
            string? simDepthText = GetOceanOptionValue(args, "--ocean-sim-depth");
            if (simDepthText is not null)
                ocean.oceanSimDepthM = ParseOceanFloat("--ocean-sim-depth", simDepthText, 1f, 64f);
            string? simAmplitudeText = GetOceanOptionValue(args, "--ocean-sim-amplitude");
            if (simAmplitudeText is not null)
                ocean.oceanSimAmplitudeM = ParseOceanFloat("--ocean-sim-amplitude", simAmplitudeText, 0f, 1.5f);
            string timeEcho = RenderPipeline.OceanTimeOverride.HasValue
                ? RenderPipeline.OceanTimeOverride.Value.ToString("F3", CultureInfo.InvariantCulture)
                : "auto";
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "ocean: enabled={0} quality={1} level={2:F2} seed={3} timeScale={4:F3} waveScale={5:F3} waveCount={6} minWavelength={7:F3} maxWavelength={8:F3} waveHeight={9:F3} windDirectionDeg={10:F1} windSpreadDeg={11:F1} chop={12:F3} reflection={13} reflectionGain={14:F3} deepColor={15:F3},{16:F3},{17:F3} sunHighlight={18:F3} detailStrength={19:F3} detailScale={20:F3} detailOctaves={21} scene={22} debug={23} time={24} shore={25} shallow={26:F2} shallowDepth={27:F1} shallowColor={28:F3},{29:F3},{30:F3} shoreFade={31:F2} waterOptics={32:F2} abs={33:F3},{34:F3},{35:F3} scat={36:F3},{37:F3},{38:F3} deep={39:F3},{40:F3},{41:F3} maxPath={42:F0} horizonBlend={43:F2} blendStart={44:F0} blendEnd={45:F0} foam={46:F2} thr={47:F2} soft={48:F2} crest={49:F2}..{50:F2} slope={51:F2}..{52:F2} patch={53:F0} detail={54:F1} detailStrength={55:F2} sunGlitter={56} strength={57:F2} clamp={58:F0} sss={59:F2} gain={60:F2} thick={61:F2} viewPower={62:F1} sssCrest={63:F2}..{64:F2} windRoughness={65:F2}",
                ocean.oceanEnabled ? "true" : "false", ocean.oceanQuality, ocean.oceanLevel,
                ocean.oceanSeed, ocean.oceanTimeScale, ocean.oceanWaveScale,
                ocean.oceanWaveCount, ocean.oceanWaveMinWavelength, ocean.oceanWaveMaxWavelength,
                ocean.oceanWaveHeight, ocean.oceanWindDirectionDeg, ocean.oceanWindSpreadDeg,
                ocean.oceanChop,
                ocean.oceanReflectionEnabled ? "on" : "off", ocean.oceanReflectionGain,
                ocean.oceanDeepColor.x, ocean.oceanDeepColor.y, ocean.oceanDeepColor.z,
                ocean.oceanSunHighlightStrength, ocean.oceanDetailStrength, ocean.oceanDetailScale,
                ocean.oceanDetailOctaves, sceneName, RenderPipeline.OceanDebugView, timeEcho,
                ocean.oceanShoreDepth ? "on" : "off", ocean.oceanShallowTint, ocean.oceanShallowDepthM,
                ocean.oceanShallowColor.x, ocean.oceanShallowColor.y, ocean.oceanShallowColor.z,
                ocean.oceanShoreFadeM, ocean.oceanWaterOptics,
                ocean.oceanWaterAbsorption.x, ocean.oceanWaterAbsorption.y, ocean.oceanWaterAbsorption.z,
                ocean.oceanWaterScattering.x, ocean.oceanWaterScattering.y, ocean.oceanWaterScattering.z,
                ocean.oceanWaterDeepColor.x, ocean.oceanWaterDeepColor.y, ocean.oceanWaterDeepColor.z,
                ocean.oceanWaterMaxPathM,
                ocean.oceanHorizonBlend, ocean.oceanHorizonBlendStartM, ocean.oceanHorizonBlendEndM,
                ocean.oceanFoam, ocean.oceanFoamThreshold, ocean.oceanFoamSoftness,
                ocean.oceanFoamCrestStart, ocean.oceanFoamCrestSpan,
                ocean.oceanFoamSlopeStart, ocean.oceanFoamSlopeFull,
                ocean.oceanFoamPatchScaleM, ocean.oceanFoamDetailScaleM, ocean.oceanFoamDetailStrength,
                ocean.oceanSunGlitterEnabled ? "on" : "off", ocean.oceanSunGlitterStrength, ocean.oceanSunGlitterClamp,
                ocean.oceanSss, ocean.oceanSssGain, ocean.oceanSssThicknessM, ocean.oceanSssViewPower,
                ocean.oceanSssCrestStartM, ocean.oceanSssCrestSpanM, ocean.oceanWindRoughness));

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "ocean: fft={0} res={1} wind={2:F1} chop={3:F2} amp={4:F2} tile={5:F0} lod={6:F2} band={7:F2} fftFoam={8:F2} foamAdvect={9} decay={10:F1} diff={11:F2} drift={12:F3} orbital={13:F2} domain={14:F0} inject={15:F1} temporal={16} strength={17:F2} debug={18}",
                ocean.oceanFftEnabled ? "on" : "off", ocean.oceanFftResolution, ocean.oceanFftWindSpeed,
                ocean.oceanFftChoppiness, ocean.oceanFftAmplitude, ocean.oceanFftTileSize,
                ocean.oceanFftLodBias, ocean.oceanFftBandScale, ocean.oceanFftFoamStrength,
                ocean.oceanFoamAdvectEnabled ? "on" : "off", ocean.oceanFoamDecaySeconds,
                ocean.oceanFoamDiffusion, ocean.oceanFoamWindDrift, ocean.oceanFoamOrbital,
                ocean.oceanFoamDomainM, ocean.oceanFoamInject,
                ocean.oceanTemporalStrength > 0f ? "on" : "off", ocean.oceanTemporalStrength,
                ocean.oceanTemporalDebug));

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "ocean: sim={0} domain={1:F0} depth={2:F1} amplitude={3:F2}",
                ocean.oceanSimEnabled ? "on" : "off", ocean.oceanSimDomainM,
                ocean.oceanSimDepthM, ocean.oceanSimAmplitudeM));

            // Doc 09: the evaluated sea-state block (at --ocean-time if pinned, else t = 0),
            // on its own ocean: line so the 08 runner can store every ocean: line.
            OceanSeaState seaStateEcho = OceanSeaState.Evaluate(ocean, env, RenderPipeline.OceanTimeOverride ?? 0f);
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "ocean: seastate={0} u10={1:F2} windDir={2:F1} spreadDeg={3:F1} chop={4:F3} amp={5:F3} foam={6:F5} gust={7:F3} storm={8:F2}",
                ocean.oceanSeaState == OceanSeaStateMode.Off ? "off" : "auto",
                seaStateEcho.U10, seaStateEcho.WindDirDeg, seaStateEcho.Spread * 90f, seaStateEcho.Chop,
                seaStateEcho.AmplitudeScale, seaStateEcho.FoamCoverage, seaStateEcho.Gust, seaStateEcho.Storm));
            // Honest echo note for the remaining legacy fields (accepted so old scripts do not
            // crash, but no longer read by the rebuilt Seascape + Airy path).
            Console.WriteLine("ocean: legacyInert=waveCount,minWavelength,maxWavelength,windSpreadDeg,fft* (accepted but ignored by the rebuilt Seascape + Airy path)");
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
            // Doc 04/08: the --ocean-debug and --ocean-time per-invocation overrides reset
            // with the rest; a prior shot's pin must not leak into the next capture.
            RenderPipeline.OceanDebugView = 0;
            RenderPipeline.OceanTimeOverride = null;
            // Doc 07: the checkerboard override is per-invocation too. Without this reset,
            // a previous --checkerboard or --no-checkerboard would leak into the next
            // command in the same process (bench/gputimings now share the override).
            RenderPipeline.CheckerboardOverride = null;
            // Doc 06 P0.2: the colour readback mode override is per-invocation too; reset so a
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

            // Doc 04 A/B override is per-invocation (a previous --cloud-ao must not leak
            // into a later capture in the same process).
            RenderPipeline.CloudAoOverride = null;
            RenderPipeline.CloudAerialOverride = null;
            RenderPipeline.CloudShapeV2Override = null;
            RenderPipeline.CloudLayerUnionOverride = null;
            // Doc 08: clip/depth/k/cap/legacy overrides are per-invocation as well.
            RenderPipeline.CloudTemporalClipOverride = null;
            RenderPipeline.CloudTemporalDepthOverride = null;
            RenderPipeline.CloudTemporalDepthToleranceOverride = null;
            RenderPipeline.CloudTemporalDepthWeightOverride = null;
            RenderPipeline.CloudTemporalClipKOverride = null;
            RenderPipeline.CloudHistoryWeightCapOverride = null;
            RenderPipeline.CloudSkyLegacyOverride = null;
            // Doc 09: cloud trace resolution scale is per-invocation too.
            RenderPipeline.CloudResolutionScaleOverride = null;
            // Doc 12: atmosphere LUT cadence override is per-invocation as well.
            RenderPipeline.AtmosphereLutCadenceOverride = null;
            ApplySkyAndCloudOptions(args);
            // Doc 12: validation-only aerial A/B, applied AFTER the sky preset so it wins.
            ApplyAtmosphereAerialOptions(args);
            ApplyOceanOptions(args);
            // Doc 05 phase-0 repair: a positive --checkerboard on|off override for an
            // editor-like capture. CheckerboardOverride also wins over --fixed-frame's
            // DeterministicCapture = true (see CheckerboardRenderingEnabled), so a look
            // capture can run the real checkerboard path deterministically.
            // Doc 07: --no-checkerboard is the negative alias shared by shot, bench and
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

            // Doc 06 P0.2: --readback sync|async selects the colour readback path for the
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
            // Doc 04/08: --ocean-debug reads linearly through the resolve's channel 3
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
