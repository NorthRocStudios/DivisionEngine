//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering.Atmosphere;
using DivisionEngine.Rendering.Ocean;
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
        private const int CloudBaseNoiseSize = 64;
        private const int CloudDetailNoiseSize = 32;
        private const int CloudWispNoiseSize = 32;
        private const int CloudCurlNoiseSize = 128;
        private const int AtmosphereAerialSize = 32;
        private const int AtmosphereSkyIrradianceWidth = 32;
        private const int AtmosphereSkyIrradianceHeight = 16;
        private const float CloudShadowWorldKm = 16f;

        // Sun shaft tuning constants (host-side so the shader stays a pure kernel).
        private const float SunShaftThreshold = 0.45f;
        private const float SunShaftRange = 0.60f;
        private const float SunShaftFacingLow = 0.35f;
        private const float SunShaftFacingHigh = 0.85f;
        private const int SunShaftSampleCount = 32;
        private const float SunShaftDecay = 0.35f;
        private const float SunShaftBias = 0.0f;
        private const float SunShaftBlurGain = 1.0f;
        private const float SunShaftGain = 1.0f;
        private const float SunShaftRadialFade = 1.0f;
        // Sun screen-position gate: NDC margin outside the viewport that still runs the pass.
        private const float SunShaftScreenMarginNdc = 1.5f;

        private RWTexture2D<float4>? atmosphereTransmittanceLut;
        private RWTexture2D<float4>? atmosphereMultiScatterLut;
        private RWTexture2D<float4>? atmosphereSkyViewLut;
        private RWTexture2D<float4>? atmosphereClearSkyViewLut;
        private RWTexture2D<float4>? atmosphereSkyIrradianceLut;
        private RWTexture2D<float4>? cloudShadowMap;
        private RWTexture2D<float4>? atmosphereCompositeTex;
        private RWTexture3D<float4>? atmosphereAerialPerspectiveLut;
        // Screen-space sun shafts: half-res mask + radial blur, full-res additive
        // composite. Allocated lazily only while the effect is on and the sun is in view.
        private RWTexture2D<float>? sunShaftMaskTex;
        private RWTexture2D<float>? sunShaftBlurTex;
        private RWTexture2D<float4>? sunShaftTex;

        private RWTexture3D<float4>? cloudBaseNoiseVolume;
        private RWTexture3D<float4>? cloudDetailNoiseVolume;
        private RWTexture3D<float4>? cloudWispNoiseVolume;
        private RWTexture2D<float4>? cloudCurlNoiseTexture;
        private RWTexture2D<float4>? atmosphereDummyLut;
        private StructuredBuffer<CloudLayerDTO>? cloudLayersBuffer;
        private bool cloudNoiseBuilt;

        // Cloud temporal accumulation (screen-space sky pass). History stores ONLY the
        // cloud contribution: RGB = additive cloud delta (composite - clear sky), A = cloud
        // transmittance; the companion meta target stores the sample count / 32 (0 = invalid).
        // The clear sky, sun disc and Hillaire atmosphere are never written into history.
        private RWTexture2D<float4>? atmosphereCloudHistoryA;
        private RWTexture2D<float4>? atmosphereCloudHistoryB;
        private RWTexture2D<float4>? atmosphereCloudHistoryMetaA;
        private RWTexture2D<float4>? atmosphereCloudHistoryMetaB;
        // Trace->Resolve split: raw cloud C/T (RGBA32F: rgb=C, a=T) and the packed
        // mean depths (RGBA32F: x=reprojection km, y=aerial km, z=aerial valid, w=0). They are
        // per-frame scratch (no history); atmosphereCloudRawParkTex is the 1x1 dummy that
        // parks the unused SRV/UAV field of each pair so DivisionShader never sees one
        // resource as both SRV and UAV in the same dispatch.
        private RWTexture2D<float4>? atmosphereCloudRawTex;
        private RWTexture2D<float4>? atmosphereCloudRawDepthTex;
        private RWTexture2D<float4>? atmosphereCloudRawParkTex;
        private int atmosphereCloudHistoryFlip;
        private bool atmosphereCloudHistoryReady;
        private bool atmosphereHasPreviousCloudCamera;
        private CameraFrame atmospherePreviousCloudCamera;
        private int atmosphereCloudHistorySignature;
        private bool atmosphereCloudHistorySignatureSet;
        private int atmosphereLastCloudFrameIndex = int.MinValue;
        // Last cloud trace scale/size reported to the log (one line per change).
        private float atmosphereCloudLoggedScale = -1f;
        private int atmosphereCloudLoggedW;
        private int atmosphereCloudLoggedH;
        // Atmosphere LUT cadence cache state. The signature is computed from the
        // atmosphere/cloud inputs but deliberately NOT cloudTime (that is the N-frame cloud
        // staleness the cadence buys). A signature change or the first frame forces an immediate
        // rebuild; LUT reallocation clears the signature set flag.
        private int atmosphereLutCadenceSignature;
        private bool atmosphereLutCadenceSignatureSet;
        private int atmosphereLutCadenceCallIndex;
        private int atmosphereLutCadenceLastRebuildCall;
        private long atmosphereLutCadenceRebuilds;
        private long atmosphereLutCadenceSkips;
        private const float CloudHistoryWeightCap = 0.90f;
        private const float CloudTemporalClipKDefault = 1.5f;
        // Depth-gate fallback: tol 1.0 chosen from the walk trials (tol .25/.5 over-rejected).
        private const float CloudTemporalDepthToleranceDefault = 1.0f;
        private const float CloudTemporalDepthWeightDefault = 0f;
        private const float CloudHistoryRotationFullDegrees = 0.4f;
        private const float CloudHistoryRotationLimitDegrees = 4f;
        private const float CloudHistoryParallaxLimitDegrees = 1f;
        // 4 = static hardware cloud-noise sampler (bumped on the shader change).
        // 5 = mean-depth meta.y (km): historyMeta.y stores the previous frame's mean cloud depth.
        // 6 = the anvil field is part of the layer DTO and history key.
        // 7 = cloud trace resolution scale is part of the history key.
        // 8 = tier footprint LOD bias + light-tap cap are part of the history key.
        // 9 = cloud-lighting settings: cloudMsOctaves + cloudLightConeTapMult are history inputs.
        // 10 = cloud ray origins use the unclamped camera altitude; underwater pixels skip clouds.
        private const int CloudHistorySchema = 10;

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
            float lighting, int steps, float anvil)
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
                anvil = anvil,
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
                clouds.cloud0Steps, clouds.cloud0Anvil));
            if (count > 1) layers.Add(ToCloudLayerDto(clouds.cloud1Enabled, clouds.cloud1Kind,
                clouds.cloud1Coverage, clouds.cloud1Density, clouds.cloud1BaseAltitude, clouds.cloud1Thickness,
                clouds.cloud1Scale, clouds.cloud1DetailScale, clouds.cloud1Speed, clouds.cloud1Seed,
                clouds.cloud1Anisotropy, clouds.cloud1Erosion, clouds.cloud1Warp, clouds.cloud1Lighting,
                clouds.cloud1Steps, clouds.cloud1Anvil));
            if (count > 2) layers.Add(ToCloudLayerDto(clouds.cloud2Enabled, clouds.cloud2Kind,
                clouds.cloud2Coverage, clouds.cloud2Density, clouds.cloud2BaseAltitude, clouds.cloud2Thickness,
                clouds.cloud2Scale, clouds.cloud2DetailScale, clouds.cloud2Speed, clouds.cloud2Seed,
                clouds.cloud2Anisotropy, clouds.cloud2Erosion, clouds.cloud2Warp, clouds.cloud2Lighting,
                clouds.cloud2Steps, clouds.cloud2Anvil));
            if (count > 3) layers.Add(ToCloudLayerDto(clouds.cloud3Enabled, clouds.cloud3Kind,
                clouds.cloud3Coverage, clouds.cloud3Density, clouds.cloud3BaseAltitude, clouds.cloud3Thickness,
                clouds.cloud3Scale, clouds.cloud3DetailScale, clouds.cloud3Speed, clouds.cloud3Seed,
                clouds.cloud3Anisotropy, clouds.cloud3Erosion, clouds.cloud3Warp, clouds.cloud3Lighting,
                clouds.cloud3Steps, clouds.cloud3Anvil));
            return layers.ToArray();
        }

        /// <summary>Ensures the LUT textures exist on the current context (sky-view and cloud-shadow sized per tier).</summary>
        private void EnsureAtmosphereLutResources(CloudQualityBudget budget)
        {
            if (Context == null) return;
            // Sky-view + cloud-shadow LUTs are sized per quality tier. Consumers sample
            // them by normalized UV (sky-view internally via the sky-view size uniforms), so
            // only the texture dimensions change. Recreate on a tier change and force a rebuild.
            if (atmosphereSkyViewLut == null || atmosphereSkyViewLut.Width != budget.SkyViewWidth ||
                atmosphereSkyViewLut.Height != budget.SkyViewHeight || atmosphereClearSkyViewLut == null ||
                atmosphereClearSkyViewLut.Width != budget.SkyViewWidth ||
                atmosphereClearSkyViewLut.Height != budget.SkyViewHeight)
            {
                SafeDispose(atmosphereSkyViewLut, nameof(atmosphereSkyViewLut));
                SafeDispose(atmosphereClearSkyViewLut, nameof(atmosphereClearSkyViewLut));
                atmosphereSkyViewLut = Context.CreateRWTexture2D<float4>(budget.SkyViewWidth, budget.SkyViewHeight);
                atmosphereClearSkyViewLut = Context.CreateRWTexture2D<float4>(budget.SkyViewWidth, budget.SkyViewHeight);
                atmosphereLutCadenceSignatureSet = false;
            }
            if (cloudShadowMap == null || cloudShadowMap.Width != budget.CloudShadowMapSize)
            {
                SafeDispose(cloudShadowMap, nameof(cloudShadowMap));
                cloudShadowMap = Context.CreateRWTexture2D<float4>(budget.CloudShadowMapSize, budget.CloudShadowMapSize);
                atmosphereLutCadenceSignatureSet = false;
            }
            atmosphereTransmittanceLut ??= Context.CreateRWTexture2D<float4>(
                AtmosphereTransmittanceWidth, AtmosphereTransmittanceHeight);
            atmosphereMultiScatterLut ??= Context.CreateRWTexture2D<float4>(
                AtmosphereMultiScatterSize, AtmosphereMultiScatterSize);
            atmosphereSkyIrradianceLut ??= Context.CreateRWTexture2D<float4>(
                AtmosphereSkyIrradianceWidth, AtmosphereSkyIrradianceHeight);
            cloudCurlNoiseTexture ??= Context.CreateRWTexture2D<float4>(CloudCurlNoiseSize, CloudCurlNoiseSize);
            atmosphereAerialPerspectiveLut ??= Context.CreateRWTexture3D<float4>(
                AtmosphereAerialSize, AtmosphereAerialSize, AtmosphereAerialSize);
            cloudBaseNoiseVolume ??= Context.CreateRWTexture3D<float4>(
                CloudBaseNoiseSize, CloudBaseNoiseSize, CloudBaseNoiseSize);
            cloudDetailNoiseVolume ??= Context.CreateRWTexture3D<float4>(
                CloudDetailNoiseSize, CloudDetailNoiseSize, CloudDetailNoiseSize);
            cloudWispNoiseVolume ??= Context.CreateRWTexture3D<float4>(
                CloudWispNoiseSize, CloudWispNoiseSize, CloudWispNoiseSize);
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
            SafeDispose(sunShaftMaskTex, nameof(sunShaftMaskTex));
            SafeDispose(sunShaftBlurTex, nameof(sunShaftBlurTex));
            SafeDispose(sunShaftTex, nameof(sunShaftTex));
            atmosphereLutCadenceSignatureSet = false;
            atmosphereLutCadenceCallIndex = 0;
            atmosphereLutCadenceLastRebuildCall = 0;
            atmosphereLutCadenceRebuilds = 0;
            atmosphereLutCadenceSkips = 0;
            SafeDispose(atmosphereCloudHistoryA, nameof(atmosphereCloudHistoryA));
            SafeDispose(atmosphereCloudHistoryB, nameof(atmosphereCloudHistoryB));
            SafeDispose(atmosphereCloudHistoryMetaA, nameof(atmosphereCloudHistoryMetaA));
            SafeDispose(atmosphereCloudHistoryMetaB, nameof(atmosphereCloudHistoryMetaB));
            atmosphereCloudHistoryA = null;
            atmosphereCloudHistoryB = null;
            atmosphereCloudHistoryMetaA = null;
            atmosphereCloudHistoryMetaB = null;
            // Split raw targets + park dummy.
            SafeDispose(atmosphereCloudRawTex, nameof(atmosphereCloudRawTex));
            SafeDispose(atmosphereCloudRawDepthTex, nameof(atmosphereCloudRawDepthTex));
            SafeDispose(atmosphereCloudRawParkTex, nameof(atmosphereCloudRawParkTex));
            atmosphereCloudRawTex = null;
            atmosphereCloudRawDepthTex = null;
            atmosphereCloudRawParkTex = null;
            ResetCloudHistoryState();
            sunShaftMaskTex = null;
            sunShaftBlurTex = null;
            sunShaftTex = null;
            SafeDispose(cloudBaseNoiseVolume, nameof(cloudBaseNoiseVolume));
            SafeDispose(cloudDetailNoiseVolume, nameof(cloudDetailNoiseVolume));
            SafeDispose(cloudWispNoiseVolume, nameof(cloudWispNoiseVolume));
            SafeDispose(cloudCurlNoiseTexture, nameof(cloudCurlNoiseTexture));
            SafeDispose(atmosphereDummyLut, nameof(atmosphereDummyLut));
            SafeDispose(cloudLayersBuffer, nameof(cloudLayersBuffer));
            cloudBaseNoiseVolume = null;
            cloudDetailNoiseVolume = null;
            cloudWispNoiseVolume = null;
            cloudCurlNoiseTexture = null;
            atmosphereDummyLut = null;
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
        /// draws a planet limb and spherical cloud shells; terrain is ground-path only.
        /// </summary>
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

        // Debug-only A/B switch: 1 runs the legacy single-lobe direct formula.
        // Env var only; not a CloudSettings field and not hashed into temporal state.
        private static int CloudLightLegacyDebug()
        {
            return (System.Environment.GetEnvironmentVariable("DIVISION_DEBUG_LIGHT_LEGACY") is "1" or "true") ? 1 : 0;
        }

        // Debug-only ambient-occlusion A/B switch. --cloud-ao 0|1 sets the override
        // (DivisionCli); DIVISION_DEBUG_CLOUD_AO=0 is an equivalent env fallback for ad-hoc
        // captures. null / unset = AO on. Not a CloudSettings field; its value IS hashed into
        // cloud history through CloudAoDebug() in ComputeCloudHistorySignature.
        public static bool? CloudAoOverride { get; set; }

        private static int CloudAoDebug()
        {
            if (CloudAoOverride is bool forced) return forced ? 1 : 0;
            string? env = System.Environment.GetEnvironmentVariable("DIVISION_DEBUG_CLOUD_AO");
            return env is "0" or "off" or "false" ? 0 : 1;
        }

        // Diagnostic map: when set, SkyDetailShader writes f / AO / normalized density
        // instead of colour (one-shot captures only; 0 in normal rendering).
        private static int CloudAoMapDebug()
        {
            return (System.Environment.GetEnvironmentVariable("DIVISION_DEBUG_CLOUD_AO_MAP") is "1" or "true" or "on") ? 1 : 0;
        }

        // Debug-only cloud aerial-perspective A/B switch. --cloud-aerial 0|1 sets the
        // override; DIVISION_DEBUG_CLOUD_AERIAL=0 is the env fallback. null / unset = on.
        // AP runs after the temporal resolve, so it is NOT part of the history signature.
        public static bool? CloudAerialOverride { get; set; }

        private static int CloudAerialDebug()
        {
            if (CloudAerialOverride is bool forced) return forced ? 1 : 0;
            string? env = System.Environment.GetEnvironmentVariable("DIVISION_DEBUG_CLOUD_AERIAL");
            return env is "0" or "off" or "false" ? 0 : 1;
        }

        // Diagnostic map: cloud mean depth / Tf / opacity instead of colour.
        private static int CloudAerialMapDebug()
        {
            return (System.Environment.GetEnvironmentVariable("DIVISION_DEBUG_CLOUD_AERIAL_MAP") is "1" or "true" or "on") ? 1 : 0;
        }

        // Debug-only cloud-shape-v2 A/B switch. --cloud-shape-v2 on|off sets the
        // override; DIVISION_DEBUG_CLOUD_SHAPE=0 is the env fallback. null / unset = on.
        // Not a CloudSettings field; its value IS hashed into cloud history through
        // CloudShapeV2Debug() in ComputeCloudHistorySignature (it changes C/T).
        public static bool? CloudShapeV2Override { get; set; }

        private static int CloudShapeV2Debug()
        {
            if (CloudShapeV2Override is bool forced) return forced ? 1 : 0;
            string? env = System.Environment.GetEnvironmentVariable("DIVISION_DEBUG_CLOUD_SHAPE");
            return env is "0" or "off" or "false" ? 0 : 1;
        }

        // Debug-only shared-layer union A/B switch. --cloud-layer-union on|off sets
        // the override; DIVISION_DEBUG_CLOUD_LAYER_UNION=0 is the env fallback. null / unset
        // = on. Not a CloudSettings field; its value IS hashed into cloud history through
        // CloudLayerUnionDebug() in ComputeCloudHistorySignature (it changes C/T).
        public static bool? CloudLayerUnionOverride { get; set; }

        private static int CloudLayerUnionDebug()
        {
            if (CloudLayerUnionOverride is bool forced) return forced ? 1 : 0;
            string? env = System.Environment.GetEnvironmentVariable("DIVISION_DEBUG_CLOUD_LAYER_UNION");
            return env is "0" or "off" or "false" ? 0 : 1;
        }

        // Debug-only A/B switch for the depth-aware cloud history
        // reprojection: DIVISION_DEBUG_CLOUD_REPROJ=0 restores the old infinity (basis-only)
        // reprojection exactly. Env only; not part of the history signature.
        private static int CloudReprojDebug()
        {
            string? env = System.Environment.GetEnvironmentVariable("DIVISION_DEBUG_CLOUD_REPROJ");
            return env is "0" or "off" or "false" ? 0 : 1;
        }

        // 3x3 variance clip A/B switch: --cloud-temporal-clip 0|1, default 1.
        // Env fallback DIVISION_DEBUG_CLOUD_TEMPORAL_CLIP. Debug-only; not hashed.
        public static bool? CloudTemporalClipOverride { get; set; }

        private static int CloudTemporalClipDebug()
        {
            if (CloudTemporalClipOverride is bool forced) return forced ? 1 : 0;
            string? env = System.Environment.GetEnvironmentVariable("DIVISION_DEBUG_CLOUD_TEMPORAL_CLIP");
            return env is "0" or "off" or "false" ? 0 : 1;
        }

        // Mean-depth consistency gate A/B switch: --cloud-temporal-depth 0|1, default 1.
        // Env fallback DIVISION_DEBUG_CLOUD_TEMPORAL_DEPTH. Debug-only; not hashed.
        public static bool? CloudTemporalDepthOverride { get; set; }

        private static int CloudTemporalDepthDebug()
        {
            if (CloudTemporalDepthOverride is bool forced) return forced ? 1 : 0;
            string? env = System.Environment.GetEnvironmentVariable("DIVISION_DEBUG_CLOUD_TEMPORAL_DEPTH");
            return env is "0" or "off" or "false" ? 0 : 1;
        }

        // Depth-gate fallback trial knobs: tolerance multiplier and weight scale.
        // --cloud-temporal-depth-tolerance (default 1.0, clamp .05-2.0) and
        // --cloud-temporal-depth-weight (default 0 = reject, clamp 0-1; >0 scales the weight).
        // Env fallbacks DIVISION_DEBUG_CLOUD_TEMPORAL_DEPTH_TOL / _WEIGHT. Debug-only; not hashed.
        public static float? CloudTemporalDepthToleranceOverride { get; set; }
        public static float? CloudTemporalDepthWeightOverride { get; set; }

        private static float CloudTemporalDepthEnvFloat(string name, float fallback)
        {
            string? text = System.Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(text) &&
                float.TryParse(text, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float value) &&
                float.IsFinite(value))
                return value;
            return fallback;
        }

        private static float CloudTemporalDepthToleranceValue()
        {
            float value = CloudTemporalDepthToleranceOverride
                ?? CloudTemporalDepthEnvFloat("DIVISION_DEBUG_CLOUD_TEMPORAL_DEPTH_TOL", CloudTemporalDepthToleranceDefault);
            return Math.Clamp(value, 0.05f, 2f);
        }

        private static float CloudTemporalDepthWeightValue()
        {
            float value = CloudTemporalDepthWeightOverride
                ?? CloudTemporalDepthEnvFloat("DIVISION_DEBUG_CLOUD_TEMPORAL_DEPTH_WEIGHT", CloudTemporalDepthWeightDefault);
            return Math.Clamp(value, 0f, 1f);
        }

        // Clip sigma multiplier (--cloud-temporal-clip-k, default 1.5, clamped .5-3).
        public static float? CloudTemporalClipKOverride { get; set; }

        private static float CloudTemporalClipKValue()
        {
            return Math.Clamp(CloudTemporalClipKOverride ?? CloudTemporalClipKDefault, 0.5f, 3f);
        }

        // Steady-history weight cap (--cloud-history-weight-cap, default .90, clamped
        // .5-.94). Clip off keeps the legacy .90 cap unless an explicit override is given.
        public static float? CloudHistoryWeightCapOverride { get; set; }

        private static float CloudHistoryWeightCapValue()
        {
            return Math.Clamp(CloudHistoryWeightCapOverride ?? CloudHistoryWeightCap, 0.5f, 0.94f);
        }

        // A/B switch: --cloud-sky-legacy 1 runs the legacy single Execute kernel.
        // Env fallback DIVISION_DEBUG_CLOUD_SKY_LEGACY; default 0 = TraceClouds -> ResolveClouds.
        public static bool? CloudSkyLegacyOverride { get; set; }

        private static int CloudSkyLegacyDebug()
        {
            if (CloudSkyLegacyOverride is bool forced) return forced ? 1 : 0;
            string? env = System.Environment.GetEnvironmentVariable("DIVISION_DEBUG_CLOUD_SKY_LEGACY");
            return env is "1" or "on" or "true" or "yes" ? 1 : 0;
        }

        // Cloud trace resolution scale (--cloud-res 0.5|0.75|1; default 1 = full-res,
        // the pre-09 kernel path). Env fallback DIVISION_DEBUG_CLOUD_RES. Only the trace is
        // scaled: ResolveClouds stays full-res. Clamped .5-1. Affects cloud C/T, so the
        // requested scale is part of ComputeCloudHistorySignature.
        public static float? CloudResolutionScaleOverride { get; set; }

        // When no explicit --cloud-res override is given, the trace scale comes from the
        // CloudQualityBudget (Low 0.5, Medium/High 1.0). --cloud-res still wins over the tier.
        private static float CloudResolutionScaleValue(CloudQualityBudget budget)
        {
            float? forced = CloudResolutionScaleOverride;
            if (forced is null)
            {
                string? text = System.Environment.GetEnvironmentVariable("DIVISION_DEBUG_CLOUD_RES");
                if (!string.IsNullOrEmpty(text) &&
                    float.TryParse(text, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out float envValue) &&
                    float.IsFinite(envValue))
                    forced = envValue;
            }
            float value = forced ?? budget.CloudResolutionScale;
            if (!float.IsFinite(value)) return 1f;
            value = Math.Clamp(value, 0.5f, 1f);
            // Snap the (0.999, 1) band to exact 1 so host and shader agree on the full-res branch.
            return value > 0.999f ? 1f : value;
        }

        // Atmosphere LUT cadence override (--lut-cadence 1|2|4; 1 = rebuild every frame,
        // the Legacy default). null = per-tier default (Low 2, Medium/High 1). Env fallback
        // DIVISION_DEBUG_LUT_CADENCE. Only the cloud-bearing sky-view/irradiance/shadow LUTs are
        // gated; transmittance, multiple scattering and aerial perspective rebuild every frame.
        public static int? AtmosphereLutCadenceOverride { get; set; }

        private static int AtmosphereLutCadenceValue(CloudQualityBudget budget)
        {
            if (AtmosphereLutCadenceOverride is int forced) return Math.Clamp(forced, 1, 4);
            string? text = System.Environment.GetEnvironmentVariable("DIVISION_DEBUG_LUT_CADENCE");
            if (int.TryParse(text, out int envValue)) return Math.Clamp(envValue, 1, 4);
            return Math.Clamp(budget.LutCadence, 1, 4);
        }

        /// <summary>
        /// Requests the heavy atmosphere, cloud, sun-shaft, sky-detail and ocean shaders a
        /// frame will use on background workers before the frame takes <see cref="SyncLock"/>.
        /// The same gates as the passes decide what is requested; the passes themselves only
        /// bind already-installed shaders (<see cref="GetCachedShader"/>), so a cold first
        /// frame never stalls the editor or the render lock inside DXC. Returns true when every
        /// requested shader is installed; false means skip this frame (editor) or keep waiting
        /// (headless).
        /// </summary>
        private bool EnsureAtmosphereAndOceanShadersReady(SDFWorldDTO worldData, int texWidth, int texHeight)
        {
            // Every heavy pass in this set is Procedural-sky only; Solid/Gradient/HDRI frames
            // keep their existing synchronous path for the small post-processing shaders.
            if (worldData.skyType != (int)Components.Environment.SkyType.Procedural) return true;

            ShaderFlags flags = ResolveDefaultShaderFlags();
            bool allReady = true;
            void Require(Type shaderType)
            {
                if (!EnsureShaderReady(shaderType, flags)) allReady = false;
            }

            // The LUTs rebuild every frame; the cloud noise volumes build once on the first
            // procedural frame, independently of whether clouds are enabled.
            Require(typeof(AtmosphereLutsShader));
            if (!cloudNoiseBuilt) Require(typeof(CloudNoiseShader));
            if (IsOrbitalView(worldData)) return allReady; // orbital sky shares the LUT shader

            // Mirrors the sky-detail call site (debug views, CTSS debug views and ocean debug
            // views replace or bypass the composite) without allocating frame targets.
            bool skyDetailWillRun = CurrentDebugMode == DebugMode.None && OceanDebugView == 0 &&
                !OceanFluidAovActive;
            if (skyDetailWillRun)
            {
                var (camera, _, _) = FindPostProcessCamera();
                bool ctssDebugView = camera is { enableCtss: true } &&
                    (camera.debugCTSS == Camera.AntiAliasingDebugMode.CtssSamples ||
                     camera.debugCTSS == Camera.AntiAliasingDebugMode.CtssCoverage);
                skyDetailWillRun = !ctssDebugView;
            }
            if (skyDetailWillRun)
            {
                Require(typeof(SkyDetailShader));
                if (SunShaftsEligible(worldData, texWidth, texHeight, out _))
                {
                    Require(typeof(SunShaftMaskShader));
                    Require(typeof(SunShaftBlurShader));
                    Require(typeof(SunShaftCompositeShader));
                }
            }

            // Same eligibility as OceanPassEnabled, without its render-target checks (the
            // first preflight runs before the frame targets are allocated).
            if (OceanPassEligible(worldData))
            {
                // The ocean pass owns the spectral FFT generation and the optional
                // persistent foam state, so request those with the surface shader.
                Require(typeof(OceanSeascapeShader));
                Require(typeof(OceanSpectrumFftShader));
                Components.OceanSettings? ocean = GetActiveOceanSettings();
                if (ocean is not null && ocean.oceanFoamState && ocean.oceanFoam > 0f &&
                    OceanFoamStateResolutionFor(ocean.oceanQuality) > 0)
                    Require(typeof(OceanFoamStateShader));
                // Opt-in FLIP/APIC Ocean Fluid: its solver and liquid pass compile their own
                // shader set inside the ocean pass, so request it here too rather than
                // letting an enabled fluid scene stall the first frame in DXC.
                if (ocean is { oceanFluidEnabled: true })
                {
                    foreach (Type fluidShader in OceanFluidFirstFrameShaders) Require(fluidShader);
                }
            }
            return allReady;
        }

        /// <summary>
        /// The Ocean Fluid shader set (solver, feedback transport, SDF build and liquid
        /// pass). Requested on background workers by the first-frame preflight when the
        /// active ocean has Ocean Fluid enabled; the simulation passes themselves keep their
        /// <see cref="GetShader"/> fallbacks for late re-enables and reloads.
        /// </summary>
        private static readonly Type[] OceanFluidFirstFrameShaders =
        [
            typeof(OceanFluidOuterShader),
            typeof(OceanFluidInitParticlesShader),
            typeof(OceanFluidClearShader),
            typeof(OceanFluidP2GShader),
            typeof(OceanFluidAnalyzeShader),
            typeof(OceanFluidDivergenceShader),
            typeof(OceanFluidPcgShader),
            typeof(OceanFluidPcgFinalizeShader),
            typeof(OceanFluidProjectShader),
            typeof(OceanFluidParticleUpdateShader),
            typeof(OceanFluidSdfScatterShader),
            typeof(OceanFluidSdfFinalizeShader),
            typeof(OceanFluidInjectShader),
            typeof(OceanFluidFeedbackClearShader),
            typeof(OceanFluidFeedbackPrepareShader),
            typeof(OceanFluidFeedbackScatterShader),
            typeof(OceanFluidFeedbackDriveShader),
            typeof(OceanFluidFeedbackWaveShader),
            typeof(OceanFluidFeedbackSurfaceShader),
            typeof(OceanFluidRenderShader),
            typeof(OceanFluidDebugSliceShader),
            typeof(OceanFluidDebugOverlayShader),
        ];

        /// <summary>
        /// Builds the transmittance, multiple-scattering, sky-view and aerial-perspective
        /// LUTs for the active environment when it uses the Procedural sky type.
        /// </summary>
        /// <returns>True when the LUTs were dispatched this frame.</returns>
        private bool BuildAtmosphereLuts(SDFWorldDTO worldData, int texWidth, int texHeight, int frameIndex,
            GpuTimingCapture? gpuTiming = null)
        {
            Components.CloudSettings? clouds = GetActiveCloudSettings();
            CloudLayerDTO[] cloudLayerData = GetCloudLayerData(clouds);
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
            // Tier settings apply only when clouds are actually on. Clouds-off or a
            // no-active-layer world falls back to Medium exactly (clear-sky byte identity).
            bool tierActive = clouds != null && clouds.cloudsEnabled && anyEnabledLayer;
            CloudQualityBudget budget = tierActive
                ? CloudQualityBudget.For(clouds!.cloudQuality) : CloudQualityBudget.Medium;
            EnsureAtmosphereLutResources(budget);
            if (Context == null || atmosphereTransmittanceLut == null || atmosphereMultiScatterLut == null ||
                atmosphereSkyViewLut == null || atmosphereAerialPerspectiveLut == null)
                return false;
            if (worldData.skyType != (int)Components.Environment.SkyType.Procedural)
                return false;

            // Compiled on a background worker by the first-frame preflight; if a reload
            // removed it, skip the LUT build rather than compiling inside the frame.
            DivisionShader? shader = GetCachedShader(typeof(AtmosphereLutsShader));
            if (shader is null) return false;
            Components.Environment? env = GetActiveAtmosphereEnvironment();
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
            // Clouds use the true camera radius so their shells stay at world altitude even
            // when the camera is below the sea-level datum. The clear-sky atmosphere (sky-view
            // and the aerial-perspective volume) keeps the clamped radius so the Hillaire
            // march always starts at or above the surface.
            float cloudViewHeightKm = math.length(planetPosKm);
            float viewHeightKm = cloudViewHeightKm;
            if (viewHeightKm <= bottomKm) viewHeightKm = bottomKm + 0.002f;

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
            shader.SetFloat("cloudViewHeight", cloudViewHeightKm);
            shader.SetInt("orbitalView", orbital ? 1 : 0);
            shader.SetFloat("sunDiscSize", MathF.Max(worldData.sunDiscSize, 1e-4f));
            shader.SetFloat("sunFalloff", MathF.Max(worldData.sunFalloff, 1e-4f));
            shader.SetFloat("width", texWidth);
            shader.SetFloat("height", texHeight);
            shader.SetFloat("aspect", texWidth / (float)texHeight);
            shader.SetFloat("camScreenDist", worldData.camScreenDist);
            // Cloud LUT builders use the 256-high view scale for their footprint LOD.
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
            cloudLayersBuffer.SetData(cloudLayerData);
            if (!cloudNoiseBuilt)
            {
                // Compiled on a background worker by the first-frame preflight; if a reload
                // removed it, skip the LUT build rather than compiling inside the frame.
                DivisionShader? noiseShader = GetCachedShader(typeof(CloudNoiseShader));
                if (noiseShader is null) return false;
                noiseShader.SetRWTexture3D("baseNoise", cloudBaseNoiseVolume);
                noiseShader.SetRWTexture3D("detailNoise", cloudDetailNoiseVolume);
                noiseShader.SetRWTexture3D("wispNoise", cloudWispNoiseVolume);
                noiseShader.SetRWTexture2D("curlNoise", cloudCurlNoiseTexture);
                // Optional one-time noise-build timing (env-gated, not hashed).
                bool noiseTiming = System.Environment.GetEnvironmentVariable("DIVISION_DEBUG_CLOUD_NOISE_TIMING") == "1";
                System.Diagnostics.Stopwatch? noiseWatch = noiseTiming ? new System.Diagnostics.Stopwatch() : null;
                if (noiseTiming) { Context!.DirectQueue.WaitIdle(); noiseWatch!.Start(); }
                noiseShader.Dispatch(noiseShader.FindKernel("BuildBase"),
                    (uint)(CloudBaseNoiseSize / 4), (uint)(CloudBaseNoiseSize / 4), (uint)(CloudBaseNoiseSize / 4));
                if (noiseTiming) { Context!.DirectQueue.WaitIdle(); Console.WriteLine($"cloudnoise: base {CloudBaseNoiseSize}^3 {noiseWatch!.Elapsed.TotalMilliseconds:F2} ms"); noiseWatch.Restart(); }
                noiseShader.Dispatch(noiseShader.FindKernel("BuildDetail"),
                    (uint)(CloudDetailNoiseSize / 4), (uint)(CloudDetailNoiseSize / 4), (uint)(CloudDetailNoiseSize / 4));
                if (noiseTiming) { Context!.DirectQueue.WaitIdle(); Console.WriteLine($"cloudnoise: detail {CloudDetailNoiseSize}^3 {noiseWatch!.Elapsed.TotalMilliseconds:F2} ms"); noiseWatch.Restart(); }
                noiseShader.Dispatch(noiseShader.FindKernel("BuildWisp"),
                    (uint)(CloudWispNoiseSize / 4), (uint)(CloudWispNoiseSize / 4), (uint)(CloudWispNoiseSize / 4));
                if (noiseTiming) { Context!.DirectQueue.WaitIdle(); Console.WriteLine($"cloudnoise: wisp {CloudWispNoiseSize}^3 {noiseWatch!.Elapsed.TotalMilliseconds:F2} ms"); noiseWatch.Restart(); }
                noiseShader.Dispatch2D(noiseShader.FindKernel("BuildCurl"), CloudCurlNoiseSize, CloudCurlNoiseSize);
                if (noiseTiming) { Context!.DirectQueue.WaitIdle(); Console.WriteLine($"cloudnoise: curl {CloudCurlNoiseSize}^2 {noiseWatch!.Elapsed.TotalMilliseconds:F2} ms"); noiseWatch.Stop(); }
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
            // Cloud-lighting tuning fields (CloudSettings): octaves + cone tap multiplier.
            shader.SetInt("cloudMsOctaves", System.Math.Clamp(clouds?.cloudMsOctaves ?? 4, 1, 8));
            shader.SetInt("cloudLightConeTapMult", System.Math.Clamp(clouds?.cloudLightConeTapMult ?? 2, 1, 4));
            shader.SetInt("cloudLightLegacy", CloudLightLegacyDebug());
            shader.SetInt("cloudAo", CloudAoDebug());
            shader.SetInt("cloudShapeV2", CloudShapeV2Debug());
            shader.SetInt("cloudLayerUnion", CloudLayerUnionDebug());
            shader.SetFloat("cloudDetailWisp", clouds?.cloudDetailWisp ?? 0.35f);
            shader.SetTexture3D("cloudBaseNoise", cloudBaseNoiseVolume);
            shader.SetTexture3D("cloudDetailNoise", cloudDetailNoiseVolume);
            shader.SetTexture3D("cloudWispNoise", cloudWispNoiseVolume);
            shader.SetTexture2D("cloudCurlNoise", cloudCurlNoiseTexture);
            shader.SetStructuredBuffer("cloudLayers", cloudLayersBuffer);
            // Tier uniforms: footprint LOD bias, light-cone tap cap, sky-view and
            // cloud-shadow LUT dimensions (the shader bounds + manual sky-view bilinear use
            // the uniforms instead of the old fixed 512/256 constants).
            shader.SetFloat("cloudLodBias", budget.LodBias);
            shader.SetInt("cloudLightTapCap", budget.LightTapCap);
            shader.SetInt("skyViewWidth", budget.SkyViewWidth);
            shader.SetInt("skyViewHeight", budget.SkyViewHeight);
            shader.SetInt("cloudShadowSize", budget.CloudShadowMapSize);

            // LUT cadence: only the cloud-bearing sky-view, irradiance and shadow-map
            // rebuilds are gated: the expensive part (~1.5-2 ms). Their cadence key covers
            // every input except cloudTime (the N-frame cloud advection lag is the trade); a
            // key change or the first frame rebuilds immediately. Transmittance, multiple
            // scattering and the camera-frustum aerial perspective stay per-frame.
            int lutCadence = orbital ? 1 : AtmosphereLutCadenceValue(budget);
            HashCode cadenceHash = new();
            cadenceHash.Add(ComputeCloudHistorySignature(worldData, env, clouds, cloudLayerData));
            // Cloud shells are anchored at world altitude, so the true (unclamped) camera
            // radius is what changes the clouds baked into the sky-view LUT.
            cadenceHash.Add(BitConverter.SingleToInt32Bits(cloudViewHeightKm));
            cadenceHash.Add(BitConverter.SingleToInt32Bits(planetPosKm.x));
            cadenceHash.Add(BitConverter.SingleToInt32Bits(planetPosKm.z));
            cadenceHash.Add(BitConverter.SingleToInt32Bits(worldData.mieAnisotropy));
            // Sky-view cloud footprint depends on camScreenDist (FOV); a FOV change must rebuild.
            cadenceHash.Add(BitConverter.SingleToInt32Bits(worldData.camScreenDist));
            cadenceHash.Add(budget.SkyViewWidth); cadenceHash.Add(budget.SkyViewHeight);
            cadenceHash.Add(budget.CloudShadowMapSize);
            cadenceHash.Add(budget.LightTapCap);
            cadenceHash.Add(BitConverter.SingleToInt32Bits(budget.LodBias));
            cadenceHash.Add(CloudLightLegacyDebug());
            int lutSignature = cadenceHash.ToHashCode();
            int cadenceCallIndex = atmosphereLutCadenceCallIndex++;
            bool lutRebuild = lutCadence <= 1 || !atmosphereLutCadenceSignatureSet ||
                lutSignature != atmosphereLutCadenceSignature ||
                cadenceCallIndex - atmosphereLutCadenceLastRebuildCall >= lutCadence;

            int transmittanceKernel = shader.FindKernel("BuildTransmittance");
            if (transmittanceKernel >= 0)
                TimedDispatch2D(gpuTiming, shader, transmittanceKernel,
                    AtmosphereTransmittanceWidth, AtmosphereTransmittanceHeight,
                    GpuTimingCapture.SlotBuildTransmittance);

            int multiKernel = shader.FindKernel("BuildMultipleScattering");
            if (multiKernel >= 0)
                TimedDispatch2D(gpuTiming, shader, multiKernel,
                    AtmosphereMultiScatterSize, AtmosphereMultiScatterSize,
                    GpuTimingCapture.SlotBuildMultipleScattering);

            if (lutRebuild)
            {
                // Sky-view cloud density footprint tracks the tier sky-view height
                // (Medium: 256, exactly the old constant); the shadow map uses its own size.
                shader.SetFloat("cloudLodResolution", budget.SkyViewHeight);
                // The sky-view cloud path is world-anchored for this dispatch only; the
                // shadow map / orbital paths already use world XZ, so the offset is reset after.
                shader.SetVector("cloudWorldOffset", orbital ? new float2(0f, 0f)
                    : new float2(worldData.cameraOrigin.x, worldData.cameraOrigin.z) * 0.001f);
                int skyViewKernel = shader.FindKernel("BuildSkyView");
                if (skyViewKernel >= 0)
                    TimedDispatch2D(gpuTiming, shader, skyViewKernel,
                        budget.SkyViewWidth, budget.SkyViewHeight,
                        GpuTimingCapture.SlotBuildSkyView);
                shader.SetVector("cloudWorldOffset", new float2(0f, 0f));

                int irradianceKernel = shader.FindKernel("BuildSkyIrradiance");
                if (irradianceKernel >= 0)
                    TimedDispatch2D(gpuTiming, shader, irradianceKernel,
                        AtmosphereSkyIrradianceWidth, AtmosphereSkyIrradianceHeight,
                        GpuTimingCapture.SlotBuildSkyIrradiance);

                if (clouds != null && clouds.cloudsEnabled && clouds.cloudShadows)
                {
                    shader.SetFloat("cloudLodResolution", budget.CloudShadowMapSize);
                    int shadowKernel = shader.FindKernel("BuildCloudShadowMap");
                    if (shadowKernel >= 0)
                        TimedDispatch2D(gpuTiming, shader, shadowKernel,
                            budget.CloudShadowMapSize, budget.CloudShadowMapSize,
                            GpuTimingCapture.SlotBuildCloudShadowMap);
                }

                atmosphereLutCadenceSignature = lutSignature;
                atmosphereLutCadenceSignatureSet = true;
                atmosphereLutCadenceLastRebuildCall = cadenceCallIndex;
                atmosphereLutCadenceRebuilds++;
            }
            else
            {
                atmosphereLutCadenceSkips++;
            }

            int aerialKernel = shader.FindKernel("BuildAerialPerspective");
            if (aerialKernel >= 0)
                TimedDispatch(gpuTiming, shader, aerialKernel,
                    (uint)((AtmosphereAerialSize + 7) / 8),
                    (uint)((AtmosphereAerialSize + 7) / 8),
                    (uint)AtmosphereAerialSize, GpuTimingCapture.SlotBuildAerialPerspective);

            // Periodic summary only (every 30 calls): a per-frame line would spam the log.
            if (lutCadence > 1 && cadenceCallIndex % 30 == 0)
                Debug.Info($"Renderer: atmosphere LUT cadence {lutCadence}: frame {frameIndex} " +
                    $"{(lutRebuild ? "rebuild" : "skip")} (rebuilds {atmosphereLutCadenceRebuilds}, " +
                    $"skips {atmosphereLutCadenceSkips})");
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

        /// <summary>
        /// Ensures the per-frame raw cloud C/T + depth targets exist at the trace size.
        /// At --cloud-res < 1 their size is (ceil(W*s), ceil(H*s)); ResolveClouds still runs
        /// full-res. Reallocation resets cloud history like any other target resize.
        /// </summary>
        private bool EnsureCloudRawTargets(int rawWidth, int rawHeight)
        {
            if (Context == null) return false;
            if (atmosphereCloudRawTex != null && atmosphereCloudRawTex.Width == rawWidth &&
                atmosphereCloudRawTex.Height == rawHeight && atmosphereCloudRawDepthTex != null &&
                atmosphereCloudRawDepthTex.Width == rawWidth && atmosphereCloudRawDepthTex.Height == rawHeight &&
                atmosphereCloudRawParkTex != null)
                return true;
            SafeDispose(atmosphereCloudRawTex, nameof(atmosphereCloudRawTex));
            SafeDispose(atmosphereCloudRawDepthTex, nameof(atmosphereCloudRawDepthTex));
            SafeDispose(atmosphereCloudRawParkTex, nameof(atmosphereCloudRawParkTex));
            atmosphereCloudRawTex = Context.CreateRWTexture2D<float4>(rawWidth, rawHeight);
            atmosphereCloudRawDepthTex = Context.CreateRWTexture2D<float4>(rawWidth, rawHeight);
            atmosphereCloudRawParkTex = Context.CreateRWTexture2D<float4>(1, 1);
            atmosphereCloudHistoryFlip = 0;
            ResetCloudHistoryState();
            return true;
        }


        /// <summary>Ensures the half-res mask/blur and full-res sun-shaft output targets exist.</summary>
        private bool EnsureSunShaftTargets(int texWidth, int texHeight)
        {
            if (Context == null) return false;
            int halfWidth = (texWidth + 1) / 2;
            int halfHeight = (texHeight + 1) / 2;
            if (sunShaftMaskTex == null || sunShaftMaskTex.Width != halfWidth ||
                sunShaftMaskTex.Height != halfHeight)
            {
                SafeDispose(sunShaftMaskTex, nameof(sunShaftMaskTex));
                sunShaftMaskTex = Context.CreateRWTexture2D<float>(halfWidth, halfHeight);
            }
            if (sunShaftBlurTex == null || sunShaftBlurTex.Width != halfWidth ||
                sunShaftBlurTex.Height != halfHeight)
            {
                SafeDispose(sunShaftBlurTex, nameof(sunShaftBlurTex));
                sunShaftBlurTex = Context.CreateRWTexture2D<float>(halfWidth, halfHeight);
            }
            if (sunShaftTex == null || sunShaftTex.Width != texWidth || sunShaftTex.Height != texHeight)
            {
                SafeDispose(sunShaftTex, nameof(sunShaftTex));
                sunShaftTex = Context.CreateRWTexture2D<float4>(texWidth, texHeight);
            }
            return true;
        }

        /// <summary>
        /// Screen-space sun shafts. Runs after RunSkyDetailComposite (its cloud
        /// temporal resolve already happened) and before the denoise/tonemap resolve:
        /// half-res bright-sky mask -> half-res radial blur toward the sun -> full-res additive
        /// warm composite. Returns true when the caller should read sunShaftTex. Returns false
        /// with no allocation and no dispatch when the strength is zero, the sun is behind the
        /// camera, or its screen position is beyond the screen margin.
        /// </summary>
        private bool RunSunShafts(SDFWorldDTO worldData, int texWidth, int texHeight,
            GpuTimingCapture? gpuTiming = null)
        {
            if (Context == null || atmosphereCompositeTex == null || depthNormalsTex == null) return false;
            if (!SunShaftsEligible(worldData, texWidth, texHeight, out float strength)) return false;

            // The first-frame preflight compiles these on background workers; if a reload
            // removed one, skip the shafts rather than compiling inside the frame.
            DivisionShader? mask = GetCachedShader(typeof(SunShaftMaskShader));
            DivisionShader? blur = GetCachedShader(typeof(SunShaftBlurShader));
            DivisionShader? composite = GetCachedShader(typeof(SunShaftCompositeShader));
            if (mask is null || blur is null || composite is null) return false;

            if (!EnsureSunShaftTargets(texWidth, texHeight) || sunShaftMaskTex == null ||
                sunShaftBlurTex == null || sunShaftTex == null) return false;

            float3 sunDir = math.normalize(worldData.mainLightDir + new float3(1e-6f, 1e-6f, 1e-6f));
            float z = math.dot(sunDir, worldData.camForward);
            float aspect = texWidth / (float)texHeight;
            float ndcX = math.dot(sunDir, worldData.camRight) / (z * aspect * worldData.camScreenDist);
            float ndcY = math.dot(sunDir, worldData.camUp) / (z * worldData.camScreenDist);
            int halfWidth = (texWidth + 1) / 2;
            int halfHeight = (texHeight + 1) / 2;
            float sunNdcU = ndcX * 0.5f + 0.5f;
            float sunNdcV = ndcY * 0.5f + 0.5f;

            mask.SetFloat("width", texWidth);
            mask.SetFloat("height", texHeight);
            mask.SetFloat("aspect", aspect);
            mask.SetFloat("camScreenDist", worldData.camScreenDist);
            mask.SetFloat("threshold", SunShaftThreshold);
            mask.SetFloat("range", SunShaftRange);
            mask.SetFloat("facingLow", SunShaftFacingLow);
            mask.SetFloat("facingHigh", SunShaftFacingHigh);
            mask.SetTexture2D("composite", atmosphereCompositeTex);
            mask.SetTexture2D("depthNormals", depthNormalsTex);
            mask.SetStructuredBuffer("worldData", SDFRenderSystem.WorldDataBuffer!);
            mask.SetRWTexture2D("maskOut", sunShaftMaskTex);
            TimedDispatch2D(gpuTiming, mask, mask.FindKernel("Execute"), halfWidth, halfHeight,
                GpuTimingCapture.SlotSunShaftMask);

            blur.SetFloat("width", halfWidth);
            blur.SetFloat("height", halfHeight);
            blur.SetVector("sunScreen", new float2(sunNdcU * halfWidth, sunNdcV * halfHeight));
            blur.SetInt("sampleCount", SunShaftSampleCount);
            blur.SetFloat("decay", SunShaftDecay);
            blur.SetFloat("bias", SunShaftBias);
            blur.SetFloat("gain", SunShaftBlurGain);
            blur.SetTexture2D("maskIn", sunShaftMaskTex);
            blur.SetRWTexture2D("blurOut", sunShaftBlurTex);
            TimedDispatch2D(gpuTiming, blur, blur.FindKernel("Execute"), halfWidth, halfHeight,
                GpuTimingCapture.SlotSunShaftBlur);

            int debugView = 0;
            if (System.Environment.GetEnvironmentVariable("DIVISION_DEBUG_SUN_SHAFT_MAP") is "1" or "true")
                debugView = 1;
            else if (System.Environment.GetEnvironmentVariable("DIVISION_DEBUG_SUN_SHAFT_MASK") is "1" or "true")
                debugView = 2;

            composite.SetFloat("width", texWidth);
            composite.SetFloat("height", texHeight);
            composite.SetFloat("strength", strength);
            composite.SetFloat("gain", SunShaftGain);
            composite.SetFloat("radialFade", SunShaftRadialFade);
            composite.SetVector("sunScreen", new float2(sunNdcU * texWidth, sunNdcV * texHeight));
            composite.SetVector("sunTint", new float3(worldData.sunColor.x, worldData.sunColor.y, worldData.sunColor.z));
            composite.SetInt("debugView", debugView);
            composite.SetTexture2D("composite", atmosphereCompositeTex);
            composite.SetTexture2D("shaftBlur", sunShaftBlurTex);
            composite.SetTexture2D("debugMask", sunShaftMaskTex);
            composite.SetRWTexture2D("output", sunShaftTex);
            TimedDispatch2D(gpuTiming, composite, composite.FindKernel("Execute"), texWidth, texHeight,
                GpuTimingCapture.SlotSunShaftComposite);
            return true;
        }

        /// <summary>
        /// Static sun-shaft gate (strength, sun in front of the camera, on-screen margin),
        /// shared by the pass and the first-frame shader preflight. Target readiness is checked
        /// by <see cref="RunSunShafts"/> itself.
        /// </summary>
        private bool SunShaftsEligible(SDFWorldDTO worldData, int texWidth, int texHeight, out float strength)
        {
            strength = GetActiveAtmosphereEnvironment()?.sunShaftStrength ?? 0f;
            if (strength <= 0f) return false;

            float3 sunDir = math.normalize(worldData.mainLightDir + new float3(1e-6f, 1e-6f, 1e-6f));
            float z = math.dot(sunDir, worldData.camForward);
            if (z <= 1e-4f) return false;                       // sun behind the camera
            float aspect = texWidth / (float)texHeight;
            float ndcX = math.dot(sunDir, worldData.camRight) / (z * aspect * worldData.camScreenDist);
            float ndcY = math.dot(sunDir, worldData.camUp) / (z * worldData.camScreenDist);
            if (math.abs(ndcX) > SunShaftScreenMarginNdc || math.abs(ndcY) > SunShaftScreenMarginNdc)
                return false;                                   // sun far outside the screen margin
            return true;
        }
        private static int ComputeCloudHistorySignature(SDFWorldDTO w, Components.Environment? env,
            Components.CloudSettings? clouds, CloudLayerDTO[] layers)
        {
            HashCode h = new();
            h.Add(CloudHistorySchema);
            CloudQualityBudget budget = clouds != null && clouds.cloudsEnabled
                ? CloudQualityBudget.For(clouds.cloudQuality) : CloudQualityBudget.Medium;
            // Trace resolution scale changes cloud C/T -> part of the history key.
            h.Add((int)MathF.Round(CloudResolutionScaleValue(budget) * 1000f));
            // Tier-derived footprint LOD bias and light-tap cap change cloud C/T.
            h.Add((int)MathF.Round(budget.LodBias * 100f));
            h.Add(budget.LightTapCap);
            h.Add(w.mainLightDir.x); h.Add(w.mainLightDir.y); h.Add(w.mainLightDir.z);
            h.Add(w.sunColor.x); h.Add(w.sunColor.y); h.Add(w.sunColor.z);
            h.Add(w.sunIntensity); h.Add(w.atmosphereExposure); h.Add(w.sunDiscSize); h.Add(w.sunFalloff);
            h.Add(w.atmosphereDensity); h.Add(w.windDirection.x); h.Add(w.windDirection.y);
            h.Add(w.windStrength); h.Add(w.planetRadius); h.Add(w.atmosphereHeight);
            if (clouds != null)
            {
                h.Add(clouds.cloudsEnabled); h.Add((int)clouds.cloudQuality); h.Add(clouds.cloudLayerCount);
                h.Add(clouds.cloudShadows); h.Add(clouds.cloudShadowStrength);
                h.Add(clouds.cloudTemporalStrength);
                h.Add(clouds.cloudDetailWisp);
                // Cloud-lighting settings change C/T: octaves + light-cone tap multiplier.
                h.Add(clouds.cloudMsOctaves); h.Add(clouds.cloudLightConeTapMult);
            }
            // AO changes cloud in-scatter, so a runtime AO on/off toggle must
            // invalidate cloud history (one-shot A/B captures never flip it mid-run).
            h.Add(CloudAoDebug());
            // CloudShapeV2 changes the cumulus density, so it is part of the history key.
            h.Add(CloudShapeV2Debug());
            // The union-vs-mean-sort gate changes cloud C/T for multi-layer shots.
            h.Add(CloudLayerUnionDebug());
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
                h.Add(l.anvil);
            }
            return h.ToHashCode();
        }

        /// <summary>
        /// Runs the full-resolution atmosphere detail composite after the SDF pass. Cloud
        /// layers are clipped to the linear primary depth, depth-sorted, and composited over
        /// both sky and opaque pixels; geometry also receives aerial perspective. Returns true
        /// when the caller should use atmosphereCompositeTex.
        /// </summary>
        private bool RunSkyDetailComposite(SDFWorldDTO worldData, int texWidth, int texHeight, float2 jitter,
            int frameIndex, GpuTimingCapture? gpuTiming = null)
        {
            if (Context == null || renderTex == null || objectIdBuffer == null || depthNormalsTex == null ||
                materialTex == null ||
                atmosphereClearSkyViewLut == null || atmosphereTransmittanceLut == null ||
                atmosphereAerialPerspectiveLut == null || cloudBaseNoiseVolume == null ||
                cloudDetailNoiseVolume == null || cloudWispNoiseVolume == null || cloudLayersBuffer == null ||
                cloudCurlNoiseTexture == null)
                return false;

            if (!EnsureAtmosphereCompositeTarget(texWidth, texHeight) || atmosphereCompositeTex == null)
                return false;

            DivisionShader? shader = GetCachedShader(typeof(SkyDetailShader));
            if (shader is null) return false;
            // Kernel discovery: the original full-res TraceClouds/ResolveClouds stay
            // untouched (byte-identical scale 1); TraceCloudsHalf/ResolveCloudsHalf are new.
            int traceKernel = shader.FindKernel("TraceClouds");
            int resolveKernel = shader.FindKernel("ResolveClouds");
            int traceHalfKernel = shader.FindKernel("TraceCloudsHalf");
            int resolveHalfKernel = shader.FindKernel("ResolveCloudsHalf");
            int legacyKernel = shader.FindKernel("Execute");
            bool wantLegacy = CloudSkyLegacyDebug() != 0;
            Components.Environment? env = GetActiveAtmosphereEnvironment();
            Components.CloudSettings? clouds = GetActiveCloudSettings();
            CloudLayerDTO[] cloudLayerData = GetCloudLayerData(clouds);
            cloudLayersBuffer.SetData(cloudLayerData);

            float bottomKm = MathF.Max(worldData.planetRadius * 0.001f, 1f);
            float topKm = MathF.Max((worldData.planetRadius + worldData.atmosphereHeight) * 0.001f, bottomKm + 1f);
            float3 planetPosKm = new float3(worldData.cameraOrigin.x,
                worldData.cameraOrigin.y + worldData.planetRadius,
                worldData.cameraOrigin.z) * 0.001f;
            // Cloud ray origins use the true camera radius from the planet centre (never
            // clamped to the surface) so the cloud field stays at world altitude below y=0.
            float cloudViewHeightKm = math.length(planetPosKm);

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
            // Tier budget: clouds-off / no-active-layer always uses Medium exactly.
            CloudQualityBudget cloudBudget = clouds != null && clouds.cloudsEnabled && anyEnabledLayer
                ? CloudQualityBudget.For(clouds.cloudQuality) : CloudQualityBudget.Medium;
            float cloudTemporalStrength = clouds?.cloudTemporalStrength ?? 0f;
            bool temporalWanted = clouds != null && clouds.cloudsEnabled && anyEnabledLayer &&
                cloudTemporalStrength > 0f;
            if (!temporalWanted) ResetCloudHistoryState();

            // Half-res trace runs only while clouds are on with an enabled layer.
            // Clear-sky / clouds-off / no-layer paths force the full-res scale so the clear
            // Hillaire sky stays byte-identical to the pre-09 output. Debug maps and the
            // legacy Execute kernel also stay full-res.
            float requestedCloudRes = CloudResolutionScaleValue(cloudBudget);
            bool cloudHalfRes = requestedCloudRes < 0.999f && clouds != null && clouds.cloudsEnabled &&
                anyEnabledLayer && CloudSkyLegacyDebug() == 0 && CloudAoMapDebug() == 0 &&
                CloudAerialMapDebug() == 0 && traceHalfKernel >= 0 && resolveHalfKernel >= 0;
            float cloudResScale = cloudHalfRes ? requestedCloudRes : 1f;
            int cloudRawWidth = cloudHalfRes
                ? Math.Max(1, (int)MathF.Ceiling(texWidth * cloudResScale)) : texWidth;
            int cloudRawHeight = cloudHalfRes
                ? Math.Max(1, (int)MathF.Ceiling(texHeight * cloudResScale)) : texHeight;
            if (!EnsureCloudRawTargets(cloudRawWidth, cloudRawHeight) || atmosphereCloudRawTex == null ||
                atmosphereCloudRawDepthTex == null || atmosphereCloudRawParkTex == null)
                return false;
            if (atmosphereCloudLoggedScale != cloudResScale || atmosphereCloudLoggedW != cloudRawWidth ||
                atmosphereCloudLoggedH != cloudRawHeight)
            {
                atmosphereCloudLoggedScale = cloudResScale;
                atmosphereCloudLoggedW = cloudRawWidth;
                atmosphereCloudLoggedH = cloudRawHeight;
                Debug.Info($"Renderer: cloud trace resolution scale {cloudResScale:0.###} " +
                    $"({cloudRawWidth}x{cloudRawHeight} of {texWidth}x{texHeight})");
            }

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
            float cameraAltKm = cloudViewHeightKm - bottomKm;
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

            shader.SetInt("frameIndex", frameIndex);
            shader.SetInt("cloudTemporalEnabled", temporalWanted ? 1 : 0);
            shader.SetInt("historyValid", historyValid ? 1 : 0);
            shader.SetFloat("historyWeight", historyWeight);
            shader.SetInt("cloudReprojV2", CloudReprojDebug());
            // Flags: clip on by default, depth gate on by default; clip off keeps the
            // legacy .90 weight cap unless the cap was explicitly overridden.
            int cloudTemporalClip = CloudTemporalClipDebug();
            shader.SetInt("cloudTemporalClip", cloudTemporalClip);
            shader.SetFloat("cloudTemporalClipK", CloudTemporalClipKValue());
            shader.SetInt("cloudTemporalDepth", CloudTemporalDepthDebug());
            shader.SetFloat("cloudTemporalDepthTolerance", CloudTemporalDepthToleranceValue());
            shader.SetFloat("cloudTemporalDepthWeightScale", CloudTemporalDepthWeightValue());
            float cloudHistoryWeightCap = CloudHistoryWeightCapValue();
            if (cloudTemporalClip == 0 && CloudHistoryWeightCapOverride is null)
                cloudHistoryWeightCap = Math.Min(cloudHistoryWeightCap, 0.90f);
            shader.SetFloat("cloudHistoryWeightCap", cloudHistoryWeightCap);
            shader.SetVector("prevCamForward", prevFrame.forward);
            shader.SetVector("prevCamRight", prevFrame.right);
            shader.SetVector("prevCamUp", prevFrame.up);
            shader.SetFloat("prevCamScreenDist", prevFrame.screenDist);
            shader.SetFloat("prevAspect", prevFrame.aspect);
            // Depth-aware history reprojection needs both camera origins.
            shader.SetVector("camOriginKm", new float3(worldData.cameraOrigin.x, worldData.cameraOrigin.y, worldData.cameraOrigin.z) * 0.001f);
            shader.SetVector("prevCamOriginKm", new float3(prevFrame.position.x, prevFrame.position.y, prevFrame.position.z) * 0.001f);
            shader.SetTexture2D("historyRead", historyRead);
            shader.SetTexture2D("historyMetaRead", historyMetaRead);
            shader.SetRWTexture2D("historyWrite", historyWrite);
            shader.SetRWTexture2D("historyMetaWrite", historyMetaWrite);


            shader.SetFloat("width", texWidth);
            shader.SetFloat("height", texHeight);
            shader.SetFloat("cloudResScale", cloudResScale);
            shader.SetFloat("cloudTraceWidth", cloudRawWidth);
            shader.SetFloat("cloudTraceHeight", cloudRawHeight);
            shader.SetFloat("camScreenDist", worldData.camScreenDist);
            shader.SetFloat("cloudLodResolution", cloudHalfRes ? cloudRawHeight : texHeight);
            shader.SetVector("jitter", jitter);
            shader.SetFloat("bottomRadius", bottomKm);
            shader.SetFloat("topRadius", topKm);
            shader.SetFloat("cloudViewHeight", cloudViewHeightKm);
            shader.SetInt("cloudsEnabled", clouds != null && clouds.cloudsEnabled ? 1 : 0);
            shader.SetInt("cloudLayerCount", cloudLayerData.Length);
            shader.SetFloat("cloudTime", (float)Time);
            shader.SetVector("cloudWind", wind2 * windSpeedKm);
            shader.SetFloat("cloudExtinction", 45f);
            shader.SetInt("cloudQuality", (int)(clouds?.cloudQuality ?? Components.CloudSettings.CloudQuality.Medium));
            shader.SetInt("cloudMsOctaves", System.Math.Clamp(clouds?.cloudMsOctaves ?? 4, 1, 8));
            shader.SetInt("cloudLightConeTapMult", System.Math.Clamp(clouds?.cloudLightConeTapMult ?? 2, 1, 4));
            // Tier uniforms for the view trace.
            shader.SetFloat("cloudLodBias", cloudBudget.LodBias);
            shader.SetInt("cloudLightTapCap", cloudBudget.LightTapCap);
            shader.SetInt("cloudLightLegacy", CloudLightLegacyDebug());
            shader.SetInt("cloudAo", CloudAoDebug());
            shader.SetInt("cloudShapeV2", CloudShapeV2Debug());
            shader.SetInt("cloudLayerUnion", CloudLayerUnionDebug());
            shader.SetInt("cloudAoDebug", CloudAoMapDebug());
            shader.SetInt("cloudAerial", CloudAerialDebug());
            shader.SetInt("cloudAerialDebug", CloudAerialMapDebug());
            shader.SetFloat("cloudDetailWisp", clouds?.cloudDetailWisp ?? 0.35f);
            shader.SetVector("cloudWorldOffset", new float2(worldData.cameraOrigin.x, worldData.cameraOrigin.z) * 0.001f);
            shader.SetInt("aerialEnabled", env == null || env.atmosphereAerialPerspective ? 1 : 0);
            shader.SetFloat("aerialStrength", env?.atmosphereAerialStrength ?? 1f);

            shader.SetStructuredBuffer("worldData", SDFRenderSystem.WorldDataBuffer!);
            shader.SetTexture2D("inputColor", renderTex);
            shader.SetBuffer("entityIdBuffer", objectIdBuffer);
            shader.SetTexture2D("depthNormals", depthNormalsTex);
            shader.SetTexture2D("materialBuffer", materialTex!);
            shader.SetTexture2D("primaryPosition", primaryPositionTex!);
            shader.SetTexture2D("clearSkyView", atmosphereClearSkyViewLut);
            shader.SetTexture2D("transmittanceLut", atmosphereTransmittanceLut);
            shader.SetTexture3D("cloudBaseNoise", cloudBaseNoiseVolume);
            shader.SetTexture3D("cloudDetailNoise", cloudDetailNoiseVolume);
            shader.SetTexture3D("cloudWispNoise", cloudWispNoiseVolume);
            shader.SetStructuredBuffer("cloudLayers", cloudLayersBuffer);
            shader.SetTexture3D("aerialPerspective", atmosphereAerialPerspectiveLut);
            shader.SetRWTexture2D("outputTexture", atmosphereCompositeTex);

            if (wantLegacy && legacyKernel < 0)
                Debug.Warning("Renderer: --cloud-sky-legacy was requested but SkyDetailShader has no Execute kernel; using the split kernels.");
            if (wantLegacy && legacyKernel >= 0)
            {
                TimedDispatch2D(gpuTiming, shader, legacyKernel, texWidth, texHeight,
                    GpuTimingCapture.SlotSkyDetailExecute);
            }
            else if (traceKernel >= 0 && resolveKernel >= 0)
            {
                int useTraceKernel = cloudHalfRes ? traceHalfKernel : traceKernel;
                int useResolveKernel = cloudHalfRes ? resolveHalfKernel : resolveKernel;
                // TraceClouds: raw targets are the two UAV writes; the two SRV read fields
                // must point elsewhere (DivisionShader treats every bound field as used and
                // rejects the same resource bound as both SRV and UAV in one dispatch).
                shader.SetTexture2D("cloudRawRead", atmosphereCloudRawParkTex!);
                shader.SetTexture2D("cloudRawDepthRead", atmosphereCloudRawParkTex!);
                shader.SetRWTexture2D("cloudRawWrite", atmosphereCloudRawTex!);
                shader.SetRWTexture2D("cloudRawDepthWrite", atmosphereCloudRawDepthTex!);
                TimedDispatch2D(gpuTiming, shader, useTraceKernel, cloudRawWidth, cloudRawHeight,
                    GpuTimingCapture.SlotSkyDetailTrace);

                // ResolveClouds: raw targets are SRV reads; park the two UAV write fields.
                // All four fields are set on every dispatch because the binding dictionary
                // persists across dispatches and frames.
                shader.SetRWTexture2D("cloudRawWrite", atmosphereCloudRawParkTex!);
                shader.SetRWTexture2D("cloudRawDepthWrite", atmosphereCloudRawParkTex!);
                shader.SetTexture2D("cloudRawRead", atmosphereCloudRawTex!);
                shader.SetTexture2D("cloudRawDepthRead", atmosphereCloudRawDepthTex!);
                TimedDispatch2D(gpuTiming, shader, useResolveKernel, texWidth, texHeight,
                    GpuTimingCapture.SlotSkyDetailResolve);
            }
            else if (legacyKernel >= 0)
            {
                Debug.Warning("Renderer: SkyDetailShader split kernels missing; falling back to the legacy Execute kernel (clear the shader cache).");
                TimedDispatch2D(gpuTiming, shader, legacyKernel, texWidth, texHeight,
                    GpuTimingCapture.SlotSkyDetailExecute);
            }
            else
            {
                throw new InvalidOperationException(
                    "SkyDetailShader has neither TraceClouds/ResolveClouds nor the legacy Execute kernel; clear the shader cache.");
            }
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
        private bool RunOrbitalSky(SDFWorldDTO worldData, int texWidth, int texHeight, int frameIndex,
            GpuTimingCapture? gpuTiming = null)
        {
            if (Context == null || atmosphereTransmittanceLut == null || atmosphereMultiScatterLut == null)
                return false;
            ResetCloudHistoryState();
            if (!EnsureAtmosphereCompositeTarget(texWidth, texHeight) || atmosphereCompositeTex == null)
                return false;
            DivisionShader? shader = GetCachedShader(typeof(AtmosphereLutsShader));
            if (shader is null) return false;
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
            TimedDispatch2D(gpuTiming, shader, kernel, texWidth, texHeight,
                GpuTimingCapture.SlotOrbitalSky);
            return true;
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
