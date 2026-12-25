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
        // Doc 07 static hardware-sampling A/B switch (both cloud shaders must match):
        // 1 = hardware SampleLevel at LOD0, 0 = legacy manual 8-load trilinear.
        // Change both constants and rebuild for the old-path comparison capture.
        private const int CLOUD_MIPS_STATIC = 1;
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
        // Debug-only doc 31 cloud-shape-v2 A/B switch (--cloud-shape-v2 on|off; default on).
        public int cloudShapeV2;
        // Debug-only doc 32B shared-layer union A/B switch (--cloud-layer-union on|off;
        // default on; only active for cloudShapeV2 != 0 with >= 2 active layers).
        public int cloudLayerUnion;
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
        // Doc 12 tier budget: footprint LOD bias multiplier (1 = Medium; >1 coarser detail) and
        // a cap on self-shadow cone taps per sample (0 = per-kind uncapped).
        public float cloudLodBias;
        public int cloudLightTapCap;

        // Cloud-only temporal accumulation (previous-frame reprojection). History stores only
        // the cloud contribution, never the Hillaire sky radiance or the sun disc.
        public int frameIndex;
        public int cloudTemporalEnabled;
        public int historyValid;
        public float historyWeight;
        public int cloudReprojV2;
        public float3 prevCamForward;
        public float3 prevCamRight;
        public float3 prevCamUp;
        public float prevCamScreenDist;
        public float prevAspect;
        // Doc 31 follow-up: world-space camera positions (km) for depth-aware history
        // reprojection under lateral translation (see the temporal block in Execute).
        public float3 camOriginKm;
        public float3 prevCamOriginKm;
        // Doc 08: 3x3 variance clip, depth-consistency gate and weight-cap uniforms
        // (host-set every frame; clip/depth default 1; weight cap .90 unless overridden).
        public int cloudTemporalClip;
        public float cloudTemporalClipK;
        public int cloudTemporalDepth;
        public float cloudHistoryWeightCap;
        // Doc 08 depth-gate fallback knobs: tolerance multiplier (default 1.0) and weight
        // scale (>0 scales the weight instead of rejecting; 0 = reject; default 0).
        public float cloudTemporalDepthTolerance;
        public float cloudTemporalDepthWeightScale;

        // Doc 09: half-resolution cloud trace. cloudResScale < 1 means the TraceClouds
        // dispatch runs at cloudTraceWidth x cloudTraceHeight (the raw targets); the
        // ResolveClouds upsample still runs full res and derives its 3x3 clip from the half
        // raw. The host forces cloudResScale == 1 for clear-sky/no-layer paths so the
        // clear-sky output stays byte-identical to the full-res path.
        public float cloudResScale;
        public float cloudTraceWidth;
        public float cloudTraceHeight;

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
        // Doc 08 Trace->Resolve split: TraceClouds writes raw cloud C/T (rgb = C, a = T) and
        // the packed mean depths; ResolveClouds reads them and never re-marches. The host
        // parks the unused SRV/UAV field of each pair on a 1x1 dummy target because
        // DivisionShader rejects the same resource bound as both SRV and UAV in one dispatch.
        [ShaderResource] public Texture2D<float4> cloudRawRead;
        [ShaderResource] public Texture2D<float4> cloudRawDepthRead;
        [ShaderResource] public RWTexture2D<float4> cloudRawWrite;
        [ShaderResource] public RWTexture2D<float4> cloudRawDepthWrite;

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
#if !DIVISIONCOMPUTE_PACKAGED
            if (CLOUD_MIPS_STATIC != 0)
                return cloudBaseNoise.SampleLevel(math.frac(uvw) + new float3(0.5f / CLOUD_BASE_SIZE, 0.5f / CLOUD_BASE_SIZE, 0.5f / CLOUD_BASE_SIZE), 0f);
#endif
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
#if !DIVISIONCOMPUTE_PACKAGED
            if (CLOUD_MIPS_STATIC != 0)
                return cloudDetailNoise.SampleLevel(math.frac(uvw) + new float3(0.5f / CLOUD_DETAIL_SIZE, 0.5f / CLOUD_DETAIL_SIZE, 0.5f / CLOUD_DETAIL_SIZE), 0f);
#endif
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
#if !DIVISIONCOMPUTE_PACKAGED
            if (CLOUD_MIPS_STATIC != 0)
                return cloudWispNoise.SampleLevel(math.frac(uvw) + new float3(0.5f / CLOUD_WISP_SIZE, 0.5f / CLOUD_WISP_SIZE, 0.5f / CLOUD_WISP_SIZE), 0f);
