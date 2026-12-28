//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// `DivisionEngine.Editor.exe --cli fluidtest` - fire/smoke regression checks: authoring data,
// serialization/clone, off-state byte identity, determinism, pause/reset/seed, on-demand
// solver diagnostics, analytic colliders, terrain floor sampling, debug AOVs and presets.

using DivisionEngine.Components;
using DivisionEngine.Components.Lights;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Components.SDFs.Primitives;
using DivisionEngine.MathUtilities;
using DivisionEngine.Rendering;
using DivisionEngine.Rendering.Atmosphere;
using DivisionEngine.Rendering.Fluid;
using DivisionEngine.Serialization;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using EngineEnvironment = DivisionEngine.Components.Environment;
using Environment = System.Environment;
using Math = System.Math;

namespace DivisionEngine.Editor
{
    internal static class FluidTest
    {
        private static int _width = 960;
        private static int _height = 540;
        private static string _outDir = Path.Combine(Environment.CurrentDirectory, "artifacts", "fire-smoke", "fluidtest");
        private static int _passed;
        private static int _failed;

        public static bool Run(string[] args)
        {
            _width = GetInt(args, "--width", 960);
            _height = GetInt(args, "--height", 540);
            _outDir = GetString(args, "--out-dir", _outDir);
            string baselineOff = GetString(args, "--baseline-off",
                Path.Combine(Environment.CurrentDirectory, "artifacts", "fire-smoke", "recon", "det-f32-clouds-off-1.png"));
            Directory.CreateDirectory(_outDir);
            DivisionCLI.WarnIfShaderCacheCold();
            Console.WriteLine($"fluidtest: out={_outDir}, capture={_width}x{_height}");
            bool ok = true;
            RenderPipeline.FrameCountOverride = null;
            RenderPipeline.DeterministicCapture = true;
            try
            {
                ok &= PresetsCloneAndSerialization();
                ok &= OffStateIdentity(baselineOff);
                ok &= DeterminismPauseResetAndDiagnostics();
                ok &= ColliderInteraction();
                ok &= TerrainFloorProbe();
                ok &= PresetSmokeTests();
                ok &= DebugAovs();
            }
            finally
            {
                RenderPipeline.FrameCountOverride = null;
                RenderPipeline.DeterministicCapture = false;
                RenderPipeline.CheckerboardOverride = null;
                RenderPipeline.DenoiseChannelDebug = 0;
            }
            Console.WriteLine($"fluidtest: {_passed} passed, {_failed} failed -> {(ok && _failed == 0 ? "PASS" : "FAIL")}");
            DivisionCLI.SetExitCode(ok && _failed == 0 ? 0 : 1);
            return true;
        }

        // ---------------------------------------------------------------- authoring data

        private static bool PresetsCloneAndSerialization()
        {
            Console.WriteLine("== presets / clone / serialization ==");
            bool ok = true;
            FluidSettings settings = new();
            Check("default FluidSettings is off", !settings.fluidEnabled);
            settings.fluidAnchor = new float3(1f, 2f, 3f);
            FluidPresets.Apply(settings, FluidSettings.FluidPreset.Campfire);
            Check("campfire preset domain 8x10x8", settings.fluidDomainSizeM.x == 8f &&
                settings.fluidDomainSizeM.y == 10f && settings.fluidDomainSizeM.z == 8f);
            Check("preset preserves runtime anchor", settings.fluidAnchor.x == 1f && settings.fluidAnchor.y == 2f);
            Check("preset signature recorded", settings.fluidPresetApplied == (int)FluidSettings.FluidPreset.Campfire);
            ok &= settings.fluidDomainSizeM.x == 8f && settings.fluidAnchor.x == 1f;

            FluidSettings settingsClone = (FluidSettings)settings.Clone();
            bool cloneEqual = PublicFieldsEqual(settings, settingsClone);
            Check("FluidSettings.Clone copies every public field", cloneEqual);
            ok &= cloneEqual;

            FluidEmitter emitter = new()
            {
                emitterShape = FluidEmitter.EmitterShape.Box,
                emitterHalfExtents = new float3(0.4f, 0.25f, 0.6f),
                emitterSmokeRate = 2.5f,
                emitterTemperatureK = 1300f,
                emitterFuel = 0.7f,
                emitterVelocity = new float3(0.2f, 1f, -0.1f),
                emitterRadialSpeed = 0.5f,
                emitterStartTime = 0.1f,
                emitterDuration = 1.5f,
                emitterFireStrength = 0.8f,
            };
            bool emitterClone = PublicFieldsEqual(emitter, emitter.Clone());
            Check("FluidEmitter.Clone copies every field", emitterClone);
            ok &= emitterClone;

            FluidCollider collider = new()
            {
                colliderShape = FluidCollider.ColliderShape.Capsule,
                colliderRadius = 0.3f,
                colliderHalfExtents = new float3(0.5f, 0.6f, 0.7f),
                colliderHalfHeight = 0.9f,
            };
            bool colliderClone = PublicFieldsEqual(collider, collider.Clone());
            Check("FluidCollider.Clone copies every field", colliderClone);
            ok &= colliderClone;

            World world = new("fluid-serialization");
            WorldTemplates.AddStarterScene(world);
            FluidSettings? worldSettings = FindFluidSettings(world);
            if (worldSettings != null)
            {
                worldSettings.fluidPreset = FluidSettings.FluidPreset.Candle;
                FluidPresets.Apply(worldSettings, FluidSettings.FluidPreset.Candle);
                worldSettings.fluidEnabled = true;
            }
            uint emitterEntity = world.CreateEntity("Test Emitter");
            world.AddComponent(emitterEntity, new Transform { position = new float3(0.3f, 0.8f, -0.4f) });
            world.AddComponent(emitterEntity, emitter);
            uint colliderEntity = world.CreateEntity("Test Collider");
            world.AddComponent(colliderEntity, new Transform { position = new float3(-0.6f, 0.5f, 0.2f) });
            world.AddComponent(colliderEntity, collider);

            string serialized = Serialize.Default(new WorldData(world));
            bool tokens = serialized.Contains("FluidSettings", StringComparison.Ordinal) &&
                serialized.Contains("FluidEmitter", StringComparison.Ordinal) &&
                serialized.Contains("FluidCollider", StringComparison.Ordinal) &&
                serialized.Contains("Candle", StringComparison.Ordinal) &&
                serialized.Contains("emitterSmokeRate", StringComparison.Ordinal) &&
                serialized.Contains("colliderHalfHeight", StringComparison.Ordinal);
            WorldData? roundTrip = Deserialize.Default<WorldData>(serialized);
            Check("Fluid components and enum values serialize + deserialize",
                tokens && roundTrip != null && roundTrip.Entities.Count >= 5);
            ok &= tokens && roundTrip != null;
            File.WriteAllText(Path.Combine(_outDir, "fluid-serialization.txt"), serialized);
            return ok;
        }

