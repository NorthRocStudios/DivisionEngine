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
    /// Builds the four look-up tables used by the physically based procedural atmosphere:
    /// transmittance (256x64), multiple scattering (32x32), sky-view (192x108) and the
    /// 32-slice aerial-perspective volume.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is an independent C# implementation of the method in Sébastien Hillaire,
    /// "A Scalable and Production Ready Sky and Atmosphere Rendering Technique",
    /// EGSR 2020 (doi:10.1111/cgf.14050). The parameterisations follow the author's
    /// MIT-licensed UnrealEngineSkyAtmosphere reference; see THIRD_PARTY_NOTICES.md.
    /// Units in this shader are kilometres: planet-centre coordinates, radii and
    /// scattering coefficients (1/km) use the same conventions as the paper.
    /// </para>
    /// <para>
    /// All four LUTs are written as read-write textures so one shader can build them in
    /// order without separate SRV/UAV copies. DivisionCompute barriers the UAVs between
    /// dispatches, so later kernels see the completed earlier LUTs.
    /// </para>
    /// </remarks>
    [Shader]
    public struct AtmosphereLutsShader
    {
        private const float PI = 3.14159265358979f;
        private const float TAU = 6.28318530717959f;
        private const int TRANSMITTANCE_WIDTH = 256;
        private const int TRANSMITTANCE_HEIGHT = 64;
        private const int MULTI_SCATTER_SIZE = 32;
        // Doc 12: sky-view LUT dimensions are per-tier uniforms (skyViewWidth/skyViewHeight);
        // the Medium tier value is the old 512x256.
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
        private const int IRRADIANCE_WIDTH = 32;
        private const int IRRADIANCE_HEIGHT = 16;
        // Doc 12: cloud shadow-map size is the per-tier cloudShadowSize uniform (Medium: 256).

        /// <summary>Planet radius at sea level, in kilometres.</summary>
        public float bottomRadius;

        /// <summary>Radius of the top of the atmosphere, in kilometres.</summary>
        public float topRadius;

        /// <summary>Rayleigh density scale height, in kilometres.</summary>
        public float rayleighScaleHeight;

        /// <summary>Mie density scale height, in kilometres.</summary>
        public float mieScaleHeight;

        /// <summary>Mie phase asymmetry (Cornette-Shanks g).</summary>
        public float miePhaseG;

        /// <summary>Global multiplier on all scattering/extinction coefficients.</summary>
        public float densityScale;

        /// <summary>Extra multiplier for the Mie aerosol component.</summary>
        public float aerosolScale;

        /// <summary>Extra multiplier for the ozone absorber.</summary>
        public float ozoneScale;

        /// <summary>Ground albedo used by the multiple-scattering LUT.</summary>
        public float groundAlbedo;

        /// <summary>Art multiplier for the multiple-scattering LUT output.</summary>
        public float multipleScatteringScale;

        /// <summary>Camera radius from the planet centre, in kilometres (sky-view LUT).</summary>
        public float viewHeight;

        /// <summary>Cosine of the sun zenith angle at the camera (sky-view LUT).</summary>
        public float sunZenithCosAngle;

        /// <summary>Sun angular radius in radians, used to add the direct disc to the sky map.</summary>
        public float sunDiscSize;

        /// <summary>Soft edge width of the sun disc in radians.</summary>
        public float sunFalloff;

        /// <summary>Screen width, in pixels (aerial-perspective volume).</summary>
        public float width;

        /// <summary>Screen height, in pixels (aerial-perspective volume).</summary>
        public float height;

        /// <summary>Camera aspect ratio.</summary>
        public float aspect;

        /// <summary>Camera screen-plane distance.</summary>
        public float camScreenDist;

        /// <summary>Effective vertical resolution of the consuming pass for the footprint LOD.</summary>
        public float cloudLodResolution;

        // Doc 12 tier budget: footprint LOD bias multiplier and light-cone tap cap (0 = uncapped)
        // plus the per-tier sky-view LUT dimensions and cloud shadow-map size (replacing the old
        // fixed 512x256 and 256 constants). Host sets these from CloudQualityBudget every frame.
        public float cloudLodBias;
        public int cloudLightTapCap;
        public int skyViewWidth;
        public int skyViewHeight;
        public int cloudShadowSize;

        /// <summary>Camera forward axis.</summary>
        public float3 camForward;

        /// <summary>Camera right axis.</summary>
        public float3 camRight;

        /// <summary>Camera up axis.</summary>
        public float3 camUp;

        /// <summary>Camera position in planet-centred kilometres.</summary>
        public float3 planetPosKm;

        /// <summary>Direction toward the sun, world space.</summary>
        public float3 sunDir;

        /// <summary>Maximum depth represented by the aerial-perspective volume, in kilometres.</summary>
        public float aerialMaxKm;

        /// <summary>Width of the top-down cloud shadow light-depth map in kilometres (centred on the camera xz).</summary>
        public float cloudShadowWorldKm;

        // Doc 30: camera world XZ (km) for the cloud field/weather in the sky-view LUT path
        // only (set to the camera XZ before BuildSkyView and back to 0 after it).
        public float2 cloudWorldOffset;

        // Weather coverage field (doc 01), sampled once per layer ray at the layer entry.
        public float cloudWeatherStrength;
        public float cloudWeatherScaleKm;
        public float cloudWeatherWindScale;
        public float cloudWeatherStreetStretch;
        // Weather type species (doc 02): global type-blend strength, sampled with the same lookup.
        public float cloudWeatherTypeStrength;
        // Deck wisp detail (doc 28): altocumulus wisp-detail blend weight; 0 = old path.
        public float cloudDetailWisp;

        /// <summary>1 when procedural clouds are enabled.</summary>
        public int cloudsEnabled;

        /// <summary>Number of entries in the cloud layer StructuredBuffer.</summary>
        public int cloudLayerCount;

        /// <summary>Cloud animation time in seconds.</summary>
        public float cloudTime;

        /// <summary>Horizontal wind displacement per second, in kilometres at layer speed 1.</summary>
        public float2 cloudWind;

        /// <summary>Extinction coefficient at full density, per kilometre.</summary>
        public float cloudExtinction;

        /// <summary>0 low, 1 medium, 2 high — scales view-step budgets.</summary>
        public int cloudQuality;

        // Debug-only doc 03 old-formula A/B switch (DIVISION_DEBUG_LIGHT_LEGACY=1).
        public int cloudLightLegacy;

        // Debug-only doc 04 ambient-occlusion A/B switch (--cloud-ao 0|1; default on).
        public int cloudAo;
        // Debug-only doc 31 cloud-shape-v2 A/B switch (--cloud-shape-v2 on|off; default on).
        public int cloudShapeV2;
        // Debug-only doc 32B shared-layer union A/B switch (--cloud-layer-union on|off;
        // default on; only active for cloudShapeV2 != 0 with >= 2 active layers).
        public int cloudLayerUnion;

        /// <summary>1 when the camera is at/above the top of the atmosphere (orbital path).</summary>
        public int orbitalView;

        /// <summary>Sun colour and intensity used to expose the orbital sky like the ground path.</summary>
        public float3 sunColor;
        public float sunIntensity;
        public float atmosphereExposure;

        /// <summary>Transmittance LUT, RGB transmittance and A = 1.</summary>
        [ShaderResource] public RWTexture2D<float4> transmittanceLut;

        /// <summary>Multiple-scattering LUT: RGB = unit-illuminance in-scattered luminance.</summary>
        [ShaderResource] public RWTexture2D<float4> multiScatterLut;

        /// <summary>Sky-view LUT: RGB = sky radiance for unit sun illuminance.</summary>
        [ShaderResource] public RWTexture2D<float4> skyViewLut;

        /// <summary>Cloud-free counterpart of skyViewLut used by the screen-space cloud detail pass.</summary>
        [ShaderResource] public RWTexture2D<float4> clearSkyViewLut;

        /// <summary>Aerial-perspective volume: RGB = in-scatter, A = 1 - mean transmittance.</summary>
        [ShaderResource] public RWTexture3D<float4> aerialPerspectiveLut;

        /// <summary>32x16 diffuse sky irradiance LUT (E, not E/pi) integrated from the cloud-inclusive sky view.</summary>
        [ShaderResource] public RWTexture2D<float4> skyIrradianceLut;

        /// <summary>Top-down cloud light-depth map: R = sun transmittance, G = optical depth, B unused, A = 1.</summary>
        [ShaderResource] public RWTexture2D<float4> cloudShadowMap;

        /// <summary>Full-resolution orbital-space color target (planet limb, atmosphere, cloud shells).</summary>
        [ShaderResource] public RWTexture2D<float4> orbitalColor;

        /// <summary>64^3 tileable base cloud noise: R Perlin-Worley, GBA Worley octaves.</summary>
        [ShaderResource] public Texture3D<float4> cloudBaseNoise;

        /// <summary>32^3 tileable detail cloud noise: RGB higher-frequency Worley octaves.</summary>
        [ShaderResource] public Texture3D<float4> cloudDetailNoise;

        /// <summary>32^3 tileable fine wisp noise (sampled over a smaller repeating world tile).</summary>
        [ShaderResource] public Texture3D<float4> cloudWispNoise;

        /// <summary>Tileable 256^2 weather field (R = coverage, G = precip, B = type, A = max height).</summary>
        [ShaderResource] public Texture2D<float4> cloudWeatherMap;
        [ShaderResource] public Texture2D<float4> cloudCurlNoise;

        /// <summary>SRV aliases of the T/MS LUTs used only by OrbitalSky (same shader; cannot rebind a UAV field as SRV).</summary>
        [ShaderResource] public Texture2D<float4> transmittanceLutRead;
        [ShaderResource] public Texture2D<float4> multiScatterLutRead;

        /// <summary>Per-layer cloud shells. See CloudLayerDTO.</summary>
        [ShaderResource] public StructuredBuffer<CloudLayerDTO> cloudLayers;

        private static float FromUnitToSubUvs(float u, float resolution)
        {
            return (u + 0.5f / resolution) * (resolution / (resolution + 1f));
        }

        private static float FromSubUvsToUnit(float u, float resolution)
        {
            return (u - 0.5f / resolution) * (resolution / (resolution - 1f));
        }

        private static float3 RayleighCoefficients()
        {
            return new float3(0.005802f, 0.013558f, 0.033100f);
        }

        private static float3 MieScatteringCoefficients()
        {
            return new float3(0.003996f, 0.003996f, 0.003996f);
        }

        private static float3 MieExtinctionCoefficients()
        {
            return new float3(0.004440f, 0.004440f, 0.004440f);
        }

        private static float3 OzoneAbsorptionCoefficients()
        {
            return new float3(0.000650f, 0.001881f, 0.000085f);
        }

        private static float RayleighPhase(float mu)
        {
            return (3f / (16f * PI)) * (1f + mu * mu);
        }

        private static float MiePhase(float mu, float g)
        {
            float g2 = g * g;
            float denom = math.max(1f + g2 - 2f * g * mu, 1e-4f);
            return (3f / (8f * PI)) * ((1f - g2) * (1f + mu * mu))
                / ((2f + g2) * math.pow(denom, 1.5f));
        }


        /// <summary>Soft-edged limb-darkened sun disc, matching AtmosphereMath.LimbDarkenedSun.</summary>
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

        /// <summary>
        /// Reads a bilinear texel from the transmittance LUT. The LUT is a RWTexture so one
        /// shader can build all of them; sampling is a manual bilinear fetch with clamp.
        /// </summary>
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
            float4 c00 = transmittanceLut[new int2(x0, y0)];
            float4 c10 = transmittanceLut[new int2(x1, y0)];
            float4 c01 = transmittanceLut[new int2(x0, y1)];
            float4 c11 = transmittanceLut[new int2(x1, y1)];
            return math.lerp(math.lerp(c00.rgb, c10.rgb, tx), math.lerp(c01.rgb, c11.rgb, tx), ty);
        }

        /// <summary>Manual bilinear sample of the cloud-inclusive sky-view LUT (RWTexture, no sampler).</summary>
        private float3 SampleSkyViewRadiance(float3 dir)
        {
            float y = math.clamp(dir.y, -1f, 1f);
            float signY = y >= 0f ? 1f : -1f;
            float v = 0.5f - 0.5f * signY * math.sqrt(math.abs(y));
            float u = math.atan2(dir.x, dir.z) / TAU + 0.5f;
            float fx = u * skyViewWidth - 0.5f;
            float fy = v * skyViewHeight - 0.5f;
            int x0 = (int)math.floor(fx);
            int y0 = (int)math.floor(fy);
            float tx = fx - x0;
            float ty = fy - y0;
            int x1 = math.clamp(x0 + 1, 0, skyViewWidth - 1);
            int y1 = math.clamp(y0 + 1, 0, skyViewHeight - 1);
            x0 = math.clamp(x0, 0, skyViewWidth - 1);
            y0 = math.clamp(y0, 0, skyViewHeight - 1);
            float4 c00 = skyViewLut[new int2(x0, y0)];
            float4 c10 = skyViewLut[new int2(x1, y0)];
            float4 c01 = skyViewLut[new int2(x0, y1)];
            float4 c11 = skyViewLut[new int2(x1, y1)];
            return math.lerp(math.lerp(c00.rgb, c10.rgb, tx), math.lerp(c01.rgb, c11.rgb, tx), ty);
        }

        private float3 SampleMultiScatterLut(float sunCos, float altitude01)
        {
            float2 uv = new float2(math.saturate(sunCos * 0.5f + 0.5f), math.saturate(altitude01));
            uv = new float2(FromUnitToSubUvs(uv.x, MULTI_SCATTER_SIZE),
                FromUnitToSubUvs(uv.y, MULTI_SCATTER_SIZE));
            float fx = uv.x * MULTI_SCATTER_SIZE - 0.5f;
            float fy = uv.y * MULTI_SCATTER_SIZE - 0.5f;
            int x0 = (int)math.floor(fx);
            int y0 = (int)math.floor(fy);
            float tx = fx - x0;
            float ty = fy - y0;
            int x1 = math.clamp(x0 + 1, 0, MULTI_SCATTER_SIZE - 1);
            int y1 = math.clamp(y0 + 1, 0, MULTI_SCATTER_SIZE - 1);
            x0 = math.clamp(x0, 0, MULTI_SCATTER_SIZE - 1);
            y0 = math.clamp(y0, 0, MULTI_SCATTER_SIZE - 1);
            float4 c00 = multiScatterLut[new int2(x0, y0)];
            float4 c10 = multiScatterLut[new int2(x1, y0)];
            float4 c01 = multiScatterLut[new int2(x0, y1)];
            float4 c11 = multiScatterLut[new int2(x1, y1)];
            return math.lerp(math.lerp(c00.rgb, c10.rgb, tx), math.lerp(c01.rgb, c11.rgb, tx), ty);
        }

        private float3 SampleTransmittanceLutRead(float2 uv)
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
            float4 c00 = transmittanceLutRead[new int2(x0, y0)];
            float4 c10 = transmittanceLutRead[new int2(x1, y0)];
            float4 c01 = transmittanceLutRead[new int2(x0, y1)];
            float4 c11 = transmittanceLutRead[new int2(x1, y1)];
            return math.lerp(math.lerp(c00.rgb, c10.rgb, tx), math.lerp(c01.rgb, c11.rgb, tx), ty);
        }

        private float3 SampleMultiScatterLutRead(float sunCos, float altitude01)
        {
            float2 uv = new float2(math.saturate(sunCos * 0.5f + 0.5f), math.saturate(altitude01));
            uv = new float2(FromUnitToSubUvs(uv.x, MULTI_SCATTER_SIZE),
                FromUnitToSubUvs(uv.y, MULTI_SCATTER_SIZE));
            float fx = uv.x * MULTI_SCATTER_SIZE - 0.5f;
            float fy = uv.y * MULTI_SCATTER_SIZE - 0.5f;
            int x0 = (int)math.floor(fx);
            int y0 = (int)math.floor(fy);
            float tx = fx - x0;
            float ty = fy - y0;
            int x1 = math.clamp(x0 + 1, 0, MULTI_SCATTER_SIZE - 1);
            int y1 = math.clamp(y0 + 1, 0, MULTI_SCATTER_SIZE - 1);
            x0 = math.clamp(x0, 0, MULTI_SCATTER_SIZE - 1);
            y0 = math.clamp(y0, 0, MULTI_SCATTER_SIZE - 1);
            float4 c00 = multiScatterLutRead[new int2(x0, y0)];
            float4 c10 = multiScatterLutRead[new int2(x1, y0)];
            float4 c01 = multiScatterLutRead[new int2(x0, y1)];
            float4 c11 = multiScatterLutRead[new int2(x1, y1)];
            return math.lerp(math.lerp(c00.rgb, c10.rgb, tx), math.lerp(c01.rgb, c11.rgb, tx), ty);
        }

        private float3 SampleTransmittanceToSunRead(float3 planetPosition, float3 sunDirection)
        {
            float radius = math.length(planetPosition);
            float cosZenith = math.clamp(math.dot(planetPosition / math.max(radius, 1e-5f), sunDirection), -1f, 1f);
            float2 uv = TransmittanceUv(radius, cosZenith);
            return SampleTransmittanceLutRead(uv);
        }

        /// <summary>
        /// Transmittance LUT parameterisation from Bruneton 2017, as used by Hillaire 2020.
        /// viewHeight is the radius from the planet centre; returns (x_mu, x_r).
        /// </summary>
        private float2 TransmittanceUv(float radius, float cosZenith)
        {
            float H = math.sqrt(math.max(topRadius * topRadius - bottomRadius * bottomRadius, 1e-6f));
            float rho = math.sqrt(math.max(radius * radius - bottomRadius * bottomRadius, 0f));
            float discriminant = radius * radius * (cosZenith * cosZenith - 1f) + topRadius * topRadius;
            float d = math.max(0f, -radius * cosZenith + math.sqrt(math.max(discriminant, 0f)));
            float dMin = topRadius - radius;
            float dMax = rho + H;
            float xMu = (d - dMin) / math.max(dMax - dMin, 1e-6f);
            float xR = rho / H;
            return new float2(math.clamp(xMu, 0f, 1f), math.clamp(xR, 0f, 1f));
        }

        private float3 SampleTransmittanceToSun(float3 planetPosition, float3 sunDirection)
        {
            float radius = math.length(planetPosition);
            float cosZenith = math.clamp(math.dot(planetPosition / math.max(radius, 1e-5f), sunDirection), -1f, 1f);
            float2 uv = TransmittanceUv(radius, cosZenith);
            return SampleTransmittanceLut(uv);
        }

        /// <summary>
        /// Integrates one atmosphere ray. Returns in-scattered luminance for a unit sun,
        /// and reports end transmittance and the isotropic multiple-scattering factor.
        /// </summary>
        private float3 IntegrateScattered(
            float3 ro, float3 rd, float3 sunDirArg, int steps, float maxDistance,
            bool includeMultiScattering, bool anisotropicPhase, bool includeGroundBounce,
            out float3 throughputOut, out float3 multiAs1Out)
        {
            throughputOut = new float3(1f);
            multiAs1Out = new float3(0f);

            // Enter the atmosphere if the ray starts above its top boundary.
            float startRadius = math.length(ro);
            if (startRadius > topRadius)
            {
                float tEnter = RaySphereNearest(ro, rd, topRadius);
                if (tEnter < 0f) return new float3(0f);
                ro += rd * tEnter;
            }

            float tBottom = RaySphereNearest(ro, rd, bottomRadius);
            float tTop = RaySphereNearest(ro, rd, topRadius);
            if (tTop < 0f) return new float3(0f);

            float tMax = tTop;
            if (tBottom > 0f) tMax = math.min(tMax, tBottom);
            tMax = math.min(tMax, maxDistance);
            if (tMax <= 0f) return new float3(0f);

            float mu = math.dot(rd, sunDirArg);
            float phaseR = RayleighPhase(mu);
            float phaseM = MiePhase(mu, miePhaseG);
            float uniformPhase = 1f / (4f * PI);
            float3 rayleighBase = RayleighCoefficients();
            float3 mieScatterBase = MieScatteringCoefficients();
            float3 mieExtinctionBase = MieExtinctionCoefficients();
            float3 ozoneBase = OzoneAbsorptionCoefficients();

            float3 L = new float3(0f);
            float3 throughput = new float3(1f);
            float3 multiAs1 = new float3(0f);
            float dt = tMax / steps;

            for (int s = 0; s < steps; s++)
            {
                float t = tMax * (s + 0.3f) / steps;
                float3 p = ro + rd * t;
                float radius = math.length(p);
                float altitude = math.max(radius - bottomRadius, 0f);
                float dR = math.exp(-altitude / rayleighScaleHeight) * densityScale;
                float dM = math.exp(-altitude / mieScaleHeight) * densityScale * aerosolScale;
                float dO = math.saturate(1f - math.abs(altitude - 25f) / 15f) * densityScale * ozoneScale;

                float3 sRay = rayleighBase * dR;
                float3 sMie = mieScatterBase * dM;
                float3 extinction = sRay + mieExtinctionBase * dM + ozoneBase * dO;
                float3 scattering = sRay + sMie;

                float3 transSun = SampleTransmittanceToSun(p, sunDirArg);
                // Do not inflate the shadow sphere: sample points in the last few metres above
                // the ground would sit inside it, making every below-horizon ray black.
                float tEarth = RaySphereNearest(p, sunDirArg, bottomRadius);
                float earthShadow = tEarth >= 0f ? 0f : 1f;

                float3 phaseTimesScattering;
                if (anisotropicPhase)
                    phaseTimesScattering = sMie * phaseM + sRay * phaseR;
                else
                    phaseTimesScattering = scattering * uniformPhase;

                float3 S = earthShadow * transSun * phaseTimesScattering;
                if (includeMultiScattering)
                {
                    float altitude01 = (radius - bottomRadius) / math.max(topRadius - bottomRadius, 1e-4f);
                    float sunCosAtSample = math.dot(p / math.max(radius, 1e-5f), sunDirArg);
                    S += SampleMultiScatterLut(sunCosAtSample, altitude01) * scattering;
                }

                float3 sampleTrans = math.exp(-extinction * dt);
                float3 safeExtinction = math.max(extinction, new float3(1e-10f));
                L += throughput * (S - S * sampleTrans) / safeExtinction;
                multiAs1 += throughput * (scattering - scattering * sampleTrans) / safeExtinction;
                throughput *= sampleTrans;
            }

            if (includeGroundBounce && tBottom > 0f && tBottom <= tMax + 1e-4f)
            {
                float3 groundP = ro + rd * tBottom;
                float gr = math.length(groundP);
                float3 up = groundP / math.max(gr, 1e-5f);
                float3 transSun = SampleTransmittanceToSun(groundP, sunDirArg);
                float nDotL = math.saturate(math.dot(up, sunDirArg));
                L += transSun * (nDotL * groundAlbedo / PI) * throughput;
            }

            throughputOut = throughput;
            multiAs1Out = multiAs1;
            return L;
        }

        // ---------------------------------------------------------------------
        // Layered HZD-style procedural clouds (baked into the sky environment)
        // ---------------------------------------------------------------------

        private static float CloudHash(float2 p)
        {
            return math.frac(math.sin(p.x * 127.1f + p.y * 311.7f) * 43758.5453f);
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

            // From orbit the 16 km ground tile repeats visibly and grazing rays cross
            // many cells, reading as an overcast sheet: use a continental-scale shape
            // noise there. The weather field is shared: it is sampled once by the caller
            // (the old orbital-only 260 km mask is gone - one weather system).
            float noiseScale = orbitalView != 0 ? 5.5f : 1f;

            float d;
            if (layer.kind == 5)
                d = CumulonimbusDensity(layer, h, f, altitude, useDetail, footKm, noiseScale, coverageMul,
                    weatherType, typeStrength);
            else if (layer.kind == 0)
                d = CumulusDensity(layer, h, f, altitude, useDetail, footKm, noiseScale, coverageMul);
            else if (layer.kind == 4)
            {
                if (cloudShapeV2 != 0)
                    d = CirrusVolumeDensity(layer, h, f, altitude, useDetail, footKm, noiseScale, coverageMul, weatherType, typeStrength);
                else
                    d = CirrusDensity(layer, h, f, altitude, useDetail, footKm, noiseScale, coverageMul);
            }
            else
            {
                if (layer.kind == 3 && cloudShapeV2 != 0)
                    d = AltocumulusDensity(layer, h, f, altitude, useDetail, footKm, noiseScale, coverageMul, weatherType, typeStrength);
                else if (layer.kind == 1 && cloudShapeV2 != 0)
                    d = StratocumulusDensity(layer, h, f, altitude, useDetail, footKm, noiseScale, coverageMul, weatherType, typeStrength);
                else if (layer.kind == 2 && cloudShapeV2 != 0)
                    d = StratusDensity(layer, h, f, altitude, useDetail, footKm, noiseScale, coverageMul, weatherType, typeStrength);
                else
                    d = DeckDensity(layer, h, f, altitude, useDetail, footKm, noiseScale, coverageMul, weatherType, typeStrength);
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
            float earthShadow = RaySphereNearest(p, sunDir, bottomRadius) >= 0f ? 0f : 1f;
            return (orbitalView != 0 ? SampleTransmittanceToSunRead(p, sunDir) : SampleTransmittanceToSun(p, sunDir)) * earthShadow;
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
            float cosSunView, float3 skyRadiance, float viewJitter, float lightJitter, out float layerTransmittance,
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
            // Doc 30: horizon fade only from below the layer (same gate as SkyDetailShader).
            float camAlt = viewHeight - bottomRadius;
            float insideWeight = CloudGenera.InsideCloudWeight(camAlt, layer.baseAltitude, layer.thickness);
            float horizonBlend = orbitalView != 0 ? 1f : math.saturate(
                (camAlt - (layer.baseAltitude - CloudGenera.INSIDE_CLOUD_ALTITUDE_BLEND_KM)) /
                CloudGenera.INSIDE_CLOUD_ALTITUDE_BLEND_KM);
            float belowHorizonFade = cloudLightLegacy != 0
                ? math.smoothstep(0.01f, 0.10f, rd.y)
                : CloudGenera.CloudHorizonFade(layer.kind, rd.y);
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
            float t = tStart + stepLen * viewJitter;

            float3 accum = new float3(0f);
            float trans = 1f;
            // Doc 04 diagnostic map accumulators; this shader discards them (the map is
            // only written by SkyDetailShader) but keeps the IntegrateCloudLayer signature
            // parallel to the screen-space pass.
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
                        float earthShadow = RaySphereNearest(p, sunDir, bottomRadius) >= 0f ? 0f : 1f;
                        float3 sunTrans = orbitalView != 0
                            ? SampleTransmittanceToSunRead(p, sunDir) * earthShadow
                            : SampleTransmittanceToSun(p, sunDir) * earthShadow;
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
                        dbgW += sampleW;
                        dbgF += sampleW * f;
                        dbgAo += sampleW * ao;
                        dbgD += sampleW * math.saturate(dens / math.max(layer.density, 1e-3f));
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
        /// <summary>
        /// Composites all active layers in near-to-far order by opacity-weighted cloud
        /// distance. Used by both sky-view paths so layer slot order does not decide depth
        /// order when kinds overlap. The main sky detail pass has its own scene-depth-clipped
        /// copy of this ordering.
        /// </summary>
        private float3 CompositeCloudLayers(float3 ro, float3 rd, float3 sunDir,
            float3 skyRadiance, float viewJitter, float lightJitter, out float totalTransmittance)
        {
            float cosSunView = math.dot(rd, sunDir);
            // Doc 32B: shared-layer union march (LUT has no scene depth: sentinel 1e20).
            // Both BuildSkyView and OrbitalSky call this, so reflections get the same order.
            bool unionOn = cloudShapeV2 != 0 && cloudLayerUnion != 0 && cloudLayerCount > 1;
            if (unionOn && CountActiveCloudLayers(ro, rd, 1e20f, orbitalView) >= 2)
            {
                float uDW;
                float uDM;
                float uRW;
                float uRD;
                float uBW;
                float uBF;
                float uBA;
                float uBD;
                float uTrans;
                float3 uColor = IntegrateCloudLayerUnion(ro, rd, sunDir, cosSunView, skyRadiance,
                    viewJitter, lightJitter, 1e20f, orbitalView, out uTrans, out uDW, out uDM,
                    out uRW, out uRD, out uBW, out uBF, out uBA, out uBD);
                totalTransmittance = uTrans;
                return uColor;
            }
            float4 layer0CT = new float4(0f, 0f, 0f, 1f);
            float4 layer1CT = new float4(0f, 0f, 0f, 1f);
            float4 layer2CT = new float4(0f, 0f, 0f, 1f);
            float4 layer3CT = new float4(0f, 0f, 0f, 1f);
            float4 layer0Depth = new float4(1e20f, 0f, 0f, 0f);
            float4 layer1Depth = new float4(1e20f, 0f, 0f, 0f);
            float4 layer2Depth = new float4(1e20f, 0f, 0f, 0f);
            float4 layer3Depth = new float4(1e20f, 0f, 0f, 0f);
            for (int li = 0; li < cloudLayerCount; li++)
            {
                CloudLayerDTO layer = cloudLayers[li];
                float layerTrans;
                float layerF;
                float layerAo;
                float layerDens;
                float layerDepth;
                float3 layerColor = IntegrateCloudLayer(layer, ro, rd, sunDir, cosSunView,
                    skyRadiance, viewJitter, lightJitter, out layerTrans,
                    out layerF, out layerAo, out layerDens, out layerDepth);
                float4 layerCT = new float4(layerColor.r, layerColor.g, layerColor.b, layerTrans);
                if (li == 0) { layer0CT = layerCT; layer0Depth.x = layerDepth; }
                else if (li == 1) { layer1CT = layerCT; layer1Depth.x = layerDepth; }
                else if (li == 2) { layer2CT = layerCT; layer2Depth.x = layerDepth; }
                else if (li == 3) { layer3CT = layerCT; layer3Depth.x = layerDepth; }
            }
            float4 layerSortKey = new float4(
                (1f - layer0CT.w) > 1e-5f ? layer0Depth.x : 1e20f,
                (1f - layer1CT.w) > 1e-5f ? layer1Depth.x : 1e20f,
                (1f - layer2CT.w) > 1e-5f ? layer2Depth.x : 1e20f,
                (1f - layer3CT.w) > 1e-5f ? layer3Depth.x : 1e20f);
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
                if (pick == 1) { chosenCT = layer1CT; layerSortKey.y = 1e20f; }
                else if (pick == 2) { chosenCT = layer2CT; layerSortKey.z = 1e20f; }
                else if (pick == 3) { chosenCT = layer3CT; layerSortKey.w = 1e20f; }
                else { layerSortKey.x = 1e20f; }
                sortedColor += sortedTrans * chosenCT.rgb;
                sortedTrans *= chosenCT.w;
                if (sortedTrans < 0.02f) break;
            }
            totalTransmittance = sortedTrans;
            return sortedColor;
        }

        /// <summary>Builds the 256x64 transmittance LUT.</summary>
        [Kernel(8, 8, 1)]
        public void BuildTransmittance(uint3 id)
        {
            if (id.x >= TRANSMITTANCE_WIDTH || id.y >= TRANSMITTANCE_HEIGHT) return;
            float2 uv = new float2((id.x + 0.5f) / TRANSMITTANCE_WIDTH,
                (id.y + 0.5f) / TRANSMITTANCE_HEIGHT);

            float xMu = uv.x;
            float xR = uv.y;
            float H = math.sqrt(math.max(topRadius * topRadius - bottomRadius * bottomRadius, 1e-6f));
            float rho = H * xR;
            float viewRadius = math.sqrt(rho * rho + bottomRadius * bottomRadius);
            float dMin = topRadius - viewRadius;
            float dMax = rho + H;
            float d = dMin + xMu * (dMax - dMin);
            float cosZenith = d <= 0f ? 1f : (H * H - rho * rho - d * d) / (2f * viewRadius * d);
            cosZenith = math.clamp(cosZenith, -1f, 1f);

            float3 ro = new float3(0f, 0f, viewRadius);
            float3 rd = new float3(math.sqrt(math.max(1f - cosZenith * cosZenith, 0f)), 0f, cosZenith);

            float tBottom = RaySphereNearest(ro, rd, bottomRadius);
            float tTop = RaySphereNearest(ro, rd, topRadius);
            float tMax = tTop;
            if (tBottom > 0f) tMax = math.min(tMax, tBottom);
            if (tMax < 0f) tMax = 0f;

            float3 rayleighBase = RayleighCoefficients();
            float3 mieExtinctionBase = MieExtinctionCoefficients();
            float3 ozoneBase = OzoneAbsorptionCoefficients();
            float3 opticalDepth = new float3(0f);
            int steps = 40;
            float dt = tMax / steps;
            for (int s = 0; s < steps; s++)
            {
                float3 p = ro + rd * (tMax * (s + 0.3f) / steps);
                float altitude = math.max(math.length(p) - bottomRadius, 0f);
                float dR = math.exp(-altitude / rayleighScaleHeight) * densityScale;
                float dM = math.exp(-altitude / mieScaleHeight) * densityScale * aerosolScale;
                float dO = math.saturate(1f - math.abs(altitude - 25f) / 15f) * densityScale * ozoneScale;
                opticalDepth += (rayleighBase * dR + mieExtinctionBase * dM + ozoneBase * dO) * dt;
            }

            float3 transmittance = math.exp(-opticalDepth);
            transmittanceLut[id.xy] = new float4(transmittance, 1f);
        }

        /// <summary>Builds the 32x32 multiple-scattering LUT (one thread per texel).</summary>
        [Kernel(8, 8, 1)]
        public void BuildMultipleScattering(uint3 id)
        {
            if (id.x >= MULTI_SCATTER_SIZE || id.y >= MULTI_SCATTER_SIZE) return;
            float2 uv = new float2((id.x + 0.5f) / MULTI_SCATTER_SIZE,
                (id.y + 0.5f) / MULTI_SCATTER_SIZE);
            float u = FromSubUvsToUnit(uv.x, MULTI_SCATTER_SIZE);
            float v = FromSubUvsToUnit(uv.y, MULTI_SCATTER_SIZE);
            float cosSunZenith = math.clamp(u * 2f - 1f, -1f, 1f);
            float sinSunZenith = math.sqrt(math.max(1f - cosSunZenith * cosSunZenith, 0f));
            float3 sunDirLocal = new float3(sinSunZenith, 0f, cosSunZenith);

            float altitude = bottomRadius + math.saturate(v + 0.01f) * (topRadius - bottomRadius - 0.01f);
            float3 ro = new float3(0f, 0f, altitude);

            float3 sumL = new float3(0f);
            float3 sumMs = new float3(0f);
            int directionCount = 64;
            for (int d = 0; d < directionCount; d++)
            {
                int i = d & 7;
                int j = d >> 3;
                float randA = (i + 0.5f) / 8f;
                float randB = (j + 0.5f) / 8f;
                float theta = TAU * randA;
                float phi = math.acos(1f - 2f * randB);
                float sinPhi = math.sin(phi);
                float cosPhi = math.cos(phi);
                float3 dir = new float3(math.cos(theta) * sinPhi, math.sin(theta) * sinPhi, cosPhi);

                float3 throughput;
                float3 multiAs1;
                float3 L = IntegrateScattered(ro, dir, sunDirLocal, 20, 1e9f,
                    false, false, true, out throughput, out multiAs1);
                sumL += L;
                sumMs += multiAs1;
            }

            float3 fms = math.clamp(sumMs / 64f, new float3(0f), new float3(0.999f));
            float3 secondOrder = sumL / 64f;
            float3 multiScattered = secondOrder / (new float3(1f) - fms);
            multiScatterLut[id.xy] = new float4(multiScattered * multipleScatteringScale, 1f);
        }

        /// <summary>
        /// Builds the 512x256 equirectangular sky environment for the active camera altitude
        /// and composites the layered procedural clouds over the clear sky. Rows are
        /// non-linearly compressed toward the horizon; x wraps around world +Y. Alpha is
        /// the scalar sun transmittance times cloud transmittance, used for the per-pixel
        /// sun disc in SDFShader3D.
        /// </summary>
        [Kernel(8, 8, 1)]
        public void BuildSkyView(uint3 id)
        {
            if (id.x >= skyViewWidth || id.y >= skyViewHeight) return;
            float2 uv = new float2((id.x + 0.5f) / skyViewWidth,
                (id.y + 0.5f) / skyViewHeight);

            // v=0 is the zenith, v=0.5 the horizon and v=1 the nadir. Rows below the
            // horizon reuse the horizon direction so the terrain-free sky edge stays a
            // readable horizon haze instead of turning into a hard black/ground band.
            float y = 1f - 2f * uv.y;
            if (y < 0f) y = 0f;
            float elevation = y * y;
            float horizontal = math.sqrt(math.max(1f - elevation * elevation, 0f));
            float azimuth = (uv.x - 0.5f) * TAU;
            float3 viewDirLocal = new float3(math.sin(azimuth) * horizontal,
                elevation, math.cos(azimuth) * horizontal);

            float3 sunDirection = math.normalize(sunDir + new float3(1e-6f, 1e-6f, 1e-6f));
            float3 ro = new float3(0f, viewHeight, 0f);
            float3 throughput;
            float3 multiAs1;
            float3 skyRadiance = IntegrateScattered(ro, viewDirLocal, sunDirection, 30, 1e9f,
                true, true, false, out throughput, out multiAs1);

            float3 sunTrans = SampleTransmittanceToSun(ro, sunDirection);
            float sunTransmittance = (sunTrans.x + sunTrans.y + sunTrans.z) / 3f;
            clearSkyViewLut[id.xy] = new float4(skyRadiance, sunTransmittance);

            float3 composite = skyRadiance;
            float totalTransmittance = 1f;
            if (cloudsEnabled != 0 && cloudLayerCount > 0)
            {
                float viewJitter = CloudHash(new float2(id.x * 0.731f, id.y * 0.923f));
                float lightJitter = CloudHash(new float2(id.x * 0.337f + 17.3f, id.y * 0.719f + 4.1f));
                float cloudTransmittance;
                float3 cloudAccum = CompositeCloudLayers(ro, viewDirLocal, sunDirection, skyRadiance,
                    viewJitter, lightJitter, out cloudTransmittance);
                composite = cloudAccum + skyRadiance * cloudTransmittance;
                totalTransmittance = cloudTransmittance;
            }

            skyViewLut[id.xy] = new float4(composite, sunTransmittance * totalTransmittance);
        }

        /// <summary>Builds the 32x32x32 camera-frustum aerial-perspective volume.</summary>
        [Kernel(8, 8, 1)]
        public void BuildAerialPerspective(uint3 id)
        {
            if (id.x >= AERIAL_SIZE || id.y >= AERIAL_SIZE || id.z >= AERIAL_SIZE) return;
            float2 ndc = (new float2(id.x + 0.5f, id.y + 0.5f) / AERIAL_SIZE) * 2f - new float2(1f);
            float3 dir = math.normalize(camForward
                + camRight * (ndc.x * aspect * camScreenDist)
                + camUp * (ndc.y * camScreenDist));

            float slice01 = (id.z + 0.5f) / AERIAL_SIZE;
            float tMaxKm = aerialMaxKm * slice01 * slice01;
            int steps = math.clamp((int)((id.z + 1) * 2), 1, 64);

            float3 throughput;
            float3 multiAs1;
            float3 L = IntegrateScattered(planetPosKm, dir, sunDir, steps, tMaxKm,
                true, true, false, out throughput, out multiAs1);
            float meanTransmittance = (throughput.x + throughput.y + throughput.z) / 3f;
            float opacity = 1f - math.saturate(meanTransmittance);
            aerialPerspectiveLut[new int3((int)id.x, (int)id.y, (int)id.z)] = new float4(L, opacity);
        }

        /// <summary>
        /// Solar optical depth through every cloud shell for a top-down shadow-map texel. The
        /// reference plane is world y=0 (planet radius bottomRadius); the SDF sampler projects
        /// each hit point along the sun direction onto the same plane before looking up uv.
        /// </summary>
        private float CloudShadowLayerTau(CloudLayerDTO layer, float3 origin, float3 sunDir)
        {
            if (layer.enabled == 0 || layer.thickness <= 0f || layer.coverage <= 0f) return 0f;
            float rBottom = bottomRadius + layer.baseAltitude;
            float rTop = rBottom + layer.thickness;
            float2 topRange = CloudGenera.CloudSphereRange(origin, sunDir, rTop);
            if (topRange.y <= 0f) return 0f;
            float2 bottomRange = CloudGenera.CloudSphereRange(origin, sunDir, rBottom);
            float tStart = math.max(topRange.x, 0f);
            float tEnd = topRange.y;
            if (bottomRange.y > 0f)
            {
                if (bottomRange.x > tStart) tEnd = math.min(tEnd, bottomRange.x);
                if (tStart > bottomRange.x && tStart < bottomRange.y) tStart = bottomRange.y;
            }
            if (tEnd <= tStart) return 0f;
            tStart = math.max(tStart, 0f);
            tEnd = math.min(tEnd, 120f);
            // Same shared weather field, sampled at this sun-ray's entry point.
            float3 weatherEntry = origin + sunDir * tStart;
            float weatherType;
            float typeStrength;
            float weatherMul = CloudWeatherSample(weatherEntry.xz, layer.weatherInfluence,
                out weatherType, out typeStrength);
            int steps = cloudQuality >= 2 ? 10 : (cloudQuality >= 1 ? 8 : 5);
            float stepLen = (tEnd - tStart) / steps;
            float tau = 0f;
            for (int i = 0; i < steps; i++)
            {
                float t = tStart + stepLen * (i + 0.5f);
                float d = CloudDensityAt(layer, origin + sunDir * t, false, 0f, stepLen, weatherMul, weatherType, typeStrength);
                tau += d * cloudExtinction * stepLen;
            }
            return tau;
        }

        /// <summary>Builds the 32x16 diffuse sky irradiance LUT from the final cloud-inclusive sky view.</summary>
        [Kernel(8, 8, 1)]
        public void BuildSkyIrradiance(uint3 id)
        {
            if (id.x >= IRRADIANCE_WIDTH || id.y >= IRRADIANCE_HEIGHT) return;
            float2 uv = new float2((id.x + 0.5f) / IRRADIANCE_WIDTH, (id.y + 0.5f) / IRRADIANCE_HEIGHT);
            float y = 1f - 2f * uv.y;
            float elevation = y >= 0f ? y * y : -y * y;
            float horiz = math.sqrt(math.max(1f - elevation * elevation, 0f));
            float az = (uv.x - 0.5f) * TAU;
            float3 n = math.normalize(new float3(math.sin(az) * horiz, elevation, math.cos(az) * horiz));

            float3 upRef = math.abs(n.y) < 0.99f ? new float3(0f, 1f, 0f) : new float3(1f, 0f, 0f);
            float3 tangent = math.normalize(math.cross(upRef, n));
            float3 bitangent = math.cross(n, tangent);

            float3 sum = new float3(0f);
            int sampleCount = 64;
            for (int i = 0; i < sampleCount; i++)
            {
                float u = ((i & 7) + 0.5f) / 8f;
                float v = ((i >> 3) + 0.5f) / 8f;
                float r = math.sqrt(v);
                float phi = TAU * u;
                float3 local = new float3(math.cos(phi) * r, math.sin(phi) * r, math.sqrt(math.max(1f - v, 0f)));
                float3 dir = tangent * local.x + bitangent * local.y + n * local.z;
                sum += SampleSkyViewRadiance(dir);
            }
            // cosine-weighted hemisphere integral: integral(L cos) = pi * average(L).
            skyIrradianceLut[id.xy] = new float4(sum * (PI / sampleCount), 1f);
        }

        /// <summary>Builds the 256x256 top-down cloud light-depth map centred on the camera xz.</summary>
        [Kernel(8, 8, 1)]
        public void BuildCloudShadowMap(uint3 id)
        {
            if (id.x >= cloudShadowSize || id.y >= cloudShadowSize) return;
            float2 uv = new float2((id.x + 0.5f) / cloudShadowSize, (id.y + 0.5f) / cloudShadowSize);
            float worldSize = math.max(cloudShadowWorldKm, 0.1f);
            float3 center = new float3(planetPosKm.x, bottomRadius, planetPosKm.z);
            float3 origin = center + new float3((uv.x - 0.5f) * worldSize, 0f, (uv.y - 0.5f) * worldSize);
            float3 sun = math.normalize(sunDir);
            float tau = 0f;
            if (cloudsEnabled != 0 && cloudLayerCount > 0 && sun.y > 0.005f)
            {
                for (int li = 0; li < cloudLayerCount; li++)
                    tau += CloudShadowLayerTau(cloudLayers[li], origin, sun);
            }
            float trans = math.exp(-tau);
            cloudShadowMap[id.xy] = new float4(trans, tau, 0f, 1f);
        }

        /// <summary>
        /// True orbital-space view: per-pixel planet limb + atmosphere march from the actual
        /// planet-centred camera, then the same spherical cloud shells. Uses samples clustered
        /// around the ray's closest approach to the planet (uniform steps are useless at 400 km:
        /// a grazing chord is ~4,600 km against an 8 km Rayleigh scale height). No terrain.
        /// </summary>
        [Kernel(8, 8, 1)]
        public void OrbitalSky(uint3 id)
        {
            if (id.x >= (uint)width || id.y >= (uint)height) return;
            float2 ndc = (new float2(id.x + 0.5f, id.y + 0.5f) / new float2(width, height)) * 2f - new float2(1f);
            float3 rd = math.normalize(camForward + camRight * (ndc.x * aspect * camScreenDist)
                + camUp * (ndc.y * camScreenDist));
            float3 ro = planetPosKm;
            float3 sun = math.normalize(sunDir + new float3(1e-7f, 1e-7f, 1e-7f));
            float3 L = new float3(0f);
            float3 throughput = new float3(1f);

            // Planet visibility and atmosphere span.
            float2 topRange = CloudGenera.CloudSphereRange(ro, rd, topRadius);
            float tBot = RaySphereNearest(ro, rd, bottomRadius);
            float tEntry = math.max(topRange.x, 0f);
            float tExit = topRange.y;
            bool atmosphereHit = tExit > tEntry && tExit > 0f;
            bool groundHit = atmosphereHit && tBot > tEntry && tBot < tExit;
            if (atmosphereHit)
            {
                float tMax = groundHit ? tBot : tExit;
                float tC = math.clamp(-math.dot(ro, rd), tEntry, tMax);
                const int RADIAL_STEPS = 48;
                float jitter = CloudHash(new float2(id.x * 0.5417f + 11.3f, id.y * 0.9133f + 3.7f));
                float tPrev = tEntry;
                for (int s = 0; s < RADIAL_STEPS; s++)
                {
                    float u = (s + jitter) / RADIAL_STEPS;
                    float t = u < 0.5f
                        ? tEntry + (tC - tEntry) * (1f - (1f - 2f * u) * (1f - 2f * u))
                        : tC + (tMax - tC) * ((2f * u - 1f) * (2f * u - 1f));
                    float dt = t - tPrev;
                    tPrev = t;
                    if (dt <= 0f) continue;
                    float3 p = ro + rd * t;
                    float radius = math.length(p);
                    float altitude = math.max(radius - bottomRadius, 0f);
                    float dR = math.exp(-altitude / rayleighScaleHeight) * densityScale;
                    float dM = math.exp(-altitude / mieScaleHeight) * densityScale * aerosolScale;
                    float dO = math.saturate(1f - math.abs(altitude - 25f) / 15f) * densityScale * ozoneScale;
                    float3 sRay = RayleighCoefficients() * dR;
                    float3 sMie = MieScatteringCoefficients() * dM;
                    float3 extinction = sRay + MieExtinctionCoefficients() * dM + OzoneAbsorptionCoefficients() * dO;
                    float3 scattering = sRay + sMie;
                    float3 transSun = SampleTransmittanceToSunRead(p, sun);
                    float earthShadow = RaySphereNearest(p, sun, bottomRadius) >= 0f ? 0f : 1f;
                    float mu = math.dot(rd, sun);
                    float3 phaseTimesScattering = sMie * MiePhase(mu, miePhaseG) + sRay * RayleighPhase(mu);
                    float3 S = earthShadow * transSun * phaseTimesScattering;
                    float altitude01 = (radius - bottomRadius) / math.max(topRadius - bottomRadius, 1e-4f);
                    float sunCosAtSample = math.dot(p / math.max(radius, 1e-5f), sun);
                    S += SampleMultiScatterLutRead(sunCosAtSample, altitude01) * scattering;
                    float3 sampleTrans = math.exp(-extinction * dt);
                    float3 safeExtinction = math.max(extinction, new float3(1e-10f));
                    L += throughput * (S - S * sampleTrans) / safeExtinction;
                    throughput *= sampleTrans;
                    if (throughput.x + throughput.y + throughput.z < 0.003f) break;
                }
                if (groundHit)
                {
                    float3 groundP = ro + rd * tBot;
                    float gr = math.length(groundP);
                    float3 up = groundP / math.max(gr, 1e-5f);
                    float3 transSun = SampleTransmittanceToSunRead(groundP, sun);
                    float nDotL = math.saturate(math.dot(up, sun));
                    L += throughput * transSun * (nDotL * groundAlbedo / PI);
                }
            }

            float3 composite = L;
            float cloudTransmittance = 1f;
            if (cloudsEnabled != 0 && cloudLayerCount > 0)
            {
                float vj = CloudHash(new float2(id.x * 0.731f, id.y * 0.923f));
                float lj = CloudHash(new float2(id.x * 0.337f + 17.3f, id.y * 0.719f + 4.1f));
                float3 cloudAccum = CompositeCloudLayers(ro, rd, sun, L, vj, lj,
                    out cloudTransmittance);
                composite = cloudAccum + L * cloudTransmittance;
            }

            float3 skyScale = sunColor * (sunIntensity * atmosphereExposure * 0.12f);
            float3 color = composite * skyScale;
            float sunBlocked = RaySphereNearest(ro, sun, bottomRadius) >= 0f ? 0f : 1f;
            float disc = AtmosphereLimbDarkenedSun(rd, sun, sunDiscSize, sunFalloff);
            if (disc > 0f)
                color += sunColor * (sunIntensity * atmosphereExposure * 25f * disc * sunBlocked * cloudTransmittance);

            orbitalColor[id.xy] = new float4(color, 1f);
        }

    }
}
