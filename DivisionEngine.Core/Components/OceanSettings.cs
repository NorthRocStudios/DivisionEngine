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
        [Tooltip("Number of directional wave components in the swell field (4..16).")]
        [Range(4, 16)] public int oceanWaveCount = 12;
        [Tooltip("Shortest wavelength in the wave ladder, in metres.")]
        [Range(0.5f, 64f)] public float oceanWaveMinWavelength = 4f;
        [Tooltip("Longest wavelength in the wave ladder, in metres.")]
        [Range(8f, 512f)] public float oceanWaveMaxWavelength = 64f;
        [Tooltip("Significant wave height (4 sigma) in metres; 0 = flat.")]
        [Range(0f, 6f)] public float oceanWaveHeight = 1.2f;
        [Tooltip("Wind heading in degrees in XZ: 0 = +X, 90 = +Z.")]
        [Range(0f, 360f)] public float oceanWindDirectionDeg = 45f;
        [Tooltip("Half-angle fan of directional spread around the wind heading, in degrees.")]
        [Range(0f, 90f)] public float oceanWindSpreadDeg = 35f;
        [Tooltip("Crest choppiness: 0 = plain cosine, 1 = exp-sine crest shape.")]
        [Range(0f, 1f)] public float oceanChop = 0.65f;

        [Header("Ocean — reflection")]
        [Tooltip("Enable Fresnel sky reflection. Off keeps the deep-water body and the sun highlight only (the 03-neutral A/B switch).")]
        public bool oceanReflectionEnabled = true;
        [Tooltip("Gain on the sampled sky reflection; 1.0 is calibrated against the SDF's sky scale.")]
        [Range(0f, 2f)] public float oceanReflectionGain = 1f;
        [Tooltip("Linear deep-water body colour (RGB; alpha ignored). Default is the 03 placeholder colour.")]
        [Color(false)] public float4 oceanDeepColor = new float4(0.010f, 0.030f, 0.042f, 1f);
        [Tooltip("Scale on the single GGX sun highlight; 0 removes the sun glint.")]
        [Range(0f, 4f)] public float oceanSunHighlightStrength = 1f;

        [Header("Ocean - detail normals")]
        [Tooltip("Strength of the shading-only detail-normal band; 0 = detail off (the doc 04 look). Phase-0 repair: default 0 until the 05 look gates pass at a non-zero default.")]
        [Range(0f, 1f)] public float oceanDetailStrength = 0f;
        [Tooltip("Wavelength multiplier for the detail ladder; smaller = finer ripples (default 1 = 2.4 m down to 0.22 m).")]
        [Range(0.25f, 4f)] public float oceanDetailScale = 1f;
        [Tooltip("Number of detail-normal octaves (0..8); 0 = detail off. Default 5.")]
        [Range(0, 8)] public int oceanDetailOctaves = 5;

        [Header("Ocean — sea state")]
        [Tooltip("Doc 09 sea-state coupling: Auto reads Environment wind + deterministic gust; Off bypasses the coupling to the 02 manual fields.")]
        public OceanSeaStateMode oceanSeaState = OceanSeaStateMode.Auto;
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
        [Range(0f, 5f)] public float oceanShoreFadeM = 2f;

        [Header("Water optics")]
        [Tooltip("Doc 10: master switch for the per-channel Beer-Lambert body. 0 reproduces the 06 body exactly.")]
        [Range(0f, 1f)] public float oceanWaterOptics = 1f;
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
        };
    }
}
