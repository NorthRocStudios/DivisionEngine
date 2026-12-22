//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering.Atmosphere;
using DivisionEngine.Systems;

namespace DivisionEngine.Rendering
{
    /// <summary>
    /// Render-pipeline ownership and per-frame dispatch for the physically based
    /// procedural atmosphere LUTs. The sampling side lives in SDFShader3D.GetSkyColor
    /// and the aerial-perspective application in TracePrimary.
    /// </summary>
    public partial class RenderPipeline
    {
        private const int AtmosphereTransmittanceWidth = 256;
        private const int AtmosphereTransmittanceHeight = 64;
        private const int AtmosphereMultiScatterSize = 32;
        private const int AtmosphereSkyViewWidth = 512;
        private const int AtmosphereSkyViewHeight = 256;
        private const int CloudBaseNoiseSize = 64;
        private const int CloudDetailNoiseSize = 32;
        private const int CloudWispNoiseSize = 32;
        private const int AtmosphereAerialSize = 32;
        private const int AtmosphereSkyIrradianceWidth = 32;
        private const int AtmosphereSkyIrradianceHeight = 16;
        private const int CloudShadowMapSize = 256;
        private const float CloudShadowWorldKm = 16f;
        private const int CloudDensityCacheX = 96;
        private const int CloudDensityCacheZ = 96;
        private const int CloudDensityCacheY = 24;
        private const float CloudDensityCacheWorldKm = 48f;
        private const float CloudDensityCacheHeightKm = 12f;

        private RWTexture2D<float4>? atmosphereTransmittanceLut;
        private RWTexture2D<float4>? atmosphereMultiScatterLut;
        private RWTexture2D<float4>? atmosphereSkyViewLut;
        private RWTexture2D<float4>? atmosphereClearSkyViewLut;
        private RWTexture2D<float4>? atmosphereSkyIrradianceLut;
        private RWTexture2D<float4>? cloudShadowMap;
        private RWTexture2D<float4>? atmosphereCompositeTex;
        private RWTexture3D<float4>? atmosphereAerialPerspectiveLut;

        private RWTexture3D<float4>? cloudBaseNoiseVolume;
        private RWTexture3D<float4>? cloudDetailNoiseVolume;
        private RWTexture3D<float4>? cloudWispNoiseVolume;
        private RWTexture3D<float4>? cloudDensityCacheVolume;
        private RWTexture2D<float4>? atmosphereDummyLut;
        private StructuredBuffer<CloudLayerDTO>? cloudLayersBuffer;
        private bool cloudNoiseBuilt;
        private bool cloudDensityCacheReady;
        private bool cloudDensityCacheSignatureSet;
        private int cloudDensityCacheSignature;
        private float2 cloudDensityCacheCenterXZ;

        // Cloud temporal accumulation (screen-space sky pass). History stores ONLY the
        // cloud contribution: RGB = additive cloud delta (composite - clear sky), A = cloud
        // transmittance; the companion meta target stores the sample count / 32 (0 = invalid).
        // The clear sky, sun disc and Hillaire atmosphere are never written into history.
        private RWTexture2D<float4>? atmosphereCloudHistoryA;
        private RWTexture2D<float4>? atmosphereCloudHistoryB;
        private RWTexture2D<float4>? atmosphereCloudHistoryMetaA;
        private RWTexture2D<float4>? atmosphereCloudHistoryMetaB;
        private int atmosphereCloudHistoryFlip;
        private bool atmosphereCloudHistoryReady;
        private bool atmosphereHasPreviousCloudCamera;
        private CameraFrame atmospherePreviousCloudCamera;
        private int atmosphereCloudHistorySignature;
        private bool atmosphereCloudHistorySignatureSet;
        private int atmosphereLastCloudFrameIndex = int.MinValue;
        private const int CloudHistoryMaxSamples = 16;
        private const float CloudHistoryWeightCap = 0.90f;
        private const float CloudHistoryRotationFullDegrees = 0.4f;
        private const float CloudHistoryRotationLimitDegrees = 4f;
        private const float CloudHistoryParallaxLimitDegrees = 1f;
        private const int CloudHistorySchema = 2;

        /// <summary>The enabled Environment whose values the active world rendered with.</summary>
        private Components.Environment? GetActiveAtmosphereEnvironment()
        {
            World? world = RenderActiveWorld ?? boundWorld;
            if (world == null) return null;
            foreach ((uint id, Components.Environment env) in world.QueryData<Components.Environment>())
                if (world.IsEntityEnabled(id)) return env;
            return null;
        }

        /// <summary>The enabled CloudSettings whose values the active world renders with.</summary>
        private Components.CloudSettings? GetActiveCloudSettings()
        {
            World? world = RenderActiveWorld ?? boundWorld;
            if (world == null) return null;
            foreach ((uint id, Components.CloudSettings clouds) in world.QueryData<Components.CloudSettings>())
                if (world.IsEntityEnabled(id)) return clouds;
            return null;
        }

        /// <summary>
        /// Drops every cloud-history validity flag. Called whenever cloud temporal accumulation
        /// is off (clouds disabled, no enabled layer, strength 0) and on target resize so a
        /// re-enable always starts from sample 1 and can never read stale history.
        /// </summary>
        private void ResetCloudHistoryState()
        {
            atmosphereCloudHistoryReady = false;
            atmosphereHasPreviousCloudCamera = false;
            atmosphereCloudHistorySignatureSet = false;
            atmosphereLastCloudFrameIndex = int.MinValue;
        }

        private static CloudLayerDTO ToCloudLayerDto(bool enabled, CloudLayerKind kind,
            float coverage, float density, float baseAltitude, float thickness, float scale,
            float detailScale, float speed, float seed, float anisotropy, float erosion, float warp,
            float lighting, int steps)
        {
            return new CloudLayerDTO
            {
                enabled = enabled ? 1 : 0,
                kind = (int)kind,
                coverage = coverage,
                density = density,
                baseAltitude = baseAltitude,
                thickness = thickness,
                scale = scale,
                detailScale = detailScale,
                speed = speed,
                seed = seed,
                anisotropy = anisotropy,
                erosion = erosion,
                warp = warp,
                lighting = lighting,
                steps = steps,
            };
        }

