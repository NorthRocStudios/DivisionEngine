//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components.FieldAttributes;

namespace DivisionEngine.Components
{
    /// <summary>
    /// Bounded Eulerian smoke/fire settings, kept separate from <see cref="Environment"/> so
    /// the fluid subsystem is a feature worlds opt into. A world with no FluidSettings
    /// component, or with <see cref="fluidEnabled"/> false, allocates and dispatches nothing.
    /// WorldTemplates attaches one to the Environment entity with the master switch off.
    /// </summary>
    public class FluidSettings : IComponent
    {
        /// <summary>Quality tier for the gas solver and volumetric trace.</summary>
        public enum FluidQuality
        {
            Low = 0, Medium = 1, High = 2
        }

        /// <summary>Hard-coded authoring presets. Custom leaves the fields and entity emitters untouched.</summary>
        public enum FluidPreset
        {
            Custom = 0,
            Candle = 1,
            Campfire = 2,
            Chimney = 3,
            Explosion = 4,
            SteamVent = 5,
        }

        /// <summary>Diagnostic AOVs rendered by the fluid trace instead of the normal composite.</summary>
        public enum FluidDebugView
        {
            None = 0,
            SmokeDensity = 1,
            Temperature = 2,
            Fuel = 3,
            Velocity = 4,
            Emission = 5,
            Transmittance = 6,
            RaySteps = 7,
            Divergence = 8,
        }

        [Foldout("Fluid", true)]
        [Tooltip("Master switch for the fire/smoke system. Off by default; no fluid textures, buffers or dispatches are created while off.")]
        public bool fluidEnabled = false;
        [Tooltip("Hard-coded preset. Selecting a preset applies its tuning on the next frame; manual field edits then stick until the preset changes. Custom uses only FluidEmitter entities.")]
        public FluidPreset fluidPreset = FluidPreset.Campfire;
        [Tooltip("Quality tier: Low = 64^3, half-res trace; Medium = 128^3, 0.75x trace; High = 192^3, full-res trace and 2 substeps.")]
        public FluidQuality fluidQuality = FluidQuality.Medium;
        [Tooltip("Diagnostic view of the simulated fields; None renders the normal smoke/fire composite.")]
        public FluidDebugView fluidDebugView = FluidDebugView.None;
        [Tooltip("Pause the simulation while keeping the current field rendered.")]
        public bool fluidPaused = false;
        [Tooltip("Deterministic simulation seed for wind gusts and render jitter.")]
        [Range(0, 1000000)] public int fluidSeed = 1;
        [Tooltip("Increment to clear the field and restart simulation time at zero.")]
        [Range(0, 1000000)] public int fluidResetToken = 0;
        // 0 (Custom) means "no preset applied yet": the renderer applies fluidPreset on the
        // first active frame, so adding the component or enabling it applies Campfire.
        // EndFoldout sits on this field: an attribute on its own line before the next field
        // would bind to that field instead, which previously hid the Fluid Anchor inside a
        // collapsed one-field Domain group.
        [HideInEditor] [EndFoldout] public int fluidPresetApplied = 0;

        // Expanded by default: the anchor is how you place the effect in the scene.
        [Foldout("Domain", true)]
        [Tooltip("World-space ground anchor at the centre of the volume's base (metres). Defaults to (0,0,2.8), just in front of the starter camera (0,2,7) and clear of the demo sphere, so enabling a preset in a new or migrated world is visible immediately. Move this to place the effect elsewhere; the CLI scenes set their own anchor.")]
        public float3 fluidAnchor = new float3(0f, 0f, 2.8f);
        [Tooltip("World-anchored volume size in metres: X/Z width and depth centred on the anchor, Y height rising upward from it.")]
        public float3 fluidDomainSizeM = new float3(6f, 9f, 6f);
        [Tooltip("Voxel grid resolution per axis; 0 = automatic from quality (Low 64, Medium 128, High 192). Pressure runs on a half-resolution grid: 128^3 uses ~140 MiB, 192^3 ~473 MiB.")]
        [EndFoldout] [Range(0, 192)] public int fluidSimResolution = 0;

