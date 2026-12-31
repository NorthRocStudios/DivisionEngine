//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.ShaderUtilities
{
    /// <summary>
    /// 2D simplex noise for shaders exclusively.
    /// Based on the original implementation by Ken Perlin and Stefan Gustavson.
    /// </summary>
    public static class SimplexNoise
    {
        // Skew and unskew factors
        private const float F2 = 0.5f * (1.7320508f - 1.0f); // (sqrt(3)-1)/2
        private const float G2 = (3.0f - 1.7320508f) / 6.0f; // (3-sqrt(3))/6

        /// <summary>
        /// Get gradient for 2D based on hash (no arrays)
        /// </summary>
        private static float2 Grad2(uint hash)
        {
            uint g = hash & 7;

            if (g == 0) return new float2(1, 1);
            if (g == 1) return new float2(-1, 1);
            if (g == 2) return new float2(1, -1);
            if (g == 3) return new float2(-1, -1);
            if (g == 4) return new float2(1, 0);
            if (g == 5) return new float2(-1, 0);
            if (g == 6) return new float2(0, 1);
            return new float2(0, -1);
        }

        /// <summary>
        /// Fast hash function for consistent pseudo-random values
        /// </summary>
        private static uint Hash(uint x)
        {
            x = (x ^ 61) ^ (x >> 16);
            x = x + (x << 3);
            x = x ^ (x >> 4);
            x = x * 0x27d4eb2d;
            x = x ^ (x >> 15);
            return x;
        }

        /// <summary>
        /// 2D hash from two integers
        /// </summary>
        private static uint Hash2(int2 p)
        {
            return Hash(Hash((uint)p.x) ^ Hash((uint)p.y));
        }

        /// <summary>
        /// Falloff function - t^4 for smooth blending
        /// </summary>
        private static float Falloff(float t2)
        {
            if (t2 < 0) return 0;
            float t = t2 * t2;
            return t * t;
        }

        // ============================================================
        // 2D SIMPLEX NOISE
        // ============================================================

        /// <summary>
        /// 2D Simplex noise, returns value in range [0, 1]
        /// </summary>
        public static float Noise2D(float2 p)
        {
            // Step 1: Skew to triangular grid
            float s = (p.x + p.y) * F2;
            float2 skew = p + s;

            // Step 2: Find cell coordinates
            int2 i = new int2((int)math.floor(skew).x, (int)math.floor(skew).y);
            float2 f = skew - new float2(i.x, i.y);

            // Step 3: Determine which triangle we're in (lower or upper)
            int2 ijk;
            if (f.x > f.y)
                ijk = new int2(1, 0);
            else
                ijk = new int2(0, 1);

            // Step 4: Get vertices (unskewed)
            float t = (i.x + i.y) * G2;
            float2 p0 = new float2(i.x, i.y) - t;

            t = (i.x + ijk.x + i.y + ijk.y) * G2;
            float2 p1 = new float2((i + ijk).x, (i + ijk).y) - t;

            t = (i.x + 1 + i.y + 1) * G2;
            float2 p2 = new float2((i + 1).x, (i + 1).y) - t;

            // Step 5: Vectors from vertices to point
            float2 d0 = p - p0;
            float2 d1 = p - p1;
            float2 d2 = p - p2;

            // Step 6: Get gradients
            uint hash0 = Hash2(i);
            uint hash1 = Hash2(i + ijk);
            uint hash2 = Hash2(i + new int2(1, 1));

            float2 grad0 = Grad2(hash0 % 12);
            float2 grad1 = Grad2(hash1 % 12);
            float2 grad2 = Grad2(hash2 % 12);

            // Step 7: Calculate contributions
            float t0 = Falloff(0.6f - math.dot(d0, d0));
            float t1 = Falloff(0.6f - math.dot(d1, d1));
            float t2 = Falloff(0.6f - math.dot(d2, d2));

            float n0 = t0 * math.dot(grad0, d0);
            float n1 = t1 * math.dot(grad1, d1);
            float n2 = t2 * math.dot(grad2, d2);

            // Step 8: Sum and map to [0,1].
            // The raw simplex sum with this falloff radius is roughly +/-0.04, so it needs the
            // same kind of gain the 3D version uses (16.0 there); 0.5 left the result pinned at
            // 0.5, which made every heightmap (and all grass jitter) constant.
            return (n0 + n1 + n2) * 12.4f + 0.5f;
        }
    }
}