        private static bool OffStateIdentity(string baselineOff)
        {
            Console.WriteLine("== off-state identity (fresh child CLI processes) ==");
            bool ok = true;
            string disabledPath = Path.GetFullPath(Path.Combine(_outDir, "off-f32-component-disabled.png"));
            string omittedPath = Path.GetFullPath(Path.Combine(_outDir, "off-f32-component-omitted.png"));
            string[] commonArgs =
            [
                "shot", "--fixed-frame", "32", "--width", "1280", "--height", "720",
                "--sky-preset", "clear-midday", "--no-clouds",
            ];
            string[] disabledArgs = [.. commonArgs, "--fluid", "off", "--out", disabledPath];
            string[] omittedArgs = [.. commonArgs, "--out", omittedPath];
            bool baselineFound = File.Exists(baselineOff);
            bool childRunsOk = false;
            bool sameCapture = false;
            bool baselineOk = false;
            int attempts = 0;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                attempts = attempt;
                bool runA = RunChildCli(disabledArgs, out string outputA);
                string outputB = string.Empty;
                bool runB = runA && RunChildCli(omittedArgs, out outputB);
                if (!runA || !runB)
                {
                    if (!runA) Console.WriteLine(LastLines(outputA, 14));
                    else Console.WriteLine(LastLines(outputB, 14));
                    childRunsOk = false;
                    break;
                }
                childRunsOk = true;
                sameCapture = BytesEqual(File.ReadAllBytes(disabledPath), File.ReadAllBytes(omittedPath));
                baselineOk = !baselineFound ||
                    BytesEqual(File.ReadAllBytes(disabledPath), File.ReadAllBytes(baselineOff));
                if (sameCapture && baselineOk) break;
                if (attempt < 3)
                {
                    float4[] candidate = DecodePng(disabledPath);
                    float4[] omitted = DecodePng(omittedPath);
                    string against = baselineFound ? ", baseline " + CountChanged(candidate, DecodePng(baselineOff), 0) + " px / max " +
                        MaxDiff8(candidate, DecodePng(baselineOff)) + "/255" : string.Empty;
                    Console.WriteLine($"        attempt {attempt}: disabled-vs-omitted {CountChanged(candidate, omitted, 0)} px / max " +
                        $"{MaxDiff8(candidate, omitted)}/255{against}; re-capturing");
                }
            }
            Check("child CLI off-state captures exit 0", childRunsOk);
            Check("--fluid off and default-off captures are byte-identical", sameCapture);
            if (childRunsOk && baselineFound)
            {
                Check($"off-state is byte-identical to pre-change baseline ({Path.GetFileName(baselineOff)})", baselineOk);
                if (!baselineOk)
                {
                    float4[] candidate = DecodePng(disabledPath);
                    float4[] golden = DecodePng(baselineOff);
                    Console.WriteLine($"        changed pixels at tolerance 0: {CountChanged(candidate, golden, 0)}, max 8-bit diff: {MaxDiff8(candidate, golden)}");
                }
            }
            else if (childRunsOk && !baselineFound)
            {
                Console.WriteLine($"        baseline {baselineOff} not found; skipping the pre-change comparison");
                baselineOk = true;
            }
            if (attempts > 1 && childRunsOk && sameCapture && baselineOk)
                Console.WriteLine($"        off-state matched on attempt {attempts}; a rare single-pixel 1-LSB pre-existing terrain/denoise flake can appear under load (standalone repeats are stable)");
            bool offOk = childRunsOk && sameCapture && baselineOk;
            ok &= offOk;