        /// <summary>Packs the four typed Environment layer slots into the GPU layer DTO list.</summary>
        /// <summary>Packs the four typed CloudSettings layer slots into the GPU layer DTO list.</summary>
        private static CloudLayerDTO[] GetCloudLayerData(Components.CloudSettings? clouds)
        {
            if (clouds == null) return [];
            CloudKindProfiles.EnsureMigrated(clouds);
            int count = Math.Clamp(clouds.cloudLayerCount, 0, 4);
            if (count == 0) return [];
            List<CloudLayerDTO> layers = new(count);
            if (count > 0) layers.Add(ToCloudLayerDto(clouds.cloud0Enabled, clouds.cloud0Kind,
                clouds.cloud0Coverage, clouds.cloud0Density, clouds.cloud0BaseAltitude, clouds.cloud0Thickness,
                clouds.cloud0Scale, clouds.cloud0DetailScale, clouds.cloud0Speed, clouds.cloud0Seed,
                clouds.cloud0Anisotropy, clouds.cloud0Erosion, clouds.cloud0Warp, clouds.cloud0Lighting,
                clouds.cloud0Steps));
            if (count > 1) layers.Add(ToCloudLayerDto(clouds.cloud1Enabled, clouds.cloud1Kind,
                clouds.cloud1Coverage, clouds.cloud1Density, clouds.cloud1BaseAltitude, clouds.cloud1Thickness,
                clouds.cloud1Scale, clouds.cloud1DetailScale, clouds.cloud1Speed, clouds.cloud1Seed,
                clouds.cloud1Anisotropy, clouds.cloud1Erosion, clouds.cloud1Warp, clouds.cloud1Lighting,
                clouds.cloud1Steps));
            if (count > 2) layers.Add(ToCloudLayerDto(clouds.cloud2Enabled, clouds.cloud2Kind,
                clouds.cloud2Coverage, clouds.cloud2Density, clouds.cloud2BaseAltitude, clouds.cloud2Thickness,
                clouds.cloud2Scale, clouds.cloud2DetailScale, clouds.cloud2Speed, clouds.cloud2Seed,
                clouds.cloud2Anisotropy, clouds.cloud2Erosion, clouds.cloud2Warp, clouds.cloud2Lighting,
                clouds.cloud2Steps));
            if (count > 3) layers.Add(ToCloudLayerDto(clouds.cloud3Enabled, clouds.cloud3Kind,
                clouds.cloud3Coverage, clouds.cloud3Density, clouds.cloud3BaseAltitude, clouds.cloud3Thickness,
                clouds.cloud3Scale, clouds.cloud3DetailScale, clouds.cloud3Speed, clouds.cloud3Seed,
                clouds.cloud3Anisotropy, clouds.cloud3Erosion, clouds.cloud3Warp, clouds.cloud3Lighting,
                clouds.cloud3Steps));
            return layers.ToArray();
        }

        /// <summary>Ensures the LUT textures exist on the current context.</summary>
        private void EnsureAtmosphereLutResources()
        {
            if (Context == null) return;
            atmosphereTransmittanceLut ??= Context.CreateRWTexture2D<float4>(
                AtmosphereTransmittanceWidth, AtmosphereTransmittanceHeight);
            atmosphereMultiScatterLut ??= Context.CreateRWTexture2D<float4>(
                AtmosphereMultiScatterSize, AtmosphereMultiScatterSize);
            atmosphereSkyViewLut ??= Context.CreateRWTexture2D<float4>(
                AtmosphereSkyViewWidth, AtmosphereSkyViewHeight);
            atmosphereClearSkyViewLut ??= Context.CreateRWTexture2D<float4>(
                AtmosphereSkyViewWidth, AtmosphereSkyViewHeight);
            atmosphereSkyIrradianceLut ??= Context.CreateRWTexture2D<float4>(
                AtmosphereSkyIrradianceWidth, AtmosphereSkyIrradianceHeight);
            cloudShadowMap ??= Context.CreateRWTexture2D<float4>(CloudShadowMapSize, CloudShadowMapSize);
            atmosphereAerialPerspectiveLut ??= Context.CreateRWTexture3D<float4>(
                AtmosphereAerialSize, AtmosphereAerialSize, AtmosphereAerialSize);
            cloudBaseNoiseVolume ??= Context.CreateRWTexture3D<float4>(
                CloudBaseNoiseSize, CloudBaseNoiseSize, CloudBaseNoiseSize);
            cloudDetailNoiseVolume ??= Context.CreateRWTexture3D<float4>(
                CloudDetailNoiseSize, CloudDetailNoiseSize, CloudDetailNoiseSize);
            cloudWispNoiseVolume ??= Context.CreateRWTexture3D<float4>(
                CloudWispNoiseSize, CloudWispNoiseSize, CloudWispNoiseSize);
            cloudDensityCacheVolume ??= Context.CreateRWTexture3D<float4>(
                CloudDensityCacheX, CloudDensityCacheZ, CloudDensityCacheY);
            atmosphereDummyLut ??= Context.CreateRWTexture2D<float4>(1, 1);
            cloudLayersBuffer ??= Context.CreateStructuredBuffer(CloudLayerDefaults.CreateLayerStack());
        }

        /// <summary>Releases the LUT textures while the current context is still alive.</summary>
        private void DisposeAtmosphereLutResources()
        {
            SafeDispose(atmosphereTransmittanceLut, nameof(atmosphereTransmittanceLut));
            SafeDispose(atmosphereMultiScatterLut, nameof(atmosphereMultiScatterLut));
            SafeDispose(atmosphereSkyViewLut, nameof(atmosphereSkyViewLut));
            SafeDispose(atmosphereClearSkyViewLut, nameof(atmosphereClearSkyViewLut));
            SafeDispose(atmosphereCompositeTex, nameof(atmosphereCompositeTex));
            SafeDispose(atmosphereAerialPerspectiveLut, nameof(atmosphereAerialPerspectiveLut));
            SafeDispose(atmosphereSkyIrradianceLut, nameof(atmosphereSkyIrradianceLut));
            SafeDispose(cloudShadowMap, nameof(cloudShadowMap));
            atmosphereTransmittanceLut = null;
            atmosphereMultiScatterLut = null;
            atmosphereSkyViewLut = null;
            atmosphereClearSkyViewLut = null;
            atmosphereCompositeTex = null;
            atmosphereAerialPerspectiveLut = null;
            atmosphereSkyIrradianceLut = null;
            cloudShadowMap = null;
            SafeDispose(atmosphereCloudHistoryA, nameof(atmosphereCloudHistoryA));
            SafeDispose(atmosphereCloudHistoryB, nameof(atmosphereCloudHistoryB));
            SafeDispose(atmosphereCloudHistoryMetaA, nameof(atmosphereCloudHistoryMetaA));
            SafeDispose(atmosphereCloudHistoryMetaB, nameof(atmosphereCloudHistoryMetaB));
            atmosphereCloudHistoryA = null;
            atmosphereCloudHistoryB = null;
            atmosphereCloudHistoryMetaA = null;
            atmosphereCloudHistoryMetaB = null;
            ResetCloudHistoryState();
            SafeDispose(cloudBaseNoiseVolume, nameof(cloudBaseNoiseVolume));
            SafeDispose(cloudDetailNoiseVolume, nameof(cloudDetailNoiseVolume));
            SafeDispose(cloudWispNoiseVolume, nameof(cloudWispNoiseVolume));
            SafeDispose(cloudDensityCacheVolume, nameof(cloudDensityCacheVolume));
            SafeDispose(atmosphereDummyLut, nameof(atmosphereDummyLut));
            SafeDispose(cloudLayersBuffer, nameof(cloudLayersBuffer));
            cloudBaseNoiseVolume = null;
            cloudDetailNoiseVolume = null;
            cloudWispNoiseVolume = null;
            cloudDensityCacheVolume = null;
            atmosphereDummyLut = null;
            cloudDensityCacheReady = false;
            cloudDensityCacheSignatureSet = false;
            cloudLayersBuffer = null;
            cloudNoiseBuilt = false;
        }

