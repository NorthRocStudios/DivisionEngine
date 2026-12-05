//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// `DivisionEngine.Editor.exe --cli posttest`
//
// End-to-end checks for the built-in post effects added to PostProcessing:
// lens distortion profiles and edge modes, chromatic aberration geometry and
// colour ramps, and the colour-correction Curve ramps. Shader-level checks use
// synthetic textures so the maths can be measured directly; pipeline checks render
// the default world and verify the effects reach the frame.
//
using DivisionEngine.Components;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering;
using DivisionEngine.Rendering.Effects;
using DivisionEngine.Serialization;
using SkiaSharp;
using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Curve = DivisionEngine.MathUtilities.Curve;
using CurveKey = DivisionEngine.MathUtilities.CurveKey;
using DivisionRandom = DivisionEngine.MathUtilities.Random;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Headless regression suite for lens distortion, chromatic aberration and the
    /// colour-correction curves.
    /// </summary>
    internal static class PostProcessTest
    {
        private static int passed;
        private static int failed;
        private static string outputDirectory = Path.Combine("artifacts", "post-work");
        private static int renderWidth = 320;
        private static int renderHeight = 180;

        /// <summary>Runs the post-processing checks.</summary>
        /// <param name="args">CLI arguments.</param>
        /// <returns>True when the command was handled.</returns>
        public static bool Run(string[] args)
        {
            passed = 0;
            failed = 0;
            outputDirectory = GetString(args, "--out", Path.Combine("artifacts", "post-work"));
            renderWidth = GetInt(args, "--width", 320);
            renderHeight = GetInt(args, "--height", 180);
            if (renderWidth < 64 || renderHeight < 64)
                throw new ArgumentException("--width and --height must be at least 64.");

            Directory.CreateDirectory(outputDirectory);
            Directory.CreateDirectory(Path.Combine(outputDirectory, "pipeline"));

            Console.WriteLine("divisioncli posttest: post-processing effect checks");

            Check("lens distortion: zero intensity is exact identity", LensIdentity);
            Check("lens distortion: each profile bends the expected way", LensProfiles);
            Check("lens distortion: scale and field of view change the result", LensScaleAndFieldOfView);
            Check("lens distortion: edge modes fill the frame differently", LensEdgeModes);

            Check("chromatic aberration: zero intensity is exact identity", ChromaticIdentity);
            Check("chromatic aberration: a flat frame stays flat at every setting", ChromaticFlatFrame);
            Check("chromatic aberration: channels split in opposite directions", ChromaticDirection);
            Check("chromatic aberration: colour and geometry modes differ", ChromaticModes);

            Check("colour curves: LUT applies master and per-channel ramps", ColorCurveShader);
            Check("colour curves: pipeline brightens, darkens and isolates channels", ColorCurvePipeline);
            Check("colour curves: strength 0 disables the curve pass", ColorCurveStrengthZero);

            Check("pipeline: lens distortion modes render and differ", PipelineLensDistortion);
            Check("pipeline: chromatic aberration modes render and differ", PipelineChromaticAberration);
            Check("pipeline: effects can be combined", PipelineCombined);
            Check("clone and serialization round-trip the new settings", CloneAndSerialize);

            if (HasFlag(args, "--ui"))
                Check($"post-process inspector renders to {outputDirectory}", RenderInspectorPreviews);

            Console.WriteLine();
            Console.WriteLine($"{{\"checks\":{passed + failed},\"passed\":{passed},\"failed\":{failed}}}");
            Console.WriteLine(failed == 0 ? "posttest: PASS" : "posttest: FAIL");

            DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
            return true;
        }

        #region infrastructure

        private static void Check(string name, Func<(bool Success, string? Detail)> test)
        {
            try
            {
                (bool success, string? detail) = test();
                if (success)
                {
                    passed++;
                    Console.WriteLine($"  PASS  {name}");
                }
                else
                {
                    failed++;
                    Console.WriteLine($"  FAIL  {name}: {detail ?? "no detail"}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  FAIL  {name}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static (bool, string?) Condition(bool condition, string message) =>
            condition ? (true, null) : (false, message);

        private static (bool, string?) Near(float actual, float expected, float tolerance, string label)
        {
            if (float.IsFinite(actual) && MathF.Abs(actual - expected) <= tolerance)
                return (true, null);
            return (false, $"{label} was {actual:G9}, expected {expected:G9} (tolerance {tolerance:G3})");
        }

        private static float4[] RunShader(
            DivisionComputeContext context,
            Type shaderType,
            int width,
            int height,
            float4[] input,
            Action<DivisionShader> configure)
        {
            using RWTexture2D<float4> inputTexture = context.CreateRWTexture2D<float4>(width, height);
            using RWTexture2D<float4> outputTexture = context.CreateRWTexture2D<float4>(width, height);
            inputTexture.SetData(context.Context, input);
            outputTexture.SetData(context.Context, new float4[width * height]);

            using DivisionShader shader = context.CompileShader(shaderType);
            shader.SetFloat("width", width);
            shader.SetFloat("height", height);
            shader.SetRWTexture2D("inputTexture", inputTexture);
            shader.SetRWTexture2D("outputTexture", outputTexture);
            configure(shader);
            shader.Dispatch2D(shader.FindKernel("Execute"), width, height);

            return outputTexture.GetData(context.Context);
        }

        private static float4[] RunLens(
            DivisionComputeContext context,
            int width,
            int height,
            float4[] input,
            PostProcessing.LensDistortionMode mode,
            float intensity,
            float scale,
            float fieldOfView,
            PostProcessing.LensDistortionEdgeMode edgeMode)
        {
            return RunShader(context, typeof(LensDistortionShader), width, height, input, shader =>
            {
                shader.SetInt("mode", (int)mode);
                shader.SetFloat("intensity", intensity);
                shader.SetFloat("scale", scale);
                shader.SetFloat("fieldOfView", fieldOfView);
                shader.SetVector("center", new float2(0.5f, 0.5f));
                shader.SetInt("edgeMode", (int)edgeMode);
            });
        }

        private static float4[] RunChromatic(
            DivisionComputeContext context,
            int width,
            int height,
            float4[] input,
            PostProcessing.ChromaticAberrationMode mode,
            PostProcessing.ChromaticAberrationColorMode colorMode,
            float intensity,
            float falloff)
        {
            return RunShader(context, typeof(ChromaticAberrationShader), width, height, input, shader =>
            {
                shader.SetInt("mode", (int)mode);
                shader.SetInt("colorMode", (int)colorMode);
                shader.SetFloat("intensity", intensity);
                shader.SetFloat("falloff", falloff);
                shader.SetVector("center", new float2(0.5f, 0.5f));
            });
        }

        private static float4[] CoordinateImage(int width, int height)
        {
            float4[] image = new float4[width * height];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    image[y * width + x] = new float4(
                        x / (float)(width - 1),
                        y / (float)(height - 1),
                        0.25f,
                        1f);
                }
            }
            return image;
        }

        private static float4[] RampImage(int width, int height)
        {
            float4[] image = new float4[width * height];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float value = x / (float)(width - 1);
                    image[y * width + x] = new float4(value, value, value, 1f);
                }
            }
            return image;
        }

        private static float4[] StripeImage(int width, int height)
        {
            float4[] image = new float4[width * height];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float value = (x / 4) % 2 == 0 ? 0.85f : 0.15f;
                    image[y * width + x] = new float4(value, value, value, 1f);
                }
            }
            return image;
        }

        private static double MeanAbsoluteDifference(float4[] left, float4[] right)
        {
            double total = 0;
            for (int i = 0; i < left.Length; i++)
            {
                total += Math.Abs(left[i].x - right[i].x);
                total += Math.Abs(left[i].y - right[i].y);
                total += Math.Abs(left[i].z - right[i].z);
            }
            return total / (left.Length * 3.0);
        }

        private static float MaxAbsoluteDifference(float4[] left, float4[] right)
        {
            float max = 0f;
            for (int i = 0; i < left.Length; i++)
            {
                max = MathF.Max(max, MathF.Abs(left[i].x - right[i].x));
                max = MathF.Max(max, MathF.Abs(left[i].y - right[i].y));
                max = MathF.Max(max, MathF.Abs(left[i].z - right[i].z));
            }
            return max;
        }

        private static int ChromaticPixels(float4[] pixels, float threshold)
        {
            int count = 0;
            foreach (float4 pixel in pixels)
            {
                float high = MathF.Max(pixel.x, MathF.Max(pixel.y, pixel.z));
                float low = MathF.Min(pixel.x, MathF.Min(pixel.y, pixel.z));
                if (high - low > threshold) count++;
            }
            return count;
        }

        private static int NearBlackPixels(float4[] pixels, float threshold = 0.002f)
        {
            int count = 0;
            foreach (float4 pixel in pixels)
            {
                float luminance = (pixel.x + pixel.y + pixel.z) / 3f;
                if (luminance < threshold) count++;
            }
            return count;
        }

        private static bool AllFinite(float4[] pixels)
        {
            foreach (float4 pixel in pixels)
            {
                if (!float.IsFinite(pixel.x) || !float.IsFinite(pixel.y) || !float.IsFinite(pixel.z))
                    return false;
            }
            return true;
        }

        private static void SavePng(string path, float4[] pixels, int width, int height)
        {
            using SKBitmap bitmap = new(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
            byte[] bytes = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float4 pixel = pixels[(height - 1 - y) * width + x];
                    int i = (y * width + x) * 4;
                    bytes[i + 0] = (byte)Math.Clamp((int)(pixel.x * 255f), 0, 255);
                    bytes[i + 1] = (byte)Math.Clamp((int)(pixel.y * 255f), 0, 255);
                    bytes[i + 2] = (byte)Math.Clamp((int)(pixel.z * 255f), 0, 255);
                    bytes[i + 3] = 255;
                }
            }
            Marshal.Copy(bytes, 0, bitmap.GetPixels(), bytes.Length);
            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
            using FileStream stream = File.Create(path);
            data.SaveTo(stream);
        }

        private static (int Width, int Height) SampleSize() => (160, 90);

        #endregion

        #region lensDistortion

        private static (bool, string?) LensIdentity()
        {
            (int width, int height) = SampleSize();
            float4[] input = CoordinateImage(width, height);
            using DivisionComputeContext context = new();

            foreach (PostProcessing.LensDistortionMode mode in Enum.GetValues<PostProcessing.LensDistortionMode>())
            {
                float4[] output = RunLens(context, width, height, input, mode,
                    intensity: 0f, scale: 1f, fieldOfView: 110f,
                    PostProcessing.LensDistortionEdgeMode.Clamp);
                float maxDifference = MaxAbsoluteDifference(input, output);
                if (maxDifference > 1e-6f)
                    return (false, $"{mode} changed the image by {maxDifference:G6} at zero intensity");
            }

            return (true, null);
        }

        private static (bool, string?) LensProfiles()
        {
            (int width, int height) = SampleSize();
            float4[] input = CoordinateImage(width, height);
            float aspect = width / (float)height;
            float maxRadius = MathF.Sqrt(0.5f * aspect * 0.5f * aspect + 0.25f);

            using DivisionComputeContext context = new();

            // Sample a pixel out to the right of centre. The coordinate image makes the
            // shader output the source UV, so the radius change is directly measurable.
            int probeX = (int)(width * 0.75f);
            int probeY = height / 2;
            float outputRadius = RadiusOf((probeX + 0.5f) / width, 0.5f, aspect, maxRadius);

            float SourceRadius(PostProcessing.LensDistortionMode mode, float intensity, float fieldOfView, int x)
            {
                float4[] output = RunLens(context, width, height, input, mode, intensity,
                    1f, fieldOfView, PostProcessing.LensDistortionEdgeMode.Clamp);
                float4 sampled = output[probeY * width + x];
                return RadiusOf(sampled.x, 0.5f, aspect, maxRadius);
            }

            float barrel = SourceRadius(PostProcessing.LensDistortionMode.Barrel, 0.8f, 110f, probeX);
            if (barrel <= outputRadius * 1.05f)
                return (false, $"barrel source radius {barrel:F4} should exceed {outputRadius:F4}");

            float pincushion = SourceRadius(PostProcessing.LensDistortionMode.Pincushion, 0.8f, 110f, probeX);
            if (pincushion >= outputRadius * 0.95f)
                return (false, $"pincushion source radius {pincushion:F4} should be under {outputRadius:F4}");

            float fisheye = SourceRadius(PostProcessing.LensDistortionMode.Fisheye, 0.8f, 120f, probeX);
            if (fisheye >= outputRadius * 0.95f)
                return (false, $"fisheye source radius {fisheye:F4} should be under {outputRadius:F4}");

            float spherical = SourceRadius(PostProcessing.LensDistortionMode.Spherical, 0.8f, 120f, probeX);
            if (spherical <= outputRadius * 1.02f)
                return (false, $"spherical source radius {spherical:F4} should exceed {outputRadius:F4}");

            // A mustache profile pushes the mid-frame out and pulls the rim in.
            int mustacheMidX = (int)(width * 0.75f);
            int mustacheRimX = (int)(width * 0.99f);
            float mustacheMid = SourceRadius(PostProcessing.LensDistortionMode.Mustache, 1f, 110f, mustacheMidX);
            float mustacheRim = SourceRadius(PostProcessing.LensDistortionMode.Mustache, 1f, 110f, mustacheRimX);
            float rimOutputRadius = RadiusOf((mustacheRimX + 0.5f) / width, 0.5f, aspect, maxRadius);
            if (mustacheMid <= RadiusOf((mustacheMidX + 0.5f) / width, 0.5f, aspect, maxRadius))
                return (false, $"mustache mid radius {mustacheMid:F4} should be barrel-shaped");
            if (mustacheRim >= rimOutputRadius)
                return (false, $"mustache rim radius {mustacheRim:F4} should be pincushion-shaped (out {rimOutputRadius:F4})");

            return (true, null);
        }

        private static (bool, string?) LensScaleAndFieldOfView()
        {
            (int width, int height) = SampleSize();
            float4[] input = CoordinateImage(width, height);
            float aspect = width / (float)height;
            float maxRadius = MathF.Sqrt(0.5f * aspect * 0.5f * aspect + 0.25f);
            int probeX = (int)(width * 0.75f);
            int probeY = height / 2;

            using DivisionComputeContext context = new();

            float RadiusAt(float scale, float fieldOfView)
            {
                float4[] output = RunLens(context, width, height, input,
                    PostProcessing.LensDistortionMode.Fisheye, 0.8f, scale, fieldOfView,
                    PostProcessing.LensDistortionEdgeMode.Clamp);
                return RadiusOf(output[probeY * width + probeX].x, 0.5f, aspect, maxRadius);
            }

            float zoomedIn = RadiusAt(1.5f, 120f);
            float zoomedOut = RadiusAt(0.75f, 120f);
            if (zoomedIn >= zoomedOut)
                return (false, $"scale 1.5 should sample closer to the centre than scale 0.75 ({zoomedIn:F4} vs {zoomedOut:F4})");

            float wide = RadiusAt(1f, 160f);
            float narrow = RadiusAt(1f, 60f);
            if (wide >= narrow)
                return (false, $"a wider fisheye field of view should compress more ({wide:F4} vs {narrow:F4})");

            // The field-of-view and intensity sliders can both be pushed to their limits;
            // the shader must stay finite rather than tan(pi/2) its way to NaN.
            foreach (PostProcessing.LensDistortionMode mode in Enum.GetValues<PostProcessing.LensDistortionMode>())
            {
                float4[] extreme = RunLens(context, width, height, input, mode, 1f, 0.5f, 180f,
                    PostProcessing.LensDistortionEdgeMode.Clamp);
                if (!AllFinite(extreme))
                    return (false, $"{mode} produced a non-finite pixel at maximum intensity and field of view");
            }

            return (true, null);
        }

        private static (bool, string?) LensEdgeModes()
        {
            (int width, int height) = SampleSize();
            float4[] input = CoordinateImage(width, height);

            using DivisionComputeContext context = new();

            // Scale 0.6 zooms out past the frame corners, so the edge mode decides what
            // the corners show.
            float4[] black = RunLens(context, width, height, input,
                PostProcessing.LensDistortionMode.Barrel, 1f, 0.6f, 110f,
                PostProcessing.LensDistortionEdgeMode.Black);
            float4[] clamp = RunLens(context, width, height, input,
                PostProcessing.LensDistortionMode.Barrel, 1f, 0.6f, 110f,
                PostProcessing.LensDistortionEdgeMode.Clamp);
            float4[] mirror = RunLens(context, width, height, input,
                PostProcessing.LensDistortionMode.Barrel, 1f, 0.6f, 110f,
                PostProcessing.LensDistortionEdgeMode.Mirror);

            int blackCorners = CountBlackBorder(black, width, height, 3);
            int clampCorners = CountBlackBorder(clamp, width, height, 3);
            int mirrorCorners = CountBlackBorder(mirror, width, height, 3);
            if (blackCorners <= clampCorners)
                return (false, $"black edge mode should fill more border pixels than clamp ({blackCorners} vs {clampCorners})");
            if (mirrorCorners > clampCorners + blackCorners)
                return (false, $"mirror mode produced an unexpected border ({mirrorCorners} black pixels)");

            SavePng(Path.Combine(outputDirectory, "lens-edge-black.png"), black, width, height);
            SavePng(Path.Combine(outputDirectory, "lens-edge-clamp.png"), clamp, width, height);
            SavePng(Path.Combine(outputDirectory, "lens-edge-mirror.png"), mirror, width, height);
            return (true, null);
        }

        private static float RadiusOf(float u, float center, float aspect, float maxRadius)
        {
            float x = (u - center) * aspect;
            return MathF.Sqrt(x * x) / maxRadius;
        }

        private static int CountBlackBorder(float4[] pixels, int width, int height, int border)
        {
            int count = 0;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    if (x >= border && x < width - border && y >= border && y < height - border)
                        continue;
                    float4 pixel = pixels[y * width + x];
                    if ((pixel.x + pixel.y + pixel.z) / 3f < 0.002f) count++;
                }
            }
            return count;
        }

        #endregion

        #region chromaticAberration

        private static (bool, string?) ChromaticIdentity()
        {
            (int width, int height) = SampleSize();
            float4[] input = StripeImage(width, height);
            using DivisionComputeContext context = new();

            foreach (PostProcessing.ChromaticAberrationMode geometry in Enum.GetValues<PostProcessing.ChromaticAberrationMode>())
            {
                foreach (PostProcessing.ChromaticAberrationColorMode colorMode in Enum.GetValues<PostProcessing.ChromaticAberrationColorMode>())
                {
                    float4[] output = RunChromatic(context, width, height, input, geometry, colorMode, 0f, 1f);
                    float maxDifference = MaxAbsoluteDifference(input, output);
                    if (maxDifference > 1e-5f)
                        return (false, $"{geometry}/{colorMode} changed the image by {maxDifference:G6} at zero intensity");
                }
            }

            return (true, null);
        }

        private static (bool, string?) ChromaticFlatFrame()
        {
            (int width, int height) = SampleSize();
            float4[] input = new float4[width * height];
            for (int i = 0; i < input.Length; i++) input[i] = new float4(0.45f, 0.45f, 0.45f, 1f);

            using DivisionComputeContext context = new();

            // The old shader read out-of-range texels for the shifted channels, which left
            // a dark fringe around the frame. A flat frame must stay flat everywhere.
            foreach (PostProcessing.ChromaticAberrationMode geometry in Enum.GetValues<PostProcessing.ChromaticAberrationMode>())
            {
                foreach (PostProcessing.ChromaticAberrationColorMode colorMode in Enum.GetValues<PostProcessing.ChromaticAberrationColorMode>())
                {
                    float4[] output = RunChromatic(context, width, height, input, geometry, colorMode, 0.04f, 1f);
                    float maxDifference = MaxAbsoluteDifference(input, output);
                    if (maxDifference > 0.001f)
                        return (false, $"{geometry}/{colorMode} shifted a flat frame by {maxDifference:G6}");
                }
            }

            return (true, null);
        }

        private static (bool, string?) ChromaticDirection()
        {
            (int width, int height) = SampleSize();
            int edgeX = (int)(width * 0.75f);
            float4[] input = new float4[width * height];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float value = x < edgeX ? 0f : 1f;
                    input[y * width + x] = new float4(value, value, value, 1f);
                }
            }

            using DivisionComputeContext context = new();
            float4[] output = RunChromatic(context, width, height, input,
                PostProcessing.ChromaticAberrationMode.Radial,
                PostProcessing.ChromaticAberrationColorMode.Rgb, 0.04f, 1f);

            // Just inside the bright side of the edge: red samples further out (bright),
            // blue samples back across the edge (dark). That is the channel split.
            int x0 = edgeX + 1;
            int y0 = height / 2;
            float4 probe = output[y0 * width + x0];
            if (probe.x < 0.5f)
                return (false, $"expected the red channel to stay bright at the edge, got {probe.x:F3}");
            if (probe.z > probe.x - 0.15f)
                return (false, $"expected the blue channel to be pulled across the edge, R={probe.x:F3} B={probe.z:F3}");

            SavePng(Path.Combine(outputDirectory, "chromatic-direction.png"), output, width, height);
            return (true, null);
        }

        private static (bool, string?) ChromaticModes()
        {
            (int width, int height) = SampleSize();
            float4[] input = StripeImage(width, height);
            using DivisionComputeContext context = new();

            float4[][] byColor = new float4[5][];
            int colorIndex = 0;
            foreach (PostProcessing.ChromaticAberrationColorMode colorMode in Enum.GetValues<PostProcessing.ChromaticAberrationColorMode>())
            {
                float4[] output = RunChromatic(context, width, height, input,
                    PostProcessing.ChromaticAberrationMode.Radial, colorMode, 0.03f, 1f);
                if (!AllFinite(output)) return (false, $"{colorMode} produced a non-finite pixel");
                if (ChromaticPixels(output, 0.03f) < 200)
                    return (false, $"{colorMode} produced only {ChromaticPixels(output, 0.03f)} coloured pixels");

                int changed = 0;
                for (int i = 0; i < input.Length; i++)
                {
                    if (MathF.Abs(input[i].x - output[i].x) > 0.01f ||
                        MathF.Abs(input[i].y - output[i].y) > 0.01f ||
                        MathF.Abs(input[i].z - output[i].z) > 0.01f)
                    {
                        changed++;
                    }
                }
                if (changed < 200) return (false, $"{colorMode} changed only {changed} pixels");

                byColor[colorIndex++] = output;
                SavePng(Path.Combine(outputDirectory, $"chromatic-{colorMode}.png"), output, width, height);
            }

            for (int i = 0; i < byColor.Length; i++)
            {
                for (int j = i + 1; j < byColor.Length; j++)
                {
                    if (MeanAbsoluteDifference(byColor[i], byColor[j]) < 1e-4)
                        return (false, $"colour modes {i} and {j} rendered the same image");
                }
            }

            float4[][] byGeometry = new float4[3][];
            int geometryIndex = 0;
            foreach (PostProcessing.ChromaticAberrationMode geometry in Enum.GetValues<PostProcessing.ChromaticAberrationMode>())
            {
                float4[] output = RunChromatic(context, width, height, input, geometry,
                    PostProcessing.ChromaticAberrationColorMode.Rgb, 0.03f, 1f);
                byGeometry[geometryIndex++] = output;
                SavePng(Path.Combine(outputDirectory, $"chromatic-{geometry}.png"), output, width, height);
            }

            for (int i = 0; i < byGeometry.Length; i++)
            {
                for (int j = i + 1; j < byGeometry.Length; j++)
                {
                    if (MeanAbsoluteDifference(byGeometry[i], byGeometry[j]) < 1e-4)
                        return (false, $"geometry modes {i} and {j} rendered the same image");
                }
            }

            return (true, null);
        }

        #endregion

        #region colorCurves

        private static float4[] BakeCurveLut(Curve? tone, Curve? red, Curve? green, Curve? blue)
        {
            float4[] lut = new float4[256];
            for (int i = 0; i < lut.Length; i++)
            {
                float input = i / 255f;
                float toneValue = tone?.Evaluate(input) ?? input;
                lut[i] = new float4(
                    red?.Evaluate(toneValue) ?? toneValue,
                    green?.Evaluate(toneValue) ?? toneValue,
                    blue?.Evaluate(toneValue) ?? toneValue,
                    1f);
            }
            return lut;
        }

        private static float4[] RunColorCurve(
            DivisionComputeContext context,
            int width,
            int height,
            float4[] input,
            float4[] lut,
            float strength)
        {
            using Texture2D<float4> lutTexture = context.CreateTexture2D<float4>(256, 1);
            lutTexture.SetData(context.Context, lut);

            return RunShader(context, typeof(HSLShader), width, height, input, shader =>
            {
                shader.SetFloat("hueShift", 0f);
                shader.SetFloat("saturation", 1f);
                shader.SetFloat("lightness", 1f);
                shader.SetFloat("contrast", 1f);
                shader.SetFloat("colorCurveStrength", strength);
                shader.SetTexture2D("colorCurveLut", lutTexture);
            });
        }

        private static (bool, string?) ColorCurveShader()
        {
            const int width = 256;
            const int height = 8;
            float4[] input = RampImage(width, height);
            Curve identity = Curve.Linear(0f, 0f, 1f, 1f);

            using DivisionComputeContext context = new();

            float4[] identityOutput = RunColorCurve(context, width, height, input,
                BakeCurveLut(identity, identity, identity, identity), 1f);
            float identityError = MaxAbsoluteDifference(input, identityOutput);
            if (identityError > 0.005f)
                return (false, $"identity curves changed the ramp by {identityError:G6}");

            Curve invert = Curve.Linear(0f, 1f, 1f, 0f);
            float4[] inverted = RunColorCurve(context, width, height, input,
                BakeCurveLut(invert, identity, identity, identity), 1f);
            for (int x = 0; x < width; x += 17)
            {
                float expected = 1f - x / (float)(width - 1);
                float4 actual = inverted[(height / 2) * width + x];
                (bool ok, string? detail) = Near(actual.x, expected, 0.01f, $"inverted red at x={x}");
                if (!ok) return (ok, detail);
            }

            float4[] half = RunColorCurve(context, width, height, input,
                BakeCurveLut(invert, identity, identity, identity), 0.5f);
            for (int x = 0; x < width; x += 23)
            {
                float value = x / (float)(width - 1);
                float expected = value * 0.5f + (1f - value) * 0.5f;
                float4 actual = half[(height / 2) * width + x];
                (bool ok, string? detail) = Near(actual.x, expected, 0.01f, $"half-strength red at x={x}");
                if (!ok) return (ok, detail);
            }

            // Per-channel ramps: red inverted, green untouched, blue held at 1.
            Curve constantOne = Curve.Constant(0f, 1f, 1f);
            float4[] perChannel = RunColorCurve(context, width, height, input,
                BakeCurveLut(identity, invert, identity, constantOne), 1f);
            for (int x = 0; x < width; x += 31)
            {
                float value = x / (float)(width - 1);
                float4 actual = perChannel[(height / 2) * width + x];
                (bool ok, string? detail) = Near(actual.x, 1f - value, 0.01f, $"red curve at x={x}");
                if (!ok) return (ok, detail);
                (ok, detail) = Near(actual.y, value, 0.01f, $"green curve at x={x}");
                if (!ok) return (ok, detail);
                (ok, detail) = Near(actual.z, 1f, 0.01f, $"blue curve at x={x}");
                if (!ok) return (ok, detail);
            }

            SavePng(Path.Combine(outputDirectory, "curves-ramp-identity.png"), identityOutput, width, height);
            SavePng(Path.Combine(outputDirectory, "curves-ramp-invert.png"), inverted, width, height);
            SavePng(Path.Combine(outputDirectory, "curves-ramp-half.png"), half, width, height);
            return (true, null);
        }

        private static (bool, string?) ColorCurvePipeline()
        {
            using RenderScene scene = new(renderWidth, renderHeight);
            PostProcessing post = scene.Post;

            float4[] baseline = scene.Render();
            if (!AllFinite(baseline)) return (false, "baseline frame has a non-finite pixel");
            float baselineLuma = MeanLuminance(baseline);

            post.toneCurve = Curve.Linear(0f, 0f, 1f, 1.6f);
            float4[] brighter = scene.Render();
            float brighterLuma = MeanLuminance(brighter);
            if (brighterLuma <= baselineLuma + 0.02f)
                return (false, $"brightening tone curve only changed mean luma from {baselineLuma:F4} to {brighterLuma:F4}");

            post.toneCurve = Curve.Linear(0f, 0f, 1f, 0.35f);
            float4[] darker = scene.Render();
            float darkerLuma = MeanLuminance(darker);
            if (darkerLuma >= baselineLuma - 0.02f)
                return (false, $"darkening tone curve only changed mean luma from {baselineLuma:F4} to {darkerLuma:F4}");

            post.toneCurve = Curve.Linear(0f, 0f, 1f, 1f);
            post.redCurve = Curve.Constant(0f, 1f, 0f);
            float4[] noRed = scene.Render();
            float redBefore = MeanChannel(baseline, 0);
            float redAfter = MeanChannel(noRed, 0);
            if (redAfter > redBefore * 0.05f)
                return (false, $"red curve to zero left mean red at {redAfter:F4} (was {redBefore:F4})");

            post.redCurve = Curve.Linear(0f, 0f, 1f, 1f);
            post.blueCurve = Curve.Constant(0f, 1f, 1f);
            float4[] blueFull = scene.Render();
            float blueAfter = MeanChannel(blueFull, 2);
            if (blueAfter < 0.9f)
                return (false, $"blue curve to one only reached mean blue {blueAfter:F4}");

            SavePng(Path.Combine(outputDirectory, "pipeline", "curves-baseline.png"), baseline, renderWidth, renderHeight);
            SavePng(Path.Combine(outputDirectory, "pipeline", "curves-brighter.png"), brighter, renderWidth, renderHeight);
            SavePng(Path.Combine(outputDirectory, "pipeline", "curves-darker.png"), darker, renderWidth, renderHeight);
            SavePng(Path.Combine(outputDirectory, "pipeline", "curves-no-red.png"), noRed, renderWidth, renderHeight);
            SavePng(Path.Combine(outputDirectory, "pipeline", "curves-blue-full.png"), blueFull, renderWidth, renderHeight);
            return (true, null);
        }

        private static (bool, string?) ColorCurveStrengthZero()
        {
            using RenderScene scene = new(renderWidth, renderHeight);
            float4[] baseline = scene.Render();

            scene.Post.toneCurve = Curve.Linear(0f, 0f, 1f, 2f);
            scene.Post.redCurve = Curve.Constant(0f, 1f, 0f);
            scene.Post.colorCurveStrength = 0f;
            float4[] output = scene.Render();

            float maxDifference = MaxAbsoluteDifference(baseline, output);
            if (maxDifference > 1e-5f)
                return (false, $"strength 0 still changed the frame by {maxDifference:G6}");
            return (true, null);
        }

        #endregion

        #region pipeline

        private static (bool, string?) PipelineLensDistortion()
        {
            using RenderScene scene = new(renderWidth, renderHeight);
            PostProcessing post = scene.Post;
            float4[] baseline = scene.Render();

            post.enableLensDistortion = true;
            post.lensDistortionIntensity = 0.55f;
            post.lensDistortionScale = 1.1f;
            post.lensDistortionFieldOfView = 110f;
            post.lensDistortionEdgeMode = PostProcessing.LensDistortionEdgeMode.Clamp;
            post.lensDistortionCenter = new float2(0.5f, 0.5f);

            float4[][] renders = new float4[5][];
            int index = 0;
            foreach (PostProcessing.LensDistortionMode mode in Enum.GetValues<PostProcessing.LensDistortionMode>())
            {
                post.lensDistortionMode = mode;
                float4[] output = scene.Render();
                if (!AllFinite(output)) return (false, $"{mode} produced a non-finite pixel");
                double difference = MeanAbsoluteDifference(baseline, output);
                if (difference < 0.0015)
                    return (false, $"{mode} only changed the frame by {difference:G6}");

                if (NearBlackPixels(output) > NearBlackPixels(baseline) + 2)
                    return (false, $"{mode} introduced near-black pixels");

                renders[index++] = output;
                SavePng(Path.Combine(outputDirectory, "pipeline", $"lens-{mode}.png"), output, renderWidth, renderHeight);
            }

            for (int i = 0; i < renders.Length; i++)
            {
                for (int j = i + 1; j < renders.Length; j++)
                {
                    if (MeanAbsoluteDifference(renders[i], renders[j]) < 1e-4)
                        return (false, $"lens profiles {i} and {j} rendered the same frame");
                }
            }

            post.lensDistortionIntensity = 0f;
            post.lensDistortionScale = 1f;
            post.lensDistortionMode = PostProcessing.LensDistortionMode.Fisheye;
            float4[] identity = scene.Render();
            float maxDifference = MaxAbsoluteDifference(baseline, identity);
            if (maxDifference > 1e-5f)
                return (false, $"zero-intensity lens distortion changed the frame by {maxDifference:G6}");

            SavePng(Path.Combine(outputDirectory, "pipeline", "lens-baseline.png"), baseline, renderWidth, renderHeight);
            return (true, null);
        }

        private static (bool, string?) PipelineChromaticAberration()
        {
            using RenderScene scene = new(renderWidth, renderHeight);
            PostProcessing post = scene.Post;
            float4[] baseline = scene.Render();

            post.enableChromaticAberration = true;
            post.chromaticIntensity = 0.025f;
            post.chromaticFalloff = 1f;
            post.chromaticCenter = new float2(0.5f, 0.5f);
            post.chromaticAberrationMode = PostProcessing.ChromaticAberrationMode.Radial;

            float4[][] renders = new float4[5][];
            int index = 0;
            foreach (PostProcessing.ChromaticAberrationColorMode colorMode in Enum.GetValues<PostProcessing.ChromaticAberrationColorMode>())
            {
                post.chromaticAberrationColorMode = colorMode;
                float4[] output = scene.Render();
                if (!AllFinite(output)) return (false, $"{colorMode} produced a non-finite pixel");
                double difference = MeanAbsoluteDifference(baseline, output);
                if (difference < 0.0002)
                    return (false, $"{colorMode} only changed the frame by {difference:G6}");
                if (NearBlackPixels(output) > NearBlackPixels(baseline) + 2)
                    return (false, $"{colorMode} introduced near-black pixels");

                renders[index++] = output;
                SavePng(Path.Combine(outputDirectory, "pipeline", $"chromatic-{colorMode}.png"), output, renderWidth, renderHeight);
            }

            for (int i = 0; i < renders.Length; i++)
            {
                for (int j = i + 1; j < renders.Length; j++)
                {
                    if (MeanAbsoluteDifference(renders[i], renders[j]) < 1e-5)
                        return (false, $"chromatic colour modes {i} and {j} rendered the same frame");
                }
            }

            post.chromaticIntensity = 0f;
            post.chromaticAberrationColorMode = PostProcessing.ChromaticAberrationColorMode.Spectral;
            float4[] identity = scene.Render();
            float maxDifference = MaxAbsoluteDifference(baseline, identity);
            if (maxDifference > 1e-4f)
                return (false, $"zero-intensity chromatic aberration changed the frame by {maxDifference:G6}");

            SavePng(Path.Combine(outputDirectory, "pipeline", "chromatic-baseline.png"), baseline, renderWidth, renderHeight);
            return (true, null);
        }

        private static (bool, string?) PipelineCombined()
        {
            using RenderScene scene = new(renderWidth, renderHeight);
            PostProcessing post = scene.Post;
            float4[] baseline = scene.Render();

            post.enableLensDistortion = true;
            post.lensDistortionMode = PostProcessing.LensDistortionMode.Barrel;
            post.lensDistortionIntensity = 0.45f;
            post.lensDistortionScale = 1.05f;
            float4[] lensOnly = scene.Render();

            post.enableChromaticAberration = true;
            post.chromaticIntensity = 0.02f;
            float4[] both = scene.Render();

            post.enableLensDistortion = false;
            float4[] chromaticOnly = scene.Render();

            if (MeanAbsoluteDifference(both, lensOnly) < 1e-4)
                return (false, "adding chromatic aberration did not change the lens-distorted frame");
            if (MeanAbsoluteDifference(both, chromaticOnly) < 1e-4)
                return (false, "adding lens distortion did not change the chromatic frame");
            if (MeanAbsoluteDifference(both, baseline) < 0.002)
                return (false, "combined effects did not change the baseline frame");

            SavePng(Path.Combine(outputDirectory, "pipeline", "combined.png"), both, renderWidth, renderHeight);
            return (true, null);
        }

        private static float MeanLuminance(float4[] pixels)
        {
            double total = 0;
            foreach (float4 pixel in pixels) total += (pixel.x + pixel.y + pixel.z) / 3.0;
            return (float)(total / pixels.Length);
        }

        private static float MeanChannel(float4[] pixels, int channel)
        {
            double total = 0;
            foreach (float4 pixel in pixels)
                total += channel switch { 0 => pixel.x, 1 => pixel.y, _ => pixel.z };
            return (float)(total / pixels.Length);
        }

        /// <summary>
        /// Default world, camera and post settings configured for repeatable captures.
        /// </summary>
        private sealed class RenderScene : IDisposable
        {
            private readonly RenderPipeline pipeline;
            private readonly int width;
            private readonly int height;

            public RenderScene(int width, int height)
            {
                this.width = width;
                this.height = height;

                RenderPipeline.DeterministicCapture = true;
                RenderPipeline.ForceCenteredSampling = true;
                DivisionRandom.Seed(12345);

                WorldManager.CreateDefaultWorld(makeCurrent: true);
                World world = WorldManager.CurrentWorld!;

                Camera? camera = null;
                uint cameraEntity = 0;
                foreach ((uint id, Camera candidate) in world.QueryData<Camera>())
                {
                    camera = candidate;
                    cameraEntity = id;
                    break;
                }

                if (camera is null) throw new InvalidOperationException("Default world has no camera.");

                camera.antiAliasing = Camera.AntiAliasingMode.None;
                camera.enableDenoise = false;
                camera.enableTemporalDenoise = false;
                camera.maxRaySteps = 128;

                foreach ((uint _, Reflections reflections) in world.QueryData<Reflections>())
                    reflections.hasReflections = false;
                foreach ((uint _, Refractions refractions) in world.QueryData<Refractions>())
                    refractions.hasRefractions = false;

                Post = world.GetComponent<PostProcessing>(cameraEntity)
                    ?? throw new InvalidOperationException("Default camera has no PostProcessing component.");

                Post.enableDepthOfField = false;
                Post.enableBlur = false;
                Post.enableBloom = false;
                Post.enableVignette = false;
                Post.enableLensDistortion = false;
                Post.enableChromaticAberration = false;
                Post.hueShift = 0f;
                Post.saturation = 1f;
                Post.lightness = 1f;
                Post.contrast = 1f;
                Post.toneCurve = Curve.Linear(0f, 0f, 1f, 1f);
                Post.redCurve = Curve.Linear(0f, 0f, 1f, 1f);
                Post.greenCurve = Curve.Linear(0f, 0f, 1f, 1f);
                Post.blueCurve = Curve.Linear(0f, 0f, 1f, 1f);
                Post.colorCurveStrength = 1f;

                pipeline = new RenderPipeline();
                if (!pipeline.BindCurrentWorld())
                    throw new InvalidOperationException("Failed to bind the current world.");
            }

            public PostProcessing Post { get; }

            public float4[] Render()
            {
                float4[]? pixels = pipeline.RenderFixedFrames(width, height, 2, 1.0 / 60.0);
                if (pixels is null) throw new InvalidOperationException("Render produced no pixels.");
                return (float4[])pixels.Clone();
            }

            public void Dispose()
            {
                RenderPipeline.DeterministicCapture = false;
            }
        }

        #endregion

        #region serialization

        private static (bool, string?) CloneAndSerialize()
        {
            PostProcessing source = new()
            {
                hueShift = 12f,
                saturation = 1.2f,
                toneCurve = Curve.Linear(0f, 0.1f, 1f, 0.8f),
                redCurve = Curve.Linear(0f, 0f, 1f, 0.7f),
                greenCurve = Curve.EaseInOut(0f, 0f, 1f, 1f),
                blueCurve = Curve.Constant(0f, 1f, 0.25f),
                colorCurveStrength = 0.65f,
                enableLensDistortion = true,
                lensDistortionMode = PostProcessing.LensDistortionMode.Fisheye,
                lensDistortionIntensity = 0.45f,
                lensDistortionScale = 1.25f,
                lensDistortionFieldOfView = 135f,
                lensDistortionCenter = new float2(0.45f, 0.55f),
                lensDistortionEdgeMode = PostProcessing.LensDistortionEdgeMode.Mirror,
                enableChromaticAberration = true,
                chromaticAberrationMode = PostProcessing.ChromaticAberrationMode.Vertical,
                chromaticAberrationColorMode = PostProcessing.ChromaticAberrationColorMode.MagentaGreen,
                chromaticIntensity = 0.012f,
                chromaticFalloff = 1.4f,
                chromaticCenter = new float2(0.4f, 0.6f),
            };

            PostProcessing clone = (PostProcessing)source.Clone();
            if (!clone.toneCurve.Equals(source.toneCurve) ||
                !clone.redCurve.Equals(source.redCurve) ||
                !clone.greenCurve.Equals(source.greenCurve) ||
                !clone.blueCurve.Equals(source.blueCurve))
            {
                return (false, "Clone did not copy the curves");
            }

            if (ReferenceEquals(clone.toneCurve, source.toneCurve) ||
                ReferenceEquals(clone.redCurve, source.redCurve) ||
                ReferenceEquals(clone.greenCurve, source.greenCurve) ||
                ReferenceEquals(clone.blueCurve, source.blueCurve))
            {
                return (false, "Clone shares curve instances with the original");
            }

            if (clone.lensDistortionMode != source.lensDistortionMode ||
                !clone.lensDistortionCenter.Equals(source.lensDistortionCenter) ||
                clone.chromaticAberrationColorMode != source.chromaticAberrationColorMode ||
                !clone.chromaticCenter.Equals(source.chromaticCenter) ||
                clone.colorCurveStrength != source.colorCurveStrength)
            {
                return (false, "Clone did not copy the new effect fields");
            }

            CurveKey key = source.toneCurve[1];
            key.value = 0.2f;
            source.toneCurve[1] = key;
            if (clone.toneCurve.Equals(source.toneCurve))
                return (false, "editing the original curve also changed the clone");

            string json = JsonSerializer.Serialize(new ComponentData(source));
            ComponentData? data = JsonSerializer.Deserialize<ComponentData>(json);
            if (data is null) return (false, "component data did not deserialize");

            PostProcessing loaded = new();
            Deserialize.SetComponentProperties(loaded, data.Properties);

            if (!loaded.toneCurve.Equals(source.toneCurve) ||
                !loaded.redCurve.Equals(source.redCurve) ||
                !loaded.greenCurve.Equals(source.greenCurve) ||
                !loaded.blueCurve.Equals(source.blueCurve))
            {
                return (false, "serialized curves did not round-trip");
            }

            if (loaded.lensDistortionMode != source.lensDistortionMode ||
                loaded.lensDistortionEdgeMode != source.lensDistortionEdgeMode ||
                !loaded.lensDistortionCenter.Equals(source.lensDistortionCenter) ||
                loaded.chromaticAberrationMode != source.chromaticAberrationMode ||
                loaded.chromaticAberrationColorMode != source.chromaticAberrationColorMode ||
                !loaded.chromaticCenter.Equals(source.chromaticCenter) ||
                loaded.colorCurveStrength != source.colorCurveStrength)
            {
                return (false, "serialized effect settings did not round-trip");
            }

            return (true, null);
        }

        #endregion

        #region ui

        private static (bool, string?) RenderInspectorPreviews()
        {
            return PostProcessUiPreview.Render(outputDirectory);
        }

        #endregion

        private static bool HasFlag(string[] args, string flag) =>
            Array.Exists(args, argument => string.Equals(argument, flag, StringComparison.OrdinalIgnoreCase));

        private static string GetString(string[] args, string name, string fallback)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            }
            return fallback;
        }

        private static int GetInt(string[] args, string name, int fallback)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                {
                    return value;
                }
            }
            return fallback;
        }
    }
}
