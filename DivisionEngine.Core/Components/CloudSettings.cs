//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components.FieldAttributes;
using DivisionEngine.MathUtilities;
using DivisionEngine.Rendering.Atmosphere;

namespace DivisionEngine.Components
{
    /// <summary>
    /// Procedural cloud-stack settings, kept separate from <see cref="Environment"/> so the
    /// Hillaire atmosphere is a complete cloudless sky on its own. A world with no
    /// <see cref="CloudSettings"/> component has no procedural clouds. WorldTemplates attaches
    /// one to the Environment entity with clouds disabled by default.
    /// </summary>
    public class CloudSettings : IComponent
    {
        /// <summary>Quality tier for the procedural cloud march.</summary>
        public enum CloudQuality
        {
            Low = 0, Medium = 1, High = 2
        }

        // Legacy flat cloud fields. The layered system below owns new content; these
        // remain serialized so older worlds do not lose data and the legacy fallback
        // integrator still has its inputs.
        [HideInEditor] public float cloudCoverage = 0.40f;
        [HideInEditor] public float cloudDensity = 1.2f;
        [HideInEditor] public float cloudBaseHeight = 400f;
        [HideInEditor] public float cloudThickness = 900f;
        [HideInEditor] public float cloudScale = 0.0012f;
        [HideInEditor] public float cloudSpeed = 1f;

        [Header("Clouds")]
        [Tooltip("Master switch for all procedural cloud layers. The clear atmosphere and sun disc remain.")]
        public bool cloudsEnabled = false;
        [Tooltip("Quality tier (doc 12): Low = half-res trace, fewer/softer steps, 1 light tap, coarser detail, 256x128 sky LUT, 128 shadow, 2-frame LUT cadence; Medium = validated default (full-res, per-kind taps, 512x256 sky LUT, 256 shadow); High = 1.5x steps, sharper detail (LOD bias 0.75), same LUT sizes as Medium (the bigger optional LUTs measured +4.5ms and were dropped)")]
        public CloudQuality cloudQuality = CloudQuality.High;
        [Tooltip("Number of typed cloud layers to evaluate (1-4; higher slots are ignored)")]
        [Range(1, 4)] public int cloudLayerCount = 1;

        [Tooltip("Projected 256x256 cloud light-depth map shadowing direct sun on opaque surfaces")]
        public bool cloudShadows = true;
        [Tooltip("Art strength of the cloud-shadow darkening; 1 = full shade, 0 = off")]
        [Range(0f, 1f)] public float cloudShadowStrength = 0.55f;
        [Tooltip("Cloud-only temporal accumulation strength; 0 = off (clear sky is never accumulated)")]
        [Range(0f, 1f)] public float cloudTemporalStrength = 1f;
        [Tooltip("Internal: cloud kind-profile migration version (0 = not yet migrated; old worlds)")]
        [HideInEditor] public int cloudProfileVersion = 0;

        [Header("Weather Map")]
        [Tooltip("Global weather coverage-map strength: 0 = uniform blanket (round-3 look), 1 = full clear/cloudy variation")]
        [Range(0f, 1f)] public float cloudWeatherStrength = 0f;
        [Tooltip("World-space size of one weather map tile, km (bigger = broader weather systems)")]
        [Range(16f, 512f)] public float cloudWeatherScaleKm = 125.12f;
        [Tooltip("Seed for the generated weather field; changing it re-bakes the map")]
        [Range(-100f, 100f)] public float cloudWeatherSeed = 7.3f;
        [Tooltip("Weather-map wind drift relative to the cloud wind (1 = same speed)")]
        [Range(0f, 4f)] public float cloudWeatherWindScale = 1f;
        [Tooltip("Stretch the weather lookup along the wind axis into cloud streets (1 = off)")]
        [Range(1f, 8f)] public float cloudWeatherStreetStretch = 1f;
        [Tooltip("How strongly the weather map's cloud-type channel blends the deck species (0 = round deck only, 1 = full type)")]
        [Range(0f, 1f)] public float cloudWeatherTypeStrength = 0.55f;
        [Tooltip("Weather-map detail: how strongly the generated field's 4x/8x octaves contribute (0 = the two-octave 01/02 field exactly, 1 = full four-octave detail)")]
        [Range(0f, 1f)] public float cloudWeatherDetailStrength = 1f;
        [Tooltip("Altocumulus wisp-detail blend weight (doc 28): 0 = round-3 detail path, 1 = full fine wisp erosion")]
        [Range(0f, 1f)] public float cloudDetailWisp = 0.32f;