        /// <summary>Test/debug override for the automatic orbital trigger (null = camera altitude decides).</summary>
        public static bool? OrbitalViewOverride { get; set; }

        /// <summary>Art gain on the procedural sky's irradiance-driven ambient (3 = old-path-matched exposure).</summary>
        public static float SkyAmbientGain { get; set; } = 3f;

        /// <summary>
        /// True when the procedural sky should use the orbital-space ray marcher. Auto mode
        /// triggers once the camera radius reaches the top of the atmosphere. The orbital path
        /// draws a planet limb and spherical cloud shells; terrain is ground-path only for v1.
        /// </summary>
        private static int ComputeCloudDensityCacheSignature(CloudLayerDTO[] layers, SDFWorldDTO worldData, double time)
        {
            HashCode h = new();
            for (int i = 0; i < layers.Length; i++)
            {
                CloudLayerDTO l = layers[i];
                h.Add(l.enabled); h.Add(l.kind); h.Add(l.coverage); h.Add(l.density);
                h.Add(l.baseAltitude); h.Add(l.thickness); h.Add(l.scale); h.Add(l.detailScale);
                h.Add(l.speed); h.Add(l.seed);
                h.Add(l.anisotropy); h.Add(l.erosion); h.Add(l.warp); h.Add(l.lighting); h.Add(l.steps);
            }
            h.Add(worldData.planetRadius); h.Add(worldData.atmosphereHeight);
            h.Add(worldData.windDirection.x); h.Add(worldData.windDirection.y); h.Add(worldData.windStrength);
            h.Add((int)Math.Floor(time / 2.0));
            // Re-centre/bake when the camera moves by roughly a cache-box quarter (4 km).
            h.Add((int)Math.Floor(worldData.cameraOrigin.x / 4000.0));
            h.Add((int)Math.Floor(worldData.cameraOrigin.z / 4000.0));
            return h.ToHashCode();
        }

        private static bool IsOrbitalView(SDFWorldDTO worldData)
        {
            if (OrbitalViewOverride is bool forced) return forced;
            if (worldData.skyType != (int)Components.Environment.SkyType.Procedural) return false;
            double rx = worldData.cameraOrigin.x;
            double ry = worldData.cameraOrigin.y + worldData.planetRadius;
            double rz = worldData.cameraOrigin.z;
            double rKm = Math.Sqrt(rx * rx + ry * ry + rz * rz) * 0.001;
            double orbitalStartKm = (worldData.planetRadius + worldData.atmosphereHeight * 0.75) * 0.001;
            return rKm >= orbitalStartKm;
        }

