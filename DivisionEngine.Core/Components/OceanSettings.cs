//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components.FieldAttributes;
using DivisionEngine.Rendering.Ocean;

namespace DivisionEngine.Components
{
    /// <summary>
    /// Ocean surface settings, kept separate from <see cref="Environment"/> so water is a
    /// feature worlds opt into. A world with no <see cref="OceanSettings"/> component has
    /// no ocean; WorldTemplates attaches one to the Environment entity with the master
    /// switch off by default. The ocean pass reads these fields each frame.
    /// </summary>
    public class OceanSettings : IComponent
    {
        /// <summary>Quality tier for the ocean surface pass.</summary>
        public enum OceanQuality
        {
            Low = 0, Medium = 1, High = 2
        }

        [Foldout("Ocean", true)]
        [Tooltip("Master switch for the ocean surface pass. Off by default; the clear sky and terrain remain unchanged when off.")]
        public bool oceanEnabled = false;
        [Tooltip("Quality tier for the ocean surface pass: Low, Medium, or High.")]
        public OceanQuality oceanQuality = OceanQuality.Medium;
        [Tooltip("World Y sea level in metres.")]
        [Range(-1000f, 1000f)] public float oceanLevel = 0f;
        [Tooltip("Wave field seed; independent of MathUtilities.Random and --seed.")]
        [Range(0, 1000000)] public int oceanSeed = 1;
        [Tooltip("Multiplier on world time in seconds.")]
        [Range(0f, 4f)] public float oceanTimeScale = 1f;
        [Tooltip("Global wave amplitude multiplier; 0 = mirror-calm water.")]
        [Range(0f, 4f)] [EndFoldout] public float oceanWaveScale = 1f;

        [Foldout("Wind Waves")]
        [Tooltip("Wave-height control; 0 = flat water.")]
        [Range(0f, 6f)] public float oceanWaveHeight = 1.2f;
        [Tooltip("Wind heading in degrees in XZ: 0 = +X, 90 = +Z.")]
        [Range(0f, 360f)] public float oceanWindDirectionDeg = 45f;
        [Tooltip("Crest choppiness: 0 = plain cosine, 1 = sharpened crest shape.")]
        [Range(0f, 1f)] public float oceanChop = 0.65f;

        [Foldout("Detail Normals")]
        [Tooltip("Strength of the detail-normal band; 1 = full detail, 0 = geometry normal only (--no-ocean-detail).")]
        [Range(0f, 1f)] public float oceanDetailStrength = 1f;
        [Tooltip("Scale multiplier on the detail sampling coordinate; larger = larger detail waves.")]
        [Range(0.25f, 4f)] public float oceanDetailScale = 1f;
        [Tooltip("Detail-normal octaves: 0 = automatic by quality tier; 1..8 = explicit.")]
        [Range(0, 8)] public int oceanDetailOctaves = 0;

        [Foldout("Sea State")]
        [Tooltip("Sea-state coupling: Off keeps the manual wave settings; Auto reads the Environment wind and deterministic gust to drive amplitude, chop, foam, and roughness.")]
        public OceanSeaStateMode oceanSeaState = OceanSeaStateMode.Off;
        [Tooltip("Explicit wind speed in m/s; -1 = automatic from Environment wind strength. Clamped 0..40 when set.")]
        [Range(-1f, 40f)] public float oceanWindSpeed = -1f;
        [Tooltip("Deterministic gust strength 0..1; default .25 gives .75..1.25 on wind speed.")]
        [Range(0f, 1f)] public float oceanGustStrength = 0.25f;
        [Tooltip("Gust rate in Hz; default .07 Hz (about 14.3 s period).")]
        [Range(0.01f, 0.5f)] public float oceanGustRate = 0.07f;
        [Tooltip("Whitecap coverage target 0..1; -1 = automatic from wind speed.")]
        [Range(-1f, 1f)] public float oceanFoamCoverage = -1f;

