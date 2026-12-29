//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Deterministic runtime foam lace texture generator (Plan B / Plan A).
// Clean-room procedural output: tiling Worley filaments/cores, domain-warped
// into a single periodic 1024x1024 R32F tile, then histogram-equalised so the
// black-point feather smoothstep(1 - foam, 1 - foam + feather, tex) maps a
// foam threshold approximately linearly to coverage. No external asset, no
// RNG, no time: the tile depends only on the seed. Generated once on the CPU
// (lazily, only when the opt-in persistent state is enabled) and uploaded via
// Texture2D<float>.SetData.
//
using System;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>Deterministic runtime foam lace generator shared by the Plan A state composition.</summary>
    public static class OceanFoamLace
    {
        /// <summary>Runtime lace tile side in texels (1024x1024 R32F = 4 MiB).</summary>
        public const int Size = 1024;

        /// <summary>
        /// Generates the tiled lace tile in row-major order (index = x + y * Size).
        /// Values are histogram-equalised to [0,1] with a uniform distribution; the
        /// texture is periodic in both axes so frac()-wrapped sampling tiles cleanly.
        /// </summary>
        public static float[] Generate(int seed)
        {
            int n = Size;
            float[] raw = new float[n * n];
            for (int y = 0; y < n; y++)
            {
                float v = (y + 0.5f) / n;
                for (int x = 0; x < n; x++)
                {
                    float u = (x + 0.5f) / n;
                    // Low-frequency periodic warp breaks the Voronoi lattice.
                    float w1 = PeriodicValue(u * 5f, v * 5f, 5, seed + 11) * 2f - 1f;
                    float w2 = PeriodicValue(u * 5f, v * 5f, 5, seed + 23) * 2f - 1f;
                    float wx = u + 0.055f * w1;
                    float wy = v + 0.055f * w2;
                    // Three filament layers: broad cells, medium lace, fine froth.
                    float lace = 0.52f * Worley(wx, wy, 12, seed + 1)
                                + 0.31f * Worley(wx, wy, 26, seed + 2)
                                + 0.17f * Worley(wx, wy, 54, seed + 3);
                    // Ragged old-foam erosion: open holes where the mask drops out.
                    float er = PeriodicValue(wx * 9f, wy * 9f, 9, seed + 41);
                    float hole = Smoothstep(0.22f, 0.74f, er);
                    raw[y * n + x] = lace * (0.38f + 0.62f * hole);
                }
            }

            // Histogram equalisation: rank -> [0,1]. This keeps the black-point
            // feather calibration stable across seeds (coverage ~ foam * (1 - feather/2)).
            float[] sorted = (float[])raw.Clone();
            Array.Sort(sorted);
            float[] result = new float[n * n];
            float inv = 1f / MathF.Max(n * n - 1, 1);
            for (int i = 0; i < raw.Length; i++)
            {
                int lo = 0, hi = sorted.Length - 1;
                float value = raw[i];
                // Lower-bound; ties resolve deterministically to the first equal value.
                while (lo < hi)
                {
                    int mid = (lo + hi) >> 1;
                    if (sorted[mid] < value) lo = mid + 1;
                    else hi = mid;
                }
                result[i] = lo * inv;
            }
            return result;
        }

        /// <summary>Tiling Worley filament/cores: bright cell borders and cell centres, dark interiors.</summary>
        private static float Worley(float u, float v, int cells, int seed)
        {
            float px = u * cells;
            float py = v * cells;
            int ix = (int)MathF.Floor(px);
            int iy = (int)MathF.Floor(py);
            float f1 = 8f, f2 = 8f;
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    int cx = ix + dx;
                    int cy = iy + dy;
                    int wx = ((cx % cells) + cells) % cells;
                    int wy = ((cy % cells) + cells) % cells;
                    float ox = Hash(wx, wy, seed);
                    float oy = Hash(wx, wy, seed + 97);
                    float ddx = cx + ox - px;
                    float ddy = cy + oy - py;
                    float d = ddx * ddx + ddy * ddy;
                    if (d < f1) { f2 = f1; f1 = d; }
                    else if (d < f2) f2 = d;
                }
            }
            f1 = MathF.Sqrt(f1);
            f2 = MathF.Sqrt(f2);
            float border = 1f - Math.Clamp((f2 - f1) * 2.25f, 0f, 1f);
            float core = 1f - Math.Clamp(f1 * 1.15f, 0f, 1f);
            return Math.Clamp(border * 0.78f + core * 0.34f, 0f, 1f);
        }

        /// <summary>Periodic value noise in [0,1] with a smoothstep interpolant.</summary>
        private static float PeriodicValue(float x, float y, int cells, int seed)
        {
            float fx0 = MathF.Floor(x);
            float fy0 = MathF.Floor(y);
            int ix = (int)fx0;
            int iy = (int)fy0;
            float tx = x - fx0;
            float ty = y - fy0;
            float sx = tx * tx * (3f - 2f * tx);
            float sy = ty * ty * (3f - 2f * ty);
            int x0 = ((ix % cells) + cells) % cells;
            int y0 = ((iy % cells) + cells) % cells;
            int x1 = (x0 + 1) % cells;
            int y1 = (y0 + 1) % cells;
            float a = Hash(x0, y0, seed);
            float b = Hash(x1, y0, seed);
            float c = Hash(x0, y1, seed);
            float d = Hash(x1, y1, seed);
            float top = a + (b - a) * sx;
            float bot = c + (d - c) * sx;
            return top + (bot - top) * sy;
        }

        private static float Smoothstep(float a, float b, float x)
        {
            float t = Math.Clamp((x - a) / MathF.Max(b - a, 1e-6f), 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        private static float Hash(int x, int y, int seed)
        {
            unchecked
            {
                uint h = (uint)x * 374761393u + (uint)y * 668265263u + (uint)seed * 1442695041u;
                h = (h ^ (h >> 13)) * 1274126177u;
                h ^= h >> 16;
                return (h & 0xFFFFFFu) / 16777216f;
            }
        }
    }
}