        /// <summary>
        /// Builds the transmittance, multiple-scattering, sky-view and aerial-perspective
        /// LUTs for the active environment when it uses the Procedural sky type.
        /// </summary>
        /// <returns>True when the LUTs were dispatched this frame.</returns>
        private bool BuildAtmosphereLuts(SDFWorldDTO worldData, int texWidth, int texHeight)
        {
            EnsureAtmosphereLutResources();
            if (Context == null || atmosphereTransmittanceLut == null || atmosphereMultiScatterLut == null ||
                atmosphereSkyViewLut == null || atmosphereAerialPerspectiveLut == null)
                return false;
            if (worldData.skyType != (int)Components.Environment.SkyType.Procedural)
                return false;

            DivisionShader shader = GetShader(typeof(AtmosphereLutsShader));
            Components.Environment? env = GetActiveAtmosphereEnvironment();
            Components.CloudSettings? clouds = GetActiveCloudSettings();
            if (atmosphereDummyLut != null)
            {
                shader.SetTexture2D("transmittanceLutRead", atmosphereDummyLut);
                shader.SetTexture2D("multiScatterLutRead", atmosphereDummyLut);
            }

            // The environment stores radii in world metres; the model works in kilometres.
            float bottomKm = MathF.Max(worldData.planetRadius * 0.001f, 1f);
            float topKm = MathF.Max((worldData.planetRadius + worldData.atmosphereHeight) * 0.001f,
                bottomKm + 1f);
            float density = MathF.Max(worldData.atmosphereDensity, 0f);
            float3 sunDirection = worldData.mainLightDir;
            float sunLength = math.length(sunDirection);
            sunDirection = sunLength > 1e-6f ? sunDirection / sunLength : new float3(0f, 1f, 0f);

            float3 planetPosKm = new float3(worldData.cameraOrigin.x,
                worldData.cameraOrigin.y + worldData.planetRadius,
                worldData.cameraOrigin.z) * 0.001f;
            float viewHeightKm = math.length(planetPosKm);
            if (viewHeightKm <= bottomKm) viewHeightKm = bottomKm + 0.002f;
            float3 up = planetPosKm / math.max(viewHeightKm, 1e-5f);
            float sunZenithCos = math.clamp(math.dot(sunDirection, up), -1f, 1f);

            float nearKm = MathF.Max(worldData.nearPlane * 0.001f, 0.001f);
            float farKm = MathF.Max(worldData.farPlane * 0.001f, nearKm + 0.01f);
            float aerialMaxKm = Math.Clamp(farKm * 1.15f, 8f, 128f);

            shader.SetFloat("bottomRadius", bottomKm);
            shader.SetFloat("topRadius", topKm);
            shader.SetFloat("rayleighScaleHeight", 8f);
            shader.SetFloat("mieScaleHeight", 1.2f);
            shader.SetFloat("miePhaseG", math.clamp(worldData.mieAnisotropy, -0.9f, 0.9f));
            shader.SetFloat("densityScale", density);
            shader.SetFloat("aerosolScale", env?.atmosphereAerosol ?? 1f);
            shader.SetFloat("ozoneScale", env?.atmosphereOzone ?? 1f);
            shader.SetFloat("groundAlbedo", env?.atmosphereGroundAlbedo ?? 0.3f);
            shader.SetFloat("multipleScatteringScale", env?.atmosphereMultiScatter ?? 1f);
            bool orbital = IsOrbitalView(worldData);
            shader.SetFloat("viewHeight", viewHeightKm);
            shader.SetInt("orbitalView", orbital ? 1 : 0);
            shader.SetFloat("sunZenithCosAngle", sunZenithCos);
            shader.SetFloat("sunDiscSize", MathF.Max(worldData.sunDiscSize, 1e-4f));
            shader.SetFloat("sunFalloff", MathF.Max(worldData.sunFalloff, 1e-4f));
            shader.SetFloat("width", texWidth);
            shader.SetFloat("height", texHeight);
            shader.SetFloat("aspect", texWidth / (float)texHeight);
            shader.SetFloat("camScreenDist", worldData.camScreenDist);
            // LUT builders treat the target as a 256-high view; the density-cache bake
            // overrides this to its own 96-high volume before dispatching.
            shader.SetFloat("cloudLodResolution", 256f);
            shader.SetVector("camForward", worldData.camForward);
            shader.SetVector("camRight", worldData.camRight);
            shader.SetVector("camUp", worldData.camUp);
            shader.SetVector("planetPosKm", planetPosKm);
            shader.SetVector("sunDir", sunDirection);
            shader.SetFloat("aerialMaxKm", aerialMaxKm);
            shader.SetVector("sunColor", worldData.sunColor.rgb);
            shader.SetFloat("sunIntensity", worldData.sunIntensity);
            shader.SetFloat("atmosphereExposure", worldData.atmosphereExposure);

            shader.SetRWTexture2D("transmittanceLut", atmosphereTransmittanceLut);
            shader.SetRWTexture2D("multiScatterLut", atmosphereMultiScatterLut);
            shader.SetRWTexture2D("skyViewLut", atmosphereSkyViewLut);
            shader.SetRWTexture2D("clearSkyViewLut", atmosphereClearSkyViewLut);
            shader.SetRWTexture3D("aerialPerspectiveLut", atmosphereAerialPerspectiveLut);
            shader.SetRWTexture2D("skyIrradianceLut", atmosphereSkyIrradianceLut!);
            shader.SetRWTexture2D("cloudShadowMap", cloudShadowMap!);
            shader.SetFloat("cloudShadowWorldKm", CloudShadowWorldKm);

            // ---- Layered procedural clouds --------------------------------------
            CloudLayerDTO[] cloudLayerData = GetCloudLayerData(clouds);
            cloudLayersBuffer.SetData(cloudLayerData);
            if (!cloudNoiseBuilt)
            {
                DivisionShader noiseShader = GetShader(typeof(CloudNoiseShader));
                noiseShader.SetRWTexture3D("baseNoise", cloudBaseNoiseVolume);
                noiseShader.SetRWTexture3D("detailNoise", cloudDetailNoiseVolume);
                noiseShader.SetRWTexture3D("wispNoise", cloudWispNoiseVolume);
                noiseShader.Dispatch(noiseShader.FindKernel("BuildBase"),
                    (uint)(CloudBaseNoiseSize / 4), (uint)(CloudBaseNoiseSize / 4), (uint)(CloudBaseNoiseSize / 4));
                noiseShader.Dispatch(noiseShader.FindKernel("BuildDetail"),
                    (uint)(CloudDetailNoiseSize / 4), (uint)(CloudDetailNoiseSize / 4), (uint)(CloudDetailNoiseSize / 4));
                noiseShader.Dispatch(noiseShader.FindKernel("BuildWisp"),
                    (uint)(CloudWispNoiseSize / 4), (uint)(CloudWispNoiseSize / 4), (uint)(CloudWispNoiseSize / 4));
                cloudNoiseBuilt = true;

            }

            float2 wind2 = worldData.windDirection;
            float windLen = math.length(wind2);
            wind2 = windLen > 1e-5f ? wind2 / windLen : new float2(0.8f, 0.2f);
            float windSpeedKm = 0.004f + 0.02f * Math.Clamp(worldData.windStrength, 0f, 1f);
            shader.SetInt("cloudsEnabled", clouds != null && clouds.cloudsEnabled ? 1 : 0);
            shader.SetInt("cloudLayerCount", cloudLayerData.Length);
            shader.SetFloat("cloudTime", (float)Time);
            shader.SetVector("cloudWind", wind2 * windSpeedKm);
            shader.SetFloat("cloudExtinction", 45f);
            shader.SetInt("cloudQuality", (int)(clouds?.cloudQuality ?? Components.CloudSettings.CloudQuality.Medium));
            shader.SetTexture3D("cloudBaseNoise", cloudBaseNoiseVolume);
            shader.SetTexture3D("cloudDetailNoise", cloudDetailNoiseVolume);
            shader.SetTexture3D("cloudWispNoise", cloudWispNoiseVolume);
            shader.SetStructuredBuffer("cloudLayers", cloudLayersBuffer);
            if (cloudDensityCacheVolume != null)
                shader.SetRWTexture3D("cloudDensityCache", cloudDensityCacheVolume);

            bool cacheRequested = clouds != null && clouds.cloudDensityCacheEnabled && clouds.cloudsEnabled && !orbital;
            if (cacheRequested && cloudDensityCacheVolume != null)
            {
                int cacheSignature = ComputeCloudDensityCacheSignature(cloudLayerData, worldData, Time);
                bool needsBake = !cloudDensityCacheReady || !cloudDensityCacheSignatureSet ||
                    cloudDensityCacheSignature != cacheSignature;
                if (needsBake)
                {
                    int bakeKernel = shader.FindKernel("BakeCloudDensityCache");
                    if (bakeKernel >= 0)
                    {
                        shader.SetRWTexture3D("cloudDensityCache", cloudDensityCacheVolume);
                        shader.SetFloat("cloudLodResolution", 96f);
                        // Kernel group is (8,8,1): dispatch the full Z depth as groups, not slices.
                        shader.Dispatch(bakeKernel, (uint)((CloudDensityCacheX + 7) / 8),
                            (uint)((CloudDensityCacheZ + 7) / 8), (uint)CloudDensityCacheY);
                        cloudDensityCacheReady = true;
                        cloudDensityCacheSignature = cacheSignature;
                        cloudDensityCacheSignatureSet = true;
                        cloudDensityCacheCenterXZ = new float2(worldData.cameraOrigin.x,
                            worldData.cameraOrigin.z) * 0.001f;
                        Console.WriteLine($"cloudcache: baked {CloudDensityCacheX}x{CloudDensityCacheZ}x{CloudDensityCacheY} " +
                            $"over {CloudDensityCacheWorldKm}km x {CloudDensityCacheHeightKm}km at " +
                            $"({cloudDensityCacheCenterXZ.x:F1},{cloudDensityCacheCenterXZ.y:F1})km");
                        if (System.Environment.GetEnvironmentVariable("DIVISION_DEBUG_CLOUD_CACHE") == "1")
                            ReportCloudDensityCacheSparsity();
                    }
                }
            }
            else if (!cacheRequested)
            {
                cloudDensityCacheReady = false;
            }

            // Restore the 256-high view scale for transmittance/sky-view/irradiance/
            // shadow-map dispatches after a 96-high density-cache bake.
            shader.SetFloat("cloudLodResolution", 256f);
            int transmittanceKernel = shader.FindKernel("BuildTransmittance");
            if (transmittanceKernel >= 0)
                shader.Dispatch2D(transmittanceKernel, AtmosphereTransmittanceWidth, AtmosphereTransmittanceHeight);

            int multiKernel = shader.FindKernel("BuildMultipleScattering");
            if (multiKernel >= 0)
                shader.Dispatch2D(multiKernel, AtmosphereMultiScatterSize, AtmosphereMultiScatterSize);

            int skyViewKernel = shader.FindKernel("BuildSkyView");
            if (skyViewKernel >= 0)
                shader.Dispatch2D(skyViewKernel, AtmosphereSkyViewWidth, AtmosphereSkyViewHeight);

            int irradianceKernel = shader.FindKernel("BuildSkyIrradiance");
            if (irradianceKernel >= 0)
                shader.Dispatch2D(irradianceKernel, AtmosphereSkyIrradianceWidth, AtmosphereSkyIrradianceHeight);

            if (clouds != null && clouds.cloudsEnabled && clouds.cloudShadows)
            {
                int shadowKernel = shader.FindKernel("BuildCloudShadowMap");
                if (shadowKernel >= 0)
                    shader.Dispatch2D(shadowKernel, CloudShadowMapSize, CloudShadowMapSize);
            }

            int aerialKernel = shader.FindKernel("BuildAerialPerspective");
            if (aerialKernel >= 0)
                shader.Dispatch(aerialKernel,
                    (uint)((AtmosphereAerialSize + 7) / 8),
                    (uint)((AtmosphereAerialSize + 7) / 8),
                    (uint)AtmosphereAerialSize);

            return true;
        }