        [Foldout("Simulation")]
        [Tooltip("Buoyancy acceleration in m/s^2 per unit of normalised temperature (0 = no rise). The approximate pressure solve absorbs much of the lift, so smoke-only presets use high values (chimney 260, steam 220) to sustain a plume; burning presets use 2-3.")]
        [Range(0f, 320f)] public float fluidBuoyancy = 2.8f;
        [Tooltip("Constant world-space ambient wind in m/s.")]
        public float3 fluidWind = new float3(0.35f, 0f, 0f);
        [Tooltip("Deterministic gust amplitude around the wind speed; 0 = steady wind.")]
        [Range(0f, 1.5f)] public float fluidWindGust = 0.4f;
        [Tooltip("Solenoidal turbulence acceleration inside the smoke (m/s^2 scale); breaks a smooth plume into billows.")]
        [Range(0f, 4f)] public float fluidTurbulence = 0.8f;
        [Tooltip("Vorticity-confinement strength; 0 disables the curl force.")]
        [Range(0f, 1f)] public float fluidVorticity = 0.3f;
        [Tooltip("Velocity damping per second.")]
        [Range(0f, 1f)] public float fluidVelocityDamping = 0.05f;
        [Tooltip("Smoke-density dissipation per second.")]
        [Range(0f, 2f)] public float fluidSmokeDissipation = 0.08f;
        [Tooltip("Temperature cooling per second; higher = fire cools and extinguishes sooner.")]
        [Range(0f, 2f)] public float fluidTemperatureCooling = 0.25f;
        [Tooltip("Fixed 1/60 s simulation substeps per rendered frame; 0 = automatic by quality (Low 1, Medium 1, High 2).")]
        [Range(0, 4)] public int fluidSubsteps = 0;
        [Tooltip("Jacobi pressure iterations per substep; 0 = automatic by quality (Low 8, Medium 12, High 16). Even values are used.")]
        [EndFoldout] [Range(0, 64)] public int fluidPressureIterations = 0;

        [Foldout("Fire")]
        [Tooltip("Ignition temperature in Kelvin; fuel burns above this temperature.")]
        [Range(400f, 1800f)] public float fluidIgnitionTemperatureK = 850f;
        [Tooltip("Fuel consumption rate when fully ignited (per second).")]
        [Range(0.05f, 10f)] public float fluidBurnRate = 2.6f;
        [Tooltip("Temperature added per unit of fuel burned; higher = a hotter, more self-sustaining flame.")]
        [Range(0f, 3f)] public float fluidHeatRelease = 0.65f;
        [Tooltip("Smoke density produced per unit of fuel burned.")]
        [Range(0f, 2f)] public float fluidSmokeYield = 0.85f;
        [Tooltip("Gain on blackbody flame emission in the volumetric composite.")]
        [Range(0f, 16f)] public float fluidEmissionGain = 3.0f;
        [Tooltip("Intensity of the warm point light that fire emission casts onto surrounding smoke.")]
        [Range(0f, 8f)] public float fluidFlameLight = 1.8f;
        [Tooltip("Warm linear colour used for the fire light cast onto smoke.")]
        [EndFoldout] [Color(false)] public float4 fluidFireColor = new float4(1f, 0.42f, 0.12f, 1f);