        [Header("Cloud Layer 1 - Low (Cumulus)")]
        public bool cloud0Enabled = true;
        public CloudLayerKind cloud0Kind = CloudLayerKind.Cumulus;
        [Range(0f, 1f)] public float cloud0Coverage = 0.50f;
        [Range(0f, 3f)] public float cloud0Density = 0.60f;
        [Tooltip("Base altitude above sea level, km")]
        [Range(0f, 20f)] public float cloud0BaseAltitude = 1.5f;
        [Tooltip("Cloud shell thickness, km")]
        [Range(0.2f, 12f)] public float cloud0Thickness = 2.0f;
        [Tooltip("Base noise tile size, km")]
        [Range(2f, 120f)] public float cloud0Scale = 12f;
        [Tooltip("Detail noise tile size, km")]
        [Range(0.5f, 20f)] public float cloud0DetailScale = 2.0f;
        [Range(0f, 10f)] public float cloud0Speed = 1.0f;
        [Range(-100f, 100f)] public float cloud0Seed = 1.7f;
        [Tooltip("Wind-aligned horizontal stretch along the wind direction; 1 = round")]
        [Range(1f, 24f)] public float cloud0Anisotropy = 1.0f;
        [Tooltip("Detail erosion strength (0 = no detail lookup)")]
        [Range(0f, 1f)] public float cloud0Erosion = 0.65f;
        [Tooltip("Domain-warp amplitude for torn edges")]
        [Range(0f, 1f)] public float cloud0Warp = 0.17f;
        [Tooltip("Lighting softness: 0 = hard cumulus self-shadow, 1 = translucent ice")]
        [Range(0f, 1f)] public float cloud0Lighting = 0.0f;
        [Tooltip("Medium-quality view steps for this layer (0 = kind default)")]
        [Range(0, 48)] public int cloud0Steps = 36;
        [Tooltip("How much the global weather map affects this layer (0 = ignore, 1 = full)")]
        [Range(0f, 1f)] public float cloud0WeatherInfluence = 1f;
        [Tooltip("Cumulonimbus anvil strength: 0 = tower only, 1 = full wide anvil cap")]
        [Range(0f, 1f)] public float cloud0Anvil = 0f;

        [Header("Cloud Layer 2 - Mid (Altocumulus)")]
        public bool cloud1Enabled = false;
        public CloudLayerKind cloud1Kind = CloudLayerKind.Altocumulus;
        [Range(0f, 1f)] public float cloud1Coverage = 1f;
        [Range(0f, 3f)] public float cloud1Density = 0.55f;
        [Range(0f, 20f)] public float cloud1BaseAltitude = 1.9f;
        [Range(0.2f, 12f)] public float cloud1Thickness = 0.55f;
        [Range(2f, 120f)] public float cloud1Scale = 6f;
        [Range(0.5f, 20f)] public float cloud1DetailScale = 1f;
        [Range(0f, 10f)] public float cloud1Speed = 0.55f;
        [Range(-100f, 100f)] public float cloud1Seed = 4.3f;
        [Tooltip("Wind-aligned horizontal stretch along the wind direction; 1 = round")]
        [Range(1f, 24f)] public float cloud1Anisotropy = 1.6f;
        [Tooltip("Detail erosion strength (0 = no detail lookup)")]
        [Range(0f, 1f)] public float cloud1Erosion = 0.30f;
        [Tooltip("Domain-warp amplitude for torn edges")]
        [Range(0f, 1f)] public float cloud1Warp = 0.25f;
        [Tooltip("Lighting softness: 0 = hard cumulus self-shadow, 1 = translucent ice")]
        [Range(0f, 1f)] public float cloud1Lighting = 0.28f;
        [Tooltip("Medium-quality view steps for this layer (0 = kind default)")]
        [Range(0, 48)] public int cloud1Steps = 14;
        [Tooltip("How much the global weather map affects this layer (0 = ignore, 1 = full)")]
        [Range(0f, 1f)] public float cloud1WeatherInfluence = 1f;
        [Tooltip("Cumulonimbus anvil strength: 0 = tower only, 1 = full wide anvil cap")]
        [Range(0f, 1f)] public float cloud1Anvil = 0f;