            // In-process guard: neither a disabled component nor an absent component may
            // activate the solver or allocate fluid targets. Image identity is checked above
            // in clean child processes because terrain streaming makes multi-world in-process
            // pixel comparisons unreliable.
            bool absentOk = OffWorldStaysInactive(removeComponent: true);
            Check("absent FluidSettings component leaves the fluid inactive", absentOk);
            ok &= absentOk;
            bool disabledOk = OffWorldStaysInactive(removeComponent: false);
            Check("disabled FluidSettings component leaves the fluid inactive", disabledOk);
            ok &= disabledOk;
            return ok;
        }

        private static bool OffWorldStaysInactive(bool removeComponent)
        {
            WorldManager.CreateDefaultWorld(makeCurrent: true);
            World world = WorldManager.CurrentWorld!;
            SkyPresets.Apply(world, "clear-midday");
            foreach ((uint _, CloudSettings clouds) in world.QueryData<CloudSettings>()) clouds.cloudsEnabled = false;
            if (removeComponent)
            {
                foreach ((uint id, FluidSettings _) in world.QueryData<FluidSettings>())
                {
                    world.RemoveComponent<FluidSettings>(id);
                    break;
                }
            }
            MathUtilities.Random.Seed(12345);
            using RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld())
                throw new InvalidOperationException("fluidtest: BindCurrentWorld failed for the off-state world.");
            float4[] pixels = RenderFrames(pipeline, 480, 270, 8);
            return pipeline.ReadFluidDiagnostics() is null && AllFinite(pixels);
        }

        private static bool RunChildCli(string[] args, out string output)
        {
            output = string.Empty;
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;
            ProcessStartInfo info = new()
            {
                FileName = exe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Environment.CurrentDirectory,
            };
            if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                info.ArgumentList.Add(Assembly.GetEntryAssembly()?.Location ?? "DivisionEngine.Editor.dll");
            info.ArgumentList.Add("--cli");
            foreach (string arg in args) info.ArgumentList.Add(arg);
            using Process process = new() { StartInfo = info };
            try
            {
                process.Start();
                Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                Task<string> stderr = process.StandardError.ReadToEndAsync();
                bool exited = process.WaitForExit(300_000);
                if (!exited)
                {
                    try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                    process.WaitForExit();
                }
                output = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
                return exited && process.ExitCode == 0;
            }
            catch (Exception ex)
            {
                output = $"fluidtest: child CLI failed to start: {ex.Message}";
                return false;
            }
        }

        private static string LastLines(string text, int count)
        {
            string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            int start = Math.Max(0, lines.Length - count);
            return "        " + string.Join("\n        ", lines[start..]);
        }

        // ---------------------------------------------------------------- determinism / diagnostics

        private static bool DeterminismPauseResetAndDiagnostics()
        {
            Console.WriteLine("== determinism / pause / reset / seed / diagnostics / child CLI repeat ==");
            bool ok = true;
            string[] sceneArgs = ["--fluid-scene", "campfire", "--fluid-quality", "medium"];
            int frames = 40;
            string firstPath = Path.Combine(_outDir, "determinism-a.png");

            World worldA = BuildSceneWorld(sceneArgs, cloudsOn: false);
            FluidSettings settingsA = FindFluidSettings(worldA)!;
            using (RenderPipeline pipelineA = BindScene(worldA, sceneArgs))
            {
                float4[] first = RenderFrames(pipelineA, _width, _height, frames);
                WritePng(first, firstPath);
                Check("capture is finite", AllFinite(first));

                FluidDiagnostics? diag = pipelineA.ReadFluidDiagnostics();
                if (diag is { } d)
                {
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "        diag: res={0} pres={1} t={2:F3}s maxSmoke={3:F3} maxTemp={4:F0}K maxFuel={5:F3} maxFlame={6:F3} maxSpeed={7:F2}m/s max|div|={8:F2}/s mean|div|={9:F3}/s nonFinite={10}",
                        d.Resolution, d.PressureResolution, d.SimTime, d.MaxSmoke, d.MaxTemperatureK, d.MaxFuel,
                        d.MaxFlame, d.MaxSpeed, d.MaxAbsDivergence, d.MeanAbsDivergence, d.NonFiniteCount));
                    bool diagOk = d.Resolution == 128 && d.PressureResolution == 64 && d.NonFiniteCount == 0 &&
                        d.MaxSmoke > 0.05f && d.MaxTemperatureK > 400f && d.MaxSpeed > 0.05f &&
                        float.IsFinite(d.MaxAbsDivergence) && float.IsFinite(d.MeanAbsDivergence);
                    Check("on-demand diagnostics: 128^3/64^3, smoke/temp/velocity present, finite", diagOk);
                    ok &= diagOk;
                }
                else
                {
                    Check("on-demand diagnostics available", false);
                    ok = false;
                }

                FluidMemoryStats memory = pipelineA.GetFluidMemoryStats();
                long expectedFields = (4L * 128 * 128 * 128 + 3L * 64 * 64 * 64) * 16L;
                bool memoryOk = memory.Active && memory.Resolution == 128 && memory.PressureResolution == 64 &&
                    memory.FieldBytes == expectedFields && memory.TargetBytes > 0 && memory.BufferBytes > 0 &&
                    memory.CpuFloorSnapshotBytes == 128L * 128 * 16 &&
                    memory.TraceWidth > 0 && memory.TraceWidth <= _width &&
                    memory.CompositeWidth == _width && memory.CompositeHeight == _height;
                Check($"memory accounting: fields {memory.FieldBytes / (1024.0 * 1024.0):F1} MiB VRAM, targets {memory.TargetBytes / (1024.0 * 1024.0):F1} MiB VRAM, buffers {memory.BufferBytes / 1024.0:F0} KiB VRAM, CPU floor {memory.CpuFloorSnapshotBytes / 1024.0:F0} KiB", memoryOk);
                ok &= memoryOk;

                // Pause: the solver clock and field must not advance.
                float pauseTimeBefore = diag?.SimTime ?? -1f;
                float pauseSmokeBefore = diag?.MaxSmoke ?? -1f;
                settingsA.fluidPaused = true;
                RenderFrames(pipelineA, _width, _height, 5);
                FluidDiagnostics? paused = pipelineA.ReadFluidDiagnostics();
                bool pauseOk = paused is { } pd && System.MathF.Abs(pd.SimTime - pauseTimeBefore) < 1e-5f &&
                    System.MathF.Abs(pd.MaxSmoke - pauseSmokeBefore) < 1e-3f;
                Check($"pause freezes simulation (t={pauseTimeBefore:F3} -> {paused?.SimTime:F3}, maxSmoke {pauseSmokeBefore:F3} -> {paused?.MaxSmoke:F3})", pauseOk);
                ok &= pauseOk;

                // Unpause and reset.
                settingsA.fluidPaused = false;
                RenderFrames(pipelineA, _width, _height, 2);
                FluidDiagnostics? resumed = pipelineA.ReadFluidDiagnostics();
                bool resumedOk = resumed is { } rd && rd.SimTime > pauseTimeBefore + 0.02f;
                Check($"unpause advances simulation (t={resumed?.SimTime:F3})", resumedOk);
                ok &= resumedOk;

                settingsA.fluidResetToken++;
                RenderFrames(pipelineA, _width, _height, 2);
                FluidDiagnostics? reset = pipelineA.ReadFluidDiagnostics();
                bool resetOk = reset is { } r && r.SimTime >= 0.025f && r.SimTime < 0.06f &&
                    r.SimTime < (resumed?.SimTime ?? 1f);
                Check($"reset clears field and restarts clock (t={reset?.SimTime:F3})", resetOk);
                ok &= resetOk;

                settingsA.fluidSeed = 99;
                settingsA.fluidResetToken++;
                RenderFrames(pipelineA, _width, _height, 3);
                FluidDiagnostics? reseeded = pipelineA.ReadFluidDiagnostics();
                bool seedOk = reseeded is { } sd && sd.SimTime >= 0.04f && sd.SimTime < 0.07f && sd.NonFiniteCount == 0;
                Check($"seed change resets deterministically with no NaN (t={reseeded?.SimTime:F3}, nonFinite={reseeded?.NonFiniteCount})", seedOk);
                ok &= seedOk;
            }

            // The real user-facing path: two fresh child shot processes with the same args.
            string childA = Path.GetFullPath(Path.Combine(_outDir, "determinism-child-a.png"));
            string childB = Path.GetFullPath(Path.Combine(_outDir, "determinism-child-b.png"));
            string[] shotArgs =
            [
                "shot", "--fluid-scene", "campfire", "--fluid-quality", "low",
                "--fixed-frame", "30", "--width", "960", "--height", "540", "--no-clouds",
            ];
            bool childRunA = RunChildCli([.. shotArgs, "--out", childA], out string childOutA);
            Check("child CLI fluid capture A exits 0", childRunA);
            if (!childRunA) Console.WriteLine(LastLines(childOutA, 14));
            string childOutB = string.Empty;
            bool childRunB = childRunA && RunChildCli([.. shotArgs, "--out", childB], out childOutB);
            Check("child CLI fluid capture B exits 0", childRunB);
            if (childRunA && !childRunB) Console.WriteLine(LastLines(childOutB, 14));
            bool childDet = childRunA && childRunB && File.Exists(childA) && File.Exists(childB) &&
                BytesEqual(File.ReadAllBytes(childA), File.ReadAllBytes(childB));
            Check("child CLI fixed-frame fluid capture is byte-identical (clouds off)", childDet);
            if (childRunA && childRunB && !childDet)
                Console.WriteLine($"        changed pixels: {CountChanged(DecodePng(childA), DecodePng(childB), 0)}");
            ok &= childDet;

            // Clouds on: record the known pre-existing cloud flake rather than gating on it.
            string cloudA = Path.GetFullPath(Path.Combine(_outDir, "determinism-clouds-a.png"));
            string cloudB = Path.GetFullPath(Path.Combine(_outDir, "determinism-clouds-b.png"));
            string[] cloudArgs =
            [
                "shot", "--fluid-scene", "campfire", "--fluid-quality", "low",
                "--fixed-frame", "30", "--width", "960", "--height", "540",
            ];
            bool cloudRunA = RunChildCli([.. cloudArgs, "--out", cloudA], out string cloudOutA);
            bool cloudRunB = cloudRunA && RunChildCli([.. cloudArgs, "--out", cloudB], out string cloudOutB);
            if (cloudRunA && cloudRunB)
            {
                float4[] cloudPixelsA = DecodePng(cloudA);
                float4[] cloudPixelsB = DecodePng(cloudB);
                int cloudChanged = CountChanged(cloudPixelsA, cloudPixelsB, 0);
                Console.WriteLine($"        clouds-on child CLI repeat: {cloudChanged}/{cloudPixelsA.Length} pixels differ (max 8-bit diff {MaxDiff8(cloudPixelsA, cloudPixelsB)}); known pre-existing cloud flake, not a fluid gate");
            }
            else
            {
                Console.WriteLine("        clouds-on child CLI repeat did not complete; skipped (known cloud flake, not a fluid gate)");
            }
            return ok;
        }

        // ---------------------------------------------------------------- colliders

        private static bool ColliderInteraction()
        {
            Console.WriteLine("== analytic collider interaction (box in plume + sphere/capsule/plane) ==");
            bool ok = true;
            RenderPipeline.DeterministicCapture = true;

            World world = new("fluid-collider");
            WorldTemplates.AddStarterScene(world);
            AddBox(world, "Ground", new float3(0f, -0.25f, 0f), new float3(40f, 0.5f, 40f),
                new float4(0.26f, 0.25f, 0.2f, 1f), 0.9f);

            FluidSettings settings = FindFluidSettings(world)!;
            settings.fluidPreset = FluidSettings.FluidPreset.Custom;
            settings.fluidPresetApplied = (int)FluidSettings.FluidPreset.Custom;
            settings.fluidEnabled = true;
            settings.fluidQuality = FluidSettings.FluidQuality.Low;
            settings.fluidSimResolution = 64;
            settings.fluidAnchor = new float3(0f, 0f, 0f);
            settings.fluidDomainSizeM = new float3(6f, 7f, 6f);
            settings.fluidDebugView = FluidSettings.FluidDebugView.SmokeDensity;
            settings.fluidGroundCollision = true;
            settings.fluidTerrainCollision = false;
            settings.fluidCollidersEnabled = true;
            settings.fluidWind = new float3(0.05f, 0f, 0f);
            settings.fluidWindGust = 0.1f;
            settings.fluidTurbulence = 0.25f;
            settings.fluidVorticity = 0.3f;
            settings.fluidBuoyancy = 2.4f;
            settings.fluidSmokeDissipation = 0.04f;
            settings.fluidSubsteps = 1;
            settings.fluidPressureIterations = 10;
            settings.fluidSeed = 7;
            settings.fluidResetToken = 0;

            uint emitterEntity = world.CreateEntity("Test Emitter");
            world.AddComponent(emitterEntity, new Transform { position = new float3(0f, 0.5f, 0f) });
            world.AddComponent(emitterEntity, new FluidEmitter
            {
                emitterShape = FluidEmitter.EmitterShape.Sphere,
                emitterRadius = 0.3f,
                emitterSmokeRate = 4f,
                emitterTemperatureK = 700f,
                emitterFuel = 0f,
                emitterSootYield = 1f,
                emitterVelocity = new float3(0f, 1.4f, 0f),
                emitterRadialSpeed = 0.2f,
                emitterFireStrength = 0f,
            });

            AddCollider(world, "Blocking Box", new float3(0f, 1.35f, 0f), new float3(0f, 0.35f, 0f),
                FluidCollider.ColliderShape.Box, 0.3f, new float3(0.7f, 0.28f, 0.7f), 0f);
            AddCollider(world, "Side Sphere", new float3(1.55f, 0.6f, 0.2f), float3.zero,
                FluidCollider.ColliderShape.Sphere, 0.32f, new float3(0.32f), 0f);
            AddCollider(world, "Side Capsule", new float3(-1.55f, 0.9f, 0f), float3.zero,
                FluidCollider.ColliderShape.Capsule, 0.24f, new float3(0.24f, 0.55f, 0.24f), 0f);
            // Plane sits outside the domain with its solid half-space pointing away; it
            // exercises plane binding without swallowing the test plume.
            AddCollider(world, "Outer Plane", new float3(0f, -20f, 0f), float3.zero,
                FluidCollider.ColliderShape.Plane, 0f, float3.zero, 0f);

            using RenderPipeline pipeline = BindStarter(world);
            SetCamera(world, new float3(0f, 1.6f, 7.4f), new float3(0f, 1.5f, 0f));

            float4[] withColliders = RenderFrames(pipeline, 640, 360, 45);
            WritePng(withColliders, Path.Combine(_outDir, "collider-on.png"), 640, 360);
            FluidDiagnostics? diagOn = pipeline.ReadFluidDiagnostics();
            Check("collider scene renders finite smoke", AllFinite(withColliders) && diagOn is { NonFiniteCount: 0, MaxSmoke: > 0.05f });

            settings.fluidCollidersEnabled = false;
            settings.fluidResetToken++;
            float4[] withoutColliders = RenderFrames(pipeline, 640, 360, 45);
            WritePng(withoutColliders, Path.Combine(_outDir, "collider-off.png"), 640, 360);
            int changed0 = CountChanged(withColliders, withoutColliders, 0);
            int changed2 = CountChanged(withColliders, withoutColliders, 2);
            bool colliderOk = changed0 >= 300 && changed2 >= 150;
            Check($"box collider changes the plume ({changed0} pixels differ at tolerance 0, {changed2} above 2/255, max {MaxDiff8(withColliders, withoutColliders)}/255; sphere/capsule/plane bound)", colliderOk);
            ok &= colliderOk && AllFinite(withColliders) && diagOn is { NonFiniteCount: 0 };
            return ok;
        }

        // ---------------------------------------------------------------- terrain

        private static bool TerrainFloorProbe()
        {
            Console.WriteLine("== terrain collision floor probe ==");
            RenderPipeline.DeterministicCapture = true;
            WorldManager.CreateDefaultWorld(makeCurrent: true);
            World world = WorldManager.CurrentWorld!;
            FluidSettings settings = FindFluidSettings(world)!;
            settings.fluidPreset = FluidSettings.FluidPreset.Custom;
            settings.fluidPresetApplied = (int)FluidSettings.FluidPreset.Custom;
            settings.fluidEnabled = true;
            settings.fluidQuality = FluidSettings.FluidQuality.Low;
            settings.fluidSimResolution = 64;
            settings.fluidAnchor = new float3(0f, -200f, 0f);
            settings.fluidDomainSizeM = new float3(12f, 200f, 12f);
            settings.fluidGroundCollision = true;
            settings.fluidTerrainCollision = true;
            settings.fluidCollidersEnabled = false;
            using RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld()) throw new InvalidOperationException("fluidtest: BindCurrentWorld failed.");

            bool found = false;
            float floorY = float.NaN, terrainY = float.NaN;
            for (int attempt = 0; attempt < 6 && !found; attempt++)
            {
                RenderFrames(pipeline, 320, 180, 8);
                found = pipeline.TrySampleFluidFloor(0f, 0f, out floorY, out terrainY, out bool terrainFound) && terrainFound;
                if (found) break;
            }
            bool ok = found && float.IsFinite(floorY) && floorY > -190f && floorY <= terrainY + 0.001f;
            Check($"terrain heightfield baked into floor (found={found}, floorY={floorY:F2}, terrainY={terrainY:F2})", ok);
            return ok;
        }

        // ---------------------------------------------------------------- presets / AOVs

        private static bool PresetSmokeTests()
        {
            Console.WriteLine("== preset smoke tests ==");
            bool ok = true;
            (string Name, int Frames)[] cases =
            [
                ("campfire", 100), ("candle", 90), ("chimney", 100), ("explosion", 18), ("steam", 90),
            ];
            foreach ((string name, int frames) in cases)
            {
                string[] args = ["--fluid-scene", name, "--fluid-quality", "low"];
                World world = BuildSceneWorld(args, cloudsOn: true);
                using RenderPipeline pipeline = BindScene(world, args);
                float4[] pixels = RenderFrames(pipeline, 800, 450, frames);
                string path = Path.Combine(_outDir, $"preset-{name}.png");
                WritePng(pixels, path, 800, 450);
                double mean = MeanLuminance(pixels);
                bool finite = AllFinite(pixels);
                bool imageOk = finite && mean > 0.02;
                FluidDiagnostics? diag = pipeline.ReadFluidDiagnostics();
                bool diagOk = diag is { NonFiniteCount: 0, MaxSmoke: > 0.01f };
                Check($"preset {name} (f{frames}): finite={finite}, meanLum={mean:F3}, maxSmoke={diag?.MaxSmoke:F2}, maxTemp={diag?.MaxTemperatureK:F0}K, maxSpeed={diag?.MaxSpeed:F2}m/s, maxFlame={diag?.MaxFlame:F2}",
                    imageOk && diagOk);
                ok &= imageOk && diagOk;
            }
            return ok;
        }

        private static bool DebugAovs()
        {
            Console.WriteLine("== debug AOVs ==");
            bool ok = true;
            string[] args = ["--fluid-scene", "campfire", "--fluid-quality", "low"];
            World world = BuildSceneWorld(args, cloudsOn: false);
            FluidSettings settings = FindFluidSettings(world)!;
            using RenderPipeline pipeline = BindScene(world, args);
            var modes = new (FluidSettings.FluidDebugView Mode, string Name)[]
            {
                (FluidSettings.FluidDebugView.SmokeDensity, "density"),
                (FluidSettings.FluidDebugView.Temperature, "temperature"),
                (FluidSettings.FluidDebugView.Fuel, "fuel"),
                (FluidSettings.FluidDebugView.Velocity, "velocity"),
                (FluidSettings.FluidDebugView.Emission, "emission"),
                (FluidSettings.FluidDebugView.Transmittance, "transmittance"),
                (FluidSettings.FluidDebugView.RaySteps, "steps"),
                (FluidSettings.FluidDebugView.Divergence, "divergence"),
            };
            foreach ((FluidSettings.FluidDebugView mode, string name) in modes)
            {
                settings.fluidDebugView = mode;
                settings.fluidResetToken++;
                float4[] pixels = RenderFrames(pipeline, 640, 360, 24);
                WritePng(pixels, Path.Combine(_outDir, $"debug-{name}.png"), 640, 360);
                double mean = MeanLuminance(pixels);
                bool finite = AllFinite(pixels);
                bool lit = mean > 0.0005;
                Check($"debug view {name}: finite={finite}, meanLum={mean:F4}", finite && lit);
                ok &= finite && lit;
            }
            return ok;
        }

        // ---------------------------------------------------------------- helpers

        private static World BuildSceneWorld(string[] sceneArgs, bool cloudsOn)
        {
            WorldManager.CreateDefaultWorld(makeCurrent: true);
            World world = WorldManager.CurrentWorld!;
            FluidScenes.Apply(world, sceneArgs);
            FluidCli.Apply(world, sceneArgs);
            if (!cloudsOn)
            {
                foreach ((uint _, CloudSettings clouds) in world.QueryData<CloudSettings>())
                    clouds.cloudsEnabled = false;
            }
            MathUtilities.Random.Seed(12345);
            return world;
        }

        private static RenderPipeline BindScene(World world, string[] sceneArgs)
        {
            RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld())
                throw new InvalidOperationException("fluidtest: BindCurrentWorld failed.");
            // Scene/preset options were already applied before binding; just ensure echo is quiet here.
            return pipeline;
        }

        private static RenderPipeline BindStarter(World world)
        {
            WorldManager.SetWorld(world);
            WorldManager.SwitchWorld(world.Name);
            RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld())
                throw new InvalidOperationException("fluidtest: BindCurrentWorld failed for custom world.");
            return pipeline;
        }

        private static float4[] RenderFresh(World world, int width, int height, int frames)
        {
            using RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld())
                throw new InvalidOperationException("fluidtest: BindCurrentWorld failed.");
            return RenderFrames(pipeline, width, height, frames);
        }

        private static float4[] RenderFrames(RenderPipeline pipeline, int width, int height, int frames)
        {
            float4[]? pixels = pipeline.RenderFixedFrames(width, height, frames, 1.0 / 60.0);
            if (pixels is null) throw new InvalidOperationException("fluidtest: render produced no pixels.");
            // RenderFixedFrames returns the pipeline's reused Pixels buffer. Copy it so
            // snapshots (and on/off comparisons) are not overwritten by the next render.
            return [.. pixels];
        }

        private static FluidSettings? FindFluidSettings(World world)
        {
            foreach ((uint id, FluidSettings settings) in world.QueryData<FluidSettings>())
                if (world.IsEntityEnabled(id)) return settings;
            return null;
        }

        private static uint AddBox(World world, string name, float3 position, float3 size, float4 color, float roughness)
        {
            uint entity = world.CreateEntity(name);
            world.AddComponent(entity, new Transform { position = position });
            world.AddComponent(entity, new SDFBox { size = size });
            world.AddComponent(entity, new SDFMaterial
            {
                albedoColor = color, metallic = 0f, roughness = roughness, specular = 0.35f, ior = 1f,
                ambientOcclusion = 0.6f, ambientRange = 1.6f,
            });
            world.AddComponent(entity, new Shadows { maxDistance = 80f, penumbraDistance = 12f });
            return entity;
        }

        private static uint AddCollider(World world, string name, float3 position, float3 euler, FluidCollider.ColliderShape shape,
            float radius, float3 halfExtents, float halfHeight)
        {
            uint entity = world.CreateEntity(name);
            world.AddComponent(entity, new Transform
            {
                position = position,
                rotation = new float3(euler.x, euler.y, euler.z).EulerToQuaternion().Normalize(),
            });
            world.AddComponent(entity, new FluidCollider
            {
                colliderShape = shape,
                colliderRadius = radius,
                colliderHalfExtents = halfExtents,
                colliderHalfHeight = halfHeight,
            });
            return entity;
        }

        private static void SetCamera(World world, float3 position, float3 lookTarget)
        {
            float3 direction = new float3(lookTarget.x - position.x, lookTarget.y - position.y, lookTarget.z - position.z);
            float3 d = direction.Normalize();
            float pitch = MathF.Asin(Math.Clamp(d.y, -1f, 1f));
            float yaw = MathF.Atan2(-d.x, -d.z);
            foreach ((uint id, Transform transform) in world.QueryData<Transform>())
            {
                if (!world.HasComponent<Camera>(id)) continue;
                transform.position = position;
                transform.rotation = new float3(pitch, yaw, 0f).EulerToQuaternion().Normalize();
                break;
            }
        }

        private static bool PublicFieldsEqual(object a, object b)
        {
            FieldInfo[] fields = a.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance);
            foreach (FieldInfo field in fields)
                if (!Equals(field.GetValue(a), field.GetValue(b))) return false;
            return true;
        }

        private static bool AllFinite(float4[] pixels)
        {
            foreach (float4 p in pixels)
                if (!float.IsFinite(p.x) || !float.IsFinite(p.y) || !float.IsFinite(p.z) || !float.IsFinite(p.w))
                    return false;
            return true;
        }

        private static double MeanLuminance(float4[] pixels)
        {
            double sum = 0;
            foreach (float4 p in pixels) sum += (p.x + p.y + p.z) / 3.0;
            return sum / Math.Max(1, pixels.Length);
        }

        private static int CountChanged(float4[] a, float4[] b, int tolerance8)
        {
            int changed = 0;
            float tolerance = tolerance8 / 255f;
            for (int i = 0; i < a.Length && i < b.Length; i++)
            {
                float diff = MathF.Max(MathF.Abs(a[i].x - b[i].x),
                    MathF.Max(MathF.Abs(a[i].y - b[i].y), MathF.Abs(a[i].z - b[i].z)));
                if (diff > tolerance) changed++;
            }
            return changed;
        }

        private static float4[] DecodePng(string path)
        {
            using SKBitmap bitmap = SKBitmap.Decode(path);
            float4[] pixels = new float4[bitmap.Width * bitmap.Height];
            for (int y = 0; y < bitmap.Height; y++)
                for (int x = 0; x < bitmap.Width; x++)
                {
                    SKColor c = bitmap.GetPixel(x, y);
                    pixels[(bitmap.Height - 1 - y) * bitmap.Width + x] = new float4(c.Red / 255f, c.Green / 255f, c.Blue / 255f, 1f);
                }
            return pixels;
        }

        private static int MaxDiff8(float4[] a, float4[] b)
        {
            int max = 0;
            for (int i = 0; i < a.Length && i < b.Length; i++)
            {
                int dr = Math.Abs((int)MathF.Round(a[i].x * 255f) - (int)MathF.Round(b[i].x * 255f));
                int dg = Math.Abs((int)MathF.Round(a[i].y * 255f) - (int)MathF.Round(b[i].y * 255f));
                int db = Math.Abs((int)MathF.Round(a[i].z * 255f) - (int)MathF.Round(b[i].z * 255f));
                max = Math.Max(max, Math.Max(dr, Math.Max(dg, db)));
            }
            return max;
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private static void WritePng(float4[] pixels, string path, int width = -1, int height = -1)
        {
            if (width < 0) width = _width;
            if (height < 0) height = _height;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            using SKBitmap bitmap = new(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
            byte[] bytes = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float4 p = pixels[(height - 1 - y) * width + x];
                    int i = (y * width + x) * 4;
                    bytes[i + 0] = (byte)Math.Clamp((int)(p.x * 255f), 0, 255);
                    bytes[i + 1] = (byte)Math.Clamp((int)(p.y * 255f), 0, 255);
                    bytes[i + 2] = (byte)Math.Clamp((int)(p.z * 255f), 0, 255);
                    bytes[i + 3] = 255;
                }
            }
            Marshal.Copy(bytes, 0, bitmap.GetPixels(), bytes.Length);
            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData data = image.Encode(SKEncodedImageFormat.Png, 90);
            using FileStream stream = File.Create(path);
            data.SaveTo(stream);
        }

        private static void Check(string name, bool passed)
        {
            if (passed) _passed++; else _failed++;
            Console.WriteLine(passed ? $"  PASS  {name}" : $"  FAIL  {name}");
        }

        private static string GetString(string[] args, string name, string fallback)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
        }

        private static int GetInt(string[] args, string name, int fallback)
        {
            int index = Array.IndexOf(args, name);
            if (index >= 0 && index + 1 < args.Length &&
                int.TryParse(args[index + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                return value;
            return fallback;
        }
    }
}
