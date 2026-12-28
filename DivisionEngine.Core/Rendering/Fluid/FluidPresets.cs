//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;

namespace DivisionEngine.Rendering.Fluid
{
    /// <summary>
    /// Hard-coded fire/smoke presets. Each preset is a small, physically understandable
    /// parameter set plus an implicit emitter placed relative to FluidSettings.fluidAnchor.
    /// Enabled FluidEmitter entities replace the implicit emitter, allowing fully
    /// entity-authored effects without touching source.
    /// </summary>
    public static class FluidPresets
    {
        /// <summary>Preset names accepted by the CLI, in enum order.</summary>
        public static readonly string[] Names = ["custom", "candle", "campfire", "chimney", "explosion", "steam"];

        private sealed record Profile(
            float3 DomainSize,
            float3 EmitterOffset,
            float3 EmitterHalfExtents,
            float EmitterRadius,
            float EmitterTemperatureK,
            float EmitterFuel,
            float EmitterSootYield,
            float EmitterSmokeRate,
            float3 EmitterVelocity,
            float EmitterRadialSpeed,
            float EmitterFireStrength,
            float EmitterStartTime,
            float EmitterDuration,
            float Buoyancy,
            float3 Wind,
            float WindGust,
            float Vorticity,
            float VelocityDamping,
            float SmokeDissipation,
            float TemperatureCooling,
            float IgnitionTemperatureK,
            float BurnRate,
            float HeatRelease,
            float SmokeYield,
            float EmissionGain,
            float FlameLight,
            float4 FireColor,
            float Extinction,
            float Anisotropy,
            float ShadowStrength,
            float ShadowDistance,
            float Ambient,
            float4 SmokeColor);

        private static readonly Profile CandleProfile = new(
            DomainSize: new float3(1.4f, 2.6f, 1.4f),
            EmitterOffset: new float3(0f, 0.72f, 0f),
            EmitterHalfExtents: new float3(0.035f, 0.035f, 0.035f),
            EmitterRadius: 0.035f,
            EmitterTemperatureK: 1850f,
            EmitterFuel: 0.9f,
            EmitterSootYield: 0.5f,
            EmitterSmokeRate: 3.0f,
            EmitterVelocity: new float3(0f, 0.3f, 0f),
            EmitterRadialSpeed: 0f,
            EmitterFireStrength: 0.8f,
            EmitterStartTime: 0f,
            EmitterDuration: 0f,
            Buoyancy: 8.0f,
            Wind: new float3(0.12f, 0f, 0.02f),
            WindGust: 0.18f,
            Vorticity: 0.3f,
            VelocityDamping: 0.06f,
            SmokeDissipation: 0.16f,
            TemperatureCooling: 1.15f,
            IgnitionTemperatureK: 900f,
            BurnRate: 3.8f,
            HeatRelease: 0.35f,
            SmokeYield: 0.35f,
            EmissionGain: 0.95f,
            FlameLight: 0.9f,
            FireColor: new float4(1.0f, 0.55f, 0.18f, 1f),
            Extinction: 12.0f,
            Anisotropy: 0.25f,
            ShadowStrength: 1f,
            ShadowDistance: 0.5f,
            Ambient: 0.6f,
            SmokeColor: new float4(0.55f, 0.56f, 0.58f, 1f));