        /// <summary>Ensures the full-resolution sky/cloud composite target exists at this size.</summary>
        private bool EnsureAtmosphereCompositeTarget(int texWidth, int texHeight)
        {
            if (Context == null) return false;
            bool changed = false;
            if (atmosphereCompositeTex == null || atmosphereCompositeTex.Width != texWidth ||
                atmosphereCompositeTex.Height != texHeight)
            {
                SafeDispose(atmosphereCompositeTex, nameof(atmosphereCompositeTex));
                atmosphereCompositeTex = Context.CreateRWTexture2D<float4>(texWidth, texHeight);
                changed = true;
            }
            if (atmosphereCloudHistoryA == null || atmosphereCloudHistoryA.Width != texWidth ||
                atmosphereCloudHistoryA.Height != texHeight || atmosphereCloudHistoryB == null ||
                atmosphereCloudHistoryMetaA == null || atmosphereCloudHistoryMetaA.Width != texWidth ||
                atmosphereCloudHistoryMetaA.Height != texHeight || atmosphereCloudHistoryMetaB == null)
            {
                SafeDispose(atmosphereCloudHistoryA, nameof(atmosphereCloudHistoryA));
                SafeDispose(atmosphereCloudHistoryB, nameof(atmosphereCloudHistoryB));
                SafeDispose(atmosphereCloudHistoryMetaA, nameof(atmosphereCloudHistoryMetaA));
                SafeDispose(atmosphereCloudHistoryMetaB, nameof(atmosphereCloudHistoryMetaB));
                atmosphereCloudHistoryA = Context.CreateRWTexture2D<float4>(texWidth, texHeight);
                atmosphereCloudHistoryB = Context.CreateRWTexture2D<float4>(texWidth, texHeight);
                atmosphereCloudHistoryMetaA = Context.CreateRWTexture2D<float4>(texWidth, texHeight);
                atmosphereCloudHistoryMetaB = Context.CreateRWTexture2D<float4>(texWidth, texHeight);
                changed = true;
            }
            if (changed)
            {
                atmosphereCloudHistoryFlip = 0;
                ResetCloudHistoryState();
            }
            return true;
        }

        private static int ComputeCloudHistorySignature(SDFWorldDTO w, Components.Environment? env,
            Components.CloudSettings? clouds, CloudLayerDTO[] layers)
        {
            HashCode h = new();
            h.Add(CloudHistorySchema);
            h.Add(w.mainLightDir.x); h.Add(w.mainLightDir.y); h.Add(w.mainLightDir.z);
            h.Add(w.sunColor.x); h.Add(w.sunColor.y); h.Add(w.sunColor.z);
            h.Add(w.sunIntensity); h.Add(w.atmosphereExposure); h.Add(w.sunDiscSize); h.Add(w.sunFalloff);
            h.Add(w.atmosphereDensity); h.Add(w.windDirection.x); h.Add(w.windDirection.y);
            h.Add(w.windStrength); h.Add(w.planetRadius); h.Add(w.atmosphereHeight);
            if (clouds != null)
            {
                h.Add(clouds.cloudsEnabled); h.Add((int)clouds.cloudQuality); h.Add(clouds.cloudLayerCount);
                h.Add(clouds.cloudDensityCacheEnabled);
                h.Add(clouds.cloudShadows); h.Add(clouds.cloudShadowStrength);
                h.Add(clouds.cloudTemporalStrength);
            }
            if (env != null)
            {
                h.Add(env.atmosphereAerosol); h.Add(env.atmosphereOzone);
                h.Add(env.atmosphereMultiScatter); h.Add(env.atmosphereGroundAlbedo);
                h.Add(env.atmosphereAerialPerspective); h.Add(env.atmosphereAerialStrength);
            }
            for (int i = 0; i < layers.Length; i++)
            {
                CloudLayerDTO l = layers[i];
                h.Add(l.enabled); h.Add(l.kind); h.Add(l.coverage); h.Add(l.density);
                h.Add(l.baseAltitude); h.Add(l.thickness); h.Add(l.scale); h.Add(l.detailScale);
                h.Add(l.speed); h.Add(l.seed);
                h.Add(l.anisotropy); h.Add(l.erosion); h.Add(l.warp); h.Add(l.lighting); h.Add(l.steps);
            }
            return h.ToHashCode();
        }

