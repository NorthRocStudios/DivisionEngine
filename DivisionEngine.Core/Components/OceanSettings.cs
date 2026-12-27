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
    /// switch off by default. The contract fields are read by RenderPipeline.Ocean.cs.
    /// </summary>
    public class OceanSettings : IComponent
    {
        /// <summary>Quality tier for the ocean surface pass.</summary>
        public enum OceanQuality
        {
            Low = 0, Medium = 1, High = 2
        }

        [Header("Ocean")]
        [Tooltip("Master switch for the ocean surface pass. Off by default; the clear sky and terrain remain unchanged when off.")]
        public bool oceanEnabled = false;
        [Tooltip("Quality tier for the ocean surface pass.")]
        public OceanQuality oceanQuality = OceanQuality.Medium;
        [Tooltip("World-Y sea datum in metres; the shoreline test scene sets about -50.")]
        [Range(-1000f, 1000f)] public float oceanLevel = 0f;
        [Tooltip("Wave/FFT field seed; independent of MathUtilities.Random and --seed.")]
        [Range(0, 1000000)] public int oceanSeed = 1;
        [Tooltip("Multiplier on worldData.time (seconds).")]
        [Range(0f, 4f)] public float oceanTimeScale = 1f;
        [Tooltip("Global wave amplitude multiplier; 0 = mirror-calm for reflection tests.")]
        [Range(0f, 4f)] public float oceanWaveScale = 1f;

        [Header("Ocean — wind waves")]
        [Tooltip("Legacy doc 02 field (4..16): accepted but ignored by the rebuilt Seascape field.")]
        [Range(4, 16)] public int oceanWaveCount = 12;
        [Tooltip("Legacy doc 02 field: accepted but ignored by the rebuilt Seascape field.")]
        [Range(0.5f, 64f)] public float oceanWaveMinWavelength = 4f;
        [Tooltip("Legacy doc 02 field: accepted but ignored by the rebuilt Seascape field.")]
        [Range(8f, 512f)] public float oceanWaveMaxWavelength = 64f;
        [Tooltip("Wave-height control: 1.2 maps to the Ms2SD1 A0=0.6 m ladder (sampled Hs ~1.57 m); 0 = flat.")]
        [Range(0f, 6f)] public float oceanWaveHeight = 1.2f;
        [Tooltip("Wind heading in degrees in XZ: 0 = +X, 90 = +Z.")]
        [Range(0f, 360f)] public float oceanWindDirectionDeg = 45f;
        [Tooltip("Legacy doc 02 fan angle: accepted but ignored by the rebuilt Seascape field.")]
        [Range(0f, 90f)] public float oceanWindSpreadDeg = 35f;
        [Tooltip("Crest choppiness: 0 = plain cosine, 1 = exp-sine crest shape.")]
        [Range(0f, 1f)] public float oceanChop = 0.65f;

        [Header("Ocean — reflection")]
        [Tooltip("Enable Fresnel sky reflection. Off keeps the deep-water body and the sun highlight only (the 03-neutral A/B switch).")]
        public bool oceanReflectionEnabled = true;
        [Tooltip("Gain on the sampled sky reflection; 0.7 with the capped Seascape Fresnel (round-3 visual tuning).")]
        [Range(0f, 2f)] public float oceanReflectionGain = 0.7f;
        [Tooltip("Linear deep-water body colour (RGB; alpha ignored). Default is the 03 placeholder colour.")]
        [Color(false)] public float4 oceanDeepColor = new float4(0.010f, 0.030f, 0.042f, 1f);
        [Tooltip("Scale on the single GGX sun highlight; 0 removes the sun glint.")]
        [Range(0f, 4f)] public float oceanSunHighlightStrength = 1f;

        [Header("Ocean - detail normals")]
        [Tooltip("Strength of the rebuilt Seascape detail-normal band; 1 = current look, 0 = geometry normal only (--no-ocean-detail).")]
        [Range(0f, 1f)] public float oceanDetailStrength = 1f;
        [Tooltip("Scale multiplier on the Seascape detail sampling coordinate (1 = rebuilt baseline; larger = larger detail waves).")]
        [Range(0.25f, 4f)] public float oceanDetailScale = 1f;
        [Tooltip("Detail-normal octaves: 0 = auto by tier (Low 4, Medium/High 5, the rebuilt baseline); 1..8 = explicit.")]
        [Range(0, 8)] public int oceanDetailOctaves = 0;

        [Header("Ocean — sea state")]
        [Tooltip("Doc 09 sea-state coupling: Off (default) keeps the rebuilt manual wave settings; Auto reads Environment wind + deterministic gust and drives amplitude, chop, foam and roughness.")]
        public OceanSeaStateMode oceanSeaState = OceanSeaStateMode.Off;
        [Tooltip("Explicit U10 wind speed in m/s; -1 = auto from Environment.windStrength (4 + 20*s). Clamped 0..40 when set.")]
        [Range(-1f, 40f)] public float oceanWindSpeed = -1f;
        [Tooltip("Deterministic gust strength: 0..1; default .25 gives .75..1.25 on U10.")]
        [Range(0f, 1f)] public float oceanGustStrength = 0.25f;
        [Tooltip("Gust rate in Hz; default .07 Hz (period ~14.3 s).")]
        [Range(0.01f, 0.5f)] public float oceanGustRate = 0.07f;
        [Tooltip("Override for the whitecap coverage target (0..1); -1 = auto from the U10 prior. 07 owns the look.")]
        [Range(-1f, 1f)] public float oceanFoamCoverage = -1f;

        [Header("Shoreline")]
        [Tooltip("Doc 06: adopt depth-tested geometry behind the water (shoreline depth, shallow tint and soft waterline). Off = the pre-06 sky-only path.")]
        public bool oceanShoreDepth = true;
        [Tooltip("Doc 06: strength of the shallow tint (0 = no tint; depth adoption and the waterline stay on).")]
        [Range(0f, 1f)] public float oceanShallowTint = 1f;
        [Tooltip("Doc 06: 1/e depth of the shallow tint in metres of vertical water column.")]
        [Range(0.1f, 50f)] public float oceanShallowDepthM = 4f;
        [Tooltip("Doc 06: linear shallow/stand-in colour (rgb; alpha ignored).")]
        [Color(false)] public float4 oceanShallowColor = new float4(0.055f, 0.220f, 0.200f, 1f);
        // Post-review fix (2026-12-26 03:40 ET): the 0.35 m default left the bright shallow
        // stand-in exposed as a pale rim at distant/steep shore contacts (see after/phase1a/
        // shore-fade-fix/). 2 m of water column lets the same 06 waterline blend reach the
        // shallow band; --ocean-shore-fade restores any value, incl. the 1A default 0.35.
        [Tooltip("Doc 06: soft waterline width in metres of water column (default 2.0 since the 2026-12-26 shoreline-rim fix; 1A used 0.35).")]
        [Range(0f, 5f)] public float oceanShoreFadeM = 1.2f;

        [Header("Water optics")]
        [Tooltip("Doc 10: per-channel Beer-Lambert absorption/scattering body. 0 = rebuilt Seascape baseline (default); >0 = restored optics body.")]
        [Range(0f, 1f)] public float oceanWaterOptics = 0f;
        [Tooltip("Doc 10: per-channel absorption coefficients (1/m), red first.")]
        public float3 oceanWaterAbsorption = new float3(0.30f, 0.070f, 0.020f);
        [Tooltip("Doc 10: per-channel scattering coefficients (1/m); extinction c = a + b.")]
        public float3 oceanWaterScattering = new float3(0.010f, 0.014f, 0.018f);
        [Tooltip("Doc 10: asymptotic scatter colour (linear, multiplied by the light term).")]
        [Color(false)] public float4 oceanWaterDeepColor = new float4(0.010f, 0.060f, 0.095f, 1f);
        [Tooltip("Doc 10: cap on the in-water ray path length in metres.")]
        [Range(1f, 400f)] public float oceanWaterMaxPathM = 200f;

        [Header("Horizon blend")]
        [Tooltip("Doc 12: far-water horizon blend amount. 0 = the pre-blend body bytes; 1 = shipped default after the seam gate failed.")]
        [Range(0f, 1f)] public float oceanHorizonBlend = 1f;
        [Tooltip("Doc 12: start of the far-water blend in metres of camera-to-water-hit distance (06 caps depthRayM at 400 m).")]
        [Range(0f, 20000f)] public float oceanHorizonBlendStartM = 4000f;
        [Tooltip("Doc 12: end of the far-water blend in metres of camera-to-water-hit distance.")]
        [Range(1f, 40000f)] public float oceanHorizonBlendEndM = 9000f;

        [Header("Crest foam")]
        [Tooltip("Doc 07: master foam strength. 0 skips the foam path (byte-exact pre-07 frame).")]
        [Range(0f, 1f)] public float oceanFoam = 0.6f;
        [Tooltip("Doc 07: optional threshold on the rebuilt crest/slope/breakup core; 0 = off (default, neutral look).")]
        [Range(0f, 1f)] public float oceanFoamThreshold = 0f;
        [Tooltip("Doc 07: softness of the optional threshold gate.")]
        [Range(0.01f, 1f)] public float oceanFoamSoftness = 0.18f;
        [Tooltip("Doc 07: crest height start in rebuilt Seascape A0 units (default .70 = the current 0.42 m at A0 .6).")]
        [Range(0f, 2f)] public float oceanFoamCrestStart = 0.70f;
        [Tooltip("Doc 07: crest height span in rebuilt Seascape A0 units (default .55 = the current 0.33 m).")]
        [Range(0.05f, 3f)] public float oceanFoamCrestSpan = 0.55f;
        [Tooltip("Doc 07: detail-slope magnitude where the rebuilt slope gate starts (default .65 = current look).")]
        [Range(0f, 2f)] public float oceanFoamSlopeStart = 0.65f;
        [Tooltip("Doc 07: detail-slope magnitude where the rebuilt slope gate saturates (default 1.25 = current look).")]
        [Range(0.05f, 3f)] public float oceanFoamSlopeFull = 1.25f;
        [Tooltip("Doc 07: world-anchored breakup/coverage noise scale in metres; larger = larger patches (default 35 = rebuilt baseline).")]
        [Range(5f, 200f)] public float oceanFoamPatchScaleM = 35f;
        [Tooltip("Doc 07: relative breakup noise scale (default 3.5 = rebuilt baseline; larger = lower frequency).")]
        [Range(0.5f, 30f)] public float oceanFoamDetailScaleM = 3.5f;
        [Tooltip("Doc 07: breakup strength; 0 = smooth crest lobes, .9 = rebuilt baseline (the old .6 default was for the old gate).")]
        [Range(0f, 1f)] public float oceanFoamDetailStrength = 0.9f;

        [Header("Sun glitter")]
        [Tooltip("Doc 16: Cox-Munk wind-slope sun glitter. Off (default) = the rebuilt distance-widened GGX highlight.")]
        public bool oceanSunGlitterEnabled = false;
        [Tooltip("Doc 16: multiplier on the wind-slope sun glitter when enabled.")]
        [Range(0f, 4f)] public float oceanSunGlitterStrength = 1f;
        [Tooltip("Doc 16: component-wise glitter clamp relative to sunColor*sunIntensity.")]
        [Range(1f, 256f)] public float oceanSunGlitterClamp = 32f;
        [Tooltip("Doc 16: wind roughness on the rebuilt GGX alpha, from sea-state slope variance; 0 = current GGX (default). Ignored when Cox-Munk is on.")]
        [Range(0f, 1f)] public float oceanWindRoughness = 0f;

        [Header("Subsurface scattering")]
        [Tooltip("Doc 11: master subsurface-scattering strength. 0 skips the block (byte-exact 10/1A frame).")]
        [Range(0f, 1f)] public float oceanSss = 1f;
        [Tooltip("Doc 11: crest height where translucency starts, metres above mean (default .21 = rebuilt look).")]
        [Range(0f, 2f)] public float oceanSssCrestStartM = 0.21000001f; // .35*0.6 in float32 = exact rebuilt baseline
        [Tooltip("Doc 11: crest height span for full thinness, metres (default .33 = rebuilt look).")]
        [Range(0.05f, 3f)] public float oceanSssCrestSpanM = 0.33f;
        [Tooltip("Doc 11: crest thickness reference, metres (default .8 = neutral/current; thicker attenuates the transmitted crest term).")]
        [Range(0.02f, 4f)] public float oceanSssThicknessM = 0.80f;
        [Tooltip("Doc 11: exponent of saturate(dot(rayDir, sunDir)) (default 4 = rebuilt look).")]
        [Range(0.5f, 8f)] public float oceanSssViewPower = 4f;
        [Tooltip("Doc 11: calibration gain on the crest-transmitted sun term. Phase 1B calibration: 1.0 -> 3.0 (backlit gate at U18 low sun).")]
        [Range(0f, 4f)] public float oceanSssGain = 3f;

        [Header("FFT spectrum (superseded — accepted/ignored)")]
        [Tooltip("Superseded legacy doc 20/21 FFT option (accepted; ignored by the Seascape + Airy rebuild).")]
        public bool oceanFftEnabled = false;
        [Tooltip("Superseded legacy doc 20 FFT field (accepted; ignored).")]
        public int oceanFftResolution = 256;
        [Tooltip("Superseded legacy doc 20 FFT field (accepted; ignored).")]
        [Range(0f, 40f)] public float oceanFftWindSpeed = 12f;
        [Tooltip("Superseded legacy doc 20 FFT field (accepted; ignored).")]
        [Range(0f, 1.5f)] public float oceanFftChoppiness = 0.8f;
        [Tooltip("Superseded legacy doc 20 FFT field (accepted; ignored).")]
        [Range(0f, 4f)] public float oceanFftAmplitude = 1f;
        [Tooltip("Superseded legacy doc 20 FFT field (accepted; ignored).")]
        [Range(8f, 1024f)] public float oceanFftTileSize = 64f;
        [Tooltip("Superseded legacy doc 20 FFT field (accepted; ignored).")]
        [Range(0, 4)] public int oceanFftDebugView = 0;
        [Tooltip("Superseded legacy doc 21 FFT field (accepted; ignored).")]
        [Range(0.25f, 4f)] public float oceanFftLodBias = 1f;
        [Tooltip("Superseded legacy doc 21 FFT field (accepted; ignored).")]
        [Range(0.25f, 4f)] public float oceanFftBandScale = 1f;
        [Tooltip("Superseded legacy doc 21 FFT field (accepted; ignored).")]
        [Range(0f, 2f)] public float oceanFftFoamStrength = 1f;

        [Header("Foam advection (doc 15)")]
        [Tooltip("Doc 15: opt-in world-anchored foam ping-pong/advection/decay fed by the rebuilt crest mask. Off (default) = stateless rebuilt foam.")]
        public bool oceanFoamAdvectEnabled = false;
        [Tooltip("Doc 15: foam coverage decay time constant in seconds.")]
        [Range(0.5f, 20f)] public float oceanFoamDecaySeconds = 3f;
        [Tooltip("Doc 15: diffusion coefficient in m^2/s.")]
        [Range(0f, 2f)] public float oceanFoamDiffusion = 0.25f;
        [Tooltip("Doc 15: wind drift as a fraction of U10 (0.03 * U10 m/s).")]
        [Range(0f, 0.1f)] public float oceanFoamWindDrift = 0.03f;
        [Tooltip("Doc 15: orbital slope advection scale (0 = wind drift only).")]
        [Range(0f, 2f)] public float oceanFoamOrbital = 0.5f;
        [Tooltip("Doc 15: square world-space domain side in metres, centred on the camera XZ.")]
        [Range(32f, 512f)] public float oceanFoamDomainM = 96f;
        [Tooltip("Doc 15: injection multiplier on the 07 foam source.")]
        [Range(0f, 4f)] public float oceanFoamInject = 1f;

        [Header("Temporal history (doc 19)")]
        [Tooltip("Doc 19: opt-in pre-AP water history strength; 0 (default) = direct rebuilt output, no history.")]
        [Range(0f, 1f)] public float oceanTemporalStrength = 0f;
        [Tooltip("Doc 19: diagnostic view (0 normal, 1 weight, 2 rejection, 3 count, 4 history).")]
        [Range(0, 4)] public int oceanTemporalDebug = 0;

        [Header("Ocean - dispersive wave layer")]
        [Tooltip("World-space periodic Airy/eWave residual (Jeschke & Wojtan 2023, surface branch only). Off = pure Seascape heightfield.")]
        public bool oceanSimEnabled = true;
        [Tooltip("World-anchored periodic simulation tile size in metres (origin at world XZ 0,0).")]
        [Range(32f, 512f)] public float oceanSimDomainM = 128f;
        [Tooltip("Static water depth in metres for the finite-depth Airy dispersion relation omega = sqrt(g k tanh(k h)).")]
        [Range(1f, 64f)] public float oceanSimDepthM = 8f;
        [Tooltip("Target RMS elevation of the dispersive residual in metres; 0 = flat residual.")]
        [Range(0f, 1.5f)] public float oceanSimAmplitudeM = 0.22f;

        public IComponent Clone() => new OceanSettings
        {
            oceanEnabled = oceanEnabled,
            oceanQuality = oceanQuality,
            oceanLevel = oceanLevel,
            oceanSeed = oceanSeed,
            oceanTimeScale = oceanTimeScale,
            oceanWaveScale = oceanWaveScale,
            oceanWaveCount = oceanWaveCount,
            oceanWaveMinWavelength = oceanWaveMinWavelength,
            oceanWaveMaxWavelength = oceanWaveMaxWavelength,
            oceanWaveHeight = oceanWaveHeight,
            oceanWindDirectionDeg = oceanWindDirectionDeg,
            oceanWindSpreadDeg = oceanWindSpreadDeg,
            oceanChop = oceanChop,
            oceanReflectionEnabled = oceanReflectionEnabled,
            oceanReflectionGain = oceanReflectionGain,
            oceanDeepColor = oceanDeepColor,
            oceanSunHighlightStrength = oceanSunHighlightStrength,
            oceanDetailStrength = oceanDetailStrength,
            oceanDetailScale = oceanDetailScale,
            oceanDetailOctaves = oceanDetailOctaves,
            oceanSeaState = oceanSeaState,
            oceanWindSpeed = oceanWindSpeed,
            oceanGustStrength = oceanGustStrength,
            oceanGustRate = oceanGustRate,
            oceanFoamCoverage = oceanFoamCoverage,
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
            oceanFftEnabled = oceanFftEnabled,
            oceanFftResolution = oceanFftResolution,
            oceanFftWindSpeed = oceanFftWindSpeed,
            oceanFftChoppiness = oceanFftChoppiness,
            oceanFftAmplitude = oceanFftAmplitude,
            oceanFftTileSize = oceanFftTileSize,
            oceanFftDebugView = oceanFftDebugView,
            oceanFftLodBias = oceanFftLodBias,
            oceanFftBandScale = oceanFftBandScale,
            oceanFftFoamStrength = oceanFftFoamStrength,
            oceanFoamAdvectEnabled = oceanFoamAdvectEnabled,
            oceanFoamDecaySeconds = oceanFoamDecaySeconds,
            oceanFoamDiffusion = oceanFoamDiffusion,
            oceanFoamWindDrift = oceanFoamWindDrift,
            oceanFoamOrbital = oceanFoamOrbital,
            oceanFoamDomainM = oceanFoamDomainM,
            oceanFoamInject = oceanFoamInject,
            oceanTemporalStrength = oceanTemporalStrength,
            oceanTemporalDebug = oceanTemporalDebug,
            oceanSimEnabled = oceanSimEnabled,
            oceanSimDomainM = oceanSimDomainM,
            oceanSimDepthM = oceanSimDepthM,
            oceanSimAmplitudeM = oceanSimAmplitudeM,
        };
    }
}