        private static readonly Profile CampfireProfile = new(
            DomainSize: new float3(8f, 10f, 8f),
            EmitterOffset: new float3(0f, 0.55f, 0f),
            EmitterHalfExtents: new float3(0.5f, 0.3f, 0.5f),
            EmitterRadius: 0.5f,
            EmitterTemperatureK: 1750f,
            EmitterFuel: 0.95f,
            EmitterSootYield: 1.0f,
            EmitterSmokeRate: 0.3f,
            EmitterVelocity: new float3(0f, 0.65f, 0f),
            EmitterRadialSpeed: 1.0f,
            EmitterFireStrength: 1.15f,
            EmitterStartTime: 0f,
            EmitterDuration: 0f,
            Buoyancy: 2.0f,
            Wind: new float3(0.42f, 0f, 0.1f),
            WindGust: 0.68f,
            Vorticity: 1.0f,
            VelocityDamping: 0.05f,
            SmokeDissipation: 0.035f,
            TemperatureCooling: 1.05f,
            IgnitionTemperatureK: 850f,
            BurnRate: 4.2f,
            HeatRelease: 0.25f,
            SmokeYield: 2.4f,
            EmissionGain: 6.5f,
            FlameLight: 0.55f,
            FireColor: new float4(1.0f, 0.48f, 0.16f, 1f),
            Extinction: 1.75f,
            Anisotropy: 0.4f,
            ShadowStrength: 1f,
            ShadowDistance: 2.2f,
            Ambient: 0.72f,
            SmokeColor: new float4(0.23f, 0.24f, 0.26f, 1f));

        private static readonly Profile ChimneyProfile = new(
            DomainSize: new float3(9f, 8.6f, 9f),
            EmitterOffset: new float3(0f, 4.78f, 0f),
            EmitterHalfExtents: new float3(0.55f, 0.4f, 0.55f),
            EmitterRadius: 0.55f,
            EmitterTemperatureK: 820f,
            EmitterFuel: 0f,
            EmitterSootYield: 1.0f,
            EmitterSmokeRate: 24.0f,
            EmitterVelocity: new float3(0f, 1.0f, 0f),
            EmitterRadialSpeed: 0.12f,
            EmitterFireStrength: 0f,
            EmitterStartTime: 0f,
            EmitterDuration: 0f,
            Buoyancy: 260.0f,
            Wind: new float3(0.45f, 0f, 0.1f),
            WindGust: 0.4f,
            Vorticity: 0.8f,
            VelocityDamping: 0.04f,
            SmokeDissipation: 0.055f,
            TemperatureCooling: 0.42f,
            IgnitionTemperatureK: 900f,
            BurnRate: 2.0f,
            HeatRelease: 0.2f,
            SmokeYield: 0f,
            EmissionGain: 0f,
            FlameLight: 0f,
            FireColor: new float4(1.0f, 0.45f, 0.15f, 1f),
            Extinction: 3.0f,
            Anisotropy: 0.4f,
            ShadowStrength: 1f,
            ShadowDistance: 2.4f,
            Ambient: 0.82f,
            SmokeColor: new float4(0.33f, 0.34f, 0.36f, 1f));

        private static readonly Profile ExplosionProfile = new(
            DomainSize: new float3(11f, 12f, 11f),
            EmitterOffset: new float3(0f, 0.45f, 0f),
            EmitterHalfExtents: new float3(0.8f, 0.45f, 0.8f),
            EmitterRadius: 0.8f,
            EmitterTemperatureK: 1900f,
            EmitterFuel: 1f,
            EmitterSootYield: 1.1f,
            EmitterSmokeRate: 4.5f,
            EmitterVelocity: new float3(0f, 0.8f, 0f),
            EmitterRadialSpeed: 4.2f,
            EmitterFireStrength: 1.5f,
            EmitterStartTime: 0.04f,
            EmitterDuration: 0.32f,
            Buoyancy: 2.6f,
            Wind: new float3(0.35f, 0f, 0.08f),
            WindGust: 0.35f,
            Vorticity: 0.55f,
            VelocityDamping: 0.06f,
            SmokeDissipation: 0.11f,
            TemperatureCooling: 0.85f,
            IgnitionTemperatureK: 800f,
            BurnRate: 3.8f,
            HeatRelease: 0.35f,
            SmokeYield: 0.9f,
            EmissionGain: 3.6f,
            FlameLight: 1.9f,
            FireColor: new float4(1.0f, 0.38f, 0.10f, 1f),
            Extinction: 1.5f,
            Anisotropy: 0.3f,
            ShadowStrength: 1f,
            ShadowDistance: 2.4f,
            Ambient: 0.78f,
            SmokeColor: new float4(0.43f, 0.43f, 0.45f, 1f));