        [Header("Cloud Layer 3 - High (Cirrus)")]
        public bool cloud2Enabled = false;
        public CloudLayerKind cloud2Kind = CloudLayerKind.Cirrus;
        [Range(0f, 1f)] public float cloud2Coverage = 0.45f;
        [Range(0f, 3f)] public float cloud2Density = 0.85f;
        [Range(0f, 20f)] public float cloud2BaseAltitude = 8.0f;
        [Range(0.2f, 12f)] public float cloud2Thickness = 0.45f;
        [Range(2f, 120f)] public float cloud2Scale = 90f;
        [Range(0.5f, 20f)] public float cloud2DetailScale = 8f;
        [Range(0f, 10f)] public float cloud2Speed = 0.30f;
        [Range(-100f, 100f)] public float cloud2Seed = 8.1f;
        [Tooltip("Wind-aligned horizontal stretch along the wind direction; 1 = round")]
        [Range(1f, 24f)] public float cloud2Anisotropy = 12f;
        [Tooltip("Detail erosion strength (0 = no detail lookup)")]
        [Range(0f, 1f)] public float cloud2Erosion = 0.12f;
        [Tooltip("Domain-warp amplitude for torn edges")]
        [Range(0f, 1f)] public float cloud2Warp = 0.45f;
        [Tooltip("Lighting softness: 0 = hard cumulus self-shadow, 1 = translucent ice")]
        [Range(0f, 1f)] public float cloud2Lighting = 1f;
        [Tooltip("Medium-quality view steps for this layer (0 = kind default)")]
        [Range(0, 48)] public int cloud2Steps = 6;
        [Tooltip("How much the global weather map affects this layer (0 = ignore, 1 = full)")]
        [Range(0f, 1f)] public float cloud2WeatherInfluence = 1f;
        [Tooltip("Cumulonimbus anvil strength: 0 = tower only, 1 = full wide anvil cap")]
        [Range(0f, 1f)] public float cloud2Anvil = 0f;

        [Header("Cloud Layer 4 - Optional")]
        public bool cloud3Enabled = false;
        public CloudLayerKind cloud3Kind = CloudLayerKind.Stratus;
        [Range(0f, 1f)] public float cloud3Coverage = 0.95f;
        [Range(0f, 3f)] public float cloud3Density = 0.75f;
        [Range(0f, 20f)] public float cloud3BaseAltitude = 0.6f;
        [Range(0.2f, 12f)] public float cloud3Thickness = 0.45f;
        [Range(2f, 120f)] public float cloud3Scale = 40f;
        [Range(0.5f, 20f)] public float cloud3DetailScale = 4f;
        [Range(0f, 10f)] public float cloud3Speed = 0.60f;
        [Range(-100f, 100f)] public float cloud3Seed = 12.6f;
        [Tooltip("Wind-aligned horizontal stretch along the wind direction; 1 = round")]
        [Range(1f, 24f)] public float cloud3Anisotropy = 1f;
        [Tooltip("Detail erosion strength (0 = no detail lookup)")]
        [Range(0f, 1f)] public float cloud3Erosion = 0f;
        [Tooltip("Domain-warp amplitude for torn edges")]
        [Range(0f, 1f)] public float cloud3Warp = 0.08f;
        [Tooltip("Lighting softness: 0 = hard cumulus self-shadow, 1 = translucent ice")]
        [Range(0f, 1f)] public float cloud3Lighting = 0.60f;
        [Tooltip("Medium-quality view steps for this layer (0 = kind default)")]
        [Range(0, 48)] public int cloud3Steps = 12;
        [Tooltip("How much the global weather map affects this layer (0 = ignore, 1 = full)")]
        [Range(0f, 1f)] public float cloud3WeatherInfluence = 1f;
        [Tooltip("Cumulonimbus anvil strength: 0 = tower only, 1 = full wide anvil cap")]
        [Range(0f, 1f)] public float cloud3Anvil = 0f;

