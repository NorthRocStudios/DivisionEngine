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
    /// Post-SDF, full-resolution procedural sky pass. It overwrites only the pixels the
    /// exact-SDF trace left as sky with a high-resolution cloud march over the cloud-free
    /// sky-view LUT, then applies the aerial-perspective volume to the opaque pixels.
    /// Reflections and refractions keep using the lower-resolution sky environment that
    /// SDFShader3D samples, so both paths share the same atmosphere and layer stack.
    /// </summary>
    [Shader]
    public struct SkyDetailShader
    {
        private const float TAU = 6.28318530717959f;
        private const int TRANSMITTANCE_WIDTH = 256;
        private const int TRANSMITTANCE_HEIGHT = 64;
        private const int CLOUD_BASE_SIZE = 64;
        private const int CLOUD_DETAIL_SIZE = 32;
        private const int CLOUD_WISP_SIZE = 32;
        private const int CLOUD_CACHE_X = 96;
        private const int CLOUD_CACHE_Z = 96;
        private const int CLOUD_CACHE_Y = 24;
        private const float CLOUD_CACHE_WORLD_KM = 48f;
        private const float CLOUD_CACHE_HEIGHT_KM = 12f;
        private const int AERIAL_SIZE = 32;
        private const float AtmosphereSkyCalibration = 0.12f;

        public float width;
        public float height;
        public float2 jitter;

        // Mirror of the AtmosphereLutsShader fields needed by the shared cloud helpers.
        public float bottomRadius;
        public float topRadius;
        public float viewHeight;
        public int cloudsEnabled;
        public int cloudLayerCount;
        public float cloudTime;
        public float2 cloudWind;
        public float cloudExtinction;
        public int cloudQuality;
        public int aerialEnabled;
        public float aerialStrength;
        public int cloudShadows;
        public float cloudShadowStrength;
        // Footprint-LOD inputs: tan(field-of-view / 2) and the consuming pass's height in pixels.
        public float camScreenDist;
        public float cloudLodResolution;

        // Cloud-only temporal accumulation (previous-frame reprojection). History stores only
        // the cloud contribution, never the Hillaire sky radiance or the sun disc.
        public int frameIndex;
        public int cloudTemporalEnabled;
        public int historyValid;
        public float historyWeight;
        public float3 prevCamForward;
        public float3 prevCamRight;
        public float3 prevCamUp;
        public float prevCamScreenDist;
        public float prevAspect;

        // Optional baked cloud density cache (96 x 96 x 24 over a 48 x 48 x 12 km box).
        public int cloudCacheEnabled;
        public float2 cloudCacheCenterXZ;

        [ShaderResource] public StructuredBuffer<SDFWorldDTO> worldData;
        [ShaderResource] public Texture2D<float4> inputColor;
        [ShaderResource] public Buffer<uint2> entityIdBuffer;
        [ShaderResource] public Texture2D<float4> depthNormals;
        [ShaderResource] public Texture2D<float4> primaryPosition;
        [ShaderResource] public Texture2D<float4> clearSkyView;
        [ShaderResource] public Texture2D<float4> transmittanceLut;
        [ShaderResource] public Texture3D<float4> cloudBaseNoise;
        [ShaderResource] public Texture3D<float4> cloudDetailNoise;
        [ShaderResource] public Texture3D<float4> cloudWispNoise;
        [ShaderResource] public Texture3D<float4> cloudDensityCache;
        [ShaderResource] public StructuredBuffer<CloudLayerDTO> cloudLayers;
        [ShaderResource] public Texture3D<float4> aerialPerspective;
        [ShaderResource] public Texture2D<float4> historyRead;
        [ShaderResource] public Texture2D<float4> historyMetaRead;
        [ShaderResource] public RWTexture2D<float4> historyWrite;
        [ShaderResource] public RWTexture2D<float4> historyMetaWrite;
        [ShaderResource] public RWTexture2D<float4> outputTexture;

        private static float AtmosphereLimbDarkenedSun(float3 rayDir, float3 sunDirection,
            float angularRadius, float falloff)
        {
            float cosAngle = math.clamp(math.dot(rayDir, sunDirection), -1f, 1f);
            float angle = math.acos(cosAngle);
            float radius = math.max(angularRadius, 1e-4f);
            float soft = math.max(falloff, 1e-4f);
            if (angle > radius + soft) return 0f;
            float edge = math.saturate((radius + soft - angle) / soft);
            float normalized = math.saturate(1f - (angle * angle) / (radius * radius));
            float limb = 0.35f + 0.65f * math.sqrt(normalized);
            return edge * limb;
        }

        private float3 SampleTransmittanceLut(float2 uv)
        {
            float fx = uv.x * TRANSMITTANCE_WIDTH - 0.5f;
            float fy = uv.y * TRANSMITTANCE_HEIGHT - 0.5f;
            int x0 = (int)math.floor(fx);
            int y0 = (int)math.floor(fy);
            float tx = fx - x0;
            float ty = fy - y0;
            int x1 = math.clamp(x0 + 1, 0, TRANSMITTANCE_WIDTH - 1);
            int y1 = math.clamp(y0 + 1, 0, TRANSMITTANCE_HEIGHT - 1);
            x0 = math.clamp(x0, 0, TRANSMITTANCE_WIDTH - 1);
            y0 = math.clamp(y0, 0, TRANSMITTANCE_HEIGHT - 1);
            float4 c00 = transmittanceLut.Load(new int2(x0, y0));
            float4 c10 = transmittanceLut.Load(new int2(x1, y0));
            float4 c01 = transmittanceLut.Load(new int2(x0, y1));
            float4 c11 = transmittanceLut.Load(new int2(x1, y1));
            return math.lerp(math.lerp(c00.rgb, c10.rgb, tx), math.lerp(c01.rgb, c11.rgb, tx), ty);
        }

        private float3 SampleTransmittanceToSun(float3 planetPosition, float3 sunDirection)
        {
            float radius = math.length(planetPosition);
            float cosZenith = math.clamp(math.dot(planetPosition / math.max(radius, 1e-5f), sunDirection), -1f, 1f);
            float H = math.sqrt(math.max(topRadius * topRadius - bottomRadius * bottomRadius, 1e-6f));
            float rho = math.sqrt(math.max(radius * radius - bottomRadius * bottomRadius, 0f));
            float discriminant = radius * radius * (cosZenith * cosZenith - 1f) + topRadius * topRadius;
            float d = math.max(0f, -radius * cosZenith + math.sqrt(math.max(discriminant, 0f)));
            float dMin = topRadius - radius;
            float dMax = rho + H;
            float xMu = (d - dMin) / math.max(dMax - dMin, 1e-6f);
            float xR = rho / H;
            float2 uv = new float2(math.clamp(xMu, 0f, 1f), math.clamp(xR, 0f, 1f));
            return SampleTransmittanceLut(uv);
        }

        private float4 SampleAerial(float3 uvw)
        {
            float fx = uvw.x * AERIAL_SIZE - 0.5f;
            float fy = uvw.y * AERIAL_SIZE - 0.5f;
            float fz = uvw.z * AERIAL_SIZE - 0.5f;
            int x0 = (int)math.floor(fx);
            int y0 = (int)math.floor(fy);
            int z0 = (int)math.floor(fz);
            float tx = fx - x0;
            float ty = fy - y0;
            float tz = fz - z0;
            int x1 = math.clamp(x0 + 1, 0, AERIAL_SIZE - 1);
            int y1 = math.clamp(y0 + 1, 0, AERIAL_SIZE - 1);
            int z1 = math.clamp(z0 + 1, 0, AERIAL_SIZE - 1);
            x0 = math.clamp(x0, 0, AERIAL_SIZE - 1);
            y0 = math.clamp(y0, 0, AERIAL_SIZE - 1);
            z0 = math.clamp(z0, 0, AERIAL_SIZE - 1);
            float4 c000 = aerialPerspective[new int3(x0, y0, z0)];
            float4 c100 = aerialPerspective[new int3(x1, y0, z0)];
            float4 c010 = aerialPerspective[new int3(x0, y1, z0)];
            float4 c110 = aerialPerspective[new int3(x1, y1, z0)];
            float4 c001 = aerialPerspective[new int3(x0, y0, z1)];
            float4 c101 = aerialPerspective[new int3(x1, y0, z1)];
            float4 c011 = aerialPerspective[new int3(x0, y1, z1)];
            float4 c111 = aerialPerspective[new int3(x1, y1, z1)];
            float4 c00 = math.lerp(c000, c100, tx);
            float4 c10 = math.lerp(c010, c110, tx);
            float4 c01 = math.lerp(c001, c101, tx);
            float4 c11 = math.lerp(c011, c111, tx);
            return math.lerp(math.lerp(c00, c10, ty), math.lerp(c01, c11, ty), tz);
        }

        private float3 ApplyAerialPerspective(float3 color, int2 pixel, float depth, SDFWorldDTO world)
        {
            if (depth <= 0f || world.skyType != 3 || aerialEnabled == 0 || aerialStrength <= 0f) return color;
            float nearKm = math.max(world.nearPlane * 0.001f, 0.001f);
            float farKm = math.max(world.farPlane * 0.001f, nearKm + 0.01f);
            float aerialMaxKm = math.clamp(farKm * 1.15f, 8f, 128f);
            float w = math.sqrt(math.saturate(depth * 0.001f / aerialMaxKm));
            float2 screenUv = new float2((pixel.x + 0.5f) / width, (pixel.y + 0.5f) / height);
            float4 ap = SampleAerial(new float3(screenUv.x, screenUv.y, w));
            if (!IsFinite(ap.rgb) || !IsFinite(ap.a)) return color;
            float strength = math.saturate(aerialStrength);
            return ap.rgb * strength + color * (1f - math.saturate(ap.a * strength));
        }

        private static bool IsFinite(float value)
        {
            return math.abs(value) < 1e30f;
        }

        private static bool IsFinite(float3 value)
        {
            return IsFinite(value.x) && IsFinite(value.y) && IsFinite(value.z);
        }

        // <cloud-parity:samplers>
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

        private float4 SampleCloudDetail(float3 uvw)
        {
            float3 q = math.frac(uvw) * CLOUD_DETAIL_SIZE;
            float3 fl = math.floor(q);
            int x0 = (int)fl.x;
            int y0 = (int)fl.y;
            int z0 = (int)fl.z;
            int x1 = (x0 + 1) & (CLOUD_DETAIL_SIZE - 1);
            int y1 = (y0 + 1) & (CLOUD_DETAIL_SIZE - 1);
            int z1 = (z0 + 1) & (CLOUD_DETAIL_SIZE - 1);
            float3 f = q - fl;
            float4 c000 = cloudDetailNoise[new int3(x0, y0, z0)];
            float4 c100 = cloudDetailNoise[new int3(x1, y0, z0)];
            float4 c010 = cloudDetailNoise[new int3(x0, y1, z0)];
            float4 c110 = cloudDetailNoise[new int3(x1, y1, z0)];
            float4 c001 = cloudDetailNoise[new int3(x0, y0, z1)];
            float4 c101 = cloudDetailNoise[new int3(x1, y0, z1)];
            float4 c011 = cloudDetailNoise[new int3(x0, y1, z1)];
            float4 c111 = cloudDetailNoise[new int3(x1, y1, z1)];
            float4 c00 = math.lerp(c000, c100, f.x);
            float4 c10 = math.lerp(c010, c110, f.x);
            float4 c01 = math.lerp(c001, c101, f.x);
            float4 c11 = math.lerp(c011, c111, f.x);
            return math.lerp(math.lerp(c00, c10, f.y), math.lerp(c01, c11, f.y), f.z);
        }

        private float4 SampleCloudWisp(float3 uvw)
        {
            float3 q = math.frac(uvw) * CLOUD_WISP_SIZE;
            float3 fl = math.floor(q);
            int x0 = (int)fl.x;
            int y0 = (int)fl.y;
            int z0 = (int)fl.z;
            int x1 = (x0 + 1) & (CLOUD_WISP_SIZE - 1);
            int y1 = (y0 + 1) & (CLOUD_WISP_SIZE - 1);
            int z1 = (z0 + 1) & (CLOUD_WISP_SIZE - 1);
            float3 f = q - fl;
            float4 c000 = cloudWispNoise[new int3(x0, y0, z0)];
            float4 c100 = cloudWispNoise[new int3(x1, y0, z0)];
            float4 c010 = cloudWispNoise[new int3(x0, y1, z0)];
            float4 c110 = cloudWispNoise[new int3(x1, y1, z0)];
            float4 c001 = cloudWispNoise[new int3(x0, y0, z1)];
            float4 c101 = cloudWispNoise[new int3(x1, y0, z1)];
            float4 c011 = cloudWispNoise[new int3(x0, y1, z1)];
            float4 c111 = cloudWispNoise[new int3(x1, y1, z1)];
            float4 c00 = math.lerp(c000, c100, f.x);
            float4 c10 = math.lerp(c010, c110, f.x);
            float4 c01 = math.lerp(c001, c101, f.x);
            float4 c11 = math.lerp(c011, c111, f.x);
            return math.lerp(math.lerp(c00, c10, f.y), math.lerp(c01, c11, f.y), f.z);
        }
        // </cloud-parity:samplers>

        /// <summary>
        /// Trilinear sample of the optional baked per-layer density volume. Returns -1 when
        /// the point is outside the cache or within its border fade so the caller can fall
        /// back to the procedural density.
        /// </summary>
        private float SampleCloudDensityCache(int layerIndex, float3 pos)
        {
            if ((uint)layerIndex > 3u) return -1f;
            float3 center = new float3(cloudCacheCenterXZ.x, bottomRadius, cloudCacheCenterXZ.y);
            float3 rel = pos - center;
            float u = rel.x / CLOUD_CACHE_WORLD_KM + 0.5f;
            float v = rel.z / CLOUD_CACHE_WORLD_KM + 0.5f;
            float w = rel.y / CLOUD_CACHE_HEIGHT_KM;
            if (u < 0f || u > 1f || v < 0f || v > 1f || w < 0f || w > 1f) return -1f;
            if (math.min(math.min(u, 1f - u), math.min(v, 1f - v)) < 0.025f) return -1f;
            float3 q = new float3(u * CLOUD_CACHE_X - 0.5f, v * CLOUD_CACHE_Z - 0.5f,
                w * CLOUD_CACHE_Y - 0.5f);
            float3 fl = math.floor(q);
            int x0 = (int)fl.x;
            int y0 = (int)fl.y;
            int z0 = (int)fl.z;
            float3 f = q - fl;
            int x1 = math.clamp(x0 + 1, 0, CLOUD_CACHE_X - 1);
            int y1 = math.clamp(y0 + 1, 0, CLOUD_CACHE_Z - 1);
            int z1 = math.clamp(z0 + 1, 0, CLOUD_CACHE_Y - 1);
            x0 = math.clamp(x0, 0, CLOUD_CACHE_X - 1);
            y0 = math.clamp(y0, 0, CLOUD_CACHE_Z - 1);
            z0 = math.clamp(z0, 0, CLOUD_CACHE_Y - 1);
            float4 c000 = cloudDensityCache[new int3(x0, y0, z0)];
            float4 c100 = cloudDensityCache[new int3(x1, y0, z0)];
            float4 c010 = cloudDensityCache[new int3(x0, y1, z0)];
            float4 c110 = cloudDensityCache[new int3(x1, y1, z0)];
            float4 c001 = cloudDensityCache[new int3(x0, y0, z1)];
            float4 c101 = cloudDensityCache[new int3(x1, y0, z1)];
            float4 c011 = cloudDensityCache[new int3(x0, y1, z1)];
            float4 c111 = cloudDensityCache[new int3(x1, y1, z1)];
            float4 c00 = math.lerp(c000, c100, f.x);
            float4 c10 = math.lerp(c010, c110, f.x);
            float4 c01 = math.lerp(c001, c101, f.x);
            float4 c11 = math.lerp(c011, c111, f.x);
            float4 c = math.lerp(math.lerp(c00, c10, f.y), math.lerp(c01, c11, f.y), f.z);
            return layerIndex == 0 ? c.x : (layerIndex == 1 ? c.y : (layerIndex == 2 ? c.z : c.w));
        }

        // <cloud-parity:families>
        private float CumulusDensity(CloudLayerDTO layer, float2 h, float f, float altitude,
            bool useDetail, float footKm, float noiseScale, float coverageMul)
        {
            float S = math.max(layer.scale, 0.1f) * noiseScale;
            float aniso = math.max(layer.anisotropy, 1f);

            // Wind-stretched volume, vertically stretched 2.5x so f spans real 3D structure.
            float3 q = new float3(h.x / (S * aniso), f * (layer.thickness / S) * CloudGenera.CUMULUS_VERT_STRETCH, h.y / S)
                + layer.seed * new float3(13.17f, 5.21f, 7.63f);

            // Domain warp: ONE extra low-frequency base sample, 3D vector displacement.
            float4 wn = SampleCloudBase(q * 0.45f + new float3(0.31f, 0.77f, 0.53f));
            q += (new float3(wn.a, wn.g, wn.b) - 0.5f) * (2.0f * layer.warp);

            float4 n = SampleCloudBase(q);
            float lowFbm = 0.625f * n.g + 0.25f * n.b + 0.125f * n.a;
            float raw = math.saturate((n.r + (1f - lowFbm)) / (1f + (1f - lowFbm)));
            float c = CloudGenera.Cover(CloudGenera.Cdf(raw), math.saturate(layer.coverage * coverageMul));
            if (c <= 0.001f) return 0f;

            // Flat base (3 % of thickness) and a broad dome; the 3D shape supplies the billows.
            float baseRamp = math.smoothstep(0f, 0.03f, f);
            float dome = 1f - math.smoothstep(0.62f, 1f, f);
            float shape = c * baseRamp * dome;
            if (!useDetail || layer.erosion <= 0.001f) return shape * layer.density;

            // 3D detail in the same wind-stretched frame; footprint-filtered, never faded to 0.
            float detailTile = math.max(layer.detailScale, 0.05f);
            float3 qd = new float3(h.x / (detailTile * aniso), altitude / detailTile,
                h.y / detailTile) + layer.seed * new float3(7.1f, 11.3f, 17.9f);
            float hi = CloudGenera.WORLEY_MEAN;
            if (CloudGenera.LodVisible(footKm, detailTile))
                hi = CloudGenera.DetailHi(SampleCloudDetail(qd), footKm, detailTile);
            hi = math.lerp(hi, 1f - hi, math.saturate(f * 10f));

            float ws = detailTile * CloudGenera.WISP_TILE;
            float wi = CloudGenera.WISP_MEAN;
            if (CloudGenera.LodVisible(footKm, ws))
            {
                float3 qw = new float3(h.x / (ws * aniso), altitude / ws, h.y / ws)
                    + layer.seed * new float3(3.3f, 7.7f, 2.9f);
                wi = CloudGenera.WispHi(SampleCloudWisp(qw), footKm, ws);
            }
            wi = math.lerp(wi, 1f - wi, math.saturate(f * 10f));
            hi = math.lerp(hi, wi, CloudGenera.WispMix(layer.kind));

            return CloudGenera.Erode(shape, hi, layer.erosion) * layer.density;
        }

        private float DeckDensity(CloudLayerDTO layer, float2 h, float f, float altitude,
            bool useDetail, float footKm, float noiseScale, float coverageMul)
        {
            float S = math.max(layer.scale, 0.1f) * noiseScale;
            float aniso = math.max(layer.anisotropy, 1f);
            float2 p2 = new float2(h.x / (S * aniso), h.y / S) + layer.seed * new float2(5.17f, 9.31f);
            float sy = 0.31f + 0.37f * math.frac(layer.seed * 0.173f);

            // 2D domain warp: one low-frequency slice of the same volume.
            float4 w = SampleCloudBase(new float3(p2 * 0.5f + new float2(0.17f, 0.63f), sy + 0.23f));
            p2 += (new float2(w.b, w.a) - 0.5f) * (2.0f * layer.warp);

            // 2D macro shape.
            float4 s = SampleCloudBase(new float3(p2, sy));
            float low = 0.625f * s.g + 0.25f * s.b + 0.125f * s.a;
            float raw = math.saturate((s.r + (1f - low)) / (1f + (1f - low)));
            float sh = CloudGenera.Cdf(raw);

            // Cell field from the same slice: cells are Worley peaks (8 & 16 cells).
            float cell = math.saturate((0.65f * s.b + 0.35f * s.a - 0.30f) / 0.55f);
            sh = math.lerp(sh, cell, CloudGenera.DeckCellMix(layer.kind));

            float c = CloudGenera.Cover(sh, math.saturate(layer.coverage * coverageMul));
            if (c <= 0.001f) return 0f;

            // Top-heightfield slab: flat base, softly bounded, top rises with the column.
            float top = math.lerp(0.30f, 1.0f, c);
            float baseRamp = math.smoothstep(0f, CloudGenera.DeckBaseSoft(layer.kind), f);
            float slab = math.saturate((top - f) / CloudGenera.DeckTopSoft(layer.kind));
            float shape = c * baseRamp * slab;
            if (!useDetail || layer.erosion <= 0.001f) return shape * layer.density;

            // 2D detail in the same wind-stretched frame, tile = detailScale.
            float detailTile = math.max(layer.detailScale, 0.05f);
            float hi = CloudGenera.WORLEY_MEAN;
            if (CloudGenera.LodVisible(footKm, detailTile))
            {
                float2 pD = new float2(h.x / (detailTile * aniso), h.y / detailTile)
                    + layer.seed * new float2(3.7f, 8.3f);
                float4 d = SampleCloudDetail(new float3(pD, 0.43f + 0.21f * math.frac(layer.seed)));
                hi = CloudGenera.DetailHi(d, footKm, detailTile);
            }
            return CloudGenera.Erode(shape, hi, layer.erosion) * layer.density;
        }

        private float CirrusDensity(CloudLayerDTO layer, float2 h, float f, float altitude,
            bool useDetail, float footKm, float noiseScale, float coverageMul)
        {
            float S = math.max(layer.scale, 0.1f) * noiseScale;
            float aniso = math.max(layer.anisotropy, 1f);
            float windSpeed = math.length(cloudWind);

            float2 pA = new float2(h.x / (S * aniso), h.y / S) + layer.seed * new float2(4.37f, 7.91f);
            float2 pB = new float2(h.x / (S * aniso * 0.42f), h.y / (S * 0.42f))
                + layer.seed * new float2(7.47f, 13.51f);
            // Strand layer drifts 35 % faster than the veil (same sign convention as windOffset).
            pB.x += cloudTime * layer.speed * windSpeed * 0.35f / (S * aniso * 0.42f);

            float sy = 0.37f + 0.23f * math.frac(layer.seed * 0.137f);
            // One shared 2D warp: the whole layer bends together (torn, feathered edges).
            float4 w = SampleCloudBase(new float3(pA * 0.55f, sy));
            float2 wv = (new float2(w.b, w.a) - 0.5f) * (2.0f * layer.warp);
            pA += wv;
            pB += wv * 0.8f;

            float4 A = SampleCloudBase(new float3(pA, sy));
            float lowA = 0.625f * A.g + 0.25f * A.b + 0.125f * A.a;
            float veil = CloudGenera.Cdf(math.saturate((A.r + (1f - lowA)) / (1f + (1f - lowA))));

            float4 B = SampleCloudBase(new float3(pB, sy + 0.17f));
            float lowB = 0.625f * B.g + 0.25f * B.b + 0.125f * B.a;
            float strand = CloudGenera.Cdf(math.saturate((B.r + (1f - lowB)) / (1f + (1f - lowB))));

            float detailTile = math.max(layer.detailScale, 0.05f);
            float ws = detailTile * CloudGenera.WISP_TILE;
            float wispHi = CloudGenera.WISP_MEAN;
            if (CloudGenera.LodVisible(footKm, ws))
            {
                float2 pW = new float2(h.x / (ws * aniso), h.y / ws) + layer.seed * new float2(1.3f, 2.7f);
                wispHi = CloudGenera.WispHi(SampleCloudWisp(new float3(pW, 0.5f)), footKm, ws);
            }
            float fibre = 0.35f + 0.90f * wispHi;
            float field = math.saturate(0.50f * veil + 0.50f * strand * fibre);
            float c = CloudGenera.Cover(field, math.saturate(layer.coverage * coverageMul));
            if (c <= 0.001f) return 0f;

            // Thin 2.5D sheet: soft base, top-heightfield, no hard top edge.
            float top = math.lerp(0.40f, 1.0f, c);
            float baseRamp = math.smoothstep(0f, 0.20f, f);
            float slab = math.saturate((top - f) / 0.60f);
            float shape = c * baseRamp * slab;

            if (useDetail && layer.erosion > 0.001f)
            {
                float hi = CloudGenera.WORLEY_MEAN;
                if (CloudGenera.LodVisible(footKm, detailTile))
                {
                    float4 d = SampleCloudDetail(new float3(pB * (S / detailTile), sy + 0.41f));
                    hi = CloudGenera.DetailHi(d, footKm, detailTile);
                }
                shape = CloudGenera.Erode(shape, hi, layer.erosion);
            }
            return shape * layer.density;
        }
        // </cloud-parity:families>

        private float CloudDensityAt(CloudLayerDTO layer, float3 pos, bool useDetail,
            float viewDistanceKm, float stepLenKm)
        {
            float altitude = math.length(pos) - bottomRadius;
            float f = (altitude - layer.baseAltitude) / math.max(layer.thickness, 1e-4f);
            if (f < 0f || f > 1f) return 0f;

            float footKm = CloudGenera.Footprint(viewDistanceKm, stepLenKm, camScreenDist, cloudLodResolution);
            float3 windOffset = new float3(cloudWind.x, 0f, cloudWind.y) * (cloudTime * layer.speed);
            float2 h = CloudGenera.WindFrame(pos.xz + windOffset.xz, cloudWind);

            if (layer.kind == 0)
                return CumulusDensity(layer, h, f, altitude, useDetail, footKm, 1f, 1f);
            if (layer.kind == 4)
                return CirrusDensity(layer, h, f, altitude, useDetail, footKm, 1f, 1f);
            return DeckDensity(layer, h, f, altitude, useDetail, footKm, 1f, 1f);
        }

        // <cloud-parity:light-tau>
        /// <summary>Optical depth from a cloud sample toward the sun: per-kind cone taps plus one far tap.</summary>
        private float CloudLightTau(CloudLayerDTO layer, float3 pos, float3 sunDir, float lightJitter)
        {
            int taps = CloudGenera.LightConeTaps(layer.kind);
            if (taps <= 0) return 0f;
            float stepLen = layer.thickness / 3.5f;
            float coneJitter = math.frac(lightJitter + layer.seed * 0.173f);
            float farJitter = math.frac(lightJitter * 1.618f + layer.seed * 0.291f + 0.37f);
            float tau = 0f;
            for (int i = 0; i < taps; i++)
            {
                float t = stepLen * (i + 0.08f + 0.84f * coneJitter);
                float d = CloudDensityAt(layer, pos + sunDir * t, false, 0f, stepLen);
                tau += d * cloudExtinction * stepLen;
            }
            float dFar = CloudDensityAt(layer, pos + sunDir * (layer.thickness * (1.4f + 0.8f * farJitter)), false, 0f, stepLen);
            tau += dFar * cloudExtinction * layer.thickness;
            return tau;
        }
        // </cloud-parity:light-tau>

        /// <summary>
        /// Front-to-back integration through one spherical cloud shell. Returns in-scattered
        /// radiance for unit sun illuminance and reports the layer's view transmittance.
        /// </summary>
        private float3 IntegrateCloudLayer(CloudLayerDTO layer, float3 ro, float3 rd, float3 sunDir,
            float cosSunView, float3 skyRadiance, float viewJitter, float lightJitter,
            int layerIndex, out float layerTransmittance)
        {
            layerTransmittance = 1f;
            if (layer.enabled == 0 || layer.thickness <= 0f || layer.coverage <= 0f) return new float3(0f);

            // Fade clouds out through the last few degrees above the horizon. Grazing rays
            // cut a huge span of the shell and the coarse march aliases into a blocky band there.
            float horizonFade = math.smoothstep(0.01f, 0.10f, rd.y);
            if (horizonFade <= 0.001f) return new float3(0f);

            float rBottom = bottomRadius + layer.baseAltitude;
            float rTop = rBottom + layer.thickness;
            float2 topRange = CloudGenera.CloudSphereRange(ro, rd, rTop);
            if (topRange.y <= 0f) return new float3(0f);
            float2 bottomRange = CloudGenera.CloudSphereRange(ro, rd, rBottom);

            float tStart = math.max(topRange.x, 0f);
            float tEnd = topRange.y;
            if (bottomRange.y > 0f)
            {
                if (bottomRange.x > tStart) tEnd = math.min(tEnd, bottomRange.x);
                if (tStart > bottomRange.x && tStart < bottomRange.y) tStart = bottomRange.y;
            }
            if (tEnd <= tStart) return new float3(0f);

            float span = tEnd - tStart;
            int steps = layer.steps > 0 ? layer.steps : CloudGenera.DefaultSteps(layer.kind);
            if (cloudQuality == 0) steps = math.max(4, steps * 2 / 3);
            else if (cloudQuality == 2) steps = steps * 3 / 2;

            float stepLen = span / steps;
            // Full-step, unbiased jitter; the caller supplies an interleaved-gradient /
            // golden-ratio sequence so the temporal accumulation has something to average.
            float t = tStart + stepLen * viewJitter;

            float3 accum = new float3(0f);
            float trans = 1f;
            float soft = math.saturate(layer.lighting);
            int taps = CloudGenera.LightConeTaps(layer.kind);
            // A broad second lobe stands in for the forward-biased single-scattering
            // plus higher scattering orders: pure g=0.8 leaves cloud sides almost black.
            float phaseBroad = 0.55f * CloudGenera.CloudPhase(cosSunView, math.lerp(0.80f, 0.86f, soft))
                + 0.45f * CloudGenera.CloudPhase(cosSunView, 0.25f);
            float phaseMs = CloudGenera.CloudPhase(cosSunView, 0.35f);

            for (int i = 0; i < steps; i++)
            {
                float3 p = ro + rd * t;
                float altitude = math.length(p) - bottomRadius;
                float f = (altitude - layer.baseAltitude) / math.max(layer.thickness, 1e-4f);
                if (f >= 0f && f <= 1f)
                {
                    float dens = -1f;
                    if (cloudCacheEnabled != 0)
                        dens = SampleCloudDensityCache(layerIndex, p);
                    if (dens < 0f) dens = CloudDensityAt(layer, p, true, t, stepLen);
                    if (dens > 0.004f)
                    {
                        float sigma = dens * cloudExtinction;
                        float lightTau = taps > 0 ? CloudLightTau(layer, p, sunDir, lightJitter) : 0f;
                        float3 sunTrans = SampleTransmittanceToSun(p, sunDir);
                        float tau = lightTau * math.lerp(1.0f, 0.15f, soft);
                        float sunT = math.exp(-tau);
                        float powder = math.lerp(1f - math.exp(-2f * tau), 1f, soft);
                        float sunGain = math.lerp(1f, 0.70f, soft);
                        float msGain = math.lerp(1f, 1.50f, soft);
                        float ambGain = math.lerp(1f, 1.50f, soft);
                        float skyLum = math.dot(skyRadiance, new float3(0.2126f, 0.7152f, 0.0722f));
                        float3 ambientTint = math.lerp(skyRadiance, new float3(skyLum), 0.75f);
                        float3 ambient = (ambientTint * 1.2f + new float3(0.018f, 0.020f, 0.024f))
                            * (0.30f + 0.70f * f) * ambGain;
                        float3 direct = sunTrans * sunGain * (3.0f * phaseBroad * sunT * powder
                            + 0.55f * msGain * phaseMs * math.exp(-0.35f * tau));
                        float3 source = direct + ambient;

                        float segTrans = math.exp(-sigma * stepLen);
                        accum += (trans * (1f - segTrans)) * source;
                        trans *= segTrans;
                        if (trans < 0.02f) break;
                    }
                }
                t += stepLen;
            }

            layerTransmittance = math.lerp(1f, trans, horizonFade);
            return accum * horizonFade;
        }

        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            if (pixel.x >= (int)width || pixel.y >= (int)height) return;

            SDFWorldDTO world = worldData[0];
            float4 source = inputColor[pixel];
            // Sky pixels have no geometric normal (the SDF G-buffer leaves gba at zero);
            // hit pixels have a unit geometric normal. This mask is written by the same
            // primary dispatch as the colour, so it is always in sync with the frame.
            float3 geoNormal = depthNormals[pixel].gba;
            if (math.dot(geoNormal, geoNormal) > 0.01f)
            {
                historyWrite[pixel] = new float4(0f, 0f, 0f, 0f);
                historyMetaWrite[pixel] = new float4(0f, 0f, 0f, 0f);
                float depth = depthNormals[pixel].r * (world.farPlane - world.nearPlane);
                outputTexture[pixel] = new float4(ApplyAerialPerspective(source.rgb, pixel, depth, world), 1f);
                return;
            }

            float2 uv = ((new float2(pixel.x + 0.5f, pixel.y + 0.5f) + jitter)
                / new float2(width, height)) * 2f - 1f;
            float3 viewDir = math.normalize(world.camForward
                + world.camRight * (uv.x * (width / height) * world.camScreenDist)
                + world.camUp * (uv.y * world.camScreenDist));

            float3 rayDir = viewDir;

            // Mirror BuildSkyView's horizon folding so sky pixels below the horizon use
            // the readable horizon band instead of a clipped ground colour.
            if (viewDir.y < 0f)
            {
                viewDir = math.normalize(new float3(viewDir.x, 0f, viewDir.z)
                    + new float3(1e-5f, 0f, 0f));
            }

            float y = math.clamp(viewDir.y, -1f, 1f);
            float signY = y >= 0f ? 1f : -1f;
            float v = 0.5f - 0.5f * signY * math.sqrt(math.abs(y));
            float u = math.atan2(viewDir.x, viewDir.z) / TAU + 0.5f;
            float4 clearSky = clearSkyView.SampleLevel(new float2(u, v), 0f);

            float3 sunDir = math.normalize(world.mainLightDir + new float3(1e-6f, 1e-6f, 1e-6f));
            float3 skyRadiance = clearSky.rgb;
            float3 cloudAccum = new float3(0f);
            float cloudTransmittance = 1f;

            if (cloudsEnabled != 0 && cloudLayerCount > 0)
            {
                float2 pc = new float2(pixel.x + 0.5f, pixel.y + 0.5f);
                float ign = math.frac(52.9829189f * math.frac(math.dot(pc, new float2(0.06711056f, 0.00583715f))));
                int jf = frameIndex & 255;
                float viewJitter = math.frac(ign + jf * 0.61803398875f);
                float lightJitter = math.frac(ign + jf * 0.7548776662f + 0.5f);
                float3 ro = new float3(0f, viewHeight, 0f);
                float cosSunView = math.dot(viewDir, sunDir);
                for (int li = 0; li < cloudLayerCount; li++)
                {
                    CloudLayerDTO layer = cloudLayers[li];
                    float layerTrans;
                    float3 layerColor = IntegrateCloudLayer(layer, ro, viewDir, sunDir,
                        cosSunView, skyRadiance, viewJitter, lightJitter, li, out layerTrans);
                    cloudAccum += cloudTransmittance * layerColor;
                    cloudTransmittance *= layerTrans;
                    if (cloudTransmittance < 0.02f) break;
                }
            }

            // Cloud-only temporal accumulation. History stores the cloud in-scatter C (already
            // premultiplied by the layer-stack transmittance) in RGB and the cloud transmittance
            // T in A. The Hillaire sky radiance and the sun disc are never part of history;
            // with clouds off C = 0, T = 1 and the analytic sky is returned untouched.
            float3 accumC = cloudAccum;
            float accumT = cloudTransmittance;
            float newSampleCount = 1f;

            if (cloudTemporalEnabled != 0)
            {
                if (historyValid != 0 && cloudsEnabled != 0 && cloudLayerCount > 0)
                {
                    // Reproject the current ray direction through the previous camera basis.
                    // The sky is treated at infinity; this is exact for rotation, and the CPU
                    // gates history on rotation, translation parallax and camera jumps.
                    float prevDenom = math.dot(rayDir, prevCamForward);
                    if (prevDenom > 1e-3f)
                    {
                        float px = math.dot(rayDir, prevCamRight) / (prevDenom * prevCamScreenDist * prevAspect);
                        float py = math.dot(rayDir, prevCamUp) / (prevDenom * prevCamScreenDist);
                        float2 prevUv = new float2(px * 0.5f + 0.5f, py * 0.5f + 0.5f);
                        // History is the accumulated footprint of a pixel over all TAA jitter
                        // phases, so look it up in unjittered pixel space: cancel THIS frame's
                        // jitter (the same convention TaaResolveShader uses for its history).
                        prevUv -= jitter / new float2(width, height);
                        if (prevUv.x >= 0f && prevUv.x <= 1f && prevUv.y >= 0f && prevUv.y <= 1f)
                        {
                            float4 history = historyRead.SampleLevel(prevUv, 0f);
                            float prevCount = historyMetaRead.SampleLevel(prevUv, 0f).x * 16f;
                            if (prevCount >= 0.5f)
                            {
                                float oldWeight = math.min(prevCount / (prevCount + 1f), 0.90f);
                                float weight = oldWeight * math.saturate(historyWeight);

                                // Cloud-only change gate. A transmittance jump means a newly
                                // opaque cloud; the relative in-scatter change also catches
                                // thin cirrus where T stays near 1.
                                float tDelta = math.abs(history.a - cloudTransmittance);
                                float lumC = math.dot(cloudAccum, new float3(0.2126f, 0.7152f, 0.0722f));
                                float lumH = math.dot(history.rgb, new float3(0.2126f, 0.7152f, 0.0722f));
                                float relC = math.abs(lumH - lumC) / math.max(lumH + lumC, 1e-3f);
                                // Cloud-only change gate: a transmittance jump means a newly opaque
                                // cloud; a relative in-scatter jump catches thin cirrus where T is near 1.
                                // Thresholds sit above the single-sample jitter noise so the gate only
                                // rejects real changes (the design's 0.25/0.5 thresholds fired too often).
                                float relNow = math.abs(lumH - lumC) / math.max(lumC, 1e-4f);
                                if (tDelta > 0.75f || relNow > 4f) weight = 0f;
                                else if (tDelta > 0.5f || relNow > 2f) weight *= 0.25f;

                                accumC = math.lerp(cloudAccum, history.rgb, weight);
                                accumT = math.lerp(cloudTransmittance, history.a, weight);
                                newSampleCount = weight > 0f ? math.min(prevCount + 1f, 16f) : 1f;
                            }
                        }
                    }
                }
                historyWrite[pixel] = new float4(accumC, accumT);
                historyMetaWrite[pixel] = new float4(newSampleCount / 16f, 1f, 0f, 0f);
            }
            else
            {
                // Cloud temporal is off (clouds disabled, no enabled layer, or strength 0).
                // Write an explicit invalid marker so a later re-enable starts from sample 1.
                historyWrite[pixel] = new float4(0f, 0f, 0f, 1f);
                historyMetaWrite[pixel] = new float4(0f, 0f, 0f, 0f);
            }

            float skyScale = world.sunIntensity * world.atmosphereExposure * AtmosphereSkyCalibration;
            float3 finalColor = (accumC + skyRadiance * accumT) * (world.sunColor.rgb * skyScale);
            float disc = AtmosphereLimbDarkenedSun(viewDir, sunDir, world.sunDiscSize, world.sunFalloff);
            if (disc > 0f)
            {
                finalColor += world.sunColor.rgb
                    * (world.sunIntensity * world.atmosphereExposure * 25f * disc * clearSky.a * accumT);
            }
            outputTexture[pixel] = new float4(finalColor, 1f);
        }
    }
}