        /// <summary>
        /// Runs the full-resolution sky detail composite after the SDF pass: overwrites only
        /// sky pixels with high-resolution clouds and applies the aerial-perspective volume to
        /// opaque pixels. Returns true when the caller should use atmosphereCompositeTex.
        /// </summary>
        private bool RunSkyDetailComposite(SDFWorldDTO worldData, int texWidth, int texHeight, float2 jitter, int frameIndex)
        {
            if (Context == null || renderTex == null || objectIdBuffer == null || depthNormalsTex == null ||
                atmosphereClearSkyViewLut == null || atmosphereTransmittanceLut == null ||
                atmosphereAerialPerspectiveLut == null || cloudBaseNoiseVolume == null ||
                cloudDetailNoiseVolume == null || cloudWispNoiseVolume == null || cloudLayersBuffer == null)
                return false;

            if (!EnsureAtmosphereCompositeTarget(texWidth, texHeight) || atmosphereCompositeTex == null)
                return false;

            DivisionShader shader = GetShader(typeof(SkyDetailShader));
            Components.Environment? env = GetActiveAtmosphereEnvironment();
            Components.CloudSettings? clouds = GetActiveCloudSettings();
            CloudLayerDTO[] cloudLayerData = GetCloudLayerData(clouds);
            cloudLayersBuffer.SetData(cloudLayerData);

            float bottomKm = MathF.Max(worldData.planetRadius * 0.001f, 1f);
            float topKm = MathF.Max((worldData.planetRadius + worldData.atmosphereHeight) * 0.001f, bottomKm + 1f);
            float3 planetPosKm = new float3(worldData.cameraOrigin.x,
                worldData.cameraOrigin.y + worldData.planetRadius,
                worldData.cameraOrigin.z) * 0.001f;
            float viewHeightKm = math.length(planetPosKm);
            if (viewHeightKm <= bottomKm) viewHeightKm = bottomKm + 0.002f;

            float2 wind2 = worldData.windDirection;
            float windLen = math.length(wind2);
            wind2 = windLen > 1e-5f ? wind2 / windLen : new float2(0.8f, 0.2f);
            float windSpeedKm = 0.004f + 0.02f * Math.Clamp(worldData.windStrength, 0f, 1f);

            CameraFrame cloudFrame = new()
            {
                position = worldData.cameraOrigin,
                forward = worldData.camForward,
                right = worldData.camRight,
                up = worldData.camUp,
                screenDist = worldData.camScreenDist,
                aspect = texWidth / (float)texHeight,
                nearPlane = worldData.nearPlane,
                farPlane = worldData.farPlane,
            };
            int signature = ComputeCloudHistorySignature(worldData, env, clouds, cloudLayerData);

            // Cloud-only temporal accumulation is active only when there is at least one
            // enabled, non-empty cloud layer. Otherwise the sky is rendered analytically and
            // no history at all is read or written (the clear Hillaire sky and sun disc are
            // never accumulated).
            bool anyEnabledLayer = false;
            for (int i = 0; i < cloudLayerData.Length; i++)
            {
                CloudLayerDTO layer = cloudLayerData[i];
                if (layer.enabled != 0 && layer.coverage > 0f && layer.thickness > 0f && layer.density > 0f)
                {
                    anyEnabledLayer = true;
                    break;
                }
            }
            float cloudTemporalStrength = clouds?.cloudTemporalStrength ?? 0f;
            bool temporalWanted = clouds != null && clouds.cloudsEnabled && anyEnabledLayer &&
                cloudTemporalStrength > 0f;
            if (!temporalWanted) ResetCloudHistoryState();

            bool consecutiveFrame = atmosphereLastCloudFrameIndex != int.MinValue &&
                frameIndex == atmosphereLastCloudFrameIndex + 1;
            bool sameCameraFrame = atmosphereHasPreviousCloudCamera &&
                math.abs(cloudFrame.screenDist - atmospherePreviousCloudCamera.screenDist) < 1e-4f &&
                math.abs(cloudFrame.aspect - atmospherePreviousCloudCamera.aspect) < 1e-4f;
            CameraFrame prevFrame = atmosphereHasPreviousCloudCamera ? atmospherePreviousCloudCamera : cloudFrame;
            float cameraMove = math.length(cloudFrame.position - prevFrame.position);

            // Full-basis rotation angle covers yaw, pitch and roll in one number. The fade is
            // a smoothstep from 0.4 deg to a hard 4 deg limit; past the limit history is
            // rejected (count restarts at 1), replacing the old 0.80 floor that kept 80% of
            // history on a 90-degree turn. Reprojection is exact for rotation at infinity;
            // the fade hides bilinear resampling blur and temporal lag.
            float basisDot = math.dot(cloudFrame.forward, prevFrame.forward)
                + math.dot(cloudFrame.right, prevFrame.right)
                + math.dot(cloudFrame.up, prevFrame.up);
            float rotationDegrees = MathF.Acos(Math.Clamp((basisDot - 1f) * 0.5f, -1f, 1f))
                * (180f / MathF.PI);
            bool rotationOk = rotationDegrees <= CloudHistoryRotationLimitDegrees;
            float rotationT = Math.Clamp(
                (rotationDegrees - CloudHistoryRotationFullDegrees) /
                (CloudHistoryRotationLimitDegrees - CloudHistoryRotationFullDegrees), 0f, 1f);
            float rotationFade = 1f - rotationT * rotationT * (3f - 2f * rotationT);

            // Translation is not rotation: the infinity reprojection is off by
            // atan(move / cloud distance). Gate on the nearest active layer's parallax angle
            // so a low stratus deck (0.3-0.6 km) is trusted far less than a 1.5 km cumulus base.
            float cameraAltKm = MathF.Max(viewHeightKm - bottomKm, 0f);
            float nearestKm = float.MaxValue;
            for (int i = 0; i < cloudLayerData.Length; i++)
            {
                CloudLayerDTO layer = cloudLayerData[i];
                if (layer.enabled != 0 && layer.coverage > 0f && layer.thickness > 0f && layer.density > 0f)
                    nearestKm = MathF.Min(nearestKm, MathF.Max(layer.baseAltitude - cameraAltKm, 0.25f));
            }
            if (!float.IsFinite(nearestKm) || nearestKm == float.MaxValue) nearestKm = 0.25f;
            float parallaxDegrees = MathF.Atan2(cameraMove * 0.001f, nearestKm) * (180f / MathF.PI);
            bool translationOk = cameraMove < 8f && parallaxDegrees < CloudHistoryParallaxLimitDegrees;
            float parallaxT = Math.Clamp(
                (parallaxDegrees - 0.1f) / (CloudHistoryParallaxLimitDegrees - 0.1f), 0f, 1f);
            float translationFade = 1f - parallaxT * parallaxT * (3f - 2f * parallaxT);

            bool historyValid = temporalWanted && atmosphereCloudHistoryReady && consecutiveFrame &&
                sameCameraFrame && rotationOk && translationOk && atmosphereCloudHistorySignatureSet &&
                atmosphereCloudHistorySignature == signature;
            // The count rule in the shader supplies the 0.90 cap; this is only the motion and
            // strength multiplier.
            float historyWeight = historyValid
                ? cloudTemporalStrength * rotationFade * translationFade
                : 0f;


            RWTexture2D<float4> historyRead = atmosphereCloudHistoryFlip == 0
                ? atmosphereCloudHistoryA! : atmosphereCloudHistoryB!;
            RWTexture2D<float4> historyWrite = atmosphereCloudHistoryFlip == 0
                ? atmosphereCloudHistoryB! : atmosphereCloudHistoryA!;
            RWTexture2D<float4> historyMetaRead = atmosphereCloudHistoryFlip == 0
                ? atmosphereCloudHistoryMetaA! : atmosphereCloudHistoryMetaB!;
            RWTexture2D<float4> historyMetaWrite = atmosphereCloudHistoryFlip == 0
                ? atmosphereCloudHistoryMetaB! : atmosphereCloudHistoryMetaA!;

            bool cacheUsable = clouds != null && clouds.cloudDensityCacheEnabled && clouds.cloudsEnabled &&
                cloudDensityCacheReady && cloudDensityCacheVolume != null;
            shader.SetInt("cloudCacheEnabled", cacheUsable ? 1 : 0);
            shader.SetVector("cloudCacheCenterXZ", cloudDensityCacheCenterXZ);
            if (cloudDensityCacheVolume != null)
                shader.SetTexture3D("cloudDensityCache", cloudDensityCacheVolume);

            shader.SetInt("frameIndex", frameIndex);
            shader.SetInt("cloudTemporalEnabled", temporalWanted ? 1 : 0);
            shader.SetInt("historyValid", historyValid ? 1 : 0);
            shader.SetFloat("historyWeight", historyWeight);
            shader.SetVector("prevCamForward", prevFrame.forward);
            shader.SetVector("prevCamRight", prevFrame.right);
            shader.SetVector("prevCamUp", prevFrame.up);
            shader.SetFloat("prevCamScreenDist", prevFrame.screenDist);
            shader.SetFloat("prevAspect", prevFrame.aspect);
            shader.SetTexture2D("historyRead", historyRead);
            shader.SetTexture2D("historyMetaRead", historyMetaRead);
            shader.SetRWTexture2D("historyWrite", historyWrite);
            shader.SetRWTexture2D("historyMetaWrite", historyMetaWrite);


            shader.SetFloat("width", texWidth);
            shader.SetFloat("height", texHeight);
            shader.SetFloat("camScreenDist", worldData.camScreenDist);
            shader.SetFloat("cloudLodResolution", texHeight);
            shader.SetVector("jitter", jitter);
            shader.SetFloat("bottomRadius", bottomKm);
            shader.SetFloat("topRadius", topKm);
            shader.SetFloat("viewHeight", viewHeightKm);
            shader.SetInt("cloudsEnabled", clouds != null && clouds.cloudsEnabled ? 1 : 0);
            shader.SetInt("cloudLayerCount", cloudLayerData.Length);
            shader.SetFloat("cloudTime", (float)Time);
            shader.SetVector("cloudWind", wind2 * windSpeedKm);
            shader.SetFloat("cloudExtinction", 45f);
            shader.SetInt("cloudQuality", (int)(clouds?.cloudQuality ?? Components.CloudSettings.CloudQuality.Medium));
            shader.SetInt("aerialEnabled", env == null || env.atmosphereAerialPerspective ? 1 : 0);
            shader.SetFloat("aerialStrength", env?.atmosphereAerialStrength ?? 1f);
            shader.SetInt("cloudShadows", clouds != null && clouds.cloudShadows ? 1 : 0);
            shader.SetFloat("cloudShadowStrength", clouds?.cloudShadowStrength ?? 0.55f);

            shader.SetStructuredBuffer("worldData", SDFRenderSystem.WorldDataBuffer!);
            shader.SetTexture2D("inputColor", renderTex);
            shader.SetBuffer("entityIdBuffer", objectIdBuffer);
            shader.SetTexture2D("depthNormals", depthNormalsTex);
            shader.SetTexture2D("primaryPosition", primaryPositionTex!);
            shader.SetTexture2D("clearSkyView", atmosphereClearSkyViewLut);
            shader.SetTexture2D("transmittanceLut", atmosphereTransmittanceLut);
            shader.SetTexture3D("cloudBaseNoise", cloudBaseNoiseVolume);
            shader.SetTexture3D("cloudDetailNoise", cloudDetailNoiseVolume);
            shader.SetTexture3D("cloudWispNoise", cloudWispNoiseVolume);
            shader.SetStructuredBuffer("cloudLayers", cloudLayersBuffer);
            shader.SetTexture3D("aerialPerspective", atmosphereAerialPerspectiveLut);
            shader.SetRWTexture2D("outputTexture", atmosphereCompositeTex);

            shader.Dispatch2D(shader.FindKernel("Execute"), texWidth, texHeight);
            atmosphereCloudHistoryFlip ^= 1;
            if (temporalWanted)
            {
                atmosphereCloudHistoryReady = true;
                atmosphereCloudHistorySignature = signature;
                atmosphereCloudHistorySignatureSet = true;
                atmosphereLastCloudFrameIndex = frameIndex;
                atmospherePreviousCloudCamera = cloudFrame;
                atmosphereHasPreviousCloudCamera = true;
            }
            return true;
        }