        [Foldout("Reflection")]
        [Tooltip("Enable Fresnel sky reflection. Off keeps the deep-water body and the sun highlight only.")]
        public bool oceanReflectionEnabled = true;
        [Tooltip("Gain on the sampled sky reflection.")]
        [Range(0f, 2f)] public float oceanReflectionGain = 0.7f;
        [Tooltip("Linear deep-water body color (RGB; alpha ignored).")]
        [Color(false)] public float4 oceanDeepColor = new float4(0.010f, 0.030f, 0.042f, 1f);
        [Tooltip("Scale on the GGX sun highlight; 0 removes the sun glint.")]
        [Range(0f, 4f)] public float oceanSunHighlightStrength = 1f;

        [Foldout("Shoreline")]
        [Tooltip("Adopt depth-tested geometry behind the water (shoreline depth, shallow tint, and soft waterline). Off limits the ocean to sky pixels.")]
        public bool oceanShoreDepth = true;
        [Tooltip("Strength of the shallow tint; 0 = no tint, while depth adoption and the waterline stay on.")]
        [Range(0f, 1f)] public float oceanShallowTint = 1f;
        [Tooltip("1/e depth of the shallow tint in metres of vertical water column.")]
        [Range(0.1f, 50f)] public float oceanShallowDepthM = 4f;
        [Tooltip("Linear shallow-water color (RGB; alpha ignored).")]
        [Color(false)] public float4 oceanShallowColor = new float4(0.055f, 0.220f, 0.200f, 1f);
        [Tooltip("Soft waterline width in metres of water column; 0 = hard waterline.")]
        [Range(0f, 5f)] public float oceanShoreFadeM = 1.2f;

        [Foldout("Water Optics")]
        [Tooltip("Per-channel Beer-Lambert absorption and scattering body. 0 = baseline water body; above 0 enables the optics body.")]
        [Range(0f, 1f)] public float oceanWaterOptics = 0f;
        [Tooltip("Per-channel absorption coefficients (1/m), red first.")]
        public float3 oceanWaterAbsorption = new float3(0.30f, 0.070f, 0.020f);
        [Tooltip("Per-channel scattering coefficients (1/m); extinction c = a + b.")]
        public float3 oceanWaterScattering = new float3(0.010f, 0.014f, 0.018f);
        [Tooltip("Asymptotic scatter color (linear, multiplied by the light term).")]
        [Color(false)] public float4 oceanWaterDeepColor = new float4(0.010f, 0.060f, 0.095f, 1f);
        [Tooltip("Cap on the in-water ray path length in metres.")]
        [Range(1f, 400f)] public float oceanWaterMaxPathM = 200f;

        [Foldout("Horizon Blend")]
        [Tooltip("Far-water horizon blend amount; 0 = no horizon blend, 1 = full.")]
        [Range(0f, 1f)] public float oceanHorizonBlend = 1f;
        [Tooltip("Start of the far-water blend in metres of camera-to-water-hit distance.")]
        [Range(0f, 20000f)] public float oceanHorizonBlendStartM = 4000f;
        [Tooltip("End of the far-water blend in metres of camera-to-water-hit distance.")]
        [Range(1f, 40000f)] public float oceanHorizonBlendEndM = 9000f;

