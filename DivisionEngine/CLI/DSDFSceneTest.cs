//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.Components.Lights;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Components.SDFs.Primitives;
using DivisionEngine.Editor.Undo;
using DivisionEngine.MathUtilities;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Assets;
using DivisionEngine.Projects.Scripting;
using DivisionEngine.Rendering;
using DivisionEngine.Serialization;
using DivisionEngine.Systems;
using SkiaSharp;
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using EngineEnvironment = DivisionEngine.Components.Environment;
using Math = System.Math;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Headless checks for DSDF scene import, instancing and exact-path rendering. The
    /// test imports a demo DSDF into a temporary project, instances it, verifies the
    /// flattened GPU program reaches the render packet, then compares frames before and
    /// after the instance to prove the scene shader actually draws the graph.
    /// </summary>
    internal static class DSDFSceneTest
    {
        private static int width = 320;
        private static int height = 180;
        private static string testRoot = string.Empty;
        private static int passed;
        private static int failed;

        /// <summary>Runs the DSDF scene checks.</summary>
        public static bool Run(string[] args)
        {
            width = GetInt(args, "--width", width);
            height = GetInt(args, "--height", height);
            string outDir = GetString(args, "--out",
                Path.Combine(System.Environment.CurrentDirectory, "artifacts", "dsdf-scene"));
            Directory.CreateDirectory(outDir);
            testRoot = Path.Combine(Path.GetTempPath(),
                $"DivisionEngineDSDFSceneTest_{Guid.NewGuid():N}");
            Console.WriteLine("divisioncli dsdfscenetest: DSDF import, instancing and scene rendering");

            try
            {
                if (!Setup()) return Finish(ok: false);

                string source = Path.Combine(AppContext.BaseDirectory, "DemoLibrary", "monolith.dsdf");
                string folder = Path.Combine(ProjectManager.CurrentProjectPath!, "Assets", "Models");
                Directory.CreateDirectory(folder);
                DsdfAssetImportResult import = DsdfAssetImport.ImportFileAsync(source, folder)
                    .GetAwaiter().GetResult();
                if (!import.Success) Console.Error.WriteLine($"dsdfscenetest: import failed: {import.Error}");
                string relative = Path.Combine("Assets", "Models", "monolith.dsdf");
                AssetMetadata? metadata = AssetDatabase.GetAssetMetadataByPath(relative);

                Check("a .dsdf file imports as a DSDF asset",
                    metadata != null && metadata.Type == AssetType.DSDF);
                if (metadata == null) return Finish(ok: false);

                DSDFAsset? asset = ProjectManager.AssetManager!
                    .LoadAssetAsync<DSDFAsset>(metadata.ID).GetAwaiter().GetResult();
                Check("the DSDF asset loads its document",
                    asset != null && asset.Document != null && asset.Document.Nodes.Count > 0);
                if (asset?.Document == null) return Finish(ok: false);

                World world = BuildScene();
                WorldManager.SetWorld(world);
                WorldManager.SwitchWorld(world.Name);
                UndoManager.Clear();
                RenderPipeline pipeline = new();
                if (!pipeline.BindCurrentWorld())
                    throw new InvalidOperationException("the DSDF scene did not bind to the renderer.");

                // RenderFixedFrames returns the pipeline's shared pixel buffer; copy it
                // before the next frame overwrites it.
                float4[] baseline = [.. Render(pipeline)];
                uint entity = DSDFInstancing.InstantiateAsync(metadata.ID, world).GetAwaiter().GetResult();
                Check("instancing creates an entity with the DSDF component",
                    entity != uint.MaxValue && world.GetComponent<DSDFInstance>(entity)?.asset.ID == metadata.ID);

                DSDFInstance? instance = world.GetComponent<DSDFInstance>(entity);
                Check("the instance carries material, shadow and reflection components",
                    instance != null && world.GetComponent<SDFMaterial>(entity) != null &&
                    world.GetComponent<Shadows>(entity) != null &&
                    world.GetComponent<Reflections>(entity) != null);
                Check("the DSDF instance serializes with its asset reference", () =>
                {
                    WorldData data = new(world);
                    EntityData? savedEntity = data.Entities.FirstOrDefault(candidate =>
                        candidate.Id == entity);
                    ComponentData? savedInstance = savedEntity?.Components.FirstOrDefault(
                        component => component.TypeName == typeof(DSDFInstance).FullName);
                    return savedInstance != null &&
                           savedInstance.Properties.Values.Any(value =>
                               value.Contains(metadata.ID, StringComparison.Ordinal));
                });

                Check("the instance is registered as a renderable DSDF object", () =>
                {
                    (_, SDFObjectDTO[] objects, _) = SDFRenderSystem.GetFullWorldSDFData(world);
                    SDFObjectDTO? dsdf = objects.Cast<SDFObjectDTO?>()
                        .FirstOrDefault(candidate => candidate?.type == 16);
                    return dsdf != null && dsdf.Value.dsdfInstructionCount > 0 &&
                           dsdf.Value.dsdfMaterialCount == asset.Document.Materials.Count;
                });

                float4[] rendered = [.. Render(pipeline)];
                int changed = CountChanged(baseline, rendered);
                Check("the DSDF graph renders in the exact scene path",
                    changed > width * height / 100);
                WritePng(baseline, Path.Combine(outDir, "baseline.png"));
                WritePng(rendered, Path.Combine(outDir, "dsdf.png"));

                UndoManager.Undo();
                bool undone = !world.EntityExists(entity);
                UndoManager.Redo();
                bool redone = world.EntityExists(entity) &&
                              world.GetComponent<DSDFInstance>(entity) != null;
                Check("instancing is undoable and redoable", undone && redone);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"dsdfscenetest: {ex}");
                failed++;
            }
            finally
            {
                Teardown();
            }

            return Finish(failed == 0);
        }

        private static bool Finish(bool ok)
        {
            Console.WriteLine($"dsdfscenetest: {passed} passed, {failed} failed");
            DivisionCLI.SetExitCode(ok && failed == 0 ? 0 : 1);
            return true;
        }

        private static bool Setup()
        {
            Directory.CreateDirectory(testRoot);
            WorldManager.ClearAllWorlds();
            WorldManager.EnsureDefaultWorld();
            ScriptCompilationPipeline.SetCompiler(new RoslynScriptCompiler());
            if (!ProjectManager.SaveNewProject("DSDFSceneTest", Path.Combine(testRoot, "Project")))
                return false;
            if (!WaitForScriptsToLoad()) return false;
            AssetDatabase.StopFileWatcher();
            return true;
        }

        private static void Teardown()
        {
            try
            {
                if (ProjectManager.IsCurrentLoaded) ProjectManager.CloseProject();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"dsdfscenetest: cleanup failed: {ex.Message}");
            }
            UndoManager.Clear();
            WorldManager.ClearAllWorlds();
            if (testRoot.Length == 0) return;
            try { Directory.Delete(testRoot, recursive: true); }
            catch (Exception ex) { Console.Error.WriteLine($"dsdfscenetest: could not delete temp files: {ex.Message}"); }
        }

        private static bool WaitForScriptsToLoad()
        {
            if (ScriptCompilationPipeline.CurrentLoadContext != null) return true;
            using ManualResetEventSlim loaded = new(false);
            void OnScriptsLoaded(ScriptLoadContext context) => loaded.Set();
            ScriptCompilationPipeline.ScriptsLoaded += OnScriptsLoaded;
            try { return loaded.Wait(TimeSpan.FromMinutes(2)); }
            finally { ScriptCompilationPipeline.ScriptsLoaded -= OnScriptsLoaded; }
        }

        private static World BuildScene()
        {
            World world = new("dsdf-scene-preview");
            uint environment = world.CreateEntity("Environment");
            world.AddComponent(environment, new EngineEnvironment
            {
                skyType = EngineEnvironment.SkyType.Gradient,
                bottomSkyColor = new float4(0.10f, 0.11f, 0.14f, 1f),
                middleSkyColor = new float4(0.32f, 0.40f, 0.52f, 1f),
                topSkyColor = new float4(0.16f, 0.28f, 0.52f, 1f),
                skyIntensity = 1f,
                ambientStrength = 0.22f,
            });
            uint sun = world.CreateEntity("Sun");
            world.AddComponent(sun, new Transform
            {
                rotation = new float3(45f * MathUtilities.Math.Deg2Rad,
                    -35f * MathUtilities.Math.Deg2Rad, 0f).EulerToQuaternion(),
            });
            world.AddComponent(sun, new DirectionalLight
            {
                color = new float4(1f, 0.97f, 0.92f, 1f),
                intensity = 1.6f,
            });
            uint ground = world.CreateEntity("Ground");
            world.AddComponent(ground, new Transform { position = new float3(0f, -0.5f, 0f) });
            world.AddComponent(ground, new SDFBox { size = new float3(40f, 0.5f, 40f) });
            world.AddComponent(ground, new SDFMaterial
            {
                albedoColor = new float4(0.34f, 0.36f, 0.38f, 1f),
                roughness = 0.9f,
                metallic = 0f,
                specular = 0f,
                reflectance = 0f,
            });
            world.AddComponent(ground, new Shadows { shadowStyle = Shadows.ShadowType.Soft });

            float3 cameraPosition = new(0f, 3.2f, 10f);
            float3 cameraTarget = new(0f, 1.5f, 0f);
            float3 look = (cameraTarget - cameraPosition).Normalize();
            uint camera = world.CreateEntity("Camera");
            world.AddComponent(camera, new Transform
            {
                position = cameraPosition,
                rotation = new float3(MathF.Asin(Math.Clamp(look.y, -1f, 1f)),
                    MathF.Atan2(-look.x, -look.z), 0f).EulerToQuaternion().Normalize(),
            });
            world.AddComponent(camera, new Camera
            {
                fieldOfView = 45f,
                isActive = true,
                enableDenoise = false,
                maxRaySteps = 192,
                maxShadowRaySteps = 160,
            });
            world.AddComponent(camera, new PostProcessing { enableAcesTonemapper = false });
            return world;
        }

        private static float4[] Render(RenderPipeline pipeline)
        {
            RenderPipeline.DeterministicCapture = true;
            MathUtilities.Random.Seed(12345);
            return pipeline.RenderFixedFrames(width, height, 1, 1.0 / 60.0)
                   ?? throw new InvalidOperationException("Render produced no pixels.");
        }

        private static int CountChanged(float4[] baseline, float4[] frame)
        {
            int changed = 0;
            for (int i = 0; i < baseline.Length && i < frame.Length; i++)
            {
                float difference = MathF.Abs(baseline[i].x - frame[i].x) +
                                   MathF.Abs(baseline[i].y - frame[i].y) +
                                   MathF.Abs(baseline[i].z - frame[i].z);
                if (difference > 0.05f) changed++;
            }
            return changed;
        }

        private static void WritePng(float4[] pixels, string path)
        {
            using SKBitmap bitmap = new(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
            byte[] bytes = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float4 pixel = pixels[(height - 1 - y) * width + x];
                    int index = (y * width + x) * 4;
                    bytes[index + 0] = ToByte(pixel.x);
                    bytes[index + 1] = ToByte(pixel.y);
                    bytes[index + 2] = ToByte(pixel.z);
                    bytes[index + 3] = 255;
                }
            }
            Marshal.Copy(bytes, 0, bitmap.GetPixels(), bytes.Length);
            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData data = image.Encode(SKEncodedImageFormat.Png, 90);
            using FileStream stream = File.Create(path);
            data.SaveTo(stream);
        }

        private static byte ToByte(float value) =>
            (byte)Math.Clamp((int)(Math.Clamp(value, 0f, 1f) * 255f), 0, 255);

        private static void Check(string name, bool passed) => Check(name, () => passed);

        private static void Check(string name, Func<bool> check)
        {
            try
            {
                if (check())
                {
                    passed++;
                    Console.WriteLine($"  PASS  {name}");
                }
                else
                {
                    failed++;
                    Console.WriteLine($"  FAIL  {name}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  FAIL  {name} ({ex.GetType().Name}: {ex.Message})");
            }
        }

        private static string GetString(string[] args, string name, string fallback)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
        }

        private static int GetInt(string[] args, string name, int fallback)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length &&
                   int.TryParse(args[index + 1], out int value) ? value : fallback;
        }
    }
}
