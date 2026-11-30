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
using DivisionEngine.Editor.Editing;
using DivisionEngine.Editor.Undo;
using DivisionEngine.MathLib;
using DivisionEngine.MathUtilities;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Scripting;
using DivisionEngine.Rendering;
using DivisionEngine.Serialization;
using DivisionEngine.Settings;
using DivisionEngine.Systems;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// End-to-end check for the custom post-process effect system, invoked as
    /// <c>DivisionEngine.Editor.exe --cli custompost</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The test authoring path is the real one: it writes a throwaway project with a
    /// script-asset lens-distortion shader and component, loads the project through
    /// <see cref="ProjectManager"/> so the normal Roslyn script pipeline compiles them,
    /// then adds the effect to the camera and renders before/after frames.
    /// </para>
    /// <para>
    /// It verifies four separate behaviours:
    /// </para>
    /// <list type="number">
    ///   <item>a runtime-compiled <c>[CustomPostProcess]</c> shader drives the camera image;</item>
    ///   <item>disabling the component leaves the image untouched;</item>
    ///   <item>editing the shader source and recompiling replaces the compiled shader
    ///         even when the world (and therefore the old component type) is kept alive;</item>
    ///   <item>a shader that violates the contract is reported and skipped without
    ///         taking down the rest of the post stage, and succeeds again after a fix.</item>
    /// </list>
    /// </remarks>
    internal static class CustomPostProcessTest
    {
        private const string ProjectName = "CustomPostTest";

        private const string ShaderSource = """
            using DivisionEngine;
            using DivisionEngine.Graphics;
            using DivisionEngine.MathLib;
            using DivisionEngine.Rendering;

            [Shader]
            [CustomPostProcess]
            public struct LensDistortionShader
            {
                public float width;
                public float height;
                public float aspect;
                public float intensity;

                [ShaderResource] public RWTexture2D<float4> inputTexture;
                [ShaderResource] public RWTexture2D<float4> outputTexture;

                [Kernel(8, 8, 1)]
                public void Execute(uint3 id)
                {
                    int2 pixel = new int2((int)id.x, (int)id.y);
                    if (pixel.x >= width || pixel.y >= height) return;

                    float2 uv = new float2((pixel.x + 0.5f) / width, (pixel.y + 0.5f) / height);
                    float2 center = new float2(0.5f, 0.5f);
                    float2 delta = uv - center;
                    delta.x *= aspect;
                    float r2 = math.dot(delta, delta);
                    float2 distorted = center + delta * (1f + intensity * r2);
                    distorted.x = center.x + (distorted.x - center.x) / aspect;

                    int2 source = new int2(
                        (int)(math.saturate(distorted.x) * (width - 1)),
                        (int)(math.saturate(distorted.y) * (height - 1)));

                    outputTexture[pixel] = inputTexture[source];
                }
            }
            """;

        private const string TintedShaderSource = """
            using DivisionEngine;
            using DivisionEngine.Graphics;
            using DivisionEngine.MathLib;
            using DivisionEngine.Rendering;

            [Shader]
            [CustomPostProcess]
            public struct LensDistortionShader
            {
                public float width;
                public float height;
                public float aspect;
                public float intensity;

                [ShaderResource] public RWTexture2D<float4> inputTexture;
                [ShaderResource] public RWTexture2D<float4> outputTexture;

                [Kernel(8, 8, 1)]
                public void Execute(uint3 id)
                {
                    int2 pixel = new int2((int)id.x, (int)id.y);
                    if (pixel.x >= width || pixel.y >= height) return;

                    float2 uv = new float2((pixel.x + 0.5f) / width, (pixel.y + 0.5f) / height);
                    float2 center = new float2(0.5f, 0.5f);
                    float2 delta = uv - center;
                    delta.x *= aspect;
                    float r2 = math.dot(delta, delta);
                    float2 distorted = center + delta * (1f + intensity * r2);
                    distorted.x = center.x + (distorted.x - center.x) / aspect;

                    int2 source = new int2(
                        (int)(math.saturate(distorted.x) * (width - 1)),
                        (int)(math.saturate(distorted.y) * (height - 1)));

                    outputTexture[pixel] = inputTexture[source] * new float4(1.0f, 0.6f, 0.3f, 1.0f);
                }
            }
            """;

        // Third variant used by the world-reload test: a distinct green tint proves the
        // newly compiled shader is active after ProjectManager rebuilds the world.
        private const string WorldReloadShaderSource = """
            using DivisionEngine;
            using DivisionEngine.Graphics;
            using DivisionEngine.MathLib;
            using DivisionEngine.Rendering;

            [Shader]
            [CustomPostProcess]
            public struct LensDistortionShader
            {
                public float width;
                public float height;
                public float aspect;
                public float intensity;

                [ShaderResource] public RWTexture2D<float4> inputTexture;
                [ShaderResource] public RWTexture2D<float4> outputTexture;

                [Kernel(8, 8, 1)]
                public void Execute(uint3 id)
                {
                    int2 pixel = new int2((int)id.x, (int)id.y);
                    if (pixel.x >= width || pixel.y >= height) return;

                    float2 uv = new float2((pixel.x + 0.5f) / width, (pixel.y + 0.5f) / height);
                    float2 center = new float2(0.5f, 0.5f);
                    float2 delta = uv - center;
                    delta.x *= aspect;
                    float r2 = math.dot(delta, delta);
                    float2 distorted = center + delta * (1f + intensity * r2);
                    distorted.x = center.x + (distorted.x - center.x) / aspect;

                    int2 source = new int2(
                        (int)(math.saturate(distorted.x) * (width - 1)),
                        (int)(math.saturate(distorted.y) * (height - 1)));

                    outputTexture[pixel] = inputTexture[source] * new float4(0.3f, 1.0f, 0.4f, 1.0f);
                }
            }
            """;

        // Compiles as valid C#, but violates the custom post-process contract: there is
        // no outputTexture. The engine must report and skip it instead of crashing.
        private const string BrokenShaderSource = """
            using DivisionEngine;
            using DivisionEngine.Graphics;
            using DivisionEngine.MathLib;
            using DivisionEngine.Rendering;

            [Shader]
            [CustomPostProcess]
            public struct LensDistortionShader
            {
                public float width;
                public float height;
                public float aspect;
                public float intensity;

                [ShaderResource] public RWTexture2D<float4> inputTexture;

                [Kernel(8, 8, 1)]
                public void Execute(uint3 id)
                {
                    int2 pixel = new int2((int)id.x, (int)id.y);
                    if (pixel.x >= width || pixel.y >= height) return;
                    float4 value = inputTexture[pixel];
                    if (value.x < -1000f) inputTexture[pixel] = value;
                }
            }
            """;

        private const string ComponentSource = """
            using DivisionEngine.Components.FieldAttributes;
            using DivisionEngine.Components.SDFs.Effects;
            using DivisionEngine.Rendering;

            [CustomPostProcess(typeof(LensDistortionShader))]
            public class LensDistortion : CustomPostProcessComponent
            {
                [Range(-0.5f, 0.5f)] public float intensity = 0.25f;
            }
            """;

        private const string VignetteShaderSource = """
            using DivisionEngine;
            using DivisionEngine.Graphics;
            using DivisionEngine.MathLib;
            using DivisionEngine.Rendering;

            [Shader]
            [CustomPostProcess]
            public struct EdgeVignetteShader
            {
                public float width;
                public float height;
                public float strength;

                [ShaderResource] public RWTexture2D<float4> inputTexture;
                [ShaderResource] public RWTexture2D<float4> outputTexture;

                [Kernel(8, 8, 1)]
                public void Execute(uint3 id)
                {
                    int2 pixel = new int2((int)id.x, (int)id.y);
                    if (pixel.x >= width || pixel.y >= height) return;

                    float2 uv = new float2((pixel.x + 0.5f) / width, (pixel.y + 0.5f) / height);
                    float2 delta = uv - new float2(0.5f, 0.5f);
                    float vignette = math.saturate(1f - strength * math.dot(delta, delta) * 3f);
                    outputTexture[pixel] = inputTexture[pixel] * vignette;
                }
            }
            """;

        private const string VignetteComponentSource = """
            using DivisionEngine.Components.FieldAttributes;
            using DivisionEngine.Components.SDFs.Effects;
            using DivisionEngine.Rendering;

            [CustomPostProcess(typeof(EdgeVignetteShader))]
            public class EdgeVignette : CustomPostProcessComponent
            {
                [Range(0f, 1f)] public float strength = 0.8f;
            }
            """;

        // Editor-folder script: proves the custom component editor registry can load
        // and instantiate a user-authored editor, not just the built-in one.
        private const string CustomEditorSource = """
            using Avalonia.Controls;
            using DivisionEngine.Editor.Editing;

            [CustomComponentEditor(typeof(LensDistortion))]
            public class LensDistortionEditor : IComponentEditor
            {
                public Control BuildEditor(ComponentEditorContext context)
                    => new TextBlock { Text = "Lens distortion" };
            }
            """;

        private static int passed;
        private static int failed;

        public static bool Run(string[] args)
        {
            int width = GetInt(args, "--width", 640);
            int height = GetInt(args, "--height", 360);
            string artifactRoot = Path.Combine(
                System.Environment.CurrentDirectory, "artifacts", "custom-post");
            string projectDirectory = Path.Combine(artifactRoot, ProjectName);

            Console.WriteLine($"custompost: lens distortion end-to-end test at {width}x{height}");
            Console.WriteLine($"custompost: project {projectDirectory}");

            passed = 0;
            failed = 0;

            try
            {
                PrepareProject(projectDirectory);

                uint cameraEntity = RenderSceneAndDistort(
                    projectDirectory, width, height, out DiffStats distortion,
                    out float centerPixelDifference, out bool disabledIsExact,
                    out bool reloadChanged, out bool errorWasReportedAndIsolated,
                    out bool recoveredAfterFix);

                Console.WriteLine();
                Console.WriteLine($"custompost: {passed} passed, {failed} failed");
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{{\"pass\":{0},\"width\":{1},\"height\":{2},\"camera\":{3}," +
                    "\"distortionMaxDiff\":{4},\"distortionChangedPct\":{5:F2}," +
                    "\"centerPixelDiff\":{6},\"disabledExact\":{7}," +
                    "\"reloadChanged\":{8},\"errorReported\":{9},\"recovered\":{10}}}",
                    failed == 0, width, height, cameraEntity,
                    distortion.MaxDiff, distortion.Changed * 100.0 / distortion.TotalPixels,
                    centerPixelDifference, disabledIsExact, reloadChanged,
                    errorWasReportedAndIsolated, recoveredAfterFix));

                DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"custompost: FAILED with an exception: {ex}");
                DivisionCLI.SetExitCode(1);
            }

            return true;
        }

        #region project setup

        private static void PrepareProject(string projectDirectory)
        {
            if (Directory.Exists(projectDirectory)) Directory.Delete(projectDirectory, true);
            Directory.CreateDirectory(Path.Combine(projectDirectory, "Assets", "Scripts"));
            Directory.CreateDirectory(Path.Combine(projectDirectory, "Assets", "Editor"));

            // The editor installs the Roslyn compiler during App startup; CLI commands
            // bypass that path, so a project-loading test has to install it explicitly.
            // Without this the pipeline uses NullScriptCompiler and produces no assembly.
            ScriptCompilationPipeline.SetCompiler(new RoslynScriptCompiler());

            // Deterministic timing, no checkerboard, no denoise, no AA: the only
            // difference between the frames compared below is the custom effect.
            RenderPipeline.DeterministicCapture = true;
            RenderPipeline.ForceCenteredSampling = true;
            RenderPipeline.SampleCountOverride = 1;
            MathUtilities.Random.Seed(12345);

            World world = CreateDeterministicScene();

            // Write the project exactly like a project saved by the editor: a .divp and
            // the current world's .wld. The script assets are written before loading so
            // the same asset scan and Roslyn compile path the editor uses is exercised.
            File.WriteAllText(
                Path.Combine(projectDirectory, $"{ProjectName}.divp"),
                Serialize.Default(new DivisionProject(ProjectName)));
            File.WriteAllText(
                Path.Combine(projectDirectory, "default.wld"),
                Serialize.Default(WorldData.Current));

            WriteScripts(projectDirectory, ShaderSource);
        }

        /// <summary>
        /// Builds a small scene with no stochastic renderer features (no terrain
        /// streaming, reflections, refractions, denoise or CTSS). Consecutive frames of
        /// this scene are bit-identical, which is what lets the test distinguish the
        /// custom effect from renderer noise.
        /// </summary>
        private static World CreateDeterministicScene()
        {
            World world = new("default");
            world.RegisterAllSystems();

            uint camera = world.CreateEntity("Camera");
            world.AddComponent(camera, new Transform { position = new float3(0f, 0f, 6f) });
            world.AddComponent(camera, new Camera
            {
                isActive = true,
                fieldOfView = 60f,
                enableDenoise = false,
                enableTemporalDenoise = false,
                antiAliasing = Camera.AntiAliasingMode.None,
            });
            world.AddComponent(camera, new PostProcessing());

            uint environment = world.CreateEntity("Environment");
            world.AddComponent(environment, new DivisionEngine.Components.Environment
            {
                skyType = DivisionEngine.Components.Environment.SkyType.Gradient,
                skyIntensity = 1f,
                ambientStrength = 0.2f,
            });

            uint sun = world.CreateEntity("Sun");
            world.AddComponent(sun, new Transform
            {
                rotation = new float3(
                    35f * DivisionEngine.MathUtilities.Math.Deg2Rad,
                    -25f * DivisionEngine.MathUtilities.Math.Deg2Rad,
                    0f).EulerToQuaternion(),
            });
            world.AddComponent(sun, new DirectionalLight());

            uint sphere = world.CreateEntity("Sphere");
            world.AddComponent(sphere, new Transform { position = new float3(0f, 0f, 0f) });
            world.AddComponent(sphere, new SDFSphere { radius = 1.5f });
            world.AddComponent(sphere, new SDFMaterial
            {
                albedoColor = new float4(0.2f, 0.7f, 0.8f, 1f),
                roughness = 0.35f,
                metallic = 0.1f,
            });

            uint box = world.CreateEntity("Box");
            world.AddComponent(box, new Transform
            {
                position = new float3(2.6f, 0.4f, 0.8f),
                rotation = new float3(0.35f, 0.6f, 0.1f).EulerToQuaternion(),
            });
            world.AddComponent(box, new SDFRoundedBox
            {
                size = new float3(1.2f, 1.2f, 1.2f),
                bevel = 0.15f,
            });
            world.AddComponent(box, new SDFMaterial
            {
                albedoColor = new float4(0.9f, 0.4f, 0.25f, 1f),
                roughness = 0.5f,
                metallic = 0f,
            });

            WorldManager.SetWorld(world);
            WorldManager.SwitchWorld(world.Name);
            return world;
        }

        private static void WriteScripts(string projectDirectory, string shaderSource)
        {
            string scripts = Path.Combine(projectDirectory, "Assets", "Scripts");
            File.WriteAllText(Path.Combine(scripts, "LensDistortionShader.cs"), shaderSource);
            File.WriteAllText(Path.Combine(scripts, "LensDistortion.cs"), ComponentSource);
            File.WriteAllText(Path.Combine(scripts, "EdgeVignetteShader.cs"), VignetteShaderSource);
            File.WriteAllText(Path.Combine(scripts, "EdgeVignette.cs"), VignetteComponentSource);

            string editorScripts = Path.Combine(projectDirectory, "Assets", "Editor");
            File.WriteAllText(Path.Combine(editorScripts, "LensDistortionEditor.cs"), CustomEditorSource);
        }

        /// <summary>
        /// Writes the scripts and waits for the editor's normal file-watcher/debounced
        /// compile, rather than calling RefreshAndCompileAsync directly. The explicit
        /// call can race a debounced compile and return the previous result while the
        /// new source is still queued, which makes a reload test silently reuse the old
        /// assembly.
        /// </summary>
        private static ScriptCompileResult WriteScriptsAndCompile(
            string projectDirectory, string shaderSource)
        {
            // Let any compile already triggered by the previous write finish, including
            // its 500 ms debounce window, before changing the source again.
            Thread.Sleep(750);

            using ManualResetEventSlim finished = new(false);
            ScriptCompileResult? result = null;

            void OnCompleted(ScriptCompileResult completed)
            {
                result = completed;
                finished.Set();
            }

            ScriptCompilationPipeline.CompilationCompleted += OnCompleted;
            try
            {
                WriteScripts(projectDirectory, shaderSource);
                if (!finished.Wait(TimeSpan.FromMinutes(3)))
                    throw new TimeoutException("Timed out waiting for the script pipeline to recompile.");

                // Drain the debounce timer so the next write cannot race a second compile
                // of the source we just tested.
                Thread.Sleep(750);
                return result!;
            }
            finally
            {
                ScriptCompilationPipeline.CompilationCompleted -= OnCompleted;
            }
        }

        private static bool LoadProjectAndCompile(string projectDirectory)
        {
            using ManualResetEventSlim compileFinished = new(false);
            ScriptCompileResult? result = null;

            void OnCompilationCompleted(ScriptCompileResult completed)
            {
                result = completed;
                compileFinished.Set();
            }

            ScriptCompilationPipeline.CompilationCompleted += OnCompilationCompleted;
            try
            {
                if (!ProjectManager.LoadProject(projectDirectory))
                {
                    Console.Error.WriteLine("custompost: ProjectManager.LoadProject failed.");
                    return false;
                }

                if (!compileFinished.Wait(TimeSpan.FromMinutes(3)))
                {
                    Console.Error.WriteLine("custompost: script compilation did not finish in time.");
                    return false;
                }
            }
            finally
            {
                ScriptCompilationPipeline.CompilationCompleted -= OnCompilationCompleted;
            }

            if (result is null || !result.Success)
            {
                Console.Error.WriteLine("custompost: script compilation failed:");
                if (result is not null)
                {
                    foreach (ScriptDiagnostic diagnostic in result.Diagnostics)
                        Console.Error.WriteLine($"  {diagnostic}");
                }
                return false;
            }

            // The project pipeline reloads the world once the first compile lands.
            // CompilationCompleted is raised after ScriptsLoaded, so the world is ready.
            return WorldManager.CurrentWorld is not null;
        }

        #endregion

        #region scene test

        private static uint RenderSceneAndDistort(
            string projectDirectory,
            int width,
            int height,
            out DiffStats distortion,
            out float centerPixelDifference,
            out bool disabledIsExact,
            out bool reloadChanged,
            out bool errorWasReportedAndIsolated,
            out bool recoveredAfterFix)
        {
            distortion = default;
            centerPixelDifference = 0f;
            disabledIsExact = false;
            reloadChanged = false;
            errorWasReportedAndIsolated = false;
            recoveredAfterFix = false;

            if (!LoadProjectAndCompile(projectDirectory))
                throw new InvalidOperationException("The test project's scripts did not compile.");

            World world = WorldManager.CurrentWorld!;
            int cameraCount = world.QueryData<Camera>().Count();
            Console.WriteLine($"custompost: world '{world.Name}', entities={world.entities.Count}, cameras={cameraCount}");

            uint cameraEntity = FindCameraEntity(world);
            if (cameraEntity == uint.MaxValue)
            {
                foreach ((uint id, Camera camera) in world.QueryData<Camera>())
                    Console.WriteLine($"  camera entity {id}: active={camera.isActive}, components={world.GetAllComponents(id).Count}");
                foreach (uint entity in world.entities)
                    Console.WriteLine($"  entity {entity}: {string.Join(",", world.GetAllComponents(entity).Select(c => c.GetType().Name))}");

                throw new InvalidOperationException("No camera entity found in the loaded project world.");
            }

            // Resolve the script type from the collectible script context, exactly as the
            // editor sees it, then add the effect component to the camera.
            Assembly playerAssembly = ScriptCompilationPipeline.CurrentLoadContext!
                .GetAssembly($"{ProjectName}.Player")
                ?? throw new InvalidOperationException("Compiled player assembly was not loaded.");
            Type effectType = playerAssembly.GetType("LensDistortion", throwOnError: true)!;
            Type shaderType = playerAssembly.GetType("LensDistortionShader", throwOnError: true)!;

            CustomPostProcessComponent effect =
                (CustomPostProcessComponent)Activator.CreateInstance(effectType)!;
            effect.enabled = false;
            SetFloatField(effect, "intensity", 0.35f);
            world.AddComponent(cameraEntity, effect);

            RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld())
                throw new InvalidOperationException("Could not bind the project world.");

            // Warm up shader/texture creation before the measured frames. Captures use a
            // zero time step so time-based scene animation cannot contaminate the diff.
            pipeline.RenderFixedFrames(width, height, 2, 1.0 / 60.0);
            float4[] baseline = [.. pipeline.RenderFixedFrames(width, height, 1, 0.0)!];

            // Disabled effect: the custom chain is skipped entirely. Rendering again
            // proves the toggle leaves the image bit-identical.
            float4[] disabled = [.. pipeline.RenderFixedFrames(width, height, 1, 0.0)!];
            disabledIsExact = PixelsEqual(baseline, disabled);
            Check("disabled custom effect leaves the frame untouched", disabledIsExact);

            // Enable the effect and render the same fixed moment.
            effect.enabled = true;
            float4[] distorted = [.. pipeline.RenderFixedFrames(width, height, 1, 0.0)!];

            distortion = Compare(baseline, distorted, width);
            centerPixelDifference = PixelDifference(
                baseline, distorted, (height / 2) * width + width / 2);

            SavePng(Path.Combine(Path.GetDirectoryName(projectDirectory)!, "lens-before.png"),
                width, height, baseline);
            SavePng(Path.Combine(Path.GetDirectoryName(projectDirectory)!, "lens-after.png"),
                width, height, distorted);

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "custompost: distortion max={0} mean={1:F3} changed={2}/{3} ({4:F2}%), centerPixel={5:F2} LSB",
                distortion.MaxDiff, distortion.MeanDiff, distortion.Changed, distortion.TotalPixels,
                distortion.Changed * 100.0 / distortion.TotalPixels, centerPixelDifference));

            Check("enabled lens distortion changes the frame", distortion.MaxDiff >= 12 && distortion.Changed > 0);
            Check("lens distortion leaves the screen center stable", centerPixelDifference <= 2f);
            Check("lens distortion is registered as a custom effect",
                CustomPostProcessRegistry.GetEffectInfo(effectType) is not null);
            Check("lens distortion shader compiled",
                CustomPostProcessRegistry.GetShaderError(shaderType.FullName!) is null);
            Check("custom effect is discovered by the effect registry",
                CustomPostProcessRegistry.Effects.Any(
                    e => e.ComponentTypeName == effectType.FullName));

            // Base fields (enabled/sortOrder) and the effect's own fields must survive
            // the normal world save/load format, or per-camera settings would vanish.
            WorldData roundTrip = Deserialize.Default<WorldData>(
                Serialize.Default(WorldData.Current))!;
            ComponentData? serializedEffect = roundTrip.Entities
                .FirstOrDefault(e => e.Id == cameraEntity)?.Components
                .FirstOrDefault(c => c.TypeName == effectType.FullName);
            bool effectSerialized =
                serializedEffect is not null &&
                serializedEffect.Properties.TryGetValue("enabled", out string? enabledText) &&
                enabledText == "True" &&
                serializedEffect.Properties.ContainsKey("sortOrder") &&
                serializedEffect.Properties.TryGetValue("intensity", out string? intensityText) &&
                float.TryParse(intensityText, NumberStyles.Float, CultureInfo.InvariantCulture,
                    out float intensityValue) &&
                System.Math.Abs(intensityValue - 0.35f) < 0.0001f;

            bool effectDeserialized = false;
            if (serializedEffect is not null)
            {
                var restored = (CustomPostProcessComponent)Activator.CreateInstance(effectType)!;
                Deserialize.SetComponentProperties(restored, serializedEffect.Properties);
                var intensityField = effectType.GetField("intensity")!;
                effectDeserialized = restored.enabled &&
                                     restored.sortOrder == 0 &&
                                     System.Math.Abs((float)intensityField.GetValue(restored)! - 0.35f) < 0.0001f;
            }

            Check("custom effect settings serialize through the world format", effectSerialized);
            Check("custom effect settings deserialize into a live component", effectDeserialized);
            Check("PostProcessing has a registered custom editor",
                ComponentEditorRegistry.TryGet(typeof(PostProcessing), out IComponentEditor? postEditor) &&
                postEditor is PostProcessingEditor);
            Check("script-authored custom editor is discovered",
                ComponentEditorRegistry.TryGet(effectType, out IComponentEditor? effectEditor) &&
                effectEditor?.GetType().Name == "LensDistortionEditor");

            // --- Multiple effects: chain order is observable --------------------------------
            Type vignetteType = playerAssembly.GetType("EdgeVignette", throwOnError: true)!;
            CustomPostProcessComponent vignette =
                (CustomPostProcessComponent)Activator.CreateInstance(vignetteType)!;
            vignette.sortOrder = 10;
            SetFloatField(vignette, "strength", 0.8f);
            world.AddComponent(cameraEntity, vignette);
            effect.sortOrder = 0;

            float4[] lensThenVignette = [.. pipeline.RenderFixedFrames(width, height, 1, 0.0)!];

            // Same two effects, opposite order, through the exact undo command the
            // PostProcessing inspector's up/down buttons use.
            UndoManager.Execute(new ReorderCustomPostProcessCommand(cameraEntity,
            [
                (effectType, 0, 10),
                (vignetteType, 10, 0),
            ]));
            float4[] vignetteThenLens = [.. pipeline.RenderFixedFrames(width, height, 1, 0.0)!];
            DiffStats orderDiff = Compare(lensThenVignette, vignetteThenLens, width);

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "custompost: order swap max={0} mean={1:F3} changed={2}", orderDiff.MaxDiff,
                orderDiff.MeanDiff, orderDiff.Changed));
            Check("custom effect order changes the composed image", orderDiff.MaxDiff > 1);

            world.RemoveComponent(cameraEntity, vignetteType);

            // --- Hot reload: edit the shader, recompile, keep the old component type ---------
            // ReloadWorldOnRecompile is disabled so the live component instance is the one
            // from the previous assembly. The registry must resolve the new shader by name
            // and the post stage must recompile it.
            bool previousReloadSetting = EngineSettings.Instance.ReloadWorldOnRecompile;
            EngineSettings.Instance.ReloadWorldOnRecompile = false;

            try
            {
                ScriptCompileResult reloadResult = WriteScriptsAndCompile(
                    projectDirectory, TintedShaderSource);
                if (!reloadResult.Success)
                {
                    Console.Error.WriteLine("custompost: hot-reload compile failed.");
                    foreach (ScriptDiagnostic diagnostic in reloadResult.Diagnostics)
                        Console.Error.WriteLine($"  {diagnostic}");
                }
                else
                {
                    CustomPostProcessComponent liveEffect =
                        FindEffect(world, cameraEntity, effectType.FullName!) ?? effect;
                    liveEffect.enabled = true;
                    SetFloatField(liveEffect, "intensity", 0.35f);

                    float4[] reloaded = [.. pipeline.RenderFixedFrames(width, height, 1, 0.0)!];
                    DiffStats reloadDiff = Compare(distorted, reloaded, width);
                    reloadChanged = reloadDiff.MaxDiff >= 12 && reloadDiff.Changed > 0;

                    SavePng(Path.Combine(Path.GetDirectoryName(projectDirectory)!, "lens-reloaded.png"),
                        width, height, reloaded);

                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "custompost: hot reload max={0} mean={1:F3} changed={2} (old type kept: {3})",
                        reloadDiff.MaxDiff, reloadDiff.MeanDiff, reloadDiff.Changed,
                        liveEffect.GetType() == effectType));

                    Check("editing the shader hot-reloads the effect output", reloadChanged);
                    Check("shader reload keeps the old component instance working",
                        liveEffect.GetType() == effectType);
                }

                // --- World reload (the editor's default Reload World On Recompile) ----------
                // The snapshot/restore path must bring the effect component back with its
                // saved fields and drive the newly compiled shader.
                EngineSettings.Instance.ReloadWorldOnRecompile = true;
                ScriptCompileResult worldReloadResult = WriteScriptsAndCompile(
                    projectDirectory, WorldReloadShaderSource);
                if (worldReloadResult.Success)
                {
                    world = WorldManager.CurrentWorld!;
                    cameraEntity = FindCameraEntity(world);
                    pipeline.BindCurrentWorld();

                    CustomPostProcessComponent? restored =
                        FindEffect(world, cameraEntity, effectType.FullName!);
                    bool settingsPreserved =
                        restored is not null &&
                        restored.enabled &&
                        restored.sortOrder == 10 &&
                        restored.GetType().GetField("intensity") is FieldInfo restoredIntensity &&
                        System.Math.Abs((float)restoredIntensity.GetValue(restored)! - 0.35f) < 0.0001f;

                    if (restored is not null)
                    {
                        restored.enabled = true;
                        SetFloatField(restored, "intensity", 0.35f);
                    }

                    float4[] reloadedWorld = [.. pipeline.RenderFixedFrames(width, height, 1, 0.0)!];
                    DiffStats worldReloadDiff = Compare(distorted, reloadedWorld, width);

                    SavePng(Path.Combine(Path.GetDirectoryName(projectDirectory)!, "lens-world-reload.png"),
                        width, height, reloadedWorld);

                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "custompost: world reload max={0} mean={1:F3} changed={2}, settings preserved={3}",
                        worldReloadDiff.MaxDiff, worldReloadDiff.MeanDiff, worldReloadDiff.Changed,
                        settingsPreserved));

                    Check("world reload preserves custom effect settings", settingsPreserved);
                    Check("world-reloaded effect uses the newly compiled shader",
                        worldReloadDiff.MaxDiff >= 12 && worldReloadDiff.Changed > 0);
                }

                // Keep the world stable for the contract-failure/recovery checks below.
                EngineSettings.Instance.ReloadWorldOnRecompile = false;

                // --- Contract failure: valid C# shader without an outputTexture -------------
                ScriptCompileResult brokenResult = WriteScriptsAndCompile(
                    projectDirectory, BrokenShaderSource);
                if (!brokenResult.Success)
                {
                    // A script error would also be a valid failure mode, but the point of
                    // this case is that the contract violation is caught after compilation.
                    errorWasReportedAndIsolated = false;
                    Console.Error.WriteLine("custompost: broken shader did not compile as C# (unexpected).");
                }
                else
                {
                    CustomPostProcessComponent liveEffect =
                        FindEffect(world, cameraEntity, effectType.FullName!) ?? effect;
                    liveEffect.enabled = true;

                    float4[] afterError = [.. pipeline.RenderFixedFrames(width, height, 1, 0.0)!];
                    DiffStats errorIsolation = Compare(baseline, afterError, width);
                    string? error = CustomPostProcessRegistry.GetShaderError(shaderType.FullName!);

                    errorWasReportedAndIsolated =
                        error is not null &&
                        errorIsolation.MaxDiff <= 1;

                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "custompost: broken contract maxDiffFromBaseline={0}, reported={1}",
                        errorIsolation.MaxDiff, error is not null));

                    Check("shader contract violation is reported", error is not null);
                    Check("broken custom effect is skipped without taking down the frame",
                        errorIsolation.MaxDiff <= 1);

                    // Recovery: restore the good shader and prove the effect comes back.
                    ScriptCompileResult fixedResult = WriteScriptsAndCompile(
                        projectDirectory, TintedShaderSource);
                    if (fixedResult.Success)
                    {
                        liveEffect.enabled = true;
                        float4[] recovered = [.. pipeline.RenderFixedFrames(width, height, 1, 0.0)!];
                        DiffStats recoveryDiff = Compare(baseline, recovered, width);
                        recoveredAfterFix = recoveryDiff.MaxDiff >= 12 &&
                                            CustomPostProcessRegistry.GetShaderError(shaderType.FullName!) is null;

                        Check("custom effect recovers after the shader is fixed", recoveredAfterFix);
                    }
                }
            }
            finally
            {
                EngineSettings.Instance.ReloadWorldOnRecompile = previousReloadSetting;
            }

            return cameraEntity;
        }

        #endregion

        #region helpers

        private static uint FindCameraEntity(World world)
        {
            foreach ((uint id, Camera camera) in world.QueryData<Camera>())
            {
                if (id == EditorCamera.EditorCameraId) continue;
                if (world.HasComponent<PostProcessing>(id)) return id;
            }

            foreach ((uint id, Camera _) in world.QueryData<Camera>())
                if (id != EditorCamera.EditorCameraId) return id;

            return uint.MaxValue;
        }

        private static CustomPostProcessComponent? FindEffect(World world, uint entityId, string typeName)
        {
            foreach (IComponent component in world.GetAllComponents(entityId))
            {
                if (component is CustomPostProcessComponent effect &&
                    string.Equals(component.GetType().FullName, typeName, StringComparison.Ordinal))
                {
                    return effect;
                }
            }

            return null;
        }

        private static void SetFloatField(IComponent component, string fieldName, float value)
        {
            FieldInfo field = component.GetType().GetField(fieldName,
                BindingFlags.Public | BindingFlags.Instance)
                ?? throw new InvalidOperationException($"Field '{fieldName}' not found on {component.GetType().Name}.");
            field.SetValue(component, value);
        }

        private readonly record struct DiffStats(
            int MaxDiff,
            double MeanDiff,
            int Changed,
            int TotalPixels);

        private static DiffStats Compare(float4[] a, float4[] b, int width)
        {
            int maxDiff = 0;
            int changed = 0;
            double total = 0;
            int pixels = a.Length;

            for (int i = 0; i < pixels; i++)
            {
                int pixelDiff = PixelDifference(a, b, i);
                if (pixelDiff > maxDiff) maxDiff = pixelDiff;
                if (pixelDiff > 1) changed++;
                total += pixelDiff;
            }

            return new DiffStats(maxDiff, total / pixels, changed, pixels);
        }

        private static int PixelDifference(float4[] a, float4[] b, int index)
        {
            float4 left = a[index];
            float4 right = b[index];
            float dx = System.Math.Abs(left.x - right.x);
            float dy = System.Math.Abs(left.y - right.y);
            float dz = System.Math.Abs(left.z - right.z);
            float diff = System.Math.Max(dx, System.Math.Max(dy, dz));
            return (int)System.Math.Round(System.Math.Clamp(diff, 0f, 1f) * 255f);
        }

        private static bool PixelsEqual(float4[] a, float4[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i].x != b[i].x || a[i].y != b[i].y || a[i].z != b[i].z)
                    return false;
            }
            return true;
        }

        private static void SavePng(string path, int width, int height, float4[] pixels)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

            using SKBitmap bitmap = new(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
            byte[] bytes = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float4 p = pixels[(height - 1 - y) * width + x];
                    int offset = (y * width + x) * 4;
                    bytes[offset + 0] = (byte)System.Math.Clamp((int)(p.x * 255f), 0, 255);
                    bytes[offset + 1] = (byte)System.Math.Clamp((int)(p.y * 255f), 0, 255);
                    bytes[offset + 2] = (byte)System.Math.Clamp((int)(p.z * 255f), 0, 255);
                    bytes[offset + 3] = 255;
                }
            }

            Marshal.Copy(bytes, 0, bitmap.GetPixels(), bytes.Length);
            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData data = image.Encode(SKEncodedImageFormat.Png, 95);
            using FileStream stream = File.Create(path);
            data.SaveTo(stream);
        }

        private static void Check(string name, bool condition)
        {
            if (condition)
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

        private static int GetInt(string[] args, string name, int fallback)
        {
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if (!string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) continue;
                if (int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                    return value;
            }
            return fallback;
        }

        #endregion
    }
}
