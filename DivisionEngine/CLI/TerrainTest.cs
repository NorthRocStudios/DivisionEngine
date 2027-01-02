
//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// `DivisionEngine.Editor.exe --cli terrain <command>` - terrain tests and capture.
//

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using DivisionEngine.Components;
using DivisionEngine.Components.Lights;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Components.SDFs.Primitives;
using DivisionEngine.MathUtilities;
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.Projects.Assets;
using DivisionEngine.Rendering;
using DivisionEngine.Rendering.Terrain;
using DivisionEngine.Serialization;
using DivisionEngine.Systems;
using SkiaSharp;
using Environment = DivisionEngine.Components.Environment;
using static DivisionEngine.Editor.CliArgs;
using static DivisionEngine.Editor.CliPng;

namespace DivisionEngine.Editor
{
    /// <summary>Terrain CLI: unit checks, GPU bake conformance, streaming, capture and refraction regression.</summary>
    internal static class TerrainTest
    {
        public static bool Run(string[] args)
        {
            string command = args.Length > 2 ? args[2].ToLowerInvariant() : "help";
            try
            {
                switch (command)
                {
                    case "unit": return RunUnit(args);
                    case "gputest": return RunGpuTest(args);
                    case "stream": return RunStream(args);
                    case "shot": return RunShot(args);
                    case "glass": return RunGlass(args);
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

                Usage: DivisionEngine.Editor.exe --cli terrain <command> [options]

                Commands:
                  unit     Core CPU/GPU terrain checks (height, curves, sampling,
                           chunks, LOD, material conversion)
                  gputest  Compare CPU and GPU chunk baking
                  stream   Stream an infinite terrain on the GPU and verify it
                  shot     Render one terrain frame to PNG
                           --out file --width N --height N --fixed-frame N --seed N
                           --textures none|flat|procedural  --infinite  --fixed-quadtree
                           --no-shadows  --show-bounds  --debug-mode N
                           --pos x,y,z --look x,y,z --fov F
                           --terrain-size/height/seed/scale/octaves/curve-power ...
                           --micro-relief/--no-micro-relief --micro-relief-strength F
                           --micro-relief-scale F --micro-relief-octaves N
                           --terrain-detail 0|1|2 --mask-warp F --mask-footprint F
                           --rock-detail/strata/fracture/lichen/moss/wetness F
                           --outcrop-amount F --snow-patchiness/aspect/gully F
                           --ground-detail F --tundra-amount F --alpine-light
                  glass    Refraction-over-terrain regression
                           --width N --height N --out dir --glass-radius F
                  help     Show this message
                """);
        }

        #region options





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
                microRelief = !HasFlag(args, "--no-micro-relief"),
                microReliefStrength = GetFloat(args, "--micro-relief-strength", 2f),
                microReliefScale = GetFloat(args, "--micro-relief-scale", 11f),
                microReliefOctaves = GetInt(args, "--micro-relief-octaves", 4),
                fixedQuadtree = HasFlag(args, "--fixed-quadtree"),
                infinite = HasFlag(args, "--infinite"),
                erosion = !HasFlag(args, "--no-erosion"),
                levels = GetInt(args, "--levels", 9),
                chunkResolution = GetInt(args, "--chunk-resolution", 128),
                chunkSize = GetFloat(args, "--chunk-size", 40f),
                chunksPerLevel = GetInt(args, "--chunks-per-level", 3),
                smoothStartDistance = GetFloat(args, "--terrain-smooth", 0f),
            };

            // --terrain-curve-power F builds a simple y = x^F height remap curve for the
            // tools; the editor exposes the full curve field.
            float curvePower = GetFloat(args, "--terrain-curve-power", 1f);
            if (math.abs(curvePower - 1f) > 1e-4f)
                terrain.heightCurve = TerrainCurves.Power(curvePower);

            return terrain;
        }

        #endregion

        #region unit

        private sealed class CheckRun
        {
            private int _passed, _failed;

            public void Check(string name, Func<bool> check)
            {
                try
                {
                    if (check()) { _passed++; Console.WriteLine($"  PASS  {name}"); }
                    else { _failed++; Console.WriteLine($"  FAIL  {name}"); }
                }
                catch (Exception ex)
                {
                    _failed++;
                    Console.WriteLine($"  FAIL  {name} ({ex.GetType().Name}: {ex.Message})");
                    Console.WriteLine(ex.StackTrace);
                }
            }

            public void Check(string name, Func<(bool Pass, string Detail)> check)
            {
                try
                {
                    (bool pass, string detail) = check();
                    if (pass) { _passed++; Console.WriteLine($"  PASS  {name}"); }
                    else { _failed++; Console.WriteLine($"  FAIL  {name}"); }
                    if (detail.Length > 0) Console.WriteLine($"        {detail}");
                }
                catch (Exception ex)
                {
                    _failed++;
                    Console.WriteLine($"  FAIL  {name} ({ex.GetType().Name}: {ex.Message})");
                    Console.WriteLine(ex.StackTrace);
                }
            }

            public bool Finish(string label)
            {
                Console.WriteLine();
                Console.WriteLine($"{{\"checks\":{_passed + _failed},\"passed\":{_passed},\"failed\":{_failed}}}");
                Console.WriteLine(_failed == 0 ? $"{label}: PASS" : $"{label}: FAIL");
                DivisionCLI.SetExitCode(_failed == 0 ? 0 : 1);
                return true;
            }
        }

        private static bool RunUnit(string[] args)
        {
            CheckRun run = new();
            Console.WriteLine("Terrain unit checks");
            SDFTerrain baseTerrain = MakeTerrain(args);
            TerrainDTO meta = TerrainSystem.CreateMetadata(baseTerrain, default);

            run.Check("Base and eroded heights are finite, bounded and masked", () =>
            {
                for (int i = 0; i < 1200; i++)
                {
                    float x = (i % 50 - 25) * 31.7f;
                    float z = (i / 50 - 20) * 27.3f;
                    float3 b = TerrainRendering.BaseHeight(new float2(x, z), meta);
                    if (!float.IsFinite(b.x) || !float.IsFinite(b.y) || !float.IsFinite(b.z)
                        || math.abs(b.x) > meta.heightScale * 2f) return false;
                    float4 h = TerrainRendering.Heightmap(new float2(x, z), meta, out float ridge, out float erosion);
                    if (!float.IsFinite(h.x) || !float.IsFinite(h.y) || !float.IsFinite(h.z)
                        || ridge < 0f || ridge > 1f || erosion < 0f || erosion > 1f) return false;
                }
                return true;
            });

            run.Check("Height curve remaps height/slope and lowers the solid floor", () =>
            {
                SDFTerrain plain = MakeTerrain(args);
                plain.seed = 0; plain.erosion = false; plain.heightCurve = new Curve();
                TerrainDTO identity = TerrainSystem.CreateMetadata(plain, default);
                plain.heightCurve = TerrainCurves.Power(2f);
                TerrainDTO curved = TerrainSystem.CreateMetadata(plain, default);
                if (identity.terrainCurveEnabled != 0 || curved.terrainCurveEnabled != 1) return false;

                float unitToWorld = identity.heightScale / (identity.heightAmp * TerrainRendering.BASE_UNIT_AMPLITUDE);
                double maxHeightError = 0, maxSlopeError = 0;
                for (int i = 0; i < 300; i++)
                {
                    float x = (i % 20 - 10) * identity.size * 0.05f;
                    float z = (i / 20 - 7) * identity.size * 0.05f;
                    float4 a = TerrainRendering.Heightmap(new float2(x, z), identity, out _, out _);
                    float4 b = TerrainRendering.Heightmap(new float2(x, z), curved, out _, out _);
                    float t = math.saturate((a.x - identity.heightOffset - TerrainRendering.ErosionCenterOffset(identity)) / unitToWorld + 0.5f);
                    float2 lut = TerrainRendering.CurveLut(curved.terrainCurve0, curved.terrainCurve1,
                        curved.terrainCurve2, curved.terrainCurve3, t);
                    maxHeightError = System.Math.Max(maxHeightError,
                        System.Math.Abs(b.x - ((lut.x - 0.5f) * unitToWorld + curved.heightOffset + TerrainRendering.ErosionCenterOffset(curved))));
                    maxSlopeError = System.Math.Max(maxSlopeError, System.Math.Abs(b.y - a.y * lut.y));
                }
                float expectedFloor = -0.5f * unitToWorld + curved.heightOffset
                    + TerrainRendering.ErosionCenterOffset(curved) - curved.heightScale * 0.25f;
                return maxHeightError < identity.heightScale * 1e-4 && maxSlopeError < 1e-3
                    && math.abs(identity.heightScale - curved.heightScale) < 1e-5f
                    && math.abs(identity.heightFloor + identity.heightScale * 3f) < 1e-3f
                    && math.abs(curved.heightFloor - expectedFloor) < 1e-2f
                    && curved.heightFloor < -curved.heightScale * 3f;
            });

            run.Check("Editing the terrain height curve rebakes the live heightmap", () =>
            {
                World world = new("terrain-curve-edit");
                WorldManager.SetWorld(world);
                WorldManager.SwitchWorld(world.Name);
                uint entity = world.CreateTransformEntity("Terrain");
                SDFTerrain editable = new()
                {
                    size = 300f, height = 90f, frequency = 0.002f, heightmapSize = 128, erosion = false,
                    fixedQuadtree = false,
                };
                world.AddComponent(entity, editable);
                world.AddComponent(entity, new SDFTerrainMaterial());
                TerrainSystem system = new();
                try
                {
                    float Height(float x, float z) => TerrainSystem.TryGetTerrainMetadata(entity, out TerrainDTO m)
                        ? TerrainSampling.Sample(m, TerrainSystem.AllTerrainData!, TerrainSystem.AllTerrainChunkInfo!,
                            new float2(x, z), out _, out _).x : float.NaN;
                    system.Render();
                    float beforeA = Height(10f, 10f), beforeB = Height(-40f, 25f);
                    editable.heightCurve = Curve.Linear(0f, 0f, 1f, 1f);
                    system.Render();
                    float linearA = Height(10f, 10f);
                    editable.heightCurve = TerrainCurves.Power(2f);
                    system.Render();
                    float curvedA = Height(10f, 10f), curvedB = Height(-40f, 25f);
                    editable.heightCurve = Curve.Linear(0f, 0f, 1f, 1f);
                    system.Render();
                    float restoredA = Height(10f, 10f);
                    return math.abs(linearA - beforeA) < 1e-3f && math.abs(curvedA - beforeA) > 1f
                        && math.abs(curvedB - beforeB) > 1f && curvedA != curvedB
                        && math.abs(restoredA - beforeA) < 1e-3f;
                }
                finally
                {
                    world.DestroyEntity(entity);
                    system.Render();
                    WorldManager.ClearAllWorlds();
                }
            });

            run.Check("Height curves survive the world serialization round-trip", () =>
            {
                SDFTerrain authored = new() { heightCurve = TerrainCurves.Power(2.3f), seed = 11, terrainScale = 4f };
                SDFTerrainMaterial authoredMaterial = new() { grassHeightCurve = TerrainCurves.Power(0.45f) };
                SDFTerrain loaded = new();
                Serialization.Deserialize.SetComponentProperties(loaded, Serialization.Serialize.Component(authored));
                SDFTerrainMaterial loadedMaterial = new();
                Serialization.Deserialize.SetComponentProperties(loadedMaterial, Serialization.Serialize.Component(authoredMaterial));
                bool kept = TerrainCurves.Signature(loaded.heightCurve) == TerrainCurves.Signature(authored.heightCurve)
                    && TerrainCurves.Signature(loadedMaterial.grassHeightCurve) == TerrainCurves.Signature(authoredMaterial.grassHeightCurve)
                    && loaded.seed == 11 && math.abs(loaded.terrainScale - 4f) < 1e-5f;
                return kept && TerrainCurves.IsIdentity(new SDFTerrain().heightCurve)
                    && TerrainCurves.IsIdentity(new SDFTerrainMaterial().grassHeightCurve);
            });

            run.Check("Height helpers are accurate and bilinear sampling returns exact slopes", () =>
            {
                // Catmull-Rom: control points, C1 continuity, and accuracy against bilinear.
                float a0 = 3.25f, b0 = -1.5f, c0 = 7.75f, d0 = 0.125f;
                if (math.abs(TerrainRendering.CatmullRom(a0, b0, c0, d0, 0f) - b0) > 1e-5f
                    || math.abs(TerrainRendering.CatmullRom(a0, b0, c0, d0, 1f) - c0) > 1e-5f) return false;
                float a1 = 1f, b1 = 3f, c1 = 2f, d1 = 5f, e1 = 0.5f;
                if (math.abs(TerrainRendering.CatmullRom(b1, c1, d1, e1, 0f)
                    - TerrainRendering.CatmullRom(a1, b1, c1, d1, 1f)) > 1e-5f) return false;
                int n = 9;
                float[] data = new float[n * n];
                float F(float x, float z) => math.sin(x * 0.9f) * math.cos(z * 0.8f);
                for (int y = 0; y < n; y++) for (int x = 0; x < n; x++) data[y * n + x] = F(x, y);
                float bilinearError = 0f, cubicError = 0f;
                for (int sample = 0; sample < 200; sample++)
                {
                    float tx = 1.5f + (sample * 0.37f) % (n - 5f), ty = 1.5f + (sample * 0.61f) % (n - 5f);
                    int x0 = (int)math.floor(tx), y0 = (int)math.floor(ty);
                    float fx = tx - x0, fy = ty - y0, truth = F(tx, ty);
                    float bilinear = math.lerp(math.lerp(data[y0 * n + x0], data[y0 * n + x0 + 1], fx),
                        math.lerp(data[(y0 + 1) * n + x0], data[(y0 + 1) * n + x0 + 1], fx), fy);
                    float r0 = TerrainRendering.CatmullRom(data[(y0 - 1) * n + x0 - 1], data[(y0 - 1) * n + x0], data[(y0 - 1) * n + x0 + 1], data[(y0 - 1) * n + x0 + 2], fx);
                    float r1 = TerrainRendering.CatmullRom(data[y0 * n + x0 - 1], data[y0 * n + x0], data[y0 * n + x0 + 1], data[y0 * n + x0 + 2], fx);
                    float r2 = TerrainRendering.CatmullRom(data[(y0 + 1) * n + x0 - 1], data[(y0 + 1) * n + x0], data[(y0 + 1) * n + x0 + 1], data[(y0 + 1) * n + x0 + 2], fx);
                    float r3 = TerrainRendering.CatmullRom(data[(y0 + 2) * n + x0 - 1], data[(y0 + 2) * n + x0], data[(y0 + 2) * n + x0 + 1], data[(y0 + 2) * n + x0 + 2], fx);
                    cubicError += math.abs(TerrainRendering.CatmullRom(r0, r1, r2, r3, fy) - truth);
                    bilinearError += math.abs(bilinear - truth);
                }
                if (cubicError >= bilinearError * 0.75f) return false;

                // Bilinear derives its normal from the bilinear patch, not the stored analytic slopes.
                float4 b00 = new(1f, 3f, -2f, 0.2f), b10 = new(4f, 7f, 5f, 0.4f), b01 = new(2f, -4f, 1f, 0.6f), b11 = new(6f, 2f, -3f, 0.8f);
                float bx = 2.5f, bz = 4f, ut = 0.37f, vt = 0.62f;
                float4 bs = TerrainRendering.BilinearTerrain4(b00, b10, b01, b11, ut, vt, bx, bz);
                return math.abs(bs.x - math.lerp(math.lerp(b00.x, b10.x, ut), math.lerp(b01.x, b11.x, ut), vt)) < 1e-5f
                    && math.abs(bs.y - ((b10.x - b00.x) * (1f - vt) + (b11.x - b01.x) * vt) / bx) < 1e-5f
                    && math.abs(bs.z - ((b01.x - b00.x) * (1f - ut) + (b11.x - b10.x) * ut) / bz) < 1e-5f;
            });

            run.Check("Quadtree slots are unique, stable and cover the camera", () =>
            {
                List<TerrainChunkKey> desired = [];
                int gridSize = 5;
                for (int step = 0; step < 20; step++)
                {
                    float2 camera = new(step * 17.3f - 120f, step * -9.1f);
                    TerrainClipmap.CollectDesiredChunks(camera, new float2(0f, 0f), 16f, 6, gridSize, desired);
                    HashSet<int> slots = [];
                    HashSet<TerrainChunkKey> keys = [];
                    foreach (TerrainChunkKey key in desired)
                    {
                        if (!slots.Add(TerrainClipmap.SlotIndex(key.Level, key.ChunkX, key.ChunkZ, gridSize))
                            || !keys.Add(key)) return false;
                    }
                    if (desired.Count != 6 * gridSize * gridSize) return false;
                    for (int level = 0; level < 6; level++)
                    {
                        float levelSize = TerrainClipmap.LevelSize(16f, level);
                        int cx = TerrainClipmap.ChunkCoord(camera.x, 0f, levelSize);
                        int cz = TerrainClipmap.ChunkCoord(camera.y, 0f, levelSize);
                        bool found = false;
                        foreach (TerrainChunkKey key in desired)
                            if (key.Level == level && key.ChunkX == cx && key.ChunkZ == cz) { found = true; break; }
                        if (!found) return false;
                    }
                }
                return true;
            });

            run.Check("Fixed terrain GPU sampling matches the analytic height field", () =>
            {
                SDFTerrain t = MakeTerrain(args);
                t.infinite = false; t.fixedQuadtree = false; t.erosion = false; t.size = 200f; t.heightmapSize = 256; t.frequency = 0.004f;
                TerrainDTO m = TerrainSystem.CreateMetadata(t, default);
                m.bufferOffset = 0; m.chunkInfoOffset = 0;
                int stride = m.chunkStride;
                float4[] data = TerrainChunkBaker.BakeChunk(m, new float2(-t.size, -t.size), m.chunkSize, m.resolution.x, stride);
                int4[] info = [new int4(0, 0, 1, 0)];
                double sumHeight = 0, sumSlope = 0;
                float maxHeight = 0f, maxSlope = 0f;
                int missing = 0;
                for (int i = 0; i < 600; i++)
                {
                    float x = (i * 37 % 200 - 100) / 100f * t.size * 0.95f;
                    float z = (i * 53 % 200 - 100) / 100f * t.size * 0.95f;
                    float4 s = TerrainSampling.Sample(m, data, info, new float2(x, z), out int found, out _);
                    if (found == 0) { missing++; continue; }
                    // The bake band-limits micro relief to its texel footprint, so the analytic
                    // comparison must use the same footprint; otherwise it compares a finer
                    // unbaked heightfield against the intentionally filtered one.
                    float texelWorldSize = m.chunkSize / math.max(m.resolution.x - 1, 1);
                    float4 truth = TerrainRendering.HeightmapLod(new float2(x, z), m, texelWorldSize, out _, out _);
                    float he = math.abs(s.x - truth.x), se = math.max(math.abs(s.y - truth.y), math.abs(s.z - truth.z));
                    maxHeight = math.max(maxHeight, he); maxSlope = math.max(maxSlope, se);
                    sumHeight += he; sumSlope += se;
                }
                int count = 600 - missing;
                return missing == 0 && sumHeight / count < t.height * 0.002 && maxHeight < t.height * 0.02
                    && sumSlope / count < 0.1;
            });

            run.Check("Fixed quadtree uses bounded LOD chunks and matches the height field", () =>
            {
                SDFTerrain t = MakeTerrain(args);
                t.infinite = false; t.fixedQuadtree = true; t.levels = 4; t.chunksPerLevel = 3;
                t.chunkResolution = 32; t.chunkSize = 8f; t.size = 20f;
                t.height = 30f; t.frequency = 0.01f; t.erosion = false;
                // This check measures bilinear quadtree sampling error against the analytic
                // field; micro relief is covered by its own band-limit check and gputest, so
                // keep the smooth field here to retain the tight sampling tolerance.
                t.microRelief = false;
                TerrainDTO m = TerrainSystem.CreateMetadata(t, default);
                if (m.worldSpace != 0 || m.levels != 4 || m.gridSize != 3
                    || System.Math.Abs(m.lodBaseRadius - 12f) > 1e-4f) return false;
                m.bufferOffset = 0; m.chunkInfoOffset = 0; m.lodCenter = new float2(0f, 0f);
                int slots = m.levels * m.gridSize * m.gridSize;
                int stride = m.chunkStride;
                float4[] data = new float4[slots * stride * stride];
                int4[] info = new int4[slots];
                for (int i = 0; i < slots; i++) info[i] = new int4(int.MinValue, int.MinValue, 0, 0);
                float2 anchor = new float2(-t.size, -t.size);
                List<TerrainChunkKey> desired = [];
                TerrainClipmap.CollectDesiredChunks(m.lodCenter, anchor, m.chunkSize, m.levels, m.gridSize, desired);
                int baked = 0;
                foreach (TerrainChunkKey key in desired)
                {
                    float levelSize = TerrainClipmap.LevelSize(m.chunkSize, key.Level);
                    float x0 = anchor.x + key.ChunkX * levelSize;
                    float z0 = anchor.y + key.ChunkZ * levelSize;
                    if (x0 + levelSize <= -t.size || x0 >= t.size || z0 + levelSize <= -t.size || z0 >= t.size)
                        continue;
                    float4[] chunk = TerrainChunkBaker.BakeChunk(m, new float2(x0, z0), levelSize,
                        m.resolution.x, stride);
                    int slot = TerrainClipmap.SlotIndex(key.Level, key.ChunkX, key.ChunkZ, m.gridSize);
                    Array.Copy(chunk, 0, data, slot * stride * stride, chunk.Length);
                    info[slot] = new int4(key.ChunkX, key.ChunkZ, 1, 0);
                    baked++;
                }
                if (baked == 0 || baked >= slots) return false;

                double sumHeight = 0; int missing = 0; int usedLevels = 0;
                HashSet<int> levelsSeen = [];
                for (int i = 0; i < 600; i++)
                {
                    float x = (i * 37 % 200 - 100) / 100f * t.size * 0.98f;
                    float z = (i * 53 % 200 - 100) / 100f * t.size * 0.98f;
                    float4 s = TerrainSampling.Sample(m, data, info, new float2(x, z), out int found, out int level);
                    if (found == 0) { missing++; continue; }
                    // Compare like for like: the chunk was baked at this LOD's texel footprint,
                    // which band-limits the micro-relief octaves it can represent.
                    float levelSizeAtSample = TerrainClipmap.LevelSize(m.chunkSize, level);
                    float sampleTexel = levelSizeAtSample / math.max(m.resolution.x - 1, 1);
                    float4 truth = TerrainRendering.HeightmapLod(new float2(x, z), m, sampleTexel, out _, out _);
                    sumHeight += math.abs(s.x - truth.x);
                    levelsSeen.Add(level); usedLevels = math.max(usedLevels, level);
                }
                // The edge of the square clamps to the nearest chunk; the height field stays
                // continuous there and the sampler never reports a hole inside the bounds.
                float4 edge = TerrainSampling.Sample(m, data, info, new float2(t.size * 0.999f, 3f), out int edgeFound, out _);
                float4 outside = TerrainSampling.Sample(m, data, info, new float2(t.size + 5f, 3f), out int outsideFound, out _);
                return missing == 0 && edgeFound == 1 && outsideFound == 1
                    && sumHeight / 600.0 < t.height * 0.02
                    && levelsSeen.Count >= 2 && usedLevels > 0
                    && math.abs(edge.x - outside.x) < 1e-3f;
            });

            run.Check("Infinite quadtree sampling finds the right LOD and falls back", () =>
            {
                SDFTerrain t = MakeTerrain(args);
                t.infinite = true; t.levels = 4; t.chunksPerLevel = 3; t.chunkResolution = 32; t.chunkSize = 8f;
                t.height = 30f; t.frequency = 0.01f; t.erosion = false;
                TerrainDTO m = TerrainSystem.CreateMetadata(t, default);
                m.bufferOffset = 0; m.chunkInfoOffset = 0; m.lodCenter = new float2(12.3f, -7.4f);
                int slots = m.levels * m.gridSize * m.gridSize;
                int stride = m.chunkStride;
                float4[] data = new float4[slots * stride * stride];
                int4[] info = new int4[slots];
                for (int i = 0; i < slots; i++) info[i] = new int4(int.MinValue, int.MinValue, 0, 0);
                List<TerrainChunkKey> desired = [];
                TerrainClipmap.CollectDesiredChunks(m.lodCenter, new float2(0f), m.chunkSize, m.levels, m.gridSize, desired);
                foreach (TerrainChunkKey key in desired)
                {
                    float levelSize = TerrainClipmap.LevelSize(m.chunkSize, key.Level);
                    float4[] chunk = TerrainChunkBaker.BakeChunk(m, new float2(key.ChunkX * levelSize, key.ChunkZ * levelSize), levelSize, m.resolution.x, stride);
                    int slot = TerrainClipmap.SlotIndex(key.Level, key.ChunkX, key.ChunkZ, m.gridSize);
                    Array.Copy(chunk, 0, data, slot * stride * stride, chunk.Length);
                    info[slot] = new int4(key.ChunkX, key.ChunkZ, 1, 0);
                }
                float4 at = TerrainSampling.Sample(m, data, info, m.lodCenter, out int found, out int level);
                float4 truth = TerrainRendering.Heightmap(m.lodCenter + new float2(m.position.x, m.position.z), m, out _, out _);
                TerrainSampling.Sample(m, data, info, new float2(4000f, 4000f), out int foundFar, out int levelFar);
                int slot0 = TerrainClipmap.SlotIndex(0, (int)math.floor(m.lodCenter.x / m.chunkSize), (int)math.floor(m.lodCenter.y / m.chunkSize), m.gridSize);
                info[slot0] = new int4(int.MinValue, int.MinValue, 0, 0);
                TerrainSampling.Sample(m, data, info, m.lodCenter, out int foundFallback, out int levelFallback);
                return found == 1 && level == 0 && math.abs(at.x - truth.x) < t.height * 0.1f
                    && foundFar == 1 && foundFallback == 1 && levelFallback > 0;
            });

            run.Check("Layer weights, LOD, UVs and normals stay stable", () =>
            {
                float4 cliffMask = new(0.3f, 0.6f, 0f, 0f), snowMask = new(0.7f, 0.9f, 0.45f, 0.2f);
                float3 flat = TerrainRendering.TerrainLayerWeights(1f, 0.3f, cliffMask, snowMask);
                float3 cliff = TerrainRendering.TerrainLayerWeights(0.1f, 0.3f, cliffMask, snowMask);
                float3 peak = TerrainRendering.TerrainLayerWeights(1f, 1f, cliffMask, snowMask);
                float3 steep = TerrainRendering.TerrainLayerWeights(0.05f, 1f, cliffMask, snowMask);
                if (math.abs(flat.x + flat.y + flat.z - 1f) > 1e-4f || math.abs(cliff.x + cliff.y + cliff.z - 1f) > 1e-4f
                    || math.abs(peak.x + peak.y + peak.z - 1f) > 1e-4f || math.abs(steep.x + steep.y + steep.z - 1f) > 1e-4f
                    || flat.x < 0.99f || cliff.y < 0.99f || peak.z < 0.99f || steep.y < 0.5f) return false;

                foreach (float4 cm in new[] { new float4(0.5f, 0.5f, 0f, 0f), new float4(0.6f, 0.3f, 0f, 0f), new float4(0f, 0f, 0f, 0f) })
                    foreach (float4 sm in new[] { new float4(0.5f, 0.5f, 0.5f, 0.5f), new float4(0.9f, 0.2f, 0.95f, 1f), new float4(0f, 0f, 0f, 0f) })
                        for (int i = 0; i <= 8; i++)
                        {
                            float3 w = TerrainRendering.TerrainLayerWeights(i / 8f, i / 8f, cm, sm);
                            if (!float.IsFinite(w.x) || !float.IsFinite(w.y) || !float.IsFinite(w.z)
                                || w.x < -1e-4f || w.y < -1e-4f || w.z < -1e-4f || math.abs(w.x + w.y + w.z - 1f) > 1e-3f) return false;
                        }
                if (TerrainRendering.LodLevel(1f, 60f, 8) != 0 || TerrainRendering.LodLevel(70f, 60f, 8) != 0
                    || TerrainRendering.LodLevel(121f, 60f, 8) != 1 || TerrainRendering.LodLevel(100000f, 60f, 8) != 7) return false;

                float2 wallX = TerrainRendering.TerrainCliffUv(new float3(3f, 5f, 7f), new float3(1f, 0f, 0f), 0.1f, 1f);
                float2 wallZ = TerrainRendering.TerrainCliffUv(new float3(3f, 5f, 7f), new float3(0f, 0f, 1f), 0.1f, 1f);
                if (math.abs(wallX.x - 0.7f) > 1e-5f || math.abs(wallX.y - 0.5f) > 1e-5f
                    || math.abs(wallZ.x - 0.3f) > 1e-5f || math.abs(wallZ.y - 0.5f) > 1e-5f) return false;

                float3 up = new(0f, 1f, 0f), flatNm = new(0.5f, 0.5f, 1f), tilted = new(1f, 0.5f, 1f);
                float3 neutral = TerrainRendering.TerrainPlanarNormal(up, new float4(flatNm, 1f), 1f);
                float3 neutralCliff = TerrainRendering.TerrainCliffNormal(up, new float4(flatNm, 1f), 1f);
                float3 tiltedNm = TerrainRendering.TerrainPlanarNormal(up, new float4(tilted, 1f), 1f);
                float3 degenerate = TerrainRendering.TerrainCliffNormal(math.normalize(new float3(1f, 0f, 1f)), new float4(tilted, 1f), 1f);
                return math.length(neutral - up) < 1e-4f && math.length(neutralCliff - up) < 1e-4f
                    && math.abs(math.length(tiltedNm) - 1f) < 1e-4f && tiltedNm.x > 0.5f
                    && math.abs(math.length(degenerate) - 1f) < 1e-4f
                    && float.IsFinite(degenerate.x) && float.IsFinite(degenerate.y) && float.IsFinite(degenerate.z);
            });

            run.Check("Cliff projection weights and dual UVs keep the slope gradient", () =>
            {
                // +X wall -> X projection, +Z wall -> Z projection, 45 degree face -> both.
                float2 wX = TerrainRendering.TerrainCliffWeights(new float3(1f, 0f, 0f));
                float2 wZ = TerrainRendering.TerrainCliffWeights(new float3(0f, 0f, 1f));
                float3 diagonal = math.normalize(new float3(1f, 0f, 1f));
                float2 wDiag = TerrainRendering.TerrainCliffWeights(diagonal);
                float2 wFlat = TerrainRendering.TerrainCliffWeights(new float3(0f, 1f, 0f));
                float2 wZero = TerrainRendering.TerrainCliffWeights(new float3(0f));
                if (math.abs(wX.x - 1f) > 1e-5f || math.abs(wX.y) > 1e-5f
                    || math.abs(wZ.x) > 1e-5f || math.abs(wZ.y - 1f) > 1e-5f
                    || math.abs(wDiag.x - 0.5f) > 1e-5f || math.abs(wDiag.y - 0.5f) > 1e-5f
                    || math.abs(wFlat.x - 0.5f) > 1e-5f || math.abs(wFlat.y - 0.5f) > 1e-5f
                    || math.abs(wZero.x - 0.5f) > 1e-5f || math.abs(wZero.y - 0.5f) > 1e-5f) return false;

                // U runs along +Z for the facing-X projection and +X for the facing-Z one;
                // V is world height scaled by scale * max(strataScale, 1e-3).
                float3 p = new(3f, 5f, 7f);
                float2 uvX = TerrainRendering.TerrainCliffUvX(p, 0.1f, 1f);
                float2 uvZ = TerrainRendering.TerrainCliffUvZ(p, 0.1f, 1f);
                if (math.abs(uvX.x - 0.7f) > 1e-5f || math.abs(uvX.y - 0.5f) > 1e-5f
                    || math.abs(uvZ.x - 0.3f) > 1e-5f || math.abs(uvZ.y - 0.5f) > 1e-5f
                    || math.abs(TerrainRendering.TerrainCliffUvX(p, 0.1f, 0f).y - 5e-4f) > 1e-7f) return false;

                // Move along the 45 degree face in the horizontal direction where the old
                // lerp(x, z) U gradient was zero: the averaged U collapses, but both new
                // projections advance and the dominant-axis legacy UV follows X.
                float3 inFace = math.normalize(new float3(1f, 0f, -1f));
                float3 p2 = p + inFace * 0.01f;
                float2 dUvX = TerrainRendering.TerrainCliffUvX(p2, 0.1f, 1f) - uvX;
                float2 dUvZ = TerrainRendering.TerrainCliffUvZ(p2, 0.1f, 1f) - uvZ;
                float oldDelta = math.lerp(p2.x, p2.z, 0.5f) - math.lerp(p.x, p.z, 0.5f);
                float2 legacyDelta = TerrainRendering.TerrainCliffUv(p2, diagonal, 0.1f, 1f)
                    - TerrainRendering.TerrainCliffUv(p, diagonal, 0.1f, 1f);
                return math.abs(dUvX.x) > 1e-4f && math.abs(dUvZ.x) > 1e-4f
                    && math.abs(dUvX.x + dUvZ.x) < 1e-5f
                    && math.abs(dUvX.y) < 1e-6f && math.abs(dUvZ.y) < 1e-6f
                    && math.abs(oldDelta) < 1e-6f
                    && math.abs(legacyDelta.x) > 1e-4f;
            });

            run.Check("Cliff normal maps follow each projection's +U and +V axes", () =>
            {
                float3 up = new(0f, 1f, 0f), diagonal = math.normalize(new float3(1f, 0f, 1f));
                float3 wallPX = new(1f, 0f, 0f), wallNX = new(-1f, 0f, 0f);
                float3 wallPZ = new(0f, 0f, 1f), wallNZ = new(0f, 0f, -1f);
                float4 neutral = new(0.5f, 0.5f, 1f, 1f);
                float4 uTilt = new(1f, 0.5f, 1f, 1f);
                float4 vTilt = new(0.5f, 1f, 1f, 1f);
                float3[] normals = [wallPX, wallNX, wallPZ, wallNZ, diagonal, up,
                    math.normalize(new float3(1f, 0f, -1f)), math.normalize(new float3(0f, 1f, 1f)),
                    math.normalize(new float3(1f, 1f, 0f))];
                bool unitFinite(float3 v) => float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z)
                    && math.abs(math.length(v) - 1f) < 1e-4f;

                // A neutral map must leave the normal unchanged, including for flat normals and
                // for projections whose U or V axis is parallel to the surface normal.
                foreach (float3 n in normals)
                    if (math.length(TerrainRendering.TerrainCliffNormalX(n, neutral, 1f) - n) > 1e-4f
                        || math.length(TerrainRendering.TerrainCliffNormalZ(n, neutral, 1f) - n) > 1e-4f) return false;
                if (math.length(TerrainRendering.TerrainCliffNormal(wallPX, neutral, 1f) - wallPX) > 1e-4f
                    || math.length(TerrainRendering.TerrainCliffNormal(wallPZ, neutral, 1f) - wallPZ) > 1e-4f
                    || math.length(TerrainRendering.TerrainCliffNormal(diagonal, neutral, 1f) - diagonal) > 1e-4f) return false;

                // Tilted maps stay unit length and finite on every normal, including the
                // degenerate/parallel projection cases above and a zero normal.
                foreach (float3 n in normals)
                    foreach (float4 map in new[] { uTilt, vTilt, new float4(1f, 1f, 1f, 1f) })
                        if (!unitFinite(TerrainRendering.TerrainCliffNormalX(n, map, 1.5f))
                            || !unitFinite(TerrainRendering.TerrainCliffNormalZ(n, map, 1.5f))) return false;
                if (!unitFinite(TerrainRendering.TerrainCliffNormalX(new float3(0f), uTilt, 1.5f))
                    || !unitFinite(TerrainRendering.TerrainCliffNormalZ(new float3(0f), uTilt, 1.5f))) return false;

                // Positive U (red) and V (green) tilt along +Z/+Y for the facing-X projection
                // and +X/+Y for the facing-Z projection. The +Z and -X walls are where the old
                // cross(tangent, normal) bitangent pointed down.
                if (TerrainRendering.TerrainCliffNormalX(wallPX, uTilt, 1f).z < 0.5f
                    || TerrainRendering.TerrainCliffNormalX(wallPX, vTilt, 1f).y < 0.5f
                    || TerrainRendering.TerrainCliffNormalZ(wallPZ, uTilt, 1f).x < 0.5f
                    || TerrainRendering.TerrainCliffNormalZ(wallPZ, vTilt, 1f).y < 0.5f
                    || TerrainRendering.TerrainCliffNormalX(wallNX, vTilt, 1f).y < 0.5f
                    || TerrainRendering.TerrainCliffNormalZ(wallNZ, vTilt, 1f).y < 0.5f) return false;

                // On the 45 degree face the U tilts still resolve to +Z and +X respectively,
                // while V tilts towards +Y on both projections.
                float3 diagUx = TerrainRendering.TerrainCliffNormalX(diagonal, uTilt, 1f);
                float3 diagUz = TerrainRendering.TerrainCliffNormalZ(diagonal, uTilt, 1f);
                if (diagUx.z < 0.9f || math.abs(diagUx.x) > 0.1f
                    || diagUz.x < 0.9f || math.abs(diagUz.z) > 0.1f
                    || TerrainRendering.TerrainCliffNormalX(diagonal, vTilt, 1f).y < 0.5f
                    || TerrainRendering.TerrainCliffNormalZ(diagonal, vTilt, 1f).y < 0.5f) return false;

                return TerrainRendering.TerrainCliffNormal(wallPZ, vTilt, 1f).y > 0.5f
                    && TerrainRendering.TerrainCliffNormal(wallPX, vTilt, 1f).y > 0.5f;
            });

            run.Check("Terrain material converts to GPU metadata and keeps the legacy palette", () =>
            {
                SDFTerrainMaterial material = new()
                {
                    groundColor = new float4(0.1f, 0.2f, 0.3f, 1f), cliffColor = new float4(0.4f, 0.5f, 0.6f, 1f),
                    snowColor = new float4(0.7f, 0.8f, 0.9f, 1f), groundTiling = 8f, cliffTiling = 4f, snowTiling = 2f,
                    groundNormalStrength = 1.5f, groundRoughness = 0.7f, cliffRoughness = 0.6f, snowRoughness = 0.5f,
                    cliffStart = 0.2f, cliffEnd = 0.5f, snowStart = 0.6f, snowEnd = 0.9f, snowOnCliff = 0.3f,
                    snowSlopeStart = 0.4f, cliffStrataScale = 1.5f, macroVariation = 0.2f, macroScale = 100f,
                };
                TerrainDTO m = TerrainSystem.CreateMetadata(MakeTerrain(args), default, material);
                bool converted = m.hasTerrainMaterial == 1
                    && math.abs(m.groundParams.x - 0.125f) < 1e-5f && math.abs(m.groundParams.y - 1.5f) < 1e-5f
                    && math.abs(m.cliffMask.x - 0.2f) < 1e-5f && math.abs(m.snowMask.x - 0.6f) < 1e-5f
                    && math.abs(m.snowMask.z - 0.4f) < 1e-5f && math.abs(m.snowMask.w - 0.3f) < 1e-5f
                    && math.abs(m.detailParams.x - 0.2f) < 1e-5f && math.abs(m.detailParams.y - 0.01f) < 1e-6f
                    && math.abs(m.groundColor.x - 0.1f) < 1e-5f && math.abs(m.cliffColor.z - 0.6f) < 1e-5f
                    && m.groundAlbedoTex == -1 && m.cliffNormalTex == -1 && m.snowRoughTex == -1;

                SDFMaterial oldMaterial = new() { albedoColor = new float4(0.13f, 0.55f, 0.13f, 1f), roughness = 0.8f };
                TerrainDTO legacy = TerrainSystem.CreateMetadata(MakeTerrain(args), default, null, oldMaterial);
                float4 expected = new(math.lerp(0.13f, 0.26f, 0.55f), math.lerp(0.55f, 0.30f, 0.55f), math.lerp(0.13f, 0.12f, 0.55f), 1f);
                return converted && legacy.hasTerrainMaterial == 0
                    && math.abs(legacy.groundColor.x - expected.x) < 1e-5f
                    && math.abs(legacy.groundColor.y - expected.y) < 1e-5f
                    && math.abs(legacy.groundColor.z - expected.z) < 1e-5f
                    && math.abs(legacy.groundParams.z - 0.8f) < 1e-5f
                    && math.abs(legacy.cliffMask.y - SDFTerrainMaterial.Default.cliffEnd) < 1e-5f;
            });

            // Moved here from selftest: these are terrain checks, so they belong in the terrain
            // gate, which is GPU-free and now part of hosted CI.
            run.Check("Retired terrain interpolation fields are ignored", () =>
            {
                SDFTerrain terrain = new() { height = 70f };
                Deserialize.SetComponentProperties(terrain, new Dictionary<string, string>
                {
                    ["interpolation"] = "Bicubic",
                    ["height"] = "123",
                });
                return terrain.height == 123f;
            });

            run.Check("Terrain noise spans a usable range", () =>
            {
                float min = float.MaxValue, max = float.MinValue;
                for (int y = 0; y < 48; y++)
                {
                    for (int x = 0; x < 48; x++)
                    {
                        float n = Rendering.ShaderUtilities.SimplexNoise.Noise2D(new float2(x * 0.15f, y * 0.15f));
                        min = System.Math.Min(min, n);
                        max = System.Math.Max(max, n);
                    }
                }
                Console.WriteLine($"        noise range = [{min:F4}, {max:F4}]");
                return min < 0.30f && max > 0.70f;
            });

            run.Check("Micro relief adds crag detail and band-limits it by texel size", () =>
            {
                SDFTerrain smooth = MakeTerrain(args);
                smooth.erosion = false; smooth.fixedQuadtree = false; smooth.microRelief = false;
                smooth.height = 90f; smooth.frequency = 0.004f;
                SDFTerrain crag = MakeTerrain(args);
                crag.erosion = false; crag.fixedQuadtree = false; crag.microRelief = true;
                crag.microReliefStrength = 2f; crag.microReliefScale = 11f; crag.microReliefOctaves = 4;
                crag.height = 90f; crag.frequency = 0.004f;
                TerrainDTO off = TerrainSystem.CreateMetadata(smooth, default);
                TerrainDTO on = TerrainSystem.CreateMetadata(crag, default);

                double sumDelta = 0; float maxDelta = 0; int changed = 0; bool finite = true;
                bool fadeMatches = true;
                for (int i = 0; i < 400; i++)
                {
                    float x = (i % 20 - 10) * 21.3f;
                    float z = (i / 20 - 10) * 19.7f;
                    float2 p = new float2(x, z);
                    float4 a = TerrainRendering.HeightmapLod(p, off, 0f, out _, out _);
                    float4 b = TerrainRendering.HeightmapLod(p, on, 0f, out _, out _);
                    float4 far = TerrainRendering.HeightmapLod(p, on, 1000f, out _, out _);
                    if (!float.IsFinite(b.x) || !float.IsFinite(b.y) || !float.IsFinite(b.z)) finite = false;
                    float delta = math.abs(b.x - a.x);
                    maxDelta = System.Math.Max(maxDelta, delta);
                    sumDelta += delta;
                    if (delta > 0.02f) changed++;
                    if (math.abs(far.x - a.x) > 1e-5f) fadeMatches = false;
                }
                Console.WriteLine($"        mean |delta|={sumDelta / 400:F3} m, max={maxDelta:F3} m, changed={changed}/400");
                return finite && changed > 40 && sumDelta / 400 > 0.01 && maxDelta < 12f && fadeMatches;
            });

            return run.Finish("terrain unit");
        }

        #endregion

        #region gputest

        private static bool RunGpuTest(string[] args)
        {
            int chunk = GetInt(args, "--chunk", 64);
            int stride = chunk + 2;
            float levelSize = 64f;
            float2 origin = new float2(24f, -16f);

            using DivisionComputeContext context = new();
            CheckRun run = new();
            Console.WriteLine("Terrain GPU checks");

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
            run.Check("CPU and GPU bakes agree: default terrain", () =>
            {
                (float Height, float Slope, float Ridge, int Mismatches, double CpuMs, double GpuMs) plain =
                    Compare(MakeTerrain(args));
                Console.WriteLine($"        height diff max={plain.Height:E2}, slope diff max={plain.Slope:E2}, " +
                    $"ridge diff max={plain.Ridge:E2}, mismatches={plain.Mismatches}");
                return plain.Mismatches == 0;
            });

            run.Check("CPU and GPU bakes agree: seeded and rescaled terrain", () =>
            {
                SDFTerrain generated = MakeTerrain(args);
                generated.seed = 4242;
                generated.terrainScale = 2.7f;
                (float Height, float Slope, float Ridge, int Mismatches, double CpuMs, double GpuMs) seeded =
                    Compare(generated);
                Console.WriteLine($"        height diff max={seeded.Height:E2}, slope diff max={seeded.Slope:E2}, " +
                    $"ridge diff max={seeded.Ridge:E2}, mismatches={seeded.Mismatches}");
                return seeded.Mismatches == 0;
            });

            // The height curve runs inside the bake shader, so the GPU translation of the curve
            // lookup has to agree with the CPU one.
            run.Check("CPU and GPU bakes agree: height curve", () =>
            {
                SDFTerrain curved = MakeTerrain(args);
                curved.heightCurve = TerrainCurves.Power(2f);
                (float Height, float Slope, float Ridge, int Mismatches, double CpuMs, double GpuMs) curve =
                    Compare(curved);
                Console.WriteLine($"        height diff max={curve.Height:E2}, slope diff max={curve.Slope:E2}, " +
                    $"ridge diff max={curve.Ridge:E2}, mismatches={curve.Mismatches}");
                return curve.Mismatches == 0;
            });

            // The GPU metadata probe is a GPU operation, so it lives with the other GPU terrain
            // checks instead of in `terrain unit`; this keeps the unit gate CPU-only for CI.
            run.Check("Terrain height-curve metadata matches on the GPU", () =>
            {
                SDFTerrain t = MakeTerrain(args);
                t.heightCurve = TerrainCurves.Power(1.7f);
                SDFTerrainMaterial m = new() { grassHeightCurve = TerrainCurves.Power(0.6f), grassHeightVariation = 1.5f };
                TerrainDTO probe = TerrainSystem.CreateMetadata(t, default, m);
                (bool pass, string detail) = ProbeTerrainMaterial(probe);
                Console.WriteLine($"        {detail}");
                return pass && probe.terrainCurveEnabled == 1 && probe.grassCurveEnabled == 1
                    && math.abs(probe.grassParams3.x - 1.5f) < 1e-5f;
            });

            return run.Finish("terrain gputest");
        }

        #endregion
        #region stream

        /// <summary>Streams an infinite terrain and verifies chunks, identity records and smoothing metadata.</summary>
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

            CheckRun run = new();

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

                run.Check("Infinite terrain streams its whole quadtree on the GPU", () =>
                {
                    bool pass = metaOk
                        && loadedChunks == expectedChunks
                        && gpuBaked == expectedChunks
                        && cpuBaked == 0
                        && TerrainSystem.PendingChunkCount == 0;
                    return (pass, $"loaded={loadedChunks}/{expectedChunks}, " +
                        $"gpuBaked={gpuBaked}, cpuBaked={cpuBaked}, pending={TerrainSystem.PendingChunkCount}");
                });

                run.Check("Streamed chunk data matches the single-chunk GPU bake", () =>
                {
                    if (!metaOk || TerrainSystem.AllTerrainData is not { Length: > 0 } data
                        || TerrainSystem.AllTerrainChunkInfo is not { Length: > 0 } chunkInfo
                        || pipeline.Context is null)
                        return (false, "no streamed terrain buffers");

                    // The camera's own level-0 chunk and its +X neighbour: enough to catch a
                    // wrong batch offset or a chunk written into the wrong toroidal slot. The
                    // reference is the engine's single-chunk GPU bake (what a fixed terrain
                    // uses); the batch path must reproduce it exactly.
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

                run.Check("Smooth Start reaches the terrain metadata", () =>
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

            }
            finally
            {
                world.DestroyEntity(terrainEntity);
                world.DestroyEntity(cameraEntity);
                system.Render();
                pipeline.UnbindWorld();
                WorldManager.ClearAllWorlds();
            }

            return run.Finish("terrain stream");
        }

        #endregion
        #region shot

        private static bool RunShot(string[] args)
        {
            int width = GetInt(args, "--width", 1280);
            int height = GetInt(args, "--height", 720);
            string outPath = GetString(args, "--out", Path.Combine(System.Environment.CurrentDirectory, "artifacts", "terrain.png"));
            TerrainScene scene = CreateTerrainScene(args, width, height);
            try
            {
                scene.Pipeline.EnsureDevice();
                // The streamer bakes in the background; finish before capturing so an
                // infinite terrain is not photographed half-built.
                if ((scene.Terrain.infinite || scene.Terrain.fixedQuadtree) && !HasFlag(args, "--no-prewarm"))
                {
                    TerrainSystem? terrainSystem = scene.World.GetSystem<TerrainSystem>();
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
                float4[] pixels = scene.Render(GetInt(args, "--debug-mode", 0), GetInt(args, "--fixed-frame", 2));
                SavePng(outPath, width, height, pixels);
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "terrain shot: {0} ({1}x{2}, infinite={3}, erosion={4}, loadedChunks={5}, pendingChunks={6})",
                    outPath, width, height, scene.Terrain.infinite, scene.Terrain.erosion,
                    TerrainSystem.LoadedChunkCount, TerrainSystem.PendingChunkCount));
                DivisionCLI.SetExitCode(0);
                return true;
            }
            finally
            {
                scene.Dispose();
            }
        }

        /// <summary>Adds the refractive glass sphere used by the terrain refraction regression.</summary>
        private static uint AddGlassSphere(World world, float extent, float centerY, float radius,
            float roughness, float absorption)
        {
            float3 glassPosition = new(extent * 0.42f, centerY, extent * 0.42f);
            uint glassEntity = world.CreateTransformEntity("Glass Sphere");
            world.AddComponent(glassEntity, new Transform { position = glassPosition });
            world.AddComponent(glassEntity, new SDFSphere { radius = radius });
            world.AddComponent(glassEntity, new SDFMaterial
            {
                albedoColor = new float4(0.90f, 0.94f, 0.98f, 1f),
                metallic = 0f,
                roughness = roughness,
                ior = 1.5f,
                specular = 1f,
                reflectance = 1.5f,
            });
            world.AddComponent(glassEntity, new Shadows());
            world.AddComponent(glassEntity, new Reflections());
            world.AddComponent(glassEntity, new Refractions
            {
                absorptionColor = new float4(0.9f, 0.96f, 1f, absorption),
                maxRaySteps = 196,
            });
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
                snowStart = GetFloat(args, "--snow-start", 0.45f),
                snowEnd = GetFloat(args, "--snow-end", 0.66f),
                snowOnCliff = GetFloat(args, "--snow-on-cliff", 0.65f),
                snowSlopeStart = GetFloat(args, "--snow-slope-start", 0.25f),
                macroVariation = GetFloat(args, "--macro-variation", 0.3f),
                macroScale = GetFloat(args, "--macro-scale", 140f),
                terrainDetail = GetInt(args, "--terrain-detail", 2),
                maskWarp = GetFloat(args, "--mask-warp", 0.6f),
                maskFootprint = GetFloat(args, "--mask-footprint", 0.02f),
                rockDetail = GetFloat(args, "--rock-detail", 1f),
                rockStrata = GetFloat(args, "--rock-strata", 0.35f),
                rockFracture = GetFloat(args, "--rock-fracture", 0.35f),
                rockLichen = GetFloat(args, "--rock-lichen", 0.30f),
                rockMoss = GetFloat(args, "--rock-moss", 0.12f),
                rockWetness = GetFloat(args, "--rock-wetness", 0.15f),
                outcropAmount = GetFloat(args, "--outcrop-amount", 0.55f),
                snowPatchiness = GetFloat(args, "--snow-patchiness", 0.9f),
                snowAspect = GetFloat(args, "--snow-aspect", 0.65f),
                snowGully = GetFloat(args, "--snow-gully", 0.7f),
                groundDetail = GetFloat(args, "--ground-detail", 0.7f),
                tundraAmount = GetFloat(args, "--tundra-amount", 0.35f),
                grassEnabled = HasFlag(args, "--grass"),
            };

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

        /// <summary>Installs the nine procedural layer textures with full mip chains.</summary>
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

        /// <summary>Installs flat single-color layer textures with full mip chains.</summary>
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

        /// <summary>A deterministic terrain scene that can re-render variants and cleans up its globals.</summary>
        private sealed class TerrainScene : IDisposable
        {
            public World World = null!;
            public RenderPipeline Pipeline = null!;
            public SDFTerrain Terrain = null!;
            public SDFTerrainMaterial Material = null!;
            public int Width;
            public int Height;

            /// <summary>Renders the scene and returns the colour buffer.</summary>
            /// <param name="debugMode">Pipeline debug view (0 = shaded)</param>
            /// <param name="frames">Frames to advance before reading back</param>
            /// <remarks>The pipeline reuses one colour buffer, so the pixels are copied
            /// before they can be overwritten by the next render.</remarks>
            public float4[] Render(int debugMode = 0, int frames = 3)
            {
                Pipeline.CurrentDebugMode = (RenderPipeline.DebugMode)debugMode;
                float4[]? pixels = Pipeline.RenderFixedFrames(Width, Height, frames, 1.0 / 60.0) ?? throw new InvalidOperationException("Render produced no pixels.");
                return [.. pixels];
            }

            public void Dispose()
            {
                WorldManager.ClearAllWorlds();
                RenderPipeline.DeterministicCapture = false;
                RenderPipeline.SampleCountOverride = null;
                TextureSystem.ClearTestTextures();
            }
        }

        /// <summary>Builds the deterministic terrain scene shared by <c>shot</c> and <c>glass</c>.</summary>
        private static TerrainScene CreateTerrainScene(string[] args, int width, int height)
        {
            RenderPipeline.DeterministicCapture = true;
            RenderPipeline.SampleCountOverride = GetInt(args, "--spp", 1);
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
            SDFTerrainMaterial material = MakeTerrainMaterial(args);
            world.AddComponent(terrainEntity, material);
            if (!HasFlag(args, "--no-shadows"))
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

                float3 camPos = ParseVector(GetString(args, "--pos", ""), new float3(extent * 1.9f, extent * 1.25f, extent * 1.9f));
                float3 target = ParseVector(GetString(args, "--look", ""), new float3(0f, -terrain.height * 0.1f, 0f));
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
                break;
            }

            bool alpineLight = HasFlag(args, "--alpine-light");
            foreach ((uint _, Environment environment) in world.QueryData<Environment>())
            {
                environment.skyType = Environment.SkyType.Gradient;
                environment.bottomSkyColor = alpineLight
                    ? new float4(0.55f, 0.68f, 0.82f, 1f)
                    : new float4(0.20f, 0.24f, 0.29f, 1f);
                environment.middleSkyColor = alpineLight
                    ? new float4(0.30f, 0.50f, 0.78f, 1f)
                    : new float4(0.32f, 0.38f, 0.46f, 1f);
                environment.topSkyColor = alpineLight
                    ? new float4(0.12f, 0.28f, 0.60f, 1f)
                    : new float4(0.25f, 0.32f, 0.43f, 1f);
                environment.skyIntensity = 1f;
                environment.ambientStrength = alpineLight ? 0.36f : 0.44f;
                break;
            }

            foreach ((uint _, Transform lightTransform, DirectionalLight light) in world.QueryData<Transform, DirectionalLight>())
            {
                light.intensity = alpineLight ? 2.15f : 1.45f;
                if (alpineLight)
                {
                    // Direct alpine sun: ~37 degrees elevation, off to the side so rock
                    // strata, joint cavities and snow patches catch a lit and a shaded face.
                    light.color = new float4(1.0f, 0.95f, 0.86f, 1f);
                    float3 sunDir = math.normalize(new float3(-0.25f, 0.68f, 0.69f));
                    float sunPitch = MathF.Asin(System.Math.Clamp(sunDir.y, -1f, 1f));
                    float sunYaw = MathF.Atan2(-sunDir.x, -sunDir.z);
                    lightTransform.rotation = new float3(sunPitch, sunYaw, 0f).EulerToQuaternion().Normalize();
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

            if (HasFlag(args, "--show-bounds"))
                RenderPipeline.ShowBoundingBoxes = true;

            WarnIfShaderCacheCold();
            return scene;
        }
        #endregion

        private static double Luminance(float4 color)
            => 0.2126 * color.x + 0.7152 * color.y + 0.0722 * color.z;

        #region glass

        /// <summary>Checks that a refractive sphere in front of the terrain transmits the terrain.</summary>
        private static bool RunGlass(string[] args)
        {
            int width = GetInt(args, "--width", 640);
            int height = GetInt(args, "--height", 360);
            string outputDirectory = GetString(args, "--out",
                Path.Combine(System.Environment.CurrentDirectory, "artifacts", "terrain-textures"));
            Directory.CreateDirectory(outputDirectory);

            CheckRun run = new();
            Console.WriteLine("Terrain glass checks");

            TerrainScene scene = CreateTerrainScene(args, width, height);
            try
            {
                SDFTerrainMaterial material = scene.Material;
                material.groundColor = new float4(0.20f, 0.34f, 0.12f, 1f);
                material.cliffColor = new float4(0.30f, 0.30f, 0.31f, 1f);
                material.snowColor = new float4(0.93f, 0.95f, 0.98f, 1f);
                material.cliffStart = 0.15f;
                material.cliffEnd = 0.40f;
                material.snowStart = 0.62f;
                material.snowEnd = 0.82f;

                float extent = scene.Terrain.size;
                float radius = extent * GetFloat(args, "--glass-radius", 0.16f);
                // Float the sphere above the surface so the transmitted rays cross the terrain
                // instead of starting inside it.
                TerrainDTO heightMeta = TerrainSystem.CreateMetadata(scene.Terrain, new float3(0f), material);
                float4 groundSample = TerrainRendering.Heightmap(
                    new float2(extent * 0.42f, extent * 0.42f), heightMeta, out _, out _);
                uint glassEntity = AddGlassSphere(scene.World, extent,
                    groundSample.x + radius * GetFloat(args, "--glass-clearance", 1.4f), radius,
                    GetFloat(args, "--glass-roughness", 0.03f),
                    GetFloat(args, "--glass-absorption", 0.02f));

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

                run.Check("The glass sphere actually changes the frame", () =>
                {
                    double fraction = coveredPixels.Count / (double)glassImage.Length;
                    return (coveredPixels.Count > 500 && fraction > 0.002,
                        $"{coveredPixels.Count} pixels covered ({fraction:P2})");
                });

                run.Check("Glass transmits the terrain instead of rendering it black", () =>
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

                run.Check("Glass keeps the terrain's surface detail", () =>
                {
                    // A flat fill (the reported symptom) has almost no local gradient.
                    // The transmitted view must keep a good share of the reference's
                    // detail instead of collapsing to one colour.
                    (double glassGradient, double referenceGradient, int samples) =
                        CoveredGradient(glassImage, referenceImage, [.. coveredPixels], width);
                    double ratio = referenceGradient > 1e-6 ? glassGradient / referenceGradient : 0;
                    // Historical runs sit around 0.35 to 0.45; the old 0.35 gate is the regression bound.
                    return (samples > 500 && glassGradient > 0.004 && ratio > 0.35,
                        $"gradient inside glass={glassGradient:E2}, reference={referenceGradient:E2} " +
                        $"(ratio {ratio:F2}, {samples}px)");
                });

            }
            finally
            {
                scene.Dispose();
            }

            return run.Finish("terrain glass");
        }

        /// <summary>Mean absolute horizontal luminance gradient inside the covered pixels.</summary>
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

        #region probes

        /// <summary>Reads the core terrain material fields back from the GPU for layout verification.</summary>
        [Shader]
        public struct TerrainMaterialProbe
        {
            [ShaderResource] public StructuredBuffer<TerrainDTO> terrainMetadata;
            [ShaderResource] public RWBuffer<float4> output;

            [Kernel(1, 1, 1)]
            public void Execute(uint3 id)
            {
                TerrainDTO meta = terrainMetadata[0];
                output[0] = new float4(meta.hasTerrainMaterial, meta.groundAlbedoTex, meta.cliffAlbedoTex, meta.snowAlbedoTex);
                output[1] = new float4(meta.groundNormalTex, meta.groundRoughTex, meta.cliffNormalTex, meta.cliffRoughTex);
                output[2] = new float4(meta.snowNormalTex, meta.snowRoughTex, meta.terrainCurveEnabled, meta.grassCurveEnabled);
                output[3] = meta.groundColor;
                output[4] = meta.cliffColor;
                output[5] = meta.snowColor;
                output[6] = meta.groundParams;
                output[7] = meta.cliffParams;
                output[8] = meta.snowParams;
                output[9] = meta.cliffMask;
                output[10] = meta.snowMask;
                output[11] = meta.detailParams;
                output[12] = new float4(meta.seedOffset.x, meta.seedOffset.y, meta.erosionOffset.x, meta.erosionOffset.y);
                output[13] = new float4(meta.terrainCurve0.x, meta.terrainCurve0.w, meta.terrainCurve1.y, meta.heightFloor);
            }
        }

        /// <summary>Compares the CPU terrain material metadata with what the GPU reads.</summary>
        private static (bool Pass, string Detail) ProbeTerrainMaterial(TerrainDTO meta)
        {
            try
            {
                using DivisionComputeContext context = new();
                using StructuredBuffer<TerrainDTO> metaBuffer = context.CreateStructuredBuffer([meta]);
                using RWBuffer<float4> output = context.CreateRWBuffer<float4>(14);
                using DivisionShader shader = context.CompileShader(typeof(TerrainMaterialProbe));
                shader.SetStructuredBuffer("terrainMetadata", metaBuffer);
                shader.SetRWBuffer("output", output);
                shader.Dispatch2D(shader.FindKernel("Execute"), 1, 1);
                float4[] gpu = output.GetData();
                float4[] expected =
                [
                    new(meta.hasTerrainMaterial, meta.groundAlbedoTex, meta.cliffAlbedoTex, meta.snowAlbedoTex),
                    new(meta.groundNormalTex, meta.groundRoughTex, meta.cliffNormalTex, meta.cliffRoughTex),
                    new(meta.snowNormalTex, meta.snowRoughTex, meta.terrainCurveEnabled, meta.grassCurveEnabled),
                    meta.groundColor, meta.cliffColor, meta.snowColor,
                    meta.groundParams, meta.cliffParams, meta.snowParams, meta.cliffMask, meta.snowMask, meta.detailParams,
                    new(meta.seedOffset.x, meta.seedOffset.y, meta.erosionOffset.x, meta.erosionOffset.y),
                    new(meta.terrainCurve0.x, meta.terrainCurve0.w, meta.terrainCurve1.y, meta.heightFloor),
                ];
                for (int v = 0; v < expected.Length; v++)
                {
                    float[] e = [expected[v].x, expected[v].y, expected[v].z, expected[v].w];
                    float[] a = [gpu[v].x, gpu[v].y, gpu[v].z, gpu[v].w];
                    for (int c = 0; c < 4; c++)
                    {
                        if (!float.IsFinite(a[c])) return (false, $"field[{v}].{c}: GPU read a non-finite value");
                        if (math.abs(e[c] - a[c]) > 1e-4f)
                            return (false, $"field[{v}].{c}: CPU={e[c]} GPU={a[c]}");
                    }
                }
                return (true, $"{expected.Length * 4} material fields match the CPU value");
            }
            catch (Exception ex)
            {
                return (false, $"probe failed: {ex.Message}");
            }
        }

        #endregion
    }
}
