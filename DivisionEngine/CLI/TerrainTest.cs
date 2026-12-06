//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// `DivisionEngine.Editor.exe --cli terrain <command>` - terrain system tools and
// regression tests for the procedural height field, the erosion filter, the
// Catmull-Rom heightmap reconstruction and the quadtree chunk addressing.
//
#pragma warning disable CA1416 // Validate platform compatibility

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using DivisionEngine.Components;
using DivisionEngine.Components.Lights;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Components.SDFs.Fractals;
using DivisionEngine.Components.SDFs.Primitives;
using DivisionEngine.MathUtilities;
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.Projects.Assets;
using DivisionEngine.Projects;
using DivisionEngine.Rendering;
using DivisionEngine.Rendering.ShaderUtilities;
using DivisionEngine.Rendering.Terrain;
using DivisionEngine.Systems;
using SkiaSharp;
using Environment = DivisionEngine.Components.Environment;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Terrain CLI: reference images, benchmarks, unit checks, GPU/CPU conformance
    /// and a dedicated terrain capture scene.
    /// </summary>
    internal static class TerrainTest
    {
        public static bool Run(string[] args)
        {
            string command = args.Length > 2 ? args[2].ToLowerInvariant() : "help";
            try
            {
                switch (command)
                {
                    case "image": return RunImage(args);
                    case "bench": return RunBench(args);
                    case "unit": return RunUnit(args);
                    case "gputest": return RunGpuTest(args);
                    case "preview": return RunPreview(args);
                    case "shot": return RunShot(args);
                    case "textures": return RunTextures(args);
                    case "glass": return RunGlass(args);
                    case "grass": return RunGrass(args);
                    case "stream": return RunStream(args);
                    case "project": return RunProject(args);
                    case "default": return RunDefaultWorld(args);
                    case "help":
                    case "--help":
                    case "-h":
                        PrintHelp();
                        DivisionCLI.SetExitCode(0);
                        return true;
                    default:
                        Console.Error.WriteLine($"Unknown terrain command '{command}'.");
                        PrintHelp();
                        DivisionCLI.SetExitCode(1);
                        return true;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"terrain: {ex}");
                DivisionCLI.SetExitCode(1);
                return true;
            }
        }

        private static void PrintHelp()
        {
            Console.WriteLine("""
                Division CLI - terrain commands

                Usage:
                  DivisionEngine.Editor.exe --cli terrain <command> [options]

                Commands:
                  image    Render CPU height/ridge/erosion/shaded reference images
                           Options: --out <dir> --size N --terrain-size N --terrain-height N
                                    --terrain-scale F --terrain-seed N --terrain-octaves N
                                    --terrain-lacunarity F --terrain-persistence F
                                    --terrain-curve-power F
                                    --terrain-frequency F --no-erosion
                  bench    Benchmark CPU chunk baking
                           Options: --chunk N --iterations N
                  unit     Run height-field, interpolation, seam and quadtree checks
                  gputest  Compare the GPU bake shader against the CPU bake
                           Options: --chunk N
                  preview  Ray-march the CPU height field into a reference render
                           Options: --out <file> --width N --height N --grid N
                                    --terrain-size N --terrain-height N
                                    --terrain-scale F --terrain-seed N --terrain-octaves N
                                    --terrain-lacunarity F --terrain-persistence F
                                    --terrain-curve-power F
                                    --terrain-frequency F --no-erosion
                  shot     Render a dedicated eroded-terrain scene
                           Options: --out <file> --width N --height N --fixed-frame N
                                    --terrain-size N --terrain-height N
                                    --terrain-scale F --terrain-seed N --terrain-octaves N
                                    --terrain-lacunarity F --terrain-persistence F
                                    --terrain-curve-power F
                                    --terrain-frequency F --heightmap-size N
                                    --interpolation bilinear|hermite
                                    --textures procedural|flat|none  (terrain material layers)
                                    --no-normal-maps --no-roughness-maps
                                    --legacy-material  (classic SDFMaterial palette instead)
                                    --glass --glass-radius F --glass-roughness F --glass-absorption F
                                    --glass-box  (opaque box behind the glass)
                                    --ground-tiling N --cliff-tiling N --snow-tiling N
                                    --cliff-start F --cliff-end F --snow-start F --snow-end F
                                    --infinite --levels N --chunks-per-level N
                                    --chunk-resolution N --chunk-size F
                                    --terrain-smooth F  (infinite: distance where the outer
                                                         rings start smoothing; 0 = never)
                                    --no-erosion --pos x,y,z --look x,y,z
                                    --no-post --voxel (use the voxel clipmap renderer)
                                    --grass --grass-spacing F --grass-height F --grass-radius F
                                    --no-shadows  (disable terrain shadow casting)
                                    --no-prewarm  (infinite: capture mid-streaming)
                                    --diagnostics  (print GPU metadata / buffer diagnostics)
                  textures Render the terrain with textured ground/cliff/snow layers and verify
                           numerically that every layer lands and samples correctly
                           Options: --out <dir> --width N --height N
                  glass    Verify a refractive object in front of the terrain transmits the
                           terrain instead of rendering it black
                           Options: --out <dir> --width N --height N --glass-radius F
                                    --glass-roughness F --glass-absorption F
                  grass    Check the SDF grass blade field (CPU), then render a ground-level
                           scene with and without grass and verify coverage, structure,
                           layer masks, the distance cutoff, wind, height variation, colour
                           continuity, cost and the agreement with a CPU reference march of
                           the reference technique
                           Options: --out <dir> --width N --height N
                                    --grass-height F --grass-spacing F --grass-width F
                                    --grass-radius F --grass-wind F
                                    --grass-height-variation F --grass-height-scale F
                                    --grass-color-blend F --grass-curve-power F
                                    --eye-height F --look-distance F --fov F
                                    --grass-slope-start F --grass-slope-end F
                                    --grass-shadows  (let the blades cast shadows)
                                    --cpu-only  (skip everything that needs the GPU)
                                    --no-reference  (skip the CPU reference march)
                  stream   Stream an infinite terrain on the GPU and check the result
                           Options: --levels N --chunks-per-level N --chunk-resolution N
                                    --chunk-size F --terrain-smooth F --no-erosion
                  help     Show this message
                """);
        }

        #region options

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

        private static float GetFloat(string[] args, string name, float fallback)
        {
            int index = Array.IndexOf(args, name);
            if (index >= 0 && index + 1 < args.Length &&
                float.TryParse(args[index + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
                return value;
            return fallback;
        }

        private static bool HasFlag(string[] args, string name) => Array.IndexOf(args, name) >= 0;

        private static SDFTerrain MakeTerrain(string[] args)
        {
            SDFTerrain terrain = new SDFTerrain
            {
                size = GetFloat(args, "--terrain-size", 500f),
                height = GetFloat(args, "--terrain-height", 90f),
                terrainScale = GetFloat(args, "--terrain-scale", 1f),
                seed = GetInt(args, "--terrain-seed", 0),
                heightOctaves = GetInt(args, "--terrain-octaves", 3),
                heightLacunarity = GetFloat(args, "--terrain-lacunarity", 2f),
                heightGain = GetFloat(args, "--terrain-persistence", 0.1f),
                frequency = GetFloat(args, "--terrain-frequency", 0.0015f),
                heightmapSize = GetInt(args, "--heightmap-size", 1024),
                infinite = HasFlag(args, "--infinite"),
                erosion = !HasFlag(args, "--no-erosion"),
                levels = GetInt(args, "--levels", 9),
                chunkResolution = GetInt(args, "--chunk-resolution", 128),
                chunkSize = GetFloat(args, "--chunk-size", 40f),
                chunksPerLevel = GetInt(args, "--chunks-per-level", 3),
                smoothStartDistance = GetFloat(args, "--terrain-smooth", 0f),
            };

            // --interpolation bilinear|hermite (case-insensitive; "bicubic" is the
            // old name for Hermite and is still accepted so existing scripts work)
            string interpolation = GetString(args, "--interpolation", "");
            if (!string.IsNullOrWhiteSpace(interpolation))
            {
                if (string.Equals(interpolation, "bicubic", StringComparison.OrdinalIgnoreCase))
                    terrain.interpolation = SDFTerrain.Interpolation.Hermite;
                else if (Enum.TryParse(interpolation, ignoreCase: true, out SDFTerrain.Interpolation mode))
                    terrain.interpolation = mode;
                else
                    throw new ArgumentException(
                        $"--interpolation must be bilinear or hermite (got '{interpolation}').");
            }

            // --terrain-curve-power F builds a simple y = x^F height remap curve for the
            // tools; the editor exposes the full curve field.
            float curvePower = GetFloat(args, "--terrain-curve-power", 1f);
            if (math.abs(curvePower - 1f) > 1e-4f)
                terrain.heightCurve = TerrainCurves.Power(curvePower);

            return terrain;
        }

        #endregion

        #region image

        private static bool RunImage(string[] args)
        {
            int size = GetInt(args, "--size", 768);
            string outDirectory = GetString(args, "--out", Path.Combine(System.Environment.CurrentDirectory, "artifacts", "terrain-images"));
            Directory.CreateDirectory(outDirectory);

            SDFTerrain terrain = MakeTerrain(args);
            TerrainDTO meta = TerrainSystem.CreateMetadata(terrain, default);

            float extent = terrain.infinite ? 900f : terrain.size;
            float[] heights = new float[size * size];
            float[] ridges = new float[size * size];
            float[] erosions = new float[size * size];
            float[] slopes = new float[size * size];
            float minHeight = float.MaxValue, maxHeight = float.MinValue;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float wx = ((x + 0.5f) / size * 2f - 1f) * extent;
                    float wz = ((y + 0.5f) / size * 2f - 1f) * extent;
                    float ridge, erosion;
                    float4 sample = TerrainRendering.Heightmap(new float2(wx, wz), meta, out ridge, out erosion);
                    int i = y * size + x;
                    heights[i] = sample.x;
                    slopes[i] = math.length(new float2(sample.y, sample.z));
                    ridges[i] = sample.w;
                    erosions[i] = erosion;
                    minHeight = math.min(minHeight, sample.x);
                    maxHeight = math.max(maxHeight, sample.x);
                }
            }

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "terrain image: {0}x{0} over [-{1:F0},{1:F0}], height [{2:F2},{3:F2}], erosion={4}",
                size, extent, minHeight, maxHeight, terrain.erosion));

            WriteImage(Path.Combine(outDirectory, "height.png"), size, size, (x, y) =>
            {
                float t = (heights[y * size + x] - minHeight) / math.max(maxHeight - minHeight, 1e-6f);
                byte v = (byte)System.Math.Clamp((int)(t * 255f), 0, 255);
                return new SKColor(v, v, v);
            });

            WriteImage(Path.Combine(outDirectory, "ridge.png"), size, size, (x, y) =>
            {
                byte v = (byte)System.Math.Clamp((int)(ridges[y * size + x] * 255f), 0, 255);
                return new SKColor(v, v, v);
            });

            WriteImage(Path.Combine(outDirectory, "erosion.png"), size, size, (x, y) =>
            {
                byte v = (byte)System.Math.Clamp((int)(erosions[y * size + x] * 255f), 0, 255);
                return new SKColor(v, v, v);
            });

            // Shaded relief with the reference palette.
            float3 sun = math.normalize(new float3(-0.55f, 0.7f, -0.45f));
            WriteImage(Path.Combine(outDirectory, "shaded.png"), size, size, (x, y) =>
            {
                int i = y * size + x;
                float h = (heights[i] - minHeight) / math.max(maxHeight - minHeight, 1e-6f);
                float slope = slopes[i];
                float3 normal = math.normalize(new float3(-slope, 1f, 0f));
                float ndotl = math.max(math.dot(normal, sun), 0f);
                float light = 0.32f + 0.78f * ndotl;

                float3 grass = math.lerp(new float3(0.10f, 0.20f, 0.07f), new float3(0.38f, 0.46f, 0.16f), ridges[i]);
                float3 rock = math.lerp(new float3(0.20f, 0.22f, 0.26f), new float3(0.46f, 0.47f, 0.5f), ridges[i]);
                float3 dirt = new float3(0.38f, 0.32f, 0.24f);
                float3 snow = new float3(0.93f, 0.95f, 0.98f);

                float steep = math.saturate((0.82f - 1f / math.sqrt(1f + slope * slope)) * 3f);
                float3 color = math.lerp(grass, dirt, math.saturate(steep * 0.5f));
                color = math.lerp(color, rock, steep);
                color = math.lerp(color, snow, math.smoothstep(0.72f, 0.82f, h));
                float drainage = math.saturate((1f - math.saturate(ridges[i] / 0.34f)) * 1.5f);
                color = math.lerp(color, new float3(0.05f, 0.08f, 0.07f), drainage * 0.6f);
                color = color * light * 1.25f;

                return ToColor(color);
            });

            Console.WriteLine($"terrain image: wrote {outDirectory}");
            DivisionCLI.SetExitCode(0);
            return true;
        }

        #endregion

        #region bench

        private static bool RunBench(string[] args)
        {
            int chunk = GetInt(args, "--chunk", 96);
            int iterations = GetInt(args, "--iterations", 3);
            SDFTerrain terrain = MakeTerrain(args);
            TerrainDTO meta = TerrainSystem.CreateMetadata(terrain, default);
            int stride = chunk + 2;

            // Warm up the JIT.
            TerrainChunkBaker.BakeChunk(meta, new float2(0f, 0f), 32f, chunk, stride);

            double best = double.MaxValue;
            for (int i = 0; i < iterations; i++)
            {
                System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
                TerrainChunkBaker.BakeChunk(meta, new float2(i * 32f, 0f), 32f, chunk, stride);
                watch.Stop();
                best = System.Math.Min(best, watch.Elapsed.TotalMilliseconds);
            }

            int texels = stride * stride;
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "{{\"chunk\":{0},\"texels\":{1},\"erosion\":{2},\"bestMs\":{3:F2},\"msPerTexel\":{4:F4},\"chunksPerSecond\":{5:F2}}}",
                chunk, texels, terrain.erosion, best, best / texels, 1000.0 / best));
            DivisionCLI.SetExitCode(0);
            return true;
        }

        #endregion

        #region unit

        private static bool RunUnit(string[] args)
        {
            int passed = 0, failed = 0;
            void Check(string name, Func<bool> check)
            {
                try
                {
                    if (check()) { passed++; Console.WriteLine($"  PASS  {name}"); }
                    else { failed++; Console.WriteLine($"  FAIL  {name}"); }
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.WriteLine($"  FAIL  {name} ({ex.GetType().Name}: {ex.Message})");
                    Console.WriteLine(ex.StackTrace);
                }
            }

            Console.WriteLine("Terrain unit checks");
            SDFTerrain terrain = MakeTerrain(args);
            TerrainDTO meta = TerrainSystem.CreateMetadata(terrain, default);

            Check("Base height stays finite and bounded", () =>
            {
                for (int i = 0; i < 2000; i++)
                {
                    float x = (i % 50 - 25) * 31.7f;
                    float z = (i / 50 - 20) * 27.3f;
                    float3 b = TerrainRendering.BaseHeight(new float2(x, z), meta);
                    if (!float.IsFinite(b.x) || !float.IsFinite(b.y) || !float.IsFinite(b.z)) return false;
                    if (math.abs(b.x) > meta.heightScale * 2.0f) return false;
                }
                return true;
            });

            Check("Eroded height stays finite", () =>
            {
                for (int i = 0; i < 2000; i++)
                {
                    float x = (i % 50 - 25) * 31.7f;
                    float z = (i / 50 - 20) * 27.3f;
                    float ridge, erosion;
                    float4 s = TerrainRendering.Heightmap(new float2(x, z), meta, out ridge, out erosion);
                    if (!float.IsFinite(s.x) || !float.IsFinite(s.y) || !float.IsFinite(s.z)) return false;
                    if (ridge < 0f || ridge > 1f) return false;
                    if (erosion < 0f || erosion > 1f) return false;
                }
                return true;
            });

            Check("Terrain seed shifts the whole landscape and stays deterministic", () =>
            {
                SDFTerrain unseeded = MakeTerrain(args);
                unseeded.seed = 0;
                TerrainDTO noSeed = TerrainSystem.CreateMetadata(unseeded, default);

                SDFTerrain seededTerrain = MakeTerrain(args);
                seededTerrain.seed = 4242;
                TerrainDTO seeded = TerrainSystem.CreateMetadata(seededTerrain, default);
                TerrainDTO seededAgain = TerrainSystem.CreateMetadata(seededTerrain, default);

                // Seed 0 must be the identity, so scenes authored before seeds keep their terrain.
                if (noSeed.seedOffset.x != 0f || noSeed.seedOffset.y != 0f
                    || noSeed.erosionOffset.x != 0f || noSeed.erosionOffset.y != 0f) return false;

                // Both maps move, and the same seed always produces the same offsets.
                if (math.abs(seeded.seedOffset.x - seeded.erosionOffset.x) < 1e-3f
                    && math.abs(seeded.seedOffset.y - seeded.erosionOffset.y) < 1e-3f) return false;
                if (seeded.seedOffset.x != seededAgain.seedOffset.x
                    || seeded.seedOffset.y != seededAgain.seedOffset.y
                    || seeded.erosionOffset.x != seededAgain.erosionOffset.x
                    || seeded.erosionOffset.y != seededAgain.erosionOffset.y) return false;

                double sum = 0;
                float maxDifference = 0f;
                float maxRidgeDifference = 0f;
                int samples = 0;
                for (int i = 0; i < 800; i++)
                {
                    float x = (i % 40 - 20) * noSeed.size * 0.04f;
                    float z = (i / 40 - 10) * noSeed.size * 0.04f;
                    float4 a = TerrainRendering.Heightmap(new float2(x, z), noSeed, out float ridgeA, out _);
                    float4 b = TerrainRendering.Heightmap(new float2(x, z), seeded, out float ridgeB, out _);
                    sum += math.abs(a.x - b.x);
                    maxDifference = math.max(maxDifference, math.abs(a.x - b.x));
                    maxRidgeDifference = math.max(maxRidgeDifference, math.abs(ridgeA - ridgeB));
                    samples++;
                }
                double mean = sum / samples;
                Console.WriteLine($"        mean |dh|={mean:F2} m, max |dh|={maxDifference:F2} m, " +
                    $"max |dridge|={maxRidgeDifference:F3}, offsets={seeded.seedOffset}/{seeded.erosionOffset}");
                return mean > noSeed.heightScale * 0.1f
                    && maxDifference > noSeed.heightScale * 0.5f
                    && maxRidgeDifference > 0.05f;
            });

            Check("Terrain scale stretches the terrain horizontally", () =>
            {
                const float scale = 2.5f;
                SDFTerrain baseTerrain = MakeTerrain(args);
                baseTerrain.seed = 0;
                baseTerrain.terrainScale = 1f;
                TerrainDTO small = TerrainSystem.CreateMetadata(baseTerrain, default);
                baseTerrain.terrainScale = scale;
                TerrainDTO large = TerrainSystem.CreateMetadata(baseTerrain, default);

                // Terrain Scale divides the noise frequency, so the same feature lands at scale
                // times the world position: the landscape keeps its height and its shape,
                // stretched over scale times the ground. World slopes get shallower by the same
                // factor (a wider mountain with the same rise).
                double sum = 0;
                double maxError = 0;
                float maxSlopeError = 0f;
                int samples = 0;
                for (int i = 0; i < 400; i++)
                {
                    float x = (i % 20 - 10) * small.size * 0.03f;
                    float z = (i / 20 - 10) * small.size * 0.03f;
                    float4 a = TerrainRendering.Heightmap(new float2(x * scale, z * scale), large, out _, out _);
                    float4 b = TerrainRendering.Heightmap(new float2(x, z), small, out _, out _);
                    double error = System.Math.Abs(a.x - b.x);
                    sum += error;
                    maxError = System.Math.Max(maxError, error);
                    maxSlopeError = math.max(maxSlopeError,
                        math.max(math.abs(a.y - b.y / scale), math.abs(a.z - b.z / scale)));
                    samples++;
                }
                double meanError = sum / samples;
                Console.WriteLine($"        height error mean/max={meanError:F4}/{maxError:F4} m, " +
                    $"slope error max={maxSlopeError:E2}, frequency {small.frequency:E3} -> {large.frequency:E3}");
                return meanError < small.heightScale * 1e-3 && maxError < small.heightScale * 5e-3
                    && maxSlopeError < 2e-2f;
            });

            Check("Terrain octaves, lacunarity and persistence shape the base noise", () =>
            {
                SDFTerrain baseTerrain = MakeTerrain(args);
                baseTerrain.seed = 0;
                baseTerrain.erosion = false;
                baseTerrain.terrainScale = 1f;
                baseTerrain.heightOctaves = 3;
                baseTerrain.heightLacunarity = 2f;
                baseTerrain.heightGain = 0.1f;
                TerrainDTO defaults = TerrainSystem.CreateMetadata(baseTerrain, default);

                // The defaults are the values the terrain generator used before they were
                // exposed, so an untouched terrain still generates exactly the same landscape.
                if (defaults.heightOctaves != 3 || defaults.heightLacunarity != 2f
                    || defaults.heightGain != 0.1f) return false;

                // Octaves only add detail in proportion to persistence, so the octave test uses
                // a persistent noise: at the default 0.1 gain each extra octave is 10x weaker
                // than the one before and is deliberately invisible.
                baseTerrain.heightGain = 0.5f;
                baseTerrain.heightOctaves = 2;
                TerrainDTO fewOctaves = TerrainSystem.CreateMetadata(baseTerrain, default);
                baseTerrain.heightOctaves = 7;
                TerrainDTO manyOctaves = TerrainSystem.CreateMetadata(baseTerrain, default);

                baseTerrain.heightOctaves = 3;
                baseTerrain.heightGain = 0.1f;
                baseTerrain.heightLacunarity = 3.4f;
                TerrainDTO lacunarity = TerrainSystem.CreateMetadata(baseTerrain, default);
                baseTerrain.heightLacunarity = 2f;
                baseTerrain.heightGain = 0.7f;
                TerrainDTO persistence = TerrainSystem.CreateMetadata(baseTerrain, default);

                double Difference(TerrainDTO a, TerrainDTO b)
                {
                    double sum = 0;
                    for (int i = 0; i < 300; i++)
                    {
                        float x = (i % 20 - 10) * defaults.size * 0.05f;
                        float z = (i / 20 - 7) * defaults.size * 0.05f;
                        float ha = TerrainRendering.Heightmap(new float2(x, z), a, out _, out _).x;
                        float hb = TerrainRendering.Heightmap(new float2(x, z), b, out _, out _).x;
                        sum += math.abs(ha - hb);
                    }
                    return sum / 300;
                }

                double octaveDifference = Difference(fewOctaves, manyOctaves);
                double lacunarityDifference = Difference(defaults, lacunarity);
                double persistenceDifference = Difference(defaults, persistence);
                Console.WriteLine($"        mean |dh| (octaves at gain 0.5): {octaveDifference:F2} m, " +
                    $"lacunarity: {lacunarityDifference:F2} m, persistence: {persistenceDifference:F2} m");
                return octaveDifference > defaults.heightScale * 0.02
                    && lacunarityDifference > defaults.heightScale * 0.01
                    && persistenceDifference > defaults.heightScale * 0.01;
            });

            Check("Terrain height curve remaps the normalized height and its slopes", () =>
            {
                SDFTerrain plain = MakeTerrain(args);
                plain.seed = 0;
                plain.erosion = false;
                plain.heightCurve = new Curve();
                TerrainDTO identity = TerrainSystem.CreateMetadata(plain, default);

                plain.heightCurve = TerrainCurves.Power(2f);
                TerrainDTO curved = TerrainSystem.CreateMetadata(plain, default);

                // An empty curve is disabled (the shaders skip the table entirely), a real one
                // is baked and enabled.
                if (identity.terrainCurveEnabled != 0 || curved.terrainCurveEnabled != 1) return false;

                float unitToWorld = identity.heightScale
                    / (identity.heightAmp * TerrainRendering.BASE_UNIT_AMPLITUDE);
                double maxHeightError = 0;
                double maxSlopeError = 0;
                int samples = 0;
                for (int i = 0; i < 300; i++)
                {
                    float x = (i % 20 - 10) * identity.size * 0.05f;
                    float z = (i / 20 - 7) * identity.size * 0.05f;
                    float4 a = TerrainRendering.Heightmap(new float2(x, z), identity, out _, out _);
                    float4 b = TerrainRendering.Heightmap(new float2(x, z), curved, out _, out _);

                    // Recover the normalized height the curve receives from the un-curved
                    // sample, then compare the remapped height and the slope the curve's own
                    // derivative must produce.
                    float t = math.saturate((a.x - identity.heightOffset
                        - TerrainRendering.ErosionCenterOffset(identity)) / unitToWorld + 0.5f);
                    float2 lut = TerrainRendering.CurveLut(curved.terrainCurve0, curved.terrainCurve1,
                        curved.terrainCurve2, curved.terrainCurve3, t);
                    float expectedHeight = (lut.x - 0.5f) * unitToWorld + curved.heightOffset
                        + TerrainRendering.ErosionCenterOffset(curved);
                    maxHeightError = System.Math.Max(maxHeightError,
                        System.Math.Abs(b.x - expectedHeight));
                    maxSlopeError = System.Math.Max(maxSlopeError,
                        System.Math.Abs(b.y - a.y * lut.y));
                    samples++;
                }

                Console.WriteLine($"        {samples} samples: max height error={maxHeightError:E2} m, " +
                    $"max slope error={maxSlopeError:E2}");
                bool pass = maxHeightError < identity.heightScale * 1e-4
                    && maxSlopeError < 1e-3
                    && math.abs(identity.heightScale - curved.heightScale) < 1e-5f;

                // A bounded terrain's solid block now follows the curve: without one it keeps
                // the historical -3 * height floor, with one it reaches the curve's minimum so
                // the surface cannot fall through the bottom of the block.
                float expectedFloor = (0f - 0.5f) * unitToWorld + curved.heightOffset
                    + TerrainRendering.ErosionCenterOffset(curved) - curved.heightScale * 0.25f;
                bool floorOk = math.abs(identity.heightFloor + identity.heightScale * 3f) < 1e-3f
                    && math.abs(curved.heightFloor - expectedFloor) < 1e-2f
                    && curved.heightFloor < -curved.heightScale * 3f;
                Console.WriteLine($"        block floor: identity={identity.heightFloor:F1} m, " +
                    $"curved={curved.heightFloor:F1} m (expected {expectedFloor:F1})");
                return pass && floorOk;
            });

            Check("Height curve metadata matches on the GPU", () =>
            {
                SDFTerrain probeTerrain = MakeTerrain(args);
                probeTerrain.heightCurve = TerrainCurves.Power(1.7f);
                SDFTerrainMaterial probeMaterial = new SDFTerrainMaterial
                {
                    grassHeightCurve = TerrainCurves.Power(0.6f),
                    grassHeightVariation = 1.5f,
                };
                TerrainDTO probeMeta = TerrainSystem.CreateMetadata(probeTerrain, default, probeMaterial);
                (bool pass, string detail) = ProbeTerrainMaterial(probeMeta);
                Console.WriteLine($"        {detail}");
                return pass
                    && probeMeta.terrainCurveEnabled == 1
                    && probeMeta.grassCurveEnabled == 1
                    && math.abs(probeMeta.grassParams3.x - 1.5f) < 1e-5f;
            });

            Check("Editing the terrain height curve rebakes the heightmap", () =>
            {
                // Reproduces the editor flow: a terrain is baked once, the inspector replaces
                // the curve on the live component, and the next frame has to notice and rebake.
                World world = new("terrain-curve-edit");
                WorldManager.SetWorld(world);
                WorldManager.SwitchWorld(world.Name);

                uint entity = world.CreateTransformEntity("Terrain");
                world.GetComponent<Transform>(entity)!.position = new float3(0f, 0f, 0f);
                SDFTerrain editable = new SDFTerrain
                {
                    size = 300f,
                    height = 90f,
                    frequency = 0.002f,
                    heightmapSize = 128,
                    erosion = false,
                };
                world.AddComponent(entity, editable);
                world.AddComponent(entity, new SDFTerrainMaterial());

                TerrainSystem system = new();
                try
                {
                    float Height(float x, float z)
                    {
                        if (!TerrainSystem.TryGetTerrainMetadata(entity, out TerrainDTO m)) return float.NaN;
                        float4 sample = TerrainSampling.Sample(m, TerrainSystem.AllTerrainData!,
                            TerrainSystem.AllTerrainChunkInfo!, new float2(x, z), out _, out _);
                        return sample.x;
                    }

                    system.Render();
                    float beforeA = Height(10f, 10f);
                    float beforeB = Height(-40f, 25f);

                    // A linear curve is the identity and must not change anything.
                    editable.heightCurve = Curve.Linear(0f, 0f, 1f, 1f);
                    system.Render();
                    float linearA = Height(10f, 10f);

                    // A real curve edit has to reach the baked texels on the next frame.
                    editable.heightCurve = TerrainCurves.Power(2f);
                    system.Render();
                    float curvedA = Height(10f, 10f);
                    float curvedB = Height(-40f, 25f);

                    // And going back to linear has to restore the original heights.
                    editable.heightCurve = Curve.Linear(0f, 0f, 1f, 1f);
                    system.Render();
                    float restoredA = Height(10f, 10f);

                    Console.WriteLine($"        h(10,10): baked={beforeA:F2}, linear={linearA:F2}, " +
                        $"curved={curvedA:F2}, restored={restoredA:F2}; h(-40,25) {beforeB:F2} -> {curvedB:F2}");
                    bool pass = math.abs(linearA - beforeA) < 1e-3f
                        && math.abs(curvedA - beforeA) > 1f
                        && math.abs(curvedB - beforeB) > 1f
                        && curvedA != curvedB
                        && math.abs(restoredA - beforeA) < 1e-3f;
                    return pass;
                }
                finally
                {
                    world.DestroyEntity(entity);
                    system.Render();
                    WorldManager.ClearAllWorlds();
                }
            });

            Check("Tall curves survive the world serialization round-trip", () =>
            {
                SDFTerrain authored = new SDFTerrain
                {
                    heightCurve = TerrainCurves.Power(2.3f),
                    seed = 11,
                    terrainScale = 4f,
                };
                SDFTerrainMaterial authoredMaterial = new SDFTerrainMaterial
                {
                    grassHeightCurve = TerrainCurves.Power(0.45f),
                };

                System.Collections.Generic.Dictionary<string, string> terrainProperties =
                    DivisionEngine.Serialization.Serialize.Component(authored);
                System.Collections.Generic.Dictionary<string, string> materialProperties =
                    DivisionEngine.Serialization.Serialize.Component(authoredMaterial);

                SDFTerrain loaded = new SDFTerrain();
                DivisionEngine.Serialization.Deserialize.SetComponentProperties(loaded, terrainProperties);
                SDFTerrainMaterial loadedMaterial = new SDFTerrainMaterial();
                DivisionEngine.Serialization.Deserialize.SetComponentProperties(loadedMaterial, materialProperties);

                bool curvesKept = TerrainCurves.Signature(loaded.heightCurve)
                        == TerrainCurves.Signature(authored.heightCurve)
                    && TerrainCurves.Signature(loadedMaterial.grassHeightCurve)
                        == TerrainCurves.Signature(authoredMaterial.grassHeightCurve);
                bool fieldsKept = loaded.seed == 11
                    && math.abs(loaded.terrainScale - 4f) < 1e-5f;

                // A fresh component must default to the linear ramps, not empty curves.
                SDFTerrain fresh = new SDFTerrain();
                bool defaultLinear = fresh.heightCurve.Length == 2
                    && TerrainCurves.IsIdentity(fresh.heightCurve)
                    && new SDFTerrainMaterial().grassHeightCurve.Length == 2
                    && TerrainCurves.IsIdentity(new SDFTerrainMaterial().grassHeightCurve);

                Console.WriteLine($"        curves kept={curvesKept}, fields kept={fieldsKept}, " +
                    $"linear defaults={defaultLinear}, terrainCurve=\"{loaded.heightCurve}\"");
                return curvesKept && fieldsKept && defaultLinear;
            });

            Check("Raymarch hit refinement hones in on the surface", () =>
            {
                // The renderer accepts a hit when the field drops under its adaptive epsilon
                // (one pixel at that depth). This reimplements that march plus the hone-in the
                // shader now does, on an analytic sphere, so the accuracy claim is measured:
                // the unrefined hit can sit well outside the surface, the refined one may not.
                const float radius = 20f;
                float3 center = new(-14f, 8f, 120f);
                float3 origin = new(0f, 0f, 0f);
                float3 dir = math.normalize(center - origin);
                const int width = 1280, height = 720;
                const float camScreenDist = 1.2f;

                // The field is deliberately conservative (0.6x the true distance), like a
                // height field's slope-reduced distance: the march then undershoots and stops
                // while still outside the surface.
                float Sdf(float3 p) => 0.6f * (math.length(p - center) - radius);
                float TrueDistance(float3 p) => math.length(p - center) - radius;
                float Adaptive(float depth) => depth < 10f
                    ? 1e-4f
                    : ShaderMath.AdaptiveEpsilon(depth, width, height, camScreenDist, 1e-4f);

                float depth = 0.001f;
                float lastSafe = depth;
                float unrefined = -1f, refined = -1f;
                for (int i = 0; i < 256; i++)
                {
                    float d = Sdf(origin + dir * depth);
                    if (d < 0f)
                    {
                        // Bisection refine, then the outside end is the hit.
                        float lo = lastSafe, hi = depth;
                        for (int r = 0; r < 8 && hi - lo > 2e-3f; r++)
                        {
                            float mid = (lo + hi) * 0.5f;
                            if (Sdf(origin + dir * mid) > 0f) lo = mid; else hi = mid;
                        }
                        refined = lo;
                        break;
                    }
                    float eps = Adaptive(depth);
                    if (d < eps)
                    {
                        unrefined = depth;
                        // Same refinement as the shader: keep stepping by the field's own
                        // distance until the surface is within the refine tolerance.
                        float t = depth, dist = d;
                        float tolerance = 2e-3f;
                        for (int r = 0; r < 6 && dist > tolerance; r++)
                        {
                            t += dist;
                            dist = Sdf(origin + dir * t);
                            if (dist <= 0f)
                            {
                                // Overshot: bisect back to the last outside sample.
                                float lo = t - dist, hi = t;
                                for (int b = 0; b < 8 && hi - lo > tolerance; b++)
                                {
                                    float mid = (lo + hi) * 0.5f;
                                    if (Sdf(origin + dir * mid) > 0f) lo = mid; else hi = mid;
                                }
                                t = lo;
                                break;
                            }
                        }
                        refined = t;
                        break;
                    }
                    lastSafe = depth;
                    depth += d;
                }

                float unrefinedError = unrefined < 0f ? 0f : TrueDistance(origin + dir * unrefined);
                float refinedError = refined < 0f ? 0f : TrueDistance(origin + dir * refined);
                Console.WriteLine($"        {math.length(center) - radius:F1} m hit: adaptive epsilon=" +
                    $"{Adaptive(math.length(center) - radius):F4} m, unrefined offset={unrefinedError:F4} m, " +
                    $"refined offset={refinedError:E2} m");
                return refined > 0f
                    && unrefined > 0f
                    && refinedError >= 0f
                    && refinedError <= 0.005f
                    && refinedError < unrefinedError * 0.05f;
            });

            Check("Catmull-Rom interpolates its control points", () =>
            {
                float a = 3.25f, b = -1.5f, c = 7.75f, d = 0.125f;
                return math.abs(TerrainRendering.CatmullRom(a, b, c, d, 0f) - b) < 1e-5f
                    && math.abs(TerrainRendering.CatmullRom(a, b, c, d, 1f) - c) < 1e-5f;
            });

            Check("Catmull-Rom is C1 across texel boundaries", () =>
            {
                // Derivative at t=1 of one span must match t=0 of the next.
                float a = 1f, b = 3f, c = 2f, d = 5f, e = 0.5f;
                float left = TerrainRendering.CatmullRom(b, c, d, e, 0f) - TerrainRendering.CatmullRom(a, b, c, d, 1f);
                return math.abs(left) < 1e-5f;
            });

            Check("Catmull-Rom reconstruction beats bilinear on curved data", () =>
            {
                int n = 9;
                float[] data = new float[n * n];
                for (int y = 0; y < n; y++)
                    for (int x = 0; x < n; x++)
                        data[y * n + x] = math.sin(x * 0.9f) * math.cos(y * 0.8f);

                float bilinearError = 0f, cubicError = 0f;
                for (int sample = 0; sample < 200; sample++)
                {
                    // Stay at least one texel away from every edge so both
                    // interpolation kernels have their full 4x4 neighbourhood.
                    float tx = 1.5f + (sample * 0.37f) % (n - 5f);
                    float ty = 1.5f + (sample * 0.61f) % (n - 5f);
                    float truth = math.sin(tx * 0.9f) * math.cos(ty * 0.8f);

                    int x0 = (int)math.floor(tx), y0 = (int)math.floor(ty);
                    float fx = tx - x0, fy = ty - y0;
                    float bilinear = math.lerp(
                        math.lerp(data[y0 * n + x0], data[y0 * n + x0 + 1], fx),
                        math.lerp(data[(y0 + 1) * n + x0], data[(y0 + 1) * n + x0 + 1], fx), fy);

                    float r0 = TerrainRendering.CatmullRom(data[(y0 - 1) * n + x0 - 1], data[(y0 - 1) * n + x0], data[(y0 - 1) * n + x0 + 1], data[(y0 - 1) * n + x0 + 2], fx);
                    float r1 = TerrainRendering.CatmullRom(data[y0 * n + x0 - 1], data[y0 * n + x0], data[y0 * n + x0 + 1], data[y0 * n + x0 + 2], fx);
                    float r2 = TerrainRendering.CatmullRom(data[(y0 + 1) * n + x0 - 1], data[(y0 + 1) * n + x0], data[(y0 + 1) * n + x0 + 1], data[(y0 + 1) * n + x0 + 2], fx);
                    float r3 = TerrainRendering.CatmullRom(data[(y0 + 2) * n + x0 - 1], data[(y0 + 2) * n + x0], data[(y0 + 2) * n + x0 + 1], data[(y0 + 2) * n + x0 + 2], fx);
                    float cubic = TerrainRendering.CatmullRom(r0, r1, r2, r3, fy);

                    bilinearError += math.abs(bilinear - truth);
                    cubicError += math.abs(cubic - truth);
                }
                Console.WriteLine($"        mean error: bilinear={bilinearError / 200f:F5} cubic={cubicError / 200f:F5}");
                return cubicError < bilinearError * 0.75f;
            });

            Check("Hermite reconstruction is C1, accurate and cheaper than Catmull-Rom", () =>
            {
                // Analytic test surface and its slopes.
                float F(float x, float z) => math.sin(x * 0.9f) * math.cos(z * 0.8f);
                float Fx(float x, float z) => 0.9f * math.cos(x * 0.9f) * math.cos(z * 0.8f);
                float Fz(float x, float z) => -0.8f * math.sin(x * 0.9f) * math.sin(z * 0.8f);

                float4 P(float x, float z) => new float4(F(x, z), Fx(x, z), Fz(x, z), 0.5f);

                float heightError = 0f;
                float bilinearError = 0f;
                for (int sample = 0; sample < 100; sample++)
                {
                    float tx = 0.05f + sample * 0.0091f;
                    float tz = 0.05f + sample * 0.0073f;
                    float4 h = TerrainRendering.Hermite4(P(2f, 3f), P(3f, 3f), P(2f, 4f), P(3f, 4f), tx, tz, 1f, 1f);
                    float truth = F(2f + tx, 3f + tz);
                    heightError += math.abs(h.x - truth);

                    float b = math.lerp(
                        math.lerp(F(2f, 3f), F(3f, 3f), tx),
                        math.lerp(F(2f, 4f), F(3f, 4f), tx), tz);
                    bilinearError += math.abs(b - truth);
                }
                heightError /= 100f;
                bilinearError /= 100f;
                Console.WriteLine($"        mean error: bilinear={bilinearError:F5} hermite={heightError:F5}");
                if (heightError > bilinearError * 0.25f) return false;

                // Height and the cross-cell derivative are continuous across the
                // shared edge of two cells along Z.
                float4 a = TerrainRendering.Hermite4(P(2f, 2f), P(3f, 2f), P(2f, 3f), P(3f, 3f), 0.37f, 1f, 1f, 1f);
                float4 b2 = TerrainRendering.Hermite4(P(2f, 3f), P(3f, 3f), P(2f, 4f), P(3f, 4f), 0.37f, 0f, 1f, 1f);
                float4 c = TerrainRendering.Hermite4(P(2f, 2f), P(3f, 2f), P(2f, 3f), P(3f, 3f), 1f, 0.42f, 1f, 1f);
                float4 d = TerrainRendering.Hermite4(P(3f, 2f), P(4f, 2f), P(3f, 3f), P(4f, 3f), 0f, 0.42f, 1f, 1f);
                Console.WriteLine($"        z-edge: dh={math.abs(a.x - b2.x):E2} dslope={math.abs(a.z - b2.z):E2}");
                Console.WriteLine($"        x-edge: dh={math.abs(c.x - d.x):E2} dslope={math.abs(c.y - d.y):E2}");
                return math.abs(a.x - b2.x) < 1e-4f
                    && math.abs(a.z - b2.z) < 1e-4f
                    && math.abs(c.x - d.x) < 1e-4f
                    && math.abs(c.y - d.y) < 1e-4f;
            });

            Check("Bilinear terrain uses the bilinear surface gradient, not stored slopes", () =>
            {
                // The stored slopes describe the source surface. Bilinear mode must
                // derive its shading normal from the bilinear patch itself, otherwise
                // faceted geometry is lit as if it were still smooth.
                float4 p00 = new float4(1.0f, 3.0f, -2.0f, 0.2f);
                float4 p10 = new float4(4.0f, 7.0f, 5.0f, 0.4f);
                float4 p01 = new float4(2.0f, -4.0f, 1.0f, 0.6f);
                float4 p11 = new float4(6.0f, 2.0f, -3.0f, 0.8f);
                float dx = 2.5f, dz = 4.0f, tx = 0.37f, tz = 0.62f;

                float4 s = TerrainRendering.BilinearTerrain4(p00, p10, p01, p11, tx, tz, dx, dz);
                float expectedHeight = math.lerp(
                    math.lerp(p00.x, p10.x, tx), math.lerp(p01.x, p11.x, tx), tz);
                float expectedDx = ((p10.x - p00.x) * (1f - tz) + (p11.x - p01.x) * tz) / dx;
                float expectedDz = ((p01.x - p00.x) * (1f - tx) + (p11.x - p10.x) * tx) / dz;

                // At the cell corner the bilinear gradient is the row/column
                // finite difference, never the stored analytic slope.
                float4 corner = TerrainRendering.BilinearTerrain4(p00, p10, p01, p11, 0f, 0f, dx, dz);
                Console.WriteLine($"        h={s.x:F4} dx={s.y:F4} dz={s.z:F4} " +
                    $"corner dx={corner.y:F4} dz={corner.z:F4}");

                return math.abs(s.x - expectedHeight) < 1e-5f
                    && math.abs(s.y - expectedDx) < 1e-5f
                    && math.abs(s.z - expectedDz) < 1e-5f
                    && math.abs(corner.y - (p10.x - p00.x) / dx) < 1e-5f
                    && math.abs(corner.z - (p01.x - p00.x) / dz) < 1e-5f;
            });

            Check("Hermite patch reproduces corner slopes and exact derivatives", () =>
            {
                float4 P(float h, float fx, float fz) => new float4(h, fx, fz, 0.5f);
                float4 p00 = P(1.0f, 0.5f, -0.25f);
                float4 p10 = P(4.0f, -0.75f, 1.5f);
                float4 p01 = P(2.0f, 1.25f, 0.75f);
                float4 p11 = P(6.0f, 0.25f, -1.0f);
                float dx = 0.75f, dz = 1.25f;

                // Every corner is interpolated and its tangent equals the stored slope.
                float4 c00 = TerrainRendering.Hermite4(p00, p10, p01, p11, 0f, 0f, dx, dz);
                float4 c10 = TerrainRendering.Hermite4(p00, p10, p01, p11, 1f, 0f, dx, dz);
                float4 c01 = TerrainRendering.Hermite4(p00, p10, p01, p11, 0f, 1f, dx, dz);
                float4 c11 = TerrainRendering.Hermite4(p00, p10, p01, p11, 1f, 1f, dx, dz);
                bool corners = math.abs(c00.x - p00.x) < 1e-5f && math.abs(c00.y - p00.y) < 1e-4f && math.abs(c00.z - p00.z) < 1e-4f
                    && math.abs(c10.x - p10.x) < 1e-5f && math.abs(c10.y - p10.y) < 1e-4f && math.abs(c10.z - p10.z) < 1e-4f
                    && math.abs(c01.x - p01.x) < 1e-5f && math.abs(c01.y - p01.y) < 1e-4f && math.abs(c01.z - p01.z) < 1e-4f
                    && math.abs(c11.x - p11.x) < 1e-5f && math.abs(c11.y - p11.y) < 1e-4f && math.abs(c11.z - p11.z) < 1e-4f;

                // The returned slopes must be the analytic derivatives of the same
                // patch, since shading normals are built from them.
                float maxDx = 0f, maxDz = 0f;
                const float eps = 1e-3f;
                for (int sample = 0; sample < 64; sample++)
                {
                    float tx = 0.15f + (sample % 8) * 0.1f;
                    float tz = 0.15f + (sample / 8) * 0.1f;
                    float4 h = TerrainRendering.Hermite4(p00, p10, p01, p11, tx, tz, dx, dz);
                    float hxp = TerrainRendering.Hermite4(p00, p10, p01, p11, tx + eps, tz, dx, dz).x;
                    float hxm = TerrainRendering.Hermite4(p00, p10, p01, p11, tx - eps, tz, dx, dz).x;
                    float hzp = TerrainRendering.Hermite4(p00, p10, p01, p11, tx, tz + eps, dx, dz).x;
                    float hzm = TerrainRendering.Hermite4(p00, p10, p01, p11, tx, tz - eps, dx, dz).x;
                    maxDx = math.max(maxDx, math.abs(h.y - (hxp - hxm) / (2f * eps * dx)));
                    maxDz = math.max(maxDz, math.abs(h.z - (hzp - hzm) / (2f * eps * dz)));
                }
                Console.WriteLine($"        derivative error: max dx={maxDx:E2} dz={maxDz:E2}");
                return corners && maxDx < 2e-3f && maxDz < 2e-3f;
            });

            Check("Adjacent chunks agree along their shared seam", () =>
            {
                int resolution = 96;
                int stride = resolution + 2;
                float levelSize = 64f;
                float2 originA = new float2(0f, 0f);
                float2 originB = new float2(levelSize, 0f);
                float4[] a = TerrainChunkBaker.BakeChunk(meta, originA, levelSize, resolution, stride);
                float4[] b = TerrainChunkBaker.BakeChunk(meta, originB, levelSize, resolution, stride);

                float maxError = 0f;
                for (int row = 0; row <= resolution; row++)
                {
                    float wz = row / (float)resolution * levelSize;
                    float ha = SampleChunk(a, stride, resolution, new float2(levelSize, wz), originA, levelSize, true);
                    float hb = SampleChunk(b, stride, resolution, new float2(levelSize, wz), originB, levelSize, true);
                    maxError = math.max(maxError, math.abs(ha - hb));
                }
                Console.WriteLine($"        max seam error: {maxError:F6}");
                return maxError < 1e-3f;
            });

            Check("Quadtree slots are unique and stable", () =>
            {
                List<TerrainChunkKey> desired = [];
                int gridSize = 5;
                for (int cameraStep = 0; cameraStep < 20; cameraStep++)
                {
                    float2 camera = new float2(cameraStep * 17.3f - 120f, cameraStep * -9.1f);
                    TerrainClipmap.CollectDesiredChunks(camera, new float2(0f, 0f), 16f, 6, gridSize, desired);

                    HashSet<int> slots = [];
                    HashSet<TerrainChunkKey> keys = [];
                    foreach (TerrainChunkKey key in desired)
                    {
                        int slot = TerrainClipmap.SlotIndex(key.Level, key.ChunkX, key.ChunkZ, gridSize);
                        if (!slots.Add(slot)) return false;
                        if (!keys.Add(key)) return false;
                    }
                    if (desired.Count != 6 * gridSize * gridSize) return false;

                    // The camera's own position must be covered at every level.
                    for (int level = 0; level < 6; level++)
                    {
                        float levelSize = TerrainClipmap.LevelSize(16f, level);
                        int cx = TerrainClipmap.ChunkCoord(camera.x, 0f, levelSize);
                        int cz = TerrainClipmap.ChunkCoord(camera.y, 0f, levelSize);
                        bool found = false;
                        foreach (TerrainChunkKey key in desired)
                            if (key.Level == level && key.ChunkX == cx && key.ChunkZ == cz) found = true;
                        if (!found) return false;
                    }
                }
                return true;
            });

            Check("GPU-buffer sampling matches the analytic height field (fixed terrain)", () =>
            {
                // Smooth base noise so the comparison measures the reconstruction,
                // not the aliasing of erosion octaves that are near the texel Nyquist
                // (the separate infinite test covers the eroded case).
                SDFTerrain fixedTerrain = MakeTerrain(args);
                fixedTerrain.infinite = false;
                fixedTerrain.erosion = false;
                fixedTerrain.size = 200f;
                fixedTerrain.heightmapSize = 256;
                fixedTerrain.frequency = 0.004f;
                TerrainDTO fixedMeta = TerrainSystem.CreateMetadata(fixedTerrain, default);
                fixedMeta.bufferOffset = 0;
                fixedMeta.chunkInfoOffset = 0;

                int stride = fixedMeta.chunkStride;
                float2 origin = new float2(-fixedTerrain.size, -fixedTerrain.size);
                float4[] data = TerrainChunkBaker.BakeChunk(fixedMeta, origin, fixedMeta.chunkSize,
                    fixedMeta.resolution.x, stride);
                int4[] info = new int4[1];
                info[0] = new int4(0, 0, 1, 0);

                float maxHeightError = 0f;
                float maxSlopeError = 0f;
                double sumHeightError = 0;
                double sumSlopeError = 0;
                int missing = 0;
                for (int i = 0; i < 600; i++)
                {
                    float x = (i * 37 % 200 - 100) / 100f * fixedTerrain.size * 0.95f;
                    float z = (i * 53 % 200 - 100) / 100f * fixedTerrain.size * 0.95f;
                    float4 sampled = TerrainSampling.Sample(fixedMeta, data, info, new float2(x, z),
                        out int found, out _);
                    if (found == 0) { missing++; continue; }

                    float ridge, erosion;
                    float4 truth = TerrainRendering.Heightmap(new float2(x, z), fixedMeta, out ridge, out erosion);
                    float heightError = math.abs(sampled.x - truth.x);
                    float slopeError = math.max(math.abs(sampled.y - truth.y), math.abs(sampled.z - truth.z));
                    maxHeightError = math.max(maxHeightError, heightError);
                    maxSlopeError = math.max(maxSlopeError, slopeError);
                    sumHeightError += heightError;
                    sumSlopeError += slopeError;
                }
                int count = 600 - missing;
                double meanHeightError = sumHeightError / math.max(count, 1);
                double meanSlopeError = sumSlopeError / math.max(count, 1);

                Console.WriteLine($"        height error mean/max: {meanHeightError:F3}/{maxHeightError:F2} m, " +
                    $"slope error mean/max: {meanSlopeError:F3}/{maxSlopeError:F3}, missing: {missing}");
                return missing == 0
                    && meanHeightError < fixedTerrain.height * 0.002
                    && maxHeightError < fixedTerrain.height * 0.02
                    && meanSlopeError < 0.1;
            });

            Check("Infinite quadtree sampling finds the right LOD and falls back", () =>
            {
                SDFTerrain infiniteTerrain = MakeTerrain(args);
                infiniteTerrain.infinite = true;
                infiniteTerrain.levels = 4;
                infiniteTerrain.chunksPerLevel = 3;
                infiniteTerrain.chunkResolution = 32;
                infiniteTerrain.chunkSize = 8f;
                infiniteTerrain.height = 30f;
                infiniteTerrain.frequency = 0.01f;
                infiniteTerrain.erosion = false;

                TerrainDTO meta2 = TerrainSystem.CreateMetadata(infiniteTerrain, default);
                meta2.bufferOffset = 0;
                meta2.chunkInfoOffset = 0;
                meta2.lodCenter = new float2(12.3f, -7.4f);

                int slots = meta2.levels * meta2.gridSize * meta2.gridSize;
                int stride2 = meta2.chunkStride;
                float4[] data = new float4[slots * stride2 * stride2];
                int4[] info = new int4[slots];
                for (int i = 0; i < slots; i++) info[i] = new int4(int.MinValue, int.MinValue, 0, 0);

                List<TerrainChunkKey> desired = [];
                TerrainClipmap.CollectDesiredChunks(meta2.lodCenter, new float2(0f, 0f),
                    meta2.chunkSize, meta2.levels, meta2.gridSize, desired);

                foreach (TerrainChunkKey key in desired)
                {
                    float levelSize = TerrainClipmap.LevelSize(meta2.chunkSize, key.Level);
                    float2 chunkOrigin = new float2(key.ChunkX * levelSize, key.ChunkZ * levelSize);
                    float4[] chunk = TerrainChunkBaker.BakeChunk(meta2, chunkOrigin, levelSize,
                        meta2.resolution.x, stride2);
                    int slot = TerrainClipmap.SlotIndex(key.Level, key.ChunkX, key.ChunkZ, meta2.gridSize);
                    Array.Copy(chunk, 0, data, slot * stride2 * stride2, chunk.Length);
                    info[slot] = new int4(key.ChunkX, key.ChunkZ, 1, 0);
                }

                float4 atCamera = TerrainSampling.Sample(meta2, data, info, meta2.lodCenter,
                    out int foundCamera, out int levelCamera);
                float ridge2, erosion2;
                float4 truth2 = TerrainRendering.Heightmap(
                    meta2.lodCenter + new float2(meta2.position.x, meta2.position.z), meta2,
                    out ridge2, out erosion2);

                float4 farSample = TerrainSampling.Sample(meta2, data, info,
                    new float2(4000f, 4000f), out int foundFar, out int levelFar);

                // Remove the finest chunk under the camera: sampling must fall back
                // to a coarser level instead of disappearing.
                int cameraChunkX = (int)math.floor(meta2.lodCenter.x / meta2.chunkSize);
                int cameraChunkZ = (int)math.floor(meta2.lodCenter.y / meta2.chunkSize);
                int cameraSlot = TerrainClipmap.SlotIndex(0, cameraChunkX, cameraChunkZ, meta2.gridSize);
                info[cameraSlot] = new int4(int.MinValue, int.MinValue, 0, 0);
                float4 fallback = TerrainSampling.Sample(meta2, data, info, meta2.lodCenter,
                    out int foundFallback, out int levelFallback);

                Console.WriteLine($"        camera: level={levelCamera} h={atCamera.x:F2} (truth {truth2.x:F2}), " +
                    $"far: found={foundFar} level={levelFar}, fallback: found={foundFallback} level={levelFallback}");

                return foundCamera == 1
                    && levelCamera == 0
                    && math.abs(atCamera.x - truth2.x) < infiniteTerrain.height * 0.1f
                    && foundFar == 1
                    && foundFallback == 1
                    && levelFallback > 0;
            });

            Check("Infinite quadtree follows the editor camera while editing, the main camera in play mode", () =>
            {
                // Reproduces the editor setup: the gameplay camera (with Player controls)
                // and a free-flying editor camera are both in the world.
                World world = new("terrain-camera-test");
                WorldManager.SetWorld(world);
                WorldManager.SwitchWorld(world.Name);

                uint terrainEntity = world.CreateTransformEntity("Terrain");
                world.GetComponent<Transform>(terrainEntity)!.position = new float3(0f, 0f, 0f);
                world.AddComponent(terrainEntity, new SDFTerrain
                {
                    infinite = true,
                    levels = 3,
                    chunksPerLevel = 3,
                    chunkResolution = 16,
                    chunkSize = 32f,
                    bakeThreads = 1,
                    chunksPerFrame = 8,
                    erosion = false,
                    height = 30f,
                    frequency = 0.01f,
                });

                uint mainCamera = world.CreateTransformEntity("Camera");
                world.GetComponent<Transform>(mainCamera)!.position = new float3(100f, 5f, 200f);
                world.AddComponent(mainCamera, new Camera { isActive = false });
                world.AddComponent(mainCamera, new Player());

                if (!world.AddEntityWithId(EditorCamera.EditorCameraId, "EditorCamera")) return false;
                world.AddComponent(EditorCamera.EditorCameraId, new Transform
                {
                    position = new float3(-3000f, 8f, 5000f),
                });
                world.AddComponent(EditorCamera.EditorCameraId, new Camera { isActive = true });
                world.AddComponent(EditorCamera.EditorCameraId, new EditorCamera());

                TerrainSystem system = new();
                bool enteredPlayMode = false;
                try
                {
                    // Editing: the render view is the editor camera, so the quadtree
                    // and the GPU LOD/fade anchor must follow it.
                    system.Render();
                    bool editFollowsEditor = TerrainSystem.TryGetTerrainMetadata(terrainEntity, out TerrainDTO editA)
                        && math.abs(editA.lodCenter.x + 3000f) < 1e-3f
                        && math.abs(editA.lodCenter.y - 5000f) < 1e-3f;
                    bool gpuEditFollowsEditor = TerrainSystem.AllTerrainMetadata is { Length: 1 } gpuEditA
                        && math.abs(gpuEditA[0].lodCenter.x + 3000f) < 1e-3f
                        && math.abs(gpuEditA[0].lodCenter.y - 5000f) < 1e-3f;

                    world.GetComponent<Transform>(EditorCamera.EditorCameraId)!.position =
                        new float3(-6000f, 12f, 7000f);
                    system.Render();
                    bool editFollowsMovedEditor = TerrainSystem.TryGetTerrainMetadata(terrainEntity, out TerrainDTO editB)
                        && math.abs(editB.lodCenter.x + 6000f) < 1e-3f
                        && math.abs(editB.lodCenter.y - 7000f) < 1e-3f;

                    // Play mode: the rendering camera is the gameplay camera. The editor
                    // camera is still in the world, but must be ignored.
                    EngineCore.EnterPlayMode();
                    enteredPlayMode = true;
                    system.Render();
                    bool playFollowsMain = TerrainSystem.TryGetTerrainMetadata(terrainEntity, out TerrainDTO playA)
                        && math.abs(playA.lodCenter.x - 100f) < 1e-3f
                        && math.abs(playA.lodCenter.y - 200f) < 1e-3f;
                    bool gpuPlayFollowsMain = TerrainSystem.AllTerrainMetadata is { Length: 1 } gpuPlayA
                        && math.abs(gpuPlayA[0].lodCenter.x - 100f) < 1e-3f
                        && math.abs(gpuPlayA[0].lodCenter.y - 200f) < 1e-3f;

                    world.GetComponent<Transform>(mainCamera)!.position = new float3(500f, 5f, -400f);
                    system.Render();
                    bool playFollowsMovedMain = TerrainSystem.TryGetTerrainMetadata(terrainEntity, out TerrainDTO playB)
                        && math.abs(playB.lodCenter.x - 500f) < 1e-3f
                        && math.abs(playB.lodCenter.y + 400f) < 1e-3f;
                    bool gpuPlayFollowsMovedMain = TerrainSystem.AllTerrainMetadata is { Length: 1 } gpuPlayB
                        && math.abs(gpuPlayB[0].lodCenter.x - 500f) < 1e-3f
                        && math.abs(gpuPlayB[0].lodCenter.y + 400f) < 1e-3f;

                    world.GetComponent<Transform>(EditorCamera.EditorCameraId)!.position =
                        new float3(8000f, 12f, -8000f);
                    system.Render();
                    bool playIgnoresEditor = TerrainSystem.TryGetTerrainMetadata(terrainEntity, out TerrainDTO playC)
                        && math.abs(playC.lodCenter.x - 500f) < 1e-3f
                        && math.abs(playC.lodCenter.y + 400f) < 1e-3f;

                    Console.WriteLine($"        lodCenter edit={editB.lodCenter} play={playB.lodCenter}");

                    return editFollowsEditor && gpuEditFollowsEditor && editFollowsMovedEditor
                        && playFollowsMain && gpuPlayFollowsMain && playFollowsMovedMain
                        && gpuPlayFollowsMovedMain && playIgnoresEditor;
                }
                finally
                {
                    // Leave the engine exactly as a unit test found it (no play mode,
                    // no background terrain state, no current world).
                    if (enteredPlayMode) EngineCore.ExitPlayMode();
                    world.DestroyEntity(terrainEntity);
                    system.Render();
                    WorldManager.ClearAllWorlds();
                }
            });

            Check("LOD level grows with distance and clamps", () =>
            {
                return TerrainRendering.LodLevel(1f, 60f, 8) == 0
                    && TerrainRendering.LodLevel(70f, 60f, 8) == 0
                    && TerrainRendering.LodLevel(121f, 60f, 8) == 1
                    && TerrainRendering.LodLevel(100000f, 60f, 8) == 7;
            });

            Check("Terrain layer weights place ground, cliffs and snow", () =>
            {
                float4 cliffMask = new float4(0.3f, 0.6f, 0f, 0f);
                float4 snowMask = new float4(0.7f, 0.9f, 0.45f, 0.2f);

                float3 flatGround = TerrainRendering.TerrainLayerWeights(1f, 0.3f, cliffMask, snowMask);
                float3 cliff = TerrainRendering.TerrainLayerWeights(0.1f, 0.3f, cliffMask, snowMask);
                float3 peak = TerrainRendering.TerrainLayerWeights(1f, 1f, cliffMask, snowMask);
                float3 steepPeak = TerrainRendering.TerrainLayerWeights(0.05f, 1f, cliffMask, snowMask);

                bool normalized = math.abs(flatGround.x + flatGround.y + flatGround.z - 1f) < 1e-4f
                    && math.abs(cliff.x + cliff.y + cliff.z - 1f) < 1e-4f
                    && math.abs(peak.x + peak.y + peak.z - 1f) < 1e-4f
                    && math.abs(steepPeak.x + steepPeak.y + steepPeak.z - 1f) < 1e-4f;

                Console.WriteLine($"        flat={flatGround} cliff={cliff} peak={peak} steepPeak={steepPeak}");

                return normalized
                    && flatGround.x > 0.99f && flatGround.y < 0.01f && flatGround.z < 0.01f
                    && cliff.y > 0.99f && cliff.z < 0.01f
                    && peak.z > 0.99f && peak.y < 0.01f
                    && steepPeak.y > 0.5f && steepPeak.z > 0.1f && steepPeak.z < peak.z;
            });

            Check("Terrain layer weights stay finite for degenerate masks", () =>
            {
                // Equal and reversed edges must not divide by zero, and a missing mask
                // (all zeros) must still produce finite, normalized weights.
                float4[] cliffMasks =
                [
                    new float4(0.5f, 0.5f, 0f, 0f),
                    new float4(0.6f, 0.3f, 0f, 0f),
                    new float4(0f, 0f, 0f, 0f),
                ];
                float4[] snowMasks =
                [
                    new float4(0.5f, 0.5f, 0.5f, 0.5f),
                    new float4(0.9f, 0.2f, 0.95f, 1f),
                    new float4(0f, 0f, 0f, 0f),
                ];

                foreach (float4 cliffMask in cliffMasks)
                {
                    foreach (float4 snowMask in snowMasks)
                    {
                        for (int i = 0; i <= 8; i++)
                        {
                            float normalY = i / 8f;
                            float3 w = TerrainRendering.TerrainLayerWeights(normalY, normalY, cliffMask, snowMask);
                            if (!float.IsFinite(w.x) || !float.IsFinite(w.y) || !float.IsFinite(w.z))
                                return false;
                            if (w.x < -1e-4f || w.y < -1e-4f || w.z < -1e-4f) return false;
                            if (math.abs(w.x + w.y + w.z - 1f) > 1e-3f) return false;
                        }
                    }
                }

                // Reversed edges describe the same range as ordered ones.
                float3 ordered = TerrainRendering.TerrainLayerWeights(0.4f, 0.6f,
                    new float4(0.3f, 0.6f, 0f, 0f), new float4(0.6f, 0.9f, 0.45f, 0.2f));
                float3 reversed = TerrainRendering.TerrainLayerWeights(0.4f, 0.6f,
                    new float4(0.6f, 0.3f, 0f, 0f), new float4(0.9f, 0.6f, 0.45f, 0.2f));
                return math.abs(ordered.y - reversed.y) < 1e-4f && math.abs(ordered.z - reversed.z) < 1e-4f;
            });

            Check("Cliff projection keeps strata horizontal on every face", () =>
            {
                // A wall facing +X must map U along Z, a wall facing +Z must map U along X,
                // and V must always be world height (that is what keeps strata horizontal).
                float scale = 0.1f, strata = 1f;
                float2 wallX = TerrainRendering.TerrainCliffUv(new float3(3f, 5f, 7f), new float3(1f, 0f, 0f), scale, strata);
                float2 wallZ = TerrainRendering.TerrainCliffUv(new float3(3f, 5f, 7f), new float3(0f, 0f, 1f), scale, strata);
                float2 slope = TerrainRendering.TerrainCliffUv(new float3(3f, 5f, 7f), new float3(0.6f, 0.8f, 0f), scale, strata);
                float2 thin = TerrainRendering.TerrainCliffUv(new float3(3f, 5f, 7f), new float3(1f, 0f, 0f), scale, 2f);

                bool vertical = math.abs(wallX.y - 5f * scale) < 1e-5f
                    && math.abs(wallZ.y - 5f * scale) < 1e-5f
                    && math.abs(slope.y - 5f * scale) < 1e-5f
                    && math.abs(thin.y - 5f * scale * 2f) < 1e-5f;
                bool horizontal = math.abs(wallX.x - 7f * scale) < 1e-5f
                    && math.abs(wallZ.x - 3f * scale) < 1e-5f;

                Console.WriteLine($"        wallX={wallX} wallZ={wallZ} slope={slope} strata2={thin}");
                return vertical && horizontal;
            });

            Check("Terrain normal maps leave a neutral map and tilt a lit one", () =>
            {
                float3 up = new float3(0f, 1f, 0f);
                float3 flat = new float3(0.5f, 0.5f, 1f);
                float3 tilted = new float3(1f, 0.5f, 1f); // U axis pushed outwards

                float3 neutralPlanar = TerrainRendering.TerrainPlanarNormal(up, new float4(flat, 1f), 1f);
                float3 neutralCliff = TerrainRendering.TerrainCliffNormal(up, new float4(flat, 1f), 1f);
                float3 tiltedPlanar = TerrainRendering.TerrainPlanarNormal(up, new float4(tilted, 1f), 1f);

                // A 45-degree wall: the cliff projection must tilt along world X (its U axis
                // for a Z-facing wall) and keep the normal unit length.
                float3 wall = math.normalize(new float3(1f, 1f, 0f));
                float3 wallNormal = TerrainRendering.TerrainCliffNormal(wall, new float4(flat, 1f), 1f);

                // Degenerate frame: a vertical face whose normal lies exactly on the U axis
                // diagonal used to collapse the tangent. It must stay finite and unit length.
                float3 degenerate = math.normalize(new float3(1f, 0f, 1f));
                float3 degenerateNormal = TerrainRendering.TerrainCliffNormal(degenerate, new float4(tilted, 1f), 1f);

                Console.WriteLine($"        neutral planar={neutralPlanar} cliff={neutralCliff}, " +
                    $"tilted planar={tiltedPlanar}, wall={wallNormal}, degenerate={degenerateNormal}");

                return math.length(neutralPlanar - up) < 1e-4f
                    && math.length(neutralCliff - up) < 1e-4f
                    && math.abs(math.length(wallNormal) - 1f) < 1e-4f
                    && math.abs(math.length(tiltedPlanar) - 1f) < 1e-4f
                    && tiltedPlanar.x > 0.5f
                    && math.abs(tiltedPlanar.y - 0.70710678f) < 0.05f
                    && float.IsFinite(degenerateNormal.x) && float.IsFinite(degenerateNormal.y)
                    && float.IsFinite(degenerateNormal.z)
                    && math.abs(math.length(degenerateNormal) - 1f) < 1e-4f;
            });

            Check("Terrain material converts to GPU metadata", () =>
            {
                SDFTerrainMaterial material = new SDFTerrainMaterial
                {
                    groundColor = new float4(0.1f, 0.2f, 0.3f, 1f),
                    cliffColor = new float4(0.4f, 0.5f, 0.6f, 1f),
                    snowColor = new float4(0.7f, 0.8f, 0.9f, 1f),
                    groundTiling = 8f,
                    cliffTiling = 4f,
                    snowTiling = 2f,
                    groundNormalStrength = 1.5f,
                    groundRoughness = 0.7f,
                    cliffRoughness = 0.6f,
                    snowRoughness = 0.5f,
                    cliffStart = 0.2f,
                    cliffEnd = 0.5f,
                    snowStart = 0.6f,
                    snowEnd = 0.9f,
                    snowOnCliff = 0.3f,
                    snowSlopeStart = 0.4f,
                    cliffStrataScale = 1.5f,
                    macroVariation = 0.2f,
                    macroScale = 100f,
                };

                TerrainDTO meta = TerrainSystem.CreateMetadata(MakeTerrain(args), default, material);
                Console.WriteLine($"        groundParams={meta.groundParams} cliffMask={meta.cliffMask} snowMask={meta.snowMask}");

                return meta.hasTerrainMaterial == 1
                    && math.abs(meta.groundParams.x - 0.125f) < 1e-5f
                    && math.abs(meta.cliffParams.x - 0.25f) < 1e-5f
                    && math.abs(meta.snowParams.x - 0.5f) < 1e-5f
                    && math.abs(meta.groundParams.y - 1.5f) < 1e-5f
                    && math.abs(meta.groundParams.z - 0.7f) < 1e-5f
                    && math.abs(meta.cliffMask.x - 0.2f) < 1e-5f
                    && math.abs(meta.cliffMask.y - 0.5f) < 1e-5f
                    && math.abs(meta.snowMask.x - 0.6f) < 1e-5f
                    && math.abs(meta.snowMask.y - 0.9f) < 1e-5f
                    && math.abs(meta.snowMask.z - 0.4f) < 1e-5f
                    && math.abs(meta.snowMask.w - 0.3f) < 1e-5f
                    && math.abs(meta.detailParams.x - 0.2f) < 1e-5f
                    && math.abs(meta.detailParams.y - 0.01f) < 1e-6f
                    && math.abs(meta.detailParams.z - 1.5f) < 1e-5f
                    && math.abs(meta.groundColor.x - 0.1f) < 1e-5f
                    && math.abs(meta.cliffColor.z - 0.6f) < 1e-5f
                    && math.abs(meta.snowColor.y - 0.8f) < 1e-5f
                    && meta.groundAlbedoTex == -1 && meta.cliffNormalTex == -1 && meta.snowRoughTex == -1;
            });

            Check("A terrain without a material keeps the classic palette", () =>
            {
                SDFTerrainMaterial legacy = new SDFTerrainMaterial { groundColor = new float4(0.2f, 0.5f, 0.2f, 1f) };
                SDFMaterial oldMaterial = new SDFMaterial { albedoColor = new float4(0.13f, 0.55f, 0.13f, 1f), roughness = 0.8f };
                TerrainDTO meta = TerrainSystem.CreateMetadata(MakeTerrain(args), default, null, oldMaterial);

                // The classic palette blends the material color toward the mossy olive,
                // which is what existing scenes were tuned against.
                float4 expected = new float4(
                    math.lerp(0.13f, 0.26f, 0.55f),
                    math.lerp(0.55f, 0.30f, 0.55f),
                    math.lerp(0.13f, 0.12f, 0.55f), 1f);

                Console.WriteLine($"        legacy groundColor={meta.groundColor} (expected {expected}), " +
                    $"roughness={meta.groundParams.z}");

                return meta.hasTerrainMaterial == 0
                    && math.abs(meta.groundColor.x - expected.x) < 1e-5f
                    && math.abs(meta.groundColor.y - expected.y) < 1e-5f
                    && math.abs(meta.groundColor.z - expected.z) < 1e-5f
                    && math.abs(meta.groundParams.z - 0.8f) < 1e-5f
                    && math.abs(meta.cliffMask.y - SDFTerrainMaterial.Default.cliffEnd) < 1e-5f;
            });

            Console.WriteLine();
            Console.WriteLine($"{{\"checks\":{passed + failed},\"passed\":{passed},\"failed\":{failed}}}");
            Console.WriteLine(failed == 0 ? "terrain unit: PASS" : "terrain unit: FAIL");
            DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
            return true;
        }

        private static float SampleChunk(float4[] data, int stride, int resolution, float2 local,
            float2 chunkOrigin, float levelSize, bool cubic)
        {
            float2 texel = (local - chunkOrigin) / levelSize * (resolution - 1) + 1f;
            if (!cubic)
            {
                int x0 = Clamp((int)math.floor(texel.x), 0, stride - 2);
                int z0 = Clamp((int)math.floor(texel.y), 0, stride - 2);
                float fx = texel.x - x0, fz = texel.y - z0;
                float4 a = math.lerp(data[z0 * stride + x0], data[z0 * stride + x0 + 1], fx);
                float4 b = math.lerp(data[(z0 + 1) * stride + x0], data[(z0 + 1) * stride + x0 + 1], fx);
                return math.lerp(a, b, fz).x;
            }

            int ix = (int)math.floor(texel.x);
            int iz = (int)math.floor(texel.y);
            float tx = texel.x - ix, tz = texel.y - iz;
            float r0 = TerrainRendering.CatmullRom(
                data[Clamp(iz - 1, 0, stride - 1) * stride + Clamp(ix - 1, 0, stride - 1)].x,
                data[Clamp(iz - 1, 0, stride - 1) * stride + Clamp(ix, 0, stride - 1)].x,
                data[Clamp(iz - 1, 0, stride - 1) * stride + Clamp(ix + 1, 0, stride - 1)].x,
                data[Clamp(iz - 1, 0, stride - 1) * stride + Clamp(ix + 2, 0, stride - 1)].x, tx);
            float r1 = TerrainRendering.CatmullRom(
                data[Clamp(iz, 0, stride - 1) * stride + Clamp(ix - 1, 0, stride - 1)].x,
                data[Clamp(iz, 0, stride - 1) * stride + Clamp(ix, 0, stride - 1)].x,
                data[Clamp(iz, 0, stride - 1) * stride + Clamp(ix + 1, 0, stride - 1)].x,
                data[Clamp(iz, 0, stride - 1) * stride + Clamp(ix + 2, 0, stride - 1)].x, tx);
            float r2 = TerrainRendering.CatmullRom(
                data[Clamp(iz + 1, 0, stride - 1) * stride + Clamp(ix - 1, 0, stride - 1)].x,
                data[Clamp(iz + 1, 0, stride - 1) * stride + Clamp(ix, 0, stride - 1)].x,
                data[Clamp(iz + 1, 0, stride - 1) * stride + Clamp(ix + 1, 0, stride - 1)].x,
                data[Clamp(iz + 1, 0, stride - 1) * stride + Clamp(ix + 2, 0, stride - 1)].x, tx);
            float r3 = TerrainRendering.CatmullRom(
                data[Clamp(iz + 2, 0, stride - 1) * stride + Clamp(ix - 1, 0, stride - 1)].x,
                data[Clamp(iz + 2, 0, stride - 1) * stride + Clamp(ix, 0, stride - 1)].x,
                data[Clamp(iz + 2, 0, stride - 1) * stride + Clamp(ix + 1, 0, stride - 1)].x,
                data[Clamp(iz + 2, 0, stride - 1) * stride + Clamp(ix + 2, 0, stride - 1)].x, tx);
            return TerrainRendering.CatmullRom(r0, r1, r2, r3, tz);
        }

        private static int Clamp(int value, int min, int max)
            => value < min ? min : (value > max ? max : value);

        #endregion

        #region gputest

        private static bool RunGpuTest(string[] args)
        {
            int chunk = GetInt(args, "--chunk", 64);
            int stride = chunk + 2;
            float levelSize = 64f;
            float2 origin = new float2(24f, -16f);

            using DivisionComputeContext context = new();

            // One CPU/GPU bake comparison. The GPU reads the height function's inputs (frequency,
            // FBM octaves, seed offsets, erosion offsets) from the terrain metadata struct, so a
            // bake mismatch also means the CPU and GPU disagree about the struct layout.
            (float Height, float Slope, float Ridge, int Mismatches, double CpuMs, double GpuMs) Compare(
                SDFTerrain terrain)
            {
                TerrainDTO meta = TerrainSystem.CreateMetadata(terrain, default);

                System.Diagnostics.Stopwatch cpuWatch = System.Diagnostics.Stopwatch.StartNew();
                float4[] cpu = TerrainChunkBaker.BakeChunk(meta, origin, levelSize, chunk, stride);
                cpuWatch.Stop();

                System.Diagnostics.Stopwatch gpuWatch = System.Diagnostics.Stopwatch.StartNew();
                float4[] gpu = TerrainSystem.BakeChunkOnGpu(context, meta, origin, levelSize, chunk, stride);
                gpuWatch.Stop();

                float maxHeightDiff = 0f, maxSlopeDiff = 0f, maxRidgeDiff = 0f;
                int mismatches = 0;
                for (int i = 0; i < cpu.Length; i++)
                {
                    float hd = math.abs(cpu[i].x - gpu[i].x);
                    float sd = math.max(math.abs(cpu[i].y - gpu[i].y), math.abs(cpu[i].z - gpu[i].z));
                    float rd = math.abs(cpu[i].w - gpu[i].w);
                    maxHeightDiff = math.max(maxHeightDiff, hd);
                    maxSlopeDiff = math.max(maxSlopeDiff, sd);
                    maxRidgeDiff = math.max(maxRidgeDiff, rd);
                    if (hd > 5e-3f || sd > 5e-3f || rd > 5e-3f) mismatches++;
                }

                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "  seed={0} scale={1} octaves={2} gain={3}: height diff max={4:E2}, " +
                    "slope diff max={5:E2}, ridge diff max={6:E2}, mismatches={7} " +
                    "(cpu {8:F1} ms, gpu {9:F1} ms)",
                    terrain.seed, terrain.terrainScale, terrain.heightOctaves, terrain.heightGain,
                    maxHeightDiff, maxSlopeDiff, maxRidgeDiff, mismatches,
                    cpuWatch.Elapsed.TotalMilliseconds, gpuWatch.Elapsed.TotalMilliseconds));
                return (maxHeightDiff, maxSlopeDiff, maxRidgeDiff, mismatches,
                    cpuWatch.Elapsed.TotalMilliseconds, gpuWatch.Elapsed.TotalMilliseconds);
            }

            // The command-line terrain, plus a seeded and rescaled one: the seed offsets and the
            // Terrain Scale conversion only exist in the metadata, so they are exactly the fields
            // a wrong GPU layout would silently drop. The seeded case deliberately stays at the
            // default octave/persistence settings: the noise hash is a float32 function of the
            // cell coordinate, so very high octaves at high persistence evaluate it at large
            // coordinates where the two bakers round differently (see the note on
            // TerrainRendering.Hash); that is a precision envelope, not a layout problem.
            (float Height, float Slope, float Ridge, int Mismatches, double CpuMs, double GpuMs) plain =
                Compare(MakeTerrain(args));

            SDFTerrain generated = MakeTerrain(args);
            generated.seed = 4242;
            generated.terrainScale = 2.7f;
            (float Height, float Slope, float Ridge, int Mismatches, double CpuMs, double GpuMs) seeded =
                Compare(generated);

            // The height curve runs inside the bake shader, so the GPU translation of the curve
            // lookup has to agree with the CPU one.
            SDFTerrain curved = MakeTerrain(args);
            curved.heightCurve = TerrainCurves.Power(2f);
            (float Height, float Slope, float Ridge, int Mismatches, double CpuMs, double GpuMs) curve =
                Compare(curved);

            // The batch path the infinite streamer uses: several chunks in one dispatch, each
            // with its own world size and output offset. A wrong request layout or output
            // offset shows up as a chunk that is shifted or built from another chunk's request.
            (int Mismatches, float MaxHeight) CompareBatch()
            {
                const int batchResolution = 48;
                int batchStride = batchResolution + 2;
                int batchTexels = batchStride * batchStride;

                SDFTerrain batchTerrain = MakeTerrain(args);
                batchTerrain.seed = 99;
                batchTerrain.terrainScale = 1.7f;
                TerrainDTO batchMeta = TerrainSystem.CreateMetadata(batchTerrain, default);

                TerrainChunkRequest[] requests =
                [
                    new() { chunkOrigin = new float2(0f, 0f), levelSize = 24f, outputOffset = 0 * batchTexels, terrainIndex = 0 },
                    new() { chunkOrigin = new float2(24f, -48f), levelSize = 24f, outputOffset = 1 * batchTexels, terrainIndex = 0 },
                    new() { chunkOrigin = new float2(-96f, 48f), levelSize = 48f, outputOffset = 2 * batchTexels, terrainIndex = 0 },
                    new() { chunkOrigin = new float2(192f, -192f), levelSize = 96f, outputOffset = 3 * batchTexels, terrainIndex = 0 },
                ];

                float4[] gpuBatch = TerrainSystem.BakeChunksOnGpu(context, batchMeta, requests,
                    batchResolution, batchStride);
                int batchMismatches = 0;
                float batchMaxHeight = 0f;
                for (int c = 0; c < requests.Length; c++)
                {
                    float4[] cpuChunk = TerrainChunkBaker.BakeChunk(batchMeta, requests[c].chunkOrigin,
                        requests[c].levelSize, batchResolution, batchStride);
                    for (int i = 0; i < batchTexels; i++)
                    {
                        float diff = math.abs(
                            gpuBatch[requests[c].outputOffset + i].x - cpuChunk[i].x);
                        batchMaxHeight = math.max(batchMaxHeight, diff);
                        if (diff > 5e-3f) batchMismatches++;
                    }
                }
                return (batchMismatches, batchMaxHeight);
            }

            (int batchMismatches, float batchMaxHeight) = CompareBatch();

            bool ok = plain.Mismatches == 0 && seeded.Mismatches == 0 && curve.Mismatches == 0
                && batchMismatches == 0;
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "{{\"texels\":{0},\"cpuMs\":{1:F2},\"gpuMs\":{2:F2},\"maxHeightDiff\":{3:E4},\"maxSlopeDiff\":{4:E4},\"maxRidgeDiff\":{5:E4},\"mismatches\":{6},\"seededMaxHeightDiff\":{7:E4},\"seededMismatches\":{8},\"curveMaxHeightDiff\":{9:E4},\"curveMismatches\":{10},\"batchMaxHeightDiff\":{11:E4},\"batchMismatches\":{12},\"pass\":{13}}}",
                stride * stride, plain.CpuMs, plain.GpuMs, plain.Height, plain.Slope, plain.Ridge,
                plain.Mismatches, seeded.Height, seeded.Mismatches, curve.Height, curve.Mismatches,
                batchMaxHeight, batchMismatches, ok ? "true" : "false"));
            Console.WriteLine(ok ? "terrain gputest: PASS" : "terrain gputest: FAIL");
            DivisionCLI.SetExitCode(ok ? 0 : 1);
            return true;
        }

        #endregion

        #region stream

        /// <summary>
        /// <c>terrain stream</c>: streams an infinite terrain on the GPU and verifies the
        /// streamed chunks, their identity records and the smoothing setting. Also reports
        /// how fast the quadtree fills in, which is the number that matters when
        /// prototyping an infinite terrain.
        /// </summary>
        private static bool RunStream(string[] args)
        {
            int levels = GetInt(args, "--levels", 9);
            int chunksPerLevel = GetInt(args, "--chunks-per-level", 3);
            int resolution = GetInt(args, "--chunk-resolution", 128);
            float chunkSize = GetFloat(args, "--chunk-size", 40f);
            float smoothStart = GetFloat(args, "--terrain-smooth", 0f);
            int chunksPerFrame = GetInt(args, "--chunks-per-frame", 6);
            bool erosion = !HasFlag(args, "--no-erosion");

            int gridSize = System.Math.Max(3, chunksPerLevel | 1);
            int stride = resolution + 2;
            int expectedChunks = levels * gridSize * gridSize;

            int passed = 0, failed = 0;
            void Check(string name, Func<(bool Pass, string Detail)> check)
            {
                string detail = "";
                try
                {
                    (bool pass, string text) = check();
                    detail = text;
                    if (pass) { passed++; Console.WriteLine($"  PASS  {name}"); }
                    else { failed++; Console.WriteLine($"  FAIL  {name}"); }
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.WriteLine($"  FAIL  {name} ({ex.GetType().Name}: {ex.Message})");
                }
                if (detail.Length > 0) Console.WriteLine($"        {detail}");
            }

            Console.WriteLine("Terrain stream checks");
            World world = new("terrain-stream-test");
            WorldManager.SetWorld(world);
            WorldManager.SwitchWorld(world.Name);

            uint terrainEntity = world.CreateTransformEntity("Terrain");
            world.GetComponent<Transform>(terrainEntity)!.position = new float3(0f, 0f, 0f);
            world.AddComponent(terrainEntity, new SDFTerrain
            {
                infinite = true,
                levels = levels,
                chunksPerLevel = chunksPerLevel,
                chunkResolution = resolution,
                chunkSize = chunkSize,
                chunksPerFrame = chunksPerFrame,
                bakeThreads = 1,
                erosion = erosion,
                smoothStartDistance = smoothStart,
                height = 90f,
                frequency = 0.0015f,
            });

            float3 cameraPosition = new float3(317f, 140f, -208f);
            uint cameraEntity = world.CreateTransformEntity("Camera");
            world.GetComponent<Transform>(cameraEntity)!.position = cameraPosition;
            world.AddComponent(cameraEntity, new Camera { isActive = true, farClip = 20000f });

            RenderPipeline pipeline = new();
            bool bound = pipeline.BindCurrentWorld();
            bool gpu = bound && pipeline.EnsureDevice();

            TerrainSystem system = new();
            try
            {
                if (!gpu)
                {
                    Console.WriteLine("  FAIL  A compute device is available for chunk streaming");
                    Console.WriteLine("        no compute device or no bound world");
                    DivisionCLI.SetExitCode(1);
                    return true;
                }

                long gpuBefore = TerrainSystem.GpuStreamedChunkCount;
                long cpuBefore = TerrainSystem.CpuStreamedChunkCount;
                System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
                int frames = 0;
                while (frames < 2000 && watch.Elapsed.TotalSeconds < 120.0)
                {
                    system.Render();
                    frames++;
                    // One extra frame once the quadtree is full proves the streamer
                    // converges instead of rewriting chunks forever.
                    if (TerrainSystem.LoadedChunkCount >= expectedChunks
                        && TerrainSystem.PendingChunkCount == 0) break;
                }
                watch.Stop();

                int loadedChunks = TerrainSystem.LoadedChunkCount;
                long gpuBaked = TerrainSystem.GpuStreamedChunkCount - gpuBefore;
                long cpuBaked = TerrainSystem.CpuStreamedChunkCount - cpuBefore;
                double seconds = System.Math.Max(watch.Elapsed.TotalSeconds, 1e-6);
                double texelsPerSecond = loadedChunks * (double)stride * stride / seconds;
                Console.WriteLine($"        streamed {loadedChunks}/{expectedChunks} chunks " +
                    $"({resolution}x{resolution} texels) in {frames} frames over {seconds:F3} s " +
                    $"({loadedChunks / seconds:F0} chunks/s, {texelsPerSecond / 1e6:F2} Mtexel/s); " +
                    $"gpuBaked={gpuBaked}, cpuBaked={cpuBaked}");

                bool metaOk = TerrainSystem.TryGetTerrainMetadata(terrainEntity, out TerrainDTO meta);

                Check("Infinite terrain streams its whole quadtree on the GPU", () =>
                {
                    bool pass = metaOk
                        && loadedChunks == expectedChunks
                        && gpuBaked == expectedChunks
                        && cpuBaked == 0
                        && TerrainSystem.PendingChunkCount == 0;
                    return (pass, $"loaded={loadedChunks}/{expectedChunks}, " +
                        $"gpuBaked={gpuBaked}, cpuBaked={cpuBaked}, pending={TerrainSystem.PendingChunkCount}");
                });

                Check("Streamed chunk data matches the single-chunk GPU bake", () =>
                {
                    if (!metaOk || TerrainSystem.AllTerrainData is not { Length: > 0 } data
                        || TerrainSystem.AllTerrainChunkInfo is not { Length: > 0 } chunkInfo
                        || pipeline.Context is null)
                        return (false, "no streamed terrain buffers");

                    // The camera's own level-0 chunk and its +X neighbour: enough to catch a
                    // wrong batch offset or a chunk written into the wrong toroidal slot. The
                    // reference is the engine's single-chunk GPU bake (what a fixed terrain
                    // uses), smoothed the same way; the batch path must reproduce it exactly.
                    // The CPU bake is reported for reference: the erosion filter is a chaotic
                    // feedback loop, so away from the origin the CPU and GPU rounding can
                    // diverge on a few texels (see the note on TerrainRendering.Hash).
                    float levelSize = TerrainClipmap.LevelSize(chunkSize, 0);
                    int centerX = TerrainClipmap.ChunkCoord(cameraPosition.x, 0f, levelSize);
                    int centerZ = TerrainClipmap.ChunkCoord(cameraPosition.z, 0f, levelSize);
                    float maxHeightError = 0f, maxRidgeError = 0f, maxCpuError = 0f;
                    int checkedChunks = 0;
                    foreach ((int dx, int dz) in new[] { (0, 0), (1, 0) })
                    {
                        int chunkX = centerX + dx, chunkZ = centerZ + dz;
                        int slot = TerrainClipmap.SlotIndex(0, chunkX, chunkZ, meta.gridSize);
                        int4 info = chunkInfo[meta.chunkInfoOffset + slot];
                        if (info.z == 0 || info.x != chunkX || info.y != chunkZ)
                            return (false, $"chunk ({chunkX},{chunkZ}) is missing from slot {slot}");

                        float2 origin = new float2(chunkX * levelSize, chunkZ * levelSize);
                        float4[] reference = TerrainSystem.BakeChunkOnGpu(pipeline.Context, meta,
                            origin, levelSize, meta.resolution.x, stride);
                        TerrainChunkBaker.SmoothSlopes(reference, stride);
                        float4[] cpu = TerrainChunkBaker.BakeChunk(meta, origin, levelSize,
                            meta.resolution.x, stride);
                        int texelBase = meta.bufferOffset + slot * stride * stride;
                        for (int i = 0; i < stride * stride; i++)
                        {
                            maxHeightError = math.max(maxHeightError,
                                math.abs(data[texelBase + i].x - reference[i].x));
                            maxRidgeError = math.max(maxRidgeError,
                                math.abs(data[texelBase + i].w - reference[i].w));
                            maxCpuError = math.max(maxCpuError,
                                math.abs(data[texelBase + i].x - cpu[i].x));
                        }
                        checkedChunks++;
                    }
                    Console.WriteLine($"        {checkedChunks} chunks: max |dh| vs GPU bake={maxHeightError:E2} m, " +
                        $"max |dridge|={maxRidgeError:E2}; vs CPU bake={maxCpuError:F2} m");
                    return (checkedChunks == 2 && maxHeightError < 1e-4f && maxRidgeError < 1e-4f,
                        "streamed texels equal the single-chunk GPU bake");
                });

                Check("Smooth Start reaches the terrain metadata", () =>
                {
                    if (!metaOk) return (false, "terrain metadata is missing");
                    bool pass = math.abs(meta.smoothStartDistance - smoothStart) < 1e-4f
                        && meta.worldSpace == 1
                        && meta.levels == levels
                        && meta.gridSize == gridSize
                        && meta.chunkStride == stride
                        && meta.resolution.x == resolution;
                    return (pass, $"levels={meta.levels}, grid={meta.gridSize}, res={meta.resolution.x}, " +
                        $"stride={meta.chunkStride}, smoothStart={meta.smoothStartDistance}");
                });

                Check("Smooth Start controls the outer-ring fade (0 = never)", () =>
                {
                    TerrainDTO fadeMeta = new TerrainDTO
                    {
                        worldSpace = 1,
                        levels = 6,
                        lodBaseRadius = 60f,
                        smoothStartDistance = 0f,
                    };
                    float maxRadius = fadeMeta.lodBaseRadius * (1 << (fadeMeta.levels - 1));
                    float nearEdge = maxRadius * 0.95f;
                    float never = TerrainSampling.OuterRingFade(fadeMeta, nearEdge);
                    fadeMeta.smoothStartDistance = maxRadius * 0.5f;
                    float half = TerrainSampling.OuterRingFade(fadeMeta, (maxRadius + maxRadius * 0.5f) * 0.5f);
                    float atEdge = TerrainSampling.OuterRingFade(fadeMeta, maxRadius);
                    fadeMeta.smoothStartDistance = maxRadius * 2f;
                    float beyondRing = TerrainSampling.OuterRingFade(fadeMeta, nearEdge);
                    bool pass = math.abs(never - 1f) < 1e-5f
                        && math.abs(half - 0.5f) < 1e-3f
                        && atEdge < 1e-3f
                        && math.abs(beyondRing - 1f) < 1e-5f;
                    return (pass, $"never={never:F3} (0 = off), half-way={half:F3}, edge={atEdge:F3}, " +
                        $"start beyond ring={beyondRing:F3}");
                });

                Check("Editing the height curve restreams the infinite terrain", () =>
                {
                    // The exact editor flow on the exact user-facing case: an infinite terrain
                    // that has already streamed its quadtree, then a live curve edit, then the
                    // streamer has to rebuild every chunk with the new heightmap.
                    SDFTerrain? live = world.GetComponent<SDFTerrain>(terrainEntity);
                    if (live == null) return (false, "terrain component is missing");

                    float CameraHeight()
                    {
                        if (!TerrainSystem.TryGetTerrainMetadata(terrainEntity, out TerrainDTO m)
                            || TerrainSystem.AllTerrainData is not { Length: > 0 } data
                            || TerrainSystem.AllTerrainChunkInfo is not { Length: > 0 } info)
                            return float.NaN;
                        return TerrainSampling.Sample(m, data, info,
                            new float2(cameraPosition.x, cameraPosition.z), out _, out _).x;
                    }

                    float before = CameraHeight();
                    live.heightCurve = TerrainCurves.Power(2f);

                    long gpuBefore = TerrainSystem.GpuStreamedChunkCount;
                    int frames = 0;
                    System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
                    while (frames < 2000 && watch.Elapsed.TotalSeconds < 120.0)
                    {
                        system.Render();
                        frames++;
                        if (TerrainSystem.LoadedChunkCount >= expectedChunks
                            && TerrainSystem.PendingChunkCount == 0) break;
                    }
                    watch.Stop();

                    float after = CameraHeight();
                    long restreamed = TerrainSystem.GpuStreamedChunkCount - gpuBefore;
                    Console.WriteLine($"        curve edit: h={before:F1} -> {after:F1} m, " +
                        $"restreamed {restreamed} chunks in {frames} frames over " +
                        $"{watch.Elapsed.TotalSeconds:F2}s");
                    return (math.abs(after - before) > 1f && restreamed >= expectedChunks,
                        $"the live edit reached all {loadedChunks} chunks");
                });
            }
            finally
            {
                world.DestroyEntity(terrainEntity);
                world.DestroyEntity(cameraEntity);
                system.Render();
                pipeline.UnbindWorld();
                WorldManager.ClearAllWorlds();
            }

            Console.WriteLine();
            Console.WriteLine($"{{\"checks\":{passed + failed},\"passed\":{passed},\"failed\":{failed}}}");
            Console.WriteLine(failed == 0 ? "terrain stream: PASS" : "terrain stream: FAIL");
            DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
            return true;
        }

        #endregion

        #region preview

        private static bool RunPreview(string[] args)
        {
            int width = GetInt(args, "--width", 960);
            int height = GetInt(args, "--height", 540);
            int grid = GetInt(args, "--grid", 1024);
            string outPath = GetString(args, "--out", Path.Combine(System.Environment.CurrentDirectory, "artifacts", "terrain-preview.png"));

            SDFTerrain terrain = MakeTerrain(args);
            TerrainDTO meta = TerrainSystem.CreateMetadata(terrain, default);
            float extent = terrain.size;
            float cell = extent * 2f / (grid - 1);

            float[] heights = new float[grid * grid];
            float[] ridgeMap = new float[grid * grid];
            System.Threading.Tasks.Parallel.For(0, grid, y =>
            {
                for (int x = 0; x < grid; x++)
                {
                    float wx = -extent + x * cell;
                    float wz = -extent + y * cell;
                    float ridge, erosion;
                    float4 sample = TerrainRendering.Heightmap(new float2(wx, wz), meta, out ridge, out erosion);
                    heights[y * grid + x] = sample.x;
                    ridgeMap[y * grid + x] = ridge;
                }
            });

            // Slopes are sampled from the height grid (finite differences) so the
            // preview shading matches what the GPU reconstructs, not the analytic
            // derivative of the source noise.
            float3[] normals = new float3[grid * grid];
            System.Threading.Tasks.Parallel.For(0, grid, y =>
            {
                int ym = y > 0 ? y - 1 : 0;
                int yp = y < grid - 1 ? y + 1 : grid - 1;
                for (int x = 0; x < grid; x++)
                {
                    int xm = x > 0 ? x - 1 : 0;
                    int xp = x < grid - 1 ? x + 1 : grid - 1;
                    float hx = (heights[y * grid + xp] - heights[y * grid + xm]) / (cell * (xp - xm));
                    float hz = (heights[yp * grid + x] - heights[ym * grid + x]) / (cell * (yp - ym));
                    normals[y * grid + x] = math.normalize(new float3(-hx, 1f, -hz));
                }
            });

            float3 cameraPosition = new float3(extent * 1.9f, extent * 1.25f, extent * 1.9f);
            float3 target = new float3(0f, -terrain.height * 0.15f, 0f);
            float3 forward = math.normalize(target - cameraPosition);
            float3 right = math.normalize(math.cross(forward, new float3(0f, 1f, 0f)));
            float3 up = math.cross(right, forward);
            float fov = math.tan(GetFloat(args, "--fov", 26f) * 0.5f * (float)System.Math.PI / 180f);

            float3 sun = math.normalize(new float3(-0.55f, 0.62f, -0.45f));
            float3 skyColor = new float3(0.44f, 0.52f, 0.62f);
            float minHeight = float.MaxValue, maxHeight = float.MinValue;
            for (int i = 0; i < heights.Length; i++)
            {
                minHeight = math.min(minHeight, heights[i]);
                maxHeight = math.max(maxHeight, heights[i]);
            }

            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
            WriteImage(outPath, width, height, (px, py) =>
            {
                float u = ((px + 0.5f) / width * 2f - 1f) * fov * (width / (float)height);
                float v = (0.5f - (py + 0.5f) / height) * 2f * fov;
                float3 dir = math.normalize(forward + right * u + up * v);

                // Ray/box clip so sky pixels cost almost nothing.
                float tMin = 0f, tMax = 1e9f;
                if (!ClipBox(cameraPosition, dir, extent, terrain.height * 4f, ref tMin, ref tMax))
                    return ToColor(skyColor);

                float t = math.max(tMin, 0.05f);
                float hit = -1f;
                float3 hitPoint = new float3(0f);
                for (int step = 0; step < 420 && t < tMax; step++)
                {
                    float3 p = cameraPosition + dir * t;
                    float h = SampleGrid(heights, grid, cell, extent, new float2(p.x, p.z));
                    float3 n = SampleGridNormal(normals, grid, cell, extent, new float2(p.x, p.z));
                    float slope = math.length(new float2(n.x, n.z)) / math.max(n.y, 1e-3f);
                    float distance = (p.y - h) / math.sqrt(1f + slope * slope);
                    if (distance < 0.05f + t * 0.0004f)
                    {
                        hit = t;
                        hitPoint = p;
                        break;
                    }
                    t += math.max(distance * 0.75f, 0.12f + t * 0.0008f);
                }

                if (hit < 0f) return ToColor(skyColor);

                float3 normal = SampleGridNormal(normals, grid, cell, extent, new float2(hitPoint.x, hitPoint.z));
                float h02 = SampleGrid(heights, grid, cell, extent, new float2(hitPoint.x, hitPoint.z));
                float ridge = SampleGrid(ridgeMap, grid, cell, extent, new float2(hitPoint.x, hitPoint.z));
                float altitude = math.saturate(h02 / math.max(terrain.height * 1.6f, 1e-3f) * 0.5f + 0.5f);
                float normalY = normal.y;
                float steep = math.saturate((0.86f - normalY) * 3.2f);

                float3 grass = math.lerp(new float3(0.10f, 0.20f, 0.07f), new float3(0.38f, 0.46f, 0.16f),
                    math.saturate((1f - ridge) * 1.4f));
                float3 rock = math.lerp(new float3(0.19f, 0.21f, 0.25f), new float3(0.44f, 0.45f, 0.49f), ridge);
                float3 dirt = new float3(0.36f, 0.31f, 0.24f);
                float3 snow = new float3(0.93f, 0.95f, 0.98f);
                float3 color = math.lerp(grass, dirt, math.saturate(steep * 0.55f));
                color = math.lerp(color, rock, steep);
                float snowAmount = math.smoothstep(0.80f, 0.89f, altitude + normalY * 0.05f - 0.02f);
                color = math.lerp(color, snow, snowAmount);
                float drainage = math.saturate((1f - math.saturate(ridge / 0.34f)) * 1.5f);
                color = math.lerp(color, new float3(0.045f, 0.07f, 0.06f), drainage * 0.65f);

                float shadow = ShadowRay(heights, grid, cell, extent, hitPoint + normal * 0.3f, sun, terrain.height * 3f);
                float ndotl = math.max(math.dot(normal, sun), 0f);
                float3 light = new float3(0.34f, 0.40f, 0.50f) * 1.15f + new float3(1.0f, 0.96f, 0.9f) * (ndotl * 1.55f * shadow);
                color *= light;
                color = math.lerp(color, skyColor, Fog(hit / (extent * 3f)));
                return ToColor(color);
            });
            watch.Stop();

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "terrain preview: {0} ({1}x{2}, grid={3}, height [{4:F1},{5:F1}], {6:F0} ms)",
                outPath, width, height, grid, minHeight, maxHeight, watch.Elapsed.TotalMilliseconds));
            DivisionCLI.SetExitCode(0);
            return true;
        }

        private static float Fog(float amount) => math.saturate(amount * 0.55f) * 0.65f;

        private static bool ClipBox(float3 origin, float3 dir, float halfXZ, float halfY,
            ref float tMin, ref float tMax)
        {
            tMin = 0f;
            tMax = 1e9f;
            for (int axis = 0; axis < 3; axis++)
            {
                float o = axis == 0 ? origin.x : (axis == 1 ? origin.y : origin.z);
                float d = axis == 0 ? dir.x : (axis == 1 ? dir.y : dir.z);
                float half = axis == 1 ? halfY : halfXZ;
                if (math.abs(d) < 1e-6f)
                {
                    if (o < -half || o > half) return false;
                    continue;
                }
                float t0 = (-half - o) / d;
                float t1 = (half - o) / d;
                if (t0 > t1) { float tmp = t0; t0 = t1; t1 = tmp; }
                tMin = math.max(tMin, t0);
                tMax = math.min(tMax, t1);
                if (tMin > tMax) return false;
            }
            return tMax > 0f;
        }

        private static float SampleGrid(float[] heights, int grid, float cell, float extent, float2 worldXZ)
        {
            float fx = (worldXZ.x + extent) / cell;
            float fz = (worldXZ.y + extent) / cell;
            fx = math.clamp(fx, 0f, grid - 1.001f);
            fz = math.clamp(fz, 0f, grid - 1.001f);
            int x0 = (int)math.floor(fx), z0 = (int)math.floor(fz);
            int x1 = math.min(x0 + 1, grid - 1), z1 = math.min(z0 + 1, grid - 1);
            float tx = fx - x0, tz = fz - z0;
            float a = math.lerp(heights[z0 * grid + x0], heights[z0 * grid + x1], tx);
            float b = math.lerp(heights[z1 * grid + x0], heights[z1 * grid + x1], tx);
            return math.lerp(a, b, tz);
        }

        private static float3 SampleGridNormal(float3[] normals, int grid, float cell, float extent, float2 worldXZ)
        {
            float fx = (worldXZ.x + extent) / cell;
            float fz = (worldXZ.y + extent) / cell;
            fx = math.clamp(fx, 0f, grid - 1.001f);
            fz = math.clamp(fz, 0f, grid - 1.001f);
            int x0 = (int)math.floor(fx), z0 = (int)math.floor(fz);
            int x1 = math.min(x0 + 1, grid - 1), z1 = math.min(z0 + 1, grid - 1);
            float tx = fx - x0, tz = fz - z0;
            float3 a = math.lerp(normals[z0 * grid + x0], normals[z0 * grid + x1], tx);
            float3 b = math.lerp(normals[z1 * grid + x0], normals[z1 * grid + x1], tx);
            return math.normalize(math.lerp(a, b, tz));
        }

        private static float RidgeAt(float[] heights, int grid, float cell, float extent, float2 worldXZ)
        {
            // Approximate the ridge map from the local curvature: creases are
            // concave (positive Laplacian), ridges convex.
            float h = SampleGrid(heights, grid, cell, extent, worldXZ);
            float hx = SampleGrid(heights, grid, cell, extent, worldXZ + new float2(cell, 0f));
            float hz = SampleGrid(heights, grid, cell, extent, worldXZ + new float2(0f, cell));
            float hxx = SampleGrid(heights, grid, cell, extent, worldXZ - new float2(cell, 0f));
            float hzz = SampleGrid(heights, grid, cell, extent, worldXZ - new float2(0f, cell));
            float laplacian = (hx + hxx + hz + hzz - 4f * h) / (cell * cell);
            float ridge = math.clamp(0.5f + laplacian * cell * 1.2f, 0f, 1f);
            return ridge;
        }

        private static float ShadowRay(float[] heights, int grid, float cell, float extent,
            float3 origin, float3 sun, float maxDistance)
        {
            float step = math.max(cell * 1.5f, 1f);
            float t = step;
            for (int i = 0; i < 64 && t < maxDistance; i++)
            {
                float3 p = origin + sun * t;
                float h = SampleGrid(heights, grid, cell, extent, new float2(p.x, p.z));
                if (p.y < h) return 0.25f;
                t += step;
            }
            return 1f;
        }

        #endregion

        #region shot

        private static bool RunShot(string[] args)
        {
            int width = GetInt(args, "--width", 1280);
            int height = GetInt(args, "--height", 720);
            string outPath = GetString(args, "--out", Path.Combine(System.Environment.CurrentDirectory, "artifacts", "terrain.png"));
            int fixedFrame = GetInt(args, "--fixed-frame", 2);

            RenderPipeline.DeterministicCapture = true;
            MathUtilities.Random.Seed(GetInt(args, "--seed", 12345));

            WorldManager.CreateDefaultWorld(makeCurrent: true);
            World world = WorldManager.CurrentWorld!;

            // Remove the default demo objects: the terrain capture should show only
            // the terrain.
            List<uint> remove = [];
            foreach (uint id in new List<uint>(world.entities))
            {
                if (world.HasComponent<SDFSphere>(id) || world.HasComponent<SDFMandelbulb>(id)
                    || world.HasComponent<SDFMengerSponge>(id) || world.HasComponent<SDFRoundedBox>(id)
                    || world.HasComponent<SDFTerrain>(id))
                    remove.Add(id);
            }
            foreach (uint id in remove) world.DestroyEntity(id);

            // Place the terrain.
            uint terrainEntity = world.CreateTransformEntity("Terrain");
            world.AddComponent(terrainEntity, new Transform { position = new float3(0f, 0f, 0f) });
            SDFTerrain terrain = MakeTerrain(args);
            world.AddComponent(terrainEntity, terrain);
            if (HasFlag(args, "--legacy-material"))
            {
                // Reproduces a scene from before terrain materials: the terrain only has
                // an SDFMaterial, so the engine falls back to the classic palette.
                world.AddComponent(terrainEntity, new SDFMaterial
                {
                    albedoColor = ParseColor(args, "--ground-color", ColorPalette.ForestGreen),
                    roughness = 1f,
                    metallic = 0f,
                    stepBias = 0.85f,
                });
            }
            else
            {
                world.AddComponent(terrainEntity, MakeTerrainMaterial(args));
            }
            if (!HasFlag(args, "--no-shadows"))
                world.AddComponent(terrainEntity, new Shadows { maxDistance = 500f, penumbraDistance = 90f });

            // Regression scene for refraction: a glass sphere between the camera and the
            // terrain. Whatever is seen through it (terrain, sky) must stay correct.
            if (HasFlag(args, "--glass"))
            {
                float glassExtent = terrain.infinite ? 1200f : terrain.size;
                float glassRadius = glassExtent * GetFloat(args, "--glass-radius", 0.16f);
                // Float the sphere above the surface so the transmitted rays cross the terrain
                // instead of starting inside it.
                TerrainDTO glassMeta = TerrainSystem.CreateMetadata(terrain, new float3(0f, 0f, 0f),
                    world.GetComponent<SDFTerrainMaterial>(terrainEntity));
                float4 glassGround = TerrainRendering.Heightmap(
                    new float2(glassExtent * 0.42f, glassExtent * 0.42f), glassMeta, out _, out _);
                AddGlassSphere(world, glassExtent,
                    glassGround.x + glassRadius * GetFloat(args, "--glass-clearance", 1.4f), glassRadius,
                    GetFloat(args, "--glass-roughness", 0.03f),
                    GetFloat(args, "--glass-absorption", 0.02f),
                    HasFlag(args, "--glass-box"),
                    GetFloat(args, "--glass-ior", 1.5f));
            }

            // Frame it like the reference renders: a 3/4 aerial view of the slab.
            float extent = terrain.infinite ? 1200f : terrain.size;
            foreach ((uint id, Transform transform, Camera camera) in world.QueryData<Transform, Camera>())
            {
                if (id == EditorCamera.EditorCameraId) continue;

                string position = GetString(args, "--pos", "");
                string look = GetString(args, "--look", "");
                float3 camPos = position.Length > 0
                    ? ParseVector(position, new float3(extent * 1.9f, extent * 1.25f, extent * 1.9f))
                    : new float3(extent * 1.9f, extent * 1.25f, extent * 1.9f);
                float3 target = look.Length > 0
                    ? ParseVector(look, new float3(0f, -terrain.height * 0.1f, 0f))
                    : new float3(0f, -terrain.height * 0.1f, 0f);
                float3 dir = math.normalize(target - camPos);
                float pitch = MathF.Asin(System.Math.Clamp(dir.y, -1f, 1f));
                float yaw = MathF.Atan2(-dir.x, -dir.z);

                transform.position = camPos;
                transform.rotation = new float3(pitch, yaw, 0f).EulerToQuaternion().Normalize();
                camera.fieldOfView = GetFloat(args, "--fov", terrain.infinite ? 50f : 42f);
                camera.nearClip = 0.5f;
                camera.farClip = 20000f;
                camera.maxRaySteps = 320;
                camera.maxShadowRaySteps = 256;
                camera.antiAliasing = Camera.AntiAliasingMode.None;
                break;
            }

            foreach ((uint _, Environment environment) in world.QueryData<Environment>())
            {
                environment.skyType = Environment.SkyType.Gradient;
                environment.bottomSkyColor = new float4(0.20f, 0.24f, 0.29f, 1f);
                environment.middleSkyColor = new float4(0.32f, 0.38f, 0.46f, 1f);
                environment.topSkyColor = new float4(0.25f, 0.32f, 0.43f, 1f);
                environment.skyIntensity = 1f;
                environment.ambientStrength = 0.44f;
                break;
            }

            foreach ((uint _, DirectionalLight light) in world.QueryData<DirectionalLight>())
            {
                light.intensity = 1.45f;
                break;
            }

            // Terrain captures default to the exact SDF path: the voxel clipmap is
            // a separate renderer with its own (longer) shader compile, and the
            // terrain feature is defined against the exact path.
            RenderPipeline.VoxelModeOverride = HasFlag(args, "--voxel") ? true : false;

            RenderPipeline pipeline = new();
            pipeline.BindCurrentWorld();
            // Create the device before the prewarm loop: the streamer bakes chunks on the GPU
            // whenever the pipeline has a context, and the prewarm runs before the first frame
            // would otherwise create it.
            pipeline.EnsureDevice();
            pipeline.CurrentDebugMode = (RenderPipeline.DebugMode)GetInt(args, "--debug-mode", 0);
            if (HasFlag(args, "--no-post"))
            {
                foreach ((uint _, Camera camera) in world.QueryData<Camera>())
                {
                    camera.enableDenoise = false;
                    camera.antiAliasing = Camera.AntiAliasingMode.None;
                    break;
                }
                foreach ((uint _, PostProcessing post) in world.QueryData<PostProcessing>())
                {
                    post.enableDepthOfField = false;
                    post.enableBlur = false;
                    post.enableBloom = false;
                    post.enableChromaticAberration = false;
                    post.enableVignette = false;
                    break;
                }
            }

            // Stream the quadtree to completion before capturing. Without this the
            // frame loop can outrun the background bakers (especially for a
            // deterministic capture, which does not wait on wall-clock time).
            if (terrain.infinite && !HasFlag(args, "--no-prewarm"))
            {
                TerrainSystem? terrainSystem = world.GetSystem<TerrainSystem>();
                if (terrainSystem != null)
                {
                    System.Diagnostics.Stopwatch prewarm = System.Diagnostics.Stopwatch.StartNew();
                    int lastLoaded = -1;
                    while (prewarm.Elapsed.TotalSeconds < 45.0)
                    {
                        terrainSystem.Render();
                        if (TerrainSystem.PendingChunkCount == 0 && TerrainSystem.LoadedChunkCount == lastLoaded) break;
                        lastLoaded = TerrainSystem.LoadedChunkCount;
                        System.Threading.Thread.Sleep(5);
                    }
                    Console.WriteLine($"prewarm: loaded={TerrainSystem.LoadedChunkCount} pending={TerrainSystem.PendingChunkCount} " +
                        $"gpuBaked={TerrainSystem.GpuStreamedChunkCount} cpuBaked={TerrainSystem.CpuStreamedChunkCount} " +
                        $"in {prewarm.Elapsed.TotalSeconds:F2}s");
                }
            }

            WarnIfShaderCacheCold();
            float4[]? pixels = pipeline.RenderFixedFrames(width, height, fixedFrame, 1.0 / 60.0);
            if (pixels is null) throw new InvalidOperationException("Render produced no pixels.");

            SavePng(outPath, width, height, pixels);

            int loaded = TerrainSystem.LoadedChunkCount;
            int pending = TerrainSystem.PendingChunkCount;
            if (HasFlag(args, "--diagnostics"))
            {
                SDFWorldDTO worldInfo = SDFRenderSystem.PreparedWorldDTO;
                Console.WriteLine($"  camera origin={worldInfo.cameraOrigin} forward={worldInfo.camForward} " +
                    $"up={worldInfo.camUp} far={worldInfo.farPlane} steps={worldInfo.maxRaySteps}");
                Console.WriteLine($"diagnostics: sdfObjects={SDFRenderSystem.PreparedSDFObjectsDTO.Length}, " +
                    $"terrains={TerrainSystem.AllTerrainMetadata?.Length}, texels={TerrainSystem.AllTerrainData?.Length}, " +
                    $"chunkInfo={TerrainSystem.AllTerrainChunkInfo?.Length}, " +
                    $"gpuStreamed={TerrainSystem.GpuStreamedChunkCount}, cpuStreamed={TerrainSystem.CpuStreamedChunkCount}");
                foreach (SDFObjectDTO obj in SDFRenderSystem.PreparedSDFObjectsDTO)
                    Console.WriteLine($"  obj type={obj.type} terrainIndex={obj.terrainDataIndex} pos={obj.position} scale={obj.parameters.x}");
                if (TerrainSystem.AllTerrainMetadata is { Length: > 0 } metas)
                {
                    TerrainDTO m0 = metas[0];
                    ProbeTerrainMetadata(m0);
                    Console.WriteLine($"  terrain meta: res={m0.resolution.x} stride={m0.chunkStride} levels={m0.levels} " +
                        $"chunkSize={m0.chunkSize} worldSpace={m0.worldSpace} bufferOffset={m0.bufferOffset} " +
                        $"infoOffset={m0.chunkInfoOffset} size={m0.size} pos={m0.position} " +
                        $"lodCenter={m0.lodCenter} cameraHeight={m0.worldMin.x}");
                }
                if (TerrainSystem.AllTerrainChunkInfo is { Length: > 0 } info0)
                    Console.WriteLine($"  chunk info[0]: {info0[0]}");
                if (TerrainSystem.AllTerrainData is { Length: > 0 } data0 && TerrainSystem.AllTerrainMetadata is { Length: > 0 } metas0
                    && TerrainSystem.AllTerrainChunkInfo is { Length: > 0 } info1)
                {
                    float hmin = float.MaxValue, hmax = float.MinValue;
                    for (int i = 0; i < math.min(data0.Length, 20000); i++)
                    {
                        hmin = math.min(hmin, data0[i].x);
                        hmax = math.max(hmax, data0[i].x);
                    }
                    float4 s0 = TerrainSampling.Sample(metas0[0], data0, info1, new float2(0f, 0f),
                        out int found0, out int level0);
                    Console.WriteLine($"  data: h=[{hmin:F1},{hmax:F1}] sample(0,0)=({s0.x:F2},{s0.y:F2},{s0.z:F2}) found={found0} level={level0}");
                    Console.WriteLine($"  object scaling={SDFRenderSystem.PreparedSDFObjectsDTO[0].scaling} rotation={SDFRenderSystem.PreparedSDFObjectsDTO[0].rotation}");
                    Console.WriteLine($"  curve: keys={terrain.heightCurve.Length}, " +
                        $"enabled={(TerrainSystem.TryGetTerrainMetadata(terrainEntity, out TerrainDTO liveMeta) ? liveMeta.terrainCurveEnabled : -1)}");
                }
            }
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "terrain shot: {0} ({1}x{2}, infinite={3}, erosion={4}, loadedChunks={5}, pendingChunks={6})",
                outPath, width, height, terrain.infinite, terrain.erosion, loaded, pending));
            RenderPipeline.DeterministicCapture = false;
            DivisionCLI.SetExitCode(0);
            return true;
        }

        /// <summary>
        /// Adds the refractive "glass sphere" regression object in front of the terrain.
        /// </summary>
        /// <param name="world">World to add it to</param>
        /// <param name="extent">Terrain half extent (world units)</param>
        /// <param name="centerY">World height of the sphere centre. It must sit above the
        /// surface: a sphere half buried in the terrain refracts into solid ground.</param>
        /// <param name="radius">Sphere radius</param>
        /// <param name="roughness">Glass roughness</param>
        /// <param name="absorption">Absorption alpha of the glass</param>
        /// <param name="addBox">Also place an opaque box behind the glass</param>
        /// <param name="ior">Glass index of refraction</param>
        /// <returns>The glass sphere entity id</returns>
        private static uint AddGlassSphere(World world, float extent, float centerY, float radius,
            float roughness, float absorption, bool addBox, float ior = 1.5f, bool thinBox = false,
            float3 absorbTint = default, int raySteps = 196, float3 slabSize = default)
        {
            float3 glassPosition = new float3(extent * 0.42f, centerY, extent * 0.42f);
            uint glassEntity = world.CreateTransformEntity("Glass Sphere");
            world.AddComponent(glassEntity, new Transform { position = glassPosition });
            if (thinBox)
            {
                // A large, thin glass slab: the common "window" case. Seen from above it
                // refracts almost nothing, so anything rippling in the transmitted image is
                // an artifact rather than refraction.
                world.AddComponent(glassEntity, new SDFBox
                {
                    size = math.length(slabSize) > 1e-3f
                        ? slabSize
                        : new float3(extent * 0.42f, extent * 0.004f, extent * 0.42f),
                });
            }
            else
            {
                world.AddComponent(glassEntity, new SDFSphere { radius = radius });
            }
            world.AddComponent(glassEntity, new SDFMaterial
            {
                albedoColor = new float4(0.90f, 0.94f, 0.98f, 1f),
                metallic = 0f,
                roughness = roughness,
                ior = ior,
                specular = 1f,
                reflectance = 1.5f,
            });
            world.AddComponent(glassEntity, new Shadows());
            world.AddComponent(glassEntity, new Reflections());
            world.AddComponent(glassEntity, new Refractions
            {
                absorptionColor = new float4(absorbTint.x, absorbTint.y, absorbTint.z, absorption),
                maxRaySteps = raySteps,
            });

            // Optional bright opaque box right behind the glass: separates "glass over any
            // opaque surface" from "glass over terrain" when debugging.
            if (addBox)
            {
                uint boxEntity = world.CreateTransformEntity("Opaque Box");
                world.AddComponent(boxEntity, new Transform
                {
                    position = glassPosition + new float3(extent * 0.08f, 0f, extent * 0.08f),
                });
                world.AddComponent(boxEntity, new SDFBox { size = new float3(extent * 0.09f) });
                world.AddComponent(boxEntity, new SDFMaterial
                {
                    albedoColor = new float4(0.95f, 0.25f, 0.15f, 1f),
                    metallic = 0f,
                    roughness = 0.6f,
                });
                world.AddComponent(boxEntity, new Shadows());
            }

            return glassEntity;
        }

        private static float3 ParseVector(string text, float3 fallback)
        {
            string[] parts = text.Split(',');
            if (parts.Length == 3 &&
                float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) &&
                float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y) &&
                float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
                return new float3(x, y, z);
            return fallback;
        }

        private static void WarnIfShaderCacheCold() => DivisionCLI.WarnIfShaderCacheCold();

        private static void SavePng(string path, int width, int height, float4[] pixels)
        {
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
            System.Runtime.InteropServices.Marshal.Copy(bytes, 0, bitmap.GetPixels(), bytes.Length);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData data = image.Encode(SKEncodedImageFormat.Png, 95);
            using FileStream stream = File.Create(path);
            data.SaveTo(stream);
        }

        #endregion

        #region terrain textures

        // Asset ids of the synthetic textures the terrain texture tests install.
        private const string GroundAlbedoId = "terrain/ground_albedo";
        private const string GroundNormalId = "terrain/ground_normal";
        private const string GroundRoughnessId = "terrain/ground_roughness";
        private const string CliffAlbedoId = "terrain/cliff_albedo";
        private const string CliffNormalId = "terrain/cliff_normal";
        private const string CliffRoughnessId = "terrain/cliff_roughness";
        private const string SnowAlbedoId = "terrain/snow_albedo";
        private const string SnowNormalId = "terrain/snow_normal";
        private const string SnowRoughnessId = "terrain/snow_roughness";

        /// <summary>
        /// Builds the terrain material for a capture from the command line. The
        /// <c>--textures</c> mode selects what the layers are textured with:
        /// <c>procedural</c> (default, generated seamless textures), <c>none</c> (colors
        /// only) or <c>flat</c> (single-color textures matching the tints).
        /// </summary>
        private static SDFTerrainMaterial MakeTerrainMaterial(string[] args)
        {
            SDFTerrainMaterial material = new SDFTerrainMaterial
            {
                groundColor = ParseColor(args, "--ground-color", new float4(0.20f, 0.34f, 0.12f, 1f)),
                cliffColor = ParseColor(args, "--cliff-color", new float4(0.30f, 0.30f, 0.31f, 1f)),
                snowColor = ParseColor(args, "--snow-color", new float4(0.93f, 0.95f, 0.98f, 1f)),
                groundTiling = GetFloat(args, "--ground-tiling", 12f),
                cliffTiling = GetFloat(args, "--cliff-tiling", 9f),
                snowTiling = GetFloat(args, "--snow-tiling", 7f),
                groundRoughness = GetFloat(args, "--ground-roughness", 0.92f),
                cliffRoughness = GetFloat(args, "--cliff-roughness", 0.85f),
                snowRoughness = GetFloat(args, "--snow-roughness", 0.45f),
                groundNormalStrength = GetFloat(args, "--ground-normal-strength", 1f),
                cliffNormalStrength = GetFloat(args, "--cliff-normal-strength", 1f),
                snowNormalStrength = GetFloat(args, "--snow-normal-strength", 0.8f),
                cliffStart = GetFloat(args, "--cliff-start", 0.15f),
                cliffEnd = GetFloat(args, "--cliff-end", 0.40f),
                snowStart = GetFloat(args, "--snow-start", 0.62f),
                snowEnd = GetFloat(args, "--snow-end", 0.82f),
                snowOnCliff = GetFloat(args, "--snow-on-cliff", 0.25f),
                snowSlopeStart = GetFloat(args, "--snow-slope-start", 0.45f),
                macroVariation = GetFloat(args, "--macro-variation", 0.3f),
                macroScale = GetFloat(args, "--macro-scale", 140f),
                grassEnabled = HasFlag(args, "--grass"),
                grassSpacing = GetFloat(args, "--grass-spacing", 0.22f),
                grassHeight = GetFloat(args, "--grass-height", 0.9f),
                grassBladeWidth = GetFloat(args, "--grass-width", 0.05f),
                grassBladeThickness = GetFloat(args, "--grass-thickness", 0.005f),
                grassRadius = GetFloat(args, "--grass-radius", 45f),
                grassHeightVariation = GetFloat(args, "--grass-height-variation", 0.9f),
                grassHeightScale = GetFloat(args, "--grass-height-scale", 12f),
            };

            float materialCurvePower = GetFloat(args, "--grass-curve-power", 1f);
            if (math.abs(materialCurvePower - 1f) > 1e-4f)
                material.grassHeightCurve = TerrainCurves.Power(materialCurvePower);

            string mode = GetString(args, "--textures", "procedural").ToLowerInvariant();
            switch (mode)
            {
                case "none":
                    TextureSystem.ClearTestTextures();
                    break;
                case "flat":
                    InstallFlatTerrainTextures(new float3(0.20f, 0.34f, 0.12f), new float3(0.30f, 0.30f, 0.31f),
                        new float3(0.93f, 0.95f, 0.98f));
                    AssignTerrainMaps(material, normalMaps: false, roughnessMaps: false);
                    break;
                case "procedural":
                    InstallProceduralTerrainTextures();
                    AssignTerrainMaps(material,
                        normalMaps: !HasFlag(args, "--no-normal-maps"),
                        roughnessMaps: !HasFlag(args, "--no-roughness-maps"));
                    break;
                default:
                    throw new ArgumentException(
                        $"--textures must be procedural, flat or none (got '{mode}').");
            }

            return material;
        }

        private static float4 ParseColor(string[] args, string name, float4 fallback)
        {
            string text = GetString(args, name, "");
            if (string.IsNullOrWhiteSpace(text)) return fallback;
            string[] parts = text.Split(',');
            if (parts.Length < 3) return fallback;
            if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float r) ||
                !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float g) ||
                !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float b))
                return fallback;
            float a = 1f;
            if (parts.Length > 3)
                float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out a);
            return new float4(r, g, b, a);
        }

        /// <summary>
        /// Installs the nine procedural terrain textures (albedo, normal and roughness for
        /// the ground, cliff and snow layers) with full mip chains.
        /// </summary>
        private static void InstallProceduralTerrainTextures()
        {
            const int size = TerrainTextureLab.Size;
            TextureSystem.ClearTestTextures();
            TextureSystem.InstallTestTextures(
            [
                (GroundAlbedoId, TerrainTextureLab.GroundAlbedo(size), size, size, 0),
                (GroundNormalId, TerrainTextureLab.GroundNormal(size), size, size, 0),
                (GroundRoughnessId, TerrainTextureLab.GroundRoughness(size), size, size, 0),
                (CliffAlbedoId, TerrainTextureLab.CliffAlbedo(size), size, size, 0),
                (CliffNormalId, TerrainTextureLab.CliffNormal(size), size, size, 0),
                (CliffRoughnessId, TerrainTextureLab.CliffRoughness(size), size, size, 0),
                (SnowAlbedoId, TerrainTextureLab.SnowAlbedo(size), size, size, 0),
                (SnowNormalId, TerrainTextureLab.SnowNormal(size), size, size, 0),
                (SnowRoughnessId, TerrainTextureLab.SnowRoughness(size), size, size, 0),
            ], generateMips: true);
        }

        /// <summary>
        /// Installs flat single-color layer textures. A flat texture is worth testing with
        /// because it must render exactly like the tint fallback, which proves the texture
        /// path and the color path agree.
        /// </summary>
        private static void InstallFlatTerrainTextures(float3 ground, float3 cliff, float3 snow,
            float groundRoughness = 0.2f, float cliffRoughness = 0.35f, float snowRoughness = 0.9f)
        {
            const int size = 16;
            float3 neutralNormal = new float3(0.5f, 0.5f, 1f);
            TextureSystem.ClearTestTextures();
            TextureSystem.InstallTestTextures(
            [
                (GroundAlbedoId, TerrainTextureLab.Flat(ground, size), size, size, 0),
                (GroundNormalId, TerrainTextureLab.Flat(neutralNormal, size), size, size, 0),
                (GroundRoughnessId, TerrainTextureLab.FlatScalar(groundRoughness, size), size, size, 0),
                (CliffAlbedoId, TerrainTextureLab.Flat(cliff, size), size, size, 0),
                (CliffNormalId, TerrainTextureLab.Flat(neutralNormal, size), size, size, 0),
                (CliffRoughnessId, TerrainTextureLab.FlatScalar(cliffRoughness, size), size, size, 0),
                (SnowAlbedoId, TerrainTextureLab.Flat(snow, size), size, size, 0),
                (SnowNormalId, TerrainTextureLab.Flat(neutralNormal, size), size, size, 0),
                (SnowRoughnessId, TerrainTextureLab.FlatScalar(snowRoughness, size), size, size, 0),
            ], generateMips: true);
        }

        /// <summary>Points a terrain material at the synthetic layer textures.</summary>
        private static void AssignTerrainMaps(SDFTerrainMaterial material, bool normalMaps, bool roughnessMaps)
        {
            material.groundAlbedoMap = new AssetRef<TextureAsset>(GroundAlbedoId);
            material.cliffAlbedoMap = new AssetRef<TextureAsset>(CliffAlbedoId);
            material.snowAlbedoMap = new AssetRef<TextureAsset>(SnowAlbedoId);

            material.groundNormalMap = normalMaps ? new AssetRef<TextureAsset>(GroundNormalId) : default;
            material.cliffNormalMap = normalMaps ? new AssetRef<TextureAsset>(CliffNormalId) : default;
            material.snowNormalMap = normalMaps ? new AssetRef<TextureAsset>(SnowNormalId) : default;

            material.groundRoughnessMap = roughnessMaps ? new AssetRef<TextureAsset>(GroundRoughnessId) : default;
            material.cliffRoughnessMap = roughnessMaps ? new AssetRef<TextureAsset>(CliffRoughnessId) : default;
            material.snowRoughnessMap = roughnessMaps ? new AssetRef<TextureAsset>(SnowRoughnessId) : default;
        }

        /// <summary>
        /// A terrain capture scene: one fixed terrain with a terrain material, framed by the
        /// world's camera, plus the helpers the checks need to re-render variants.
        /// </summary>
        private sealed class TerrainScene : IDisposable
        {
            public World World = null!;
            public RenderPipeline Pipeline = null!;
            public SDFTerrain Terrain = null!;
            public SDFTerrainMaterial Material = null!;
            public Transform CameraTransform = null!;
            public Camera Camera = null!;
            public int Width;
            public int Height;

            private float3 initialCameraPosition;
            private float4 initialCameraRotation = Quaternion.Identity;
            private float initialFieldOfView;

            /// <summary>Renders the scene and returns the colour buffer.</summary>
            /// <param name="debugMode">Pipeline debug view (0 = shaded)</param>
            /// <param name="frames">Frames to advance before reading back</param>
            /// <remarks>The pipeline reuses one colour buffer, so the pixels are copied
            /// before they can be overwritten by the next render.</remarks>
            public float4[] Render(int debugMode = 0, int frames = 3)
            {
                Pipeline.CurrentDebugMode = (RenderPipeline.DebugMode)debugMode;
                float4[]? pixels = Pipeline.RenderFixedFrames(Width, Height, frames, 1.0 / 60.0);
                if (pixels is null) throw new InvalidOperationException("Render produced no pixels.");
                return [.. pixels];
            }

            /// <summary>Remembers the capture camera so a test can restore it.</summary>
            public void CaptureCamera()
            {
                initialCameraPosition = CameraTransform.position;
                initialCameraRotation = CameraTransform.rotation;
                initialFieldOfView = Camera.fieldOfView;
            }

            /// <summary>Restores the capture camera saved by <see cref="CaptureCamera"/>.</summary>
            public void ResetCamera()
            {
                CameraTransform.position = initialCameraPosition;
                CameraTransform.rotation = initialCameraRotation;
                Camera.fieldOfView = initialFieldOfView;
            }

            /// <summary>Points the camera at a target, using the engine's Euler convention.</summary>
            public void SetCamera(float3 position, float3 target, float fieldOfView)
            {
                float3 dir = math.normalize(target - position);
                float pitch = MathF.Asin(System.Math.Clamp(dir.y, -1f, 1f));
                float yaw = MathF.Atan2(-dir.x, -dir.z);
                CameraTransform.position = position;
                CameraTransform.rotation = new float3(pitch, yaw, 0f).EulerToQuaternion().Normalize();
                Camera.fieldOfView = fieldOfView;
            }

            /// <summary>Points the camera straight down from <paramref name="height"/>.</summary>
            public void SetTopDownCamera(float height, float fieldOfView)
            {
                CameraTransform.position = new float3(0f, height, 0f);
                CameraTransform.rotation = new float3(-(float)System.Math.PI * 0.5f, 0f, 0f).EulerToQuaternion().Normalize();
                Camera.fieldOfView = fieldOfView;
            }

            /// <summary>
            /// Places the camera just above a terrain shoulder looking across the surface.
            /// One screen pixel then covers only a few centimetres in the near field, which
            /// is where texture and normal-map detail actually shows up. Points above
            /// <paramref name="maxAltitude"/> are skipped so the camera sits below the snow
            /// line and sees ground, rock and distant snow rather than only a white peak.
            /// </summary>
            public void SetSurfaceCamera(TerrainDTO meta, float eyeHeight, float lookDistance,
                float fieldOfView, float maxAltitude = 0.55f)
            {
                float best = float.MinValue;
                float3 bestPoint = new float3(0f);
                for (int z = -16; z <= 16; z++)
                {
                    for (int x = -16; x <= 16; x++)
                    {
                        float wx = x / 16f * meta.size * 0.8f;
                        float wz = z / 16f * meta.size * 0.8f;
                        float4 sample = TerrainRendering.Heightmap(new float2(wx, wz), meta, out _, out _);
                        float altitude = TerrainRendering.TerrainAltitude(sample.x, meta.heightScale);
                        if (altitude > maxAltitude) continue;
                        if (sample.x > best)
                        {
                            best = sample.x;
                            bestPoint = new float3(wx, sample.x, wz);
                        }
                    }
                }

                float3 eye = bestPoint + new float3(0f, eyeHeight, 0f);
                float3 target = bestPoint + new float3(lookDistance * 0.7f, -lookDistance * 0.15f, lookDistance * 0.7f);
                SetCamera(eye, target, fieldOfView);
            }

            /// <summary>
            /// Places the camera on the flattest high ground it can find, looking across the
            /// surface. The grass checks need a flat patch: the layer masks remove the grass
            /// from cliffs and snow, and <see cref="SetSurfaceCamera"/> deliberately picks the
            /// highest ridge, which is the steepest place on the terrain.
            /// </summary>
            public void SetGrassCamera(TerrainDTO meta, float eyeHeight, float lookDistance,
                float fieldOfView)
            {
                float bestScore = float.MinValue;
                float3 bestPoint = new float3(0f);
                float bestFlatness = 0f;

                for (int z = -28; z <= 28; z++)
                {
                    for (int x = -28; x <= 28; x++)
                    {
                        float wx = x / 28f * meta.size * 0.8f;
                        float wz = z / 28f * meta.size * 0.8f;
                        float4 sample = TerrainRendering.Heightmap(new float2(wx, wz), meta, out _, out _);
                        float slope = math.length(new float2(sample.y, sample.z));
                        float normalY = 1f / math.sqrt(1f + slope * slope);
                        float altitude = TerrainRendering.TerrainAltitude(sample.x, meta.heightScale);
                        if (altitude > 0.5f) continue;

                        // Flatness dominates; height breaks ties so the camera overlooks the
                        // field instead of sitting in a hollow.
                        float score = normalY + 0.02f * sample.x / math.max(meta.heightScale, 1f);
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestFlatness = normalY;
                            bestPoint = new float3(wx, sample.x, wz);
                        }
                    }
                }

                float3 eye = bestPoint + new float3(0f, eyeHeight, 0f);
                float3 target = bestPoint
                    + new float3(lookDistance * 0.6f, -lookDistance * 0.08f, lookDistance * 0.6f);
                SetCamera(eye, target, fieldOfView);
                Console.WriteLine($"        grass camera at flatness {bestFlatness:F3} " +
                    $"(normal.y), ground height {bestPoint.y:F2}");
            }

            /// <summary>
            /// Places the camera in front of the steepest face the terrain has, looking at it.
            /// Used by the grass placement check: a flat patch has no cliffs, so the cliff
            /// mask has to be tested where there actually are cliffs.
            /// </summary>
            public void SetCliffCamera(TerrainDTO meta, float eyeHeight, float distance, float fieldOfView)
            {
                float steepest = 1f;
                float3 cliffPoint = new float3(0f);
                for (int z = -28; z <= 28; z++)
                {
                    for (int x = -28; x <= 28; x++)
                    {
                        float wx = x / 28f * meta.size * 0.8f;
                        float wz = z / 28f * meta.size * 0.8f;
                        float4 sample = TerrainRendering.Heightmap(new float2(wx, wz), meta, out _, out _);
                        float slope = math.length(new float2(sample.y, sample.z));
                        float normalY = 1f / math.sqrt(1f + slope * slope);
                        if (normalY < steepest)
                        {
                            steepest = normalY;
                            cliffPoint = new float3(wx, sample.x, wz);
                        }
                    }
                }

                float3 eyeOffset = new float3(distance, 0f, distance);
                float4 eyeGround = TerrainRendering.Heightmap(
                    new float2(cliffPoint.x + eyeOffset.x, cliffPoint.z + eyeOffset.z), meta, out _, out _);
                float3 eye = new float3(cliffPoint.x + eyeOffset.x,
                    math.max(eyeGround.x, cliffPoint.y) + eyeHeight, cliffPoint.z + eyeOffset.z);
                SetCamera(eye, cliffPoint + new float3(0f, eyeHeight * 0.5f, 0f), fieldOfView);
                Console.WriteLine($"        cliff camera at steepness {1f - steepest:F3} " +
                    $"(1 - normal.y), looking at ({cliffPoint.x:F0},{cliffPoint.y:F1},{cliffPoint.z:F0})");
            }

            public void Dispose()
            {
                WorldManager.ClearAllWorlds();
                RenderPipeline.DeterministicCapture = false;
                RenderPipeline.ForceCenteredSampling = false;
                RenderPipeline.SampleCountOverride = null;
                RenderPipeline.VoxelModeOverride = null;
                TextureSystem.ClearTestTextures();
            }
        }

        /// <summary>
        /// Builds the deterministic terrain capture scene used by the texture checks.
        /// </summary>
        private static TerrainScene CreateTerrainScene(string[] args, int width, int height)
        {
            RenderPipeline.DeterministicCapture = true;
            RenderPipeline.ForceCenteredSampling = true;
            RenderPipeline.SampleCountOverride = GetInt(args, "--spp", 1);
            RenderPipeline.VoxelModeOverride = HasFlag(args, "--voxel");
            RenderPipeline.VoxelResolutionOverride = GetInt(args, "--voxel-resolution", 96);
            // Debug hook: 1 = reflection channel, 2 = refraction channel, 3 = base shading.
            int denoiseChannel = GetInt(args, "--denoise-channel", 0);
            if (denoiseChannel > 0) RenderPipeline.DenoiseChannelDebug = denoiseChannel;
            MathUtilities.Random.Seed(GetInt(args, "--seed", 12345));

            WorldManager.CreateDefaultWorld(makeCurrent: true);
            World world = WorldManager.CurrentWorld!;

            // Keep only what frames the terrain: camera, environment, sun and post setup.
            List<uint> remove = [];
            foreach (uint id in new List<uint>(world.entities))
            {
                if (world.HasComponent<Camera>(id) || world.HasComponent<Environment>(id) ||
                    world.HasComponent<DirectionalLight>(id) || world.HasComponent<PostProcessing>(id))
                    continue;
                remove.Add(id);
            }
            foreach (uint id in remove) world.DestroyEntity(id);

            uint terrainEntity = world.CreateTransformEntity("Terrain");
            world.AddComponent(terrainEntity, new Transform { position = new float3(0f, 0f, 0f) });
            SDFTerrain terrain = MakeTerrain(args);
            world.AddComponent(terrainEntity, terrain);
            SDFTerrainMaterial material = new SDFTerrainMaterial();
            world.AddComponent(terrainEntity, material);
            world.AddComponent(terrainEntity, new Shadows { maxDistance = 500f, penumbraDistance = 90f });

            TerrainScene scene = new()
            {
                World = world,
                Terrain = terrain,
                Material = material,
                Width = width,
                Height = height,
            };

            // Frame it like the reference captures: a 3/4 aerial view of the slab.
            float extent = terrain.infinite ? 1200f : terrain.size;
            foreach ((uint id, Transform transform, Camera camera) in world.QueryData<Transform, Camera>())
            {
                if (id == EditorCamera.EditorCameraId) continue;

                float3 camPos = new float3(extent * 1.9f, extent * 1.25f, extent * 1.9f);
                float3 target = new float3(0f, -terrain.height * 0.1f, 0f);
                string position = GetString(args, "--pos", "");
                string look = GetString(args, "--look", "");
                if (position.Length > 0) camPos = ParseVector(position, camPos);
                if (look.Length > 0) target = ParseVector(look, target);

                float3 dir = math.normalize(target - camPos);
                float pitch = MathF.Asin(System.Math.Clamp(dir.y, -1f, 1f));
                float yaw = MathF.Atan2(-dir.x, -dir.z);

                transform.position = camPos;
                transform.rotation = new float3(pitch, yaw, 0f).EulerToQuaternion().Normalize();
                camera.fieldOfView = GetFloat(args, "--fov", terrain.infinite ? 50f : 42f);
                camera.nearClip = 0.5f;
                camera.farClip = 20000f;
                camera.maxRaySteps = 320;
                camera.maxShadowRaySteps = 256;
                camera.antiAliasing = Camera.AntiAliasingMode.None;
                camera.enableDenoise = false;
                scene.CameraTransform = transform;
                scene.Camera = camera;
                break;
            }

            foreach ((uint _, Environment environment) in world.QueryData<Environment>())
            {
                environment.skyType = Environment.SkyType.Gradient;
                environment.bottomSkyColor = new float4(0.20f, 0.24f, 0.29f, 1f);
                environment.middleSkyColor = new float4(0.32f, 0.38f, 0.46f, 1f);
                environment.topSkyColor = new float4(0.25f, 0.32f, 0.43f, 1f);
                environment.skyIntensity = 1f;
                environment.ambientStrength = 0.44f;
                break;
            }

            foreach ((uint _, Transform sunTransform, DirectionalLight light) in
                world.QueryData<Transform, DirectionalLight>())
            {
                light.intensity = 1.45f;
                // Test hook for the colored-shadow scene: author the sun in degrees, the
                // same convention as the editor's Transform.
                string sunRotation = GetString(args, "--sun-rotation", "");
                if (sunRotation.Length > 0)
                {
                    float3 degrees = ParseVector(sunRotation, new float3(140f, -70f, 0f));
                    const float DEG2RAD = MathF.PI / 180f;
                    sunTransform.rotation = new float3(degrees.x * DEG2RAD, degrees.y * DEG2RAD,
                        degrees.z * DEG2RAD).EulerToQuaternion();
                }
                break;
            }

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

            RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld())
                throw new InvalidOperationException("Failed to bind the terrain texture world.");
            scene.Pipeline = pipeline;
            scene.CaptureCamera();

            WarnIfShaderCacheCold();
            return scene;
        }

        /// <summary>
        /// <c>terrain textures</c>: renders the terrain with each layer textured and verifies
        /// numerically that the layers land where they should, that the textures reach the
        /// shading, and that the tiling and normal maps work.
        /// </summary>
        private static bool RunTextures(string[] args)
        {
            int width = GetInt(args, "--width", 640);
            int height = GetInt(args, "--height", 360);
            string outputDirectory = GetString(args, "--out",
                Path.Combine(System.Environment.CurrentDirectory, "artifacts", "terrain-textures"));
            Directory.CreateDirectory(outputDirectory);

            int passed = 0, failed = 0;
            void Gate(string name, Func<(bool Pass, string Detail)> check)
            {
                string detail = "";
                try
                {
                    (bool pass, string text) = check();
                    detail = text;
                    if (pass) { passed++; Console.WriteLine($"  PASS  {name}"); }
                    else { failed++; Console.WriteLine($"  FAIL  {name}"); }
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.WriteLine($"  FAIL  {name} ({ex.GetType().Name}: {ex.Message})");
                    Console.WriteLine(ex.StackTrace);
                }
                if (detail.Length > 0) Console.WriteLine($"        {detail}");
            }

            Console.WriteLine("Terrain texture checks");

            float4[]? weightsImage = null;
            float4[]? masksImage = null;
            float4[]? roughnessImage = null;
            float4[]? shadedImage = null;
            float4[]? tintImage = null;
            float4[]? flatNormalImage = null;
            float4[]? noNormalImage = null;

            TerrainScene scene = CreateTerrainScene(args, width, height);
            try
            {
                SDFTerrainMaterial material = scene.Material;

                // ------------------------------------------------------------------
                // Phase 1: flat layer colors with distinct hues, plus flat roughness
                // maps whose values differ from the layer scalars, so the images can
                // prove which texture each layer samples.
                // ------------------------------------------------------------------
                InstallFlatTerrainTextures(new float3(1f, 0f, 0f), new float3(0f, 0f, 1f), new float3(1f, 1f, 1f),
                    groundRoughness: 0.2f, cliffRoughness: 0.35f, snowRoughness: 0.9f);

                AssignTerrainMaps(material, normalMaps: false, roughnessMaps: true);
                material.groundColor = new float4(1f, 0f, 0f, 1f);
                material.cliffColor = new float4(0f, 0f, 1f, 1f);
                material.snowColor = new float4(1f, 1f, 1f, 1f);
                material.groundRoughness = 0.95f;
                material.cliffRoughness = 0.95f;
                material.snowRoughness = 0.95f;
                material.cliffStart = 0.28f;
                material.cliffEnd = 0.60f;
                material.snowStart = 0.45f;
                material.snowEnd = 0.70f;
                material.macroVariation = 0.25f;

                weightsImage = scene.Render(14);
                masksImage = scene.Render(15);
                roughnessImage = scene.Render(11);
                shadedImage = scene.Render(0);

                SavePng(Path.Combine(outputDirectory, "layers_weights.png"), width, height, weightsImage);
                SavePng(Path.Combine(outputDirectory, "layers_masks.png"), width, height, masksImage);
                SavePng(Path.Combine(outputDirectory, "layers_roughness.png"), width, height, roughnessImage);
                SavePng(Path.Combine(outputDirectory, "layers_flat_colors.png"), width, height, shadedImage);

                float4[] weights = weightsImage;
                float4[] masks = masksImage;
                float4[] roughness = roughnessImage;

                Gate("Layer weights reach the GPU and stay normalized", () =>
                {
                    int terrain = 0, badSum = 0;
                    for (int i = 0; i < weights.Length; i++)
                    {
                        float sum = weights[i].x + weights[i].y + weights[i].z;
                        if (sum < 0.25f) continue;
                        terrain++;
                        if (math.abs(sum - 1f) > 0.02f) badSum++;
                    }
                    float fraction = terrain / (float)(width * height);
                    return (fraction > 0.05f && badSum == 0,
                        $"terrain={terrain}px ({fraction:P1}), non-normalized={badSum}");
                });

                Gate("Cliff layer follows surface steepness", () =>
                {
                    double steepSum = 0, flatSum = 0;
                    int steepCount = 0, flatCount = 0;
                    for (int i = 0; i < weights.Length; i++)
                    {
                        float4 m = masks[i];
                        if (m.x + m.y + m.z <= 0f) continue;
                        if (m.x > 0.45f) { steepSum += weights[i].y; steepCount++; }
                        else if (m.x < 0.12f) { flatSum += weights[i].y; flatCount++; }
                    }
                    double steep = steepCount > 0 ? steepSum / steepCount : 0;
                    double flat = flatCount > 0 ? flatSum / flatCount : 1;
                    return (steepCount > 100 && flatCount > 100 && steep > 0.5 && flat < 0.15,
                        $"mean cliff weight: steep={steep:F3} ({steepCount}px), flat={flat:F3} ({flatCount}px)");
                });

                Gate("Snow layer follows altitude and avoids cliffs", () =>
                {
                    double highFlatSum = 0, lowSum = 0, highSteepSum = 0;
                    int highFlatCount = 0, lowCount = 0, highSteepCount = 0;
                    float maxAltitude = 0f;
                    for (int i = 0; i < weights.Length; i++)
                    {
                        float4 m = masks[i];
                        if (m.x + m.y + m.z <= 0f) continue;
                        float altitude = m.y;
                        float normalY = m.z;
                        maxAltitude = math.max(maxAltitude, altitude);
                        if (altitude > 0.75f && normalY > 0.9f) { highFlatSum += weights[i].z; highFlatCount++; }
                        if (altitude > 0.75f && normalY < 0.55f) { highSteepSum += weights[i].z; highSteepCount++; }
                        if (altitude < 0.3f) { lowSum += weights[i].z; lowCount++; }
                    }
                    double highFlat = highFlatCount > 0 ? highFlatSum / highFlatCount : 0;
                    double highSteep = highSteepCount > 0 ? highSteepSum / highSteepCount : 0;
                    double low = lowCount > 0 ? lowSum / lowCount : 1;
                    return (highFlatCount > 50 && lowCount > 100 && highFlat > 0.5 && low < 0.02
                        && highSteep < highFlat,
                        $"mean snow weight: high+flat={highFlat:F3} ({highFlatCount}px), " +
                        $"high+steep={highSteep:F3} ({highSteepCount}px), low={low:F3} ({lowCount}px), " +
                        $"max altitude={maxAltitude:F2}");
                });

                Gate("Each layer samples its own albedo texture", () =>
                {
                    double groundRed = 0, groundBlue = 0;
                    double cliffRed = 0, cliffBlue = 0;
                    int groundCount = 0, cliffCount = 0;
                    for (int i = 0; i < weights.Length; i++)
                    {
                        float4 w = weights[i];
                        float4 p = shadedImage![i];
                        if (w.x > 0.95f) { groundRed += p.x; groundBlue += p.z; groundCount++; }
                        if (w.y > 0.7f) { cliffRed += p.x; cliffBlue += p.z; cliffCount++; }
                    }
                    double groundRatio = groundBlue > 1e-6 ? groundRed / groundBlue : 0;
                    double cliffRatio = cliffBlue > 1e-6 ? cliffRed / cliffBlue : 99;
                    return (groundCount > 100 && cliffCount > 100 && groundRatio > 1.5 && cliffRatio < 0.66,
                        $"ground layer red/blue={groundRatio:F2} ({groundCount}px), " +
                        $"cliff layer red/blue={cliffRatio:F2} ({cliffCount}px)");
                });

                Gate("Roughness maps override the scalar layer roughness", () =>
                {
                    double groundSum = 0, cliffSum = 0, snowSum = 0;
                    int groundCount = 0, cliffCount = 0, snowCount = 0;
                    for (int i = 0; i < weights.Length; i++)
                    {
                        float4 w = weights[i];
                        float value = roughness[i].x;
                        if (w.x > 0.97f) { groundSum += value; groundCount++; }
                        if (w.y > 0.95f) { cliffSum += value; cliffCount++; }
                        if (w.z > 0.95f) { snowSum += value; snowCount++; }
                    }
                    double ground = groundCount > 0 ? groundSum / groundCount : -1;
                    double cliff = cliffCount > 0 ? cliffSum / cliffCount : -1;
                    double snow = snowCount > 0 ? snowSum / snowCount : -1;
                    return (groundCount > 50 && math.abs(ground - 0.2) < 0.1
                        && cliffCount > 50 && math.abs(cliff - 0.35) < 0.1
                        && snowCount > 50 && math.abs(snow - 0.9) < 0.1,
                        $"mean roughness (map): ground={ground:F3} ({groundCount}px), " +
                        $"cliff={cliff:F3} ({cliffCount}px), snow={snow:F3} ({snowCount}px) " +
                        "(scalars were 0.95)");
                });

                // ------------------------------------------------------------------
                // Phase 2: the same flat colors as the tints, once through textures and
                // once through the tint fallback. Both must render the same.
                // ------------------------------------------------------------------
                tintImage = scene.Render(0);
                material.groundAlbedoMap = default;
                material.cliffAlbedoMap = default;
                material.snowAlbedoMap = default;
                material.groundRoughnessMap = default;
                material.cliffRoughnessMap = default;
                material.snowRoughnessMap = default;
                material.groundRoughness = 0.2f;
                material.cliffRoughness = 0.35f;
                material.snowRoughness = 0.9f;
                float4[] untexturedImage = scene.Render(0);
                SavePng(Path.Combine(outputDirectory, "layers_tint_fallback.png"), width, height, untexturedImage);

                Gate("Flat textures render like the tint fallback", () =>
                {
                    double sum = 0;
                    float max = 0f;
                    int count = 0;
                    for (int i = 0; i < tintImage!.Length; i++)
                    {
                        float4 a = tintImage[i];
                        float4 b = untexturedImage[i];
                        float diff = math.max(math.abs(a.x - b.x),
                            math.max(math.abs(a.y - b.y), math.abs(a.z - b.z)));
                        sum += diff;
                        max = math.max(max, diff);
                        count++;
                    }
                    double mean = count > 0 ? sum / count : 1;
                    return (mean < 0.004 && max < 0.05,
                        $"mean difference={mean:E2}, max={max:E3} (textures vs tints)");
                });

                // ------------------------------------------------------------------
                // Phase 3: tiling. A bar pattern on the ground layer turns the world-space
                // UV mapping into a measurable stripe count from straight above.
                // ------------------------------------------------------------------
                InstallBarTerrainTextures(bars: 4);
                AssignTerrainMaps(material, normalMaps: false, roughnessMaps: false);
                material.groundTiling = 40f;
                material.groundColor = new float4(1f, 0f, 0f, 1f);
                material.cliffColor = new float4(1f, 0f, 0f, 1f);
                material.snowColor = new float4(1f, 0f, 0f, 1f);
                material.cliffStart = 1f;
                material.cliffEnd = 1f;
                material.snowStart = 0.999f;
                material.snowEnd = 1f;
                scene.Terrain.height = 8f;
                scene.SetTopDownCamera(300f, 30f);

                float4[] bars40 = scene.Render(0);
                SavePng(Path.Combine(outputDirectory, "tiling_40.png"), width, height, bars40);
                int transitions40 = CountStripes(bars40, width, height);

                material.groundTiling = 20f;
                float4[] bars20 = scene.Render(0);
                SavePng(Path.Combine(outputDirectory, "tiling_20.png"), width, height, bars20);
                int transitions20 = CountStripes(bars20, width, height);

                Gate("Ground texture tiling maps world space correctly", () =>
                {
                    // Halving the tiling must double the number of texture repeats.
                    double ratio = transitions40 > 0 ? transitions20 / (double)transitions40 : 0;
                    return (transitions40 >= 8 && math.abs(ratio - 2.0) < 0.3,
                        $"stripes: tiling 40 -> {transitions40}, tiling 20 -> {transitions20} (ratio {ratio:F2}, expected 2)");
                });

                // ------------------------------------------------------------------
                // Phase 4: the real procedural textures, rendered from the capture
                // camera and from just above the ground (where texel- and normal-map
                // detail is actually resolvable) for visual inspection.
                // ------------------------------------------------------------------
                InstallProceduralTerrainTextures();
                AssignTerrainMaps(material, normalMaps: true, roughnessMaps: true);
                material.groundColor = new float4(0.20f, 0.34f, 0.12f, 1f);
                material.cliffColor = new float4(0.30f, 0.30f, 0.31f, 1f);
                material.snowColor = new float4(0.93f, 0.95f, 0.98f, 1f);
                material.groundRoughness = 0.92f;
                material.cliffRoughness = 0.85f;
                material.snowRoughness = 0.45f;
                material.groundTiling = 12f;
                material.cliffTiling = 9f;
                material.snowTiling = 7f;
                material.cliffStart = 0.15f;
                material.cliffEnd = 0.40f;
                material.snowStart = 0.62f;
                material.snowEnd = 0.82f;
                material.groundNormalStrength = 1f;
                material.cliffNormalStrength = 1f;
                material.snowNormalStrength = 0.8f;
                material.macroVariation = 0.3f;
                scene.Terrain.height = GetFloat(args, "--terrain-height", 90f);
                scene.ResetCamera();

                float4[] aerialImage = scene.Render(0);
                SavePng(Path.Combine(outputDirectory, "procedural_aerial.png"), width, height, aerialImage);

                // Ground-level camera: sits a few metres above the highest ridge so one
                // screen pixel covers centimetres, which is where texture detail lives.
                TerrainDTO shotMeta = TerrainSystem.CreateMetadata(scene.Terrain, new float3(0f, 0f, 0f), material);
                scene.SetSurfaceCamera(shotMeta, GetFloat(args, "--closeup-height", 3f),
                    GetFloat(args, "--closeup-distance", 26f), GetFloat(args, "--closeup-fov", 55f));

                flatNormalImage = scene.Render(0);
                SavePng(Path.Combine(outputDirectory, "procedural_closeup.png"), width, height, flatNormalImage);

                material.groundNormalStrength = 0f;
                material.cliffNormalStrength = 0f;
                material.snowNormalStrength = 0f;
                noNormalImage = scene.Render(0);
                SavePng(Path.Combine(outputDirectory, "procedural_closeup_no_normals.png"), width, height, noNormalImage);

                // Same camera with no albedo textures at all: the detail comparison
                // must show that the textures, not the layer colors, carry the detail.
                material.groundAlbedoMap = default;
                material.cliffAlbedoMap = default;
                material.snowAlbedoMap = default;
                float4[] tintCloseup = scene.Render(0);
                SavePng(Path.Combine(outputDirectory, "procedural_closeup_tints.png"), width, height, tintCloseup);

                Gate("Normal maps change the shading", () =>
                {
                    double sum = 0;
                    float max = 0f;
                    int changed = 0;
                    for (int i = 0; i < flatNormalImage!.Length; i++)
                    {
                        float4 a = flatNormalImage[i];
                        float4 b = noNormalImage![i];
                        float diff = math.max(math.abs(a.x - b.x),
                            math.max(math.abs(a.y - b.y), math.abs(a.z - b.z)));
                        sum += diff;
                        max = math.max(max, diff);
                        if (diff > 0.01f) changed++;
                    }
                    double mean = sum / flatNormalImage.Length;
                    double changedFraction = changed / (double)flatNormalImage.Length;
                    return (mean > 0.0015 && max > 0.05 && changedFraction > 0.05,
                        $"mean difference={mean:E2}, max={max:F3}, pixels changed={changedFraction:P1}");
                });

                Gate("Procedural textures add surface detail", () =>
                {
                    // Geometry edges dominate a plain detail measure, so the comparison
                    // only looks at pixels where the tint-only render is smooth: any
                    // gradient there comes from the texture.
                    (double texturedGradient, double tintGradient, int samples) =
                        SmoothRegionGradient(flatNormalImage!, tintCloseup, width, height);
                    double texturedDetail = MeanAbsoluteLaplacian(flatNormalImage!, width, height);
                    double tintDetail = MeanAbsoluteLaplacian(tintCloseup, width, height);
                    return (samples > 500 && texturedGradient > tintGradient * 1.5 && texturedGradient > 0.002,
                        $"gradient in smooth regions: textured={texturedGradient:E2}, " +
                        $"tint only={tintGradient:E2} ({samples}px); " +
                        $"whole-image detail {texturedDetail:E2} vs {tintDetail:E2}");
                });

                Gate("Terrain material metadata matches on the GPU", () =>
                {
                    TerrainDTO meta = TerrainSystem.CreateMetadata(scene.Terrain, default, material);
                    (bool pass, string detail) = ProbeTerrainMaterial(meta);
                    return (pass, detail);
                });
            }
            finally
            {
                scene.Dispose();
            }

            Console.WriteLine();
            Console.WriteLine($"{{\"checks\":{passed + failed},\"passed\":{passed},\"failed\":{failed}}}");
            Console.WriteLine(failed == 0 ? "terrain textures: PASS" : "terrain textures: FAIL");
            DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
            return true;
        }

        /// <summary>
        /// Installs bar-pattern textures for the tiling test: the ground albedo is a red/blue
        /// square wave, and the cliff/snow albedos are flat red so only the ground layer can
        /// introduce stripes.
        /// </summary>
        private static void InstallBarTerrainTextures(int bars)
        {
            const int size = 256;
            float3 red = new float3(1f, 0f, 0f);
            float3 blue = new float3(0f, 0f, 1f);
            TextureSystem.ClearTestTextures();
            TextureSystem.InstallTestTextures(
            [
                (GroundAlbedoId, TerrainTextureLab.Bars(red, blue, bars, size), size, size, 0),
                (CliffAlbedoId, TerrainTextureLab.Flat(red, 16), 16, 16, 0),
                (SnowAlbedoId, TerrainTextureLab.Flat(red, 16), 16, 16, 0),
            ], generateMips: true);
        }

        /// <summary>
        /// Counts red/blue stripe transitions along the middle row of an image. Used to
        /// measure the world-space repeat count of a tiled terrain texture.
        /// </summary>
        private static int CountStripes(float4[] image, int width, int height)
        {
            int row = height / 2;
            int transitions = 0;
            int lastSign = 0;
            for (int x = 0; x < width; x++)
            {
                float4 p = image[row * width + x];
                if (p.x + p.y + p.z < 0.01f) continue;
                float difference = p.x - p.z;
                int sign = difference > 0.01f ? 1 : (difference < -0.01f ? -1 : 0);
                if (sign == 0) continue;
                if (lastSign != 0 && sign != lastSign) transitions++;
                lastSign = sign;
            }
            return transitions;
        }

        /// <summary>
        /// Mean absolute Laplacian luminance of an image, a cheap high-frequency detail
        /// measure used to prove textures add surface detail.
        /// </summary>
        private static double MeanAbsoluteLaplacian(float4[] image, int width, int height)
        {
            double sum = 0;
            int count = 0;
            for (int y = 1; y < height - 1; y++)
            {
                for (int x = 1; x < width - 1; x++)
                {
                    double center = Luminance(image[y * width + x]);
                    double laplacian = center * 4
                        - Luminance(image[y * width + x - 1]) - Luminance(image[y * width + x + 1])
                        - Luminance(image[(y - 1) * width + x]) - Luminance(image[(y + 1) * width + x]);
                    sum += System.Math.Abs(laplacian);
                    count++;
                }
            }
            return count > 0 ? sum / count : 0;
        }

        /// <summary>
        /// Compares the local gradient of a textured image with a reference image in the
        /// region where the reference is smooth. Geometry contributes little there, so the
        /// measured gradient is the detail the textures add.
        /// </summary>
        /// <returns>(textured gradient, reference gradient, sample count)</returns>
        private static (double Textured, double Reference, int Samples) SmoothRegionGradient(
            float4[] textured, float4[] reference, int width, int height)
        {
            double texturedSum = 0;
            double referenceSum = 0;
            int samples = 0;
            for (int y = 1; y < height - 1; y++)
            {
                for (int x = 1; x < width - 1; x++)
                {
                    int i = y * width + x;
                    double referenceGradient = System.Math.Abs(Luminance(reference[i + 1]) - Luminance(reference[i]))
                        + System.Math.Abs(Luminance(reference[i + width]) - Luminance(reference[i]));
                    if (referenceGradient > 0.01) continue;

                    double texturedGradient = System.Math.Abs(Luminance(textured[i + 1]) - Luminance(textured[i]))
                        + System.Math.Abs(Luminance(textured[i + width]) - Luminance(textured[i]));
                    texturedSum += texturedGradient;
                    referenceSum += referenceGradient;
                    samples++;
                }
            }
            return samples > 0
                ? (texturedSum / samples, referenceSum / samples, samples)
                : (0, 0, 0);
        }

        private static double Luminance(float4 color)
            => 0.2126 * color.x + 0.7152 * color.y + 0.0722 * color.z;

        #endregion

        #region glass

        /// <summary>
        /// <c>terrain glass</c>: regression check that a refractive object in front of the
        /// terrain transmits the terrain instead of rendering it black.
        /// </summary>
        private static bool RunGlass(string[] args)
        {
            int width = GetInt(args, "--width", 640);
            int height = GetInt(args, "--height", 360);
            string outputDirectory = GetString(args, "--out",
                Path.Combine(System.Environment.CurrentDirectory, "artifacts", "terrain-textures"));
            Directory.CreateDirectory(outputDirectory);

            int passed = 0, failed = 0;
            void Gate(string name, Func<(bool Pass, string Detail)> check)
            {
                string detail = "";
                try
                {
                    (bool pass, string text) = check();
                    detail = text;
                    if (pass) { passed++; Console.WriteLine($"  PASS  {name}"); }
                    else { failed++; Console.WriteLine($"  FAIL  {name}"); }
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.WriteLine($"  FAIL  {name} ({ex.GetType().Name}: {ex.Message})");
                }
                if (detail.Length > 0) Console.WriteLine($"        {detail}");
            }

            Console.WriteLine("Terrain glass checks");

            InstallProceduralTerrainTextures();
            TerrainScene scene = CreateTerrainScene(args, width, height);
            try
            {
                SDFTerrainMaterial material = scene.Material;
                AssignTerrainMaps(material, normalMaps: true, roughnessMaps: true);
                material.groundColor = new float4(0.20f, 0.34f, 0.12f, 1f);
                material.cliffColor = new float4(0.30f, 0.30f, 0.31f, 1f);
                material.snowColor = new float4(0.93f, 0.95f, 0.98f, 1f);
                material.cliffStart = 0.15f;
                material.cliffEnd = 0.40f;
                material.snowStart = 0.62f;
                material.snowEnd = 0.82f;

                float extent = scene.Terrain.size;
                float radius = extent * GetFloat(args, "--glass-radius", 0.16f);
                // Absorption tint of the glass (their project uses a blue tint).
                float4 absorbTintColor = ParseColor(args, "--glass-absorb-tint", new float4(0.9f, 0.96f, 1f, 1f));
                float3 absorbTint = new float3(absorbTintColor.x, absorbTintColor.y, absorbTintColor.z);
                // Float the sphere above the surface so the transmitted rays cross the terrain
                // instead of starting inside it.
                TerrainDTO heightMeta = TerrainSystem.CreateMetadata(scene.Terrain, new float3(0f), material);
                float4 groundSample = TerrainRendering.Heightmap(
                    new float2(extent * 0.42f, extent * 0.42f), heightMeta, out _, out _);
                uint glassEntity = AddGlassSphere(scene.World, extent,
                    groundSample.x + radius * GetFloat(args, "--glass-clearance", 1.4f), radius,
                    GetFloat(args, "--glass-roughness", 0.03f),
                    GetFloat(args, "--glass-absorption", 0.02f),
                    HasFlag(args, "--glass-box"),
                    GetFloat(args, "--glass-ior", 1.5f),
                    HasFlag(args, "--glass-slab"),
                    absorbTint,
                    GetInt(args, "--glass-ray-steps", 196),
                    ParseVector(GetString(args, "--glass-slab-size", ""), new float3(0f)));

                float4[] glassImage = scene.Render(GetInt(args, "--debug-mode", 0));
                SavePng(Path.Combine(outputDirectory, "glass_sphere.png"), width, height, glassImage);

                // Same camera without the sphere: the ground truth for what the glass is
                // supposed to transmit.
                scene.World.DestroyEntity(glassEntity);
                float4[] referenceImage = scene.Render(0);
                SavePng(Path.Combine(outputDirectory, "glass_sphere_reference.png"), width, height, referenceImage);

                // The pixels the glass covers are exactly the ones that changed.
                List<int> coveredPixels = [];
                for (int i = 0; i < glassImage.Length; i++)
                {
                    float4 a = glassImage[i];
                    float4 b = referenceImage[i];
                    float diff = math.max(math.abs(a.x - b.x),
                        math.max(math.abs(a.y - b.y), math.abs(a.z - b.z)));
                    if (diff > 0.02f) coveredPixels.Add(i);
                }

                Gate("The glass sphere actually changes the frame", () =>
                {
                    double fraction = coveredPixels.Count / (double)glassImage.Length;
                    return (coveredPixels.Count > 500 && fraction > 0.002,
                        $"{coveredPixels.Count} pixels covered ({fraction:P2})");
                });

                Gate("Glass transmits the terrain instead of rendering it black", () =>
                {
                    if (coveredPixels.Count == 0) return (false, "no glass pixels");

                    double glassSum = 0, referenceSum = 0;
                    int nearBlack = 0;
                    foreach (int i in coveredPixels)
                    {
                        double glassLuma = Luminance(glassImage[i]);
                        glassSum += glassLuma;
                        referenceSum += Luminance(referenceImage[i]);
                        if (glassLuma < 0.01) nearBlack++;
                    }

                    double glassMean = glassSum / coveredPixels.Count;
                    double referenceMean = referenceSum / coveredPixels.Count;
                    double blackFraction = nearBlack / (double)coveredPixels.Count;

                    // The transmitted image may be darker or brighter than the direct view
                    // (Fresnel mix, absorption, reflections), but it must carry a real
                    // fraction of the terrain's radiance and must not be a black hole.
                    bool pass = glassMean > 0.03
                        && glassMean > referenceMean * 0.4
                        && blackFraction < 0.35;
                    return (pass, $"mean luminance: glass={glassMean:F4}, reference={referenceMean:F4} " +
                        $"(ratio {glassMean / math.max(referenceMean, 1e-6):F2}), near-black={blackFraction:P1}");
                });

                Gate("Glass keeps terrain colour (not a grey/black plate)", () =>
                {
                    if (coveredPixels.Count == 0) return (false, "no glass pixels");
                    double rSum = 0, gSum = 0, bSum = 0;
                    foreach (int i in coveredPixels)
                    {
                        float4 p = glassImage[i];
                        rSum += p.x;
                        gSum += p.y;
                        bSum += p.z;
                    }
                    double r = rSum / coveredPixels.Count;
                    double g = gSum / coveredPixels.Count;
                    double b = bSum / coveredPixels.Count;
                    // The terrain behind the sphere is green (grass + rock), so the
                    // transmitted light must not be dominated by a single non-green channel
                    // the way a black or magenta failure would be.
                    bool pass = g > 0.01 && g >= r * 0.9 && b <= g * 1.35;
                    return (pass, $"mean transmitted colour=({r:F4},{g:F4},{b:F4})");
                });

                Gate("Glass keeps the terrain's surface detail", () =>
                {
                    // A flat fill (the reported symptom) has almost no local gradient.
                    // The transmitted view must keep a good share of the reference's
                    // detail instead of collapsing to one colour.
                    (double glassGradient, double referenceGradient, int samples) =
                        CoveredGradient(glassImage, referenceImage, [.. coveredPixels], width);
                    double ratio = referenceGradient > 1e-6 ? glassGradient / referenceGradient : 0;
                    return (samples > 500 && glassGradient > 0.004 && ratio > 0.4,
                        $"gradient inside glass={glassGradient:E2}, reference={referenceGradient:E2} " +
                        $"(ratio {ratio:F2}, {samples}px)");
                });

                // Absorption regression: the tint has to colour what is seen through the
                // glass, not turn the object opaque. A red-tinted material over a green
                // terrain moves the transmitted red/green balance towards red while still
                // letting a meaningful fraction of the reference luminance through.
                uint tintedGlass = AddGlassSphere(scene.World, extent,
                    groundSample.x + radius * 1.4f, radius, 0.03f, 0.9f, false, 1.5f, false,
                    new float3(1f, 0.22f, 0.35f));
                float4[] tintedImage = scene.Render(0, 4);
                SavePng(Path.Combine(outputDirectory, "glass_sphere_tinted.png"), width, height, tintedImage);

                Gate("Absorption color tints the transmitted image", () =>
                {
                    if (coveredPixels.Count == 0) return (false, "no glass pixels");
                    double clearR = 0, clearG = 0, tintedR = 0, tintedG = 0, tintedLuma = 0;
                    foreach (int i in coveredPixels)
                    {
                        clearR += glassImage[i].x;
                        clearG += glassImage[i].y;
                        tintedR += tintedImage[i].x;
                        tintedG += tintedImage[i].y;
                        tintedLuma += Luminance(tintedImage[i]);
                    }
                    clearR /= coveredPixels.Count;
                    clearG /= coveredPixels.Count;
                    tintedR /= coveredPixels.Count;
                    tintedG /= coveredPixels.Count;
                    tintedLuma /= coveredPixels.Count;
                    double clearRatio = clearR / math.max(clearG, 1e-6);
                    double tintedRatio = tintedR / math.max(tintedG, 1e-6);
                    bool pass = tintedLuma > 0.01 && tintedRatio > clearRatio * 1.15;
                    return (pass, $"red/green {clearRatio:F3} -> {tintedRatio:F3}, " +
                        $"tinted luminance={tintedLuma:F4}");
                });

                Gate("Absorption still transmits the scene (not opaque)", () =>
                {
                    if (coveredPixels.Count == 0) return (false, "no glass pixels");
                    double tintedLuma = 0, referenceLuma = 0;
                    foreach (int i in coveredPixels)
                    {
                        tintedLuma += Luminance(tintedImage[i]);
                        referenceLuma += Luminance(referenceImage[i]);
                    }
                    tintedLuma /= coveredPixels.Count;
                    referenceLuma /= coveredPixels.Count;
                    double ratio = referenceLuma > 1e-6 ? tintedLuma / referenceLuma : 0;
                    return (tintedLuma > 0.02 && ratio > 0.2,
                        $"tinted={tintedLuma:F4}, reference={referenceLuma:F4} (ratio {ratio:F2})");
                });

                scene.World.DestroyEntity(tintedGlass);
            }
            finally
            {
                scene.Dispose();
            }

            Console.WriteLine();
            Console.WriteLine($"{{\"checks\":{passed + failed},\"passed\":{passed},\"failed\":{failed}}}");
            Console.WriteLine(failed == 0 ? "terrain glass: PASS" : "terrain glass: FAIL");
            DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
            return true;
        }

        /// <summary>
        /// Mean absolute horizontal luminance gradient over a set of pixels. Used to tell a
        /// rendered surface (visible detail) from a flat fill.
        /// </summary>
        private static (double Glass, double Reference, int Samples) CoveredGradient(
            float4[] glassImage, float4[] referenceImage, HashSet<int> coveredPixels, int width)
        {
            double glassSum = 0;
            double referenceSum = 0;
            int samples = 0;
            foreach (int i in coveredPixels)
            {
                int x = i % width;
                if (x == width - 1) continue;
                if (!coveredPixels.Contains(i + 1)) continue;

                double glassGradient = System.Math.Abs(Luminance(glassImage[i + 1]) - Luminance(glassImage[i]));
                double referenceGradient = System.Math.Abs(Luminance(referenceImage[i + 1]) - Luminance(referenceImage[i]));
                glassSum += glassGradient;
                referenceSum += referenceGradient;
                samples++;
            }
            return samples > 0
                ? (glassSum / samples, referenceSum / samples, samples)
                : (0, 0, 0);
        }

        #endregion

        #region grass

        // The reference shader works in its own "demo units": a 0.25 grid period and a blade
        // that is 1.116667 units tall with a 0.002 half thickness. The CPU checks below feed
        // those numbers (scaled to world units) into the engine's field to prove the
        // reparameterization is exact.
        private const float ReferenceGridPeriod = 0.25f;
        private const float ReferenceBladeTip = 1.1166667f;
        private const float ReferenceHalfThickness = 0.002f;

        /// <summary>
        /// The reference shader (<c>hash42</c>) transcribed for the CPU checks.
        /// </summary>
        private static float4 ReferenceHash42(float2 p)
        {
            float4 p4 = math.frac(new float4(p.x, p.y, p.x, p.y)
                * new float4(0.1031f, 0.1030f, 0.0973f, 0.1099f));
            float offset = math.dot(p4, new float4(p4.w, p4.z, p4.x, p4.y) + new float4(33.33f, 33.33f, 33.33f, 33.33f));
            p4 = p4 + new float4(offset, offset, offset, offset);
            return math.frac(new float4(p4.x + p4.y, p4.x + p4.z, p4.y + p4.z, p4.z + p4.w)
                * new float4(p4.z, p4.y, p4.w, p4.x));
        }

        /// <summary>
        /// The reference's <c>sdGrassBlade2d</c> in demo units.
        /// </summary>
        private static float ReferenceBladeShape2D(float2 p)
        {
            float2 s = new float2(p.x, p.y - 1f);
            float outer = math.length(s - new float2(1.7f, -1.3f)) - 2f;
            float inner = math.length(s - new float2(1.7f, -1f)) - 1.8f;
            float d = math.max(outer, -inner);
            d = math.max(d, -(s.y + 1f));
            d = math.max(d, s.x - 1.7f);
            return d;
        }

        /// <summary>
        /// The reference's <c>sdGrassBlade</c> (round extrusion of the 2D crescent) in demo units.
        /// </summary>
        private static float ReferenceBlade3D(float3 p, float halfThickness)
        {
            float flat = math.max(0f, ReferenceBladeShape2D(new float2(p.x, p.y)));
            return math.sqrt(flat * flat + p.z * p.z) - halfThickness;
        }

        /// <summary>
        /// The blade term of the reference's <c>map()</c>: the minimum over the 3x3 cell
        /// neighbourhood, in demo units, with the ground at y = 0.
        /// </summary>
        /// <remarks>
        /// The per-cell size uses the engine's bounded 0.7..1.3 range: the reference's
        /// <c>1/sqrt(rand.w)</c> is unbounded, which makes a blade many cells wide and breaks
        /// the 3x3 neighbour bound (see <see cref="TerrainGrass.FieldDistance"/>). That is the
        /// one deliberate deviation, and the equivalence check mirrors it on both sides.
        /// </remarks>
        private static float ReferenceFieldDemo(float3 p, float halfThickness)
        {
            const float period = ReferenceGridPeriod;
            float2 id = math.floor((new float2(p.x, p.z) + new float2(period * 0.5f, period * 0.5f)) / period);
            float2 local = new float2(p.x, p.z) - id * period;

            float best = 1e6f;
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    float2 neighbour = local - new float2(dx, dy) * period;
                    float4 random = ReferenceHash42(id + new float2(dx, dy));

                    float angle = random.z * 6.2831853f;
                    float c = math.cos(angle);
                    float s = math.sin(angle);
                    float2 rotated = new float2(c * neighbour.x - s * neighbour.y,
                        s * neighbour.x + c * neighbour.y);
                    rotated = rotated + (new float2(random.x, random.y) - new float2(0.5f, 0.5f)) * period;

                    float bladeScale = math.lerp(TerrainGrass.BladeScaleMin, TerrainGrass.BladeScaleMax, random.w);
                    float3 bladePoint = new float3(rotated.x, p.y, rotated.y) / bladeScale;
                    best = math.min(best, ReferenceBlade3D(bladePoint, halfThickness) * bladeScale);
                }
            }
            return best;
        }

        /// <summary>
        /// CPU model of the grass covered terrain, used by the reference march: the terrain
        /// height field (the same baked data the GPU reads), the blade field (either the
        /// engine's or the reference transcription) and the grass placement rules.
        /// </summary>
        /// <remarks>
        /// The test scene's terrain sits at the origin with an identity rotation and unit
        /// scale, so a terrain-local position plus the terrain position is the world position.
        /// </remarks>
        private sealed class GrassReferenceModel
        {
            public TerrainDTO Meta;
            public float4[] Data = [];
            public int4[] ChunkInfo = [];
            public float3 Position;
            public float3 Camera;
            public bool EngineField;

            // Blade settings in world units, taken from the material.
            public float Spacing;
            public float Height;
            public float Width;
            public float Radius;
            public float HeightVariation;
            public float HeightScale = 24f;

            /// <summary>Terrain sample (height, slopes, ridge) at a terrain-local XZ.</summary>
            public float4 Ground(float2 localXZ) =>
                TerrainSampling.Sample(Meta, Data, ChunkInfo, localXZ, out _, out _);

            /// <summary>Noise height multiplier of the field at a terrain-local position.</summary>
            public float HeightFactor(float3 localPos)
            {
                return TerrainGrass.HeightFactorCurved(new float2(localPos.x, localPos.z),
                    HeightScale, HeightVariation, Meta.grassCurve0, Meta.grassCurve1,
                    Meta.grassCurve2, Meta.grassCurve3, Meta.grassCurveEnabled);
            }

            /// <summary>Blade height at a sample, after the density, distance and variation fades.</summary>
            public float BladeHeight(float4 terrainSample, float3 localPos)
            {
                float2 slope = new float2(terrainSample.y, terrainSample.z);
                float normalY = 1f / math.sqrt(1f + math.dot(slope, slope));
                float altitude = TerrainRendering.TerrainAltitude(terrainSample.x, Meta.heightScale);
                float3 weights = TerrainRendering.TerrainLayerWeights(normalY, altitude, Meta.cliffMask, Meta.snowMask);
                float density = TerrainGrass.Density(weights, normalY, Meta.grassMask.x, Meta.grassMask.y,
                    Meta.grassShape.x, Meta.grassShape.y);
                if (density <= 0.001f) return 0f;

                float fade = 1f;
                if (Radius > 0f)
                {
                    float distance = math.length(localPos + Position - Camera);
                    fade = TerrainGrass.RadiusFade(distance, Radius);
                }
                return Height * density * fade * HeightFactor(localPos);
            }

            public float Thickness = 0.010f;
            public int BladeKind = 0;
            public float ClumpTurn = 0.45f;

            /// <summary>Blade field around a point, in world units.</summary>
            public float Field(float3 localPos, float4 terrainSample, float bladeHeight)
            {
                if (bladeHeight < TerrainGrass.MinBladeHeight) return 1e6f;

                if (EngineField)
                    return TerrainGrass.FieldDistance(localPos, terrainSample.x, Spacing,
                        bladeHeight, Width, Thickness, ClumpTurn, BladeKind, new float3(0f, 0f, 0f));

                // The reference transcription works in demo units: the blade is
                // ReferenceBladeTip tall there, so the world scale factor converts the point.
                float scale = bladeHeight / ReferenceBladeTip;
                float3 demoPoint = new float3(localPos.x, localPos.y - terrainSample.x, localPos.z) / scale;
                float halfThickness = Width * 0.5f / scale;
                return scale * ReferenceFieldDemo(demoPoint, halfThickness);
            }

            /// <summary>Distance to the terrain including the blades (the reference's map()).</summary>
            public float Distance(float3 localPos)
            {
                float4 sample = Ground(localPos.xz);
                float terrainDistance = TerrainRendering.HeightfieldDistance(localPos.y, sample);
                float heightAbove = localPos.y - sample.x;
                // The guard band follows the same height variation the blades do.
                float materialHeight = Height * HeightFactor(localPos);
                float bladeTop = materialHeight * TerrainGrass.BandTopScale;

                // Above the band the blades are skipped (the reference's guard band).
                if (heightAbove > bladeTop + materialHeight * TerrainGrass.BandMarginScale)
                    return math.min(terrainDistance, heightAbove - bladeTop);
                if (heightAbove < -materialHeight) return terrainDistance;

                float bladeHeight = BladeHeight(sample, localPos);
                return math.min(terrainDistance, Field(localPos, sample, bladeHeight));
            }

            /// <summary>1 when the hit point is a blade, 0 when it is the height field.</summary>
            public float IsBlade(float3 localPos)
            {
                float4 sample = Ground(localPos.xz);
                if (localPos.y <= sample.x) return 0f;
                float bladeHeight = BladeHeight(sample, localPos);
                if (bladeHeight < TerrainGrass.MinBladeHeight) return 0f;

                float bladeField = Field(localPos, sample, bladeHeight);
                float terrainDistance = TerrainRendering.HeightfieldDistance(localPos.y, sample);
                return bladeField < terrainDistance ? 1f : 0f;
            }
        }

        /// <summary>
        /// Marches the CPU reference model with the same loop as <c>SDFShader3D.Raymarch</c>
        /// and returns the grass mask (1 = blade, 0.5 = terrain, 0 = sky) plus a shaded image
        /// using the reference's shading.
        /// </summary>
        /// <param name="model">Grass covered terrain</param>
        /// <param name="world">Camera and clip planes, taken from the GPU's world DTO</param>
        /// <param name="width">Image width</param>
        /// <param name="height">Image height</param>
        private static (float4[] Mask, float4[] Shaded) RenderGrassReferenceMask(
            GrassReferenceModel model, SDFWorldDTO world, int width, int height)
        {
            float4[] mask = new float4[width * height];
            float4[] shaded = new float4[width * height];
            float aspect = (float)width / height;
            float3 sunDirection = world.mainLightDir;
            sunDirection = math.length(sunDirection) > 1e-4f
                ? math.normalize(sunDirection) : math.normalize(new float3(-0.5f, 0.9f, 0f));
            float3 skyColor = world.skyColor.rgb;

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float2 uv = (new float2(x + 0.5f, y + 0.5f) / new float2(width, height)) * 2f - 1f;
                    float3 rayDir = math.normalize(world.camForward
                        + world.camRight * (uv.x * aspect * world.camScreenDist)
                        + world.camUp * (uv.y * world.camScreenDist));

                    // Same loop as SDFShader3D.Raymarch: step by the field, bisect when it
                    // turns negative, and stop at the pixel-sized hit epsilon.
                    float depth = world.nearPlane;
                    float lastSafeDepth = depth;
                    int steps = 0;
                    for (; steps < world.maxRaySteps && depth < world.farPlane; steps++)
                    {
                        float3 point = world.cameraOrigin + rayDir * depth;
                        float distance = model.Distance(point - model.Position);

                        if (distance > 0f) lastSafeDepth = depth;
                        else if (distance < 0f)
                        {
                            float low = lastSafeDepth;
                            float high = depth;
                            for (int refine = 0; refine < 8; refine++)
                            {
                                float middle = (low + high) * 0.5f;
                                float middleDistance = model.Distance(
                                    world.cameraOrigin + rayDir * middle - model.Position);
                                if (middleDistance > 0f) low = middle;
                                else high = middle;
                            }
                            depth = low;
                            break;
                        }

                        float hitEpsilon = depth < 10f
                            ? 1e-4f
                            : ShaderMath.AdaptiveEpsilon(depth, width, height, world.camScreenDist, 1e-4f);
                        if (distance < hitEpsilon) break;
                        depth += distance;
                    }

                    int pixel = y * width + x;
                    if (depth > world.farPlane)
                    {
                        mask[pixel] = new float4(0f, 0f, 0f, 1f);
                        shaded[pixel] = new float4(1.1f * skyColor, 1f);
                        continue;
                    }

                    float3 hitPoint = world.cameraOrigin + rayDir * depth;
                    float3 local = hitPoint - model.Position;
                    float isBlade = model.IsBlade(local);
                    mask[pixel] = new float4(isBlade > 0f ? 1f : 0.5f,
                        isBlade > 0f ? 1f : 0.5f, isBlade > 0f ? 1f : 0.5f, 1f);

                    // The reference's shading, so the reference image can be compared by eye:
                    // a two-tone grass color, a cheap terrain normal for the direct light, an
                    // ambient-occlusion term from the height above the terrain, and a fresnel
                    // sheen at grazing angles.
                    float4 sample = model.Ground(local.xz);
                    float bladeHeight = model.BladeHeight(sample, local);
                    float heightAbove = math.max(local.y - sample.x, 0f);
                    float tip = math.saturate(heightAbove / math.max(bladeHeight, 1e-3f));

                    float youngNoise = TerrainRendering.Noised(local.xz * 0.05f).x;
                    float blend = math.smoothstep(0.4f, 0.3f, youngNoise * 0.5f + 0.5f);
                    float3 fresh = new float3(0.30f, 0.35f, 0.15f);
                    float3 dry = new float3(0.32f, 0.35f, 0.15f);
                    float3 grass = math.lerp(fresh, dry, blend);

                    float3 terrainNormal = TerrainRendering.HeightfieldNormal(sample);
                    float directLight = math.max(math.dot(terrainNormal, sunDirection), 0f);
                    float ambientOcclusion = isBlade > 0f ? 0.3f + 0.7f * math.sqrt(tip) : 1f;
                    float3 color = grass * (new float3(1.2f) * directLight + skyColor * 0.1f) * ambientOcclusion;
                    float facing = math.saturate(1f + math.dot(terrainNormal, rayDir));
                    color += new float3(0.2f, 0.2f, 0.1f) * (ambientOcclusion * math.pow(facing, 3f));

                    // Exponential fog towards the sky, like the reference.
                    float fog = math.exp(-0.0025f * depth);
                    color = math.lerp(1.1f * skyColor, 0.74f * color, fog);
                    shaded[pixel] = new float4(math.saturate(color), 1f);
                }
            }

            return (mask, shaded);
        }

        /// <summary>
        /// Compares two grass masks and reports how well the blade sets overlap.
        /// </summary>
        /// <returns>(IoU of the blade sets, GPU coverage, reference coverage, pixels)</returns>
        private static (double IntersectionOverUnion, double FirstCoverage, double SecondCoverage, int BladePixels)
            CompareGrassMasks(float4[] first, float4[] second)
        {
            int intersection = 0;
            int union = 0;
            int firstBlades = 0;
            int secondBlades = 0;
            for (int i = 0; i < first.Length; i++)
            {
                bool a = first[i].x > 0.9f;
                bool b = second[i].x > 0.9f;
                if (a) firstBlades++;
                if (b) secondBlades++;
                if (a && b) intersection++;
                if (a || b) union++;
            }
            double iou = union > 0 ? intersection / (double)union : 0;
            double firstCoverage = first.Length > 0 ? firstBlades / (double)first.Length : 0;
            double secondCoverage = second.Length > 0 ? secondBlades / (double)second.Length : 0;
            return (iou, firstCoverage, secondCoverage, firstBlades);
        }

        /// <summary>
        /// <c>terrain grass</c>: checks the SDF blade field on the CPU, then renders a
        /// ground-level terrain scene with and without grass and verifies the integration -
        /// coverage, structure, placement masks, the distance cutoff, wind animation, cost and
        /// a comparison against a CPU reference march of the reference technique.
        /// </summary>
        private static bool RunGrass(string[] args)
        {
            int width = GetInt(args, "--width", 640);
            int height = GetInt(args, "--height", 360);
            string outputDirectory = GetString(args, "--out",
                Path.Combine(System.Environment.CurrentDirectory, "artifacts", "terrain-grass"));
            Directory.CreateDirectory(outputDirectory);

            int passed = 0, failed = 0;
            void Gate(string name, Func<(bool Pass, string Detail)> check)
            {
                string detail = "";
                try
                {
                    (bool pass, string text) = check();
                    detail = text;
                    if (pass) { passed++; Console.WriteLine($"  PASS  {name}"); }
                    else { failed++; Console.WriteLine($"  FAIL  {name}"); }
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.WriteLine($"  FAIL  {name} ({ex.GetType().Name}: {ex.Message})");
                }
                if (detail.Length > 0) Console.WriteLine($"        {detail}");
            }

            Console.WriteLine("Terrain grass checks");

            // ------------------------------------------------------------------
            // Phase 1: the blade field itself (no GPU). The reference shader works in
            // "demo units"; feeding the equivalent world-unit parameters into the engine's
            // field must reproduce the reference formula.
            // ------------------------------------------------------------------
            Gate("Blade field reproduces the reference formula", () =>
            {
                float worldScale = GetFloat(args, "--grass-height", 0.9f) / ReferenceBladeTip;
                float spacing = ReferenceGridPeriod * worldScale;
                float height = ReferenceBladeTip * worldScale;
                float width = ReferenceHalfThickness * 2f * worldScale;
                float thickness = ReferenceHalfThickness * 2f * worldScale;
                float worst = 0f;
                int samples = 0;
                for (int i = 0; i < 512; i++)
                {
                    float x = (i * 7.13f) % 3.1f - 1.55f;
                    float z = (i * 3.71f) % 3.1f - 1.55f;
                    float y = (i * 1.37f) % 2.0f - 0.1f;
                    float3 point = new float3(x, y, z);

                    float ours = TerrainGrass.FieldDistance(point, 0f, spacing, height, width,
                        thickness, 0f, 0, new float3(0f, 0f, 0f));
                    float reference = worldScale * ReferenceFieldDemo(point / worldScale,
                        ReferenceHalfThickness);
                    worst = math.max(worst, math.abs(ours - reference));
                    samples++;
                }
                return (samples > 100 && worst < 2e-3f,
                    $"max |engine - reference| = {worst:E2} over {samples} samples " +
                    $"(spacing {spacing:F4}, height {height:F4}, width {width:F5})");
            });

            Gate("Blade field cannot be tunnelled through", () =>
            {
                // The property the raymarcher depends on: stepping by the field must never
                // land inside a blade. A conservative field lands on the surface (distance
                // ~0); a field that overestimates somewhere tunnels through and leaves the
                // next sample inside a blade. Run for the ribbon (default) and the reference
                // crescent, from both steep and lateral ray bundles.
                int Tunnels(float spacing, float bladeHeight, float width, float thickness,
                    int bladeKind, float lateral, int rayCount)
                {
                    int tunnels = 0;
                    uint seed = 987654321;
                    uint NextRandom() { seed = seed * 1664525u + 1013904223u; return seed; }

                    for (int ray = 0; ray < rayCount; ray++)
                    {
                        float x = (NextRandom() % 10000) / 10000f * 2f - 1f;
                        float z = (NextRandom() % 10000) / 10000f * 2f - 1f;
                        float3 point = new float3(x, bladeHeight * TerrainGrass.BandTopScale, z);
                        float3 direction = new float3(
                            (NextRandom() % 10000) / 10000f * 2f - 1f,
                            -1f + lateral,
                            (NextRandom() % 10000) / 10000f * 2f - 1f);
                        direction = math.normalize(direction);

                        float travelled = 0f;
                        for (int step = 0; step < 400; step++)
                        {
                            float distance = TerrainGrass.FieldDistance(point, 0f, spacing,
                                bladeHeight, width, thickness, 0.45f, bladeKind,
                                new float3(0f, 0f, 0f));
                            if (distance <= 0f) break;                       // landed on a blade
                            if (travelled > bladeHeight * 2.5f) break;        // left the field
                            point = point + direction * distance;
                            travelled += distance;

                            float after = TerrainGrass.FieldDistance(point, 0f, spacing,
                                bladeHeight, width, thickness, 0.45f, bladeKind,
                                new float3(0f, 0f, 0f));
                            if (after < -0.005f)
                            {
                                tunnels++;
                                break;
                            }
                        }
                    }
                    return tunnels;
                }

                float spacing = 0.16f;
                float bladeHeight = 0.85f;
                float width = 0.035f;
                float thickness = 0.010f;
                int ribbonDown = Tunnels(spacing, bladeHeight, width, thickness, 1, 0f, 300);
                int ribbonLateral = Tunnels(spacing, bladeHeight, width, thickness, 1, 1.4f, 300);
                int crescentDown = Tunnels(spacing * 1.6f, bladeHeight, width, thickness, 0, 0f, 300);

                return (ribbonDown == 0 && ribbonLateral == 0 && crescentDown <= 2,
                    $"tunnelled rays: ribbon {ribbonDown}/300 steep, {ribbonLateral}/300 lateral; " +
                    $"reference crescent {crescentDown}/300 (the crescent is wider than a cell, " +
                    "which is the reference technique's own limitation)");
            });

            Gate("Blade height, spacing and thickness scale the field", () =>
            {
                float spacing = 0.16f;
                float bladeHeight = 0.85f;
                float width = 0.035f;
                float thickness = 0.010f;
                const float scale = 2.5f;

                // Uniformly scaling every world-space parameter must scale the field.
                float worstUniform = 0f;
                for (int i = 0; i < 200; i++)
                {
                    float x = (i * 0.37f) % 1.3f - 0.65f;
                    float z = (i * 0.61f) % 1.3f - 0.65f;
                    float y = (i * 0.23f) % 1.1f - 0.05f;
                    float3 point = new float3(x, y, z);
                    float small = TerrainGrass.FieldDistance(point, 0f, spacing, bladeHeight, width, thickness, 0.45f, 1, new float3(0f, 0f, 0f));
                    float3 scaledPoint = point * scale;
                    float big = TerrainGrass.FieldDistance(scaledPoint, 0f, spacing * scale,
                        bladeHeight * scale, width * scale, thickness * scale, 0.45f, 1, new float3(0f, 0f, 0f));
                    worstUniform = math.max(worstUniform, math.abs(big - scale * small));
                }

                // The tallest blade must follow the height parameter and stay inside the band
                // the terrain SDF guards against.
                float highest = -10f;
                for (int iz = 0; iz < 160; iz++)
                {
                    for (int ix = 0; ix < 160; ix++)
                    {
                        float x = (ix / 160f - 0.5f) * spacing * 3f;
                        float z = (iz / 160f - 0.5f) * spacing * 3f;
                        for (float y = bladeHeight * (TerrainGrass.BandTopScale + 0.2f); y > 0f;
                            y -= bladeHeight * 0.005f)
                        {
                            if (TerrainGrass.FieldDistance(new float3(x, y, z), 0f, spacing,
                                bladeHeight, width, thickness, 0.45f, 1, new float3(0f, 0f, 0f)) <= 0f)
                            {
                                highest = math.max(highest, y);
                                break;
                            }
                        }
                    }
                }
                bool heightOk = highest > bladeHeight * 1.15f
                    && highest < bladeHeight * TerrainGrass.BandTopScale;
                return (worstUniform < 1e-3f && heightOk,
                    $"uniform scale error={worstUniform:E2}; tallest blade={highest:F3} " +
                    $"(height {bladeHeight:F2}, band top {bladeHeight * TerrainGrass.BandTopScale:F3})");
            });

            Gate("Guard band step is conservative and never zero", () =>
            {
                // Above the band the terrain distance is replaced by the distance to the top of
                // the band, which skips the blade field entirely. The blade field's shape is an
                // op-subtraction (it underestimates above the tip, like the reference), so the
                // meaningful property is not "step <= field value" but "a plain downward march
                // that uses the returned step never ends up inside a blade".
                float spacing = 0.16f;
                float bladeHeight = 0.85f;
                float width = 0.035f;
                float thickness = 0.010f;
                float4 ground = new float4(0f, 0f, 0f, 0.5f);
                float bandTop = bladeHeight * TerrainGrass.BandTopScale;
                float margin = bladeHeight * TerrainGrass.BandMarginScale;

                float smallestStep = 1e6f;
                int nonPositive = 0;
                for (int i = 0; i < 300; i++)
                {
                    float x = (i * 0.371f) % 2f - 1f;
                    float z = (i * 0.613f) % 2f - 1f;
                    float heightAbove = bandTop + margin + (i % 30) * 0.05f;
                    float stepped = TerrainGrass.TerrainDistanceWithGrass(
                        new float3(x, heightAbove, z), ground, spacing, bladeHeight, width,
                        thickness, 0.45f, 1, new float3(0f, 0f, 0f));
                    smallestStep = math.min(smallestStep, stepped);
                    if (stepped <= 0f) nonPositive++;
                }

                int tunnels = 0;
                int completed = 0;
                for (int i = 0; i < 200; i++)
                {
                    float x = (i * 0.617f) % 2f - 1f;
                    float z = (i * 0.293f) % 2f - 1f;
                    float3 point = new float3(x, bandTop + margin + 0.5f, z);

                    for (int step = 0; step < 400; step++)
                    {
                        float distance = TerrainGrass.TerrainDistanceWithGrass(point, ground,
                            spacing, bladeHeight, width, thickness, 0.45f, 1, new float3(0f, 0f, 0f));
                        if (distance < 1e-3f) { completed++; break; }
                        point = point - new float3(0f, distance, 0f);

                        float inside = TerrainGrass.FieldDistance(point, 0f, spacing, bladeHeight,
                            width, thickness, 0.45f, 1, new float3(0f, 0f, 0f));
                        if (inside < -0.01f)
                        {
                            tunnels++;
                            break;
                        }
                        if (point.y < 0f) break;   // reached the ground plane
                    }
                }

                return (nonPositive == 0 && smallestStep > 0f && tunnels == 0,
                    $"smallest step above the band={smallestStep:F3}, non-positive steps={nonPositive}, " +
                    $"march steps down that ended inside a blade={tunnels} (of 200, {completed} hit a surface)");
            });

            Gate("Grass density follows the layer masks", () =>
            {
                float4 cliffMask = new float4(0.15f, 0.40f, 0f, 0f);
                float4 snowMask = new float4(0.62f, 0.82f, 0.45f, 0.25f);

                // Flat ground at the bottom of the height range: full grass.
                float3 lowFlat = TerrainRendering.TerrainLayerWeights(1f, 0.2f, cliffMask, snowMask);
                float densityLowFlat = TerrainGrass.Density(lowFlat, 1f, 0f, 0f, 0.92f, 0.66f);

                // A vertical cliff face: no grass unless grassOnCliff allows it.
                float3 steep = TerrainRendering.TerrainLayerWeights(0.2f, 0.2f, cliffMask, snowMask);
                float densitySteep = TerrainGrass.Density(steep, 0.2f, 0f, 0f, 0.92f, 0.66f);
                float densitySteepAllowed = TerrainGrass.Density(steep, 0.2f, 1f, 0f, 0.2f, 0.1f);

                // Above the snow line: only the grassOnSnow fraction survives.
                float3 highFlat = TerrainRendering.TerrainLayerWeights(1f, 0.95f, cliffMask, snowMask);
                float densitySnow = TerrainGrass.Density(highFlat, 1f, 0f, 0f, 0.92f, 0.66f);
                float densitySnowAllowed = TerrainGrass.Density(highFlat, 1f, 0f, 0.5f, 0.92f, 0.66f);

                bool pass = densityLowFlat > 0.95f && densitySteep < 0.02f
                    && densitySteepAllowed > 0.95f && densitySnow < 0.02f
                    && math.abs(densitySnowAllowed - 0.5f) < 0.05f;
                return (pass,
                    $"flat={densityLowFlat:F2}, cliff={densitySteep:F2} (allowed {densitySteepAllowed:F2}), " +
                    $"snow={densitySnow:F2} (allowed {densitySnowAllowed:F2})");
            });

            Gate("Grass height variation is bounded, smooth and centred", () =>
            {
                const float variation = 0.5f;
                const float scale = 24f;
                const float step = 0.5f;

                float smallest = 1e9f;
                float largest = -1e9f;
                double mean = 0;
                int count = 0;
                float worstStep = 0f;
                for (int iz = -120; iz <= 120; iz++)
                {
                    for (int ix = -120; ix <= 120; ix++)
                    {
                        float x = ix * step, z = iz * step;
                        float factor = TerrainGrass.HeightFactor(new float2(x, z), scale, variation);
                        smallest = math.min(smallest, factor);
                        largest = math.max(largest, factor);
                        mean += factor;
                        count++;

                        // The variation is terrain-scale: it must not change between two
                        // neighbouring blade cells, or the guard band could miss a blade.
                        float next = TerrainGrass.HeightFactor(new float2(x + 0.25f, z), scale, variation);
                        worstStep = math.max(worstStep, math.abs(next - factor));
                    }
                }
                mean /= count;

                // No variation is the identity, and the factor is exactly 1 everywhere.
                float identityMin = 1e9f, identityMax = -1e9f;
                for (int i = 0; i < 200; i++)
                {
                    float factor = TerrainGrass.HeightFactor(new float2(i * 7.3f, i * -5.1f), scale, 0f);
                    identityMin = math.min(identityMin, factor);
                    identityMax = math.max(identityMax, factor);
                }

                Console.WriteLine($"        height factor: [{smallest:F3}, {largest:F3}], mean {mean:F3}, " +
                    $"range {largest - smallest:F3}, worst 0.25 m step {worstStep:E2}");
                return (largest > 1.15f && smallest < 0.85f && mean > 0.9f && mean < 1.1f
                    && worstStep < 0.05f && identityMin == 1f && identityMax == 1f,
                    $"variation {variation:F2} at {scale:F0} m blobs; " +
                    $"off = [{identityMin:F3}, {identityMax:F3}]");
            });

            Gate("Grass height curve reshapes the variation without changing its range", () =>
            {
                const float variation = 1.2f;
                const float scale = 24f;

                TerrainCurves.Bake(null, out float4 i0, out float4 i1, out float4 i2, out float4 i3, out _);
                TerrainCurves.Bake(TerrainCurves.Constant(0.2f),
                    out float4 s0, out float4 s1, out float4 s2, out float4 s3, out int shortEnabled);
                TerrainCurves.Bake(TerrainCurves.Constant(0.8f),
                    out float4 t0, out float4 t1, out float4 t2, out float4 t3, out int tallEnabled);

                double identityError = 0;
                float shortest = -1f, tallest = -1f;
                for (int i = 0; i < 400; i++)
                {
                    float x = (i * 7.3f) % 600f - 300f;
                    float z = (i * -5.1f) % 600f - 300f;
                    float2 p = new float2(x, z);
                    float plain = TerrainGrass.HeightFactor(p, scale, variation);
                    float identity = TerrainGrass.HeightFactorCurved(p, scale, variation, i0, i1, i2, i3, 0);
                    identityError = System.Math.Max(identityError, math.abs(plain - identity));
                    shortest = TerrainGrass.HeightFactorCurved(p, scale, variation, s0, s1, s2, s3, 1);
                    tallest = TerrainGrass.HeightFactorCurved(p, scale, variation, t0, t1, t2, t3, 1);
                }

                // A constant curve pins the normalized patch value, so every blade lands on the
                // same multiplier: 1 + variation * (2 * value - 1).
                float expectedShort = 1f + variation * (0.2f * 2f - 1f);
                float expectedTall = 1f + variation * (0.8f * 2f - 1f);
                Console.WriteLine($"        constant curve 0.2 -> {shortest:F3} (expected {expectedShort:F3}), " +
                    $"0.8 -> {tallest:F3} (expected {expectedTall:F3}), identity error={identityError:E2}");
                bool pass = shortEnabled == 1 && tallEnabled == 1
                    && identityError < 1e-5
                    && math.abs(shortest - expectedShort) < 1e-4f
                    && math.abs(tallest - expectedTall) < 1e-4f;
                return (pass, pass ? "" : "curve table did not pin the expected factors");
            });

            // ------------------------------------------------------------------
            // Phase 2: the GPU integration. A ground-level camera over a textured
            // terrain, grass on and off, plus the grass debug views.
            // ------------------------------------------------------------------
            if (HasFlag(args, "--cpu-only"))
            {
                Console.WriteLine();
                Console.WriteLine($"{{\"checks\":{passed + failed},\"passed\":{passed},\"failed\":{failed}}}");
                Console.WriteLine(failed == 0 ? "terrain grass (cpu): PASS" : "terrain grass (cpu): FAIL");
                DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
                return true;
            }

            InstallProceduralTerrainTextures();
            TerrainScene scene = CreateTerrainScene(args, width, height);
            try
            {
                SDFTerrainMaterial material = scene.Material;
                AssignTerrainMaps(material, normalMaps: true, roughnessMaps: true);

                float grassHeight = GetFloat(args, "--grass-height", 0.9f);
                float referenceSpacing = ReferenceGridPeriod / ReferenceBladeTip * grassHeight;
                material.grassEnabled = true;
                // The visual gates run at the material defaults (a dense field of thin
                // blades); the reference comparison below switches to the reference's own
                // proportions so its transcription describes the same field.
                material.grassSpacing = GetFloat(args, "--grass-spacing", 0.22f);
                material.grassHeight = grassHeight;
                material.grassBladeWidth = GetFloat(args, "--grass-width", 0.05f);
                material.grassBladeThickness = GetFloat(args, "--grass-thickness", 0.005f);
                material.grassRadius = GetFloat(args, "--grass-radius", 45f);
                material.grassColorScale = GetFloat(args, "--grass-color-scale", 24f);
                material.grassOcclusion = GetFloat(args, "--grass-occlusion", 0.45f);
                material.grassTranslucency = GetFloat(args, "--grass-translucency", 0.45f);
                material.grassClumpTurn = GetFloat(args, "--grass-clump", 0.6f);
                material.grassSlopeStart = GetFloat(args, "--grass-slope-start", 0.92f);
                material.grassSlopeEnd = GetFloat(args, "--grass-slope-end", 0.66f);
                material.grassCastShadows = HasFlag(args, "--grass-shadows");
                // Wind stays off until its own gate: the geometry comparisons must not see
                // the blades move between two captures.
                material.grassWindStrength = 0f;
                material.grassWindSpeed = GetFloat(args, "--grass-wind-speed", 1.6f);
                material.grassWindScale = GetFloat(args, "--grass-wind-scale", 22f);
                material.grassOnCliff = 0f;
                material.grassOnSnow = 0.15f;
                material.grassHeightVariation = GetFloat(args, "--grass-height-variation", 0.9f);
                material.grassHeightScale = GetFloat(args, "--grass-height-scale", 12f);
                material.grassDistanceColorBlend = GetFloat(args, "--grass-color-blend", 0f);
                float grassCurvePower = GetFloat(args, "--grass-curve-power", 1f);
                if (math.abs(grassCurvePower - 1f) > 1e-4f)
                    material.grassHeightCurve = TerrainCurves.Power(grassCurvePower);
                material.grassColorA = ParseColor(args, "--grass-color-a", material.grassColorA);
                material.grassColorB = ParseColor(args, "--grass-color-b", material.grassColorB);
                Console.WriteLine($"        grass: spacing={material.grassSpacing:F3}, " +
                    $"height={material.grassHeight:F2}, width={material.grassBladeWidth:F3}, " +
                    $"thickness={material.grassBladeThickness:F3}, " +
                    $"shape={material.grassBladeShape}, radius={material.grassRadius:F0}, " +
                    $"heightVariation={material.grassHeightVariation:F2} " +
                    $"(scale {material.grassHeightScale:F0}), colorBlend={material.grassDistanceColorBlend:F2}");

                TerrainDTO shotMeta = TerrainSystem.CreateMetadata(scene.Terrain, new float3(0f), material);
                scene.SetGrassCamera(shotMeta,
                    GetFloat(args, "--eye-height", 2.2f),
                    GetFloat(args, "--look-distance", 26f),
                    GetFloat(args, "--fov", 55f));
                Console.WriteLine($"        camera: {scene.CameraTransform.position}, " +
                    $"spacing={material.grassSpacing:F4}, height={material.grassHeight:F2}, " +
                    $"radius={material.grassRadius:F1}");

                float4[] grassImage = scene.Render(0);
                float4[] grassMask = scene.Render(17);
                float4[] grassPlacement = scene.Render(18);
                SavePng(Path.Combine(outputDirectory, "grass.png"), width, height, grassImage);
                SavePng(Path.Combine(outputDirectory, "grass_mask.png"), width, height, grassMask);
                SavePng(Path.Combine(outputDirectory, "grass_placement.png"), width, height, grassPlacement);

                // Fast look iteration: one render, no gates. Used for the translucency /
                // colour sweeps that need a dozen captures rather than a pass/fail.
                if (HasFlag(args, "--look-only")) return true;

                // The bare terrain is both the "grass off" comparison image and the source of
                // the placement masks: the mask debug view reports the height-field normal,
                // which is what decides where grass grows (a blade hit would report the blade
                // normal instead and classify itself as a cliff).
                material.grassEnabled = false;
                float4[] bareImage = scene.Render(0);
                float4[] terrainMasks = scene.Render(15);
                SavePng(Path.Combine(outputDirectory, "grass_off.png"), width, height, bareImage);
                material.grassEnabled = true;

                Gate("Grass covers the ground in front of the camera", () =>
                {
                    int blades = 0;
                    double bladeLuma = 0;
                    double groundLuma = 0;
                    for (int i = 0; i < grassMask.Length; i++)
                    {
                        if (grassMask[i].x <= 0.9f) continue;
                        blades++;
                        bladeLuma += Luminance(grassImage[i]);
                        groundLuma += Luminance(bareImage[i]);
                    }
                    double coverage = blades / (double)grassMask.Length;
                    double difference = 0;
                    for (int i = 0; i < grassImage.Length; i++)
                        difference += System.Math.Abs(Luminance(grassImage[i]) - Luminance(bareImage[i]));
                    difference /= grassImage.Length;
                    double ratio = groundLuma > 1e-6 ? bladeLuma / groundLuma : 0;
                    Console.WriteLine($"        blade luminance={bladeLuma / math.max(blades, 1):F3} vs bare " +
                        $"ground {groundLuma / math.max(blades, 1):F3} (ratio {ratio:F2})");
                    return (coverage > 0.05 && coverage < 0.99 && difference > 0.002,
                        $"blade pixels={coverage:P1}, mean image change={difference:E2}");
                });

                Gate("Grass adds surface structure", () =>
                {
                    (double grassGradient, double bareGradient, int samples) =
                        SmoothRegionGradient(grassImage, bareImage, width, height);
                    double grassDetail = MeanAbsoluteLaplacian(grassImage, width, height);
                    double bareDetail = MeanAbsoluteLaplacian(bareImage, width, height);
                    return (samples > 500 && grassGradient > bareGradient * 1.5 && grassGradient > 0.002,
                        $"gradient in bare-smooth regions: grass={grassGradient:E2}, " +
                        $"bare={bareGradient:E2} ({samples}px); whole-image detail " +
                        $"{grassDetail:E2} vs {bareDetail:E2}");
                });

                Gate("Grass does not leak into the sky", () =>
                {
                    // Sky pixels are the ones the bare-terrain mask view leaves at zero.
                    double sum = 0;
                    int count = 0;
                    int blades = 0;
                    for (int i = 0; i < grassImage.Length; i++)
                    {
                        float4 mask = terrainMasks[i];
                        if (mask.x + mask.y + mask.z > 0f) continue;
                        sum += System.Math.Abs(Luminance(grassImage[i]) - Luminance(bareImage[i]));
                        if (grassMask[i].x > 0.9f) blades++;
                        count++;
                    }
                    if (count < 100) return (false, $"only {count} sky pixels in view");
                    double mean = sum / count;
                    return (mean < 0.004 && blades == 0,
                        $"{count} sky pixels: mean change={mean:E2}, blade pixels={blades}");
                });

                Gate("Grass respects the cliff mask", () =>
                {
                    // A flat patch has no cliffs, so this check moves the camera in front of the
                    // steepest face the terrain has. Comparing pixel luminance there is not
                    // enough: grass from flat ground in front of the cliff covers cliff pixels.
                    // Instead the grass placement view (R = density on the surface that was hit)
                    // is read only where the pixel hit the terrain (not a blade) and the bare
                    // terrain's own steepness says it is a cliff.
                    scene.SetCliffCamera(shotMeta, GetFloat(args, "--eye-height", 2.2f),
                        GetFloat(args, "--cliff-distance", 45f), GetFloat(args, "--fov", 55f));

                    material.grassEnabled = false;
                    float4[] cliffMasks = scene.Render(15);
                    SavePng(Path.Combine(outputDirectory, "grass_cliff_bare.png"), width, height,
                        scene.Render(0));
                    material.grassEnabled = true;

                    material.grassOnCliff = 0f;
                    float4[] bladeMask = scene.Render(17);
                    float4[] placement = scene.Render(18);
                    SavePng(Path.Combine(outputDirectory, "grass_cliff_blocked.png"), width, height,
                        scene.Render(0));
                    material.grassOnCliff = 1f;
                    float4[] placementAllowed = scene.Render(18);
                    SavePng(Path.Combine(outputDirectory, "grass_cliff_allowed.png"), width, height,
                        scene.Render(0));
                    material.grassOnCliff = 0f;

                    // Restore the flat grass camera for the remaining checks.
                    scene.SetGrassCamera(shotMeta, GetFloat(args, "--eye-height", 2.2f),
                        GetFloat(args, "--look-distance", 26f), GetFloat(args, "--fov", 55f));

                    double blockedSum = 0;
                    double allowedSum = 0;
                    int cliffCount = 0;
                    for (int i = 0; i < cliffMasks.Length; i++)
                    {
                        // Cliff: steeper than 60 degrees on the bare terrain...
                        if (cliffMasks[i].x < 0.5f) continue;
                        // ...and the pixel hit the terrain itself, not a blade in front of it
                        // (the grass mask view reports 1 for a blade, 0.5 for the ground).
                        if (bladeMask[i].x > 0.9f || bladeMask[i].x < 0.1f) continue;
                        blockedSum += placement[i].x;
                        allowedSum += placementAllowed[i].x;
                        cliffCount++;
                    }
                    if (cliffCount < 200) return (false, $"only {cliffCount} cliff pixels in view");

                    double blocked = blockedSum / cliffCount;
                    double allowed = allowedSum / cliffCount;
                    return (blocked < 0.02 && allowed > 0.5,
                        $"mean grass density on cliffs (steeper than 60 degrees): " +
                        $"grassOnCliff=0 -> {blocked:F3}, grassOnCliff=1 -> {allowed:F3} ({cliffCount}px)");
                });

                Gate("Grass fades out at the configured radius", () =>
                {
                    int CountChanged(float4[] a, float4[] b)
                    {
                        int changed = 0;
                        for (int i = 0; i < a.Length; i++)
                            if (System.Math.Abs(Luminance(a[i]) - Luminance(b[i])) > 0.01) changed++;
                        return changed;
                    }

                    material.grassRadius = 8f;
                    float4[] nearGrass = scene.Render(0);
                    int nearChanged = CountChanged(nearGrass, bareImage);
                    material.grassRadius = 150f;
                    float4[] farGrass = scene.Render(0);
                    int farChanged = CountChanged(farGrass, bareImage);
                    material.grassRadius = GetFloat(args, "--grass-radius", 45f);

                    return (nearChanged > 0 && farChanged > nearChanged * 1.5,
                        $"pixels changed by grass: radius 8 -> {nearChanged}, radius 150 -> {farChanged}");
                });

                Gate("Grass height varies over the field", () =>
                {
                    // The placement view's blue channel is the blade height of the sample the
                    // pixel hit, and its red channel is the grass density there. Dividing the
                    // height by the density and the material height gives the noise height
                    // factor, so the check does not depend on the layer masks.
                    (double Min, double Max, double Mean, int Count) Measure(bool varied)
                    {
                        material.grassHeightVariation = varied ? 0.5f : 0f;
                        // No distance cutoff: the blade height then only depends on the density
                        // (which the placement view reports) and on the noise height variation.
                        material.grassRadius = 0f;
                        float4[] placement = scene.Render(18);
                        float4[] mask = scene.Render(17);
                        SavePng(Path.Combine(outputDirectory, varied
                            ? "grass_height_varied.png" : "grass_height_flat.png"), width, height,
                            scene.Render(0));

                        double min = 1e9, max = -1e9, sum = 0;
                        int count = 0;
                        for (int i = 0; i < placement.Length; i++)
                        {
                            if (mask[i].x < 0.9f) continue;              // blade pixels only
                            float density = placement[i].x;
                            float bladeHeight = placement[i].z * 2f;
                            if (density < 0.9f) continue;                 // full-density ground
                            if (bladeHeight < 0.05f || bladeHeight > 1.9f) continue;

                            double factor = bladeHeight / (grassHeight * density);
                            min = System.Math.Min(min, factor);
                            max = System.Math.Max(max, factor);
                            sum += factor;
                            count++;
                        }
                        return (min, max, count > 0 ? sum / count : 0, count);
                    }

                    (double flatMin, double flatMax, _, int flatCount) = Measure(varied: false);
                    (double variedMin, double variedMax, double variedMean, int variedCount) = Measure(varied: true);
                    material.grassHeightVariation = GetFloat(args, "--grass-height-variation", 0.9f);
                    material.grassRadius = GetFloat(args, "--grass-radius", 45f);

                    double flatRange = flatMax - flatMin;
                    double variedRange = variedMax - variedMin;
                    Console.WriteLine($"        height factor from the render: flat [{flatMin:F2}, {flatMax:F2}] " +
                        $"({flatCount}px), varied [{variedMin:F2}, {variedMax:F2}] mean {variedMean:F2} " +
                        $"({variedCount}px)");
                    return (variedCount > 500 && flatRange < 0.15 && variedRange > 1.4 * flatRange
                        && variedRange > 0.4 && variedMax > 1.15 && variedMin < 0.85,
                        $"height factor range {flatRange:F2} -> {variedRange:F2} " +
                        $"(variation 0 -> 0.5)");
                });

                Gate("Grass height curve reshapes the rendered field", () =>
                {
                    // Same placement-view measurement as above, at a stronger variation so the
                    // curve has room to move the distribution. A power curve biases the
                    // normalized patch value down, so the mean blade height has to drop while
                    // the factor stays inside [1 - variation, 1 + variation].
                    (double Mean, double Max, int Count) Measure(Curve? curve)
                    {
                        material.grassHeightVariation = 1f;
                        material.grassHeightCurve = curve ?? new Curve();
                        material.grassRadius = 0f;
                        float4[] placement = scene.Render(18);
                        float4[] mask = scene.Render(17);

                        double sum = 0, max = 0;
                        int count = 0;
                        for (int i = 0; i < placement.Length; i++)
                        {
                            if (mask[i].x < 0.9f) continue;
                            float density = placement[i].x;
                            float bladeHeight = placement[i].z * 2f;
                            if (density < 0.9f) continue;
                            // Skip the saturated top of the debug channel.
                            if (bladeHeight <= 0.05f || bladeHeight >= 1.95f) continue;

                            double factor = bladeHeight / (grassHeight * density);
                            sum += factor;
                            max = System.Math.Max(max, factor);
                            count++;
                        }
                        return (count > 0 ? sum / count : 0, max, count);
                    }

                    (double plainMean, double plainMax, int plainCount) = Measure(null);
                    (double curvedMean, double curvedMax, int curvedCount) = Measure(TerrainCurves.Power(3f));
                    material.grassHeightCurve = new Curve();
                    material.grassHeightVariation = GetFloat(args, "--grass-height-variation", 0.9f);
                    material.grassRadius = GetFloat(args, "--grass-radius", 45f);

                    Console.WriteLine($"        mean factor plain={plainMean:F2} (max {plainMax:F2}, " +
                        $"{plainCount}px), curved={curvedMean:F2} (max {curvedMax:F2}, {curvedCount}px)");
                    bool pass = plainCount > 500 && curvedCount > 500
                        && curvedMean < plainMean - 0.04
                        && curvedMax < plainMax
                        && curvedMax <= 2.02;
                    return (pass, $"curve lowers the field's mean height {plainMean:F2} -> {curvedMean:F2}");
                });

                Gate("Grass keeps its color across the whole radius", () =>
                {
                    // Regression gate for the far-grass recolour: the distance LOD used to blend
                    // the blades' albedo into the ground layer's albedo, so the outer quarter of
                    // the field turned into the ground texture's flat green. The grass colors are
                    // forced to red here, which makes "kept its own color" a direct measurement:
                    // redness is (r - g) / (r + g + b), about 0.85 for red grass and negative for
                    // the green ground texture.
                    (double Redness, int Count) FarBladeRedness(float colorBlend)
                    {
                        material.grassDistanceColorBlend = colorBlend;
                        float4[] color = scene.Render(0);
                        float4[] placement = scene.Render(18);
                        float4[] mask = scene.Render(17);
                        SavePng(Path.Combine(outputDirectory, "grass_far_color_" +
                            (colorBlend > 0.5f ? "blended" : "kept") + ".png"), width, height, color);

                        double sum = 0;
                        int count = 0;
                        for (int i = 0; i < color.Length; i++)
                        {
                            if (mask[i].x < 0.9f) continue;               // blade pixels only
                            if (placement[i].x < 0.9f) continue;          // full-density ground
                            float bladeHeight = placement[i].z * 2f;
                            // Inside the distance fade the LOD blend is at its strongest.
                            if (bladeHeight < 0.03f || bladeHeight > 0.6f) continue;

                            float total = color[i].x + color[i].y + color[i].z;
                            if (total < 1e-4f) continue;
                            sum += (color[i].x - color[i].y) / total;
                            count++;
                        }
                        return (count > 0 ? sum / count : 0, count);
                    }

                    float4 colorA = material.grassColorA;
                    float4 colorB = material.grassColorB;
                    float radius = material.grassRadius;
                    material.grassColorA = new float4(1f, 0.06f, 0.05f, 1f);
                    material.grassColorB = new float4(0.85f, 0.12f, 0.08f, 1f);
                    material.grassRadius = 20f;

                    (double keptRed, int keptCount) = FarBladeRedness(0f);
                    (double blendedRed, int blendedCount) = FarBladeRedness(1f);

                    material.grassDistanceColorBlend = GetFloat(args, "--grass-color-blend", 0f);
                    material.grassRadius = radius;
                    material.grassColorA = colorA;
                    material.grassColorB = colorB;

                    Console.WriteLine($"        far blade redness: kept={keptRed:F3} ({keptCount}px), " +
                        $"ground blend={blendedRed:F3} ({blendedCount}px)");
                    return (keptCount > 150 && blendedCount > 150 && keptRed > 0.25
                        && keptRed > blendedRed + 0.08,
                        $"far blades keep their color (redness {keptRed:F2}) and the blend setting " +
                        $"still dissolves them into the ground (redness {blendedRed:F2})");
                });

                Gate("Wind animates the grass", () =>
                {
                    // Same camera, ten frames apart. With no wind the two frames must be
                    // identical; with wind the blades must move.
                    material.grassWindStrength = 0f;
                    float4[] stillA = scene.Render(0, 3);
                    float4[] stillB = scene.Render(0, 13);
                    double stillDifference = 0;
                    for (int i = 0; i < stillA.Length; i++)
                        stillDifference += System.Math.Abs(Luminance(stillA[i]) - Luminance(stillB[i]));
                    stillDifference /= stillA.Length;

                    material.grassWindStrength = GetFloat(args, "--grass-wind", 0.18f);
                    float4[] windyA = scene.Render(0, 3);
                    float4[] windyB = scene.Render(0, 13);
                    SavePng(Path.Combine(outputDirectory, "grass_wind_a.png"), width, height, windyA);
                    SavePng(Path.Combine(outputDirectory, "grass_wind_b.png"), width, height, windyB);
                    double windyDifference = 0;
                    for (int i = 0; i < windyA.Length; i++)
                        windyDifference += System.Math.Abs(Luminance(windyA[i]) - Luminance(windyB[i]));
                    windyDifference /= windyA.Length;

                    return (stillDifference < 1e-4 && windyDifference > 1e-3,
                        $"mean change over 10 frames: still={stillDifference:E2}, " +
                        $"wind={windyDifference:E2}");
                });

                Gate("Translucency brightens blades without ever blacking them out", () =>
                {
                    // Regression gate for the translucency artefact: the shading normal used to
                    // be lerped towards the sun and normalised, which passes through zero for a
                    // blade that faces away from it and produced garbage normals - blades turned
                    // black in batches as the setting crossed 0.5. Transmission is an ambient
                    // gain now, so brightness has to rise monotonically and no blade pixel may
                    // fall into the black range at any setting.
                    material.grassWindStrength = 0f;
                    double[] means = new double[3];
                    double darkest = 1;
                    for (int step = 0; step < 3; step++)
                    {
                        material.grassTranslucency = step * 0.5f;
                        float4[] image = scene.Render(0);
                        double sum = 0;
                        int bladeCount = 0;
                        for (int i = 0; i < image.Length; i++)
                        {
                            // Only blade pixels: the mask view is 1 on a blade, 0.5 on terrain.
                            if (grassMask[i].x < 0.9f) continue;
                            double luminance = Luminance(image[i]);
                            sum += luminance;
                            bladeCount++;
                            if (bladeCount > 0 && luminance < darkest) darkest = luminance;
                        }
                        means[step] = bladeCount > 0 ? sum / bladeCount : 0;
                        if (step == 1)
                            SavePng(Path.Combine(outputDirectory, "grass_translucency.png"),
                                width, height, image);
                    }
                    material.grassTranslucency = GetFloat(args, "--grass-translucency", 0.45f);
                    material.grassWindStrength = 0f;

                    bool monotonic = means[1] > means[0] && means[2] > means[1];
                    bool lit = darkest > 0.01;
                    return (monotonic && lit,
                        $"mean blade luminance: t=0 {means[0]:F3}, t=0.5 {means[1]:F3}, t=1 {means[2]:F3}; " +
                        $"darkest blade pixel {darkest:F3} (must stay above 0.01)");
                });

                Gate("Grass rendering is deterministic", () =>
                {
                    material.grassWindStrength = 0f;
                    float4[] again = scene.Render(0);
                    float maxDiff = 0f;
                    double meanDiff = 0;
                    int changed = 0;
                    for (int i = 0; i < again.Length; i++)
                    {
                        float diff = math.max(math.abs(again[i].x - grassImage[i].x),
                            math.max(math.abs(again[i].y - grassImage[i].y),
                                math.abs(again[i].z - grassImage[i].z)));
                        maxDiff = math.max(maxDiff, diff);
                        meanDiff += diff;
                        if (diff > 0.02f) changed++;
                    }
                    meanDiff /= again.Length;
                    return (maxDiff < 1e-4f,
                        $"max={maxDiff:E2}, mean={meanDiff:E2}, pixels changed > 0.02: {changed}");
                });

                Gate("Terrain grass metadata matches on the GPU", () =>
                {
                    TerrainDTO meta = TerrainSystem.CreateMetadata(scene.Terrain, default, material);
                    (bool pass, string detail) = ProbeTerrainMaterial(meta);
                    return (pass, detail);
                });

                // ------------------------------------------------------------------
                // Phase 3: compare the GPU grass mask against a CPU march of the same
                // scene. The CPU model reads the baked height field the GPU reads, so any
                // difference is in the blade field, the band or the march.
                // ------------------------------------------------------------------
                if (!HasFlag(args, "--no-reference"))
                {
                    // Reference proportions: the transcription's grid period is tied to its
                    // blade height (0.25 demo units per 1.116667-unit blade), it has no blade
                    // width compression and no clump direction, so the scene is switched to
                    // those settings for the comparison and restored afterwards.
                    material.grassSpacing = referenceSpacing;
                    material.grassBladeShape = SDFTerrainMaterial.BladeShape.Crescent;
                    material.grassClumpTurn = 0f;
                    material.grassWindStrength = 0f;
                    float4[] gpuMask = scene.Render(17);
                    SavePng(Path.Combine(outputDirectory, "grass_mask_gpu.png"), width, height, gpuMask);

                    SDFWorldDTO world = SDFRenderSystem.PreparedWorldDTO;
                    TerrainDTO liveMeta = TerrainSystem.AllTerrainMetadata is { Length: > 0 } metas
                        ? metas[0] : shotMeta;
                    float3 terrainPosition = new float3(0f);
                    foreach (SDFObjectDTO sdfObject in SDFRenderSystem.PreparedSDFObjectsDTO)
                    {
                        if (sdfObject.type != 9) continue;
                        terrainPosition = sdfObject.position;
                        break;
                    }

                    GrassReferenceModel model = new()
                    {
                        Meta = liveMeta,
                        Data = TerrainSystem.AllTerrainData ?? [],
                        ChunkInfo = TerrainSystem.AllTerrainChunkInfo ?? [],
                        Position = terrainPosition,
                        Camera = world.cameraOrigin,
                        EngineField = false,
                        Spacing = material.grassSpacing,
                        Height = material.grassHeight,
                        Width = material.grassBladeWidth,
                        Thickness = material.grassBladeThickness,
                        BladeKind = material.grassBladeShape == SDFTerrainMaterial.BladeShape.Crescent ? 0 : 1,
                        ClumpTurn = material.grassClumpTurn,
                        Radius = material.grassRadius,
                        HeightVariation = material.grassHeightVariation,
                        HeightScale = material.grassHeightScale,
                    };

                    System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
                    (float4[] referenceMask, float4[] referenceShaded) =
                        RenderGrassReferenceMask(model, world, width, height);
                    watch.Stop();
                    SavePng(Path.Combine(outputDirectory, "grass_mask_reference.png"), width, height, referenceMask);
                    SavePng(Path.Combine(outputDirectory, "grass_reference_shaded.png"), width, height, referenceShaded);

                    Gate("GPU grass mask matches the reference march", () =>
                    {
                        (double iou, double gpuCoverage, double referenceCoverage, int bladePixels) =
                            CompareGrassMasks(gpuMask, referenceMask);
                        return (bladePixels > 500 && iou > 0.35
                            && CoverageMatches(gpuCoverage, referenceCoverage),
                            $"IoU={iou:F3}, blade coverage gpu={gpuCoverage:P1} " +
                            $"reference={referenceCoverage:P1} ({bladePixels} gpu blade px, " +
                            $"reference march {watch.ElapsedMilliseconds} ms)");
                    });

                    Gate("GPU grass mask matches the engine field on the CPU", () =>
                    {
                        model.EngineField = true;
                        (float4[] engineMask, float4[] engineShaded) =
                            RenderGrassReferenceMask(model, world, width, height);
                        SavePng(Path.Combine(outputDirectory, "grass_mask_engine_cpu.png"), width, height, engineMask);
                        SavePng(Path.Combine(outputDirectory, "grass_engine_cpu_shaded.png"), width, height, engineShaded);

                        (double iou, double gpuCoverage, double referenceCoverage, int bladePixels) =
                            CompareGrassMasks(gpuMask, engineMask);
                        model.EngineField = false;
                        return (bladePixels > 500 && iou > 0.55
                            && CoverageMatches(gpuCoverage, referenceCoverage),
                            $"IoU={iou:F3}, blade coverage gpu={gpuCoverage:P1} " +
                            $"cpu={referenceCoverage:P1} ({bladePixels} gpu blade px)");
                    });
                    material.grassSpacing = GetFloat(args, "--grass-spacing", referenceSpacing);
                    material.grassBladeThickness = GetFloat(args, "--grass-thickness", 0.005f);
                    material.grassClumpTurn = GetFloat(args, "--grass-clump", 0.6f);
                material.grassSlopeStart = GetFloat(args, "--grass-slope-start", 0.92f);
                material.grassSlopeEnd = GetFloat(args, "--grass-slope-end", 0.66f);
                material.grassCastShadows = HasFlag(args, "--grass-shadows");
                }

                // ------------------------------------------------------------------
                // Phase 4: cost. The frame time of the ground-level view with and without
                // grass, using the same camera and scene.
                // ------------------------------------------------------------------
                Gate("Grass cost stays within the terrain budget", () =>
                {
                    // The pipeline benchmark is the same measurement `--cli bench` reports, so
                    // the number here is directly comparable to the engine's frame-time gates.
                    // Both configurations are measured twice and the second run is used: the
                    // first benchmark of a scene pays for the pipeline's one-time setup.
                    material.grassEnabled = false;
                    scene.Pipeline.Benchmark(width, height, 8, 4);
                    material.grassEnabled = true;
                    scene.Pipeline.Benchmark(width, height, 8, 4);

                    material.grassEnabled = false;
                    RenderPipeline.BenchmarkResult bare = scene.Pipeline.Benchmark(width, height, 16, 4);
                    material.grassEnabled = true;
                    RenderPipeline.BenchmarkResult withGrass = scene.Pipeline.Benchmark(width, height, 16, 4);

                    double ratio = bare.MedianMs > 1e-6 ? withGrass.MedianMs / bare.MedianMs : 0;
                    Console.WriteLine($"        frame time ({width}x{height}): bare={bare.MedianMs:F1} ms " +
                        $"(p95 {bare.P95Ms:F1}), grass={withGrass.MedianMs:F1} ms " +
                        $"(p95 {withGrass.P95Ms:F1}), +{withGrass.MedianMs - bare.MedianMs:F1} ms, x{ratio:F2}");
                    return (ratio > 0.5 && ratio < 20.0,
                        $"grass frame time x{ratio:F2} the bare terrain");
                });
            }
            finally
            {
                scene.Dispose();
            }

            Console.WriteLine();
            Console.WriteLine($"{{\"checks\":{passed + failed},\"passed\":{passed},\"failed\":{failed}}}");
            Console.WriteLine(failed == 0 ? "terrain grass: PASS" : "terrain grass: FAIL");
            DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
            return true;
        }

        /// <summary>
        /// True when two blade coverage fractions describe the same amount of grass. Used by
        /// the mask comparisons so a mask offset by a pixel or two does not fail them, while a
        /// mask that is missing (or double) still does.
        /// </summary>
        private static bool CoverageMatches(double first, double second)
        {
            double larger = System.Math.Max(first, second);
            double smaller = System.Math.Min(first, second);
            return larger > 1e-6 && smaller / larger > 0.65;
        }

        #endregion

        #region project capture

        /// <summary>
        /// <c>terrain project</c>: renders a real project's world headlessly, so a reported
        /// rendering artifact can be reproduced from the scene that shows it instead of a
        /// synthetic test scene.
        /// </summary>
        /// <remarks>
        /// Options: <c>--project &lt;dir&gt;</c> (required), <c>--out &lt;file&gt;</c>,
        /// <c>--width</c>, <c>--height</c>, <c>--frames</c>, <c>--voxel</c>,
        /// <c>--voxel-resolution</c>, <c>--refraction-steps N</c> (overrides every
        /// Refractions component, for reproducing step-count dependent artifacts),
        /// <c>--refraction-absorption A</c>, <c>--pos</c>/<c>--look</c> (moves the
        /// render camera, not the editor camera), <c>--debug-mode N</c>,
        /// <c>--no-denoise</c>, <c>--no-temporal</c>, <c>--denoise-strength S</c>,
        /// <c>--denoise-channel N</c> and <c>--bounding-boxes</c> (draws the SDF
        /// bounds overlay so the editor's Bounding Boxes toggle can be checked
        /// without opening the UI), <c>--grass-defaults</c> (applies the current grass
        /// defaults to every terrain material) and <c>--no-grass</c>.
        /// </remarks>
        private static bool RunProject(string[] args)
        {
            string projectDirectory = GetString(args, "--project", "");
            if (projectDirectory.Length == 0 || !Directory.Exists(projectDirectory))
            {
                Console.Error.WriteLine("terrain project: --project <directory> is required.");
                DivisionCLI.SetExitCode(1);
                return true;
            }

            int width = GetInt(args, "--width", 1280);
            int height = GetInt(args, "--height", 720);
            int frames = GetInt(args, "--frames", 3);
            string outPath = GetString(args, "--out",
                Path.Combine(System.Environment.CurrentDirectory, "artifacts", "terrain-textures", "project.png"));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);

            RenderPipeline.DeterministicCapture = true;
            RenderPipeline.ForceCenteredSampling = true;
            RenderPipeline.SampleCountOverride = GetInt(args, "--spp", 1);
            RenderPipeline.ShowBoundingBoxes = HasFlag(args, "--bounding-boxes");
            RenderPipeline.VoxelModeOverride = HasFlag(args, "--voxel");
            RenderPipeline.VoxelResolutionOverride = GetInt(args, "--voxel-resolution", 96);
            int denoiseChannel = GetInt(args, "--denoise-channel", 0);
            if (denoiseChannel > 0) RenderPipeline.DenoiseChannelDebug = denoiseChannel;
            MathUtilities.Random.Seed(GetInt(args, "--seed", 12345));

            if (!ProjectManager.LoadProject(projectDirectory))
            {
                Console.Error.WriteLine($"terrain project: failed to load '{projectDirectory}'.");
                DivisionCLI.SetExitCode(1);
                return true;
            }

            World world = WorldManager.CurrentWorld!;
            int refractionOverrides = 0;
            int refractionSteps = GetInt(args, "--refraction-steps", -1);
            float absorptionOverride = GetFloat(args, "--refraction-absorption", -1f);
            if (refractionSteps >= 0 || absorptionOverride >= 0f)
            {
                foreach ((uint _, Refractions refractions) in world.QueryData<Refractions>())
                {
                    if (refractionSteps >= 0) refractions.maxRaySteps = math.clamp(refractionSteps, 1, 1024);
                    if (absorptionOverride >= 0f)
                    {
                        float4 absorption = refractions.absorptionColor;
                        absorption.w = absorptionOverride;
                        refractions.absorptionColor = absorption;
                    }
                    refractionOverrides++;
                }
            }

            // Optional grass override: the blade shape changed since the first grass
            // materials were authored, so a project saved with the old field can be captured
            // with the current defaults without editing it.
            if (HasFlag(args, "--grass-defaults") || HasFlag(args, "--no-grass"))
            {
                bool enable = HasFlag(args, "--grass-defaults");
                int overrides = 0;
                foreach ((uint _, SDFTerrainMaterial terrainMaterial) in world.QueryData<SDFTerrainMaterial>())
                {
                    terrainMaterial.grassEnabled = enable;
                    terrainMaterial.grassSpacing = 0.22f;
                    terrainMaterial.grassHeight = 0.9f;
                    terrainMaterial.grassBladeWidth = 0.05f;
                    terrainMaterial.grassBladeThickness = 0.005f;
                    terrainMaterial.grassBladeShape = SDFTerrainMaterial.BladeShape.Crescent;
                    terrainMaterial.grassColorA = new float4(0.09f, 0.18f, 0.045f, 1f);
                    terrainMaterial.grassColorB = new float4(0.20f, 0.21f, 0.075f, 1f);
                    terrainMaterial.grassOcclusion = 0.35f;
                    terrainMaterial.grassTranslucency = 0.45f;
                    terrainMaterial.grassClumpTurn = 0.6f;
                    terrainMaterial.grassHeightVariation = 0.9f;
                    terrainMaterial.grassHeightScale = 12f;
                    terrainMaterial.grassDistanceColorBlend = 0f;
                    if (HasFlag(args, "--grass-translucency"))
                        terrainMaterial.grassTranslucency = GetFloat(args, "--grass-translucency", 0.45f);
                    if (HasFlag(args, "--grass-occlusion"))
                        terrainMaterial.grassOcclusion = GetFloat(args, "--grass-occlusion", 0.45f);
                    overrides++;
                }
                Console.WriteLine($"grass: {overrides} terrain material(s) set to the current defaults " +
                    $"(enabled={enable})");
            }

            // Optional camera override, otherwise the project's own camera is used.
            string cameraPosition = GetString(args, "--pos", "");
            string cameraLook = GetString(args, "--look", "");
            if (cameraPosition.Length > 0 && cameraLook.Length > 0)
            {
                float3 position = ParseVector(cameraPosition, new float3(0f));
                float3 target = ParseVector(cameraLook, new float3(0f));
                float3 dir = math.normalize(target - position);
                float pitch = MathF.Asin(System.Math.Clamp(dir.y, -1f, 1f));
                float yaw = MathF.Atan2(-dir.x, -dir.z);
                // Move the camera the renderer uses. The world DTO takes its transform from
                // the active camera, which in a project is the editor's free camera, not the
                // saved scene camera that happens to be serialized first.
                bool movedCamera = false;
                foreach ((uint id, Transform transform, Camera camera) in world.QueryData<Transform, Camera>())
                {
                    if (camera == null || !camera.isActive) continue;
                    transform.position = position;
                    transform.rotation = new float3(pitch, yaw, 0f).EulerToQuaternion().Normalize();
                    camera.fieldOfView = GetFloat(args, "--fov", camera.fieldOfView);
                    movedCamera = true;
                    break;
                }
                if (!movedCamera)
                {
                    foreach ((uint id, Transform transform, Camera camera, PostProcessing _) in
                        world.QueryData<Transform, Camera, PostProcessing>())
                    {
                        if (camera == null || id == EditorCamera.EditorCameraId) continue;
                        transform.position = position;
                        transform.rotation = new float3(pitch, yaw, 0f).EulerToQuaternion().Normalize();
                        camera.fieldOfView = GetFloat(args, "--fov", camera.fieldOfView);
                        movedCamera = true;
                        break;
                    }
                }
                if (!movedCamera)
                {
                    foreach ((uint id, Transform transform, Camera camera) in world.QueryData<Transform, Camera>())
                    {
                        if (camera == null || id == EditorCamera.EditorCameraId) continue;
                        transform.position = position;
                        transform.rotation = new float3(pitch, yaw, 0f).EulerToQuaternion().Normalize();
                        camera.fieldOfView = GetFloat(args, "--fov", camera.fieldOfView);
                        break;
                    }
                }
            }

            RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld())
            {
                Console.Error.WriteLine("terrain project: failed to bind the project world.");
                DivisionCLI.SetExitCode(1);
                return true;
            }
            pipeline.CurrentDebugMode = (RenderPipeline.DebugMode)GetInt(args, "--debug-mode", 0);

            // Texture loading is asynchronous: drive frames until the texture buffer reports
            // loaded textures, then capture. Combined with --no-denoise the capture itself is
            // deterministic, so two runs of the same command are comparable.
            int maxWarmup = GetInt(args, "--warmup", 150);
            for (int i = 0; i < maxWarmup; i++)
            {
                pipeline.RenderFixedFrames(width, height, 1, 1.0 / 60.0);
                if (i > 2 && TextureSystem.LastLoadedTextureCount > 0) break;
                System.Threading.Thread.Sleep(200);
            }

            if (HasFlag(args, "--no-denoise"))
            {
                foreach ((uint _, Camera camera) in world.QueryData<Camera>())
                {
                    camera.enableDenoise = false;
                    camera.enableTemporalDenoise = false;
                }
                RenderPipeline.DeterministicCapture = true;
            }
            else if (HasFlag(args, "--no-temporal"))
            {
                foreach ((uint _, Camera camera) in world.QueryData<Camera>())
                    camera.enableTemporalDenoise = false;
            }

            float denoiseStrengthOverride = GetFloat(args, "--denoise-strength", -1f);
            if (denoiseStrengthOverride >= 0f)
                foreach ((uint _, Camera camera) in world.QueryData<Camera>())
                    camera.denoiseStrength = denoiseStrengthOverride;

            float4[]? pixels = pipeline.RenderFixedFrames(width, height, frames, 1.0 / 60.0);
            if (pixels == null)
            {
                Console.Error.WriteLine("terrain project: render produced no pixels.");
                DivisionCLI.SetExitCode(1);
                return true;
            }

            SavePng(outPath, width, height, pixels);
            Console.WriteLine($"terrain project: {outPath} ({width}x{height}, voxel={HasFlag(args, "--voxel")}, " +
                $"textures={TextureSystem.LastLoadedTextureCount}, refraction steps overridden={refractionOverrides})");
            DivisionCLI.SetExitCode(0);
            return true;
        }

        #endregion

        #region default world capture

        /// <summary>
        /// <c>terrain default</c>: renders the untouched default world, so artifacts that only
        /// show up in the editor's startup scene can be reproduced headlessly.
        /// </summary>
        private static bool RunDefaultWorld(string[] args)
        {
            int width = GetInt(args, "--width", 1280);
            int height = GetInt(args, "--height", 720);
            int frames = GetInt(args, "--frames", 3);
            string outPath = GetString(args, "--out",
                Path.Combine(System.Environment.CurrentDirectory, "artifacts", "terrain-textures", "default.png"));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);

            RenderPipeline.DeterministicCapture = true;
            RenderPipeline.ForceCenteredSampling = true;
            RenderPipeline.SampleCountOverride = GetInt(args, "--spp", 1);
            RenderPipeline.VoxelModeOverride = HasFlag(args, "--voxel");
            RenderPipeline.VoxelResolutionOverride = GetInt(args, "--voxel-resolution", 96);
            int denoiseChannel = GetInt(args, "--denoise-channel", 0);
            if (denoiseChannel > 0) RenderPipeline.DenoiseChannelDebug = denoiseChannel;
            MathUtilities.Random.Seed(GetInt(args, "--seed", 12345));

            World world = WorldManager.CreateDefaultWorld(makeCurrent: true);

            if (HasFlag(args, "--no-denoise"))
            {
                foreach ((uint _, Camera camera) in world.QueryData<Camera>())
                {
                    camera.enableDenoise = false;
                    camera.enableTemporalDenoise = false;
                }
            }

            float3? position = null;
            float3? target = null;
            string positionArg = GetString(args, "--pos", "");
            string lookArg = GetString(args, "--look", "");
            if (positionArg.Length > 0) position = ParseVector(positionArg, new float3(0f));
            if (lookArg.Length > 0) target = ParseVector(lookArg, new float3(0f));
            float fov = GetFloat(args, "--fov", 0f);

            foreach ((uint _, Transform transform, Camera camera) in world.QueryData<Transform, Camera>())
            {
                if (camera == null) continue;
                if (position.HasValue && target.HasValue)
                {
                    transform.position = position.Value;
                    float3 dir = math.normalize(target.Value - position.Value);
                    float pitch = MathF.Asin(System.Math.Clamp(dir.y, -1f, 1f));
                    float yaw = MathF.Atan2(-dir.x, -dir.z);
                    transform.rotation = new float3(pitch, yaw, 0f).EulerToQuaternion().Normalize();
                }
                if (fov > 0f) camera.fieldOfView = fov;
                break;
            }

            RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld())
            {
                Console.Error.WriteLine("terrain default: failed to bind the world.");
                DivisionCLI.SetExitCode(1);
                return true;
            }

            float4[]? pixels = pipeline.RenderFixedFrames(width, height, frames, 1.0 / 60.0);
            if (pixels == null)
            {
                Console.Error.WriteLine("terrain default: render produced no pixels.");
                DivisionCLI.SetExitCode(1);
                return true;
            }

            SavePng(outPath, width, height, pixels);
            Console.WriteLine($"terrain default: {outPath} ({width}x{height})");
            DivisionCLI.SetExitCode(0);
            return true;
        }

        #endregion

        #region image helpers

        private static void WriteImage(string path, int width, int height, Func<int, int, SKColor> color)
        {
            using SKBitmap bitmap = new(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
            unsafe
            {
                byte* pixels = (byte*)bitmap.GetPixels().ToPointer();
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        SKColor c = color(x, y);
                        int i = (y * width + x) * 4;
                        pixels[i + 0] = c.Red;
                        pixels[i + 1] = c.Green;
                        pixels[i + 2] = c.Blue;
                        pixels[i + 3] = 255;
                    }
                }
            }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData data = image.Encode(SKEncodedImageFormat.Png, 95);
            using FileStream stream = File.Create(path);
            data.SaveTo(stream);
        }

        private static SKColor ToColor(float3 color)
        {
            return new SKColor(
                (byte)System.Math.Clamp((int)(color.x * 255f), 0, 255),
                (byte)System.Math.Clamp((int)(color.y * 255f), 0, 255),
                (byte)System.Math.Clamp((int)(color.z * 255f), 0, 255));
        }

        #endregion

        #region probes

        /// <summary>
        /// Reads the terrain metadata struct on the GPU and writes its fields back,
        /// so the C# and HLSL struct layouts can be compared field by field.
        /// </summary>
        [Shader]
        public struct TerrainMetadataProbe
        {
            [ShaderResource] public StructuredBuffer<TerrainDTO> terrainMetadata;
            [ShaderResource] public RWBuffer<float4> output;

            [Kernel(1, 1, 1)]
            public void Execute(uint3 id)
            {
                TerrainDTO meta = terrainMetadata[0];
                output[0] = new float4(meta.resolution.x, meta.chunkStride, meta.levels, meta.worldSpace);
                output[1] = new float4(meta.bufferOffset, meta.chunkInfoOffset, meta.size, meta.heightScale);
                output[2] = new float4(meta.position.x, meta.position.y, meta.position.z, meta.gridSize);
                output[3] = new float4(meta.chunkSize, meta.lodBaseRadius, meta.interpolation, meta.hasErosion);
                output[4] = new float4(meta.lodCenter.x, meta.lodCenter.y, meta.frequency, meta.heightAmp);
            }
        }

        private static void ProbeTerrainMetadata(TerrainDTO meta)
        {
            try
            {
                using DivisionComputeContext context = new();
                using StructuredBuffer<TerrainDTO> metaBuffer = context.CreateStructuredBuffer([meta]);
                using RWBuffer<float4> output = context.CreateRWBuffer<float4>(5);
                using DivisionShader shader = context.CompileShader(typeof(TerrainMetadataProbe));
                shader.SetStructuredBuffer("terrainMetadata", metaBuffer);
                shader.SetRWBuffer("output", output);
                shader.Dispatch2D(shader.FindKernel("Execute"), 1, 1);
                float4[] gpu = output.GetData(context.Context);

                Console.WriteLine($"  gpu meta: res={gpu[0].x} stride={gpu[0].y} levels={gpu[0].z} worldSpace={gpu[0].w}");
                Console.WriteLine($"  gpu meta: bufferOffset={gpu[1].x} infoOffset={gpu[1].y} size={gpu[1].z} heightScale={gpu[1].w}");
                Console.WriteLine($"  gpu meta: pos=({gpu[2].x},{gpu[2].y},{gpu[2].z}) gridSize={gpu[2].w}");
                Console.WriteLine($"  gpu meta: chunkSize={gpu[3].x} baseRadius={gpu[3].y} interpolation={gpu[3].z} erosion={gpu[3].w}");
                Console.WriteLine($"  gpu meta: lodCenter=({gpu[4].x},{gpu[4].y}) frequency={gpu[4].z} heightAmp={gpu[4].w}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  gpu meta probe failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Reads the terrain material block of <see cref="TerrainDTO"/> back from the GPU.
        /// The material fields were appended to a struct that is uploaded as a structured
        /// buffer, so a packing difference between C# and HLSL would silently feed the
        /// shader the wrong texture indices or masks; this compares every field.
        /// </summary>
        [Shader]
        public struct TerrainMaterialProbe
        {
            [ShaderResource] public StructuredBuffer<TerrainDTO> terrainMetadata;
            [ShaderResource] public RWBuffer<float4> output;

            [Kernel(1, 1, 1)]
            public void Execute(uint3 id)
            {
                TerrainDTO meta = terrainMetadata[0];
                output[0] = new float4(meta.hasTerrainMaterial, meta.groundAlbedoTex,
                    meta.cliffAlbedoTex, meta.snowAlbedoTex);
                output[1] = new float4(meta.groundNormalTex, meta.groundRoughTex,
                    meta.cliffNormalTex, meta.cliffRoughTex);
                output[2] = new float4(meta.snowNormalTex, meta.snowRoughTex, 0f, 0f);
                output[3] = meta.groundColor;
                output[4] = meta.cliffColor;
                output[5] = meta.snowColor;
                output[6] = meta.groundParams;
                output[7] = meta.cliffParams;
                output[8] = meta.snowParams;
                output[9] = meta.cliffMask;
                output[10] = meta.snowMask;
                output[11] = meta.detailParams;
                output[12] = new float4(meta.grassEnabled, meta.grassParams.x,
                    meta.grassParams.y, meta.grassParams.z);
                output[13] = meta.grassWind;
                output[14] = meta.grassColorA;
                output[15] = meta.grassColorB;
                output[16] = meta.grassMask;
                output[17] = new float4(meta.grassParams.w, meta.grassParams2.w,
                    meta.grassShape.x, meta.grassShape.y);
                output[18] = new float4(meta.grassCastShadows, meta.grassParams2.x,
                    meta.grassParams2.y, meta.grassParams2.z);
                output[19] = meta.grassParams3;
                output[20] = new float4(meta.seedOffset.x, meta.seedOffset.y,
                    meta.erosionOffset.x, meta.erosionOffset.y);
                output[21] = new float4(meta.terrainCurveEnabled,
                    meta.terrainCurve0.x, meta.terrainCurve0.w, meta.terrainCurve1.y);
                output[22] = new float4(meta.grassCurveEnabled,
                    meta.grassCurve0.x, meta.grassCurve3.w, meta.grassCurve2.z);
                output[23] = new float4(meta.heightFloor, 0f, 0f, 0f);
            }
        }

        /// <summary>
        /// Compares the CPU-side terrain material metadata with what the GPU reads.
        /// </summary>
        /// <returns>Pass/fail plus a description of the first mismatch.</returns>
        private static (bool Pass, string Detail) ProbeTerrainMaterial(TerrainDTO meta)
        {
            try
            {
                using DivisionComputeContext context = new();
                using StructuredBuffer<TerrainDTO> metaBuffer = context.CreateStructuredBuffer([meta]);
                using RWBuffer<float4> output = context.CreateRWBuffer<float4>(24);
                using DivisionShader shader = context.CompileShader(typeof(TerrainMaterialProbe));
                shader.SetStructuredBuffer("terrainMetadata", metaBuffer);
                shader.SetRWBuffer("output", output);
                shader.Dispatch2D(shader.FindKernel("Execute"), 1, 1);
                float4[] gpu = output.GetData(context.Context);

                List<(string Name, float Expected, float Actual)> fields = [];
                void Add(string name, float expected, float actual) => fields.Add((name, expected, actual));

                Add("hasTerrainMaterial", meta.hasTerrainMaterial, gpu[0].x);
                Add("groundAlbedoTex", meta.groundAlbedoTex, gpu[0].y);
                Add("cliffAlbedoTex", meta.cliffAlbedoTex, gpu[0].z);
                Add("snowAlbedoTex", meta.snowAlbedoTex, gpu[0].w);
                Add("groundNormalTex", meta.groundNormalTex, gpu[1].x);
                Add("groundRoughTex", meta.groundRoughTex, gpu[1].y);
                Add("cliffNormalTex", meta.cliffNormalTex, gpu[1].z);
                Add("cliffRoughTex", meta.cliffRoughTex, gpu[1].w);
                Add("snowNormalTex", meta.snowNormalTex, gpu[2].x);
                Add("snowRoughTex", meta.snowRoughTex, gpu[2].y);

                Add("groundColor.r", meta.groundColor.x, gpu[3].x);
                Add("groundColor.g", meta.groundColor.y, gpu[3].y);
                Add("groundColor.b", meta.groundColor.z, gpu[3].z);
                Add("cliffColor.r", meta.cliffColor.x, gpu[4].x);
                Add("snowColor.g", meta.snowColor.y, gpu[5].y);
                Add("groundParams.x", meta.groundParams.x, gpu[6].x);
                Add("groundParams.y", meta.groundParams.y, gpu[6].y);
                Add("groundParams.z", meta.groundParams.z, gpu[6].z);
                Add("cliffParams.x", meta.cliffParams.x, gpu[7].x);
                Add("cliffParams.z", meta.cliffParams.z, gpu[7].z);
                Add("snowParams.x", meta.snowParams.x, gpu[8].x);
                Add("snowParams.y", meta.snowParams.y, gpu[8].y);
                Add("snowParams.z", meta.snowParams.z, gpu[8].z);
                Add("cliffMask.x", meta.cliffMask.x, gpu[9].x);
                Add("cliffMask.y", meta.cliffMask.y, gpu[9].y);
                Add("snowMask.x", meta.snowMask.x, gpu[10].x);
                Add("snowMask.y", meta.snowMask.y, gpu[10].y);
                Add("snowMask.z", meta.snowMask.z, gpu[10].z);
                Add("snowMask.w", meta.snowMask.w, gpu[10].w);
                Add("detailParams.x", meta.detailParams.x, gpu[11].x);
                Add("detailParams.y", meta.detailParams.y, gpu[11].y);
                Add("detailParams.z", meta.detailParams.z, gpu[11].z);

                Add("grassEnabled", meta.grassEnabled, gpu[12].x);
                Add("grassParams.x", meta.grassParams.x, gpu[12].y);
                Add("grassParams.y", meta.grassParams.y, gpu[12].z);
                Add("grassParams.z", meta.grassParams.z, gpu[12].w);
                Add("grassParams.w", meta.grassParams.w, gpu[17].x);
                Add("grassWind.x", meta.grassWind.x, gpu[13].x);
                Add("grassWind.y", meta.grassWind.y, gpu[13].y);
                Add("grassWind.z", meta.grassWind.z, gpu[13].z);
                Add("grassWind.w", meta.grassWind.w, gpu[13].w);
                Add("grassColorA.r", meta.grassColorA.x, gpu[14].x);
                Add("grassColorA.b", meta.grassColorA.z, gpu[14].z);
                Add("grassColorB.g", meta.grassColorB.y, gpu[15].y);
                Add("grassMask.x", meta.grassMask.x, gpu[16].x);
                Add("grassMask.y", meta.grassMask.y, gpu[16].y);
                Add("grassMask.z", meta.grassMask.z, gpu[16].z);
                Add("grassMask.w", meta.grassMask.w, gpu[16].w);
                Add("grassParams2.x", meta.grassParams2.x, gpu[18].y);
                Add("grassParams2.y", meta.grassParams2.y, gpu[18].z);
                Add("grassParams2.z", meta.grassParams2.z, gpu[18].w);
                Add("grassParams2.w", meta.grassParams2.w, gpu[17].y);
                Add("grassShape.x", meta.grassShape.x, gpu[17].z);
                Add("grassShape.y", meta.grassShape.y, gpu[17].w);
                Add("grassCastShadows", meta.grassCastShadows, gpu[18].x);
                Add("grassParams3.x", meta.grassParams3.x, gpu[19].x);
                Add("grassParams3.y", meta.grassParams3.y, gpu[19].y);
                Add("grassParams3.z", meta.grassParams3.z, gpu[19].z);
                Add("seedOffset.x", meta.seedOffset.x, gpu[20].x);
                Add("seedOffset.y", meta.seedOffset.y, gpu[20].y);
                Add("erosionOffset.x", meta.erosionOffset.x, gpu[20].z);
                Add("erosionOffset.y", meta.erosionOffset.y, gpu[20].w);
                Add("terrainCurveEnabled", meta.terrainCurveEnabled, gpu[21].x);
                Add("terrainCurve0.x", meta.terrainCurve0.x, gpu[21].y);
                Add("terrainCurve0.w", meta.terrainCurve0.w, gpu[21].z);
                Add("terrainCurve1.y", meta.terrainCurve1.y, gpu[21].w);
                Add("grassCurveEnabled", meta.grassCurveEnabled, gpu[22].x);
                Add("grassCurve0.x", meta.grassCurve0.x, gpu[22].y);
                Add("grassCurve3.w", meta.grassCurve3.w, gpu[22].z);
                Add("grassCurve2.z", meta.grassCurve2.z, gpu[22].w);
                Add("heightFloor", meta.heightFloor, gpu[23].x);

                foreach ((string name, float expected, float actual) in fields)
                {
                    if (!float.IsFinite(actual)) return (false, $"{name}: GPU read a non-finite value");
                    if (math.abs(expected - actual) > 1e-4f)
                        return (false, $"{name}: CPU={expected} GPU={actual}");
                }

                return (true, $"{fields.Count} material fields match the CPU value");
            }
            catch (Exception ex)
            {
                return (false, $"probe failed: {ex.Message}");
            }
        }

        #endregion
    }
}
