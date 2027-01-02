//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components.FieldAttributes;
using DivisionEngine.Rendering.Ocean;
using DivisionEngine.MathUtilities;
namespace DivisionEngine.Components
{
    /// <summary>
    /// Ocean surface settings. Kept separate from <see cref="Environment"/> so water is a
    /// feature worlds opt into; a world with no <see cref="OceanSettings"/> component has no
    /// ocean. Controls are grouped by authoring intent: Ocean (master), Waves, Wave Bands,
    /// Wave Fold &amp; Detail, Sea State, Water Body, Crest Subsurface, Reflection &amp;
    /// Refraction, Sun &amp; Shadows, Shoreline, Wet Band, Foam and Ocean Fluid. The defaults
    /// preserve the calibrated spectral ocean look; the physical F4/F5 models remain opt-ins.
    /// Shoreline includes the default-on SDF coastline wave-height curve, its reach and strength,
    /// plus the legacy terrain-depth damping fallback that is active only at strength 0.
    /// </summary>
    public class OceanSettings : IComponent
    {
        /// <summary>Quality tier for the ocean surface pass.</summary>
        public enum OceanQuality
        {
            Low = 0, Medium = 1, High = 2
        }

        [Foldout("Ocean", true)]
        [DisplayName("Enabled")]
        [Tooltip("Master switch for the ocean surface pass. On by default; the clear sky and terrain remain unchanged when off.")]
        public bool oceanEnabled = true;
        [DisplayName("Quality")]
        [Tooltip("Quality tier for the ocean surface pass: Low, Medium, or High (default High).")]
        public OceanQuality oceanQuality = OceanQuality.High;
        [DisplayName("Sea Level (m)")]
        [Tooltip("World Y sea level in metres.")]
        [Range(-1000f, 1000f)] public float oceanLevel = 0f;
        [DisplayName("Time Scale")]
        [Tooltip("Multiplier on world time in seconds.")]
        [Range(0f, 4f)] public float oceanTimeScale = 1f;
        [EndFoldout]
        [DisplayName("Seed")]
        [Tooltip("Wave field seed; independent of MathUtilities.Random and --seed.")]
        [Range(0, 1000000)] public int oceanSeed = 1;
        [Foldout("Waves", false)]
        [DisplayName("Wave Height (m)")]
        [Tooltip("Target total significant wave height in metres (4 sigma) for the combined wind-sea + swell field; 0 = flat geometry.")]
        [Range(0f, 6f)] public float oceanWaveHeight = 1.173913f;
        [DisplayName("Wave Amplitude")]
        [Tooltip("Amplitude (height) multiplier on the spectral wave field; 0 = flat geometry (micro-detail normals remain unless Detail Gain is also 0). Horizontal wavelength and width are controlled per wave band under Wave Bands.")]
        [Range(0f, 4f)] public float oceanWaveScale = 1f;
        [DisplayName("Spectrum Model")]
        [Tooltip("Wind-sea spectrum shape: JONSWAP (fetch-limited), Pierson-Moskowitz (fully developed), or Phillips.")]
        public OceanSpectrumModel oceanSpectrumModel = OceanSpectrumModel.Jonswap;
        [DisplayName("Wind Speed (m/s)")]
        [Tooltip("Wind speed in m/s (0..40) driving the wind-sea shape and roughness; -1 = Environment wind strength in Auto (4 + 20*windStrength), or 10 m/s fallback in Off.")]
        [Range(-1f, 40f)] public float oceanWindSpeed = -1f;
        [DisplayName("Wind Direction (°)")]
        [Tooltip("Manual wind heading in degrees in XZ: 0 = +X, 90 = +Z. Off uses this heading; Auto follows Environment.windDirection.")]
        [Range(0f, 360f)] public float oceanWindDirectionDeg = 45f;
        [DisplayName("Wind Fetch (m)")]
        [Tooltip("Wind fetch in metres; sets the wind-sea peak period for JONSWAP/PM with the wind speed.")]
        [Range(1000f, 500000f)] public float oceanFetchM = 100000f;
        [DisplayName("Swell Height (m)")]
        [Tooltip("Swell significant wave height in metres (4 sigma); part of the total target wave height.")]
        [Range(0f, 6f)] public float oceanSwellHeightM = 1.5f;
        [DisplayName("Swell Period (s)")]
        [Tooltip("Swell peak period in seconds.")]
        [Range(2f, 30f)] public float oceanSwellPeriodS = 7.2f;
        [DisplayName("Swell Direction (°)")]
        [Tooltip("Swell heading in degrees in XZ: 0 = +X, 90 = +Z.")]
        [Range(0f, 360f)] public float oceanSwellDirectionDeg = 139.09091f;
        [DisplayName("Swell Spread (°)")]
        [Tooltip("Swell directional spread (full width at half maximum, degrees; note the shader exponent gives 2x this as FWHM).")]
        [Range(5f, 90f)] public float oceanSwellSpreadDeg = 58.333332f;
        [DisplayName("Wind Alignment")]
        [Tooltip("Wind-sea directional alignment 0..1; larger = narrower, more aligned wind sea.")]
        [Range(0f, 1f)] public float oceanSpectrumAlignment = 0.0625f;
        [DisplayName("Turbulence")]
        [Tooltip("Directional turbulence 0..1; broadens the wind sea and boosts the high-frequency detail bands.")]
        [Range(0f, 1f)] public float oceanSpectrumTurbulence = 0.12f;
        [EndFoldout]
        [DisplayName("Choppiness")]
        [Tooltip("Spectral choppiness master 0..2; scales the per-band displacement chop (0 = no horizontal displacement).")]
        [Range(0f, 2f)] public float oceanSpectrumChop = 1.55f;
        [Foldout("Wave Bands", false)]
        [DisplayName("Swell Gain")]
        [Tooltip("Long-swell band gain (0 disables the band).")]
        [Range(0f, 4f)] public float oceanSpectrumGainSwell = 3.3442624f;
        [DisplayName("Wind Sea Gain")]
        [Tooltip("Wind-sea band gain (0 disables the band).")]
        [Range(0f, 4f)] public float oceanSpectrumGainWind = 1.4468085f;
        [DisplayName("Ripple Gain")]
        [Tooltip("Ripple band gain (0 disables the band).")]
        [Range(0f, 4f)] public float oceanSpectrumGainRipple = 0.5614035f;
        [DisplayName("Detail Gain")]
        [Tooltip("Normal-only micro-detail slope gain for the detail bands; 0 disables them.")]
        [Range(0f, 4f)] public float oceanSpectrumGainDetail = 1.25f;
        [DisplayName("Overall Wavelength")]
        [Tooltip("Master along-travel wavelength multiplier for every wave band (1 = current; 2 = twice as long). Multiplies the per-band wavelength scale and the wavelength curve. Height targets are unchanged; slopes, fold and dispersion follow physical wavelength.")]
        [Range(0.25f, 4f)] public float oceanSpectrumHorizontalScale = 0.769802f;
        [DisplayName("Swell Wavelength")]
        [Tooltip("Long-swell c0 along-travel wavelength multiplier (1 = current; 2 = twice as long along the swell axis). Falls back to the swell heading for its width axis when anisotropic.")]
        [Range(0.25f, 4f)] public float oceanSpectrumWavelengthScale0 = 1f;
        [DisplayName("Swell Width")]
        [Tooltip("Long-swell c0 widthwise (across-travel, perpendicular to the swell axis) multiplier (1 = current; 2 = twice as wide). Stretches crests across the wave direction.")]
        [Range(0.25f, 4f)] public float oceanSpectrumWidthScale0 = 0.75f;
        [DisplayName("Wind Sea Wavelength")]
        [Tooltip("Wind-sea c1 along-travel wavelength multiplier (1 = current; 2 = twice as long along the wind axis). Falls back to the wind heading for its width axis when anisotropic.")]
        [Range(0.25f, 4f)] public float oceanSpectrumWavelengthScale1 = 1f;
        [DisplayName("Wind Sea Width")]
        [Tooltip("Wind-sea c1 widthwise (across-travel, perpendicular to the wind axis) multiplier.")]
        [Range(0.25f, 4f)] public float oceanSpectrumWidthScale1 = 1f;
        [DisplayName("Ripple Wavelength")]
        [Tooltip("Ripple c2 along-travel wavelength multiplier (1 = current; 2 = twice as long along the wind axis).")]
        [Range(0.25f, 4f)] public float oceanSpectrumWavelengthScale2 = 1f;
        [DisplayName("Ripple Width")]
        [Tooltip("Ripple c2 widthwise (across-travel, perpendicular to the wind axis) multiplier.")]
        [Range(0.25f, 4f)] public float oceanSpectrumWidthScale2 = 1f;
        [DisplayName("Detail 1 Wavelength")]
        [Tooltip("Detail c3 along-travel wavelength multiplier (normal-only band; slopes stay normalized to the base target).")]
        [Range(0.25f, 4f)] public float oceanSpectrumWavelengthScale3 = 1f;
        [DisplayName("Detail 1 Width")]
        [Tooltip("Detail c3 widthwise (across-travel) multiplier; normal-only band.")]
        [Range(0.25f, 4f)] public float oceanSpectrumWidthScale3 = 1f;
        [DisplayName("Detail 2 Wavelength")]
        [Tooltip("Detail c4 along-travel wavelength multiplier (normal-only band; slopes stay normalized to the base target).")]
        [Range(0.25f, 4f)] public float oceanSpectrumWavelengthScale4 = 1f;
        [DisplayName("Detail 2 Width")]
        [Tooltip("Detail c4 widthwise (across-travel) multiplier; normal-only band.")]
        [Range(0.25f, 4f)] public float oceanSpectrumWidthScale4 = 1f;
        [DisplayName("Detail 3 Wavelength")]
        [Tooltip("Detail c5 along-travel wavelength multiplier (normal-only band; slopes stay normalized to the base target).")]
        [Range(0.25f, 4f)] public float oceanSpectrumWavelengthScale5 = 1f;
        [DisplayName("Detail 3 Width")]
        [Tooltip("Detail c5 widthwise (across-travel) multiplier; normal-only band.")]
        [Range(0.25f, 4f)] public float oceanSpectrumWidthScale5 = 1f;
        [DisplayName("Amplitude Curve")]
        [Tooltip("Band amplitude envelope: x = normalized band index (0 = c0 long swell ... 1 = c5 detail), y = amplitude multiplier 0..4. Variance scales by y^2 for c0..c5 and seaAmp follows the geometric total. Empty/cleared = identity 1.0.")]
        public Curve oceanSpectrumAmplitudeCurve = Curve.Constant(0f, 1f, 1f);
        [EndFoldout]
        [DisplayName("Wavelength Curve")]
        [Tooltip("Band wavelength envelope: x = normalized band index (0 = c0 long swell ... 1 = c5 detail), y = along-travel wavelength multiplier. Multiplies each band's wavelength scale after oceanSpectrumHorizontalScale; effective along scale is clamped to 0.25..4. Empty/cleared = identity 1.0.")]
        public Curve oceanSpectrumWavelengthCurve = Curve.Constant(0f, 1f, 1f);
        [Foldout("Wave Fold & Detail", false)]
        [DisplayName("Fold Start")]
        [Tooltip("Jacobian threshold where spectral fold/foam starts (J0; larger = more fold area).")]
        [Range(-1f, 1f)] public float oceanSpectrumFoldStart = 0.632653f;
        [DisplayName("Fold Softness")]
        [Tooltip("Softness of the spectral fold ramp (J0 - softness reaches full fold).")]
        [Range(0.01f, 1f)] public float oceanSpectrumFoldSoftness = 0.2575f;
        [DisplayName("Fold Foam")]
        [Tooltip("Strength of the spectral Jacobian/fold contribution to foam; 0 = fold does not drive foam.")]
        [Range(0f, 1f)] public float oceanSpectrumFoldFoam = 1f;
        [DisplayName("Detail Distance")]
        [Tooltip("Multiplier on detail LOD fade distances; larger = keep detail farther.")]
        [Range(0.25f, 4f)] public float oceanSpectrumLodBias = 1f;
        [EndFoldout]
        [DisplayName("Slope Strength")]
        [Tooltip("Gain on FFT band normal slopes only (height, displacement and fold are unchanged); 1 = physical FFT slopes, values above 1 are an artistic faceting boost.")]
        [Range(0f, 3f)] public float oceanSpectrumNormalGain = 1f;
        [Foldout("Sea State", false)]
        [DisplayName("Mode")]
        [Tooltip("Sea-state coupling: Off uses the manual wind speed and heading; Auto derives the wind base from oceanWindSpeed (or Environment wind strength when -1), adds a deterministic gust from oceanSeed, and drives spectral Hs, heading and roughness. Default Off (TestWater9).")]
        public OceanSeaStateMode oceanSeaState = OceanSeaStateMode.Off;
        [DisplayName("Gust Strength")]
        [Tooltip("Deterministic gust strength 0..1; Auto only. Default .25 gives .75..1.25 on wind speed.")]
        [Range(0f, 1f)] public float oceanGustStrength = 0.25f;
        [EndFoldout]
        [DisplayName("Gust Rate (Hz)")]
        [Tooltip("Gust rate in Hz; Auto only. Default .127 Hz (about 7.9 s period; TestWater9).")]
        [Range(0.01f, 0.5f)] public float oceanGustRate = 0.12717392f;
        [Foldout("Water Body", false)]
        [DisplayName("Derive From Water Optics")]
        [Tooltip("OPT-IN physical F5 in-water transport (default OFF after the keep/remove review; the captured water look is the legacy calibrated Deep Color body). ON derives the body from Absorption/Scattering (R_inf, K_d, refracted sun, single scatter + asymptotic deep); Deep Color Override is then ignored. OFF = calibrated legacy/art body (golden default; windsea also uses it).")]
        public bool oceanDeepColorFromIops = false;
        [DisplayName("Deep Color Override")]
        [Tooltip("Deep-water body colour for the default calibrated legacy body (Derive From Water Optics off; golden 0.12/0.30/0.55; linear RGB; alpha ignored). The opt-in F5 physical transport ignores it. Windsea uses its own override.")]
        [Color(false)] public float4 oceanDeepColor = new float4(0.12f, 0.30f, 0.55f, 1f);
        [DisplayName("Absorption (1/m)")]
        [Tooltip("Per-channel absorption coefficients a (1/m), red first. Default is the calibrated golden water (0.30/0.070/0.020, pure-water-like red absorption). Used by the legacy Beer-Lambert body and, when enabled, F5/F4 physical models (R_inf = 0.33*b_b/(a+b_b), beam c = a+b, K_d = a+b_b).")]
        public float3 oceanWaterAbsorption = new float3(0.30f, 0.070f, 0.020f);
        [DisplayName("Scattering (1/m)")]
        [Tooltip("Per-channel scattering coefficients b (1/m); extinction c = a + b, backscatter b_b = 0.5*b. Default 0.010/0.014/0.018 is clear open-ocean scattering (calibrated golden body). Used by the legacy Beer-Lambert body and, when enabled, F5/F4 physical models.")]
        public float3 oceanWaterScattering = new float3(0.010f, 0.014f, 0.018f);
        [EndFoldout]
        [DisplayName("Max Light Path (m)")]
        [Tooltip("Cap on the in-water ray path length in metres (legacy Beer-Lambert body, refracted/TIR/Snell paths and background transmittance; 200 m = golden default).")]
        [Range(1f, 400f)] public float oceanWaterMaxPathM = 200f;
        [Foldout("Crest Subsurface", false)]
        [DisplayName("Physical Crest SSS")]
        [Tooltip("Opt-in (default OFF): replace the legacy Jacobian teal tint with the physical F4/F4b real-chord crest transmission (backscatter + forward thin-slab + sky single scatter using Absorption/Scattering IOPs, no tint). Off = golden tint (default).")]
        public bool oceanSssPhysical = false;
        [DisplayName("Physical SSS Strength")]
        [Tooltip("Scale on the opt-in physical F4/F4b crest transmission (0..4; typical 1.0, 0 disables). Only used when Physical Crest SSS is on.")]
        [Range(0f, 4f)] public float oceanSssPhysicalStrength = 1.0f;
        [DisplayName("Subsurface Strength")]
        [Tooltip("Legacy golden Jacobian-pinch crest SSS strength (default 0.10 = the calibrated pre-F4 look; 0 disables). Active when Physical Crest SSS is off; old worlds saved with 0.10 render the golden tint.")]
        [Range(0f, 0.5f)] public float oceanSssStrength = 0.10f;
        [DisplayName("Subsurface Tint")]
        [Tooltip("Legacy golden Jacobian-pinch Crest SSS tint (active when Physical Crest SSS is off). Pre-F4 calibrated tint: 0.089/0.497/0.456.")]
        [Color(false)] public float4 oceanSssTint = new float4(0.08850684f, 0.497f, 0.45615074f, 1f);
        [DisplayName("Subsurface Base")]
        [Tooltip("Legacy golden non-directional Crest SSS base (active when Physical Crest SSS is off).")]
        [Range(0f, 4f)] public float oceanSssBase = 0f;
        [DisplayName("Backlight Strength")]
        [Tooltip("Legacy golden directional/backlit Crest SSS strength (active when Physical Crest SSS is off).")]
        [Range(0f, 10f)] public float oceanSssSun = 1.7f;
        [EndFoldout]
        [DisplayName("Backlight Falloff")]
        [Tooltip("Legacy golden Crest backlight falloff power (active when Physical Crest SSS is off).")]
        [Range(1f, 16f)] public float oceanSssSunFallOff = 5f;
        [HideInEditor] public int oceanOpticsVersion = 1;
        [Foldout("Reflection & Refraction", false)]
        [DisplayName("Sky Reflection")]
        [Tooltip("Enable Fresnel sky reflection. Off keeps the deep-water body and the sun highlight only.")]
        public bool oceanReflectionEnabled = true;
        [DisplayName("Sky Strength")]
        [Tooltip("Gain on the sampled sky reflection; 1 = physical energy (values below 1 are an artistic reduction).")]
        [Range(0f, 2f)] public float oceanReflectionGain = 1f;
        [DisplayName("Reflection Limit")]
        [Tooltip("Optional ceiling on the Schlick water Fresnel reflection (1 = exact Fresnel with no clamp; lower values are an artistic cap).")]
        [Range(0.1f, 1f)] public float oceanFresnelCap = 1f;
        [DisplayName("Reflection Roughness")]
        [Tooltip("Blur roughness of the sky reflection and SSR (0..1; 0 = crisp mirror, default 0.35).")]
        [Range(0f, 1f)] public float oceanReflectionRoughness = 0.35f;
        [DisplayName("SSR")]
        [Tooltip("Trace screen-space reflections of terrain and SDF objects from the pre-water depth/colour snapshot; the sky LUT remains the fallback when a ray misses.")]
        public bool oceanSsrEnabled = true;
        [DisplayName("SSR Strength")]
        [Tooltip("Strength of the screen-space reflection when a trace hits terrain/objects (0..1; 0 = sky LUT only).")]
        [Range(0f, 1f)] public float oceanSsrStrength = 1f;
        [DisplayName("SSR Distance (m)")]
        [Tooltip("Maximum screen-space reflection ray length in metres before falling back to the sky LUT.")]
        [Range(10f, 2000f)] public float oceanSsrMaxDistanceM = 1000f;
        [EndFoldout]
        [DisplayName("Refraction")]
        [Tooltip("Trace screen-space refraction of submerged geometry for above-water hits and the refracted above-water scene / cloud-inclusive sky through the underwater Snell window (TIR/Fresnel reflection SSR stays on the SSR switch); off = legacy deep body and same-pixel/clear-sky Snell fallback.")]
        public bool oceanRefractionEnabled = true;
        [Foldout("Sun & Shadows", false)]
        [DisplayName("Sun Highlight")]
        [Tooltip("Scale on the GGX sun highlight; 0 removes the sun glint.")]
        [Range(0f, 4f)] public float oceanSunHighlightStrength = 1f;
        [DisplayName("Sun Glitter")]
        [Tooltip("Enable Cox-Munk wind-slope sun glitter. On by default; off uses the distance-widened GGX highlight.")]
        public bool oceanSunGlitterEnabled = true;
        [DisplayName("Glitter Strength")]
        [Tooltip("Multiplier on wind-slope sun glitter when enabled; 1 = physical Cox-Munk BRDF, other values are an artistic gain.")]
        [Range(0f, 4f)] public float oceanSunGlitterStrength = 1f;
        [DisplayName("Glitter Max Brightness")]
        [Tooltip("Component-wise glitter clamp relative to sun color times sun intensity (default 46).")]
        [Range(1f, 256f)] public float oceanSunGlitterClamp = 46f;
        [DisplayName("GGX Wind Roughness")]
        [Tooltip("Wind roughness applied to the GGX alpha from the wind U10 slope variance; 0 = sharp GGX. Ignored when sun glitter is enabled.")]
        [Range(0f, 1f)] public float oceanWindRoughness = 0f;
        [DisplayName("Wave Shadows")]
        [Tooltip("F3 heightfield wave sun/sky shadows. Only active at very low grazing sun (full below ~7 deg, fading out by 15 deg); High uses 8 sun + 4x3 sky height taps. Off, or sun >= 15 deg: zero height sampling (cheapest).")]
        public bool oceanWaveShadowsEnabled = true;
        [EndFoldout]
        [DisplayName("Cloud Shadow")]
        [Tooltip("Cloud-shadow strength on the water (uses the existing cloud shadow map); 1 = use the cloud settings' shadow strength, 0 = off.")]
        [Range(0f, 1f)] public float oceanSpectrumCloudShadow = 1f;
        [Foldout("Shoreline", false)]
        [DisplayName("Coast Wave Curve")]
        [Tooltip("SDF coastline wave-height response: x = normalized distance from the nearest SDF surface (sea-level test, 0 at contact, 1 at Coast Reach), y = wave-height multiplier 0..1. The multiplier scales height, displacement, slopes, fold and foam for swell and wind sea; c2 ripples and c3-c5 micro detail retain more texture near shore. The default surf-zone S-curve runs from 0.18 at contact through 0.59 at half reach to 1 at reach; set the first key to 0 for a fully flat waterline. Empty or cleared = identity 1.0. While Coast Wave Strength is above 0 this replaces the legacy terrain-depth damping below.")]
        public Curve oceanCoastWaveCurve = OceanCurves.DefaultCoastWaveCurve();
        [DisplayName("Coast Wave Strength")]
        [Tooltip("Strength of the SDF coastline wave-height curve (0..1; default 1 = full curve). While above 0 the SDF curve replaces the legacy terrain-depth shoaling; set to 0 to restore Legacy Depth Damping. Needs SDF geometry in the scene.")]
        [Range(0f, 1f)] public float oceanCoastWaveStrength = 1f;
        [DisplayName("Coast Reach (m)")]
        [Tooltip("Distance in metres from the nearest SDF surface where the Coast Wave Curve reaches x = 1 (full wave height); default 12 m, tuned so a shallow test bay keeps wave texture and surface foam. SDF distance is tested at sea level over terrain, primitives and DSDF objects, so shallow seabed, islands, rocks and breakwaters all count as coast. Because it is a 3D SDF distance, a shallow shelf reads as coast before the visible waterline.")]
        [Range(1f, 500f)] public float oceanCoastWaveReachM = 12f;
        [DisplayName("Legacy Depth Damping")]
        [Tooltip("Legacy terrain-depth wave shoaling/damping strength (0..1); only active when Coast Wave Strength is 0. Kept for old saves and fallback comparison.")]
        [Range(0f, 1f)] public float oceanShallowWaveAttenuation = 1f;
        [DisplayName("Legacy Damping Depth (m)")]
        [Tooltip("Legacy maximum water depth for terrain-depth wave attenuation in metres; only used when Coast Wave Strength is 0. Waves are full strength beyond this depth.")]
        [Range(1f, 100f)] public float oceanShallowsMaxDepthM = 1f;
        [DisplayName("Shallow Tint")]
        [Tooltip("Strength of the shallow tint; 0 = no tint, while depth testing and the waterline stay on.")]
        [Range(0f, 1f)] public float oceanShallowTint = 1f;
        [DisplayName("Tint Depth (m)")]
        [Tooltip("1/e depth of the shallow tint in metres of vertical water column.")]
        [Range(0.1f, 50f)] public float oceanShallowDepthM = 4f;
        [DisplayName("Shallow Color")]
        [Tooltip("Linear shallow-water color (RGB; alpha ignored).")]
        [Color(false)] public float4 oceanShallowColor = new float4(0.055f, 0.220f, 0.200f, 1f);
        [EndFoldout]
        [DisplayName("Waterline Width (m)")]
        [Tooltip("Soft waterline width in metres of water column; 0 = hard waterline.")]
        [Range(0f, 5f)] public float oceanShoreFadeM = 1.2f;
        [Foldout("Wet Band", false)]
        [DisplayName("Enabled")]
        [Tooltip("Tint above-water shoreline geometry with a subtle wet film. Submerged geometry is never wetted.")]
        public bool oceanWetBandEnabled = true;
        [DisplayName("Strength")]
        [Tooltip("Overall wet-band weight 0..1 (default 0.70).")]
        [Range(0f, 1f)] public float oceanWetBandStrength = 0.70f;
        [DisplayName("Darkening")]
        [Tooltip("How much the wet film darkens the dry substrate at full wetness (0..1; default 0.22).")]
        [Range(0f, 1f)] public float oceanWetBandDarkening = 0.22f;
        [DisplayName("Reflection")]
        [Tooltip("Sky-reflection gain on the wet film (0..1; default 0.35). This scales physical Fresnel; 0 = darkening only.")]
        [Range(0f, 1f)] public float oceanWetBandReflection = 0.35f;
        [EndFoldout]
        [DisplayName("Band Width")]
        [Tooltip("Scale on the swash-band reach above the local waterline (0.25..2; default 0.75).")]
        [Range(0.25f, 2f)] public float oceanWetBandWidth = 0.75f;
        [Foldout("Foam", false)]
        [DisplayName("Foam Strength")]
        [Tooltip("Master foam strength; 0 skips the foam path. Default 1 (TestWater9; sparse caps through the coverage target and curve). Set 0 for foam-free open-sea water.")]
        [Range(0f, 1f)] public float oceanFoam = 1f;
        [DisplayName("Foam Coverage")]
        [Tooltip("Foam coverage target 0..1: 0 = no foam, 1 = every local and big crest is eligible (patterned lace with holes; troughs stay water), lower values select only the strongest crests; -1 = Auto from sea state (resolved U10 incl. gust).")]
        [Range(-1f, 1f)] public float oceanFoamCoverage = -1f;
        [DisplayName("Coverage Curve")]
        [Tooltip("Coverage remap curve: x = raw coverage target 0..1, y = remapped coverage 0..1. Default is the TestWater9 curve (0.1375 -> 0.593, 0.584 -> 0.814, 0.75 -> ~0.888) so sparse caps and dense crest foam arrive earlier; empty/cleared = identity y = x.")]
        public Curve oceanFoamCoverageCurve = OceanCurves.TestWater9CoverageCurve();
        [DisplayName("Threshold")]
        [Tooltip("Optional threshold on the combined breaking source (c0/c1 fold, crest x steepness, c2 micro-froth) before coverage; 0 = off.")]
        [Range(0f, 1f)] public float oceanFoamThreshold = 0f;
        [DisplayName("Threshold Softness")]
        [Tooltip("Softness of the optional foam threshold; only used when the threshold is above 0.")]
        [Range(0.01f, 1f)] public float oceanFoamSoftness = 0.18f;
        [DisplayName("Crest Start Height")]
        [Tooltip("Crest height where the crest x steepness breaking source starts, in crest-reference units (default .50).")]
        [Range(0f, 2f)] public float oceanFoamCrestStart = 0.50f;
        [DisplayName("Crest Span")]
        [Tooltip("Crest height span for the crest x steepness breaking source (default .45).")]
        [Range(0.05f, 3f)] public float oceanFoamCrestSpan = 0.45f;
        [DisplayName("Crest Slope Start")]
        [Tooltip("Shaded normal-slope magnitude where the slope breaking source starts (default .35).")]
        [Range(0f, 2f)] public float oceanFoamSlopeStart = 0.35f;
        [DisplayName("Crest Slope Full")]
        [Tooltip("Shaded normal-slope magnitude where the slope breaking source saturates (default .90).")]
        [Range(0.05f, 3f)] public float oceanFoamSlopeFull = 0.90f;
        [DisplayName("Patch Size (m)")]
        [Tooltip("World-anchored patch/group noise scale in metres; larger = larger foam patches.")]
        [Range(5f, 200f)] public float oceanFoamPatchScaleM = 16f;
        [DisplayName("Detail Size (m)")]
        [Tooltip("Base lace Worley cell size in metres; larger = broader lace (octaves scale from this).")]
        [Range(0.5f, 30f)] public float oceanFoamDetailScaleM = 1.4f;
        [DisplayName("Detail Strength")]
        [Tooltip("Lace and erosion strength; 0 = smooth crest lobes, .9 = full lacy breakup across every pattern scale.")]
        [Range(0f, 1f)] public float oceanFoamDetailStrength = 0.9f;
        [DisplayName("Wind Stretch")]
        [Tooltip("Wind-aligned stretch of the lace pattern: 1 = round, 3 = 3x longer along the wind.")]
        [Range(1f, 8f)] public float oceanFoamWindStretch = 3f;
        [DisplayName("Bubbles")]
        [Tooltip("Near-field surface bubble and air-pocket layer strength; 0 = off. Visual only.")]
        [Range(0f, 1f)] public float oceanFoamBubbles = 0.45f;
        [DisplayName("Cap Size (m)")]
        [Tooltip("Local cap-breakup cell size in metres at low/mid coverage; caps stay within roughly this scale so sparse foam does not merge into broad sheets. High coverage fades this cap mask out toward a near-total patterned field.")]
        [Range(1f, 20f)] public float oceanFoamCapScaleM = 2.2f;
        [DisplayName("Contact Foam")]
        [Tooltip("Foam strength where the water surface is close to any SDF surface (terrain, primitives and DSDF objects), driven by the 3D SDF distance at each water hit; 0 = off.")]
        [Range(0f, 1f)] public float oceanShoreFoam = 0.5f;
        [DisplayName("Contact Reach (m)")]
        [Tooltip("Distance in metres from a water hit to the nearest SDF surface where contact foam fades to zero; larger = wider foam collar around shores and objects (default 2).")]
        [Range(0.2f, 10f)] public float oceanFoamShoreDepthM = 2f;
        [DisplayName("Fade Rate (/s)")]
        [Tooltip("Foam history fade rate in 1/s: after breaking, foam lingers and falls around wave backs for roughly 1/rate seconds. Crest reference ~0.8; lower keeps longer trails.")]
        [Range(0.05f, 4f)] public float oceanFoamFadePerS = 0.8f;
        [EndFoldout]
        [DisplayName("Drift")]
        [Tooltip("Wind-drift advection gain for persistent foam (0 = stationary foam, 1 = default).")]
        [Range(0f, 4f)] public float oceanFoamDrift = 1f;
        [HideInEditor]
        [DisplayName("Residual Foam")]
        [Tooltip("Legacy stateless residual source (older handoff-09 veil). Default 0 = off; the small-caps model no longer renders the broad translucent veil from this term.")]
        [Range(0f, 1f)] public float oceanFoamResidual = 0f;
        [Foldout("Ocean Fluid", false)]
        [DisplayName("Enabled")]
        [Tooltip("Enable real FLIP/APIC 3D water in a bounded moving cage coupled to the ocean. Off by default; requires the ocean pass. Off allocates and dispatches nothing.")]
        public bool oceanFluidEnabled = false;
        [DisplayName("Quality")]
        [Tooltip("Ocean Fluid quality tier: Low = 40^3 / 80k particles, Medium = 48^3 / 140k particles, High = 64^3 / 300k particles.")]
        public OceanFluidQuality oceanFluidQuality = OceanFluidQuality.Medium;
        [DisplayName("Couple to Ocean")]
        [Tooltip("FLIP -> ocean local height/foam feedback. Off still simulates and renders the local liquid but does not perturb the ocean surface.")]
        public bool oceanFluidCoupling = true;
        [DisplayName("Foam & Splash")]
        [Tooltip("Add FLIP-driven foam and splash whitewater to the local ocean and liquid surface.")]
        public bool oceanFluidFoam = true;
        [DisplayName("Fallback Anchor (m)")]
        [Tooltip("Follow target: add an OceanFluidTarget component to the hero object. This anchor is the fallback cage position in world metres when no enabled OceanFluidTarget exists.")]
        public float3 oceanFluidAnchor = new float3(0f, 0f, 0f);
        [DisplayName("Debug View")]
        [Tooltip("Ocean Fluid diagnostic view; None renders the normal frame. OceanOnly/FlipOnly/Mask/Feedback/Pressure/Particles are debug views.")]
        public OceanFluidDebugView oceanFluidDebug = OceanFluidDebugView.None;
        [DisplayName("Paused")]
        [Tooltip("Pause the Ocean Fluid simulation while keeping the current particles/targets rendered.")]
        public bool oceanFluidPaused = false;
        [DisplayName("Seed")]
        [Tooltip("Deterministic particle initialization seed.")]
        [Range(0, 1000000)] public int oceanFluidSeed = 1;
        [EndFoldout]
        [DisplayName("Restart Counter")]
        [Tooltip("Increment to clear particles and restart the Ocean Fluid cage deterministically.")]
        [Range(0, 1000000)] public int oceanFluidResetToken = 0;
        [HideInEditor] public int oceanFluidStateVersion = 0;
        public IComponent Clone() => new OceanSettings
        {
            oceanEnabled = oceanEnabled,
            oceanQuality = oceanQuality,
            oceanLevel = oceanLevel,
            oceanTimeScale = oceanTimeScale,
            oceanSeed = oceanSeed,
            oceanWaveHeight = oceanWaveHeight,
            oceanWaveScale = oceanWaveScale,
            oceanSpectrumModel = oceanSpectrumModel,
            oceanWindSpeed = oceanWindSpeed,
            oceanWindDirectionDeg = oceanWindDirectionDeg,
            oceanFetchM = oceanFetchM,
            oceanSwellHeightM = oceanSwellHeightM,
            oceanSwellPeriodS = oceanSwellPeriodS,
            oceanSwellDirectionDeg = oceanSwellDirectionDeg,
            oceanSwellSpreadDeg = oceanSwellSpreadDeg,
            oceanSpectrumAlignment = oceanSpectrumAlignment,
            oceanSpectrumTurbulence = oceanSpectrumTurbulence,
            oceanSpectrumChop = oceanSpectrumChop,
            oceanSpectrumGainSwell = oceanSpectrumGainSwell,
            oceanSpectrumGainWind = oceanSpectrumGainWind,
            oceanSpectrumGainRipple = oceanSpectrumGainRipple,
            oceanSpectrumGainDetail = oceanSpectrumGainDetail,
            oceanSpectrumHorizontalScale = oceanSpectrumHorizontalScale,
            oceanSpectrumWavelengthScale0 = oceanSpectrumWavelengthScale0,
            oceanSpectrumWidthScale0 = oceanSpectrumWidthScale0,
            oceanSpectrumWavelengthScale1 = oceanSpectrumWavelengthScale1,
            oceanSpectrumWidthScale1 = oceanSpectrumWidthScale1,
            oceanSpectrumWavelengthScale2 = oceanSpectrumWavelengthScale2,
            oceanSpectrumWidthScale2 = oceanSpectrumWidthScale2,
            oceanSpectrumWavelengthScale3 = oceanSpectrumWavelengthScale3,
            oceanSpectrumWidthScale3 = oceanSpectrumWidthScale3,
            oceanSpectrumWavelengthScale4 = oceanSpectrumWavelengthScale4,
            oceanSpectrumWidthScale4 = oceanSpectrumWidthScale4,
            oceanSpectrumWavelengthScale5 = oceanSpectrumWavelengthScale5,
            oceanSpectrumWidthScale5 = oceanSpectrumWidthScale5,
            oceanSpectrumAmplitudeCurve = new Curve(oceanSpectrumAmplitudeCurve),
            oceanSpectrumWavelengthCurve = new Curve(oceanSpectrumWavelengthCurve),
            oceanSpectrumFoldStart = oceanSpectrumFoldStart,
            oceanSpectrumFoldSoftness = oceanSpectrumFoldSoftness,
            oceanSpectrumFoldFoam = oceanSpectrumFoldFoam,
            oceanSpectrumLodBias = oceanSpectrumLodBias,
            oceanSpectrumNormalGain = oceanSpectrumNormalGain,
            oceanSeaState = oceanSeaState,
            oceanGustStrength = oceanGustStrength,
            oceanGustRate = oceanGustRate,
            oceanDeepColorFromIops = oceanDeepColorFromIops,
            oceanDeepColor = oceanDeepColor,
            oceanWaterAbsorption = oceanWaterAbsorption,
            oceanWaterScattering = oceanWaterScattering,
            oceanWaterMaxPathM = oceanWaterMaxPathM,
            oceanSssPhysical = oceanSssPhysical,
            oceanSssPhysicalStrength = oceanSssPhysicalStrength,
            oceanSssStrength = oceanSssStrength,
            oceanSssTint = oceanSssTint,
            oceanSssBase = oceanSssBase,
            oceanSssSun = oceanSssSun,
            oceanSssSunFallOff = oceanSssSunFallOff,
            oceanOpticsVersion = oceanOpticsVersion,
            oceanReflectionEnabled = oceanReflectionEnabled,
            oceanReflectionGain = oceanReflectionGain,
            oceanFresnelCap = oceanFresnelCap,
            oceanReflectionRoughness = oceanReflectionRoughness,
            oceanSsrEnabled = oceanSsrEnabled,
            oceanSsrStrength = oceanSsrStrength,
            oceanSsrMaxDistanceM = oceanSsrMaxDistanceM,
            oceanRefractionEnabled = oceanRefractionEnabled,
            oceanSunHighlightStrength = oceanSunHighlightStrength,
            oceanSunGlitterEnabled = oceanSunGlitterEnabled,
            oceanSunGlitterStrength = oceanSunGlitterStrength,
            oceanSunGlitterClamp = oceanSunGlitterClamp,
            oceanWindRoughness = oceanWindRoughness,
            oceanWaveShadowsEnabled = oceanWaveShadowsEnabled,
            oceanSpectrumCloudShadow = oceanSpectrumCloudShadow,
            oceanCoastWaveCurve = new Curve(oceanCoastWaveCurve),
            oceanCoastWaveStrength = oceanCoastWaveStrength,
            oceanCoastWaveReachM = oceanCoastWaveReachM,
            oceanShallowWaveAttenuation = oceanShallowWaveAttenuation,
            oceanShallowsMaxDepthM = oceanShallowsMaxDepthM,
            oceanShallowTint = oceanShallowTint,
            oceanShallowDepthM = oceanShallowDepthM,
            oceanShallowColor = oceanShallowColor,
            oceanShoreFadeM = oceanShoreFadeM,
            oceanWetBandEnabled = oceanWetBandEnabled,
            oceanWetBandStrength = oceanWetBandStrength,
            oceanWetBandDarkening = oceanWetBandDarkening,
            oceanWetBandReflection = oceanWetBandReflection,
            oceanWetBandWidth = oceanWetBandWidth,
            oceanFoam = oceanFoam,
            oceanFoamCoverage = oceanFoamCoverage,
            oceanFoamCoverageCurve = new Curve(oceanFoamCoverageCurve),
            oceanFoamThreshold = oceanFoamThreshold,
            oceanFoamSoftness = oceanFoamSoftness,
            oceanFoamCrestStart = oceanFoamCrestStart,
            oceanFoamCrestSpan = oceanFoamCrestSpan,
            oceanFoamSlopeStart = oceanFoamSlopeStart,
            oceanFoamSlopeFull = oceanFoamSlopeFull,
            oceanFoamPatchScaleM = oceanFoamPatchScaleM,
            oceanFoamDetailScaleM = oceanFoamDetailScaleM,
            oceanFoamDetailStrength = oceanFoamDetailStrength,
            oceanFoamWindStretch = oceanFoamWindStretch,
            oceanFoamBubbles = oceanFoamBubbles,
            oceanFoamCapScaleM = oceanFoamCapScaleM,
            oceanShoreFoam = oceanShoreFoam,
            oceanFoamShoreDepthM = oceanFoamShoreDepthM,
            oceanFoamFadePerS = oceanFoamFadePerS,
            oceanFoamDrift = oceanFoamDrift,
            oceanFoamResidual = oceanFoamResidual,
            oceanFluidEnabled = oceanFluidEnabled,
            oceanFluidQuality = oceanFluidQuality,
            oceanFluidCoupling = oceanFluidCoupling,
            oceanFluidFoam = oceanFluidFoam,
            oceanFluidAnchor = oceanFluidAnchor,
            oceanFluidDebug = oceanFluidDebug,
            oceanFluidPaused = oceanFluidPaused,
            oceanFluidSeed = oceanFluidSeed,
            oceanFluidResetToken = oceanFluidResetToken,
            oceanFluidStateVersion = oceanFluidStateVersion
        };
    }
}