        [Foldout("Crest Foam")]
        [Tooltip("Master foam strength; 0 skips the foam path.")]
        [Range(0f, 1f)] public float oceanFoam = 0.6f;
        [Tooltip("Optional threshold on the crest, slope, and breakup foam core; 0 = off.")]
        [Range(0f, 1f)] public float oceanFoamThreshold = 0f;
        [Tooltip("Softness of the optional foam threshold.")]
        [Range(0.01f, 1f)] public float oceanFoamSoftness = 0.18f;
        [Tooltip("Crest height where foam starts, in wave-height units (default .70).")]
        [Range(0f, 2f)] public float oceanFoamCrestStart = 0.70f;
        [Tooltip("Crest height span for full foam, in wave-height units (default .55).")]
        [Range(0.05f, 3f)] public float oceanFoamCrestSpan = 0.55f;
        [Tooltip("Detail-slope magnitude where the slope foam gate starts (default .65).")]
        [Range(0f, 2f)] public float oceanFoamSlopeStart = 0.65f;
        [Tooltip("Detail-slope magnitude where the slope foam gate saturates (default 1.25).")]
        [Range(0.05f, 3f)] public float oceanFoamSlopeFull = 1.25f;
        [Tooltip("World-anchored breakup and coverage noise scale in metres; larger = larger patches.")]
        [Range(5f, 200f)] public float oceanFoamPatchScaleM = 35f;
        [Tooltip("Relative breakup noise scale; larger = lower frequency.")]
        [Range(0.5f, 30f)] public float oceanFoamDetailScaleM = 3.5f;
        [Tooltip("Breakup strength; 0 = smooth crest lobes, .9 = default breakup.")]
        [Range(0f, 1f)] public float oceanFoamDetailStrength = 0.9f;

        [Foldout("Sun Glitter")]
        [Tooltip("Enable Cox-Munk wind-slope sun glitter. Off uses the distance-widened GGX highlight.")]
        public bool oceanSunGlitterEnabled = false;
        [Tooltip("Multiplier on wind-slope sun glitter when enabled.")]
        [Range(0f, 4f)] public float oceanSunGlitterStrength = 1f;
        [Tooltip("Component-wise glitter clamp relative to sun color times sun intensity.")]
        [Range(1f, 256f)] public float oceanSunGlitterClamp = 32f;
        [Tooltip("Wind roughness applied to the GGX alpha from sea-state slope variance; 0 = sharp GGX. Ignored when sun glitter is enabled.")]
        [Range(0f, 1f)] public float oceanWindRoughness = 0f;

        [Foldout("Subsurface Scattering")]
        [Tooltip("Master subsurface-scattering strength; 0 skips the block.")]
        [Range(0f, 1f)] public float oceanSss = 1f;
        [Tooltip("Crest height where translucency starts, metres above mean (default .21).")]
        [Range(0f, 2f)] public float oceanSssCrestStartM = 0.21000001f;
        [Tooltip("Crest height span for full thinness, metres (default .33).")]
        [Range(0.05f, 3f)] public float oceanSssCrestSpanM = 0.33f;
        [Tooltip("Crest thickness reference in metres; thicker crests attenuate the transmitted crest term.")]
        [Range(0.02f, 4f)] public float oceanSssThicknessM = 0.80f;
        [Tooltip("Exponent of saturate(dot(rayDir, sunDir)) (default 4).")]
        [Range(0.5f, 8f)] public float oceanSssViewPower = 4f;
        [Tooltip("Gain on the crest-transmitted sun term (default 3).")]
        [Range(0f, 4f)] public float oceanSssGain = 3f;

        [Foldout("Foam Advection")]
        [Tooltip("Enable world-anchored foam advection and decay from the crest mask. Off = stateless foam.")]
        public bool oceanFoamAdvectEnabled = false;
        [Tooltip("Foam coverage decay time constant in seconds.")]
        [Range(0.5f, 20f)] public float oceanFoamDecaySeconds = 3f;
        [Tooltip("Diffusion coefficient in m^2/s.")]
        [Range(0f, 2f)] public float oceanFoamDiffusion = 0.25f;
        [Tooltip("Wind drift as a fraction of wind speed (0.03 = 3%).")]
        [Range(0f, 0.1f)] public float oceanFoamWindDrift = 0.03f;
        [Tooltip("Orbital slope advection scale; 0 = wind drift only.")]
        [Range(0f, 2f)] public float oceanFoamOrbital = 0.5f;
        [Tooltip("Square world-space domain side in metres, centred on the camera XZ.")]
        [Range(32f, 512f)] public float oceanFoamDomainM = 96f;
        [Tooltip("Injection multiplier on the foam source.")]
        [Range(0f, 4f)] public float oceanFoamInject = 1f;