        [Foldout("Rendering")]
        [Tooltip("Smoke extinction coefficient per unit of smoke density (1/m).")]
        [Range(0f, 16f)] public float fluidExtinction = 2.6f;
        [Tooltip("Henyey-Greenstein phase anisotropy for the key light; positive values brighten smoke toward the sun.")]
        [Range(-0.8f, 0.9f)] public float fluidAnisotropy = 0.35f;
        [Tooltip("Strength of the sun self-shadow march through the smoke.")]
        [Range(0f, 1f)] public float fluidShadowStrength = 1f;
        [Tooltip("Distance in metres the self-shadow march samples through the volume.")]
        [Range(0.1f, 8f)] public float fluidShadowDistance = 1.8f;
        [Tooltip("Sky/ambient light gain on smoke.")]
        [Range(0f, 4f)] public float fluidAmbient = 0.7f;
        [Tooltip("Overall gain on the volumetric radiance before compositing.")]
        [Range(0f, 8f)] public float fluidRenderGain = 1f;
        [Tooltip("Fluid trace resolution scale (0.25..1); 0 = automatic by quality (Low 0.5, Medium 0.75, High 1).")]
        [Range(0f, 1f)] public float fluidTraceScale = 0f;
        [Tooltip("Primary ray-march steps per pixel; 0 = automatic by quality (Low 20, Medium 32, High 40).")]
        [Range(0, 64)] public int fluidViewSteps = 0;
        [Tooltip("Self-shadow taps per primary step; 0 = automatic by quality (Low 2, Medium 4, High 6).")]
        [Range(0, 12)] public int fluidShadowSteps = 0;
        [Tooltip("World-space noise modulation applied to smoke density in the trace; 0 = smooth simulated field, 1 = strong wisps.")]
        [Range(0f, 1f)] public float fluidDetailStrength = 0.45f;
        [Tooltip("World size in metres of one tile of the 3D smoke-detail noise.")]
        [Range(0.25f, 8f)] public float fluidDetailScaleM = 1.4f;
        [Tooltip("Linear smoke albedo/scatter colour.")]
        [EndFoldout] [Color(false)] public float4 fluidSmokeColor = new float4(0.46f, 0.47f, 0.49f, 1f);

        [Foldout("Collision")]
        [Tooltip("Treat the volume base as an opaque ground floor and stop smoke/velocity from going below it.")]
        public bool fluidGroundCollision = true;
        [Tooltip("Use loaded terrain heightfields as an additional collision floor when available; falls back to the anchor height. Supports unrotated/unscaled terrains.")]
        public bool fluidTerrainCollision = true;
        [Tooltip("Enable analytic FluidCollider entities (plane/sphere/box/capsule).")]
        public bool fluidCollidersEnabled = true;

        public IComponent Clone() => new FluidSettings
        {
            fluidEnabled = fluidEnabled,
            fluidPreset = fluidPreset,
            fluidQuality = fluidQuality,
            fluidDebugView = fluidDebugView,
            fluidPaused = fluidPaused,
            fluidSeed = fluidSeed,
            fluidResetToken = fluidResetToken,
            fluidPresetApplied = fluidPresetApplied,
            fluidAnchor = fluidAnchor,
            fluidDomainSizeM = fluidDomainSizeM,
            fluidSimResolution = fluidSimResolution,
            fluidBuoyancy = fluidBuoyancy,
            fluidWind = fluidWind,
            fluidWindGust = fluidWindGust,
            fluidTurbulence = fluidTurbulence,
            fluidVorticity = fluidVorticity,
            fluidVelocityDamping = fluidVelocityDamping,
            fluidSmokeDissipation = fluidSmokeDissipation,
            fluidTemperatureCooling = fluidTemperatureCooling,
            fluidSubsteps = fluidSubsteps,
            fluidPressureIterations = fluidPressureIterations,
            fluidIgnitionTemperatureK = fluidIgnitionTemperatureK,
            fluidBurnRate = fluidBurnRate,
            fluidHeatRelease = fluidHeatRelease,
            fluidSmokeYield = fluidSmokeYield,
            fluidEmissionGain = fluidEmissionGain,
            fluidFlameLight = fluidFlameLight,
            fluidFireColor = fluidFireColor,
            fluidExtinction = fluidExtinction,
            fluidAnisotropy = fluidAnisotropy,
            fluidShadowStrength = fluidShadowStrength,
            fluidShadowDistance = fluidShadowDistance,
            fluidAmbient = fluidAmbient,
            fluidRenderGain = fluidRenderGain,
            fluidTraceScale = fluidTraceScale,
            fluidViewSteps = fluidViewSteps,
            fluidShadowSteps = fluidShadowSteps,
            fluidDetailStrength = fluidDetailStrength,
            fluidDetailScaleM = fluidDetailScaleM,
            fluidSmokeColor = fluidSmokeColor,
            fluidGroundCollision = fluidGroundCollision,
            fluidTerrainCollision = fluidTerrainCollision,
            fluidCollidersEnabled = fluidCollidersEnabled,
        };
    }
}