        public IComponent Clone() => new CloudSettings
        {
            cloudCoverage = cloudCoverage,
            cloudDensity = cloudDensity,
            cloudBaseHeight = cloudBaseHeight,
            cloudThickness = cloudThickness,
            cloudScale = cloudScale,
            cloudSpeed = cloudSpeed,

            cloudsEnabled = cloudsEnabled,
            cloudQuality = cloudQuality,
            cloudLayerCount = cloudLayerCount,
            cloudShadows = cloudShadows,
            cloudShadowStrength = cloudShadowStrength,
            cloudTemporalStrength = cloudTemporalStrength,
            cloudProfileVersion = cloudProfileVersion,
            cloudWeatherStrength = cloudWeatherStrength,
            cloudWeatherScaleKm = cloudWeatherScaleKm,
            cloudWeatherSeed = cloudWeatherSeed,
            cloudWeatherWindScale = cloudWeatherWindScale,
            cloudWeatherStreetStretch = cloudWeatherStreetStretch,
            cloudWeatherTypeStrength = cloudWeatherTypeStrength,
            cloudWeatherDetailStrength = cloudWeatherDetailStrength,
            cloudDetailWisp = cloudDetailWisp,
            cloud0WeatherInfluence = cloud0WeatherInfluence,
            cloud1WeatherInfluence = cloud1WeatherInfluence,
            cloud2WeatherInfluence = cloud2WeatherInfluence,
            cloud3WeatherInfluence = cloud3WeatherInfluence,
            cloud0Anvil = cloud0Anvil,
            cloud1Anvil = cloud1Anvil,
            cloud2Anvil = cloud2Anvil,
            cloud3Anvil = cloud3Anvil,
            cloud0Enabled = cloud0Enabled, cloud0Kind = cloud0Kind, cloud0Coverage = cloud0Coverage,
            cloud0Density = cloud0Density, cloud0BaseAltitude = cloud0BaseAltitude,
            cloud0Thickness = cloud0Thickness, cloud0Scale = cloud0Scale,
            cloud0DetailScale = cloud0DetailScale, cloud0Speed = cloud0Speed, cloud0Seed = cloud0Seed,
            cloud0Anisotropy = cloud0Anisotropy, cloud0Erosion = cloud0Erosion,
            cloud0Warp = cloud0Warp, cloud0Lighting = cloud0Lighting, cloud0Steps = cloud0Steps,
            cloud1Enabled = cloud1Enabled, cloud1Kind = cloud1Kind, cloud1Coverage = cloud1Coverage,
            cloud1Density = cloud1Density, cloud1BaseAltitude = cloud1BaseAltitude,
            cloud1Thickness = cloud1Thickness, cloud1Scale = cloud1Scale,
            cloud1DetailScale = cloud1DetailScale, cloud1Speed = cloud1Speed, cloud1Seed = cloud1Seed,
            cloud1Anisotropy = cloud1Anisotropy, cloud1Erosion = cloud1Erosion,
            cloud1Warp = cloud1Warp, cloud1Lighting = cloud1Lighting, cloud1Steps = cloud1Steps,
            cloud2Enabled = cloud2Enabled, cloud2Kind = cloud2Kind, cloud2Coverage = cloud2Coverage,
            cloud2Density = cloud2Density, cloud2BaseAltitude = cloud2BaseAltitude,
            cloud2Thickness = cloud2Thickness, cloud2Scale = cloud2Scale,
            cloud2DetailScale = cloud2DetailScale, cloud2Speed = cloud2Speed, cloud2Seed = cloud2Seed,
            cloud2Anisotropy = cloud2Anisotropy, cloud2Erosion = cloud2Erosion,
            cloud2Warp = cloud2Warp, cloud2Lighting = cloud2Lighting, cloud2Steps = cloud2Steps,
            cloud3Enabled = cloud3Enabled, cloud3Kind = cloud3Kind, cloud3Coverage = cloud3Coverage,
            cloud3Density = cloud3Density, cloud3BaseAltitude = cloud3BaseAltitude,
            cloud3Thickness = cloud3Thickness, cloud3Scale = cloud3Scale,
            cloud3DetailScale = cloud3DetailScale, cloud3Speed = cloud3Speed, cloud3Seed = cloud3Seed,
            cloud3Anisotropy = cloud3Anisotropy, cloud3Erosion = cloud3Erosion,
            cloud3Warp = cloud3Warp, cloud3Lighting = cloud3Lighting, cloud3Steps = cloud3Steps,
        };
    }
}