        [Foldout("Dispersive Wave Layer")]
        [Tooltip("World-space periodic Airy/eWave residual layer. Off = pure Seascape heightfield.")]
        public bool oceanSimEnabled = true;
        [Tooltip("World-anchored periodic simulation tile size in metres.")]
        [Range(32f, 512f)] public float oceanSimDomainM = 128f;
        [Tooltip("Static water depth in metres for the finite-depth Airy dispersion relation.")]
        [Range(1f, 64f)] public float oceanSimDepthM = 8f;
        [Tooltip("Target RMS elevation of the dispersive residual in metres; 0 = flat residual.")]
        [Range(0f, 1.5f)] public float oceanSimAmplitudeM = 0.22f;

        // Ocean Fluid: a bounded FLIP/APIC cage that follows an OceanFluidTarget entity
        // (or falls back to oceanFluidAnchor). Off by default; the ocean surface pass and
        // fire/smoke are untouched while off. The Cage is 12 m cube, 5 m of water below
        // the sea datum and 7 m of air above it; see OceanFluidConstants.
        [Foldout("Ocean Fluid")]
        [Tooltip("Enable real FLIP/APIC 3D water in a bounded moving cage coupled to the ocean. Off by default; requires the ocean pass. Off allocates and dispatches nothing.")]
        public bool oceanFluidEnabled = false;
        [Tooltip("Ocean Fluid quality tier: Low = 40^3 / 80k particles, Medium = 48^3 / 140k particles, High = 64^3 / 300k particles.")]
        public OceanFluidQuality oceanFluidQuality = OceanFluidQuality.Medium;
        [Tooltip("FLIP -> ocean local height/foam feedback. Off still simulates and renders the local liquid but does not perturb the Seascape ocean.")]
        public bool oceanFluidCoupling = true;
        [Tooltip("Add FLIP-driven foam and splash whitewater to the local ocean and liquid surface.")]
        public bool oceanFluidFoam = true;
        [Tooltip("Follow target: add an OceanFluidTarget component to the hero object. This anchor is the fallback cage position in world metres when no enabled OceanFluidTarget exists.")]
        public float3 oceanFluidAnchor = new float3(0f, 0f, 0f);
        [Tooltip("Ocean Fluid diagnostic view; None renders the normal frame. OceanOnly/FlipOnly/Mask/Feedback/Pressure/Particles are debug views.")]
        public OceanFluidDebugView oceanFluidDebug = OceanFluidDebugView.None;
        [Tooltip("Pause the Ocean Fluid simulation while keeping the current particles/targets rendered.")]
        public bool oceanFluidPaused = false;
        [Tooltip("Deterministic particle initialization seed.")]
        [Range(0, 1000000)] public int oceanFluidSeed = 1;
        [Tooltip("Increment to clear particles and restart the Ocean Fluid cage deterministically.")]
        [Range(0, 1000000)] public int oceanFluidResetToken = 0;
        [HideInEditor] [EndFoldout] public int oceanFluidStateVersion = 0;

