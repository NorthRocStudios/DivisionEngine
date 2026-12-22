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
        private const int SKY_VIEW_WIDTH = 512;
        private const int SKY_VIEW_HEIGHT = 256;
        private const int CLOUD_BASE_SIZE = 64;
        private const int CLOUD_DETAIL_SIZE = 32;
        private const int CLOUD_WISP_SIZE = 32;
        private const int CLOUD_CACHE_X = 96;
        private const int CLOUD_CACHE_Z = 96;
        private const int CLOUD_CACHE_Y = 24;
        private const float CLOUD_CACHE_WORLD_KM = 48f;
        private const float CLOUD_CACHE_HEIGHT_KM = 12f;
        private const int AERIAL_SIZE = 32;
        private const int IRRADIANCE_WIDTH = 32;
        private const int IRRADIANCE_HEIGHT = 16;
        private const int CLOUD_SHADOW_SIZE = 256;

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

        /// <summary>Optional baked per-layer density cache: R/G/B/A = layers 0..3 full density.</summary>
        [ShaderResource] public RWTexture3D<float4> cloudDensityCache;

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
            float fx = u * SKY_VIEW_WIDTH - 0.5f;
            float fy = v * SKY_VIEW_HEIGHT - 0.5f;
            int x0 = (int)math.floor(fx);
            int y0 = (int)math.floor(fy);
            float tx = fx - x0;
            float ty = fy - y0;
            int x1 = math.clamp(x0 + 1, 0, SKY_VIEW_WIDTH - 1);
            int y1 = math.clamp(y0 + 1, 0, SKY_VIEW_HEIGHT - 1);
            x0 = math.clamp(x0, 0, SKY_VIEW_WIDTH - 1);
            y0 = math.clamp(y0, 0, SKY_VIEW_HEIGHT - 1);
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

            // From orbit the 16 km ground tile repeats visibly and grazing rays cross
            // many cells, reading as an overcast sheet. Use a continental-scale noise
            // sample and a low-frequency weather mask there (the only orbital hooks left
            // in the shared density policy; they are parameters of the family wrappers).
            float noiseScale = orbitalView != 0 ? 5.5f : 1f;
            float coverageMul = 1f;
            if (orbitalView != 0)
            {
                float3 seedOffset = new float3(layer.seed * 13.17f, layer.seed * 5.21f, layer.seed * 7.63f);
                float4 weather = SampleCloudBase((pos + seedOffset * 0.37f) / 260f
                    + new float3(0.13f, 0.27f, 0.41f));
                float wl = 0.60f * weather.r + 0.25f * weather.g + 0.15f * weather.b;
                coverageMul = (0.25f + 0.9f * math.saturate(wl * 1.2f)) * 0.9f;
            }

            if (layer.kind == 0)
                return CumulusDensity(layer, h, f, altitude, useDetail, footKm, noiseScale, coverageMul);
            if (layer.kind == 4)
                return CirrusDensity(layer, h, f, altitude, useDetail, footKm, noiseScale, coverageMul);
            return DeckDensity(layer, h, f, altitude, useDetail, footKm, noiseScale, coverageMul);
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
            float cosSunView, float3 skyRadiance, float viewJitter, float lightJitter, out float layerTransmittance)
        {
            layerTransmittance = 1f;
            if (layer.enabled == 0 || layer.thickness <= 0f || layer.coverage <= 0f) return new float3(0f);

            // Fade clouds out through the last few degrees above the horizon. Grazing rays
            // cut a huge span of the shell and the coarse march aliases into a blocky band there.
            float horizonFade = orbitalView != 0 ? 1f : math.smoothstep(0.01f, 0.10f, rd.y);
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
                    float dens = CloudDensityAt(layer, p, true, t, stepLen);
                    if (dens > 0.004f)
                    {
                        float sigma = dens * cloudExtinction;
                        float lightTau = taps > 0 ? CloudLightTau(layer, p, sunDir, lightJitter) : 0f;
                        float earthShadow = RaySphereNearest(p, sunDir, bottomRadius) >= 0f ? 0f : 1f;
                        float3 sunTrans = orbitalView != 0
                            ? SampleTransmittanceToSunRead(p, sunDir) * earthShadow
                            : SampleTransmittanceToSun(p, sunDir) * earthShadow;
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
            if (id.x >= SKY_VIEW_WIDTH || id.y >= SKY_VIEW_HEIGHT) return;
            float2 uv = new float2((id.x + 0.5f) / SKY_VIEW_WIDTH,
                (id.y + 0.5f) / SKY_VIEW_HEIGHT);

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
                float cosSunView = math.dot(viewDirLocal, sunDirection);
                float3 cloudAccum = new float3(0f);
                float cloudTransmittance = 1f;
                for (int li = 0; li < cloudLayerCount; li++)
                {
                    CloudLayerDTO layer = cloudLayers[li];
                    float layerTrans;
                    float3 layerColor = IntegrateCloudLayer(layer, ro, viewDirLocal, sunDirection,
                        cosSunView, skyRadiance, viewJitter, lightJitter, out layerTrans);
                    cloudAccum += cloudTransmittance * layerColor;
                    cloudTransmittance *= layerTrans;
                    if (cloudTransmittance < 0.02f) break;
                }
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
            int steps = cloudQuality >= 2 ? 10 : (cloudQuality >= 1 ? 8 : 5);
            float stepLen = (tEnd - tStart) / steps;
            float tau = 0f;
            for (int i = 0; i < steps; i++)
            {
                float t = tStart + stepLen * (i + 0.5f);
                float d = CloudDensityAt(layer, origin + sunDir * t, false, 0f, stepLen);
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
            if (id.x >= CLOUD_SHADOW_SIZE || id.y >= CLOUD_SHADOW_SIZE) return;
            float2 uv = new float2((id.x + 0.5f) / CLOUD_SHADOW_SIZE, (id.y + 0.5f) / CLOUD_SHADOW_SIZE);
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
                float cosSunView = math.dot(rd, sun);
                float3 cloudAccum = new float3(0f);
                for (int li = 0; li < cloudLayerCount; li++)
                {
                    CloudLayerDTO layer = cloudLayers[li];
                    float layerTrans;
                    float3 layerColor = IntegrateCloudLayer(layer, ro, rd, sun, cosSunView, L, vj, lj, out layerTrans);
                    cloudAccum += cloudTransmittance * layerColor;
                    cloudTransmittance *= layerTrans;
                    if (cloudTransmittance < 0.02f) break;
                }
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
        /// <summary>
        /// Bakes the optional local 96x96x24 cloud density cache: 48x48 km centred on the
        /// camera xz, 0-12 km altitude. Each RGBA channel is one cloud layer's full
        /// (shape + detail + wisp) density. Rebuilt only when the layer stack or camera
        /// region changes; the screen-space march can then replace up to three 24-load
        /// procedural density lookups with one 8-load cached trilinear sample.
        /// </summary>
        [Kernel(8, 8, 1)]
        public void BakeCloudDensityCache(uint3 id)
        {
            if (id.x >= CLOUD_CACHE_X || id.y >= CLOUD_CACHE_Z || id.z >= CLOUD_CACHE_Y) return;
            float3 center = new float3(planetPosKm.x, bottomRadius, planetPosKm.z);
            float3 p = center + new float3(
                ((id.x + 0.5f) / CLOUD_CACHE_X - 0.5f) * CLOUD_CACHE_WORLD_KM, 0f,
                ((id.y + 0.5f) / CLOUD_CACHE_Z - 0.5f) * CLOUD_CACHE_WORLD_KM);
            p.y += (id.z + 0.5f) / CLOUD_CACHE_Y * CLOUD_CACHE_HEIGHT_KM;
            float viewDistance = math.length(new float2(p.x - center.x, p.z - center.z));
            // One cache voxel is 0.5 km: floor the footprint to it (stepLen = 0.5 / 0.35).
            float cacheStepLen = 0.5f / CloudGenera.STEP_FOOTPRINT;
            float4 d = new float4(0f, 0f, 0f, 0f);
            for (int li = 0; li < cloudLayerCount && li < 4; li++)
            {
                CloudLayerDTO layer = cloudLayers[li];
                if (layer.enabled == 0) continue;
                float density = CloudDensityAt(layer, p, true, viewDistance, cacheStepLen);
                if (li == 0) d.x = density;
                else if (li == 1) d.y = density;
                else if (li == 2) d.z = density;
                else d.w = density;
            }
            cloudDensityCache[new int3((int)id.x, (int)id.y, (int)id.z)] = d;
        }

    }
}
