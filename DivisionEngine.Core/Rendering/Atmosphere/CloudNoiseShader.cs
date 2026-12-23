//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Atmosphere
{
    /// <summary>
    /// One-time generator for the two tileable 3D cloud-noise volumes:
    /// 64^3 base (R = Perlin-Worley, GBA = Worley octaves) and 32^3 detail
    /// (RGB = three higher-frequency Worley octaves).
    /// </summary>
    /// <remarks>
    /// These are procedural building blocks, not authored cloud densities. Every
    /// octave uses an integer lattice period and wrapped cell hashes, so the volume
    /// tiles exactly at the edges. Generation happens once; wind and cloud
    /// parameters are applied at sampling time by AtmosphereLutsShader.
    /// </remarks>
    [Shader]
    public struct CloudNoiseShader
    {
        private const int BASE_SIZE = 64;
        private const int DETAIL_SIZE = 32;
        private const int WISP_SIZE = 32;
        // 2D curl field (doc 29): 128^2, RG = curl vector packed 0..1, 0.5 = zero.
        private const int CURL_SIZE = 128;

        /// <summary>64^3 base volume, RGBA float.</summary>
        [ShaderResource] public RWTexture3D<float4> baseNoise;

        /// <summary>32^3 detail volume, RGBA float.</summary>
        [ShaderResource] public RWTexture3D<float4> detailNoise;

        /// <summary>32^3 fine wisp volume (a third detail level, sampled at a much smaller world tile).</summary>
        [ShaderResource] public RWTexture3D<float4> wispNoise;

        /// <summary>128^2 tileable 2D curl field: RG = (dpsi/dy, -dpsi/dx) packed 0..1.</summary>
        [ShaderResource] public RWTexture2D<float4> curlNoise;

        private static uint HashUInt(uint x)
        {
            x ^= x >> 16;
            x *= 0x7feb352du;
            x ^= x >> 15;
            x *= 0x846ca68bu;
            x ^= x >> 16;
            return x;
        }

        private static uint HashCell(int3 p, uint seed)
        {
            uint h = (uint)p.x * 0x9e3779b1u;
            h ^= (uint)p.y * 0x85ebca77u;
            h ^= (uint)p.z * 0xc2b2ae3du;
            h ^= seed * 0x27d4eb2du;
            return HashUInt(h);
        }

        private static int WrapInt(int x, int period)
        {
            int r = x % period;
            return r < 0 ? r + period : r;
        }

        private static float Random01(uint hash)
        {
            return (hash & 0xffffffu) / 16777216f;
        }

        private static float3 RandomDirection(uint hash)
        {
            float x = Random01(hash) * 2f - 1f;
            float y = Random01(HashUInt(hash ^ 0x9e3779b9u)) * 2f - 1f;
            float z = Random01(HashUInt(hash ^ 0x85ebca6bu)) * 2f - 1f;
            float length = math.sqrt(math.max(x * x + y * y + z * z, 1e-6f));
            return new float3(x / length, y / length, z / length);
        }

        private static float PerlinCorner(int ix, int iy, int iz, int dx, int dy, int dz,
            int period, uint seed, float3 f)
        {
            int3 wrapped = new int3(WrapInt(ix + dx, period), WrapInt(iy + dy, period),
                WrapInt(iz + dz, period));
            float3 grad = RandomDirection(HashCell(wrapped, seed));
            return math.dot(grad, new float3(f.x - dx, f.y - dy, f.z - dz));
        }

        private static float PerlinTileable(float3 p, int period, uint seed)
        {
            float3 pf = p * period;
            float3 floorf = math.floor(pf);
            int ix = (int)floorf.x;
            int iy = (int)floorf.y;
            int iz = (int)floorf.z;
            float3 f = pf - floorf;
            float3 u = f * f * f * (f * (f * 6f - 15f) + 10f);

            float n000 = PerlinCorner(ix, iy, iz, 0, 0, 0, period, seed, f);
            float n100 = PerlinCorner(ix, iy, iz, 1, 0, 0, period, seed, f);
            float n010 = PerlinCorner(ix, iy, iz, 0, 1, 0, period, seed, f);
            float n110 = PerlinCorner(ix, iy, iz, 1, 1, 0, period, seed, f);
            float n001 = PerlinCorner(ix, iy, iz, 0, 0, 1, period, seed, f);
            float n101 = PerlinCorner(ix, iy, iz, 1, 0, 1, period, seed, f);
            float n011 = PerlinCorner(ix, iy, iz, 0, 1, 1, period, seed, f);
            float n111 = PerlinCorner(ix, iy, iz, 1, 1, 1, period, seed, f);

            float nx00 = math.lerp(n000, n100, u.x);
            float nx10 = math.lerp(n010, n110, u.x);
            float nx01 = math.lerp(n001, n101, u.x);
            float nx11 = math.lerp(n011, n111, u.x);
            return math.lerp(math.lerp(nx00, nx10, u.y), math.lerp(nx01, nx11, u.y), u.z);
        }

        /// <summary>Periodic Worley F1 in cell units; smaller is closer to a feature point.</summary>
        private static float WorleyF1(float3 p, int cells, uint seed)
        {
            float3 pf = p * cells;
            float3 basef = math.floor(pf);
            int bx = (int)basef.x;
            int by = (int)basef.y;
            int bz = (int)basef.z;
            float minDistSq = 100f;

            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dy = -1; dy <= 1; dy++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int cx = bx + dx;
                        int cy = by + dy;
                        int cz = bz + dz;
                        int3 wrapped = new int3(WrapInt(cx, cells), WrapInt(cy, cells), WrapInt(cz, cells));
                        uint h = HashCell(wrapped, seed);
                        float3 offset = new float3(Random01(h),
                            Random01(HashUInt(h ^ 0x9e3779b9u)),
                            Random01(HashUInt(h ^ 0x85ebca6bu)));
                        float3 feature = new float3(cx + offset.x, cy + offset.y, cz + offset.z);
                        float3 delta = feature - pf;
                        float distSq = math.dot(delta, delta);
                        minDistSq = math.min(minDistSq, distSq);
                    }
                }
            }
            return math.sqrt(minDistSq);
        }

        private static float WorleySoft(float3 p, int cells, uint seed)
        {
            return math.saturate(1f - WorleyF1(p, cells, seed) * 0.9f);
        }

        [Kernel(4, 4, 4)]
        public void BuildBase(uint3 id)
        {
            if (id.x >= BASE_SIZE || id.y >= BASE_SIZE || id.z >= BASE_SIZE) return;
            float3 p = new float3((id.x + 0.5f) / BASE_SIZE, (id.y + 0.5f) / BASE_SIZE,
                (id.z + 0.5f) / BASE_SIZE);

            float perlin01 = math.saturate(PerlinTileable(p, 4, 0x51ed270bu) * 0.8f + 0.5f);
            float w4 = WorleySoft(p, 4, 0x12a3b4c5u);
            float w8 = WorleySoft(p, 8, 0x77b1c2d3u);
            float w16 = WorleySoft(p, 16, 0x4c5d6e7fu);

            // Perlin-Worley: Perlin shape eroded/dilated by the low-frequency Worley
            // structure (Hillaire 2016 / HZD 2015). Mixing with the Worley term keeps
            // the base field from collapsing into isolated specks.
            float pw = math.saturate((perlin01 - (1f - w4)) / math.max(w4, 0.06f));
            float r = math.saturate(math.lerp(w4, perlin01, 0.62f) * 0.55f + pw * 0.45f);

            baseNoise[new int3((int)id.x, (int)id.y, (int)id.z)] = new float4(r, w4, w8, w16);
        }

        [Kernel(4, 4, 4)]
        public void BuildDetail(uint3 id)
        {
            if (id.x >= DETAIL_SIZE || id.y >= DETAIL_SIZE || id.z >= DETAIL_SIZE) return;
            float3 p = new float3((id.x + 0.5f) / DETAIL_SIZE, (id.y + 0.5f) / DETAIL_SIZE,
                (id.z + 0.5f) / DETAIL_SIZE);

            float w8 = WorleySoft(p, 8, 0x91a2b3c4u);
            float w16 = WorleySoft(p, 16, 0x7d6e5f40u);
            float w32 = WorleySoft(p, 32, 0x2b3c4d5eu);
            detailNoise[new int3((int)id.x, (int)id.y, (int)id.z)] = new float4(w8, w16, w32, 1f);
        }

        /// <summary>
        /// Fine wisp level: Worley 16/32 cells plus a vertically-stretched Perlin band. It is
        /// sampled over a 0.8-1.2 km tile by CloudDensityAt, giving the second, smaller
        /// repeating 3D detail scale that HZD uses for wisps and cirrus fibres.
        /// </summary>
        [Kernel(4, 4, 4)]
        public void BuildWisp(uint3 id)
        {
            if (id.x >= WISP_SIZE || id.y >= WISP_SIZE || id.z >= WISP_SIZE) return;
            float3 p = new float3((id.x + 0.5f) / WISP_SIZE, (id.y + 0.5f) / WISP_SIZE,
                (id.z + 0.5f) / WISP_SIZE);
            float w16 = WorleySoft(p, 16, 0x1b2c3d4eu);
            float w32 = WorleySoft(p, 32, 0x6f5e4d3cu);
            float3 stretched = new float3(p.x, p.y * 2f, p.z);
            float pn = math.saturate(PerlinTileable(stretched, 8, 0x9a8b7c6du) * 0.8f + 0.5f);
            wispNoise[new int3((int)id.x, (int)id.y, (int)id.z)] = new float4(w16, w32, pn, 1f);
        }

        /// <summary>
        /// 128^2 tileable 2D curl field (doc 29). The scalar potential is a periodic
        /// 4-cell Perlin field at a fixed z slice; curl = (dpsi/dy, -dpsi/dx), packed to
        /// 0..1 in RG (0.5 = zero) so the detail sampler can warp with one 4-load sample.
        /// </summary>
        [Kernel(8, 8, 1)]
        public void BuildCurl(uint3 id)
        {
            if (id.x >= CURL_SIZE || id.y >= CURL_SIZE) return;
            float2 p = new float2((id.x + 0.5f) / CURL_SIZE, (id.y + 0.5f) / CURL_SIZE);
            float e = 1f / CURL_SIZE;
            float py1 = PerlinTileable(new float3(p.x, p.y + e, 0.37f), 4, 0x3c5d6e7fu);
            float py0 = PerlinTileable(new float3(p.x, p.y - e, 0.37f), 4, 0x3c5d6e7fu);
            float px1 = PerlinTileable(new float3(p.x + e, p.y, 0.37f), 4, 0x3c5d6e7fu);
            float px0 = PerlinTileable(new float3(p.x - e, p.y, 0.37f), 4, 0x3c5d6e7fu);
            float cx = (py1 - py0) / (2f * e);
            float cy = -(px1 - px0) / (2f * e);
            curlNoise[new int2((int)id.x, (int)id.y)] =
                new float4(math.saturate(cx * 0.125f + 0.5f), math.saturate(cy * 0.125f + 0.5f), 0f, 1f);
        }
    }
}
