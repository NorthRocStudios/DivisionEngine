//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// `DivisionEngine.Editor.exe --cli fractaltest` - renders the built-in fractal SDFs
// (Mandelbulb, Menger sponge, Mandelbox) and checks that they shade cleanly and take
// part in the CTSS anti-aliasing path.
//
using DivisionEngine.Components;
using DivisionEngine.Components.Lights;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Components.SDFs.Fractals;
using DivisionEngine.Components.SDFs.Primitives;
using DivisionEngine.MathUtilities;
using DivisionEngine.Rendering;
using DivisionEngine.Settings;
using SkiaSharp;
using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using EngineEnvironment = DivisionEngine.Components.Environment;
using Math = System.Math;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Headless regression and reference-image checks for the classic fractal SDF
    /// components. Invoked as <c>DivisionEngine.Editor.exe --cli fractaltest</c>.
    /// </summary>
    internal static class FractalTest
    {
        private static int width = 480;
        private static int height = 360;
        private static string artifactDirectory = string.Empty;
        private static int captureMaxSteps = 384;
        private static int captureDebugMode = 0;
        private static float captureCameraDistance = 6.5f;
        private static int passed;
        private static int failed;

        /// <summary>Runs the fractal rendering checks.</summary>
        /// <param name="args">CLI arguments: --width, --height, --out-dir, --scene.</param>
        /// <returns>True when the command was handled.</returns>
        public static bool Run(string[] args)
        {
            passed = 0;
            failed = 0;
            width = GetInt(args, "--width", 480);
            height = GetInt(args, "--height", 360);
            artifactDirectory = GetString(args, "--out-dir",
                Path.Combine(System.Environment.CurrentDirectory, "artifacts", "fractals"));
            Directory.CreateDirectory(artifactDirectory);
            Console.WriteLine("divisioncli fractaltest: fractal rendering checks");

            captureMaxSteps = 384;
            captureDebugMode = 0;
            captureCameraDistance = 6.5f;
            string? captureScene = GetString(args, "--scene", null);
            if (captureScene != null)
            {
                captureMaxSteps = GetInt(args, "--max-steps", captureMaxSteps);
                captureDebugMode = GetInt(args, "--debug-mode", captureDebugMode);
                captureCameraDistance = float.TryParse(GetString(args, "--distance", "6.5"),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out float distance) ? distance : 6.5f;
                RenderOne(captureScene, GetString(args, "--suffix", ""), args);
                return true;
            }

            try
            {
                Check("CTSS changes fractal edge pixels (no longer skipped)", CtssAffectsFractalEdges);
                Check("all three classic fractals render finite, visible pixels", AllFractalsRenderFinite);
                Check("fractal self-AO uses the ray estimator instead of distance magnitude", FractalSelfAoUsesRays);
                Check("Menger sponge keeps its holes with CTSS enabled", MengerHolesSurviveCtss);
            }
            finally
            {
                RenderPipeline.SelfAoModeOverride = null;
                RenderPipeline.DeterministicCapture = false;
                WorldManager.ClearAllWorlds();
            }

            Console.WriteLine();
            Console.WriteLine($"{{\"checks\":{passed + failed},\"passed\":{passed},\"failed\":{failed}}}");
            Console.WriteLine(failed == 0 ? "fractaltest: PASS" : "fractaltest: FAIL");
            DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
            return true;
        }

        // Checks and explicit --scene capture are filled in after the reference renders.
        private static void Check(string name, Func<string?> check)
        {
            try
            {
                string? error = check();
                if (error == null)
                {
                    passed++;
                    Console.WriteLine($"  PASS  {name}");
                }
                else
                {
                    failed++;
                    Console.WriteLine($"  FAIL  {name}: {error}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  FAIL  {name}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static string? CtssAffectsFractalEdges()
        {
            // No ground: the only thing CTSS can supersample is the fractal against sky.
            float4[] plain = RenderScene("mandelbulb", ctss: false, SelfAoMode.SdfSamples, includeGround: false);
            float4[] ctss = RenderScene("mandelbulb", ctss: true, SelfAoMode.SdfSamples, includeGround: false);
            int changed = 0;
            for (int i = 0; i < plain.Length; i++)
            {
                float largest = MathF.Max(
                    MathF.Abs(plain[i].x - ctss[i].x),
                    MathF.Max(MathF.Abs(plain[i].y - ctss[i].y),
                        MathF.Max(MathF.Abs(plain[i].z - ctss[i].z), MathF.Abs(plain[i].w - ctss[i].w))));
                if (largest > 0.01f) changed++;
            }
            WritePng(plain, Path.Combine(artifactDirectory, "mandelbulb-noaa.png"));
            WritePng(ctss, Path.Combine(artifactDirectory, "mandelbulb-ctss.png"));
            Console.WriteLine($"        CTSS changed {changed} fractal/sky pixels");
            return changed > width * height / 100
                ? null : $"CTSS only changed {changed} of {plain.Length} pixels; fractal AA is still being skipped";
        }

        private static string? AllFractalsRenderFinite()
        {
            foreach (string scene in new[] { "mandelbulb", "menger", "mandelbox" })
            {
                float4[] pixels = RenderScene(scene, ctss: true, SelfAoMode.SdfSamples);
                int finite = 0;
                int warmSurface = 0;
                foreach (float4 pixel in pixels)
                {
                    if (float.IsFinite(pixel.x) && float.IsFinite(pixel.y) &&
                        float.IsFinite(pixel.z) && float.IsFinite(pixel.w))
                        finite++;
                    // The test material is warm; the sky and ground are blue-grey.
                    if (pixel.x > pixel.z + 0.015f) warmSurface++;
                }
                WritePng(pixels, Path.Combine(artifactDirectory, $"{scene}-ctss.png"));
                Console.WriteLine($"        {scene}: {warmSurface}/{pixels.Length} surface pixels, {finite} finite");
                if (finite != pixels.Length)
                    return $"{scene} produced {pixels.Length - finite} non-finite pixels";
                if (warmSurface < width * height / 100)
                    return $"{scene} did not render a visible surface ({warmSurface} pixels)";
            }
            return null;
        }

        private static string? FractalSelfAoUsesRays()
        {
            // SdfSamples used to feed the conservative Mandelbulb distance magnitude into
            // (h - d) / h, painting contour bands across the surface. The conservative
            // field must select the ray estimator for both modes.
            float4[] sdfMode = RenderScene("mandelbulb", ctss: false, SelfAoMode.SdfSamples, includeGround: false);
            float4[] rayMode = RenderScene("mandelbulb", ctss: false, SelfAoMode.Raymarch, includeGround: false);
            int different = 0;
            for (int i = 0; i < sdfMode.Length; i++)
            {
                float largest = MathF.Max(
                    MathF.Abs(sdfMode[i].x - rayMode[i].x),
                    MathF.Max(MathF.Abs(sdfMode[i].y - rayMode[i].y),
                        MathF.Max(MathF.Abs(sdfMode[i].z - rayMode[i].z), MathF.Abs(sdfMode[i].w - rayMode[i].w))));
                if (largest > 0.002f) different++;
            }
            Console.WriteLine($"        SdfSamples vs Raymarch: {different} differing pixels");
            return different == 0 ? null
                : $"SDF-sample mode differs from ray AO on {different} fractal pixels (conservative field not redirected)";
        }

        private static string? MengerHolesSurviveCtss()
        {
            float4[] pixels = RenderScene("menger", ctss: true, SelfAoMode.SdfSamples, includeGround: false);
            int sky = 0;
            int total = 0;
            int x0 = width * 3 / 10, x1 = width * 7 / 10;
            int y0 = height / 6, y1 = height * 4 / 5;
            for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                float4 pixel = pixels[y * width + x];
                total++;
                if (pixel.z > pixel.x + 0.015f) sky++;
            }
            Console.WriteLine($"        Menger centre region: {sky}/{total} background (hole) pixels");
            if (sky < total / 25) return "Menger's central holes were filled in";
            if (sky > total * 24 / 25) return "the Menger sponge did not render in the sampled region";
            return null;
        }

        private static void RenderOne(string scene, string suffix, string[] args)
        {
            bool ctss = !HasFlag(args, "--no-ctss");
            SelfAoMode selfAo = GetString(args, "--selfao", "sdf") switch
            {
                "off" => SelfAoMode.Off,
                "rays" => SelfAoMode.Raymarch,
                _ => SelfAoMode.SdfSamples,
            };
            float stepBias = float.TryParse(GetString(args, "--step-bias", "1"),
                NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedBias) ? parsedBias : 1f;
            float4[] pixels = RenderScene(scene, ctss, selfAo, stepBias);
            string path = Path.Combine(artifactDirectory, $"{scene}{suffix}.png");
            WritePng(pixels, path);
            Console.WriteLine($"wrote {path}");
        }

        private static float4[] RenderScene(string scene, bool ctss, SelfAoMode selfAo,
            float stepBias = 1f, bool includeGround = true)
        {
            World world = BuildScene(scene, ctss, selfAo, stepBias, includeGround);
            WorldManager.SetWorld(world);
            WorldManager.SwitchWorld(world.Name);
            RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld())
                throw new InvalidOperationException("could not bind fractal test world");
            RenderPipeline.DeterministicCapture = true;
            pipeline.CurrentDebugMode = (RenderPipeline.DebugMode)captureDebugMode;
            MathUtilities.Random.Seed(12345);
            return pipeline.RenderFixedFrames(width, height, 1, 1f / 60f)
                   ?? throw new InvalidOperationException("fractal render produced no pixels");
        }

        private static World BuildScene(string scene, bool ctss, SelfAoMode selfAo,
            float stepBias = 1f, bool includeGround = true)
        {
            RenderPipeline.SelfAoModeOverride = selfAo;
            World world = new($"fractal-{scene}");

            uint environment = world.CreateEntity("Environment");
            world.AddComponent(environment, new EngineEnvironment
            {
                skyType = EngineEnvironment.SkyType.Gradient,
                bottomSkyColor = new float4(0.10f, 0.10f, 0.14f, 1f),
                middleSkyColor = new float4(0.30f, 0.36f, 0.48f, 1f),
                topSkyColor = new float4(0.12f, 0.22f, 0.42f, 1f),
                skyIntensity = 1f,
                ambientStrength = 0.22f,
            });

            uint sun = world.CreateEntity("Sun");
            world.AddComponent(sun, new Transform
            {
                rotation = new float3(
                    48f * MathUtilities.Math.Deg2Rad,
                    -35f * MathUtilities.Math.Deg2Rad,
                    0f).EulerToQuaternion(),
            });
            world.AddComponent(sun, new DirectionalLight
            {
                color = new float4(1f, 0.96f, 0.88f, 1f),
                intensity = 1.6f,
            });

            if (includeGround)
            {
                uint ground = world.CreateEntity("Ground");
                world.AddComponent(ground, new Transform { position = new float3(0f, -2.2f, 0f) });
                world.AddComponent(ground, new SDFBox { size = new float3(40f, 0.5f, 40f) });
                world.AddComponent(ground, new SDFMaterial
                {
                    albedoColor = new float4(0.22f, 0.24f, 0.28f, 1f),
                    roughness = 0.9f,
                    metallic = 0f,
                    specular = 0f,
                    reflectance = 0f,
                });
                world.AddComponent(ground, new Shadows());
            }

            uint fractal = world.CreateEntity(scene);
            float3 cameraPosition = new(0f, 1.2f * (captureCameraDistance / 6.5f), captureCameraDistance);
            float3 cameraTarget = new(0f, 0.15f, 0f);
            IComponent shape = scene switch
            {
                "menger" => new SDFMengerSponge(),
                "mandelbox" => new SDFMandelbox(),
                _ => new SDFMandelbulb(),
            };
            world.AddComponent(fractal, new Transform
            {
                position = new float3(0f, 0.2f, 0f),
                scaling = new float3(1.75f, 1.75f, 1.75f),
            });
            world.AddComponent(fractal, shape);
            world.AddComponent(fractal, new SDFMaterial
            {
                albedoColor = new float4(0.78f, 0.74f, 0.55f, 1f),
                roughness = 0.48f,
                metallic = 0.1f,
                reflectance = 0.25f,
                ambientOcclusion = 0.72f,
                stepBias = stepBias,
            });
            world.AddComponent(fractal, new Shadows());

            float3 look = (cameraTarget - cameraPosition).Normalize();
            uint camera = world.CreateEntity("Camera");
            world.AddComponent(camera, new Transform
            {
                position = cameraPosition,
                rotation = new float3(
                    MathF.Asin(Math.Clamp(look.y, -1f, 1f)),
                    MathF.Atan2(-look.x, -look.z),
                    0f).EulerToQuaternion().Normalize(),
            });
            world.AddComponent(camera, new Camera
            {
                fieldOfView = 42f,
                isActive = true,
                antiAliasing = ctss ? Camera.AntiAliasingMode.CTSS : Camera.AntiAliasingMode.None,
                enableDenoise = false,
                maxRaySteps = captureMaxSteps,
                maxShadowRaySteps = 192,
            });
            world.AddComponent(camera, new PostProcessing { enableAcesTonemapper = false });
            return world;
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

        private static bool HasFlag(string[] args, string flag) =>
            Array.IndexOf(args, flag) >= 0;

        private static string? GetString(string[] args, string name, string? fallback)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
        }

        private static int GetInt(string[] args, string name, int fallback)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length &&
                   int.TryParse(args[index + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
                ? value : fallback;
        }
    }
}