        /// <summary>
        /// Dispatches the orbital-space sky into the full-res atmosphere composite target.
        /// Transmittance and multiple-scattering were just written as UAVs by BuildAtmosphereLuts;
        /// rebind them as SRVs for the orbital kernel (next frame's BuildAtmosphereLuts binds them
        /// as UAVs again). Cloud layers, noise volumes and camera basis are already set.
        /// </summary>
        private bool RunOrbitalSky(SDFWorldDTO worldData, int texWidth, int texHeight, int frameIndex)
        {
            if (Context == null || atmosphereTransmittanceLut == null || atmosphereMultiScatterLut == null)
                return false;
            ResetCloudHistoryState();
            if (!EnsureAtmosphereCompositeTarget(texWidth, texHeight) || atmosphereCompositeTex == null)
                return false;
            DivisionShader shader = GetShader(typeof(AtmosphereLutsShader));
            shader.SetTexture2D("transmittanceLutRead", atmosphereTransmittanceLut);
            shader.SetTexture2D("multiScatterLutRead", atmosphereMultiScatterLut);
            // The original RW LUT fields are still bound from the build dispatch. D3D12
            // cannot have the same resource as SRV and UAV in one dispatch, so point those
            // two unused UAV fields at other targets for the orbital dispatch. The next
            // BuildAtmosphereLuts call re-binds the real LUTs as UAVs.
            shader.SetRWTexture2D("transmittanceLut", atmosphereSkyViewLut!);
            shader.SetRWTexture2D("multiScatterLut", atmosphereSkyIrradianceLut!);
            shader.SetRWTexture2D("orbitalColor", atmosphereCompositeTex);
            shader.SetInt("orbitalView", 1);
            shader.SetFloat("cloudLodResolution", texHeight);
            int kernel = shader.FindKernel("OrbitalSky");
            if (kernel < 0) return false;
            shader.Dispatch2D(kernel, texWidth, texHeight);
            return true;
        }