        public IComponent Clone() => new OceanSettings
        {
            oceanEnabled = oceanEnabled,
            oceanQuality = oceanQuality,
            oceanLevel = oceanLevel,
            oceanSeed = oceanSeed,
            oceanTimeScale = oceanTimeScale,
            oceanWaveScale = oceanWaveScale,
            oceanWaveHeight = oceanWaveHeight,
            oceanWindDirectionDeg = oceanWindDirectionDeg,
            oceanChop = oceanChop,
            oceanDetailStrength = oceanDetailStrength,
            oceanDetailScale = oceanDetailScale,
            oceanDetailOctaves = oceanDetailOctaves,
            oceanSeaState = oceanSeaState,
            oceanWindSpeed = oceanWindSpeed,
            oceanGustStrength = oceanGustStrength,
            oceanGustRate = oceanGustRate,
            oceanFoamCoverage = oceanFoamCoverage,
            oceanReflectionEnabled = oceanReflectionEnabled,
            oceanReflectionGain = oceanReflectionGain,
            oceanDeepColor = oceanDeepColor,
            oceanSunHighlightStrength = oceanSunHighlightStrength,
            oceanShoreDepth = oceanShoreDepth,
            oceanShallowTint = oceanShallowTint,
            oceanShallowDepthM = oceanShallowDepthM,
            oceanShallowColor = oceanShallowColor,
            oceanShoreFadeM = oceanShoreFadeM,
            oceanWaterOptics = oceanWaterOptics,
            oceanWaterAbsorption = oceanWaterAbsorption,
            oceanWaterScattering = oceanWaterScattering,
            oceanWaterDeepColor = oceanWaterDeepColor,
            oceanWaterMaxPathM = oceanWaterMaxPathM,
            oceanHorizonBlend = oceanHorizonBlend,
            oceanHorizonBlendStartM = oceanHorizonBlendStartM,
            oceanHorizonBlendEndM = oceanHorizonBlendEndM,
            oceanFoam = oceanFoam,
            oceanFoamThreshold = oceanFoamThreshold,
            oceanFoamSoftness = oceanFoamSoftness,
            oceanFoamCrestStart = oceanFoamCrestStart,
            oceanFoamCrestSpan = oceanFoamCrestSpan,
            oceanFoamSlopeStart = oceanFoamSlopeStart,
            oceanFoamSlopeFull = oceanFoamSlopeFull,
            oceanFoamPatchScaleM = oceanFoamPatchScaleM,
            oceanFoamDetailScaleM = oceanFoamDetailScaleM,
            oceanFoamDetailStrength = oceanFoamDetailStrength,
            oceanSunGlitterEnabled = oceanSunGlitterEnabled,
            oceanSunGlitterStrength = oceanSunGlitterStrength,
            oceanSunGlitterClamp = oceanSunGlitterClamp,
            oceanWindRoughness = oceanWindRoughness,
            oceanSss = oceanSss,
            oceanSssCrestStartM = oceanSssCrestStartM,
            oceanSssCrestSpanM = oceanSssCrestSpanM,
            oceanSssThicknessM = oceanSssThicknessM,
            oceanSssViewPower = oceanSssViewPower,
            oceanSssGain = oceanSssGain,
            oceanFoamAdvectEnabled = oceanFoamAdvectEnabled,
            oceanFoamDecaySeconds = oceanFoamDecaySeconds,
            oceanFoamDiffusion = oceanFoamDiffusion,
            oceanFoamWindDrift = oceanFoamWindDrift,
            oceanFoamOrbital = oceanFoamOrbital,
            oceanFoamDomainM = oceanFoamDomainM,
            oceanFoamInject = oceanFoamInject,
            oceanSimEnabled = oceanSimEnabled,
            oceanSimDomainM = oceanSimDomainM,
            oceanSimDepthM = oceanSimDepthM,
            oceanSimAmplitudeM = oceanSimAmplitudeM,
            oceanFluidEnabled = oceanFluidEnabled,
            oceanFluidQuality = oceanFluidQuality,
            oceanFluidCoupling = oceanFluidCoupling,
            oceanFluidFoam = oceanFluidFoam,
            oceanFluidAnchor = oceanFluidAnchor,
            oceanFluidDebug = oceanFluidDebug,
            oceanFluidPaused = oceanFluidPaused,
            oceanFluidSeed = oceanFluidSeed,
            oceanFluidResetToken = oceanFluidResetToken,
            oceanFluidStateVersion = oceanFluidStateVersion,
        };
    }
}
