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
    /// One-time generator for the tileable 256x256 weather field (round 4, docs 01, 02 + 27).
    /// R = coverage (doc 01), G = precipitation, B = cloud type (doc 02), A = max height.
    /// G = 0 and A = 1 are reserved neutral values; B is an independent low-frequency
    /// type field (mean ~.5, 0 = streaky, .5..1 = round).
    /// </summary>
    /// <remarks>
    /// Four slices of the shared 64^3 base noise are sampled at fixed y: the original 01/02 pair
    /// (y = 0.31 at 1x, y = 0.67 at 2x) plus doc 27's detail pair (y = 0.83 at 4x, y = 0.41 at 8x).
    /// Each slice goes through the same raw-density formula + CDF the cloud genera use; the four
    /// are weighted (base pair / 4x / 8x = 0.4878 / 0.3415 / 0.1707 at detailStrength 1) and then
    /// passed through a smooth symmetric contrast curve (smoothstep 0.36..0.64). Detail strength
    /// scales the 4x/8x weights and widens the band from 0.38..0.62 to 0.36..0.64; 0 reproduces
    /// the original two-octave field exactly. The field is exactly tileable: the base noise tiles,
    /// every sampling frequency is an integer, and the lookup wraps with an integer mask.
    /// </remarks>
    [Shader]
    public struct CloudWeatherShader
    {
        private const int WEATHER_SIZE = 256;
        private const int CLOUD_BASE_SIZE = 64;

        /// <summary>Shared 64^3 tileable base noise: R Perlin-Worley, GBA Worley octaves.</summary>
        [ShaderResource] public Texture3D<float4> cloudBaseNoise;

        /// <summary>Tileable RGBA weather field (R = coverage, B = cloud type). Read as an SRV by both cloud shaders.</summary>
        [ShaderResource] public RWTexture2D<float4> weatherMap;

        /// <summary>Field seed: offsets the octaves so a different seed gives a different map.</summary>
        public float weatherSeed;

        /// <summary>Detail octave strength: 0 = the original two-octave 01/02 field exactly, 1 = tuned four-octave field.</summary>
        public float weatherDetailStrength;

        /// <summary>Weather field phase offset in UV units (texels / 256), applied with detail strength.</summary>
        public float weatherPhaseX;
        public float weatherPhaseY;

        private float4 SampleCloudBase(float3 uvw)
        {
            float3 q = math.frac(uvw) * CLOUD_BASE_SIZE;
            float3 fl = math.floor(q);
            int x0 = (int)fl.x;
            int y0 = (int)fl.y;
            int z0 = (int)fl.z;
            int x1 = (x0 + 1) & (CLOUD_BASE_SIZE - 1);
            int y1 = (y0 + 1) & (CLOUD_BASE_SIZE - 1);
            int z1 = (z0 + 1) & (CLOUD_BASE_SIZE - 1);
            float3 f = q - fl;
            float4 c000 = cloudBaseNoise[new int3(x0, y0, z0)];
            float4 c100 = cloudBaseNoise[new int3(x1, y0, z0)];
            float4 c010 = cloudBaseNoise[new int3(x0, y1, z0)];
            float4 c110 = cloudBaseNoise[new int3(x1, y1, z0)];
            float4 c001 = cloudBaseNoise[new int3(x0, y0, z1)];
            float4 c101 = cloudBaseNoise[new int3(x1, y0, z1)];
            float4 c011 = cloudBaseNoise[new int3(x0, y1, z1)];
            float4 c111 = cloudBaseNoise[new int3(x1, y1, z1)];
            float4 c00 = math.lerp(c000, c100, f.x);
            float4 c10 = math.lerp(c010, c110, f.x);
            float4 c01 = math.lerp(c001, c101, f.x);
            float4 c11 = math.lerp(c011, c111, f.x);
            return math.lerp(math.lerp(c00, c10, f.y), math.lerp(c01, c11, f.y), f.z);
        }

        /// <summary>One low-frequency octave as a near-uniform 0..1 coverage value.</summary>
        private float WeatherOctave(float2 uv, float frequency, float sliceY, float2 offset)
        {
            float4 n = SampleCloudBase(new float3(uv * frequency + offset, sliceY));
            float lowFbm = 0.625f * n.g + 0.25f * n.b + 0.125f * n.a;
            float raw = math.saturate((n.r + (1f - lowFbm)) / (1f + (1f - lowFbm)));
            return CloudGenera.Cdf(raw);
        }

        [Kernel(8, 8, 1)]
        public void Build(uint3 id)
        {
            if (id.x >= WEATHER_SIZE || id.y >= WEATHER_SIZE) return;
            float2 uv0 = new float2((id.x + 0.5f) / WEATHER_SIZE, (id.y + 0.5f) / WEATHER_SIZE);
            float detail = math.saturate(weatherDetailStrength);
            // Phase shift so the default camera still looks at a mixed weather composition after
            // the detail octaves break up the old single huge cloud hemisphere (a cyclic shift
            // leaves every field statistic unchanged). Scaled by detail so strength 0 is the
            // original 01/02 field exactly.
            float2 uv = math.frac(uv0 + new float2(weatherPhaseX, weatherPhaseY) * detail);
            float2 seedShift = new float2(math.frac(weatherSeed * 0.137f),
                math.frac(weatherSeed * 0.291f));
            float octaveA = WeatherOctave(uv, 1f, 0.31f,
                seedShift + new float2(0.13f, 0.27f));
            float octaveB = WeatherOctave(uv, 2f, 0.67f,
                new float2(math.frac(weatherSeed * 0.413f), math.frac(weatherSeed * 0.619f))
                + new float2(0.71f, 0.43f));

            // Detail octaves (doc 27): 4x and 8x of the same weather tile from distinct y slices,
            // with seed-derived offsets that stay independent of the type field slices.
            float2 detailShift4 = new float2(math.frac(weatherSeed * 0.259f + 0.5468f),
                math.frac(weatherSeed * 0.377f + 0.0604f));
            float2 detailShift8 = new float2(math.frac(weatherSeed * 0.613f + 0.0876f),
                math.frac(weatherSeed * 0.743f + 0.5136f));
            float octave4 = WeatherOctave(uv, 4f, 0.83f, detailShift4);
            float octave8 = WeatherOctave(uv, 8f, 0.41f, detailShift8);

            // Weighted four-octave field: base pair + 4x + 8x. detailStrength 0 sets wb = 1 and
            // the original 0.38..0.62 contrast band, reproducing the 01/02 field exactly; 1 gives
            // the tuned 4x/8x weights (.70/.35 relative to the base pair). The band widens with
            // detail so the added octaves do not increase saturation.
            float w4 = 0.3415f * detail;
            float w8 = 0.1707f * detail;
            float wb = 1f - w4 - w8;
            float coverage = wb * (0.5f * (octaveA + octaveB)) + w4 * octave4 + w8 * octave8;
            // Smooth contrast curve: the CDF octaves concentrate near 0.5, so a wide symmetric
            // smoothstep turns the interquartile band into full clear/cloudy weather systems.
            // It is C1 continuous, symmetric (mean stays ~0.5) and never produces a hard step.
            float halfWidth = 0.12f + 0.02f * detail;
            coverage = math.smoothstep(0.5f - halfWidth, 0.5f + halfWidth, coverage);

            // Cloud type (B, doc 02): an independent low-frequency field from its own noise
            // slices. Mean stays ~0.5, correlation to R is ~0, and the same contrast band
            // gives about half the sky a streak bias (type < .5); 0.5..1 is round.
            float2 typeShiftA = new float2(math.frac(weatherSeed * 0.331f) + 0.935f,
                math.frac(weatherSeed * 0.709f) + 0.342f);
            float2 typeShiftB = new float2(math.frac(weatherSeed * 0.547f) + 0.443f,
                math.frac(weatherSeed * 0.857f) + 0.558f);
            float typeA = WeatherOctave(uv, 1f, 0.55f, typeShiftA);
            float typeB = WeatherOctave(uv, 2f, 0.27f, typeShiftB);
            float weatherType = math.smoothstep(0.375f, 0.615f, 0.5f * (typeA + typeB));
            weatherMap[new int2((int)id.x, (int)id.y)] = new float4(coverage, 0f, weatherType, 1f);
        }
    }
}
