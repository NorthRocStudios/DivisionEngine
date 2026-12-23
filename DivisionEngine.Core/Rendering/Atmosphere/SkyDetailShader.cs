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
        private const int CLOUD_CURL_SIZE = 128;
        private const int CLOUD_WEATHER_SIZE = 256;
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
        // Debug-only doc 03 old-formula A/B switch (DIVISION_DEBUG_LIGHT_LEGACY=1).
        public int cloudLightLegacy;
        // Debug-only doc 04 ambient-occlusion A/B switch (--cloud-ao 0|1; default on) and
        // its diagnostic f/AO/density map (DIVISION_DEBUG_CLOUD_AO_MAP=1; 0 = normal).
        public int cloudAo;
        public int cloudAoDebug;
        // Doc 05 cloud aerial-perspective A/B switch and diagnostic depth/Tf map
        // (--cloud-aerial 0|1; DIVISION_DEBUG_CLOUD_AERIAL_MAP=1).
        public int cloudAerial;
        public int cloudAerialDebug;
        public int aerialEnabled;
        public float aerialStrength;
        public int cloudShadows;
        public float cloudShadowStrength;
        // Weather coverage field (doc 01), sampled once per layer ray at the layer entry.
        public float cloudWeatherStrength;
        public float cloudWeatherScaleKm;
        public float cloudWeatherWindScale;
        public float cloudWeatherStreetStretch;
        // Weather type species (doc 02): global type-blend strength, sampled with the same lookup.
        public float cloudWeatherTypeStrength;
        // Deck wisp detail (doc 28): altocumulus wisp-detail blend weight; 0 = old path.
        public float cloudDetailWisp;
        // Camera world XZ in km (doc 30): cloud noise + weather are world-anchored, not camera-anchored.
        public float2 cloudWorldOffset;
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
        [ShaderResource] public Texture2D<float4> cloudWeatherMap;
        [ShaderResource] public Texture2D<float4> cloudCurlNoise;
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

        /// <summary>
        /// Doc 05 cloud-only aerial-perspective transmittance factor from the opacity-weighted
        /// mean cloud depth (km). 1 = no haze, 0 = the cloud melts fully into the sky. Uses
        /// the same aerialMaxKm mapping and strength as the geometry path above.
        /// </summary>
        private float CloudAerialTransmittance(float meanDepthKm, SDFWorldDTO world, int2 pixel)
        {
            if (aerialEnabled == 0 || aerialStrength <= 0f) return 1f;
            float nearKm = math.max(world.nearPlane * 0.001f, 0.001f);
            float farKm = math.max(world.farPlane * 0.001f, nearKm + 0.01f);
            float aerialMaxKm = math.clamp(farKm * 1.15f, 8f, 128f);
            float w = math.sqrt(math.saturate(meanDepthKm / aerialMaxKm));
            float2 screenUv = new float2((pixel.x + 0.5f) / width, (pixel.y + 0.5f) / height);
            float4 ap = SampleAerial(new float3(screenUv.x, screenUv.y, w));
            if (!IsFinite(ap.rgb) || !IsFinite(ap.a)) return 1f;
            return 1f - math.saturate(ap.a * math.saturate(aerialStrength));
        }

        private static bool IsFinite(float value)
        {
            return math.abs(value) < 1e30f;
        }

        private static bool IsFinite(float3 value)
        {
            return IsFinite(value.x) && IsFinite(value.y) && IsFinite(value.z);
        }

        /// <summary>Nearest positive ray/sphere intersection, or -1.</summary>
        private static float RaySphereNearest(float3 origin, float3 dir, float radius)
        {
            float b = math.dot(origin, dir);
            float c = math.dot(origin, origin) - radius * radius;
            float h = b * b - c;
            if (h < 0f) return -1f;
            h = math.sqrt(h);
            float t0 = -b - h;
            float t1 = -b + h;
            if (t0 > 0f) return t0;
            if (t1 > 0f) return t1;
            return -1f;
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
        private float2 SampleCloudCurl(float2 uv)
        {
            float2 q = math.frac(uv) * CLOUD_CURL_SIZE;
            float2 fl = math.floor(q);
            int x0 = (int)fl.x;
            int y0 = (int)fl.y;
            int x1 = (x0 + 1) & (CLOUD_CURL_SIZE - 1);
            int y1 = (y0 + 1) & (CLOUD_CURL_SIZE - 1);
            float2 f = q - fl;
            float4 c00 = cloudCurlNoise.Load(new int2(x0, y0));
            float4 c10 = cloudCurlNoise.Load(new int2(x1, y0));
            float4 c01 = cloudCurlNoise.Load(new int2(x0, y1));
            float4 c11 = cloudCurlNoise.Load(new int2(x1, y1));
            float4 c = math.lerp(math.lerp(c00, c10, f.x), math.lerp(c01, c11, f.x), f.y);
            return new float2(c.x, c.y) * 2f - 1f;
        }

        // </cloud-parity:samplers>

        // <cloud-parity:weather>
        /// <summary>
        /// Weather sample at world XZ (km). One wrapped bilinear lookup on the tileable
        /// 256^2 field returns the coverage multiplier (R) and the cloud-type scalar (B:
        /// 0 = streaky, .5 = neutral/round, 1 = round), plus the effective type strength.
        /// World-anchored, wind-drifted exactly once, sampled once per layer ray at its
        /// entry point (never inside the march step loop). Strength 0 (or a layer
        /// influence of 0) returns exactly 1 / type .5 / strength 0, so the round-3
        /// blanket output is unchanged. Coverage and type strengths are independent.
        /// </summary>
        private float CloudWeatherSample(float2 xzKm, float layerInfluence,
            out float weatherType, out float typeStrength)
        {
            float influence = math.saturate(layerInfluence);
            float covStrength = math.saturate(cloudWeatherStrength * influence);
            typeStrength = math.saturate(cloudWeatherTypeStrength * influence);
            weatherType = 0.5f;
            if (covStrength <= 0f && typeStrength <= 0f) return 1f;
            float2 windOffset = cloudWind * (cloudTime * cloudWeatherWindScale);
            float2 uv = CloudGenera.WeatherStreetUV(xzKm, cloudWeatherScaleKm, windOffset,
                cloudWind, cloudWeatherStreetStretch);
            float2 q = math.frac(uv) * CLOUD_WEATHER_SIZE;
            float2 fl = math.floor(q);
            int x0 = (int)fl.x;
            int y0 = (int)fl.y;
            int x1 = (x0 + 1) & (CLOUD_WEATHER_SIZE - 1);
            int y1 = (y0 + 1) & (CLOUD_WEATHER_SIZE - 1);
            float2 f = q - fl;
            float4 c00 = cloudWeatherMap.Load(new int2(x0, y0));
            float4 c10 = cloudWeatherMap.Load(new int2(x1, y0));
            float4 c01 = cloudWeatherMap.Load(new int2(x0, y1));
            float4 c11 = cloudWeatherMap.Load(new int2(x1, y1));
            float w = math.lerp(math.lerp(c00.r, c10.r, f.x), math.lerp(c01.r, c11.r, f.x), f.y);
            float t = math.lerp(math.lerp(c00.b, c10.b, f.x), math.lerp(c01.b, c11.b, f.x), f.y);
            weatherType = t;
            return covStrength > 0f ? CloudGenera.WeatherCoverageMul(w, covStrength) : 1f;
        }
        // </cloud-parity:weather>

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
            // Doc 29: second detail scale, distorted by the 2D curl field on the xz plane.
            float detailTile2 = detailTile * CloudGenera.DETAIL2_TILE_MUL;
            if (CloudGenera.LodVisible(footKm, detailTile2))
            {
                float2 curl = SampleCloudCurl(new float2(qd.x, qd.z) * CloudGenera.CURL_FREQ);
                float3 qd2 = qd * (detailTile / detailTile2);
                qd2.x += curl.x * CloudGenera.DETAIL_CURL_WARP;
                qd2.z += curl.y * CloudGenera.DETAIL_CURL_WARP;
                hi = math.saturate(hi + (CloudGenera.DetailHi(SampleCloudDetail(qd2), footKm, detailTile2) - CloudGenera.WORLEY_MEAN) * CloudGenera.DETAIL2_MIX);
            }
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

            return CloudGenera.ErodeValue(shape, hi, layer.erosion) * layer.density;
        }

        private float DeckDensity(CloudLayerDTO layer, float2 h, float f, float altitude,
            bool useDetail, float footKm, float noiseScale, float coverageMul,
            float weatherType, float typeStrength)
        {
            float S = math.max(layer.scale, 0.1f) * noiseScale;
            float aniso = math.max(layer.anisotropy, 1f);
            float2 p2 = new float2(h.x / (S * aniso), h.y / S) + layer.seed * new float2(5.17f, 9.31f);
            float sy = 0.31f + 0.37f * math.frac(layer.seed * 0.173f);

            // Species weights from the weather type scalar (doc 02): type 0 = streaky, .5..1 = round.
            float wStreak;
            float wRound;
            CloudGenera.SpeciesWeights(weatherType, typeStrength, out wStreak, out wRound);

            // 2D domain warp: one low-frequency slice of the same volume.
            float4 w = SampleCloudBase(new float3(p2 * 0.5f + new float2(0.17f, 0.63f), sy + 0.23f));
            p2 += (new float2(w.b, w.a) - 0.5f) * (2.0f * layer.warp);

            // 2D macro shape (round species: the round-3 deck).
            float4 s = SampleCloudBase(new float3(p2, sy));
            float low = 0.625f * s.g + 0.25f * s.b + 0.125f * s.a;
            float raw = math.saturate((s.r + (1f - low)) / (1f + (1f - low)));
            float sh = CloudGenera.Cdf(raw);

            // Cell field from the same slice: cells are Worley peaks (8 & 16 cells).
            // Type nudges the mix too: streaky regions are less cellular, type 1 reads rounder.
            float cell = math.saturate((0.65f * s.b + 0.35f * s.a - 0.30f) / 0.55f);
            float cellMix = CloudGenera.DeckTypeCellMix(layer.kind, weatherType, typeStrength);
            sh = math.lerp(sh, cell, cellMix);

            // Streaky species (doc 02): the same slice sampled with a 2.5x along-wind stretch
            // and a weakened cell field. One extra base sample, skipped where wStreak is ~0.
            if (wStreak > 0.001f)
            {
                float4 sS = SampleCloudBase(new float3(p2.x / CloudGenera.DECK_STREAK_STRETCH, p2.y, sy));
                float lowS = 0.625f * sS.g + 0.25f * sS.b + 0.125f * sS.a;
                float rawS = math.saturate((sS.r + (1f - lowS)) / (1f + (1f - lowS)));
                float shS = CloudGenera.Cdf(rawS);
                float cellS = math.saturate((0.65f * sS.b + 0.35f * sS.a - 0.30f) / 0.55f);
                shS = math.lerp(shS, cellS, cellMix * CloudGenera.DECK_STREAK_CELL_SCALE);
                sh = CloudGenera.BlendShape(sh, shS, wStreak);
            }

            float c = CloudGenera.Cover(sh, math.saturate(layer.coverage * coverageMul));
            if (c <= 0.001f) return 0f;

            // Top-heightfield slab: flat base, softly bounded, top rises with the column.
            // Type nudges the top edge: streaky = sharper, rounder = softer.
            float top = math.lerp(0.30f, 1.0f, c);
            float baseRamp = math.smoothstep(0f, CloudGenera.DeckBaseSoft(layer.kind), f);
            float topSoft = CloudGenera.DeckTypeTopSoft(layer.kind, weatherType, typeStrength);
            float slab = math.saturate((top - f) / topSoft);
            float shape = c * baseRamp * slab;
            if (!useDetail || layer.erosion <= 0.001f) return shape * layer.density;

            // 2D detail in the same wind-stretched frame, tile = detailScale.
            float detailTile = math.max(layer.detailScale, 0.05f);
            float2 pD = new float2(h.x / (detailTile * aniso), h.y / detailTile)
                + layer.seed * new float2(3.7f, 8.3f);
            float hi = CloudGenera.WORLEY_MEAN;
            if (CloudGenera.LodVisible(footKm, detailTile))
            {
                float4 d = SampleCloudDetail(new float3(pD, 0.43f + 0.21f * math.frac(layer.seed)));
                hi = CloudGenera.DetailHi(d, footKm, detailTile);
            }
            // Doc 29: a second, higher-frequency detail octave (tile x 0.37), curl-warped.
            float detailTile2 = detailTile * CloudGenera.DETAIL2_TILE_MUL;
            if (CloudGenera.LodVisible(footKm, detailTile2))
            {
                float2 curl = SampleCloudCurl(pD * CloudGenera.CURL_FREQ);
                float2 pD2 = pD * (detailTile / detailTile2) + curl * CloudGenera.DETAIL_CURL_WARP;
                float4 d2 = SampleCloudDetail(new float3(pD2, 0.61f + 0.17f * math.frac(layer.seed)));
                hi = math.saturate(hi + (CloudGenera.DetailHi(d2, footKm, detailTile2) - CloudGenera.WORLEY_MEAN) * CloudGenera.DETAIL2_MIX);
            }
            // Doc 28: altocumulus takes the finer wisp volume as an extra detail layer.
            // One wisp read per detail step, footprint-guarded exactly like cumulus; no
            // other deck kind reads it (DeckWispMix is 0 there).
            float wispMix = CloudGenera.DeckWispMix(layer.kind, cloudDetailWisp);
            if (wispMix > 0.001f)
            {
                float ws = detailTile * CloudGenera.WISP_TILE;
                if (CloudGenera.LodVisible(footKm, ws))
                {
                    float2 pW = new float2(h.x / (ws * aniso), h.y / ws)
                        + layer.seed * new float2(1.3f, 2.7f);
                    float wispHi = CloudGenera.WispHi(
                        SampleCloudWisp(new float3(pW, 0.5f)), footKm, ws);
                    hi = math.lerp(hi, wispHi, wispMix);
                }
            }
            return CloudGenera.ErodeValue(shape, hi, layer.erosion) * layer.density;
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
                shape = CloudGenera.ErodeValue(shape, hi, layer.erosion);
            }
            return shape * layer.density;
        }
        // </cloud-parity:families>

        private float CloudDensityAt(CloudLayerDTO layer, float3 pos, bool useDetail,
            float viewDistanceKm, float stepLenKm, float coverageMul,
            float weatherType, float typeStrength)
        {
            float altitude = math.length(pos) - bottomRadius;
            float f = (altitude - layer.baseAltitude) / math.max(layer.thickness, 1e-4f);
            if (f < 0f || f > 1f) return 0f;

            float footKm = CloudGenera.Footprint(viewDistanceKm, stepLenKm, camScreenDist, cloudLodResolution);
            float3 windOffset = new float3(cloudWind.x, 0f, cloudWind.y) * (cloudTime * layer.speed);
            float2 h = CloudGenera.WindFrame(pos.xz + cloudWorldOffset + windOffset.xz, cloudWind);

            float d;
            if (layer.kind == 0)
                d = CumulusDensity(layer, h, f, altitude, useDetail, footKm, 1f, coverageMul);
            else if (layer.kind == 4)
                d = CirrusDensity(layer, h, f, altitude, useDetail, footKm, 1f, coverageMul);
            else
                d = DeckDensity(layer, h, f, altitude, useDetail, footKm, 1f, coverageMul, weatherType, typeStrength);
            // Cheap-light erosion compensation only; the detail-visible view density is unchanged.
            if (!useDetail && cloudLightLegacy == 0 && layer.erosion > 0.001f)
                d = CloudGenera.LightErosionComp(d, layer.density, layer.erosion);
            return d;
        }

        // <cloud-parity:light-tau>
        /// <summary>Optical depth from a cloud sample toward the sun: per-kind cone taps plus one far tap.</summary>
        private float CloudLightTau(CloudLayerDTO layer, float3 pos, float3 sunDir, float lightJitter,
            float coverageMul, float weatherType, float typeStrength, float viewDistanceKm)
        {
            int taps = CloudGenera.LightConeTaps(layer.kind);
            if (taps <= 0) return 0f;
            float stepLen = layer.thickness / 3.5f;
            float coneJitter = cloudLightLegacy != 0 ? math.frac(lightJitter + layer.seed * 0.173f) : 0.5f;
            float farJitter = math.frac(lightJitter * 1.618f + layer.seed * 0.291f + 0.37f);
            float tau = 0f;
            for (int i = 0; i < taps; i++)
            {
                float t = stepLen * (i + 0.08f + 0.84f * coneJitter);
                bool detailLight = cloudLightLegacy == 0 && cloudQuality == 2 && i < CloudGenera.DETAIL_LIGHT_TAPS
                    && viewDistanceKm < CloudGenera.DETAIL_LIGHT_VIEW_KM;
                float d = CloudDensityAt(layer, pos + sunDir * t, detailLight,
                    detailLight ? viewDistanceKm : 0f, stepLen, coverageMul, weatherType, typeStrength);
                tau += d * cloudExtinction * stepLen;
            }
            float dFar = CloudDensityAt(layer, pos + sunDir * (layer.thickness * (1.4f + 0.8f * farJitter)), false, 0f, stepLen, coverageMul, weatherType, typeStrength);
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
            int layerIndex, out float layerTransmittance,
            out float meanF, out float meanAo, out float meanDens, out float meanDepthKm)
        {
            layerTransmittance = 1f;
            meanF = 0f;
            meanAo = 0f;
            meanDens = 0f;
            meanDepthKm = 0f;
            if (layer.enabled == 0 || layer.thickness <= 0f || layer.coverage <= 0f) return new float3(0f);

            // Fade clouds out through the last few degrees above the horizon. Grazing rays
            // cut a huge span of the shell and the coarse march aliases into a blocky band there.
            // Doc 30: the horizon fade exists for a camera BELOW the layer (grazing rays
            // cut a huge span and alias). Once the camera is inside or above the layer, the
            // same fade kills every downward/near-horizontal view (clouds get cut off), so
            // only apply it from below.
            float camAlt = viewHeight - bottomRadius;
            float horizonFade = 1f;
            if (camAlt < layer.baseAltitude && cloudLightLegacy == 0)
                horizonFade = CloudGenera.CloudHorizonFade(layer.kind, rd.y);
            else if (camAlt < layer.baseAltitude)
                horizonFade = math.smoothstep(0.01f, 0.10f, rd.y);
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
            // When the camera is inside a shell, cap grazing chords so the fixed step
            // budget stays local instead of smearing a thin deck across the horizon.
            bool insideLayer = camAlt >= layer.baseAltitude &&
                camAlt <= layer.baseAltitude + layer.thickness;
            bool insideSpanFade = false;
            if (insideLayer)
            {
                float cappedEnd = tStart + CloudGenera.InsideCloudMaxSpan(layer.thickness);
                if (tEnd > cappedEnd)
                {
                    tEnd = cappedEnd;
                    insideSpanFade = true;
                }
            }
            // Downward rays from below a layer first cross the planet before reaching
            // that layer's far-side shell exit. Stop at the surface so the march does not
            // render an inverted antipodal copy of the layer through the Earth.
            float tPlanet = RaySphereNearest(ro, rd, bottomRadius);
            if (tPlanet > 0f) tEnd = math.min(tEnd, tPlanet);
            if (tEnd <= tStart) return new float3(0f);

            // Weather coverage: sample the world-anchored field ONCE per layer ray at the
            // layer's entry point, then reuse the scalar for every density and light tap.
            float3 entryPos = ro + rd * tStart;
            float weatherType;
            float typeStrength;
            float weatherMul = CloudWeatherSample(entryPos.xz + cloudWorldOffset, layer.weatherInfluence,
                out weatherType, out typeStrength);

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
            // Doc 04 diagnostic map accumulators (only used when cloudAoDebug != 0).
            float dbgW = 0f;
            float dbgF = 0f;
            float dbgAo = 0f;
            float dbgD = 0f;
            // Doc 05 mean cloud depth: opacity-weighted mean march distance (km).
            float sumW = 0f;
            float sumWt = 0f;
            float soft = math.saturate(layer.lighting);
            int taps = CloudGenera.LightConeTaps(layer.kind);

            for (int i = 0; i < steps; i++)
            {
                float3 p = ro + rd * t;
                float altitude = math.length(p) - bottomRadius;
                float f = (altitude - layer.baseAltitude) / math.max(layer.thickness, 1e-4f);
                if (f >= 0f && f <= 1f)
                {
                    float dens = CloudDensityAt(layer, p, true, t, stepLen, weatherMul, weatherType, typeStrength);
                    if (insideSpanFade)
                    {
                        float range01 = (t - tStart) / span;
                        dens *= 1f - math.smoothstep(CloudGenera.INSIDE_CLOUD_SPAN_FADE_START, 1f, range01);
                    }
                    if (dens > 0.004f)
                    {
                        float sigma = dens * cloudExtinction;
                        float lightTau = taps > 0 ? CloudLightTau(layer, p, sunDir, lightJitter, weatherMul, weatherType, typeStrength, t) : 0f;
                        float3 sunTrans = SampleTransmittanceToSun(p, sunDir);
                        // <cloud-parity:light>
                        float tau = lightTau * math.lerp(1.0f, 0.15f, soft);
                        float ao = cloudAo != 0
                            ? CloudGenera.AmbientOcclusion(f, dens, layer.density, layer.coverage, soft)
                            : 1f;
                        float3 source = cloudLightLegacy != 0
                            ? CloudGenera.CloudLightSourceLegacy(cosSunView, tau, soft, sunTrans, skyRadiance, f)
                            : CloudGenera.CloudLightSource(cosSunView, tau, soft, sunTrans, skyRadiance, f, ao);
                        // </cloud-parity:light>

                        float segTrans = math.exp(-sigma * stepLen);
                        float sampleW = trans * (1f - segTrans);
                        accum += sampleW * source;
                        trans *= segTrans;
                        sumW += sampleW;
                        sumWt += sampleW * t;
                        if (cloudAoDebug != 0)
                        {
                            dbgW += sampleW;
                            dbgF += sampleW * f;
                            dbgAo += sampleW * ao;
                            dbgD += sampleW * math.saturate(dens / math.max(layer.density, 1e-3f));
                        }
                        if (trans < 0.02f) break;
                    }
                }
                t += stepLen;
            }

            if (sumW > 1e-5f) meanDepthKm = sumWt / sumW;
            if (dbgW > 1e-6f)
            {
                float invDbg = 1f / dbgW;
                meanF = dbgF * invDbg;
                meanAo = dbgAo * invDbg;
                meanDens = dbgD * invDbg;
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

            // The clear-sky LUT has no usable rows below the horizon, so fold only its
            // lookup direction to the readable horizon band. Clouds keep the true ray:
            // folding them made every below-horizon column repeat one grazing cloud sample,
            // which became a vertical-streaked wall when flying inside a layer.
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
            float dbgW = 0f;
            float dbgF = 0f;
            float dbgAo = 0f;
            float dbgDens = 0f;
            float depthWeightSum = 0f;
            float depthMoment = 0f;

            if (cloudsEnabled != 0 && cloudLayerCount > 0)
            {
                float2 pc = new float2(pixel.x + 0.5f, pixel.y + 0.5f);
                float ign = math.frac(52.9829189f * math.frac(math.dot(pc, new float2(0.06711056f, 0.00583715f))));
                int jf = frameIndex & 255;
                float viewJitter = math.frac(ign + jf * 0.61803398875f);
                float lightJitter = math.frac(ign + jf * 0.7548776662f + 0.5f);
                float3 ro = new float3(0f, viewHeight, 0f);
                float cosSunView = math.dot(rayDir, sunDir);
                for (int li = 0; li < cloudLayerCount; li++)
                {
                    CloudLayerDTO layer = cloudLayers[li];
                    float layerTrans;
                    float layerF;
                    float layerAo;
                    float layerDens;
                    float layerDepth;
                    float3 layerColor = IntegrateCloudLayer(layer, ro, rayDir, sunDir,
                        cosSunView, skyRadiance, viewJitter, lightJitter, li, out layerTrans,
                        out layerF, out layerAo, out layerDens, out layerDepth);
                    float layerW = cloudTransmittance * (1f - layerTrans);
                    dbgW += layerW;
                    dbgF += layerW * layerF;
                    dbgAo += layerW * layerAo;
                    dbgDens += layerW * layerDens;
                    float layerLum = math.dot(layerColor, new float3(0.2126f, 0.7152f, 0.0722f));
                    float layerDepthW = cloudTransmittance * math.max(layerLum, 0f);
                    depthWeightSum += layerDepthW;
                    depthMoment += layerDepthW * layerDepth;
                    cloudAccum += cloudTransmittance * layerColor;
                    cloudTransmittance *= layerTrans;
                    if (cloudTransmittance < 0.02f) break;
                }
            }

            // Doc 04 diagnostic map (DIVISION_DEBUG_CLOUD_AO_MAP=1): R = opacity-weighted
            // mean f, G = opacity-weighted mean AO multiplier, B = weighted normalized
            // density. Debug only (cloudAoDebug = 0 in normal renders); writes no history.
            if (cloudAoDebug != 0)
            {
                float invDbg = dbgW > 1e-6f ? 1f / dbgW : 0f;
                outputTexture[pixel] = new float4(dbgF * invDbg, dbgAo * invDbg, dbgDens * invDbg, 1f);
                historyWrite[pixel] = new float4(0f, 0f, 0f, 0f);
                historyMetaWrite[pixel] = new float4(0f, 0f, 0f, 0f);
                return;
            }

            // Doc 05 diagnostic map (DIVISION_DEBUG_CLOUD_AERIAL_MAP=1): R = mean cloud depth
            // / 32 km, G = aerial transmittance Tf (1 = no haze), B = cloud opacity 1 - T.
            // Debug only (cloudAerialDebug = 0 in normal renders); writes no history.
            if (cloudAerialDebug != 0)
            {
                float meanDepthKm = depthWeightSum > 1e-8f ? depthMoment / depthWeightSum : 0f;
                float tf = cloudAerial != 0 ? CloudAerialTransmittance(meanDepthKm, world, pixel) : 1f;
                outputTexture[pixel] = new float4(math.saturate(meanDepthKm / 32f), tf,
                    math.saturate(1f - cloudTransmittance), 1f);
                historyWrite[pixel] = new float4(0f, 0f, 0f, 0f);
                historyMetaWrite[pixel] = new float4(0f, 0f, 0f, 0f);
                return;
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

            // Doc 05 cloud-only aerial perspective: after the temporal resolve (history keeps
            // the un-AP'd C/T) and before the final composite. AP is deterministic per frame.
            // Blend only the cloud delta: C' = Tf*C, T' = 1 - Tf*(1-T) => out = S + Tf*(C-(1-T)S).
            // Tf == 1 (near cloud / aerial off) skips the arithmetic so the old output is exact.
            // The sun-disc term keeps the pre-AP resolved T: haze must not un-block the sun.
            float discT = accumT;
            if (cloudAerial != 0 && cloudsEnabled != 0 && depthWeightSum > 1e-8f &&
                aerialEnabled != 0 && aerialStrength > 0f)
            {
                float meanDepthKm = depthMoment / depthWeightSum;
                float tf = CloudAerialTransmittance(meanDepthKm, world, pixel);
                if (tf < 1f)
                {
                    accumC *= tf;
                    accumT = 1f - tf * (1f - accumT);
                }
            }

            float skyScale = world.sunIntensity * world.atmosphereExposure * AtmosphereSkyCalibration;
            float3 finalColor = (accumC + skyRadiance * accumT) * (world.sunColor.rgb * skyScale);
            float3 discDir = cloudLightLegacy != 0 ? viewDir : rayDir;
            float disc = AtmosphereLimbDarkenedSun(discDir, sunDir, world.sunDiscSize, world.sunFalloff);
            if (disc > 0f)
            {
                finalColor += world.sunColor.rgb
                    * (world.sunIntensity * world.atmosphereExposure * 25f * disc * clearSky.a * discT);
            }
            outputTexture[pixel] = new float4(finalColor, 1f);
        }
    }
}
