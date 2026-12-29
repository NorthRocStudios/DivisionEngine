//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.Components.Lights;
using Env = DivisionEngine.Components.Environment;
using DivisionEngine.MathUtilities;

namespace DivisionEngine.Rendering.Atmosphere
{
    /// <summary>
    /// Curated starting points for the Hillaire atmosphere and layered clouds. Applying a
    /// preset is one-shot: it sets the Environment and the sun object's suggested rotation,
    /// then the sun and every Environment field remain editable and authoritative.
    /// </summary>
    public static class SkyPresets
    {
        public static readonly string[] Names =
        [
            "clear-midday", "golden-hour", "pink-sunset", "superstorm",
            "blue-hour", "high-cirrus", "hazy-hills", "clear-sky",
            "fair-cumulus", "overcast-stratus", "alto-field", "cirrus-veil",
            "thunderhead",
            "crest-golden", "crest-storm", "crest-shore", "crest-open",
        ];

        /// <summary>Applies a named look to the active world. Throws for unknown names.</summary>
        public static void Apply(World world, string presetName)
        {
            string name = presetName.Trim().ToLowerInvariant();
            Env? env = null;
            uint environmentEntityId = uint.MaxValue;
            foreach ((uint id, Env e) in world.QueryData<Env>())
            {
                if (!world.IsEntityEnabled(id)) continue;
                env = e;
                environmentEntityId = id;
                break;
            }
            if (env == null) throw new InvalidOperationException("sky preset: the world has no enabled Environment.");

            CloudSettings? clouds = null;
            foreach ((uint id, CloudSettings candidate) in world.QueryData<CloudSettings>())
            {
                if (!world.IsEntityEnabled(id)) continue;
                clouds = candidate;
                break;
            }
            if (clouds == null)
            {
                // A sky preset that includes cloud layers needs a cloud settings component.
                // Create one on the Environment entity so the values have a home in the UI.
                clouds = new CloudSettings();
                world.AddComponent(environmentEntityId, clouds);
            }

            env.skyType = Env.SkyType.Procedural;
            clouds.cloudQuality = CloudSettings.CloudQuality.Medium;
            clouds.cloudLayerCount = 3;
            clouds.cloud0Enabled = true; clouds.cloud1Enabled = true; clouds.cloud2Enabled = true;
            clouds.cloud3Enabled = false;

            // Every preset starts from the four default slot kinds and their kind profiles;
            // the preset's art overrides are applied below. enabled and seed are left alone.
            clouds.cloud0Kind = CloudLayerKind.Cumulus;
            clouds.cloud1Kind = CloudLayerKind.Altocumulus;
            clouds.cloud2Kind = CloudLayerKind.Cirrus;
            clouds.cloud3Kind = CloudLayerKind.Stratus;
            CloudKindProfiles.Apply(clouds, 0);
            CloudKindProfiles.Apply(clouds, 1);
            CloudKindProfiles.Apply(clouds, 2);
            CloudKindProfiles.Apply(clouds, 3);
            clouds.cloudProfileVersion = CloudKindProfiles.CurrentVersion;

            float elevationDeg = 45f, azimuthDeg = -70f;
            float4 sunColor = new float4(1f, 0.95f, 0.85f, 1f);
            float sunIntensity = 8f, lightIntensity = 1f, exposure = 12f;
            float aerosol = 1f, ozone = 1f, multiScatter = 1f, groundAlbedo = 0.30f;
            bool cloudsOn = true;
            // Screen-space sun shafts: on for every preset (the effect self-gates when the
            // sun is out of view, so the default camera sees no change); golden-hour / pink-sunset /
            // crest-golden are tuned higher, crest-storm lower.
            float sunShaftStrength = 0.5f;
            float cloudShadowStrength = 0.55f;

            switch (name)
            {
                case "clear-midday":
                    elevationDeg = 52f; azimuthDeg = -62f; exposure = 12.5f;
                    aerosol = 0.7f; ozone = 1.0f;
                    clouds.cloud0Coverage = 0.35f;
                    clouds.cloud1Coverage = 0.24f;
                    clouds.cloud2Coverage = 0.45f;
                    break;
                case "golden-hour":
                    elevationDeg = 9f; azimuthDeg = -70f; exposure = 15.5f;
                    sunColor = new float4(1.0f, 0.76f, 0.55f, 1f); sunIntensity = 8f; lightIntensity = 1.15f;
                    aerosol = 1.35f; ozone = 1.15f; multiScatter = 1.15f;
                    clouds.cloud0Coverage = 0.396f; clouds.cloud1Coverage = 0.288f; clouds.cloud2Coverage = 0.42f;
                    clouds.cloud0Thickness = 3.7f; clouds.cloud0Scale = 16f; clouds.cloud0DetailScale = 2.4f;
                    clouds.cloud0Density = 1.25f;
                    sunShaftStrength = 0.60f;
                    break;
                case "pink-sunset":
                    elevationDeg = 2.4f; azimuthDeg = -76f; exposure = 20f; cloudShadowStrength = 0.40f;
                    sunColor = new float4(1.0f, 0.62f, 0.52f, 1f); sunIntensity = 8f; lightIntensity = 0.9f;
                    aerosol = 1.9f; ozone = 1.45f; multiScatter = 1.15f;
                    clouds.cloud0Coverage = 0.385f; clouds.cloud1Coverage = 0.336f; clouds.cloud2Coverage = 0.42f;
                    clouds.cloud0Thickness = 3.8f; clouds.cloud0Scale = 16f; clouds.cloud0DetailScale = 2.4f;
                    clouds.cloud0Density = 1.25f;
                    sunShaftStrength = 0.55f;
                    break;
                case "superstorm":
                    elevationDeg = 24f; azimuthDeg = -70f; exposure = 13.5f; cloudShadowStrength = 0.28f;
                    sunColor = new float4(1.0f, 0.84f, 0.72f, 1f); sunIntensity = 8f; lightIntensity = 0.8f;
                    aerosol = 2.5f; ozone = 0.8f; multiScatter = 0.85f;
                    // An anvil cumulonimbus tower on slot 0 with a low stratocumulus
                    // shelf and a mid altocumulus veil; slot 3 adds a high cirrus canopy.
                    clouds.cloud0Kind = CloudLayerKind.Cumulonimbus;
                    clouds.cloud1Kind = CloudLayerKind.Stratocumulus;
                    clouds.cloud2Kind = CloudLayerKind.Altocumulus;
                    clouds.cloud3Kind = CloudLayerKind.Cirrus;
                    CloudKindProfiles.Apply(clouds, 0);
                    CloudKindProfiles.Apply(clouds, 1);
                    CloudKindProfiles.Apply(clouds, 2);
                    CloudKindProfiles.Apply(clouds, 3);
                    clouds.cloudLayerCount = 4;
                    clouds.cloud0Enabled = true; clouds.cloud1Enabled = true;
                    clouds.cloud2Enabled = true; clouds.cloud3Enabled = true;
                    clouds.cloud1Coverage = 0.50f;
                    clouds.cloud2Coverage = 0.30f; clouds.cloud3Coverage = 0.28f;
                    clouds.cloud1Density = 0.70f;
                    break;
                case "blue-hour":
                    elevationDeg = -5f; azimuthDeg = -76f; exposure = 20f;
                    sunColor = new float4(1.0f, 0.57f, 0.42f, 1f); sunIntensity = 4.5f; lightIntensity = 0.35f;
                    aerosol = 1.4f; ozone = 1.7f; multiScatter = 1.0f;
                    clouds.cloud0Coverage = 0.315f; clouds.cloud1Coverage = 0.216f; clouds.cloud2Coverage = 0.28f;
                    clouds.cloud0Thickness = 3.2f; clouds.cloud0Density = 0.9f;
                    break;
                case "high-cirrus":
                    elevationDeg = 34f; azimuthDeg = -50f; exposure = 12.5f;
                    aerosol = 0.55f; ozone = 1.0f;
                    clouds.cloud0Coverage = 0.094f;
                    clouds.cloud1Coverage = 0.24f;
                    clouds.cloud2Coverage = 0.55f;
                    break;
                case "hazy-hills":
                    elevationDeg = 21f; azimuthDeg = -68f; exposure = 14f;
                    sunColor = new float4(1.0f, 0.86f, 0.72f, 1f); sunIntensity = 8f; lightIntensity = 1.0f;
                    aerosol = 2.8f; ozone = 1.1f; multiScatter = 1.2f; groundAlbedo = 0.32f;
                    clouds.cloud0Coverage = 0.326f;
                    clouds.cloud1Coverage = 0.216f;
                    clouds.cloud2Coverage = 0.25f;
                    break;
                case "clear-sky":
                    elevationDeg = 50f; azimuthDeg = -62f; exposure = 12.5f;
                    aerosol = 0.8f; ozone = 1.0f; cloudsOn = false;
                    break;
                case "fair-cumulus":
                    ApplySingleFamily(clouds, CloudLayerKind.Cumulus);
                    break;
                case "overcast-stratus":
                    ApplySingleFamily(clouds, CloudLayerKind.Stratus);
                    clouds.cloud0Coverage = 1.0f;
                    break;
                case "alto-field":
                    ApplySingleFamily(clouds, CloudLayerKind.Altocumulus);
                    // With the 3-D deck this coverage fills 78.6% of the
                    // sky here; 0.83 restores the 72.8% single-slice cover.
                    clouds.cloud0Coverage = 0.83f;
                    break;
                case "cirrus-veil":
                    ApplySingleFamily(clouds, CloudLayerKind.Cirrus);
                    break;
                case "thunderhead":
                    ApplySingleFamily(clouds, CloudLayerKind.Cumulonimbus);
                    break;
                // Crest look targets (handoff 06). Opt-in only: existing presets, defaults and
                // the accepted golden-hour/clear-midday/ref12 captures are untouched. Sun
                // geometry is tuned for the fixed scoreboard cameras (FOV 75 vertical, 16:9):
                // the hero camera looks toward -Z, so az -146 / elev 2.4 puts the low sun at
                // screen (0.24, 0.30) like Crest waves.webp; the storm camera looks toward -Z
                // from (0,7,14), so az +156 / elev 9 puts the hidden low sun ahead-right
                // (x ~0.69) for the pale horizon gap right of centre like Crest foam.webp; the
                // shoreline camera looks toward -X/+Z (az 150), so az -18 / elev 56 puts the
                // high sun above the frame, lighting the turquoise shallows.
                case "crest-golden":
                    // Low warm sun in frame, warm horizon, deep blue zenith, scattered cumulus.
                    elevationDeg = 3.4f; azimuthDeg = -146f; exposure = 13.6f;
                    sunColor = new float4(1.0f, 0.89f, 0.74f, 1f); sunIntensity = 8f; lightIntensity = 1.20f;
                    aerosol = 1.35f; ozone = 1.20f; multiScatter = 1.20f; groundAlbedo = 0.32f;
                    clouds.cloud0Coverage = 0.18f; clouds.cloud1Coverage = 0.10f; clouds.cloud2Coverage = 0.20f;
                    clouds.cloud0Thickness = 1.9f; clouds.cloud0Scale = 11.5f; clouds.cloud0DetailScale = 2.8f;
                    clouds.cloud0BaseAltitude = 2.2f; clouds.cloud0Density = 0.80f;
                    clouds.cloud0Erosion = 0.58f; clouds.cloud0Warp = 0.20f; clouds.cloud0Lighting = 0.30f;
                    clouds.cloud1Density = 0.32f; clouds.cloud1Thickness = 0.55f; clouds.cloud1Scale = 6f;
                    clouds.cloud2Density = 0.035f; clouds.cloud2Thickness = 0.5f;
                    sunShaftStrength = 0.45f; cloudShadowStrength = 0.40f;
                    break;
                case "crest-storm":
                    // Overcast pewter: a high-aerosol stratocumulus/stratus deck with soft,
                    // low-contrast direct light and a pale warm gap at the horizon right of centre.
                    elevationDeg = 13f; azimuthDeg = 156f; exposure = 13.1f;
                    sunColor = new float4(0.72f, 0.85f, 1.0f, 1f); sunIntensity = 8f; lightIntensity = 0.62f;
                    aerosol = 2.1f; ozone = 1.50f; multiScatter = 1.35f; groundAlbedo = 0.28f;
                    clouds.cloud0Kind = CloudLayerKind.Stratocumulus;
                    clouds.cloud1Kind = CloudLayerKind.Stratus;
                    clouds.cloud2Kind = CloudLayerKind.Altocumulus;
                    CloudKindProfiles.Apply(clouds, 0);
                    CloudKindProfiles.Apply(clouds, 1);
                    CloudKindProfiles.Apply(clouds, 2);
                    clouds.cloud0Coverage = 1.0f; clouds.cloud0Density = 1.0f;
                    clouds.cloud0Thickness = 1.6f; clouds.cloud0Scale = 14f; clouds.cloud0DetailScale = 2.2f;
                    clouds.cloud0Erosion = 0.42f; clouds.cloud0Warp = 0.22f; clouds.cloud0Lighting = 0.50f;
                    clouds.cloud1Coverage = 1.0f; clouds.cloud1Density = 0.80f;
                    clouds.cloud1Thickness = 1.2f; clouds.cloud1Scale = 32f;
                    clouds.cloud2Coverage = 0.16f; clouds.cloud2Density = 0.05f;
                    clouds.cloud2Thickness = 0.6f;
                    sunShaftStrength = 0.22f; cloudShadowStrength = 0.18f;
                    break;
                case "crest-shore":
                    // Bright tropical light: high sun above the shoreline camera, hazy blue sky
                    // with scattered fair cumulus; shallow turquoise is driven by the ocean
                    // colour/optics flags in the capture command, not by this sky preset.
                    elevationDeg = 56f; azimuthDeg = -18f; exposure = 12.8f;
                    sunColor = new float4(1.0f, 0.97f, 0.90f, 1f); sunIntensity = 8f; lightIntensity = 1.15f;
                    aerosol = 1.8f; ozone = 0.95f; multiScatter = 1.08f; groundAlbedo = 0.32f;
                    clouds.cloud0Coverage = 0.12f; clouds.cloud1Coverage = 0.05f; clouds.cloud2Coverage = 0.16f;
                    clouds.cloud0Thickness = 1.4f; clouds.cloud0Scale = 8f; clouds.cloud0DetailScale = 2.0f;
                    clouds.cloud0BaseAltitude = 2.0f; clouds.cloud0Density = 0.45f;
                    clouds.cloud0Erosion = 0.60f; clouds.cloud0Warp = 0.18f; clouds.cloud0Lighting = 0.05f;
                    clouds.cloud1Density = 0.30f; clouds.cloud1Thickness = 0.55f;
                    clouds.cloud2Density = 0.030f; clouds.cloud2Thickness = 0.5f;
                    sunShaftStrength = 0.35f; cloudShadowStrength = 0.34f;
                    break;
                case "crest-open":
                    // Opt-in open-sea look target (Crest 5.7 video frame 0:14, 2026-12-29): hazy
                    // high-key low sun left of centre, warm cream/cyan sky, separated warm
                    // cumulus top-centre/right and a bright horizon. Sun core ~(0.25, 0.35) for
                    // the crest-open camera (FOV 75, horizon 0.444); the reference's much larger
                    // upper-left glow is bloom + falloff. Bloom stays capture-only (--bloom ...);
                    // these values were chosen by CLI A/B in artifacts/ocean-video-hero/calib/
                    // sky-tune (w8_cyan_low) against the attached headless-video frame. Existing
                    // presets are untouched; sun disc/falloff are only overridden in this case.
                    elevationDeg = 7.5f; azimuthDeg = -146f; exposure = 20.0f;
                    sunColor = new float4(1.0f, 0.88f, 0.68f, 1f); sunIntensity = 8f; lightIntensity = 1.20f;
                    aerosol = 2.6f; ozone = 1.15f; multiScatter = 1.35f; groundAlbedo = 0.32f;
                    env.sunDiscSize = 0.017f; env.sunFalloff = 0.07f;
                    clouds.cloud0Coverage = 0.24f; clouds.cloud1Coverage = 0.06f; clouds.cloud2Coverage = 0.025f;
                    clouds.cloud0Thickness = 2.4f; clouds.cloud0Scale = 18f; clouds.cloud0DetailScale = 2.4f;
                    clouds.cloud0BaseAltitude = 2.6f; clouds.cloud0Density = 0.95f;
                    clouds.cloud0Erosion = 0.55f; clouds.cloud0Warp = 0.25f; clouds.cloud0Lighting = 0.14f;
                    clouds.cloud1Density = 0.30f; clouds.cloud1Thickness = 0.60f; clouds.cloud1Scale = 9f;
                    clouds.cloud1Lighting = 0.30f;
                    clouds.cloud2Density = 0.015f; clouds.cloud2Thickness = 0.45f;
                    sunShaftStrength = 0.85f; cloudShadowStrength = 0.35f;
                    break;
                default:
                    throw new ArgumentException(
                        $"Unknown sky preset '{presetName}'. Known presets: {string.Join(", ", Names)}.");
            }

            clouds.cloudsEnabled = cloudsOn;
            env.atmosphereAerosol = aerosol;
            env.atmosphereOzone = ozone;
            env.atmosphereMultiScatter = multiScatter;
            env.atmosphereGroundAlbedo = groundAlbedo;
            env.atmosphereExposure = exposure;
            env.sunShaftStrength = sunShaftStrength;
            clouds.cloudShadowStrength = cloudShadowStrength;

            env.sunColor = sunColor;
            env.sunIntensity = sunIntensity;

            // One-shot sun suggestion: after this the DirectionalLight transform is the source of truth.
            float elev = elevationDeg * MathF.PI / 180f;
            float az = azimuthDeg * MathF.PI / 180f;
            float3 dir = new float3(MathF.Cos(elev) * MathF.Sin(az), MathF.Sin(elev), MathF.Cos(elev) * MathF.Cos(az));
            dir = dir.Normalize();
            float pitch = MathF.Asin(System.Math.Clamp(dir.y, -1f, 1f));
            float yaw = MathF.Atan2(-dir.x, -dir.z);
            float4 rotation = new float3(pitch, yaw, 0f).EulerToQuaternion().Normalize();

            foreach ((uint id, Transform transform, DirectionalLight light) in world.QueryData<Transform, DirectionalLight>())
            {
                if (!world.IsEntityEnabled(id)) continue;
                transform.rotation = rotation;
                light.color = sunColor;
                light.intensity = lightIntensity;
                break;
            }
        }

        /// <summary>
        /// Single-family showcase presets: one layer, that genus's profile values verbatim,
        /// the other slots disabled (their profiles stay applied for later editing).
        /// </summary>
        private static void ApplySingleFamily(CloudSettings clouds, CloudLayerKind kind)
        {
            clouds.cloudLayerCount = 1;
            clouds.cloud0Enabled = true;
            clouds.cloud1Enabled = false;
            clouds.cloud2Enabled = false;
            clouds.cloud3Enabled = false;
            clouds.cloud0Kind = kind;
            CloudKindProfiles.Apply(clouds, 0);
        }
    }
}
