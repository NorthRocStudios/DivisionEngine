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
    /// Ocean surface settings, kept separate from <see cref="Environment"/> so water is a
    /// feature worlds opt into. A world with no <see cref="OceanSettings"/> component has
    /// no ocean; WorldTemplates attaches one to the Environment entity. The field defaults
    /// mirror the WaterTest3 project saved 2026-12-29 06:12 ET (ocean enabled, High,
    /// Auto, JONSWAP, sun glitter on, etc.); the ocean pass reads these fields each frame.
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
        [Tooltip("Master switch for the ocean surface pass. On by default (WaterTest3 defaults); the clear sky and terrain remain unchanged when off.")]
        public bool oceanEnabled = true;
        [DisplayName("Quality")]
        [Tooltip("Quality tier for the ocean surface pass: Low, Medium, or High (default High).")]
        public OceanQuality oceanQuality = OceanQuality.High;
        [DisplayName("Sea Level (m)")]
        [Tooltip("World Y sea level in metres.")]
        [Range(-1000f, 1000f)] public float oceanLevel = 0f;
        [DisplayName("Seed")]
        [Tooltip("Wave field seed; independent of MathUtilities.Random and --seed.")]
        [Range(0, 1000000)] public int oceanSeed = 1;
        [DisplayName("Time Scale")]
        [Tooltip("Multiplier on world time in seconds.")]
        [Range(0f, 4f)] public float oceanTimeScale = 1f;
        [DisplayName("Wave Amplitude")]
        [Tooltip("Amplitude (height) multiplier on the spectral wave field; 0 = flat geometry (micro-detail normals remain unless Detail Gain is also 0). Horizontal wavelength and width are controlled per wave band under Wave Bands.")]
        [Range(0f, 4f)] [EndFoldout] public float oceanWaveScale = 1f;

        // Defaults synced from the WaterTest3 project (saved 2026-12-29 06:12 ET, user
        // request): all OceanSettings values in that world are the engine defaults. Waves:
        // 1.1739 m Hs, 100 km fetch, 1.5 m / 7.2 s swell at 139.09 deg / 58.33 deg spread,
        // .0625 alignment, .12 turbulence, 1.55 chop, gains .9/1.25/.5944/1.25, horizontal
        // .7698, c0 width .75, JONSWAP; fold .6327/.2575; foam master 1. Also enabled=true,
        // High, Auto sea state, deep colour (0.02745,0.09020,0.12157), water deep colour
        // (0.02745,0.07059,0.09412), sun glitter on (.5714, clamp 46). Presets keep their own
        // calm/breeze/swell/storm weather progression; large anisotropic scales stay a known
        // risk on steep waves (see artifacts/ocean-foam-redesign/wave-scale-report.md).
        [Foldout("Wind & Waves")]
        [DisplayName("Wave Height (m)")]
        [Tooltip("Target total significant wave height in metres (4 sigma) for the combined wind-sea + swell field; 0 = flat geometry.")]
        [Range(0f, 6f)] public float oceanWaveHeight = 1.173913f;
        [DisplayName("Wind Speed (m/s)")]
        [Tooltip("Wind speed in m/s (0..40) driving the wind-sea shape and roughness; -1 = Environment wind strength in Auto (4 + 20*windStrength), or 10 m/s fallback in Off.")]
        [Range(-1f, 40f)] public float oceanWindSpeed = -1f;
        [DisplayName("Wind Direction (°)")]
        [Tooltip("Manual wind heading in degrees in XZ: 0 = +X, 90 = +Z. Off uses this heading; Auto follows Environment.windDirection.")]
        [Range(0f, 360f)] [EndFoldout] public float oceanWindDirectionDeg = 45f;

        [Foldout("Wave Spectrum")]
        [DisplayName("Spectrum Model")]
        [Tooltip("Wind-sea spectrum shape: JONSWAP (fetch-limited), Pierson-Moskowitz (fully developed), or Phillips.")]
        public OceanSpectrumModel oceanSpectrumModel = OceanSpectrumModel.Jonswap;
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
        [DisplayName("Choppiness")]
        [Tooltip("Spectral choppiness master 0..2; scales the per-band displacement chop (0 = no horizontal displacement).")]
        [Range(0f, 2f)] [EndFoldout] public float oceanSpectrumChop = 1.55f;

        [Foldout("Wave Bands")]
        [DisplayName("Swell Gain")]
        [Tooltip("Long-swell band gain (0 disables the band).")]
        [Range(0f, 4f)] public float oceanSpectrumGainSwell = 0.9f;
        [DisplayName("Wind Sea Gain")]
        [Tooltip("Wind-sea band gain (0 disables the band).")]
        [Range(0f, 4f)] public float oceanSpectrumGainWind = 1.25f;
        [DisplayName("Ripple Gain")]
        [Tooltip("Ripple band gain (0 disables the band).")]
        [Range(0f, 4f)] public float oceanSpectrumGainRipple = 0.594382f;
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
        [DisplayName("Wavelength Curve")]
        [Tooltip("Band wavelength envelope: x = normalized band index (0 = c0 long swell ... 1 = c5 detail), y = along-travel wavelength multiplier. Multiplies each band's wavelength scale after oceanSpectrumHorizontalScale; effective along scale is clamped to 0.25..4. Empty/cleared = identity 1.0.")]
        public Curve oceanSpectrumWavelengthCurve = Curve.Constant(0f, 1f, 1f);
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
        [DisplayName("Slope Strength")]
        [Tooltip("Gain on FFT band normal slopes only (height, displacement and fold are unchanged); lifts mid-distance faceting without raising wave height.")]
        [Range(0f, 3f)] public float oceanSpectrumNormalGain = 1.35f;
        [DisplayName("Shallow Wave Damping")]
        [Tooltip("Shallow-water attenuation strength for spectral waves; 0 = off.")]
        [Range(0f, 1f)] public float oceanShallowWaveAttenuation = 1f;
        [DisplayName("Damping Depth (m)")]
        [Tooltip("Maximum water depth for shallow wave attenuation in metres; waves are full strength beyond this depth.")]
        [Range(1f, 100f)] public float oceanShallowsMaxDepthM = 20f;
        [DisplayName("Trough Shading")]
        [Tooltip("Normal-based trough/lee ambient-occlusion strength; 0 = none. This is the only wave self-shading (2D wave shadows were removed 2026-12-29; darkens troughs and lee faces).")]
        [Range(0f, 1f)] public float oceanSpectrumWaveAo = 0.6f;
        [DisplayName("Cloud Shadow")]
        [Tooltip("Cloud-shadow strength on the water (uses the existing cloud shadow map); 1 = use the cloud settings' shadow strength, 0 = off.")]
        [Range(0f, 1f)] [EndFoldout] public float oceanSpectrumCloudShadow = 1f;

        [Foldout("Sea State")]
        [DisplayName("Mode")]
        [Tooltip("Sea-state coupling: Off uses the manual wind speed and heading; Auto derives the wind base from oceanWindSpeed (or Environment wind strength when -1), adds a deterministic gust from oceanSeed, and drives spectral Hs, heading and roughness.")]
        public OceanSeaStateMode oceanSeaState = OceanSeaStateMode.Auto;
        [DisplayName("Gust Strength")]
        [Tooltip("Deterministic gust strength 0..1; Auto only. Default .25 gives .75..1.25 on wind speed.")]
        [Range(0f, 1f)] public float oceanGustStrength = 0.25f;
        [DisplayName("Gust Rate (Hz)")]
        [Tooltip("Gust rate in Hz; Auto only. Default .07 Hz (about 14.3 s period).")]
        [Range(0.01f, 0.5f)] public float oceanGustRate = 0.07f;
        [DisplayName("Foam Coverage")]
        [Tooltip("Foam coverage target 0..1: 0 = no foam, 1 = every local and big crest is eligible (patterned lace with holes; troughs stay water), lower values select only the strongest crests; -1 = Auto from sea state (resolved U10 incl. gust).")]
        [Range(-1f, 1f)] public float oceanFoamCoverage = -1f;
        [DisplayName("Coverage Curve")]
        [Tooltip("Coverage remap curve: x = raw coverage target 0..1, y = remapped coverage 0..1. Default keeps low targets nearly direct (0.12 -> 0.12) and lifts the upper range (0.5 -> 0.53, 0.75 -> 0.84) so dense crest foam arrives before the slider top; empty/cleared = identity y = x.")]
        [EndFoldout] public Curve oceanFoamCoverageCurve = OceanCurves.DefaultCoverageCurve();

        [Foldout("Reflection")]
        [DisplayName("Sky Reflection")]
        [Tooltip("Enable Fresnel sky reflection. Off keeps the deep-water body and the sun highlight only.")]
        public bool oceanReflectionEnabled = true;
        [DisplayName("Sky Strength")]
        [Tooltip("Gain on the sampled sky reflection.")]
        [Range(0f, 2f)] public float oceanReflectionGain = 0.7f;
        [DisplayName("Reflection Limit")]
        [Tooltip("Grazing Fresnel cap (Schlick reflection ceiling). 0.55 = old look; 0.70 = more realistic horizon reflection.")]
        [Range(0.1f, 1f)] public float oceanFresnelCap = 0.70f;
        [DisplayName("Reflection Blur")]
        [Tooltip("Distance/wind sky-reflection roughness 0..1: blurs the sky reflection with distance (0 = crisp mirror LUT).")]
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
        [DisplayName("Deep Color")]
        [Tooltip("Deep-water scatter color used by the Beer-Lambert body (linear RGB, multiplied by the light term; values above 1 are valid for bright/midday looks; alpha ignored).")]
        [Color(false)] public float4 oceanDeepColor = new float4(0.12f, 0.30f, 0.55f, 1f);
        [DisplayName("Sun Highlight")]
        [Tooltip("Scale on the GGX sun highlight; 0 removes the sun glint.")]
        [Range(0f, 4f)] [EndFoldout] public float oceanSunHighlightStrength = 1f;

        [Foldout("Shoreline")]
        [DisplayName("Shallow Tint")]
        [Tooltip("Strength of the shallow tint; 0 = no tint, while depth testing and the waterline stay on.")]
        [Range(0f, 1f)] public float oceanShallowTint = 1f;
        [DisplayName("Tint Depth (m)")]
        [Tooltip("1/e depth of the shallow tint in metres of vertical water column.")]
        [Range(0.1f, 50f)] public float oceanShallowDepthM = 4f;
        [DisplayName("Shallow Color")]
        [Tooltip("Linear shallow-water color (RGB; alpha ignored).")]
        [Color(false)] public float4 oceanShallowColor = new float4(0.055f, 0.220f, 0.200f, 1f);
        [DisplayName("Waterline Width (m)")]
        [Tooltip("Soft waterline width in metres of water column; 0 = hard waterline.")]
        [Range(0f, 5f)] [EndFoldout] public float oceanShoreFadeM = 1.2f;

        [Foldout("Water Color")]
        [DisplayName("Absorption (1/m)")]
        [Tooltip("Per-channel absorption coefficients (1/m), red first.")]
        public float3 oceanWaterAbsorption = new float3(0.30f, 0.070f, 0.020f);
        [DisplayName("Scattering (1/m)")]
        [Tooltip("Per-channel scattering coefficients (1/m); extinction c = a + b.")]
        public float3 oceanWaterScattering = new float3(0.010f, 0.014f, 0.018f);
        [DisplayName("Max Light Path (m)")]
        [Tooltip("Cap on the in-water ray path length in metres.")]
        [Range(1f, 400f)] public float oceanWaterMaxPathM = 200f;
        [DisplayName("Subsurface Strength")]
        [Tooltip("Global art scale on the Crest subsurface-scattering term (0 disables SSS; 0.10 = calibrated default, 1.0 = raw Crest material scale).")]
        [Range(0f, 0.5f)] public float oceanSssStrength = 0.10f;
        [DisplayName("Subsurface Tint")]
        [Tooltip("Crest SSS tint (Crest _SubSurfaceColour; linear RGB).")]
        [Color(false)] public float4 oceanSssTint = new float4(0.08850684f, 0.497f, 0.45615074f, 1f);
        [DisplayName("Subsurface Base")]
        [Tooltip("Non-directional SSS base (Crest _SubSurfaceBase; 0 = off by default).")]
        [Range(0f, 4f)] public float oceanSssBase = 0f;
        [DisplayName("Backlight Strength")]
        [Tooltip("Directional/backlit SSS strength (Crest _SubSurfaceSun; default 1.7).")]
        [Range(0f, 10f)] public float oceanSssSun = 1.7f;
        [DisplayName("Backlight Falloff")]
        [Tooltip("Backlight falloff power (Crest _SubSurfaceSunFallOff; default 5).")]
        [Range(1f, 16f)] public float oceanSssSunFallOff = 5f;
        // Internal save-migration marker: 0 (or missing) = a pre-optics-unification world
        // whose oceanDeepColor/oceanWaterDeepColor were authored for the old body blend.
        // Set to 1 on save; Deserialize migrates old values to the single bright scatter
        // colour once and then leaves them alone. Hidden from the inspector.
        [HideInEditor] [EndFoldout] public int oceanOpticsVersion = 1;

        [Foldout("Foam")]
        [DisplayName("Foam Strength")]
        [Tooltip("Master foam strength; 0 skips the foam path. Default 0 = clean open-sea water for new/default worlds; enable explicitly for whitecaps.")]
        [Range(0f, 1f)] public float oceanFoam = 0f;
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
        [DisplayName("Residual Foam")]
        [Tooltip("Legacy stateless residual source (older handoff-09 veil). Default 0 = off; the small-caps model no longer renders the broad translucent veil from this term.")]
        [Range(0f, 1f)] public float oceanFoamResidual = 0f;
        [DisplayName("Contact Foam")]
        [Tooltip("Foam strength where the water surface is close to any SDF surface (terrain, primitives and DSDF objects), driven by the 3D SDF distance at each water hit; 0 = off.")]
        [Range(0f, 1f)] public float oceanShoreFoam = 0.5f;
        [DisplayName("Contact Reach (m)")]
        [Tooltip("Distance in metres from a water hit to the nearest SDF surface where contact foam fades to zero; larger = wider foam collar around shores and objects (default 2).")]
        [Range(0.2f, 10f)] public float oceanFoamShoreDepthM = 2f;
        [DisplayName("Fade Rate (/s)")]
        [Tooltip("Foam history fade rate in 1/s: after breaking, foam lingers and falls around wave backs for roughly 1/rate seconds. Crest reference ~0.8; lower keeps longer trails.")]
        [Range(0.05f, 4f)] public float oceanFoamFadePerS = 0.8f;
        [DisplayName("Drift")]
        [Tooltip("Wind-drift advection gain for persistent foam (0 = stationary foam, 1 = default).")]
        [Range(0f, 4f)] [EndFoldout] public float oceanFoamDrift = 1f;

        [Foldout("Sun Glitter")]
        [DisplayName("Enabled")]
        [Tooltip("Enable Cox-Munk wind-slope sun glitter. On by default (WaterTest3); off uses the distance-widened GGX highlight.")]
        public bool oceanSunGlitterEnabled = true;
        [DisplayName("Strength")]
        [Tooltip("Multiplier on wind-slope sun glitter when enabled (default 0.5714).")]
        [Range(0f, 4f)] public float oceanSunGlitterStrength = 0.5714286f;
        [DisplayName("Max Brightness")]
        [Tooltip("Component-wise glitter clamp relative to sun color times sun intensity (default 46).")]
        [Range(1f, 256f)] public float oceanSunGlitterClamp = 46f;
        [DisplayName("Wind Roughness")]
        [Tooltip("Wind roughness applied to the GGX alpha from the wind U10 slope variance; 0 = sharp GGX. Ignored when sun glitter is enabled.")]
        [Range(0f, 1f)] [EndFoldout] public float oceanWindRoughness = 0f;

        // Ocean Fluid: a bounded FLIP/APIC cage that follows an OceanFluidTarget entity
        // (or falls back to oceanFluidAnchor). Off by default; the ocean surface pass and
        // fire/smoke are untouched while off. The Cage is 12 m cube, 5 m of water below
        // the sea datum and 7 m of air above it; see OceanFluidConstants.
        [Foldout("Ocean Fluid")]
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
        [DisplayName("Restart Counter")]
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
            oceanWindSpeed = oceanWindSpeed,
            oceanWindDirectionDeg = oceanWindDirectionDeg,
            oceanSpectrumModel = oceanSpectrumModel,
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
            oceanShallowWaveAttenuation = oceanShallowWaveAttenuation,
            oceanShallowsMaxDepthM = oceanShallowsMaxDepthM,
            oceanSpectrumWaveAo = oceanSpectrumWaveAo,
            oceanSpectrumCloudShadow = oceanSpectrumCloudShadow,
            oceanSeaState = oceanSeaState,
            oceanGustStrength = oceanGustStrength,
            oceanGustRate = oceanGustRate,
            oceanFoamCoverage = oceanFoamCoverage,
            oceanFoamCoverageCurve = new Curve(oceanFoamCoverageCurve),
            oceanReflectionEnabled = oceanReflectionEnabled,
            oceanReflectionGain = oceanReflectionGain,
            oceanFresnelCap = oceanFresnelCap,
            oceanReflectionRoughness = oceanReflectionRoughness,
            oceanSsrEnabled = oceanSsrEnabled,
            oceanSsrStrength = oceanSsrStrength,
            oceanSsrMaxDistanceM = oceanSsrMaxDistanceM,
            oceanDeepColor = oceanDeepColor,
            oceanSunHighlightStrength = oceanSunHighlightStrength,
            oceanShallowTint = oceanShallowTint,
            oceanShallowDepthM = oceanShallowDepthM,
            oceanShallowColor = oceanShallowColor,
            oceanShoreFadeM = oceanShoreFadeM,
            oceanWaterAbsorption = oceanWaterAbsorption,
            oceanWaterScattering = oceanWaterScattering,
            oceanWaterMaxPathM = oceanWaterMaxPathM,
            oceanSssStrength = oceanSssStrength,
            oceanSssTint = oceanSssTint,
            oceanSssBase = oceanSssBase,
            oceanSssSun = oceanSssSun,
            oceanSssSunFallOff = oceanSssSunFallOff,
            oceanOpticsVersion = oceanOpticsVersion,
            oceanFoam = oceanFoam,
            oceanFoamThreshold = oceanFoamThreshold,
            oceanFoamSoftness = oceanFoamSoftness,
            oceanFoamCrestStart = oceanFoamCrestStart,
            oceanFoamCrestSpan = oceanFoamCrestSpan,
            oceanFoamSlopeStart = oceanFoamSlopeStart,
            oceanFoamSlopeFull = oceanFoamSlopeFull,
            oceanFoamPatchScaleM = oceanFoamPatchScaleM,
            oceanFoamDetailScaleM = oceanFoamDetailScaleM,
            oceanFoamCapScaleM = oceanFoamCapScaleM,
            oceanFoamDetailStrength = oceanFoamDetailStrength,
            oceanFoamWindStretch = oceanFoamWindStretch,
            oceanFoamBubbles = oceanFoamBubbles,
            oceanFoamResidual = oceanFoamResidual,
            oceanShoreFoam = oceanShoreFoam,
            oceanFoamShoreDepthM = oceanFoamShoreDepthM,
            oceanFoamFadePerS = oceanFoamFadePerS,
            oceanFoamDrift = oceanFoamDrift,
            oceanSunGlitterEnabled = oceanSunGlitterEnabled,
            oceanSunGlitterStrength = oceanSunGlitterStrength,
            oceanSunGlitterClamp = oceanSunGlitterClamp,
            oceanWindRoughness = oceanWindRoughness,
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