        /// <summary>
        /// SVO/brick occupancy prototype: reads the baked density volume back, counts non-empty
        /// bricks at each octree scale, and writes a histogram to artifacts. It is a diagnostic
        /// for whether a sparse hierarchy is worth building; the renderer still uses the dense cache.
        /// </summary>
        private void ReportCloudDensityCacheSparsity()
        {
            if (cloudDensityCacheVolume == null) return;
            float4[] data = cloudDensityCacheVolume.GetData();
            int sx = CloudDensityCacheX, sz = CloudDensityCacheZ, sy = CloudDensityCacheY;
            int nonEmpty = 0;
            for (int i = 0; i < data.Length; i++)
                if (data[i].x + data[i].y + data[i].z + data[i].w > 0.01f) nonEmpty++;
            System.Text.StringBuilder sb = new();
            sb.AppendLine("Cloud density cache sparse-brick / SVO occupancy prototype");
            sb.AppendLine($"volume: {sx}x{sz}x{sy} float4 = {data.Length * 16 / 1024f:F1} KiB dense ({sx}x{sz}x{sy} voxels at 500 m)");
            sb.AppendLine($"non-empty density voxels: {nonEmpty}/{data.Length} ({100f * nonEmpty / data.Length:F1}%)");
            int fineBricks = 0;
            for (int bz = 0; bz < sy; bz += 8)
            for (int by = 0; by < sz; by += 8)
            for (int bx = 0; bx < sx; bx += 8)
            {
                float sum = 0f;
                for (int z = bz; z < Math.Min(bz + 8, sy); z++)
                for (int y = by; y < Math.Min(by + 8, sz); y++)
                for (int x = bx; x < Math.Min(bx + 8, sx); x++)
                {
                    float4 d = data[x + y * sx + z * sx * sz];
                    sum += d.x + d.y + d.z + d.w;
                }
                if (sum > 0.01f) fineBricks++;
            }
            int totalFine = ((sx + 7) / 8) * ((sz + 7) / 8) * ((sy + 7) / 8);
            sb.AppendLine($"8^3 leaf bricks: {fineBricks}/{totalFine} non-empty");
            sb.AppendLine($"leaf-brick only representation (float4 voxels): {fineBricks * 512 * 16 / 1024f:F1} KiB vs {data.Length * 16 / 1024f:F1} KiB dense");
            sb.AppendLine("Octree hierarchy: a non-empty 8^3 leaf implies parent occupancy; internal nodes 16^3/32^3/64^3/root are sparse by construction.");
            sb.AppendLine("Note: this prototype measures occupancy only; runtime sampling still uses the dense 96x96x24 cache.");
            string path = Path.Combine("artifacts", "atmospheric-skies", "round2", "svo-prototype.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, sb.ToString());
            Console.WriteLine($"cloudcache-svo: dense={data.Length * 16 / 1024f:F1}KiB nonEmptyVoxels={nonEmpty}/{data.Length} nonEmptyLeafBricks={fineBricks}/{totalFine}");
        }

        /// <summary>Binds the atmosphere LUT read views to the exact-SDF shader.</summary>
        private void BindAtmosphereLuts(DivisionShader sdfShader)
        {
            if (atmosphereTransmittanceLut == null || atmosphereMultiScatterLut == null ||
                atmosphereSkyViewLut == null || atmosphereAerialPerspectiveLut == null)
                return;
            sdfShader.SetTexture2D("atmosphereTransmittance", atmosphereTransmittanceLut);
            sdfShader.SetTexture2D("atmosphereMultiScatter", atmosphereMultiScatterLut);
            sdfShader.SetTexture2D("atmosphereSkyView", atmosphereSkyViewLut);
            sdfShader.SetTexture2D("atmosphereSkyIrradiance", atmosphereSkyIrradianceLut);
            sdfShader.SetTexture2D("atmosphereCloudShadow", cloudShadowMap);
            sdfShader.SetTexture3D("atmosphereAerialPerspective", atmosphereAerialPerspectiveLut);
            Components.Environment? env = GetActiveAtmosphereEnvironment();
            Components.CloudSettings? clouds = GetActiveCloudSettings();
            bool cloudShadowEnabled = env != null && env.skyType == Components.Environment.SkyType.Procedural &&
                clouds != null && clouds.cloudsEnabled && clouds.cloudShadows;
            sdfShader.SetInt("cloudShadowEnabled", cloudShadowEnabled ? 1 : 0);
            sdfShader.SetFloat("cloudShadowStrength", clouds?.cloudShadowStrength ?? 0.55f);
            sdfShader.SetFloat("skyAmbientGain", SkyAmbientGain);
        }
    }
}
