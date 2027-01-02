
//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Procedural textures for the terrain CLI tests. They exist so the terrain
// material can be exercised end to end (albedo + normal + roughness for the
// ground, cliff and snow layers) without a project or any asset files.
//

using DivisionEngine.MathLib;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Generates seamless procedural terrain textures for headless terrain tests.
    /// </summary>
    internal static class TerrainTextureLab
    {
        /// <summary>Resolution of every generated texture.</summary>
        public const int Size = 256;

        // Deterministic hash so every capture run gets the same textures.
        private static uint Hash(int x, int y, uint seed)
        {
            uint h = (uint)(x * 374761393) + (uint)(y * 668265263) + seed * 2246822519u;
            h = (h ^ (h >> 13)) * 1274126177u;
            return h ^ (h >> 16);
        }

        private static int Mod(int value, int modulus)
        {
            int r = value % modulus;
            return r < 0 ? r + modulus : r;
        }

        private static float Random01(int x, int y, uint seed) => (Hash(x, y, seed) & 0xFFFFFF) / 16777215f;

        private static float Smooth(float t) => t * t * (3f - 2f * t);

        /// <summary>
        /// Tileable value noise. <paramref name="period"/> is the number of lattice cells
        /// across the texture, so the result wraps seamlessly.
        /// </summary>
        private static float ValueNoise(float x, float y, int period, uint seed)
        {
            float fxFloor = math.floor(x);
            float fyFloor = math.floor(y);
            int x0 = (int)fxFloor, y0 = (int)fyFloor;
            float fx = x - fxFloor;
            float fy = y - fyFloor;
            float u = Smooth(fx);
            float v = Smooth(fy);

            int xa = Mod(x0, period), xb = Mod(x0 + 1, period);
            int ya = Mod(y0, period), yb = Mod(y0 + 1, period);

            float a = Random01(xa, ya, seed);
            float b = Random01(xb, ya, seed);
            float c = Random01(xa, yb, seed);
            float d = Random01(xb, yb, seed);

            return math.lerp(math.lerp(a, b, u), math.lerp(c, d, u), v);
        }

        /// <summary>Fractal sum of tileable value noise, in 0..1.</summary>
        private static float Fbm(float u, float v, int basePeriod, int octaves, uint seed)
        {
            float total = 0f;
            float amplitude = 1f;
            float weight = 0f;
            int period = basePeriod;

            for (int i = 0; i < octaves; i++)
            {
                total += ValueNoise(u * period, v * period, period, seed + (uint)i * 977u) * amplitude;
                weight += amplitude;
                amplitude *= 0.5f;
                period *= 2;
            }
            return total / math.max(weight, 1e-6f);
        }

        private static uint Pack(float3 color)
        {
            uint r = (uint)math.clamp((int)(math.saturate(color.x) * 255f), 0, 255);
            uint g = (uint)math.clamp((int)(math.saturate(color.y) * 255f), 0, 255);
            uint b = (uint)math.clamp((int)(math.saturate(color.z) * 255f), 0, 255);
            return (r << 24) | (g << 16) | (b << 8) | 0xFF;
        }

        private static uint PackScalar(float value, float alpha = 1f)
        {
            uint v = (uint)math.clamp((int)(math.saturate(value) * 255f), 0, 255);
            uint a = (uint)math.clamp((int)(math.saturate(alpha) * 255f), 0, 255);
            return (v << 24) | (v << 16) | (v << 8) | a;
        }

        /// <summary>
        /// Builds a tangent-space normal map (RGB = xy, B = z) from a height field.
        /// The height field wraps, so the map tiles like the albedo.
        /// </summary>
        private static uint[] NormalFromHeight(float[] height, int size, float strength)
        {
            uint[] pixels = new uint[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    int xm = (x - 1 + size) % size, xp = (x + 1) % size;
                    int ym = (y - 1 + size) % size, yp = (y + 1) % size;

                    float dx = (height[y * size + xp] - height[y * size + xm]) * strength;
                    float dy = (height[yp * size + x] - height[ym * size + x]) * strength;

                    float3 normal = math.normalize(new float3(-dx, -dy, 1f));
                    pixels[y * size + x] = Pack(normal * 0.5f + new float3(0.5f));
                }
            }
            return pixels;
        }

        /// <summary>Lush grass with darker clumps, dry patches and fine blades.</summary>
        public static uint[] GroundAlbedo(int size = Size)
        {
            float[] height = new float[size * size];
            uint[] pixels = new uint[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float u = x / (float)size, v = y / (float)size;
                    float clumps = Fbm(u, v, 4, 4, 11u);
                    float mid = Fbm(u, v, 12, 4, 23u);
                    float blades = Fbm(u, v, 48, 3, 31u);
                    height[y * size + x] = clumps * 0.5f + mid * 0.3f + blades * 0.2f;

                    float3 dark = new float3(0.065f, 0.078f, 0.038f);
                    float3 green = new float3(0.145f, 0.190f, 0.080f);
                    float3 dry = new float3(0.275f, 0.245f, 0.135f);

                    float3 color = math.lerp(dark, green, math.saturate(clumps * 1.6f - 0.15f));
                    color = math.lerp(color, dry, math.saturate(mid * 0.9f - 0.45f) * 0.7f);
                    color *= 0.82f + 0.36f * blades;
                    pixels[y * size + x] = Pack(color);
                }
            }
            return pixels;
        }

        /// <summary>Normal map matching <see cref="GroundAlbedo"/>.</summary>
        public static uint[] GroundNormal(int size = Size)
        {
            float[] height = new float[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float u = x / (float)size, v = y / (float)size;
                    height[y * size + x] = Fbm(u, v, 16, 4, 47u) * 0.7f + Fbm(u, v, 64, 3, 53u) * 0.3f;
                }
            }
            return NormalFromHeight(height, size, size * 0.06f);
        }

        /// <summary>Rough, slightly damp ground: high roughness with wet darker patches.</summary>
        public static uint[] GroundRoughness(int size = Size)
        {
            uint[] pixels = new uint[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float u = x / (float)size, v = y / (float)size;
                    float wet = Fbm(u, v, 5, 3, 61u);
                    pixels[y * size + x] = PackScalar(0.88f + (wet - 0.5f) * 0.2f);
                }
            }
            return pixels;
        }

        /// <summary>
        /// Sedimentary layering for the rock texture: thick beds with thin laminations
        /// inside them, warped so the strata read as tilted rock instead of ruler stripes.
        /// </summary>
        private static void RockLayers(float u, float v, out float height, out float bedShade, out float lamination)
        {
            float warp = Fbm(u, v, 4, 3, 71u) - 0.5f;

            // Thick beds: two per texture repeat, each with its own brightness.
            float bedPhase = v * 2f + warp * 0.45f;
            int bed = (int)math.floor(bedPhase);
            bedShade = Random01(bed, 7, 73u);

            // Thin, broken laminations inside each bed: a second noise warps the phase so
            // the texture does not read as ruler stripes when tiled over a cliff.
            float lamWarp = Fbm(u, v, 8, 3, 77u) - 0.5f;
            float laminatePhase = v * 5.5f + warp * 0.9f + lamWarp * 0.65f;
            lamination = 0.5f + 0.5f * math.sin(laminatePhase * 6.2831853f);

            float grain = Fbm(u, v, 14, 4, 79u) - 0.5f;
            float blocks = Fbm(u, v, 6, 4, 80u) - 0.5f;
            height = bedShade * 0.32f + lamination * 0.07f + grain * 0.10f + blocks * 0.22f;
        }

        /// <summary>Layered rock: thick strata, thin laminations, cracks and grain.</summary>
        public static uint[] CliffAlbedo(int size = Size)
        {
            uint[] pixels = new uint[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float u = x / (float)size, v = y / (float)size;
                    RockLayers(u, v, out _, out float bedShade, out float lamination);
                    float grain = Fbm(u, v, 14, 4, 81u);
                    float mottle = Fbm(u, v, 3, 3, 85u);
                    float cracks = Fbm(u * 1.6f, v * 0.45f, 6, 3, 83u);
                    float plates = Fbm(u, v, 6, 4, 91u);

                    float3 dark = new float3(0.205f, 0.195f, 0.180f);
                    float3 light = new float3(0.560f, 0.520f, 0.460f);
                    float tone = math.saturate(0.22f + bedShade * 0.28f + grain * 0.32f + plates * 0.30f);
                    float3 color = math.lerp(dark, light, tone);
                    // Subtle bedding and a few dark fractures; the world-space crater/shader
                    // pass supplies the strong strata and joints.
                    color *= 0.94f + 0.06f * lamination;
                    color *= 0.86f + 0.20f * math.saturate(cracks * 1.3f - 0.12f);
                    // Medium-scale mottling breaks up the repetition of the tile.
                    color *= 0.86f + 0.26f * mottle;
                    pixels[y * size + x] = Pack(color);
                }
            }
            return pixels;
        }

        /// <summary>Normal map matching <see cref="CliffAlbedo"/>.</summary>
        public static uint[] CliffNormal(int size = Size)
        {
            float[] height = new float[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float u = x / (float)size, v = y / (float)size;
                    RockLayers(u, v, out float layers, out _, out _);
                    float grain = Fbm(u, v, 22, 4, 87u);
                    float plates = Fbm(u, v, 6, 4, 89u);
                    height[y * size + x] = layers * 0.30f + plates * 0.45f + grain * 0.25f;
                }
            }
            return NormalFromHeight(height, size, size * 0.04f);
        }

        /// <summary>Rock roughness with smoother polished bands.</summary>
        public static uint[] CliffRoughness(int size = Size)
        {
            uint[] pixels = new uint[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float u = x / (float)size, v = y / (float)size;
                    float grain = Fbm(u, v, 20, 3, 89u);
                    pixels[y * size + x] = PackScalar(0.80f + (grain - 0.5f) * 0.22f);
                }
            }
            return pixels;
        }

        /// <summary>Snow with soft wind drifts and a faint blue shadow tint.</summary>
        public static uint[] SnowAlbedo(int size = Size)
        {
            uint[] pixels = new uint[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float u = x / (float)size, v = y / (float)size;
                    // Stretched noise reads as wind-blown drifts.
                    float drift = Fbm(u, v * 0.35f, 5, 4, 97u);
                    float sparkle = Fbm(u, v, 64, 3, 101u);

                    float3 shadow = new float3(0.60f, 0.66f, 0.78f);
                    float3 bright = new float3(0.94f, 0.96f, 0.99f);
                    float3 color = math.lerp(shadow, bright, math.saturate(drift * 1.5f - 0.2f));
                    color += new float3(0.05f) * math.saturate(sparkle * 1.4f - 0.75f);
                    pixels[y * size + x] = Pack(color);
                }
            }
            return pixels;
        }

        /// <summary>Soft drift normals for snow.</summary>
        public static uint[] SnowNormal(int size = Size)
        {
            float[] height = new float[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float u = x / (float)size, v = y / (float)size;
                    height[y * size + x] = Fbm(u, v * 0.35f, 6, 4, 103u);
                }
            }
            return NormalFromHeight(height, size, size * 0.035f);
        }

        /// <summary>Smooth snow: low roughness with small variation.</summary>
        public static uint[] SnowRoughness(int size = Size)
        {
            uint[] pixels = new uint[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float u = x / (float)size, v = y / (float)size;
                    float grain = Fbm(u, v, 16, 3, 107u);
                    pixels[y * size + x] = PackScalar(0.42f + (grain - 0.5f) * 0.18f);
                }
            }
            return pixels;
        }

        /// <summary>
        /// A flat single-color texture. Used to prove the texture path produces the same
        /// color as the untextured tint fallback.
        /// </summary>
        public static uint[] Flat(float3 color, int size = 16)
        {
            uint packed = Pack(color);
            uint[] pixels = new uint[size * size];
            for (int i = 0; i < pixels.Length; i++) pixels[i] = packed;
            return pixels;
        }

        /// <summary>A flat single-value (data) texture, used for roughness tests.</summary>
        public static uint[] FlatScalar(float value, int size = 16)
        {
            uint packed = PackScalar(value);
            uint[] pixels = new uint[size * size];
            for (int i = 0; i < pixels.Length; i++) pixels[i] = packed;
            return pixels;
        }

        /// <summary>
        /// Vertical bars of two colors (a square wave along U). The rendered image then
        /// shows the tiling period directly, which is what the tiling test measures.
        /// </summary>
        public static uint[] Bars(float3 colorA, float3 colorB, int bars, int size = 64)
        {
            uint a = Pack(colorA);
            uint b = Pack(colorB);
            uint[] pixels = new uint[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    int bar = (x * bars / size) % 2;
                    pixels[y * size + x] = bar == 0 ? a : b;
                }
            }
            return pixels;
        }
    }
}
