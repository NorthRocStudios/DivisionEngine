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
using DivisionEngine.Rendering.Atmosphere;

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
            // Round-4 weather coverage: per-preset starting strength (doc 01). Retune after
            // the contact sheet; 0 = the round-3 uniform blanket.
            float weatherStrength = 0.65f;
            float weatherStreetStretch = 1f;
            // Round-4 weather scale (doc 27): 80 km default; clear-midday retunes to 60 after the
            // 4-octave field (tile std .146 @80 -> .173 @60) while the others stay best at 80.
            float weatherScaleKm = 80f;
            // Round-4 weather types (doc 02): per-preset species blend strength; .5 = round,
            // 0 = round-3 deck only. Values start modest and are tuned from captures.
            float weatherTypeStrength = 0.55f;
            // Round-4 weather detail (doc 27): 4x/8x octave strength. 1 = the tuned four-octave
            // field for every preset; 0 is the exact 01/02 two-octave field (A/B switch).
            float weatherDetailStrength = 1f;
            // Doc 18 screen-space sun shafts: on for every preset (the effect self-gates when the
            // sun is out of view, so the default camera sees no change); golden-hour / pink-sunset
            // are tuned slightly higher after capture review.
            float sunShaftStrength = 0.5f;

            switch (name)
            {
                case "clear-midday":
                    elevationDeg = 52f; azimuthDeg = -62f; exposure = 12.5f;
                    aerosol = 0.7f; ozone = 1.0f;
                    clouds.cloud0Coverage = 0.35f;
                    clouds.cloud1Coverage = 0.24f;
                    clouds.cloud2Coverage = 0.45f;
                    // Retuned from the doc's .65 after the contrast curve: .65 gave 1.91x the
                    // baseline tile std, .85 gives 2.32x (contact sheet: results/01-weather-coverage-result.md).
                    weatherStrength = 0.85f;
                    weatherTypeStrength = 0.35f;
                    // Doc 27 retune: the finer field still reads best for clear-midday at 60 km
                    // (tile std .173 vs .146 @80) with the street stretch now readable (2).
                    weatherScaleKm = 60f;
                    weatherStreetStretch = 2f;
                    break;
                case "golden-hour":
                    elevationDeg = 9f; azimuthDeg = -70f; exposure = 15.5f;
                    sunColor = new float4(1.0f, 0.76f, 0.55f, 1f); sunIntensity = 8f; lightIntensity = 1.15f;
                    aerosol = 1.35f; ozone = 1.15f; multiScatter = 1.15f;
                    clouds.cloud0Coverage = 0.396f; clouds.cloud1Coverage = 0.288f; clouds.cloud2Coverage = 0.42f;
                    clouds.cloud0Thickness = 3.7f; clouds.cloud0Scale = 16f; clouds.cloud0DetailScale = 2.4f;
                    clouds.cloud0Density = 1.25f;
                    weatherStrength = 0.65f;
                    weatherTypeStrength = 0.45f;
                    sunShaftStrength = 0.60f;
                    break;
                case "pink-sunset":
                    elevationDeg = 2.4f; azimuthDeg = -76f; exposure = 20f;
                    sunColor = new float4(1.0f, 0.62f, 0.52f, 1f); sunIntensity = 8f; lightIntensity = 0.9f;
                    aerosol = 1.9f; ozone = 1.45f; multiScatter = 1.15f;
                    clouds.cloud0Coverage = 0.385f; clouds.cloud1Coverage = 0.336f; clouds.cloud2Coverage = 0.42f;
                    clouds.cloud0Thickness = 3.8f; clouds.cloud0Scale = 16f; clouds.cloud0DetailScale = 2.4f;
                    clouds.cloud0Density = 1.25f;
                    weatherStrength = 0.65f;
                    weatherTypeStrength = 0.45f;
                    sunShaftStrength = 0.55f;
                    break;
                case "superstorm":
                    elevationDeg = 24f; azimuthDeg = -70f; exposure = 13.5f;
                    sunColor = new float4(1.0f, 0.84f, 0.72f, 1f); sunIntensity = 8f; lightIntensity = 0.8f;
                    aerosol = 2.5f; ozone = 0.8f; multiScatter = 0.85f;
                    // Doc 13: an anvil cumulonimbus tower on slot 0 with a low stratocumulus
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
                    weatherStrength = 0.85f;
                    weatherTypeStrength = 0.55f;
                    break;
                case "blue-hour":
                    elevationDeg = -5f; azimuthDeg = -76f; exposure = 20f;
                    sunColor = new float4(1.0f, 0.57f, 0.42f, 1f); sunIntensity = 4.5f; lightIntensity = 0.35f;
                    aerosol = 1.4f; ozone = 1.7f; multiScatter = 1.0f;
                    clouds.cloud0Coverage = 0.315f; clouds.cloud1Coverage = 0.216f; clouds.cloud2Coverage = 0.28f;
                    clouds.cloud0Thickness = 3.2f; clouds.cloud0Density = 0.9f;
                    weatherStrength = 0.5f;
                    weatherTypeStrength = 0.40f;
                    break;
                case "high-cirrus":
                    elevationDeg = 34f; azimuthDeg = -50f; exposure = 12.5f;
                    aerosol = 0.55f; ozone = 1.0f;
                    clouds.cloud0Coverage = 0.094f;
                    clouds.cloud1Coverage = 0.24f;
                    clouds.cloud2Coverage = 0.55f;
                    weatherStrength = 0.45f;
                    weatherTypeStrength = 0.35f;
                    break;
                case "hazy-hills":
                    elevationDeg = 21f; azimuthDeg = -68f; exposure = 14f;
                    sunColor = new float4(1.0f, 0.86f, 0.72f, 1f); sunIntensity = 8f; lightIntensity = 1.0f;
                    aerosol = 2.8f; ozone = 1.1f; multiScatter = 1.2f; groundAlbedo = 0.32f;
                    clouds.cloud0Coverage = 0.326f;
                    clouds.cloud1Coverage = 0.216f;
                    clouds.cloud2Coverage = 0.25f;
                    weatherStrength = 0.45f;
                    weatherTypeStrength = 0.40f;
                    break;
                case "clear-sky":
                    elevationDeg = 50f; azimuthDeg = -62f; exposure = 12.5f;
                    aerosol = 0.8f; ozone = 1.0f; cloudsOn = false;
                    weatherStrength = 0.65f;
                    weatherTypeStrength = 0.35f;
                    break;
                case "fair-cumulus":
                    ApplySingleFamily(clouds, CloudLayerKind.Cumulus);
                    weatherStrength = 0.65f;
                    weatherTypeStrength = 0.45f;
                    break;
                case "overcast-stratus":
                    ApplySingleFamily(clouds, CloudLayerKind.Stratus);
                    clouds.cloud0Coverage = 1.0f;
                    weatherStrength = 0.55f;
                    weatherTypeStrength = 0.35f;
                    break;
                case "alto-field":
                    ApplySingleFamily(clouds, CloudLayerKind.Altocumulus);
                    // Doc 31 Stage B retune: with the 3-D deck this coverage fills 78.6% of the
                    // sky here; 0.83 restores the 72.8% pre-Stage-B cover.
                    clouds.cloud0Coverage = 0.83f;
                    weatherStrength = 0.45f;
                    weatherScaleKm = 50f;
                    weatherTypeStrength = 0.55f;
                    break;
                case "cirrus-veil":
                    ApplySingleFamily(clouds, CloudLayerKind.Cirrus);
                    weatherStrength = 0.45f;
                    weatherTypeStrength = 0.40f;
                    break;
                case "thunderhead":
                    ApplySingleFamily(clouds, CloudLayerKind.Cumulonimbus);
                    weatherStrength = 0.70f;
                    weatherTypeStrength = 0.35f;
                    break;
                default:
                    throw new ArgumentException(
                        $"Unknown sky preset '{presetName}'. Known presets: {string.Join(", ", Names)}.");
            }

            clouds.cloudsEnabled = cloudsOn;
            clouds.cloudWeatherStrength = weatherStrength;
            clouds.cloudWeatherScaleKm = weatherScaleKm;
            clouds.cloudWeatherStreetStretch = weatherStreetStretch;
            clouds.cloudWeatherTypeStrength = weatherTypeStrength;
            clouds.cloudWeatherDetailStrength = weatherDetailStrength;
            env.atmosphereAerosol = aerosol;
            env.atmosphereOzone = ozone;
            env.atmosphereMultiScatter = multiScatter;
            env.atmosphereGroundAlbedo = groundAlbedo;
            env.atmosphereExposure = exposure;
            env.sunShaftStrength = sunShaftStrength;
            clouds.cloudShadowStrength = name == "superstorm" ? 0.28f : (name == "pink-sunset" ? 0.40f : 0.55f);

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
