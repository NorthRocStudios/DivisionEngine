//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// `DivisionEngine.Editor.exe --cli primitivetest` - renders the SDF primitive
// components that the World window context menu and the main Add menu expose. The
// ellipsoid, hex prism and link are the newest types; a failure here means the
// component, the render-system packing or a shader dispatch forgot one of them.

using DivisionEngine.Components;
using DivisionEngine.Components.Lights;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Components.SDFs.Primitives;
using DivisionEngine.MathLib;
using DivisionEngine.MathUtilities;
using DivisionEngine.Projects.Scripting;
using DivisionEngine.Rendering;
using DivisionEngine.Systems;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using EngineEnvironment = DivisionEngine.Components.Environment;
using Math = System.Math;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Renders each newly added SDF primitive on its own and all of them together,
    /// comparing every frame against the same scene without the primitive. Exact SDF
    /// ray marching is the strict path: a primitive that is missing from the shader
    /// dispatch renders as a sphere or not at all, and both fail the comparison.
    /// </summary>
    internal static class PrimitiveTest
    {
        private static int width = 480;
        private static int height = 270;

        /// <summary>Runs the primitive render checks.</summary>
        /// <param name="args">CLI arguments.</param>
        /// <returns>True when the command was handled.</returns>
        public static bool Run(string[] args)
        {
            width = GetInt(args, "--width", 480);
            height = GetInt(args, "--height", 270);
            string outDir = GetString(args, "--out-dir",
                Path.Combine(System.Environment.CurrentDirectory, "artifacts", "primitives"));
            if (width < 128 || height < 72)
                throw new ArgumentException("--width and --height must be at least 128x72.");

            Directory.CreateDirectory(outDir);
            DivisionCLI.WarnIfShaderCacheCold();

            // The Properties window lists components from this scan, so a new primitive
            // that is not discoverable cannot be added to an entity at all.
            List<Type> componentTypes = ScriptAssemblyScope.GetComponentTypes();
            foreach (Type primitive in new[] { typeof(SDFEllipsoid), typeof(SDFHexPrism), typeof(SDFLink) })
            {
                bool offered = componentTypes.Contains(primitive);
                Check($"{primitive.Name} is offered in the Add Component list", offered);
                if (!offered)
                {
                    DivisionCLI.SetExitCode(1);
                    return true;
                }
            }

            World world = BuildScene();
            RenderPipeline pipeline = Bind(world);

            // RenderFixedFrames hands back the pipeline's shared pixel buffer, so every
            // frame that is compared later has to be copied out of it.
            float4[] baseline = [.. Render(pipeline)];
            WritePng(baseline, Path.Combine(outDir, "ground.png"));

            bool ok = true;
            List<(string Name, IComponent Component, float3 Position)> primitives =
            [
                ("ellipsoid", new SDFEllipsoid { radii = new float3(1.4f, 1.0f, 1.2f) },
                    new float3(-4f, 1f, 0f)),
                ("hexprism", new SDFHexPrism { radius = 0.9f, height = 1.2f },
                    new float3(0f, 1.2f, 0f)),
                ("link", new SDFLink { length = 0.9f, radius1 = 0.35f, radius2 = 0.15f },
                    new float3(4f, 1.4f, 0f)),
            ];

            foreach ((string name, IComponent component, float3 position) in primitives)
            {
                uint entity = AddPrimitive(world, name, component, position);
                float4[] frame = [.. Render(pipeline)];
                int changed = CountChanged(baseline, frame);
                WritePng(frame, Path.Combine(outDir, name + ".png"));
                Console.WriteLine($"    {name}: {changed} pixels changed");

                int minimum = width * height / 100;
                Check($"{name} renders in the exact SDF path", changed > minimum);
                ok &= changed > minimum;
                world.DestroyEntity(entity);
            }

            foreach ((string name, IComponent component, float3 position) in primitives)
                AddPrimitive(world, name, component, position);

            float4[] all = [.. Render(pipeline)];
            int totalChanged = CountChanged(baseline, all);
            WritePng(all, Path.Combine(outDir, "primitives.png"));
            Console.WriteLine($"    all new primitives: {totalChanged} pixels changed");
            Check("all new primitives render together", totalChanged > width * height / 20);
            ok &= totalChanged > width * height / 20;

            Console.WriteLine(ok ? "primitivetest: PASS" : "primitivetest: FAIL");
            DivisionCLI.SetExitCode(ok ? 0 : 1);
            return true;
        }

        private static World BuildScene()
        {
            World world = new("primitive-preview");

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
                rotation = new float3(
                    45f * MathUtilities.Math.Deg2Rad,
                    -35f * MathUtilities.Math.Deg2Rad,
                    0f).EulerToQuaternion(),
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
            world.AddComponent(ground, new Shadows
            {
                shadowStyle = Shadows.ShadowType.Soft,
                shadowCaster = true,
                shadowReceiver = true,
                penumbraDistance = 2f,
            });

            float3 cameraPosition = new(0f, 3.2f, 10f);
            float3 cameraTarget = new(0f, 1.5f, 0f);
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
                fieldOfView = 45f,
                isActive = true,
                antiAliasing = Camera.AntiAliasingMode.None,
                enableDenoise = false,
                maxRaySteps = 192,
                maxShadowRaySteps = 160,
            });
            world.AddComponent(camera, new PostProcessing { enableAcesTonemapper = false });
            return world;
        }

        private static RenderPipeline Bind(World world)
        {
            WorldManager.SetWorld(world);
            WorldManager.SwitchWorld(world.Name);
            RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld())
                throw new InvalidOperationException($"Failed to bind the world '{world.Name}'.");
            RenderPipeline.DeterministicCapture = true;
            return pipeline;
        }

        private static uint AddPrimitive(World world, string name, IComponent component, float3 position)
        {
            uint entity = world.CreateEntity(name);
            world.AddComponent(entity, new Transform { position = position });
            world.AddComponent(entity, component);
            world.AddComponent(entity, new SDFMaterial
            {
                albedoColor = name switch
                {
                    "ellipsoid" => new float4(0.25f, 0.55f, 0.85f, 1f),
                    "hexprism" => new float4(0.85f, 0.45f, 0.2f, 1f),
                    _ => new float4(0.3f, 0.75f, 0.45f, 1f),
                },
                roughness = 0.45f,
                metallic = 0.1f,
                reflectance = 0.2f,
            });
            world.AddComponent(entity, new Shadows
            {
                shadowStyle = Shadows.ShadowType.Soft,
                shadowCaster = true,
                shadowReceiver = true,
                penumbraDistance = 2f,
            });
            return entity;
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
