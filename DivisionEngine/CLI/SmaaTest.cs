//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// `DivisionEngine.Editor.exe --cli smaatest`
//
// Headless quality gate for subpixel morphological anti-aliasing. Renders the default
// scene without anti-aliasing and with SMAA, renders a 2x-supersampled reference of the
// same frame, downsamples it, and compares both candidates against that reference on
// high-gradient edge pixels. Exits 1 when SMAA does not measurably beat no-AA.
//
using DivisionEngine.Components;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Rendering;
using DivisionEngine.Serialization;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Headless SMAA regression/quality test.
    /// </summary>
    internal static class SmaaTest
    {
        /// <summary>Minimum error reduction over the pixels SMAA changes.</summary>
        private const double RequiredChangedImprovement = 0.02;

        /// <summary>Minimum error reduction over the whole edge mask.</summary>
        private const double RequiredEdgeImprovement = 0.005;

        /// <summary>
        /// Runs the <c>--cli smaatest</c> command.
        /// </summary>
        public static bool Run(string[] args)
        {
            int width = GetInt(args, "--width", 640);
            int height = GetInt(args, "--height", 360);
            int frames = GetInt(args, "--fixed-frame", 2);
            if (width < 64 || height < 64 || frames < 1)
                throw new ArgumentException("--width/--height must be at least 64 and --fixed-frame at least 1.");

            RenderPipeline.DeterministicCapture = true;
            MathUtilities.Random.Seed(12345);

            WorldManager.CreateDefaultWorld(makeCurrent: true);
            World world = WorldManager.CurrentWorld!;

            Camera? camera = null;
            foreach ((uint _, Camera candidate) in world.QueryData<Camera>())
            {
                camera = candidate;
                break;
            }
            if (camera is null) throw new InvalidOperationException("Default world has no camera.");

            // Both candidates must see exactly the same shading; reflections and
            // refractions use frame-dependent sample indices, and the AA comparison
            // only cares about geometric edges.
            camera.enableFxaa = false;
            camera.enableCtss = false;
            camera.enableSmaa = false;
            camera.enableDenoise = false;
            camera.maxRaySteps = 256;
            camera.debugCTSS = Camera.AntiAliasingDebugMode.Disabled;
            foreach ((uint _, PostProcessing postProcess) in world.QueryData<PostProcessing>())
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
            foreach ((uint _, Reflections reflections) in world.QueryData<Reflections>())
                reflections.hasReflections = false;
            foreach ((uint _, Refractions refractions) in world.QueryData<Refractions>())
                refractions.hasRefractions = false;

            RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld())
                throw new InvalidOperationException("Failed to bind the current world.");

            // Every pass samples pixel centres so the comparison isolates anti-aliasing,
            // not the phase of the primary ray sample grid.
            RenderPipeline.ForceCenteredSampling = true;

            Console.WriteLine($"smaatest: rendering {width}x{height} no-AA, SMAA and a {width * 2}x{height * 2} reference...");

            camera.enableFxaa = false;
            camera.enableCtss = false;
            camera.enableSmaa = false;
            // Pixels is reused across same-sized renders, so snapshot each pass.
            float4[] noAaPixels = (float4[])(pipeline.RenderFixedFrames(width, height, frames, 1.0 / 60.0)
                ?? throw new InvalidOperationException("No-AA render produced no pixels.")).Clone();

            camera.enableSmaa = true;
            camera.smaaThreshold = 0.1f;
            camera.smaaMaxSearchSteps = 16;
            camera.smaaMaxSearchStepsDiag = 8;
            camera.smaaCornerRounding = 25;
            camera.smaaLocalContrast = true;
            camera.smaaDiagonalDetection = true;
            camera.smaaDepthPredication = Array.IndexOf(args, "--no-predication") < 0;
            camera.smaaPredicationThreshold = GetFloat(args, "--pred-threshold", 0.1f);
            camera.smaaPredicationScale = GetFloat(args, "--pred-scale", 1f);
            camera.smaaPredicationStrength = GetFloat(args, "--pred-strength", 0.4f);
            float4[] smaaPixels = (float4[])(pipeline.RenderFixedFrames(width, height, frames, 1.0 / 60.0)
                ?? throw new InvalidOperationException("SMAA render produced no pixels.")).Clone();

            // Debug views prove the intermediate buffers are populated and give the
            // edge/weight textures a picture in the artifacts folder.
            camera.debugCTSS = Camera.AntiAliasingDebugMode.SmaaEdges;
            float4[] edgePixels = (float4[])(pipeline.RenderFixedFrames(width, height, frames, 1.0 / 60.0)
                ?? throw new InvalidOperationException("SMAA edge debug render produced no pixels.")).Clone();
            camera.debugCTSS = Camera.AntiAliasingDebugMode.SmaaWeights;
            float4[] weightPixels = (float4[])(pipeline.RenderFixedFrames(width, height, frames, 1.0 / 60.0)
                ?? throw new InvalidOperationException("SMAA weight debug render produced no pixels.")).Clone();
            camera.debugCTSS = Camera.AntiAliasingDebugMode.Disabled;

            // Stacked configuration: CTSS inside the SDF pass, then SMAA and FXAA in
            // post. Proves the toggles combine and the pipeline stays finite.
            camera.enableCtss = true;
            camera.enableFxaa = true;
            camera.enableSmaa = true;
            float4[] comboPixels = (float4[])(pipeline.RenderFixedFrames(width, height, 1, 1.0 / 60.0)
                ?? throw new InvalidOperationException("Combined AA render produced no pixels.")).Clone();
            camera.enableFxaa = false;
            camera.enableCtss = false;
            camera.enableSmaa = false;

            // 4x SSAA reference: render at 2x and average each 2x2 block.
            
            camera.enableCtss = false;
            camera.enableSmaa = false;
            float4[] referencePixels = (float4[])(pipeline.RenderFixedFrames(width * 2, height * 2, frames, 1.0 / 60.0)
                ?? throw new InvalidOperationException("Reference render produced no pixels.")).Clone();

            float[] noAaLuma = Luminance(noAaPixels);
            float[] smaaLuma = Luminance(smaaPixels);
            float[] reference = Downsample2x(Luminance(referencePixels), width, height);

            bool[] edges = EdgeMask(reference, width, height);

            string? outputDirectory = GetString(args, "--out", null);
            if (!string.IsNullOrWhiteSpace(outputDirectory))
            {
                Directory.CreateDirectory(outputDirectory);
                SavePng(Path.Combine(outputDirectory, "noaa.png"), noAaPixels, width, height);
                SavePng(Path.Combine(outputDirectory, "smaa.png"), smaaPixels, width, height);
                SaveLuma(Path.Combine(outputDirectory, "reference.png"), reference, width, height);
                SaveMask(Path.Combine(outputDirectory, "edges.png"), edges, width, height);
                SavePng(Path.Combine(outputDirectory, "smaa-edges.png"), edgePixels, width, height);
                SavePng(Path.Combine(outputDirectory, "smaa-weights.png"), weightPixels, width, height);
                SaveRaw(Path.Combine(outputDirectory, "noaa.f32"), noAaPixels);
                SaveRaw(Path.Combine(outputDirectory, "smaa.f32"), smaaPixels);
                SaveRaw(Path.Combine(outputDirectory, "edge.f32"), edgePixels);
                SaveRaw(Path.Combine(outputDirectory, "weight.f32"), weightPixels);
                SavePng(Path.Combine(outputDirectory, "smaa-combined.png"), comboPixels, width, height);
                SaveRaw(Path.Combine(outputDirectory, "combo.f32"), comboPixels);
                Console.WriteLine($"smaatest: wrote images to {outputDirectory}");
            }

            int edgeCount = 0;
            double noAaEdgeError = 0;
            double smaaEdgeError = 0;
            double noAaError = 0;
            double smaaError = 0;
            int nan = 0;
            int changedPixels = 0;
            int changedEdgePixels = 0;
            double noAaChangedError = 0;
            double smaaChangedError = 0;
            int debugEdgePixels = 0;
            int comboNan = 0;
            int comboChangedPixels = 0;
            float[] comboLuma = Luminance(comboPixels);
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int index = y * width + x;
                    if (float.IsNaN(smaaLuma[index]) || float.IsInfinity(smaaLuma[index])) nan++;

                    double a = Math.Abs(noAaLuma[index] - reference[index]);
                    double b = Math.Abs(smaaLuma[index] - reference[index]);
                    noAaError += a;
                    smaaError += b;
                    if (edges[index])
                    {
                        edgeCount++;
                        noAaEdgeError += a;
                        smaaEdgeError += b;
                    }

                    if (Math.Abs(smaaLuma[index] - noAaLuma[index]) > 0.01)
                    {
                        changedPixels++;
                        noAaChangedError += a;
                        smaaChangedError += b;
                        if (edges[index]) changedEdgePixels++;
                    }

                    float4 debugEdge = edgePixels[index];
                    if (debugEdge.x > 0.5f || debugEdge.y > 0.5f) debugEdgePixels++;

                    if (float.IsNaN(comboLuma[index]) || float.IsInfinity(comboLuma[index])) comboNan++;
                    if (Math.Abs(comboLuma[index] - noAaLuma[index]) > 0.005) comboChangedPixels++;
                }
            }
            int pixels = width * height;
            noAaError /= pixels;
            smaaError /= pixels;
            if (edgeCount > 0)
            {
                noAaEdgeError /= edgeCount;
                smaaEdgeError /= edgeCount;
            }

            double improvement = noAaEdgeError > 1e-9 ? 1.0 - smaaEdgeError / noAaEdgeError : 0.0;
            double changedFraction = pixels > 0 ? changedPixels / (double)pixels : 0.0;
            double comboChangedFraction = pixels > 0 ? comboChangedPixels / (double)pixels : 0.0;
            double changedImprovement = noAaChangedError > 1e-9
                ? 1.0 - smaaChangedError / noAaChangedError
                : 0.0;

            // The new fields must survive the two paths an editor camera takes: a world
            // snapshot (Clone) and the component dictionary used by the project format.
            // Enable all three first so the round-trip actually exercises every toggle.
            camera.enableFxaa = true;
            camera.enableCtss = true;
            camera.enableSmaa = true;
            bool settingsRoundTrip = CameraSettingsRoundTrip(camera, out string roundTripDetail);

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "{{\"width\":{0},\"height\":{1},\"frames\":{2},\"edgePixels\":{3},\"noAaEdgeMae\":{4:F6},\"smaaEdgeMae\":{5:F6},\"edgeImprovement\":{6:F4},\"changedPixels\":{7},\"changedFraction\":{8:F4},\"changedEdgePixels\":{9},\"changedNoAaMae\":{10:F6},\"changedSmaaMae\":{11:F6},\"changedImprovement\":{12:F4},\"noAaMae\":{13:F6},\"smaaMae\":{14:F6},\"debugEdgePixels\":{15},\"comboChangedFraction\":{16:F4},\"comboNan\":{17},\"nan\":{18}}}",
                width, height, frames, edgeCount, noAaEdgeError, smaaEdgeError, improvement,
                changedPixels, changedFraction, changedEdgePixels, noAaChangedError / Math.Max(changedPixels, 1),
                smaaChangedError / Math.Max(changedPixels, 1), changedImprovement,
                noAaError, smaaError, debugEdgePixels, comboChangedFraction, comboNan, nan));

            // Two bars have to be met. Where SMAA acts it must move toward the 4x reference,
            // and the whole edge mask must get better. The edge mask also carries the
            // debug-view check: an SMAA run that reports no edges at all is broken even
            // when the image happens to be flat.
            bool improvedEdgePixels = improvement >= RequiredEdgeImprovement;
            bool pass = nan == 0 && edgeCount > 0 && debugEdgePixels > 0 && settingsRoundTrip &&
                        comboNan == 0 && comboChangedFraction >= 0.002 &&
                        changedFraction >= 0.002 &&
                        changedImprovement >= RequiredChangedImprovement &&
                        improvedEdgePixels;
            Console.WriteLine(pass
                ? $"smaatest: PASS (SMAA changed {changedFraction:P2} of pixels, reduced their error by {changedImprovement:P1}, " +
                  $"edge-mask error by {improvement:P1})"
                : $"smaatest: FAIL (changed {changedFraction:P2} of pixels, changed error improvement {changedImprovement:P1} " +
                  $"(need {RequiredChangedImprovement:P0}), edge-mask improvement {improvement:P1} (need {RequiredEdgeImprovement:P1}), " +
                  $"debug edge pixels {debugEdgePixels}, combined AA NaN pixels {comboNan}, " +
                  $"settings round-trip {roundTripDetail})");
            DivisionCLI.SetExitCode(pass ? 0 : 1);
            RenderPipeline.DeterministicCapture = false;
            RenderPipeline.ForceCenteredSampling = false;
            return true;
        }

        /// <summary>
        /// Verifies that the SMAA camera settings survive a clone and the component
        /// dictionary round-trip used by world snapshots and the project format.
        /// </summary>
        private static bool CameraSettingsRoundTrip(Camera source, out string detail)
        {
            static bool Matches(Camera camera, Camera expected)
            {
                return camera.enableFxaa == expected.enableFxaa
                    && camera.enableCtss == expected.enableCtss
                    && camera.enableSmaa == expected.enableSmaa
                    && camera.smaaThreshold == expected.smaaThreshold
                    && camera.smaaMaxSearchSteps == expected.smaaMaxSearchSteps
                    && camera.smaaMaxSearchStepsDiag == expected.smaaMaxSearchStepsDiag
                    && camera.smaaCornerRounding == expected.smaaCornerRounding
                    && camera.smaaLocalContrast == expected.smaaLocalContrast
                    && camera.smaaDiagonalDetection == expected.smaaDiagonalDetection
                    && camera.smaaDepthPredication == expected.smaaDepthPredication
                    && camera.smaaPredicationThreshold == expected.smaaPredicationThreshold
                    && camera.smaaPredicationScale == expected.smaaPredicationScale
                    && camera.smaaPredicationStrength == expected.smaaPredicationStrength
                    && camera.debugCTSS == expected.debugCTSS;
            }

            Camera clone = (Camera)source.Clone();
            if (!Matches(clone, source))
            {
                detail = "clone lost SMAA settings";
                return false;
            }

            Camera loaded = new();
            Deserialize.SetComponentProperties(loaded, Serialize.Component(source));
            if (!Matches(loaded, source))
            {
                detail = "component serialization lost SMAA settings";
                return false;
            }

            // The legacy single-mode property still maps onto the toggles.
            Camera legacy = new()
            {
                antiAliasing = Camera.AntiAliasingMode.FXAA
            };
            if (!legacy.enableFxaa || legacy.enableCtss || legacy.enableSmaa)
            {
                detail = "legacy antiAliasing selector did not map to the FXAA toggle";
                return false;
            }

            // An old world file stores the same key; loading it must migrate.
            Camera migrated = new();
            Deserialize.SetComponentProperties(migrated, new Dictionary<string, string>
            {
                ["antiAliasing"] = "CTSS",
            });
            if (!migrated.enableCtss || migrated.enableFxaa || migrated.enableSmaa)
            {
                detail = "legacy antiAliasing world key was not migrated";
                return false;
            }

            detail = "ok";
            return true;
        }

        private static float[] Luminance(float4[] pixels)
        {
            float[] luma = new float[pixels.Length];
            for (int i = 0; i < pixels.Length; i++)
                luma[i] = pixels[i].x * 0.299f + pixels[i].y * 0.587f + pixels[i].z * 0.114f;
            return luma;
        }

        /// <summary>Box-filters a 2x image down to the target resolution.</summary>
        private static float[] Downsample2x(float[] source, int width, int height)
        {
            float[] result = new float[width * height];
            int sourceWidth = width * 2;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int sx = x * 2;
                    int sy = y * 2;
                    float sum = source[sy * sourceWidth + sx] +
                                source[sy * sourceWidth + sx + 1] +
                                source[(sy + 1) * sourceWidth + sx] +
                                source[(sy + 1) * sourceWidth + sx + 1];
                    result[y * width + x] = sum * 0.25f;
                }
            }
            return result;
        }

        /// <summary>High-gradient pixels in the reference, dilated by one pixel.</summary>
        private static bool[] EdgeMask(float[] luma, int width, int height)
        {
            bool[] raw = new bool[width * height];
            for (int y = 1; y < height - 1; y++)
            {
                for (int x = 1; x < width - 1; x++)
                {
                    int i = y * width + x;
                    float dx = Math.Abs(luma[i + 1] - luma[i - 1]);
                    float dy = Math.Abs(luma[i + width] - luma[i - width]);
                    raw[i] = dx + dy > 0.06f;
                }
            }

            bool[] dilated = new bool[width * height];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    bool edge = false;
                    for (int oy = -1; oy <= 1 && !edge; oy++)
                    {
                        for (int ox = -1; ox <= 1; ox++)
                        {
                            int nx = x + ox;
                            int ny = y + oy;
                            if (nx < 0 || nx >= width || ny < 0 || ny >= height) continue;
                            if (raw[ny * width + nx]) { edge = true; break; }
                        }
                    }
                    dilated[y * width + x] = edge;
                }
            }
            return dilated;
        }

        private static void SavePng(string path, float4[] pixels, int width, int height)
        {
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
            using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
            using FileStream stream = File.Create(path);
            data.SaveTo(stream);
        }

        private static void SaveLuma(string path, float[] luma, int width, int height)
        {
            float4[] pixels = new float4[width * height];
            for (int i = 0; i < pixels.Length; i++) pixels[i] = new float4(luma[i], luma[i], luma[i], 1f);
            SavePng(path, pixels, width, height);
        }

        /// <summary>
        /// Writes a float4 image as raw little-endian RGBA floats (x fastest) so the
        /// exact render can be compared against an offline reference without 8-bit
        /// quantisation hiding sub-LSB differences.
        /// </summary>
        private static void SaveRaw(string path, float4[] pixels)
        {
            float[] values = new float[pixels.Length * 4];
            for (int i = 0; i < pixels.Length; i++)
            {
                values[i * 4 + 0] = pixels[i].x;
                values[i * 4 + 1] = pixels[i].y;
                values[i * 4 + 2] = pixels[i].z;
                values[i * 4 + 3] = pixels[i].w;
            }
            byte[] bytes = new byte[values.Length * 4];
            Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
            File.WriteAllBytes(path, bytes);
        }

        private static void SaveMask(string path, bool[] mask, int width, int height)
        {
            float4[] pixels = new float4[width * height];
            for (int i = 0; i < pixels.Length; i++)
            {
                float v = mask[i] ? 1f : 0f;
                pixels[i] = new float4(v, v, v, 1f);
            }
            SavePng(path, pixels, width, height);
        }

        private static int GetInt(string[] args, string name, int fallback)
        {
            int index = Array.IndexOf(args, name);
            if (index >= 0 && index + 1 < args.Length &&
                int.TryParse(args[index + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                return value;
            return fallback;
        }

        private static string? GetString(string[] args, string name, string? fallback)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
        }

        private static float GetFloat(string[] args, string name, float fallback)
        {
            int index = Array.IndexOf(args, name);
            if (index >= 0 && index + 1 < args.Length &&
                float.TryParse(args[index + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
                return value;
            return fallback;
        }
    }
}