        private static readonly Profile SteamVentProfile = new(
            DomainSize: new float3(7f, 7.5f, 7f),
            EmitterOffset: new float3(0f, 0.92f, 0f),
            EmitterHalfExtents: new float3(0.38f, 0.32f, 0.38f),
            EmitterRadius: 0.38f,
            EmitterTemperatureK: 520f,
            EmitterFuel: 0f,
            EmitterSootYield: 1.0f,
            EmitterSmokeRate: 22.0f,
            EmitterVelocity: new float3(0f, 1.1f, 0f),
            EmitterRadialSpeed: 0.2f,
            EmitterFireStrength: 0f,
            EmitterStartTime: 0f,
            EmitterDuration: 0f,
            Buoyancy: 90.0f,
            Wind: new float3(0.4f, 0f, 0.12f),
            WindGust: 0.4f,
            Vorticity: 0.6f,
            VelocityDamping: 0.05f,
            SmokeDissipation: 0.075f,
            TemperatureCooling: 0.65f,
            IgnitionTemperatureK: 900f,
            BurnRate: 1.5f,
            HeatRelease: 0f,
            SmokeYield: 0f,
            EmissionGain: 0f,
            FlameLight: 0f,
            FireColor: new float4(1.0f, 0.45f, 0.15f, 1f),
            Extinction: 2.6f,
            Anisotropy: 0.25f,
            ShadowStrength: 1f,
            ShadowDistance: 2.0f,
            Ambient: 0.95f,
            SmokeColor: new float4(0.82f, 0.84f, 0.87f, 1f));

        public static string DisplayName(FluidSettings.FluidPreset preset) => preset switch
        {
            FluidSettings.FluidPreset.Candle => "candle",
            FluidSettings.FluidPreset.Campfire => "campfire",
            FluidSettings.FluidPreset.Chimney => "chimney",
            FluidSettings.FluidPreset.Explosion => "explosion",
            FluidSettings.FluidPreset.SteamVent => "steam",
            _ => "custom",
        };

        public static bool TryParse(string text, out FluidSettings.FluidPreset preset)
        {
            string name = (text ?? string.Empty).Trim().ToLowerInvariant();
            preset = name switch
            {
                "off" or "none" => FluidSettings.FluidPreset.Custom,
                "candle" => FluidSettings.FluidPreset.Candle,
                "campfire" or "fire" => FluidSettings.FluidPreset.Campfire,
                "chimney" or "plume" or "smoke" => FluidSettings.FluidPreset.Chimney,
                "explosion" or "burst" or "fireball" => FluidSettings.FluidPreset.Explosion,
                "steam" or "steamvent" or "vent" => FluidSettings.FluidPreset.SteamVent,
                "custom" => FluidSettings.FluidPreset.Custom,
                _ => (FluidSettings.FluidPreset)(-1),
            };
            return (int)preset >= 0;
        }

        public static float3 DefaultDomainSize(FluidSettings.FluidPreset preset) => ProfileFor(preset)?.DomainSize
            ?? new float3(6f, 9f, 6f);

        public static float3 ImplicitEmitterOffset(FluidSettings.FluidPreset preset) => ProfileFor(preset)?.EmitterOffset
            ?? new float3(0f, 0.3f, 0f);

        public static float ImplicitFireStrength(FluidSettings.FluidPreset preset) => ProfileFor(preset)?.EmitterFireStrength ?? 0f;