#endif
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
            float cov = math.saturate(layer.coverage * coverageMul);
            float c = CloudGenera.Cover(CloudGenera.Cdf(raw), cov);
            if (c <= 0.001f) return 0f;

            // Flat base (3 % of thickness) and a broad dome; the 3D shape supplies the billows.
            float baseRamp = math.smoothstep(0f, 0.03f, f);
            float dome = 1f - math.smoothstep(0.62f, 1f, f);
            float shape = CloudGenera.ShapeAmplitude(c, cov, cloudShapeV2) * baseRamp * dome;

            // Doc 31: under v2 the top follows the column coverage field (CumulusTopSlab)
            // instead of the single fixed dome (the 0.45..1.0 top heightfield).
            if (cloudShapeV2 != 0)
                shape = CloudGenera.ShapeAmplitude(c, cov, cloudShapeV2) * baseRamp
                    * CloudGenera.CumulusTopSlab(c, f, cloudShapeV2);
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
                // Doc 31: HZD fades the curl displacement out toward the layer top, *(1-f).
                float curlFade = cloudShapeV2 != 0 ? CloudGenera.DetailCurlFade(f) : 1f;
                qd2.x += curl.x * CloudGenera.DETAIL_CURL_WARP * curlFade;
                qd2.z += curl.y * CloudGenera.DETAIL_CURL_WARP * curlFade;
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

            // Doc 31 v2: coverage-weighted value erosion with the source-faithful
            // gamma/gain (ErodeValueV2); the old constants stay on the OF/OFF path.
            if (cloudShapeV2 != 0)
                return CloudGenera.ErodeValueV2(shape, hi, layer.erosion, cov) * layer.density;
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

        // Doc 31 Stage B: altocumulus is a real 3-D deck - base volume, detail and wisp
        // all use the altitude axis (plus the 3x vertical stretch) instead of DeckDensity's
        // fixed-y 2-D slice. Same lookup count as the old deck path; kind 3 only (v2 on).
        private float AltocumulusDensity(CloudLayerDTO layer, float2 h, float f, float altitude,
            bool useDetail, float footKm, float noiseScale, float coverageMul,
            float weatherType, float typeStrength)
        {
            float S = math.max(layer.scale, 0.1f) * noiseScale;
            float aniso = math.max(layer.anisotropy, 1f);

            // 3-D volume: the 0.55 km layer spans only ~0.09 of the 6 km base tile, so f
            // is stretched ALTOCUMULUS_VERT_STRETCH through the volume; the seed slice
            // keeps the layer off a fixed noise plane.
            float slice = 0.31f + 0.37f * math.frac(layer.seed * 0.173f);
            float3 q = new float3(h.x / (S * aniso),
                f * (layer.thickness / S) * CloudGenera.ALTOCUMULUS_VERT_STRETCH + slice,
                h.y / S) + layer.seed * new float3(13.17f, 5.21f, 7.63f);

            // One 3-D domain warp sample, same pattern as cumulus.
            float4 wn = SampleCloudBase(q * 0.45f + new float3(0.31f, 0.77f, 0.53f));
            q += (new float3(wn.a, wn.g, wn.b) - 0.5f) * (2.0f * layer.warp);

            float4 n = SampleCloudBase(q);
            float low = 0.625f * n.g + 0.25f * n.b + 0.125f * n.a;
            float raw = math.saturate((n.r + (1f - low)) / (1f + (1f - low)));
            float sh = CloudGenera.Cdf(raw);

            // Cell field from the same 3-D sample (altocumulus keeps its cellular mix).
            float cell = math.saturate((0.65f * n.b + 0.35f * n.a - 0.30f) / 0.55f);
            float cellMix = CloudGenera.DeckTypeCellMix(layer.kind, weatherType, typeStrength);
            sh = math.lerp(sh, cell, cellMix);

            // Streaky species: the same 3-D volume stretched 2.5x along the wind.
            float wStreak;
            float wRound;
            CloudGenera.SpeciesWeights(weatherType, typeStrength, out wStreak, out wRound);
            if (wStreak > 0.001f)
            {
                float4 sS = SampleCloudBase(new float3(q.x / CloudGenera.DECK_STREAK_STRETCH, q.y, q.z));
                float lowS = 0.625f * sS.g + 0.25f * sS.b + 0.125f * sS.a;
                float rawS = math.saturate((sS.r + (1f - lowS)) / (1f + (1f - lowS)));
                float shS = CloudGenera.Cdf(rawS);
                float cellS = math.saturate((0.65f * sS.b + 0.35f * sS.a - 0.30f) / 0.55f);
                shS = math.lerp(shS, cellS, cellMix * CloudGenera.DECK_STREAK_CELL_SCALE);
                sh = CloudGenera.BlendShape(sh, shS, wStreak);
            }

            float cov = math.saturate(layer.coverage * coverageMul);
            float c = CloudGenera.Cover(sh, cov);
            if (c <= 0.001f) return 0f;

            // Flat base + noise-driven per-column top (Stage A slab); the 3-D base
            // volume supplies the billows and overhangs inside the envelope.
            float baseRamp = math.smoothstep(0f, CloudGenera.DeckBaseSoft(layer.kind), f);
            float shape = CloudGenera.ShapeAmplitude(c, cov, cloudShapeV2) * baseRamp
                * CloudGenera.AltocumulusTopSlab(c, f);
            if (!useDetail || layer.erosion <= 0.001f) return shape * layer.density;

            // 3-D detail in the same wind-stretched frame; altitude enters the lookup.
            float detailTile = math.max(layer.detailScale, 0.05f);
            float3 qd = new float3(h.x / (detailTile * aniso), altitude / detailTile, h.y / detailTile)
                + layer.seed * new float3(7.1f, 11.3f, 17.9f);
            float hi = CloudGenera.WORLEY_MEAN;
            if (CloudGenera.LodVisible(footKm, detailTile))
                hi = CloudGenera.DetailHi(SampleCloudDetail(qd), footKm, detailTile);
            // Second detail octave (tile x .37), 2-D curl-warped and height-faded.
            float detailTile2 = detailTile * CloudGenera.DETAIL2_TILE_MUL;
            if (CloudGenera.LodVisible(footKm, detailTile2))
            {
                float2 curl = SampleCloudCurl(new float2(qd.x, qd.z) * CloudGenera.CURL_FREQ);
                float3 qd2 = qd * (detailTile / detailTile2);
                float curlFade = CloudGenera.DetailCurlFade(f);
                qd2.x += curl.x * CloudGenera.DETAIL_CURL_WARP * curlFade;
                qd2.z += curl.y * CloudGenera.DETAIL_CURL_WARP * curlFade;
                hi = math.saturate(hi + (CloudGenera.DetailHi(SampleCloudDetail(qd2), footKm, detailTile2) - CloudGenera.WORLEY_MEAN) * CloudGenera.DETAIL2_MIX);
            }
            hi = math.lerp(hi, 1f - hi, math.saturate(f * 10f));

            // Altocumulus wisp detail (doc 28), now a 3-D lookup as well.
            float wispMix = CloudGenera.DeckWispMix(layer.kind, cloudDetailWisp);
            if (wispMix > 0.001f)
            {
                float ws = detailTile * CloudGenera.WISP_TILE;
                if (CloudGenera.LodVisible(footKm, ws))
                {
                    float3 qw = new float3(h.x / (ws * aniso), altitude / ws, h.y / ws)
                        + layer.seed * new float3(3.3f, 7.7f, 2.9f);
                    float wi = CloudGenera.WispHi(SampleCloudWisp(qw), footKm, ws);
                    wi = math.lerp(wi, 1f - wi, math.saturate(f * 10f));
                    hi = math.lerp(hi, wi, wispMix);
                }
            }
            return CloudGenera.ErodeValueV2(shape, hi, layer.erosion, cov) * layer.density;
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
        // Doc 32A: stratocumulus is its own 3-D cell/roll deck - the 3-D base, warp,
        // detail, detail2 and wisp all sample the altitude axis. Kind 1 only (v2 on).
        private float StratocumulusDensity(CloudLayerDTO layer, float2 h, float f, float altitude,
            bool useDetail, float footKm, float noiseScale, float coverageMul,
            float weatherType, float typeStrength)
        {
            float S = math.max(layer.scale, 0.1f) * noiseScale;
            float aniso = math.max(layer.anisotropy, 1f);

            // 3-D volume: the 1.38 km layer spans ~0.14 of the 10 km base tile, so f is
            // stretched 2.8x through the volume; the seed slice keeps it off a fixed plane.
            float slice = 0.31f + 0.37f * math.frac(layer.seed * 0.173f);
            float3 q = new float3(h.x / (S * aniso),
                f * (layer.thickness / S) * CloudGenera.STRATOCUMULUS_VERT_STRETCH + slice,
                h.y / S) + layer.seed * new float3(13.17f, 5.21f, 7.63f);

            // One 3-D domain warp sample, same pattern as cumulus/altocumulus.
            float4 wn = SampleCloudBase(q * 0.45f + new float3(0.31f, 0.77f, 0.53f));
            q += (new float3(wn.a, wn.g, wn.b) - 0.5f) * (2.0f * layer.warp);

            float4 n = SampleCloudBase(q);
            float low = 0.625f * n.g + 0.25f * n.b + 0.125f * n.a;
            float raw = math.saturate((n.r + (1f - low)) / (1f + (1f - low)));
            float sh = CloudGenera.Cdf(raw);

            // Cell/roll field from the same 3-D sample; kind-1 cell mix (.55) with the
            // same weather-type nudges as the shared deck (streaky lowers, round raises).
            float cell = math.saturate((0.65f * n.b + 0.35f * n.a - 0.30f) / 0.55f);
            float cellMix = CloudGenera.StratocumulusCellMix(weatherType, typeStrength);
            sh = math.lerp(sh, cell, cellMix);

            // Streaky species: the same 3-D volume stretched 2.5x along the wind.
            float wStreak;
            float wRound;
            CloudGenera.SpeciesWeights(weatherType, typeStrength, out wStreak, out wRound);
            if (wStreak > 0.001f)
            {
                float4 sS = SampleCloudBase(new float3(q.x / CloudGenera.DECK_STREAK_STRETCH, q.y, q.z));
                float lowS = 0.625f * sS.g + 0.25f * sS.b + 0.125f * sS.a;
                float rawS = math.saturate((sS.r + (1f - lowS)) / (1f + (1f - lowS)));
                float shS = CloudGenera.Cdf(rawS);
                float cellS = math.saturate((0.65f * sS.b + 0.35f * sS.a - 0.30f) / 0.55f);
                shS = math.lerp(shS, cellS, cellMix * CloudGenera.DECK_STREAK_CELL_SCALE);
                sh = CloudGenera.BlendShape(sh, shS, wStreak);
            }

            float cov = math.saturate(layer.coverage * coverageMul);
            float c = CloudGenera.Cover(sh, cov);
            if (c <= 0.001f) return 0f;

            // Kind-1 top heightfield (0.30 -> 1, soft 0.35) over a soft 6 % base ramp;
            // the 3-D base volume supplies the rolls / overhangs inside the envelope.
            float baseRamp = math.smoothstep(0f, CloudGenera.STRATOCUMULUS_BASE_SOFT, f);
            float shape = CloudGenera.ShapeAmplitude(c, cov, cloudShapeV2) * baseRamp
                * CloudGenera.StratocumulusTopSlab(c, f);
            if (!useDetail || layer.erosion <= 0.001f) return shape * layer.density;

            // 3-D detail in the same wind-stretched frame; altitude enters the lookup.
            float detailTile = math.max(layer.detailScale, 0.05f);
            float3 qd = new float3(h.x / (detailTile * aniso), altitude / detailTile, h.y / detailTile)
                + layer.seed * new float3(7.1f, 11.3f, 17.9f);
            float hi = CloudGenera.WORLEY_MEAN;
            if (CloudGenera.LodVisible(footKm, detailTile))
                hi = CloudGenera.DetailHi(SampleCloudDetail(qd), footKm, detailTile);
            // Second detail octave (tile x .37), 2-D curl-warped and height-faded.
            float detailTile2 = detailTile * CloudGenera.DETAIL2_TILE_MUL;
            if (CloudGenera.LodVisible(footKm, detailTile2))
            {
                float2 curl = SampleCloudCurl(new float2(qd.x, qd.z) * CloudGenera.CURL_FREQ);
                float3 qd2 = qd * (detailTile / detailTile2);
                float curlFade = CloudGenera.DetailCurlFade(f);
                qd2.x += curl.x * CloudGenera.DETAIL_CURL_WARP * curlFade;
                qd2.z += curl.y * CloudGenera.DETAIL_CURL_WARP * curlFade;
                hi = math.saturate(hi + (CloudGenera.DetailHi(SampleCloudDetail(qd2), footKm, detailTile2) - CloudGenera.WORLEY_MEAN) * CloudGenera.DETAIL2_MIX);
            }
            hi = math.lerp(hi, 1f - hi, math.saturate(f * 10f));

            // Stratocumulus wisp detail, a 3-D lookup as well.
            float wispMix = CloudGenera.StratocumulusWispMix(cloudDetailWisp);
            if (wispMix > 0.001f)
            {
                float ws = detailTile * CloudGenera.WISP_TILE;
                if (CloudGenera.LodVisible(footKm, ws))
                {
                    float3 qw = new float3(h.x / (ws * aniso), altitude / ws, h.y / ws)
                        + layer.seed * new float3(3.3f, 7.7f, 2.9f);
                    float wi = CloudGenera.WispHi(SampleCloudWisp(qw), footKm, ws);
                    wi = math.lerp(wi, 1f - wi, math.saturate(f * 10f));
                    hi = math.lerp(hi, wi, wispMix);
                }
            }
            return CloudGenera.ErodeValueV2(shape, hi, layer.erosion, cov) * layer.density;
        }

        // Doc 32A: stratus is a soft, wide 3-D layer: same 3-D coordinate recipe as
        // altocumulus but a low cell mix (.30), wide base ramp, soft top, halved wisp.
        // Kind 2 only (v2 on).
        private float StratusDensity(CloudLayerDTO layer, float2 h, float f, float altitude,
            bool useDetail, float footKm, float noiseScale, float coverageMul,
            float weatherType, float typeStrength)
        {
            float S = math.max(layer.scale, 0.1f) * noiseScale;
            float aniso = math.max(layer.anisotropy, 1f);

            // 3-D volume: the 0.45 km layer is 0.011 of the 40 km base tile; the 1.8x
            // stretch plus the altitude detail/wisp lookups give it real vertical body.
            float slice = 0.31f + 0.37f * math.frac(layer.seed * 0.173f);
            float3 q = new float3(h.x / (S * aniso),
                f * (layer.thickness / S) * CloudGenera.STRATUS_VERT_STRETCH + slice,
                h.y / S) + layer.seed * new float3(13.17f, 5.21f, 7.63f);

            // One 3-D domain warp sample, same pattern as cumulus/altocumulus.
            float4 wn = SampleCloudBase(q * 0.45f + new float3(0.31f, 0.77f, 0.53f));
            q += (new float3(wn.a, wn.g, wn.b) - 0.5f) * (2.0f * layer.warp);

            float4 n = SampleCloudBase(q);
            float low = 0.625f * n.g + 0.25f * n.b + 0.125f * n.a;
            float raw = math.saturate((n.r + (1f - low)) / (1f + (1f - low)));
            float sh = CloudGenera.Cdf(raw);

            // Low cell mix (.30) keeps the stratus base smooth and low contrast.
            float cell = math.saturate((0.65f * n.b + 0.35f * n.a - 0.30f) / 0.55f);
            float cellMix = CloudGenera.StratusCellMix(weatherType, typeStrength);
            sh = math.lerp(sh, cell, cellMix);

            // Streaky species: the same 3-D volume stretched 2.5x along the wind.
            float wStreak;
            float wRound;
            CloudGenera.SpeciesWeights(weatherType, typeStrength, out wStreak, out wRound);
            if (wStreak > 0.001f)
            {
                float4 sS = SampleCloudBase(new float3(q.x / CloudGenera.DECK_STREAK_STRETCH, q.y, q.z));
                float lowS = 0.625f * sS.g + 0.25f * sS.b + 0.125f * sS.a;
                float rawS = math.saturate((sS.r + (1f - lowS)) / (1f + (1f - lowS)));
                float shS = CloudGenera.Cdf(rawS);
                float cellS = math.saturate((0.65f * sS.b + 0.35f * sS.a - 0.30f) / 0.55f);
                shS = math.lerp(shS, cellS, cellMix * CloudGenera.DECK_STREAK_CELL_SCALE);
                sh = CloudGenera.BlendShape(sh, shS, wStreak);
            }

            float cov = math.saturate(layer.coverage * coverageMul);
            float c = CloudGenera.Cover(sh, cov);
            if (c <= 0.001f) return 0f;

            // Soft top envelope (0.40 -> 1 over 0.55) over a 12 % base ramp; the 3-D
            // base volume supplies altitude-varying ragged interior.
            float baseRamp = math.smoothstep(0f, CloudGenera.STRATUS_BASE_SOFT, f);
            float shape = CloudGenera.ShapeAmplitude(c, cov, cloudShapeV2) * baseRamp
                * CloudGenera.StratusTopSlab(c, f);
            if (!useDetail || layer.erosion <= 0.001f) return shape * layer.density;

            // 3-D detail in the same wind-stretched frame; altitude enters the lookup.
            float detailTile = math.max(layer.detailScale, 0.05f);
            float3 qd = new float3(h.x / (detailTile * aniso), altitude / detailTile, h.y / detailTile)
                + layer.seed * new float3(7.1f, 11.3f, 17.9f);
            float hi = CloudGenera.WORLEY_MEAN;
            if (CloudGenera.LodVisible(footKm, detailTile))
                hi = CloudGenera.DetailHi(SampleCloudDetail(qd), footKm, detailTile);
            // Second detail octave (tile x .37), 2-D curl-warped and height-faded.
            float detailTile2 = detailTile * CloudGenera.DETAIL2_TILE_MUL;
            if (CloudGenera.LodVisible(footKm, detailTile2))
            {
                float2 curl = SampleCloudCurl(new float2(qd.x, qd.z) * CloudGenera.CURL_FREQ);
                float3 qd2 = qd * (detailTile / detailTile2);
                float curlFade = CloudGenera.DetailCurlFade(f);
                qd2.x += curl.x * CloudGenera.DETAIL_CURL_WARP * curlFade;
                qd2.z += curl.y * CloudGenera.DETAIL_CURL_WARP * curlFade;
                hi = math.saturate(hi + (CloudGenera.DetailHi(SampleCloudDetail(qd2), footKm, detailTile2) - CloudGenera.WORLEY_MEAN) * CloudGenera.DETAIL2_MIX);
            }
            hi = math.lerp(hi, 1f - hi, math.saturate(f * 10f));

            // Stratus wisp detail, a 3-D lookup with a halved blend weight.
            float wispMix = CloudGenera.StratusWispMix(cloudDetailWisp);
            if (wispMix > 0.001f)
            {
                float ws = detailTile * CloudGenera.WISP_TILE;
                if (CloudGenera.LodVisible(footKm, ws))
                {
                    float3 qw = new float3(h.x / (ws * aniso), altitude / ws, h.y / ws)
                        + layer.seed * new float3(3.3f, 7.7f, 2.9f);
                    float wi = CloudGenera.WispHi(SampleCloudWisp(qw), footKm, ws);
                    wi = math.lerp(wi, 1f - wi, math.saturate(f * 10f));
                    hi = math.lerp(hi, wi, wispMix);
                }
            }
            return CloudGenera.ErodeValueV2(shape, hi, layer.erosion, cov) * layer.density;
        }

        // Doc 32A: cirrus is a true 3-D two-sheet volume - a wind-stretched veil sheet
        // (A) and the 0.42x strand sheet (B), both sampled on the altitude axis, plus a
        // 3-D wisp fibre field and 3-D detail/detail2. Kind 4 only (v2 on); no light cone.
        private float CirrusVolumeDensity(CloudLayerDTO layer, float2 h, float f, float altitude,
            bool useDetail, float footKm, float noiseScale, float coverageMul,
            float weatherType, float typeStrength)
        {
            float S = math.max(layer.scale, 0.1f) * noiseScale;
            float aniso = math.max(layer.anisotropy, 1f);
            float windSpeed = math.length(cloudWind);

            // 3-D coordinates: the altitude axis is stretched 24x (the .45 km layer is
            // .005 of the 90 km tile); the strand sheet keeps the old .42x scale, the
            // +.17 slice offset and the 35 % faster drift.
            float slice = 0.37f + 0.23f * math.frac(layer.seed * 0.137f);
            float vert = f * (layer.thickness / S) * CloudGenera.CIRRUS_VOLUME_VERT_STRETCH;
            float3 qA = new float3(h.x / (S * aniso), vert + slice, h.y / S)
                + layer.seed * new float3(4.37f, 7.91f, 6.29f);
            float3 qB = new float3(h.x / (S * aniso * CloudGenera.CIRRUS_VOLUME_SHEET_SCALE),
                vert + slice + 0.17f, h.y / (S * CloudGenera.CIRRUS_VOLUME_SHEET_SCALE))
                + layer.seed * new float3(7.47f, 13.51f, 9.17f);
            qB.x += cloudTime * layer.speed * windSpeed * CloudGenera.CIRRUS_VOLUME_STRAND_DRIFT
                / (S * aniso * CloudGenera.CIRRUS_VOLUME_SHEET_SCALE);

            // One shared 3-D warp: the whole volume bends together (torn, feathered edges).
            float4 w = SampleCloudBase(qA * 0.45f + new float3(0.31f, 0.77f, 0.53f));
            float3 wv = (new float3(w.b, w.a, w.g) - 0.5f) * (2.0f * layer.warp);
            qA += wv;
            qB += wv * 0.8f;

            float4 A = SampleCloudBase(qA);
            float lowA = 0.625f * A.g + 0.25f * A.b + 0.125f * A.a;
            float veil = CloudGenera.Cdf(math.saturate((A.r + (1f - lowA)) / (1f + (1f - lowA))));

            float4 B = SampleCloudBase(qB);
            float lowB = 0.625f * B.g + 0.25f * B.b + 0.125f * B.a;
            float strand = CloudGenera.Cdf(math.saturate((B.r + (1f - lowB)) / (1f + (1f - lowB))));

            // 3-D wisp fibre field: the altitude axis replaces the old fixed .5 slice.
            float detailTile = math.max(layer.detailScale, 0.05f);
            float ws = detailTile * CloudGenera.WISP_TILE;
            float wispHi = CloudGenera.WISP_MEAN;
            if (CloudGenera.LodVisible(footKm, ws))
            {
                float3 qw = new float3(h.x / (ws * aniso), altitude / ws, h.y / ws)
                    + layer.seed * new float3(1.3f, 2.7f, 3.9f);
                wispHi = CloudGenera.WispHi(SampleCloudWisp(qw), footKm, ws);
            }
            float fibre = CloudGenera.CIRRUS_VOLUME_FIBRE_BASE + CloudGenera.CIRRUS_VOLUME_FIBRE_GAIN * wispHi;
            float field = math.saturate(0.50f * veil + 0.50f * strand * fibre);
            float cov = math.saturate(layer.coverage * coverageMul);
            float c = CloudGenera.Cover(field, cov);
            if (c <= 0.001f) return 0f;

            // Top-heightfield slab (0.40 -> 1, soft 0.60) and .20 base ramp, as before,
            // but now the 3-D veil/strand/fibre volume supplies the body inside it.
            float baseRamp = math.smoothstep(0f, CloudGenera.CIRRUS_VOLUME_BASE_SOFT, f);
            float shape = CloudGenera.ShapeAmplitude(c, cov, cloudShapeV2) * baseRamp
                * CloudGenera.CirrusVolumeTopSlab(c, f);
            if (!useDetail || layer.erosion <= 0.001f) return shape * layer.density;

            // 3-D detail in the wind-stretched frame; altitude enters the lookup.
            float3 qd = new float3(h.x / (detailTile * aniso), altitude / detailTile, h.y / detailTile)
                + layer.seed * new float3(7.1f, 11.3f, 17.9f);
            float hi = CloudGenera.WORLEY_MEAN;
            if (CloudGenera.LodVisible(footKm, detailTile))
                hi = CloudGenera.DetailHi(SampleCloudDetail(qd), footKm, detailTile);
            // Second detail octave (tile x .37), 2-D curl-warped and height-faded.
            float detailTile2 = detailTile * CloudGenera.DETAIL2_TILE_MUL;
            if (CloudGenera.LodVisible(footKm, detailTile2))
            {
                float2 curl = SampleCloudCurl(new float2(qd.x, qd.z) * CloudGenera.CURL_FREQ);
                float3 qd2 = qd * (detailTile / detailTile2);
                float curlFade = CloudGenera.DetailCurlFade(f);
                qd2.x += curl.x * CloudGenera.DETAIL_CURL_WARP * curlFade;
                qd2.z += curl.y * CloudGenera.DETAIL_CURL_WARP * curlFade;
                hi = math.saturate(hi + (CloudGenera.DetailHi(SampleCloudDetail(qd2), footKm, detailTile2) - CloudGenera.WORLEY_MEAN) * CloudGenera.DETAIL2_MIX);
            }
            hi = math.lerp(hi, 1f - hi, math.saturate(f * 10f));

            // Wisp detail: reuse the 3-D wisp sample the fibre field already read.
            float wispMix = CloudGenera.CirrusVolumeWispMix(cloudDetailWisp);
            if (wispMix > 0.001f)
            {
                float wi = math.lerp(wispHi, 1f - wispHi, math.saturate(f * 10f));
                hi = math.lerp(hi, wi, wispMix);
            }
            return CloudGenera.ErodeValueV2(shape, hi, layer.erosion, cov) * layer.density;
        }

        // Doc 13: cumulonimbus = tall 3-D tower + wide anvil cap. Tower reuses the cumulus
        // 3-D base/warp/detail at 8 km; the cap is ONE extra fixed-y base sample at half
        // frequency, top-heightfielded (.70 + .30*cCap), with a 1.8x wider coverage.
        private float CumulonimbusDensity(CloudLayerDTO layer, float2 h, float f, float altitude,
            bool useDetail, float footKm, float noiseScale, float coverageMul,
            float weatherType, float typeStrength)
        {
            float S = math.max(layer.scale, 0.1f) * noiseScale;
            float aniso = math.max(layer.anisotropy, 1f);
            // 3-D tower volume: 6 km layer * CUMULONIMBUS_VERT_STRETCH 3 = .405 noise units of altitude.
            float slice = 0.31f + 0.37f * math.frac(layer.seed * 0.173f);
            float3 q = new float3(h.x / (S * aniso),
                f * (layer.thickness / S) * CloudGenera.CUMULONIMBUS_VERT_STRETCH + slice,
                h.y / S) + layer.seed * new float3(13.17f, 5.21f, 7.63f);
            // One 3-D domain warp sample, same pattern as cumulus.
            float4 wn = SampleCloudBase(q * 0.45f + new float3(0.31f, 0.77f, 0.53f));
            q += (new float3(wn.a, wn.g, wn.b) - 0.5f) * (2.0f * layer.warp);
            float4 n = SampleCloudBase(q);
            float low = 0.625f * n.g + 0.25f * n.b + 0.125f * n.a;
            float raw = math.saturate((n.r + (1f - low)) / (1f + (1f - low)));
            float cov = math.saturate(layer.coverage * coverageMul);
            float c = CloudGenera.Cover(CloudGenera.Cdf(raw), cov);
            if (c <= 0.001f) return 0f;
            // Anvil field: ONE extra base sample, a fixed-y 2-D slice at half frequency
            // (2x wider features), no second warp. Its coverage is wider than the tower's
            // (CUMULONIMBUS_CAP_COVERAGE_MUL) so the cap spreads past the tower column.
            float cCap = 0f;
            if (f > CloudGenera.CUMULONIMBUS_CAP_MASK_LOW)
            {
                float capSlice = 0.43f + 0.19f * math.frac(layer.seed * 0.271f);
                float4 cn = SampleCloudBase(new float3(
                    h.x / (S * aniso * CloudGenera.CUMULONIMBUS_CAP_SCALE), capSlice,
                    h.y / (S * CloudGenera.CUMULONIMBUS_CAP_SCALE)) + layer.seed * new float3(4.71f, 1.93f, 8.37f));
                float lowCap = 0.625f * cn.g + 0.25f * cn.b + 0.125f * cn.a;
                float rawCap = math.saturate((cn.r + (1f - lowCap)) / (1f + (1f - lowCap)));
                float covCap = math.saturate(cov * CloudGenera.CUMULONIMBUS_CAP_COVERAGE_MUL);
                cCap = CloudGenera.Cover(CloudGenera.Cdf(rawCap), covCap);
            }
            // Tower: flat base ramp + .60..1.0 tapered top heightfield (never the .62 cumulus dome).
            float baseRamp = math.smoothstep(0f, CloudGenera.CUMULONIMBUS_BASE_SOFT, f);
            float towerShape = CloudGenera.ShapeAmplitude(c, cov, cloudShapeV2) * baseRamp
                * CloudGenera.CumulonimbusTopSlab(c, f);
            // Cap: coverage-scaled shape * mask(.60..72 lift + top-heightfield upper fade) * anvil.
            float anvil = math.saturate(layer.anvil);
            float covCapShape = math.saturate(cov * CloudGenera.CUMULONIMBUS_CAP_COVERAGE_MUL);
            float capShape = CloudGenera.ShapeAmplitude(cCap, covCapShape, cloudShapeV2)
                * CloudGenera.CumulonimbusCapMask(cCap, f) * anvil;
            // Bounded union before erosion: one shared shape, no tower+cap double count.
            float shape = CloudGenera.CumulonimbusUnion(towerShape, capShape);
            if (!useDetail || layer.erosion <= 0.001f) return shape * layer.density;
            // 3-D detail in the same wind-stretched frame; footKm LOD guards as altocumulus.
            float detailTile = math.max(layer.detailScale, 0.05f);
            float3 qd = new float3(h.x / (detailTile * aniso), altitude / detailTile, h.y / detailTile)
                + layer.seed * new float3(7.1f, 11.3f, 17.9f);
            float hi = CloudGenera.WORLEY_MEAN;
            if (CloudGenera.LodVisible(footKm, detailTile))
                hi = CloudGenera.DetailHi(SampleCloudDetail(qd), footKm, detailTile);
            float detailTile2 = detailTile * CloudGenera.DETAIL2_TILE_MUL;
            if (CloudGenera.LodVisible(footKm, detailTile2))
            {
                float2 curl = SampleCloudCurl(new float2(qd.x, qd.z) * CloudGenera.CURL_FREQ);
                float3 qd2 = qd * (detailTile / detailTile2);
                float curlFade = cloudShapeV2 != 0 ? CloudGenera.DetailCurlFade(f) : 1f;
                qd2.x += curl.x * CloudGenera.DETAIL_CURL_WARP * curlFade;
                qd2.z += curl.y * CloudGenera.DETAIL_CURL_WARP * curlFade;
                hi = math.saturate(hi + (CloudGenera.DetailHi(SampleCloudDetail(qd2), footKm, detailTile2) - CloudGenera.WORLEY_MEAN) * CloudGenera.DETAIL2_MIX);
            }
            hi = math.lerp(hi, 1f - hi, math.saturate(f * 10f));
            // Cumulus-like wisp mix (.38): same 8-cell LOD guard + height fade as altocumulus.
            float wispMix = CloudGenera.WispMix(layer.kind);
            if (wispMix > 0.001f)
            {
                float ws = detailTile * CloudGenera.WISP_TILE;
                if (CloudGenera.LodVisible(footKm, ws))
                {
                    float3 qw = new float3(h.x / (ws * aniso), altitude / ws, h.y / ws)
                        + layer.seed * new float3(3.3f, 7.7f, 2.9f);
                    float wi = CloudGenera.WispHi(SampleCloudWisp(qw), footKm, ws);
                    wi = math.lerp(wi, 1f - wi, math.saturate(f * 10f));
                    hi = math.lerp(hi, wi, wispMix);
                }
            }
            if (cloudShapeV2 != 0)
                return CloudGenera.ErodeValueV2(shape, hi, layer.erosion, cov) * layer.density;
            return CloudGenera.ErodeValue(shape, hi, layer.erosion) * layer.density;
        }
        // </cloud-parity:families>

        private float CloudDensityAt(CloudLayerDTO layer, float3 pos, bool useDetail,
            float viewDistanceKm, float stepLenKm, float coverageMul,
            float weatherType, float typeStrength)
        {
            float altitude = math.length(pos) - bottomRadius;
            float f = (altitude - layer.baseAltitude) / math.max(layer.thickness, 1e-4f);
            if (f < 0f || f > 1f) return 0f;

            float footKm = CloudGenera.Footprint(viewDistanceKm, stepLenKm, camScreenDist, cloudLodResolution) * cloudLodBias;
            float3 windOffset = new float3(cloudWind.x, 0f, cloudWind.y) * (cloudTime * layer.speed);
            float2 h = CloudGenera.WindFrame(pos.xz + cloudWorldOffset + windOffset.xz, cloudWind);

            float d;
            if (layer.kind == 5)
                d = CumulonimbusDensity(layer, h, f, altitude, useDetail, footKm, 1f, coverageMul,
                    weatherType, typeStrength);
            else if (layer.kind == 0)
                d = CumulusDensity(layer, h, f, altitude, useDetail, footKm, 1f, coverageMul);
            else if (layer.kind == 4)
            {
                if (cloudShapeV2 != 0)
                    d = CirrusVolumeDensity(layer, h, f, altitude, useDetail, footKm, 1f, coverageMul, weatherType, typeStrength);
                else
                    d = CirrusDensity(layer, h, f, altitude, useDetail, footKm, 1f, coverageMul);
            }
            else
            {
                if (layer.kind == 3 && cloudShapeV2 != 0)
                    d = AltocumulusDensity(layer, h, f, altitude, useDetail, footKm, 1f, coverageMul, weatherType, typeStrength);
                else if (layer.kind == 1 && cloudShapeV2 != 0)
                    d = StratocumulusDensity(layer, h, f, altitude, useDetail, footKm, 1f, coverageMul, weatherType, typeStrength);
                else if (layer.kind == 2 && cloudShapeV2 != 0)
                    d = StratusDensity(layer, h, f, altitude, useDetail, footKm, 1f, coverageMul, weatherType, typeStrength);
                else
                    d = DeckDensity(layer, h, f, altitude, useDetail, footKm, 1f, coverageMul, weatherType, typeStrength);
            }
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
            if (cloudLightTapCap > 0 && taps > cloudLightTapCap) taps = cloudLightTapCap;
            if (taps <= 0) return 0f;
            // Cloud-lighting follow-up: subdivide the cone (same span, half stride).
            taps *= CloudGenera.LIGHT_CONE_TAP_MULT;
            float stepLen = layer.thickness / (3.5f * CloudGenera.LIGHT_CONE_TAP_MULT);
            float coneJitter = cloudLightLegacy != 0 ? math.frac(lightJitter + layer.seed * 0.173f) : 0.5f;
            float farJitter = math.frac(lightJitter * 1.618f + layer.seed * 0.291f + 0.37f);
            float tau = 0f;
            for (int i = 0; i < taps; i++)
            {
                float t = stepLen * (i + 0.08f + 0.84f * coneJitter);
                bool detailLight = cloudLightLegacy == 0 && cloudQuality == 2 && i < CloudGenera.DETAIL_LIGHT_TAPS * CloudGenera.LIGHT_CONE_TAP_MULT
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
        private float3 CloudUnionSunTrans(float3 p, float3 sunDir)
        {
            return SampleTransmittanceToSun(p, sunDir);
        }
        // <cloud-parity:union>
        // Doc 32B shared-layer union march: pre-march interval factoring + one scalar-cursor
        // union over all active layers. This block is textually identical in SkyDetailShader
        // and AtmosphereLutsShader; sceneDepthKm (real depth vs 1e20) and orbital (0 vs
        // orbitalView) are parameters, and CloudUnionSunTrans is a per-shader hook outside it.
        private float Pick4(float a, float b, float c, float d, int i)
        {
            if (i == 1) return b;
            if (i == 2) return c;
            if (i == 3) return d;
            return a;
        }

        private int Pick4i(int a, int b, int c, int d, int i)
        {
            if (i == 1) return b;
            if (i == 2) return c;
            if (i == 3) return d;
            return a;
        }

        /// <summary>Pre-march interval/prep, split out of IntegrateCloudLayer for the union
        /// path. Same formulas and FP order as the old pre-march code; IntegrateCloudLayer
        /// itself stays verbatim for the single-active-layer / union-off path.</summary>
        private bool PrepareCloudLayer(CloudLayerDTO layer, float3 ro, float3 rd,
            float sceneDepthKm, int orbital,
            out float tStart, out float tEnd, out float stepLen, out int steps,
            out float horizonFade, out float insideWeight, out float spanFadeWeight,
            out float weatherMul, out float weatherType, out float typeStrength,
            out float span)
        {
            tStart = 0f;
            tEnd = 0f;
            stepLen = 0f;
            steps = 0;
            horizonFade = 0f;
            insideWeight = 0f;
            spanFadeWeight = 0f;
            weatherMul = 0f;
            weatherType = 0f;
            typeStrength = 0f;
            span = 0f;
            if (layer.enabled == 0 || layer.thickness <= 0f || layer.coverage <= 0f) return false;

            float camAlt = viewHeight - bottomRadius;
            insideWeight = CloudGenera.InsideCloudWeight(camAlt, layer.baseAltitude, layer.thickness);
            float horizonBlend = orbital != 0 ? 1f : math.saturate(
                (camAlt - (layer.baseAltitude - CloudGenera.INSIDE_CLOUD_ALTITUDE_BLEND_KM)) /
                CloudGenera.INSIDE_CLOUD_ALTITUDE_BLEND_KM);
            float belowHorizonFade = cloudLightLegacy == 0
                ? CloudGenera.CloudHorizonFade(layer.kind, rd.y)
                : math.smoothstep(0.01f, 0.10f, rd.y);
            horizonFade = math.lerp(belowHorizonFade, 1f, horizonBlend);
            if (horizonFade <= 0.001f) return false;

            float rBottom = bottomRadius + layer.baseAltitude;
            float rTop = rBottom + layer.thickness;
            float2 topRange = CloudGenera.CloudSphereRange(ro, rd, rTop);
            if (topRange.y <= 0f) return false;
            float2 bottomRange = CloudGenera.CloudSphereRange(ro, rd, rBottom);

            tStart = math.max(topRange.x, 0f);
            tEnd = topRange.y;
            if (bottomRange.y > 0f)
            {
                if (bottomRange.x > tStart) tEnd = math.min(tEnd, bottomRange.x);
                if (tStart > bottomRange.x && tStart < bottomRange.y) tStart = bottomRange.y;
            }
            tStart = math.lerp(tStart, 0f, insideWeight);
            if (sceneDepthKm < tEnd) tEnd = sceneDepthKm;
            if (tEnd <= tStart) return false;
            float naturalSpan = tEnd - tStart;
            float cappedEnd = tStart + CloudGenera.InsideCloudMaxSpan(layer.thickness);
            float capOver = math.max(0f, tEnd - cappedEnd);
            spanFadeWeight = insideWeight * math.saturate(
                capOver / CloudGenera.INSIDE_CLOUD_CAP_BLEND_KM);
            tEnd = math.lerp(tEnd, math.min(tEnd, cappedEnd), insideWeight);
            float tPlanet = RaySphereNearest(ro, rd, bottomRadius);
            if (tPlanet > 0f) tEnd = math.min(tEnd, tPlanet);
            if (tEnd <= tStart) return false;

            float3 entryPos = ro + rd * tStart;
            weatherMul = CloudWeatherSample(entryPos.xz + cloudWorldOffset, layer.weatherInfluence,
                out weatherType, out typeStrength);

            span = tEnd - tStart;
            steps = layer.steps > 0 ? layer.steps : CloudGenera.DefaultSteps(layer.kind);
            if (cloudQuality == 0) steps = math.max(4, steps * 2 / 3);
            else if (cloudQuality == 2) steps = steps * 3 / 2;
            if (insideWeight >= 1f)
            {
                steps = math.max(steps, (int)(span / CloudGenera.INSIDE_CLOUD_MAX_STEP_KM) + 1);
            }
            else if (insideWeight > 0f)
            {
                int insideSteps = math.max(steps,
                    (int)(span / CloudGenera.INSIDE_CLOUD_MAX_STEP_KM) + 1);
                float insideStepLen = span / math.max(insideSteps, 1);
                float naturalStepLen = naturalSpan / math.max(steps, 1);
                float targetStepLen = math.lerp(naturalStepLen, insideStepLen, insideWeight);
                int targetSteps = (int)math.ceil(span / math.max(targetStepLen, 1e-4f));
                steps = math.max(steps, targetSteps);
            }

            stepLen = span / steps;
            return true;
        }

        private int CountActiveCloudLayers(float3 ro, float3 rd, float sceneDepthKm, int orbital)
        {
            int count = 0;
            for (int li = 0; li < cloudLayerCount; li++)
            {
                CloudLayerDTO layer = cloudLayers[li];
                float t0;
                float t1;
                float sl;
                float hf;
                float iw;
                float sf;
                float wm;
                float wt;
                float ts;
                float sp;
                int n;
                if (PrepareCloudLayer(layer, ro, rd, sceneDepthKm, orbital,
                    out t0, out t1, out sl, out n, out hf, out iw, out sf,
                    out wm, out wt, out ts, out sp)) count++;
            }
            return count;
        }

        private float3 IntegrateCloudLayerUnion(float3 ro, float3 rd, float3 sunDir,
            float cosSunView, float3 skyRadiance, float viewJitter, float lightJitter,
            float sceneDepthKm, int orbital,
            out float cloudTransmittance, out float depthWeightSum, out float depthMoment,
            out float reprojWeightSum, out float reprojDepthSum,
            out float dbgW, out float dbgF, out float dbgAo, out float dbgDens)
        {
            cloudTransmittance = 1f;
            depthWeightSum = 0f;
            depthMoment = 0f;
            reprojWeightSum = 0f;
            reprojDepthSum = 0f;
            dbgW = 0f;
            dbgF = 0f;
            dbgAo = 0f;
            dbgDens = 0f;

            // Per-slot scalar banks (DivisionCompute rejects local arrays).
            float tS0 = 0f; float tS1 = 0f; float tS2 = 0f; float tS3 = 0f;
            float tE0 = 0f; float tE1 = 0f; float tE2 = 0f; float tE3 = 0f;
            float sL0 = 0f; float sL1 = 0f; float sL2 = 0f; float sL3 = 0f;
            float hF0 = 0f; float hF1 = 0f; float hF2 = 0f; float hF3 = 0f;
            float sF0 = 0f; float sF1 = 0f; float sF2 = 0f; float sF3 = 0f;
            float sP0 = 0f; float sP1 = 0f; float sP2 = 0f; float sP3 = 0f;
            float wM0 = 0f; float wM1 = 0f; float wM2 = 0f; float wM3 = 0f;
            float wT0 = 0f; float wT1 = 0f; float wT2 = 0f; float wT3 = 0f;
            float tY0 = 0f; float tY1 = 0f; float tY2 = 0f; float tY3 = 0f;
            int n0 = 0; int n1 = 0; int n2 = 0; int n3 = 0;

            for (int li = 0; li < 4; li++)
            {
                if (li >= cloudLayerCount) break;
                CloudLayerDTO layer = cloudLayers[li];
                float ts;
                float te;
                float sl;
                float hf;
                float iw;
                float sf;
                float wm;
                float wt;
                float ty;
                float sp;
                int ns;
                if (PrepareCloudLayer(layer, ro, rd, sceneDepthKm, orbital,
                    out ts, out te, out sl, out ns, out hf, out iw, out sf,
                    out wm, out wt, out ty, out sp))
                {
                    if (li == 0)
                    {
                        tS0 = ts; tE0 = te; sL0 = sl; n0 = ns; hF0 = hf; sF0 = sf; sP0 = sp;
                        wM0 = wm; wT0 = wt; tY0 = ty;
                    }
                    else if (li == 1)
                    {
                        tS1 = ts; tE1 = te; sL1 = sl; n1 = ns; hF1 = hf; sF1 = sf; sP1 = sp;
                        wM1 = wm; wT1 = wt; tY1 = ty;
                    }
                    else if (li == 2)
                    {
                        tS2 = ts; tE2 = te; sL2 = sl; n2 = ns; hF2 = hf; sF2 = sf; sP2 = sp;
                        wM2 = wm; wT2 = wt; tY2 = ty;
                    }
                    else
                    {
                        tS3 = ts; tE3 = te; sL3 = sl; n3 = ns; hF3 = hf; sF3 = sf; sP3 = sp;
                        wM3 = wm; wT3 = wt; tY3 = ty;
                    }
                }
            }

            float nextT0 = tS0 + sL0 * viewJitter;
            float nextT1 = tS1 + sL1 * viewJitter;
            float nextT2 = tS2 + sL2 * viewJitter;
            float nextT3 = tS3 + sL3 * viewJitter;
            int rem0 = n0;
            int rem1 = n1;
            int rem2 = n2;
            int rem3 = n3;
            int totalIter = n0 + n1 + n2 + n3;
            float prevT = 1e20f;
            if (n0 > 0 && tS0 < prevT) prevT = tS0;
            if (n1 > 0 && tS1 < prevT) prevT = tS1;
            if (n2 > 0 && tS2 < prevT) prevT = tS2;
            if (n3 > 0 && tS3 < prevT) prevT = tS3;

            float3 accum = new float3(0f);
            float trans = 1f;
            float lastSigma = 0f;
            float3 lastSource = new float3(0f);
            float lastF = 0f;
            float lastAo = 0f;
            float lastDens = 0f;
            bool brokeEarly = false;

            for (int iter = 0; iter < totalIter; iter++)
            {
                float t = 1e20f;
                if (rem0 > 0 && nextT0 < t) t = nextT0;
                if (rem1 > 0 && nextT1 < t) t = nextT1;
                if (rem2 > 0 && nextT2 < t) t = nextT2;
                if (rem3 > 0 && nextT3 < t) t = nextT3;
                if (t >= 1e20f) break;

                float3 p = ro + rd * t;
                float sigmaTotal = 0f;
                float3 sigmaSource = new float3(0f);
                float sigmaF = 0f;
                float sigmaAo = 0f;
                float sigmaD = 0f;
                float coverStart = prevT;

                for (int j = 0; j < cloudLayerCount; j++)
                {
                    float ts = Pick4(tS0, tS1, tS2, tS3, j);
                    float te = Pick4(tE0, tE1, tE2, tE3, j);
                    int nj = Pick4i(n0, n1, n2, n3, j);
                    if (nj == 0) continue;
                    if (t < ts || t > te) continue;
                    coverStart = math.max(coverStart, ts);
                    CloudLayerDTO layer = cloudLayers[j];
                    float f = (math.length(p) - bottomRadius - layer.baseAltitude) / math.max(layer.thickness, 1e-4f);
                    if (f < 0f || f > 1f) continue;

                    float dens = CloudDensityAt(layer, p, true, t, Pick4(sL0, sL1, sL2, sL3, j),
                        Pick4(wM0, wM1, wM2, wM3, j), Pick4(wT0, wT1, wT2, wT3, j),
                        Pick4(tY0, tY1, tY2, tY3, j));
                    float sfd = Pick4(sF0, sF1, sF2, sF3, j);
                    if (sfd > 0f)
                    {
                        float range01 = (t - ts) / Pick4(sP0, sP1, sP2, sP3, j);
                        dens *= 1f - sfd * math.smoothstep(CloudGenera.INSIDE_CLOUD_SPAN_FADE_START, 1f, range01);
                    }
                    if (dens > 0.004f)
                    {
                        float sigma = dens * cloudExtinction * Pick4(hF0, hF1, hF2, hF3, j);
                        float soft = math.saturate(layer.lighting);
                        int taps = CloudGenera.LightConeTaps(layer.kind);
                        float lightTau = taps > 0 ? CloudLightTau(layer, p, sunDir, lightJitter,
                            Pick4(wM0, wM1, wM2, wM3, j), Pick4(wT0, wT1, wT2, wT3, j),
                            Pick4(tY0, tY1, tY2, tY3, j), t) : 0f;
                        float3 sunTrans = CloudUnionSunTrans(p, sunDir);
                        float tau = lightTau * math.lerp(1.0f, 0.15f, soft);
                        float ao = cloudAo != 0
                            ? CloudGenera.AmbientOcclusion(f, dens, layer.density, layer.coverage, soft) : 1f;
                        float3 src = cloudLightLegacy != 0
                            ? CloudGenera.CloudLightSourceLegacy(cosSunView, tau, soft, sunTrans, skyRadiance, f)
                            : CloudGenera.CloudLightSource(cosSunView, tau, soft, sunTrans, skyRadiance, f, ao);
                        sigmaTotal += sigma;
                        sigmaSource += sigma * src;
                        sigmaF += sigma * f;
                        sigmaAo += sigma * ao;
                        sigmaD += sigma * math.saturate(dens / math.max(layer.density, 1e-3f));
                    }
                }

                float invSig = sigmaTotal > 0f ? 1f / sigmaTotal : 0f;
                float3 source = sigmaSource * invSig;
                float sampleF = sigmaF * invSig;
                float sampleAo = sigmaAo * invSig;
                float sampleDens = sigmaD * invSig;
                float dt = math.max(t - coverStart, 0f);
                float segT = math.exp(-sigmaTotal * dt);
                float sw = trans * (1f - segT);
                accum += sw * source;
                trans *= segT;
                if (sigmaTotal > 0f)
                {
                    reprojWeightSum += sw;
                    reprojDepthSum += sw * t;
                    float lum = math.dot(source, new float3(0.2126f, 0.7152f, 0.0722f));
                    float dw = sw * math.max(lum, 0f);
                    depthWeightSum += dw;
                    depthMoment += dw * t;
                    dbgW += sw;
                    dbgF += sw * sampleF;
                    dbgAo += sw * sampleAo;
                    dbgDens += sw * sampleDens;
                }
                lastSigma = sigmaTotal;
                lastSource = source;
                lastF = sampleF;
                lastAo = sampleAo;
                lastDens = sampleDens;
                prevT = t;

                if (rem0 > 0 && nextT0 <= t) { rem0--; nextT0 += sL0; }
                if (rem1 > 0 && nextT1 <= t) { rem1--; nextT1 += sL1; }
                if (rem2 > 0 && nextT2 <= t) { rem2--; nextT2 += sL2; }
                if (rem3 > 0 && nextT3 <= t) { rem3--; nextT3 += sL3; }

                if (trans < 0.02f) { brokeEarly = true; break; }
            }

            if (!brokeEarly)
            {
                float tMax = 0f;
                if (n0 > 0 && tE0 > tMax) tMax = tE0;
                if (n1 > 0 && tE1 > tMax) tMax = tE1;
                if (n2 > 0 && tE2 > tMax) tMax = tE2;
                if (n3 > 0 && tE3 > tMax) tMax = tE3;
                if (tMax > prevT && lastSigma > 0f)
                {
                    float tailDt = tMax - prevT;
                    float tailSeg = math.exp(-lastSigma * tailDt);
                    float tailW = trans * (1f - tailSeg);
                    float tTail = prevT + 0.5f * tailDt;
                    accum += tailW * lastSource;
                    trans *= tailSeg;
                    reprojWeightSum += tailW;
                    reprojDepthSum += tailW * tTail;
                    float lumTail = math.dot(lastSource, new float3(0.2126f, 0.7152f, 0.0722f));
                    float dwTail = tailW * math.max(lumTail, 0f);
                    depthWeightSum += dwTail;
                    depthMoment += dwTail * tTail;
                    dbgW += tailW;
                    dbgF += tailW * lastF;
                    dbgAo += tailW * lastAo;
                    dbgDens += tailW * lastDens;
                }
            }

            cloudTransmittance = trans;
            return accum;
        }
        // </cloud-parity:union>
        private float3 IntegrateCloudLayer(CloudLayerDTO layer, float3 ro, float3 rd, float3 sunDir,
            float cosSunView, float3 skyRadiance, float viewJitter, float lightJitter,
            float sceneDepthKm, int layerIndex, out float layerTransmittance,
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
            float insideWeight = CloudGenera.InsideCloudWeight(camAlt, layer.baseAltitude, layer.thickness);
            // The horizon fade used to switch from 0 to full at exactly baseAltitude. Blend it
            // in over the approach so the whole low band cannot flip in one frame.
            float horizonBlend = math.saturate(
                (camAlt - (layer.baseAltitude - CloudGenera.INSIDE_CLOUD_ALTITUDE_BLEND_KM)) /
                CloudGenera.INSIDE_CLOUD_ALTITUDE_BLEND_KM);
            float belowHorizonFade = cloudLightLegacy == 0
                ? CloudGenera.CloudHorizonFade(layer.kind, rd.y)
                : math.smoothstep(0.01f, 0.10f, rd.y);
            float horizonFade = math.lerp(belowHorizonFade, 1f, horizonBlend);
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
            // Bring the shell entry smoothly to the camera as the camera enters the layer.
            // The sphere exit converges to 0 at baseAltitude, but a coarse frame can cross the
            // final metres in one step and jump several km of marched chord. Blending the
            // entry with the same altitude weight removes that one-frame volume jump.
            tStart = math.lerp(tStart, 0f, insideWeight);
            // Per-layer world depth test: never march a sample past the opaque hit on the
            // linear depth map. sceneDepthKm is effectively infinite for sky pixels.
            if (sceneDepthKm < tEnd) tEnd = sceneDepthKm;
            if (tEnd <= tStart) return new float3(0f);
            // Smoothly move from the unrestricted below-layer march into the inside-layer
            // span cap. Previously a hard altitude boolean snapped whole chords and step
            // counts in one frame; blend both across the layer boundary and the cap contour.
            float naturalSpan = tEnd - tStart;
            float cappedEnd = tStart + CloudGenera.InsideCloudMaxSpan(layer.thickness);
            float capOver = math.max(0f, tEnd - cappedEnd);
            // Keep the fade ramp continuous at the cap contour too, including at full
            // insideWeight: the old flag set fade=1 as soon as tEnd exceeded the cap by any
            // amount, which snapped the last 25% of a band. The 4 km ramp spreads that switch.
            float spanFadeWeight = insideWeight * math.saturate(
                capOver / CloudGenera.INSIDE_CLOUD_CAP_BLEND_KM);
            tEnd = math.lerp(tEnd, math.min(tEnd, cappedEnd), insideWeight);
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
            // Blend the inside-layer 0.5 km step floor in with the span cap. At full
            // insideWeight this keeps the established step count; outside it is untouched.
            if (insideWeight >= 1f)
            {
                steps = math.max(steps, (int)(span / CloudGenera.INSIDE_CLOUD_MAX_STEP_KM) + 1);
            }
            else if (insideWeight > 0f)
            {
                int insideSteps = math.max(steps,
                    (int)(span / CloudGenera.INSIDE_CLOUD_MAX_STEP_KM) + 1);
                float insideStepLen = span / math.max(insideSteps, 1);
                float naturalStepLen = naturalSpan / math.max(steps, 1);
                float targetStepLen = math.lerp(naturalStepLen, insideStepLen, insideWeight);
                int targetSteps = (int)math.ceil(span / math.max(targetStepLen, 1e-4f));
                steps = math.max(steps, targetSteps);
            }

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
                    if (spanFadeWeight > 0f)
                    {
                        float range01 = (t - tStart) / span;
                        dens *= 1f - spanFadeWeight * math.smoothstep(CloudGenera.INSIDE_CLOUD_SPAN_FADE_START, 1f, range01);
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
            bool isGeometry = math.dot(geoNormal, geoNormal) > 0.01f;
            // Linear primary-hit distance in meters from the same depth map the rest of the
            // renderer uses. Sky has no opaque hit: give it an effectively infinite far
            // depth and let the cloud-shell interval bound the march instead.
            float sceneDepthM = depthNormals[pixel].r * (world.farPlane - world.nearPlane);
            float sceneDepthKm = isGeometry ? math.max(sceneDepthM * 0.001f, 0f) : 1e20f;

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
            // Doc 31 follow-up: opacity-weighted cloud depth for history reprojection.
            float reprojDepthSum = 0f;
            float reprojWeightSum = 0f;

            if (cloudsEnabled != 0 && cloudLayerCount > 0)
            {
                float2 pc = new float2(pixel.x + 0.5f, pixel.y + 0.5f);
                float ign = math.frac(52.9829189f * math.frac(math.dot(pc, new float2(0.06711056f, 0.00583715f))));
                int jf = frameIndex & 255;
                float viewJitter = math.frac(ign + jf * 0.61803398875f);
                float lightJitter = math.frac(ign + jf * 0.7548776662f + 0.5f);
                float3 ro = new float3(0f, viewHeight, 0f);
                float cosSunView = math.dot(rayDir, sunDir);
                // Doc 32B shared-layer union march: default on for cloudShapeV2 != 0 with
                // >= 2 active layers. Single-active / union-off / v2-off keeps the old
                // per-layer IntegrateCloudLayer + mean-depth sort path below exactly.
                bool unionOn = cloudShapeV2 != 0 && cloudLayerUnion != 0 && cloudLayerCount > 1;
                bool useUnion = unionOn && CountActiveCloudLayers(ro, rayDir, sceneDepthKm, 0) >= 2;
                if (useUnion)
                {
                    cloudAccum = IntegrateCloudLayerUnion(ro, rayDir, sunDir, cosSunView, skyRadiance,
                        viewJitter, lightJitter, sceneDepthKm, 0, out cloudTransmittance,
                        out depthWeightSum, out depthMoment, out reprojWeightSum, out reprojDepthSum,
                        out dbgW, out dbgF, out dbgAo, out dbgDens);
                }
                else
                {
                // Integrate every enabled layer first, then composite near-to-far by its
                // opacity-weighted cloud distance. Slot order is authoring order, not depth.
                float4 layer0CT = new float4(0f, 0f, 0f, 1f);
                float4 layer1CT = new float4(0f, 0f, 0f, 1f);
                float4 layer2CT = new float4(0f, 0f, 0f, 1f);
                float4 layer3CT = new float4(0f, 0f, 0f, 1f);
                float4 layer0Info = new float4(1e20f, 0f, 0f, 0f);
                float4 layer1Info = new float4(1e20f, 0f, 0f, 0f);
                float4 layer2Info = new float4(1e20f, 0f, 0f, 0f);
                float4 layer3Info = new float4(1e20f, 0f, 0f, 0f);
                for (int li = 0; li < cloudLayerCount; li++)
                {
                    CloudLayerDTO layer = cloudLayers[li];
                    float layerTrans;
                    float layerF;
                    float layerAo;
                    float layerDens;
                    float layerDepth;
                    float3 layerColor = IntegrateCloudLayer(layer, ro, rayDir, sunDir,
                        cosSunView, skyRadiance, viewJitter, lightJitter, sceneDepthKm, li, out layerTrans,
                        out layerF, out layerAo, out layerDens, out layerDepth);
                    float4 layerCT = new float4(layerColor.r, layerColor.g, layerColor.b, layerTrans);
                    float4 layerInfo = new float4(layerDepth, layerF, layerAo, layerDens);
                    if (li == 0) { layer0CT = layerCT; layer0Info = layerInfo; }
                    else if (li == 1) { layer1CT = layerCT; layer1Info = layerInfo; }
                    else if (li == 2) { layer2CT = layerCT; layer2Info = layerInfo; }
                    else if (li == 3) { layer3CT = layerCT; layer3Info = layerInfo; }
                }

                // Depth-combine layers: pick the nearest opacity-weighted cloud distance
                // repeatedly. Sort keys are infinite for non-contributing layers.
                float4 layerSortKey = new float4(
                    (1f - layer0CT.w) > 1e-5f ? layer0Info.x : 1e20f,
                    (1f - layer1CT.w) > 1e-5f ? layer1Info.x : 1e20f,
                    (1f - layer2CT.w) > 1e-5f ? layer2Info.x : 1e20f,
                    (1f - layer3CT.w) > 1e-5f ? layer3Info.x : 1e20f);
                float3 sortedColor = new float3(0f);
                float sortedTrans = 1f;
                for (int rank = 0; rank < cloudLayerCount; rank++)
                {
                    int pick = 0;
                    float best = layerSortKey.x;
                    if (layerSortKey.y < best) { best = layerSortKey.y; pick = 1; }
                    if (layerSortKey.z < best) { best = layerSortKey.z; pick = 2; }
                    if (layerSortKey.w < best) { best = layerSortKey.w; pick = 3; }
                    float4 chosenCT = layer0CT;
                    float4 chosenInfo = layer0Info;
                    if (pick == 1) { chosenCT = layer1CT; chosenInfo = layer1Info; layerSortKey.y = 1e20f; }
                    else if (pick == 2) { chosenCT = layer2CT; chosenInfo = layer2Info; layerSortKey.z = 1e20f; }
                    else if (pick == 3) { chosenCT = layer3CT; chosenInfo = layer3Info; layerSortKey.w = 1e20f; }
                    else { layerSortKey.x = 1e20f; }
                    float layerW = sortedTrans * (1f - chosenCT.w);
                    reprojWeightSum += layerW;
                    reprojDepthSum += layerW * chosenInfo.x;
                    dbgW += layerW;
                    dbgF += layerW * chosenInfo.y;
                    dbgAo += layerW * chosenInfo.z;
                    dbgDens += layerW * chosenInfo.w;
                    float layerLum = math.dot(chosenCT.rgb, new float3(0.2126f, 0.7152f, 0.0722f));
                    float layerDepthW = sortedTrans * math.max(layerLum, 0f);
                    depthWeightSum += layerDepthW;
                    depthMoment += layerDepthW * chosenInfo.x;
                    sortedColor += sortedTrans * chosenCT.rgb;
                    sortedTrans *= chosenCT.w;
                    if (sortedTrans < 0.02f) break;
                }
                cloudAccum = sortedColor;
                cloudTransmittance = sortedTrans;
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
                    // Reproject with the previous camera basis AND origin. The old code
                    // reprojected at infinity (basis only), exact for rotation but not for
                    // translation: cloud history lagged/smeared while strafing. Rebuild the
                    // previous view direction from this pixel's opacity-weighted mean cloud
                    // depth (depthMoment/depthWeightSum, already accumulated for doc 05).
                    // meanDepth 0 (no cloud) reduces exactly to rayDir, so rotation-only
                    // behaviour is unchanged. CPU parallax gating is unchanged.
                    float meanDepthKm = reprojWeightSum > 1e-6f ? reprojDepthSum / reprojWeightSum
                        : (depthWeightSum > 1e-8f ? depthMoment / depthWeightSum : 0f);
                    float3 camDeltaKm = camOriginKm - prevCamOriginKm;
                    float3 prevRayDir = rayDir;
                    if (cloudReprojV2 != 0 && meanDepthKm > 0f && math.dot(camDeltaKm, camDeltaKm) > 1e-12f)
                        prevRayDir = math.normalize(
                            camOriginKm + rayDir * meanDepthKm - prevCamOriginKm);
                    float prevDenom = math.dot(prevRayDir, prevCamForward);
                    if (prevDenom > 1e-3f)
                    {
                        float px = math.dot(prevRayDir, prevCamRight) / (prevDenom * prevCamScreenDist * prevAspect);
                        float py = math.dot(prevRayDir, prevCamUp) / (prevDenom * prevCamScreenDist);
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
            float3 finalColor = new float3(0f);
            if (isGeometry)
            {
                // The opaque surface is already shaded. Haze it to its own primary depth,
                // then composite the depth-clipped, depth-sorted clouds in front of it.
                // With no cloud in front accumC==0 and accumT==1: exactly the old path.
                float3 surface = ApplyAerialPerspective(source.rgb, pixel, sceneDepthM, world);
                finalColor = accumC * (world.sunColor.rgb * skyScale) + surface * accumT;
            }
            else
            {
                finalColor = (accumC + skyRadiance * accumT) * (world.sunColor.rgb * skyScale);
                float3 discDir = cloudLightLegacy != 0 ? viewDir : rayDir;
                float disc = AtmosphereLimbDarkenedSun(discDir, sunDir, world.sunDiscSize, world.sunFalloff);
                if (disc > 0f)
                {
                    finalColor += world.sunColor.rgb
                        * (world.sunIntensity * world.atmosphereExposure * 25f * disc * clearSky.a * discT);
                }
            }
            outputTexture[pixel] = new float4(finalColor, math.saturate(accumT));
        }

        [Kernel(8, 8, 1)]
        public void TraceClouds(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            if (pixel.x >= (int)width || pixel.y >= (int)height) return;

            SDFWorldDTO world = worldData[0];
            // Sky pixels have no geometric normal (the SDF G-buffer leaves gba at zero);
            // hit pixels have a unit geometric normal. This mask is written by the same
            // primary dispatch as the colour, so it is always in sync with the frame.
            float3 geoNormal = depthNormals[pixel].gba;
            bool isGeometry = math.dot(geoNormal, geoNormal) > 0.01f;
            // Linear primary-hit distance in meters from the same depth map the rest of the
            // renderer uses. Sky has no opaque hit: give it an effectively infinite far
            // depth and let the cloud-shell interval bound the march instead.
            float sceneDepthM = depthNormals[pixel].r * (world.farPlane - world.nearPlane);
            float sceneDepthKm = isGeometry ? math.max(sceneDepthM * 0.001f, 0f) : 1e20f;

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
            // Doc 31 follow-up: opacity-weighted cloud depth for history reprojection.
            float reprojDepthSum = 0f;
            float reprojWeightSum = 0f;

            if (cloudsEnabled != 0 && cloudLayerCount > 0)
            {
                float2 pc = new float2(pixel.x + 0.5f, pixel.y + 0.5f);
                float ign = math.frac(52.9829189f * math.frac(math.dot(pc, new float2(0.06711056f, 0.00583715f))));
                int jf = frameIndex & 255;
                float viewJitter = math.frac(ign + jf * 0.61803398875f);
                float lightJitter = math.frac(ign + jf * 0.7548776662f + 0.5f);
                float3 ro = new float3(0f, viewHeight, 0f);
                float cosSunView = math.dot(rayDir, sunDir);
                // Doc 32B shared-layer union march: default on for cloudShapeV2 != 0 with
                // >= 2 active layers. Single-active / union-off / v2-off keeps the old
                // per-layer IntegrateCloudLayer + mean-depth sort path below exactly.
                bool unionOn = cloudShapeV2 != 0 && cloudLayerUnion != 0 && cloudLayerCount > 1;
                bool useUnion = unionOn && CountActiveCloudLayers(ro, rayDir, sceneDepthKm, 0) >= 2;
                if (useUnion)
                {
                    cloudAccum = IntegrateCloudLayerUnion(ro, rayDir, sunDir, cosSunView, skyRadiance,
                        viewJitter, lightJitter, sceneDepthKm, 0, out cloudTransmittance,
                        out depthWeightSum, out depthMoment, out reprojWeightSum, out reprojDepthSum,
                        out dbgW, out dbgF, out dbgAo, out dbgDens);
                }
                else
                {
                // Integrate every enabled layer first, then composite near-to-far by its
                // opacity-weighted cloud distance. Slot order is authoring order, not depth.
                float4 layer0CT = new float4(0f, 0f, 0f, 1f);
                float4 layer1CT = new float4(0f, 0f, 0f, 1f);
                float4 layer2CT = new float4(0f, 0f, 0f, 1f);
                float4 layer3CT = new float4(0f, 0f, 0f, 1f);
                float4 layer0Info = new float4(1e20f, 0f, 0f, 0f);
                float4 layer1Info = new float4(1e20f, 0f, 0f, 0f);
                float4 layer2Info = new float4(1e20f, 0f, 0f, 0f);
                float4 layer3Info = new float4(1e20f, 0f, 0f, 0f);
                for (int li = 0; li < cloudLayerCount; li++)
                {
                    CloudLayerDTO layer = cloudLayers[li];
                    float layerTrans;
                    float layerF;
                    float layerAo;
                    float layerDens;
                    float layerDepth;
                    float3 layerColor = IntegrateCloudLayer(layer, ro, rayDir, sunDir,
                        cosSunView, skyRadiance, viewJitter, lightJitter, sceneDepthKm, li, out layerTrans,
                        out layerF, out layerAo, out layerDens, out layerDepth);
                    float4 layerCT = new float4(layerColor.r, layerColor.g, layerColor.b, layerTrans);
                    float4 layerInfo = new float4(layerDepth, layerF, layerAo, layerDens);
                    if (li == 0) { layer0CT = layerCT; layer0Info = layerInfo; }
                    else if (li == 1) { layer1CT = layerCT; layer1Info = layerInfo; }
                    else if (li == 2) { layer2CT = layerCT; layer2Info = layerInfo; }
                    else if (li == 3) { layer3CT = layerCT; layer3Info = layerInfo; }
                }

                // Depth-combine layers: pick the nearest opacity-weighted cloud distance
                // repeatedly. Sort keys are infinite for non-contributing layers.
                float4 layerSortKey = new float4(
                    (1f - layer0CT.w) > 1e-5f ? layer0Info.x : 1e20f,
                    (1f - layer1CT.w) > 1e-5f ? layer1Info.x : 1e20f,
                    (1f - layer2CT.w) > 1e-5f ? layer2Info.x : 1e20f,
                    (1f - layer3CT.w) > 1e-5f ? layer3Info.x : 1e20f);
                float3 sortedColor = new float3(0f);
                float sortedTrans = 1f;
                for (int rank = 0; rank < cloudLayerCount; rank++)
                {
                    int pick = 0;
                    float best = layerSortKey.x;
                    if (layerSortKey.y < best) { best = layerSortKey.y; pick = 1; }
                    if (layerSortKey.z < best) { best = layerSortKey.z; pick = 2; }
                    if (layerSortKey.w < best) { best = layerSortKey.w; pick = 3; }
                    float4 chosenCT = layer0CT;
                    float4 chosenInfo = layer0Info;
                    if (pick == 1) { chosenCT = layer1CT; chosenInfo = layer1Info; layerSortKey.y = 1e20f; }
                    else if (pick == 2) { chosenCT = layer2CT; chosenInfo = layer2Info; layerSortKey.z = 1e20f; }
                    else if (pick == 3) { chosenCT = layer3CT; chosenInfo = layer3Info; layerSortKey.w = 1e20f; }
                    else { layerSortKey.x = 1e20f; }
                    float layerW = sortedTrans * (1f - chosenCT.w);
                    reprojWeightSum += layerW;
                    reprojDepthSum += layerW * chosenInfo.x;
                    dbgW += layerW;
                    dbgF += layerW * chosenInfo.y;
                    dbgAo += layerW * chosenInfo.z;
                    dbgDens += layerW * chosenInfo.w;
                    float layerLum = math.dot(chosenCT.rgb, new float3(0.2126f, 0.7152f, 0.0722f));
                    float layerDepthW = sortedTrans * math.max(layerLum, 0f);
                    depthWeightSum += layerDepthW;
                    depthMoment += layerDepthW * chosenInfo.x;
                    sortedColor += sortedTrans * chosenCT.rgb;
                    sortedTrans *= chosenCT.w;
                    if (sortedTrans < 0.02f) break;
                }
                cloudAccum = sortedColor;
                cloudTransmittance = sortedTrans;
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

            // Doc 08 split: hand raw cloud C/T and both mean-depth statistics to ResolveClouds.
            // cloudRawDepthWrite.x is the full reprojection mean (incl. its luminance fallback),
            // .y the doc-05 aerial mean, .z the aerial valid flag (was depthWeightSum > 1e-8f), .w 0.
            float reprojMeanKm = reprojWeightSum > 1e-6f ? reprojDepthSum / reprojWeightSum
                : (depthWeightSum > 1e-8f ? depthMoment / depthWeightSum : 0f);
            float aerialMeanKm = depthWeightSum > 1e-8f ? depthMoment / depthWeightSum : 0f;
            float aerialValid = depthWeightSum > 1e-8f ? 1f : 0f;
            cloudRawWrite[pixel] = new float4(cloudAccum, cloudTransmittance);
            cloudRawDepthWrite[pixel] = new float4(reprojMeanKm, aerialMeanKm, aerialValid, 0f);
        }

        [Kernel(8, 8, 1)]
        public void TraceCloudsHalf(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            // Doc 09: half-resolution trace. cloudResScale < 1 (host: only when clouds are
            // enabled with an enabled layer) dispatches this kernel at cloudTraceWidth x
            // cloudTraceHeight; clear-sky / no-layer paths force cloudResScale == 1 (full).
            bool halfRes = cloudResScale < 0.999f;
            if (halfRes)
            {
                if (pixel.x >= (int)cloudTraceWidth || pixel.y >= (int)cloudTraceHeight) return;
            }
            else if (pixel.x >= (int)width || pixel.y >= (int)height) return;

            SDFWorldDTO world = worldData[0];

            float2 uv;
            float2 noisePc;
            float sceneDepthKm;
            if (!halfRes)
            {
                // Sky pixels have no geometric normal (the SDF G-buffer leaves gba at zero);
                // hit pixels have a unit geometric normal. This mask is written by the same
                // primary dispatch as the colour, so it is always in sync with the frame.
                float3 geoNormal = depthNormals[pixel].gba;
                bool isGeometry = math.dot(geoNormal, geoNormal) > 0.01f;
                // Linear primary-hit distance in meters from the same depth map the rest of the
                // renderer uses. Sky has no opaque hit: give it an effectively infinite far
                // depth and let the cloud-shell interval bound the march instead.
                float sceneDepthM = depthNormals[pixel].r * (world.farPlane - world.nearPlane);
                sceneDepthKm = isGeometry ? math.max(sceneDepthM * 0.001f, 0f) : 1e20f;
                uv = ((new float2(pixel.x + 0.5f, pixel.y + 0.5f) + jitter)
                    / new float2(width, height)) * 2f - 1f;
                noisePc = new float2(pixel.x + 0.5f, pixel.y + 0.5f);
            }
            else
            {
                // Doc 09: map the half-res pixel centre into full-res screen coordinates (same
                // FOV and aspect as the full-res pass). The full-res TAA jitter is a pixel
                // offset in full-res units: uv = (pixel+0.5)/traceSize + jitter/fullSize,
                // then NDC. Aspect below always uses the full-res width/height.
                float2 fullCenter = new float2(pixel.x + 0.5f, pixel.y + 0.5f)
                    * new float2(width / cloudTraceWidth, height / cloudTraceHeight);
                uv = (((new float2(pixel.x + 0.5f, pixel.y + 0.5f))
                        / new float2(cloudTraceWidth, cloudTraceHeight))
                    + jitter / new float2(width, height)) * 2f - 1f;
                noisePc = fullCenter;

                // The trace texel covers a full-res footprint (2x2 at 1280x720 for scale
                // 0.5 and 0.75; 3 taps wide can happen for odd sizes). Use the nearest
                // primary depth inside the whole footprint for the cloud clip and treat the
                // footprint as geometry when any covered tap is geometry. This is
                // conservative: clouds never leak in front of a nearer surface.
                float2 footRatio = new float2(width / cloudTraceWidth, height / cloudTraceHeight);
                int fx0 = (int)math.floor(pixel.x * footRatio.x);
                int fy0 = (int)math.floor(pixel.y * footRatio.y);
                int fx1 = (int)math.ceil((pixel.x + 1) * footRatio.x) - 1;
                int fy1 = (int)math.ceil((pixel.y + 1) * footRatio.y) - 1;
                fx0 = math.clamp(fx0, 0, (int)width - 1);
                fy0 = math.clamp(fy0, 0, (int)height - 1);
                fx1 = math.clamp(fx1, fx0, (int)width - 1);
                fy1 = math.clamp(fy1, fy0, (int)height - 1);
                float nearKm = 1e20f;
                bool geo = false;
                for (int qy = fy0; qy <= fy1; qy++)
                {
                    for (int qx = fx0; qx <= fx1; qx++)
                    {
                        int2 q = new int2(qx, qy);
                        float3 nq = depthNormals[q].gba;
                        if (math.dot(nq, nq) > 0.01f)
                        {
                            geo = true;
                            float dk = depthNormals[q].r * (world.farPlane - world.nearPlane) * 0.001f;
                            nearKm = math.min(nearKm, math.max(dk, 0f));
                        }
                    }
                }
                sceneDepthKm = geo ? nearKm : 1e20f;
            }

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
            // Doc 31 follow-up: opacity-weighted cloud depth for history reprojection.
            float reprojDepthSum = 0f;
            float reprojWeightSum = 0f;

            if (cloudsEnabled != 0 && cloudLayerCount > 0)
            {
                float2 pc = noisePc;
                float ign = math.frac(52.9829189f * math.frac(math.dot(pc, new float2(0.06711056f, 0.00583715f))));
                int jf = frameIndex & 255;
                float viewJitter = math.frac(ign + jf * 0.61803398875f);
                float lightJitter = math.frac(ign + jf * 0.7548776662f + 0.5f);
                float3 ro = new float3(0f, viewHeight, 0f);
                float cosSunView = math.dot(rayDir, sunDir);
                // Doc 32B shared-layer union march: default on for cloudShapeV2 != 0 with
                // >= 2 active layers. Single-active / union-off / v2-off keeps the old
                // per-layer IntegrateCloudLayer + mean-depth sort path below exactly.
                bool unionOn = cloudShapeV2 != 0 && cloudLayerUnion != 0 && cloudLayerCount > 1;
                bool useUnion = unionOn && CountActiveCloudLayers(ro, rayDir, sceneDepthKm, 0) >= 2;
                if (useUnion)
                {
                    cloudAccum = IntegrateCloudLayerUnion(ro, rayDir, sunDir, cosSunView, skyRadiance,
                        viewJitter, lightJitter, sceneDepthKm, 0, out cloudTransmittance,
                        out depthWeightSum, out depthMoment, out reprojWeightSum, out reprojDepthSum,
                        out dbgW, out dbgF, out dbgAo, out dbgDens);
                }
                else
                {
                // Integrate every enabled layer first, then composite near-to-far by its
                // opacity-weighted cloud distance. Slot order is authoring order, not depth.
                float4 layer0CT = new float4(0f, 0f, 0f, 1f);
                float4 layer1CT = new float4(0f, 0f, 0f, 1f);
                float4 layer2CT = new float4(0f, 0f, 0f, 1f);
                float4 layer3CT = new float4(0f, 0f, 0f, 1f);
                float4 layer0Info = new float4(1e20f, 0f, 0f, 0f);
                float4 layer1Info = new float4(1e20f, 0f, 0f, 0f);
                float4 layer2Info = new float4(1e20f, 0f, 0f, 0f);
                float4 layer3Info = new float4(1e20f, 0f, 0f, 0f);
                for (int li = 0; li < cloudLayerCount; li++)
                {
                    CloudLayerDTO layer = cloudLayers[li];
                    float layerTrans;
                    float layerF;
                    float layerAo;
                    float layerDens;
                    float layerDepth;
                    float3 layerColor = IntegrateCloudLayer(layer, ro, rayDir, sunDir,
                        cosSunView, skyRadiance, viewJitter, lightJitter, sceneDepthKm, li, out layerTrans,
                        out layerF, out layerAo, out layerDens, out layerDepth);
                    float4 layerCT = new float4(layerColor.r, layerColor.g, layerColor.b, layerTrans);
                    float4 layerInfo = new float4(layerDepth, layerF, layerAo, layerDens);
                    if (li == 0) { layer0CT = layerCT; layer0Info = layerInfo; }
                    else if (li == 1) { layer1CT = layerCT; layer1Info = layerInfo; }
                    else if (li == 2) { layer2CT = layerCT; layer2Info = layerInfo; }
                    else if (li == 3) { layer3CT = layerCT; layer3Info = layerInfo; }
                }

                // Depth-combine layers: pick the nearest opacity-weighted cloud distance
                // repeatedly. Sort keys are infinite for non-contributing layers.
                float4 layerSortKey = new float4(
                    (1f - layer0CT.w) > 1e-5f ? layer0Info.x : 1e20f,
                    (1f - layer1CT.w) > 1e-5f ? layer1Info.x : 1e20f,
                    (1f - layer2CT.w) > 1e-5f ? layer2Info.x : 1e20f,
                    (1f - layer3CT.w) > 1e-5f ? layer3Info.x : 1e20f);
                float3 sortedColor = new float3(0f);
                float sortedTrans = 1f;
                for (int rank = 0; rank < cloudLayerCount; rank++)
                {
                    int pick = 0;
                    float best = layerSortKey.x;
                    if (layerSortKey.y < best) { best = layerSortKey.y; pick = 1; }
                    if (layerSortKey.z < best) { best = layerSortKey.z; pick = 2; }
                    if (layerSortKey.w < best) { best = layerSortKey.w; pick = 3; }
                    float4 chosenCT = layer0CT;
                    float4 chosenInfo = layer0Info;
                    if (pick == 1) { chosenCT = layer1CT; chosenInfo = layer1Info; layerSortKey.y = 1e20f; }
                    else if (pick == 2) { chosenCT = layer2CT; chosenInfo = layer2Info; layerSortKey.z = 1e20f; }
                    else if (pick == 3) { chosenCT = layer3CT; chosenInfo = layer3Info; layerSortKey.w = 1e20f; }
                    else { layerSortKey.x = 1e20f; }
                    float layerW = sortedTrans * (1f - chosenCT.w);
                    reprojWeightSum += layerW;
                    reprojDepthSum += layerW * chosenInfo.x;
                    dbgW += layerW;
                    dbgF += layerW * chosenInfo.y;
                    dbgAo += layerW * chosenInfo.z;
                    dbgDens += layerW * chosenInfo.w;
                    float layerLum = math.dot(chosenCT.rgb, new float3(0.2126f, 0.7152f, 0.0722f));
                    float layerDepthW = sortedTrans * math.max(layerLum, 0f);
                    depthWeightSum += layerDepthW;
                    depthMoment += layerDepthW * chosenInfo.x;
                    sortedColor += sortedTrans * chosenCT.rgb;
                    sortedTrans *= chosenCT.w;
                    if (sortedTrans < 0.02f) break;
                }
                cloudAccum = sortedColor;
                cloudTransmittance = sortedTrans;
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

            // Doc 08 split: hand raw cloud C/T and both mean-depth statistics to ResolveClouds.
            // cloudRawDepthWrite.x is the full reprojection mean (incl. its luminance fallback),
            // .y the doc-05 aerial mean, .z the aerial valid flag (was depthWeightSum > 1e-8f).
            // Doc 09: .w carries the trace footprint's geometry clip depth in km when the
            // half-res trace is active (0 = sky footprint); ResolveClouds uses it as the
            // geometry/sky class for the upsample + 3x3 clip. Full-res keeps .w == 0.
            float reprojMeanKm = reprojWeightSum > 1e-6f ? reprojDepthSum / reprojWeightSum
                : (depthWeightSum > 1e-8f ? depthMoment / depthWeightSum : 0f);
            float aerialMeanKm = depthWeightSum > 1e-8f ? depthMoment / depthWeightSum : 0f;
            float aerialValid = depthWeightSum > 1e-8f ? 1f : 0f;
            float clipClassKm = halfRes && sceneDepthKm < 1e19f ? math.max(sceneDepthKm, 0.001f) : 0f;
            cloudRawWrite[pixel] = new float4(cloudAccum, cloudTransmittance);
            cloudRawDepthWrite[pixel] = new float4(reprojMeanKm, aerialMeanKm, aerialValid, clipClassKm);
        }

        [Kernel(8, 8, 1)]
        public void ResolveClouds(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            if (pixel.x >= (int)width || pixel.y >= (int)height) return;

            if (cloudAoDebug != 0 || cloudAerialDebug != 0) return;

            SDFWorldDTO world = worldData[0];
            float4 source = inputColor[pixel];
            // Sky pixels have no geometric normal (the SDF G-buffer leaves gba at zero);
            // hit pixels have a unit geometric normal. This mask is written by the same
            // primary dispatch as the colour, so it is always in sync with the frame.
            float3 geoNormal = depthNormals[pixel].gba;
            bool isGeometry = math.dot(geoNormal, geoNormal) > 0.01f;
            // Linear primary-hit distance in meters from the same depth map the rest of the
            // renderer uses. Sky has no opaque hit: give it an effectively infinite far
            // depth and let the cloud-shell interval bound the march instead.
            float sceneDepthM = depthNormals[pixel].r * (world.farPlane - world.nearPlane);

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

            float4 rawCT = cloudRawRead.Load(new int2(pixel.x, pixel.y));
            float4 rawDepth = cloudRawDepthRead.Load(new int2(pixel.x, pixel.y));
            float3 cloudAccum = rawCT.rgb;
            float cloudTransmittance = rawCT.a;
            float meanDepthKm = rawDepth.x;
            float aerialMeanKm = rawDepth.y;
            // Doc 08 mean-depth meta (km): 0 when the current pixel is almost clear (1 - T <= .1).
            float metaDepthKm = (1f - cloudTransmittance) > 0.1f ? meanDepthKm : 0f;

            float3 accumC = cloudAccum;
            float accumT = cloudTransmittance;
            float newSampleCount = 1f;

            if (cloudTemporalEnabled != 0)
            {
                if (historyValid != 0 && cloudsEnabled != 0 && cloudLayerCount > 0)
                {
                    // Doc 08 split: meanDepthKm is the TraceClouds raw reprojection depth
                    // (cloudRawDepthRead.x); the march accumulators live in TraceClouds now.
                    float3 camDeltaKm = camOriginKm - prevCamOriginKm;
                    float3 prevRayDir = rayDir;
                    if (cloudReprojV2 != 0 && meanDepthKm > 0f && math.dot(camDeltaKm, camDeltaKm) > 1e-12f)
                        prevRayDir = math.normalize(
                            camOriginKm + rayDir * meanDepthKm - prevCamOriginKm);
                    float prevDenom = math.dot(prevRayDir, prevCamForward);
                    if (prevDenom > 1e-3f)
                    {
                        float px = math.dot(prevRayDir, prevCamRight) / (prevDenom * prevCamScreenDist * prevAspect);
                        float py = math.dot(prevRayDir, prevCamUp) / (prevDenom * prevCamScreenDist);
                        float2 prevUv = new float2(px * 0.5f + 0.5f, py * 0.5f + 0.5f);
                        // History is the accumulated footprint of a pixel over all TAA jitter
                        // phases, so look it up in unjittered pixel space: cancel THIS frame's
                        // jitter (the same convention TaaResolveShader uses for its history).
                        prevUv -= jitter / new float2(width, height);
                        if (prevUv.x >= 0f && prevUv.x <= 1f && prevUv.y >= 0f && prevUv.y <= 1f)
                        {
                            float4 history = historyRead.SampleLevel(prevUv, 0f);
                            // Doc 08: one meta sample provides both the count (.x) and the previous
                            // frame's mean cloud depth in km (.y; 0 = no depth of record).
                            float4 histMeta = historyMetaRead.SampleLevel(prevUv, 0f);
                            float prevCount = histMeta.x * 16f;
                            float prevDepth = histMeta.y;
                            if (prevCount >= 0.5f)
                            {
                                float oldWeight = math.min(prevCount / (prevCount + 1f), cloudHistoryWeightCap);
                                float weight = oldWeight * math.saturate(historyWeight);
                                float validityScale = 1f;
                                if (cloudTemporalClip != 0)
                                {
                                    float3 cSum = new float3(0f);
                                    float3 cSq = new float3(0f);
                                    float3 cMin = new float3(1e30f);
                                    float3 cMax = new float3(-1e30f);
                                    float tSum = 0f;
                                    float tSq = 0f;
                                    float tMin = 1e30f;
                                    float tMax = -1e30f;
                                    int n = 0;
                                    for (int dy = -1; dy <= 1; dy++)
                                    {
                                        for (int dx = -1; dx <= 1; dx++)
                                        {
                                            int qx = math.clamp(pixel.x + dx, 0, (int)width - 1);
                                            int qy = math.clamp(pixel.y + dy, 0, (int)height - 1);
                                            int2 q = new int2(qx, qy);
                                            float3 nq = depthNormals[q].gba;
                                            bool qIsGeometry = math.dot(nq, nq) > 0.01f;
                                            if (qIsGeometry != isGeometry) continue;
                                            float4 raw = cloudRawRead.Load(q);
                                            cSum += raw.rgb;
                                            cSq += raw.rgb * raw.rgb;
                                            cMin = math.min(cMin, raw.rgb);
                                            cMax = math.max(cMax, raw.rgb);
                                            tSum += raw.a;
                                            tSq += raw.a * raw.a;
                                            tMin = math.min(tMin, raw.a);
                                            tMax = math.max(tMax, raw.a);
                                            n++;
                                        }
                                    }
                                    if (n >= 3)
                                    {
                                        float invN = 1f / (float)n;
                                        float3 cMean = cSum * invN;
                                        float3 cVar = cSq * invN - cMean * cMean;
                                        float3 cSigma = math.sqrt(math.max(cVar,
                                            math.max(new float3(1e-8f), cMean * cMean * 1e-6f)));
                                        float tMean = tSum * invN;
                                        float tVar = tSq * invN - tMean * tMean;
                                        float tSigma = math.sqrt(math.max(tVar, math.max(1e-8f, tMean * tMean * 1e-6f)));
                                        float3 cLo = math.max(cMin, cMean - cloudTemporalClipK * cSigma);
                                        float3 cHi = math.min(cMax, cMean + cloudTemporalClipK * cSigma);
                                        float tLo = math.max(tMin, tMean - cloudTemporalClipK * tSigma);
                                        float tHi = math.min(tMax, tMean + cloudTemporalClipK * tSigma);
                                        float3 cClip = math.min(math.max(history.rgb, cLo), cHi);
                                        float tClip = math.min(math.max(history.a, tLo), tHi);
                                        float3 cChg = math.abs(cClip - history.rgb);
                                        float3 cTol = 1e-5f * math.max(new float3(1f), math.abs(history.rgb));
                                        bool clipped = cChg.x > cTol.x || cChg.y > cTol.y || cChg.z > cTol.z
                                            || math.abs(tClip - history.a) > 1e-5f;
                                        if (clipped) validityScale = 0.5f;
                                        history = new float4(cClip, tClip);
                                    }
                                }
                                weight *= validityScale;

                                // Doc 08 mean-depth consistency gate: meta.y is the previous frame's
                                // opacity-weighted mean cloud depth (km). A mismatch means the history
                                // texel belongs to a different depth population (layer swap, silhouette,
                                // depth-clipped geometry edge), so reject it: weight 0, count 1. The gate
                                // is skipped for almost-clear current pixels (current raw T) and when no
                                // previous depth exists (meta.y == 0).
                                if (cloudTemporalDepth != 0 && prevDepth > 0f &&
                                    (1f - cloudTransmittance) > 0.1f &&
                                    math.abs(prevDepth - meanDepthKm) > cloudTemporalDepthTolerance * math.max(meanDepthKm, 0.5f))
                                {
                                    // Doc 08 fallback: weight *= scale (e.g. .25) instead of reject;
                                    // scale 0 keeps the default reject (weight 0 -> count 1).
                                    if (cloudTemporalDepthWeightScale > 0f)
                                        weight *= cloudTemporalDepthWeightScale;
                                    else
                                        weight = 0f;
                                }

                                // Cloud-only change gate (skipped when the depth gate already rejected).
                                if (weight > 0f)
                                {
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
                                }

                                accumC = math.lerp(cloudAccum, history.rgb, weight);
                                accumT = math.lerp(cloudTransmittance, history.a, weight);
                                newSampleCount = weight > 0f ? math.min(prevCount + 1f, 16f) : 1f;
                            }
                        }
                    }
                }
                historyWrite[pixel] = new float4(accumC, accumT);
                historyMetaWrite[pixel] = new float4(newSampleCount / 16f, metaDepthKm, 0f, 0f);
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
            if (cloudAerial != 0 && cloudsEnabled != 0 && rawDepth.z > 0f &&
                aerialEnabled != 0 && aerialStrength > 0f)
            {
                float tf = CloudAerialTransmittance(aerialMeanKm, world, pixel);
                if (tf < 1f)
                {
                    accumC *= tf;
                    accumT = 1f - tf * (1f - accumT);
                }
            }

            float skyScale = world.sunIntensity * world.atmosphereExposure * AtmosphereSkyCalibration;
            float3 finalColor = new float3(0f);
            if (isGeometry)
            {
                // The opaque surface is already shaded. Haze it to its own primary depth,
                // then composite the depth-clipped, depth-sorted clouds in front of it.
                // With no cloud in front accumC==0 and accumT==1: exactly the old path.
                float3 surface = ApplyAerialPerspective(source.rgb, pixel, sceneDepthM, world);
                finalColor = accumC * (world.sunColor.rgb * skyScale) + surface * accumT;
            }
            else
            {
                finalColor = (accumC + skyRadiance * accumT) * (world.sunColor.rgb * skyScale);
                float3 discDir = cloudLightLegacy != 0 ? viewDir : rayDir;
                float disc = AtmosphereLimbDarkenedSun(discDir, sunDir, world.sunDiscSize, world.sunFalloff);
                if (disc > 0f)
                {
                    finalColor += world.sunColor.rgb
                        * (world.sunIntensity * world.atmosphereExposure * 25f * disc * clearSky.a * discT);
                }
            }
            outputTexture[pixel] = new float4(finalColor, math.saturate(accumT));
        }

        [Kernel(8, 8, 1)]
        public void ResolveCloudsHalf(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            if (pixel.x >= (int)width || pixel.y >= (int)height) return;

            if (cloudAoDebug != 0 || cloudAerialDebug != 0) return;

            SDFWorldDTO world = worldData[0];
            float4 source = inputColor[pixel];
            // Sky pixels have no geometric normal (the SDF G-buffer leaves gba at zero);
            // hit pixels have a unit geometric normal. This mask is written by the same
            // primary dispatch as the colour, so it is always in sync with the frame.
            float3 geoNormal = depthNormals[pixel].gba;
            bool isGeometry = math.dot(geoNormal, geoNormal) > 0.01f;
            // Linear primary-hit distance in meters from the same depth map the rest of the
            // renderer uses. Sky has no opaque hit: give it an effectively infinite far
            // depth and let the cloud-shell interval bound the march instead.
            float sceneDepthM = depthNormals[pixel].r * (world.farPlane - world.nearPlane);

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

            float4 rawCT;
            float4 rawDepth;
            if (cloudResScale >= 0.999f)
            {
                rawCT = cloudRawRead.Load(new int2(pixel.x, pixel.y));
                rawDepth = cloudRawDepthRead.Load(new int2(pixel.x, pixel.y));
            }
            else
            {
                // Doc 09: full-res resolve reads the half-res raw targets. Four manual clamped
                // loads at the full-res pixel centre bilinearly upsample C/T and the depth
                // stats. A tap only contributes when its trace footprint was classified like
                // this pixel (geometry vs sky) so clipped geometry-footprint values do not
                // smear into sky, and full-marched sky values do not smear over geometry.
                // If no tap matches (thin silhouette), fall back to plain bilinear.
                float2 rawUv = new float2((pixel.x + 0.5f) / width, (pixel.y + 0.5f) / height);
                float2 tc = rawUv * new float2(cloudTraceWidth, cloudTraceHeight) - 0.5f;
                int2 i0 = new int2((int)math.floor(tc.x), (int)math.floor(tc.y));
                float2 f = new float2(tc.x - (float)i0.x, tc.y - (float)i0.y);
                float4 wC = new float4(0f);
                float4 wD = new float4(0f);
                float4 bC = new float4(0f);
                float4 bD = new float4(0f);
                float wSum = 0f;
                for (int ty = 0; ty < 2; ty++)
                {
                    for (int tx = 0; tx < 2; tx++)
                    {
                        int qx = math.clamp(i0.x + tx, 0, (int)cloudTraceWidth - 1);
                        int qy = math.clamp(i0.y + ty, 0, (int)cloudTraceHeight - 1);
                        int2 q = new int2(qx, qy);
                        float4 c = cloudRawRead.Load(q);
                        float4 d = cloudRawDepthRead.Load(q);
                        float bw = (tx == 0 ? 1f - f.x : f.x) * (ty == 0 ? 1f - f.y : f.y);
                        bC += c * bw;
                        bD += d * bw;
                        bool qGeo = d.w > 0f;
                        float cw = (qGeo == isGeometry) ? bw : 0f;
                        wC += c * cw;
                        wD += d * cw;
                        wSum += cw;
                    }
                }
                if (wSum > 1e-5f)
                {
                    rawCT = wC / wSum;
                    rawDepth = wD / wSum;
                }
                else
                {
                    rawCT = bC;
                    rawDepth = bD;
                }
            }
            // Doc 09: rawDepth.z is a 0/1 validity flag per trace texel, so the weighted
            // blend is a validity fraction and rawDepth.y is diluted by invalid taps.
            // Recover the valid-only weighted aerial mean (and gate AP on the fraction).
            if (rawDepth.z > 1e-6f) rawDepth.y = rawDepth.y / rawDepth.z;
            else rawDepth.y = 0f;
            float3 cloudAccum = rawCT.rgb;
            float cloudTransmittance = rawCT.a;
            float meanDepthKm = rawDepth.x;
            float aerialMeanKm = rawDepth.y;
            // Doc 08 mean-depth meta (km): 0 when the current pixel is almost clear (1 - T <= .1).
            float metaDepthKm = (1f - cloudTransmittance) > 0.1f ? meanDepthKm : 0f;

            float3 accumC = cloudAccum;
            float accumT = cloudTransmittance;
            float newSampleCount = 1f;

            if (cloudTemporalEnabled != 0)
            {
                if (historyValid != 0 && cloudsEnabled != 0 && cloudLayerCount > 0)
                {
                    // Doc 08 split: meanDepthKm is the TraceClouds raw reprojection depth
                    // (cloudRawDepthRead.x); the march accumulators live in TraceClouds now.
                    float3 camDeltaKm = camOriginKm - prevCamOriginKm;
                    float3 prevRayDir = rayDir;
                    if (cloudReprojV2 != 0 && meanDepthKm > 0f && math.dot(camDeltaKm, camDeltaKm) > 1e-12f)
                        prevRayDir = math.normalize(
                            camOriginKm + rayDir * meanDepthKm - prevCamOriginKm);
                    float prevDenom = math.dot(prevRayDir, prevCamForward);
                    if (prevDenom > 1e-3f)
                    {
                        float px = math.dot(prevRayDir, prevCamRight) / (prevDenom * prevCamScreenDist * prevAspect);
                        float py = math.dot(prevRayDir, prevCamUp) / (prevDenom * prevCamScreenDist);
                        float2 prevUv = new float2(px * 0.5f + 0.5f, py * 0.5f + 0.5f);
                        // History is the accumulated footprint of a pixel over all TAA jitter
                        // phases, so look it up in unjittered pixel space: cancel THIS frame's
                        // jitter (the same convention TaaResolveShader uses for its history).
                        prevUv -= jitter / new float2(width, height);
                        if (prevUv.x >= 0f && prevUv.x <= 1f && prevUv.y >= 0f && prevUv.y <= 1f)
                        {
                            float4 history = historyRead.SampleLevel(prevUv, 0f);
                            // Doc 08: one meta sample provides both the count (.x) and the previous
                            // frame's mean cloud depth in km (.y; 0 = no depth of record).
                            float4 histMeta = historyMetaRead.SampleLevel(prevUv, 0f);
                            float prevCount = histMeta.x * 16f;
                            float prevDepth = histMeta.y;
                            if (prevCount >= 0.5f)
                            {
                                float oldWeight = math.min(prevCount / (prevCount + 1f), cloudHistoryWeightCap);
                                float weight = oldWeight * math.saturate(historyWeight);
                                float validityScale = 1f;
                                if (cloudTemporalClip != 0)
                                {
                                    float3 cSum = new float3(0f);
                                    float3 cSq = new float3(0f);
                                    float3 cMin = new float3(1e30f);
                                    float3 cMax = new float3(-1e30f);
                                    float tSum = 0f;
                                    float tSq = 0f;
                                    float tMin = 1e30f;
                                    float tMax = -1e30f;
                                    // Doc 09: at half-res the 3x3 clip neighbourhood is the 3x3
                                    // block of half-res raw texels around this pixel's half coord;
                                    // class comes from the trace footprint's geometry clip depth.
                                    int clipCenterX = pixel.x;
                                    int clipCenterY = pixel.y;
                                    int clipMaxX = (int)width - 1;
                                    int clipMaxY = (int)height - 1;
                                    if (cloudResScale < 0.999f)
                                    {
                                        float2 hcUv = new float2((pixel.x + 0.5f) / width,
                                            (pixel.y + 0.5f) / height);
                                        clipCenterX = (int)math.floor(hcUv.x * cloudTraceWidth);
                                        clipCenterY = (int)math.floor(hcUv.y * cloudTraceHeight);
                                        clipMaxX = (int)cloudTraceWidth - 1;
                                        clipMaxY = (int)cloudTraceHeight - 1;
                                    }
                                    int n = 0;
                                    for (int dy = -1; dy <= 1; dy++)
                                    {
                                        for (int dx = -1; dx <= 1; dx++)
                                        {
                                            int qx = math.clamp(clipCenterX + dx, 0, clipMaxX);
                                            int qy = math.clamp(clipCenterY + dy, 0, clipMaxY);
                                            int2 q = new int2(qx, qy);
                                            bool qIsGeometry;
                                            if (cloudResScale < 0.999f)
                                            {
                                                qIsGeometry = cloudRawDepthRead.Load(q).w > 0f;
                                            }
                                            else
                                            {
                                                float3 nq = depthNormals[q].gba;
                                                qIsGeometry = math.dot(nq, nq) > 0.01f;
                                            }
                                            if (qIsGeometry != isGeometry) continue;
                                            float4 raw = cloudRawRead.Load(q);
                                            cSum += raw.rgb;
                                            cSq += raw.rgb * raw.rgb;
                                            cMin = math.min(cMin, raw.rgb);
                                            cMax = math.max(cMax, raw.rgb);
                                            tSum += raw.a;
                                            tSq += raw.a * raw.a;
                                            tMin = math.min(tMin, raw.a);
                                            tMax = math.max(tMax, raw.a);
                                            n++;
                                        }
                                    }
                                    if (n >= 3)
                                    {
                                        float invN = 1f / (float)n;
                                        float3 cMean = cSum * invN;
                                        float3 cVar = cSq * invN - cMean * cMean;
                                        float3 cSigma = math.sqrt(math.max(cVar,
                                            math.max(new float3(1e-8f), cMean * cMean * 1e-6f)));
                                        float tMean = tSum * invN;
                                        float tVar = tSq * invN - tMean * tMean;
                                        float tSigma = math.sqrt(math.max(tVar, math.max(1e-8f, tMean * tMean * 1e-6f)));
                                        float3 cLo = math.max(cMin, cMean - cloudTemporalClipK * cSigma);
                                        float3 cHi = math.min(cMax, cMean + cloudTemporalClipK * cSigma);
                                        float tLo = math.max(tMin, tMean - cloudTemporalClipK * tSigma);
                                        float tHi = math.min(tMax, tMean + cloudTemporalClipK * tSigma);
                                        float3 cClip = math.min(math.max(history.rgb, cLo), cHi);
                                        float tClip = math.min(math.max(history.a, tLo), tHi);
                                        float3 cChg = math.abs(cClip - history.rgb);
                                        float3 cTol = 1e-5f * math.max(new float3(1f), math.abs(history.rgb));
                                        bool clipped = cChg.x > cTol.x || cChg.y > cTol.y || cChg.z > cTol.z
                                            || math.abs(tClip - history.a) > 1e-5f;
                                        if (clipped) validityScale = 0.5f;
                                        history = new float4(cClip, tClip);
                                    }
                                }
                                weight *= validityScale;

                                // Doc 08 mean-depth consistency gate: meta.y is the previous frame's
                                // opacity-weighted mean cloud depth (km). A mismatch means the history
                                // texel belongs to a different depth population (layer swap, silhouette,
                                // depth-clipped geometry edge), so reject it: weight 0, count 1. The gate
                                // is skipped for almost-clear current pixels (current raw T) and when no
                                // previous depth exists (meta.y == 0).
                                if (cloudTemporalDepth != 0 && prevDepth > 0f &&
                                    (1f - cloudTransmittance) > 0.1f &&
                                    math.abs(prevDepth - meanDepthKm) > cloudTemporalDepthTolerance * math.max(meanDepthKm, 0.5f))
                                {
                                    // Doc 08 fallback: weight *= scale (e.g. .25) instead of reject;
                                    // scale 0 keeps the default reject (weight 0 -> count 1).
                                    if (cloudTemporalDepthWeightScale > 0f)
                                        weight *= cloudTemporalDepthWeightScale;
                                    else
                                        weight = 0f;
                                }

                                // Cloud-only change gate (skipped when the depth gate already rejected).
                                if (weight > 0f)
                                {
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
                                }

                                accumC = math.lerp(cloudAccum, history.rgb, weight);
                                accumT = math.lerp(cloudTransmittance, history.a, weight);
                                newSampleCount = weight > 0f ? math.min(prevCount + 1f, 16f) : 1f;
                            }
                        }
                    }
                }
                historyWrite[pixel] = new float4(accumC, accumT);
                historyMetaWrite[pixel] = new float4(newSampleCount / 16f, metaDepthKm, 0f, 0f);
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
            if (cloudAerial != 0 && cloudsEnabled != 0 && rawDepth.z > 1e-6f &&
                aerialEnabled != 0 && aerialStrength > 0f)
            {
                float tf = CloudAerialTransmittance(aerialMeanKm, world, pixel);
                if (tf < 1f)
                {
                    accumC *= tf;
                    accumT = 1f - tf * (1f - accumT);
                }
            }

            float skyScale = world.sunIntensity * world.atmosphereExposure * AtmosphereSkyCalibration;
            float3 finalColor = new float3(0f);
            if (isGeometry)
            {
                // The opaque surface is already shaded. Haze it to its own primary depth,
                // then composite the depth-clipped, depth-sorted clouds in front of it.
                // With no cloud in front accumC==0 and accumT==1: exactly the old path.
                float3 surface = ApplyAerialPerspective(source.rgb, pixel, sceneDepthM, world);
                finalColor = accumC * (world.sunColor.rgb * skyScale) + surface * accumT;
            }
            else
            {
                finalColor = (accumC + skyRadiance * accumT) * (world.sunColor.rgb * skyScale);
                float3 discDir = cloudLightLegacy != 0 ? viewDir : rayDir;
                float disc = AtmosphereLimbDarkenedSun(discDir, sunDir, world.sunDiscSize, world.sunFalloff);
                if (disc > 0f)
                {
                    finalColor += world.sunColor.rgb
                        * (world.sunIntensity * world.atmosphereExposure * 25f * disc * clearSky.a * discT);
                }
            }
            outputTexture[pixel] = new float4(finalColor, math.saturate(accumT));
        }
    }
}
