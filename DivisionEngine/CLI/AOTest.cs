//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// `DivisionEngine.Editor.exe --cli aotest` - checks that self-ambient occlusion is
// active on a concave object, can be disabled, and does not fire on a convex object.

using DivisionEngine.Components;
using DivisionEngine.Components.Lights;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Effects;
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
    /// Regression test for the separated inter-object and self ambient-occlusion
    /// estimators. A torus is the concave case (its hole occludes itself); a sphere is the
    /// convex control that must never pick up self-occlusion.
    /// </summary>
    internal static class AOTest
    {
        private static int width = 480;
        private static int height = 270;

        /// <summary>Runs the ambient-occlusion render checks.</summary>
        public static bool Run(string[] args)
        {
            width = GetInt(args, "--width", 480);
            height = GetInt(args, "--height", 270);
            string outDir = GetString(args, "--out-dir",
                Path.Combine(System.Environment.CurrentDirectory, "artifacts", "ao"));
            if (width < 128 || height < 72)
                throw new ArgumentException("--width and --height must be at least 128x72.");

            Directory.CreateDirectory(outDir);
            DivisionCLI.WarnIfShaderCacheCold();

            RenderPipeline.DeterministicCapture = true;
            RenderPipeline.SampleCountOverride = 1;

            bool ok = true;
            try
            {
                World torusWorld = BuildScene(concave: true);
                RenderPipeline torusPipeline = Bind(torusWorld);

                float4[] torusOff = Render(torusPipeline, SelfAoMode.Off);
                float4[] torusSdf = Render(torusPipeline, SelfAoMode.SdfSamples);
                float4[] torusRays = Render(torusPipeline, SelfAoMode.Raymarch);

                int sdfChanged = CountChanged(torusOff, torusSdf);
                int rayChanged = CountChanged(torusOff, torusRays);
                int rayVsSdf = CountChanged(torusSdf, torusRays);
                bool finite = AllFinite(torusSdf) && AllFinite(torusRays);

                WritePng(torusOff, Path.Combine(outDir, "torus-off.png"));
                WritePng(torusSdf, Path.Combine(outDir, "torus-sdf.png"));
                WritePng(torusRays, Path.Combine(outDir, "torus-rays.png"));

                int minimum = width * height / 500;
                bool torusSelf = sdfChanged > minimum && rayChanged > minimum;
                bool finiteOk = finite && AllFinite(torusOff);
                Check($"torus self-AO (SDF changed {sdfChanged}, rays changed {rayChanged}, modes differ {rayVsSdf})",
                    torusSelf);
                Check("self-AO output is finite", finiteOk);
                ok &= torusSelf && finiteOk;

                // The same geometry with the material's AO amount at zero must ignore both
                // self estimators completely.
                World materialOffWorld = BuildScene(concave: true, aoStrength: 0f);
                RenderPipeline materialOffPipeline = Bind(materialOffWorld);
                float4[] materialOff = Render(materialOffPipeline, SelfAoMode.Off);
                float4[] materialOffRays = Render(materialOffPipeline, SelfAoMode.Raymarch);
                int materialOffChanged = CountChanged(materialOff, materialOffRays);
                Check($"AO amount 0 disables self-AO (changed {materialOffChanged})", materialOffChanged == 0);
                ok &= materialOffChanged == 0;

                // Convex control: a sphere has no self-occlusion. Any change here means a
                // probe or ray is hitting its own surface and the estimator has self-bias.
                World sphereWorld = BuildScene(concave: false);
                RenderPipeline spherePipeline = Bind(sphereWorld);
                float4[] sphereOff = Render(spherePipeline, SelfAoMode.Off);
                float4[] sphereSdf = Render(spherePipeline, SelfAoMode.SdfSamples);
                float4[] sphereRays = Render(spherePipeline, SelfAoMode.Raymarch);
                int sphereSdfChanged = CountChanged(sphereOff, sphereSdf);
                int sphereRayChanged = CountChanged(sphereOff, sphereRays);
                WritePng(sphereOff, Path.Combine(outDir, "sphere-off.png"));
                WritePng(sphereSdf, Path.Combine(outDir, "sphere-sdf.png"));
                WritePng(sphereRays, Path.Combine(outDir, "sphere-rays.png"));
                bool convexClean = sphereSdfChanged == 0 && sphereRayChanged == 0;
                Check($"convex sphere has no self-AO (SDF {sphereSdfChanged}, rays {sphereRayChanged})", convexClean);
                ok &= convexClean;

                Console.WriteLine(ok ? "aotest: PASS" : "aotest: FAIL");
                DivisionCLI.SetExitCode(ok ? 0 : 1);
                return true;
            }
            finally
            {
                RenderPipeline.SelfAoModeOverride = null;
                RenderPipeline.SampleCountOverride = null;
                RenderPipeline.DeterministicCapture = false;
            }
        }

        private static World BuildScene(bool concave, float aoStrength = 1f)
        {
            World world = new("ao-preview");

            uint environment = world.CreateEntity("Environment");
            world.AddComponent(environment, new EngineEnvironment
            {
                skyType = EngineEnvironment.SkyType.Gradient,
                bottomSkyColor = new float4(0.10f, 0.11f, 0.14f, 1f),
                middleSkyColor = new float4(0.32f, 0.40f, 0.52f, 1f),
                topSkyColor = new float4(0.16f, 0.28f, 0.52f, 1f),
                skyIntensity = 1f,
                ambientStrength = 0.65f,
            });

            uint sun = world.CreateEntity("Sun");
            world.AddComponent(sun, new Transform
            {
                rotation = new float3(0.7f, -0.6f, 0f).EulerToQuaternion(),
            });
            world.AddComponent(sun, new DirectionalLight
            {
                color = new float4(1f, 0.97f, 0.92f, 1f),
                intensity = 0.05f,
            });

            float3 target = new(0f, 0f, 0f);
            float3 cameraPosition = new(0f, 3.2f, 5.4f);
            float3 look = (target - cameraPosition).Normalize();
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
                fieldOfView = 40f,
                isActive = true,
                antiAliasing = Camera.AntiAliasingMode.None,
                enableDenoise = false,
                maxRaySteps = 192,
                maxShadowRaySteps = 96,
            });
            world.AddComponent(camera, new PostProcessing { enableAcesTonemapper = false });

            uint subject = world.CreateEntity(concave ? "Torus" : "Sphere");
            world.AddComponent(subject, new Transform());
            if (concave)
                world.AddComponent(subject, new SDFTorus { wholeRadius = 0.9f, ringRadius = 0.35f });
            else
                world.AddComponent(subject, new SDFSphere { radius = 1.1f });
            world.AddComponent(subject, new SDFMaterial
            {
                albedoColor = new float4(0.72f, 0.58f, 0.36f, 1f),
                roughness = 1f,
                metallic = 0f,
                specular = 0f,
                reflectance = 0f,
                ambientOcclusion = aoStrength,
                ambientRange = 1.6f,
                ambientFalloff = 2f,
            });
            return world;
        }

        private static RenderPipeline Bind(World world)
        {
            WorldManager.SetWorld(world);
            WorldManager.SwitchWorld(world.Name);
            RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld())
                throw new InvalidOperationException($"Failed to bind the world '{world.Name}'.");
            return pipeline;
        }

        private static float4[] Render(RenderPipeline pipeline, SelfAoMode mode)
        {
            RenderPipeline.SelfAoModeOverride = mode;
            MathUtilities.Random.Seed(12345);
            return [.. pipeline.RenderFixedFrames(width, height, 1, 1.0 / 60.0)
                   ?? throw new InvalidOperationException("Render produced no pixels.")];
        }

        private static int CountChanged(float4[] baseline, float4[] frame)
        {
            int changed = 0;
            for (int i = 0; i < baseline.Length && i < frame.Length; i++)
            {
                float difference = MathF.Abs(baseline[i].x - frame[i].x) +
                                    MathF.Abs(baseline[i].y - frame[i].y) +
                                    MathF.Abs(baseline[i].z - frame[i].z);
                if (difference > 0.002f) changed++;
            }
            return changed;
        }

        private static bool AllFinite(float4[] pixels)
        {
            foreach (float4 pixel in pixels)
            {
                if (!float.IsFinite(pixel.x) || !float.IsFinite(pixel.y) ||
                    !float.IsFinite(pixel.z) || !float.IsFinite(pixel.w))
                    return false;
            }
            return true;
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

        private static void Check(string name, bool passed)
        {
            Console.WriteLine(passed ? $"  PASS  {name}" : $"  FAIL  {name}");
        }
    }
}