        /// <summary>
        /// Applies a preset's hard-coded tuning. Runtime state (enabled, quality, debug view,
        /// paused, seed, reset token, anchor) is preserved; preset selection also updates the
        /// domain size for the effect. Custom only marks the preset as applied.
        /// </summary>
        public static void Apply(FluidSettings settings, FluidSettings.FluidPreset preset)
        {
            settings.fluidPresetApplied = (int)preset;
            Profile? p = ProfileFor(preset);
            if (p is null) return;

            settings.fluidDomainSizeM = p.DomainSize;
            settings.fluidBuoyancy = p.Buoyancy;
            settings.fluidWind = p.Wind;
            settings.fluidWindGust = p.WindGust;
            settings.fluidTurbulence = preset switch
            {
                FluidSettings.FluidPreset.Candle => 0.22f,
                FluidSettings.FluidPreset.Campfire => 1.35f,
                FluidSettings.FluidPreset.Chimney => 1.6f,
                FluidSettings.FluidPreset.Explosion => 2.2f,
                FluidSettings.FluidPreset.SteamVent => 1.3f,
                _ => 0f,
            };
            settings.fluidVorticity = p.Vorticity;
            settings.fluidVelocityDamping = p.VelocityDamping;
            settings.fluidSmokeDissipation = p.SmokeDissipation;
            settings.fluidTemperatureCooling = p.TemperatureCooling;
            settings.fluidSubsteps = 0;
            settings.fluidPressureIterations = 0;
            settings.fluidIgnitionTemperatureK = p.IgnitionTemperatureK;
            settings.fluidBurnRate = p.BurnRate;
            settings.fluidHeatRelease = p.HeatRelease;
            settings.fluidSmokeYield = p.SmokeYield;
            settings.fluidEmissionGain = p.EmissionGain;
            settings.fluidFlameLight = p.FlameLight;
            settings.fluidFireColor = p.FireColor;
            settings.fluidExtinction = p.Extinction;
            settings.fluidAnisotropy = p.Anisotropy;
            settings.fluidShadowStrength = p.ShadowStrength;
            settings.fluidShadowDistance = p.ShadowDistance;
            settings.fluidAmbient = p.Ambient;
            settings.fluidSmokeColor = p.SmokeColor;
            settings.fluidRenderGain = 1f;
            settings.fluidTraceScale = 0f;
            settings.fluidViewSteps = 0;
            settings.fluidShadowSteps = 0;
            settings.fluidDetailStrength = preset == FluidSettings.FluidPreset.Candle ? 0.42f : 0.52f;
            settings.fluidDetailScaleM = preset switch
            {
                FluidSettings.FluidPreset.Candle => 0.55f,
                FluidSettings.FluidPreset.Chimney => 2.2f,
                FluidSettings.FluidPreset.Explosion => 1.9f,
                FluidSettings.FluidPreset.SteamVent => 1.5f,
                _ => 1.45f,
            };
        }

        /// <summary>Builds the preset's implicit emitter at <paramref name="anchor"/>.</summary>
        public static bool TryCreateImplicitEmitter(FluidSettings.FluidPreset preset, float3 anchor,
            out FluidEmitterDTO emitter, out float fireStrength)
        {
            Profile? p = ProfileFor(preset);
            if (p is null)
            {
                emitter = default;
                fireStrength = 0f;
                return false;
            }

            emitter = new FluidEmitterDTO
            {
                positionRadius = new float4(anchor.x + p.EmitterOffset.x, anchor.y + p.EmitterOffset.y,
                    anchor.z + p.EmitterOffset.z, p.EmitterRadius),
                halfExtentsShape = new float4(p.EmitterHalfExtents, 0f),
                rotation = new float4(0f, 0f, 0f, 1f),
                velocityRate = new float4(p.EmitterVelocity, p.EmitterSmokeRate),
                tempFuelRadial = new float4(p.EmitterTemperatureK, p.EmitterFuel, p.EmitterRadialSpeed,
                    p.EmitterFireStrength),
                timing = new float4(p.EmitterStartTime, p.EmitterDuration, 1f, p.EmitterSootYield),
            };
            fireStrength = p.EmitterFireStrength;
            return true;
        }

        private static Profile? ProfileFor(FluidSettings.FluidPreset preset) => preset switch
        {
            FluidSettings.FluidPreset.Candle => CandleProfile,
            FluidSettings.FluidPreset.Campfire => CampfireProfile,
            FluidSettings.FluidPreset.Chimney => ChimneyProfile,
            FluidSettings.FluidPreset.Explosion => ExplosionProfile,
            FluidSettings.FluidPreset.SteamVent => SteamVentProfile,
            _ => null,
        };
    }
}
