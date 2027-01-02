//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.MathUtilities;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// Calm / breeze / swell / storm / windsea spectral wave authoring presets. The values are
    /// calibrated for the empirical JONSWAP/PM wind-sea + swell cascade model and the
    /// Jacobian fold thresholds (sigmas, Hs, chop and raw fold area); they set wave-authoring
    /// fields plus the preset's water/look calibration and never enable/disable the ocean,
    /// quality, level or camera.
    /// <see cref="Apply"/> leaves the wind heading untouched and derives the swell
    /// headings from it by the per-preset offsets.
    /// 2026-12-29 (handoff 06 follow-up): swell/storm carry the tuned spectrum shape (low PM
    /// wind sea + moderate swell, broad alignment, higher chop, 0.75-0.80x horizontal/c0
    /// width); calm/breeze rows are unchanged. OceanSettings defaults were later synced from
    /// WaterTest3 (JONSWAP, Hs 1.1739, swell 139.09 deg / 58.33 deg spread, etc.).
    /// 2026-12-30: look defaults are physical (normal gain 1, reflection gain 1, Fresnel cap 1,
    /// reflection-lobe art gain 0 for calm/breeze/swell/storm; Cox-Munk strength 1).
    /// 2026-12-31 (keep/remove review): defaults returned to the golden pre-F1 look — legacy
    /// Jacobian SSS tint 0.10 (calm/breeze/swell/storm), legacy calibrated deepColor body,
    /// reflection roughness 0.35. F4/F4b physical SSS and F5 transport are opt-in only and are
    /// not enabled by presets. Windsea keeps its explicit screenshot-led art look (DeepColor
    /// override, SSS off, reflection roughness 0.5).
    /// </summary>
    public static class OceanWavePresets
    {
        /// <summary>Preset names accepted by the CLI, in table order.</summary>
        public static readonly string[] Names = ["calm", "breeze", "swell", "storm", "windsea"];

        private readonly record struct Preset(
            float WindSpeed,
            float FetchM,
            float WaveHeightM,
            float SwellHeightM,
            float SwellPeriodS,
            float SwellDirectionOffsetDeg,
            float SwellSpreadDeg,
            float Chop,
            float FoldStart,
            float FoldSoftness,
            float Foam,
            float Alignment,
            float Turbulence,
            OceanSpectrumModel Model,
            float HorizontalScale,
            float WidthScale0,
            float GainSwell,
            float GainWind,
            float GainRipple,
            float GainDetail,
            float NormalGain = 1f,
            float ReflectionGain = 1f,
            float FresnelCap = 1f,
            // Sky-reflection blur roughness (legacy golden reflection; 0 = crisp, 0.35 golden).
            float ReflectionRoughness = 0.35f,
            float SunHighlightStrength = 1f,
            float4? DeepColor = null,
            bool SunGlitter = true,
            float SssStrength = 0.10f,
            float FoamCoverage = -1f);

        private static readonly Preset[] Table =
        [
            // calm: Hs 0.43 m, glassy long swell, tiny short chop, no foam (Auto coverage ~0.13% x master 0).
            new(3.0f, 30000f, 0.43f, 0.20f, 10f, 25f, 32f, 0.65f, 0.78f, 0.18f, 0.00f, 0.85f, 0.15f, OceanSpectrumModel.Jonswap, 1f, 1f, 1f, 1f, 1f, 2f,
                ReflectionRoughness: 0.35f),
            // breeze: Hs 1.60 m, crisp wind-sea. Open-sea presets are foam-free by default
            // (whitecaps are an explicit storm/whitecap look, not ambient foam).
            new(7.0f, 100000f, 1.60f, 0.35f, 9f, 20f, 32f, 0.95f, 0.685f, 0.18f, 0.00f, 0.75f, 0.25f, OceanSpectrumModel.Jonswap, 1f, 1f, 1f, 1f, 1f, 2f,
                ReflectionRoughness: 0.35f),
            // swell: golden-hour hero. Tuned wave shape (2026-12-29 TestWater3 defaults): a
            // low 1.07 m Pierson-Moskowitz wind sea + 1.5 m / 7.2 s swell, broad alignment,
            // higher chop and 0.77x horizontal / 0.75x c0 width. This replaces the old
            // Hs 2.09 m JONSWAP / 12 s / alignment .85 row, whose short steep chop read as
            // faceted spikes rather than rolling swell. Foam is off: the golden open-sea look
            // is foam-free.
            new(6.0f, 100000f, 1.0714285f, 1.5f, 7.2f, 0f, 20f, 1.55f, 0.632653f, 0.2575f, 0.00f, 0.0625f, 0.12f, OceanSpectrumModel.PiersonMoskowitz, 0.769802f, 0.75f, 0.9f, 1.25f, 0.594382f, 1.25f,
                ReflectionRoughness: 0.35f),
            // storm: Hs 3.0 m, long wind sea + moderate swell with sparse small whitecap caps; raised
            // camera. Same tuned spectrum character as swell (PM, lower steepness, 0.80x
            // horizontal/c0 width) so the storm reads as big rolling waves instead of the
            // old Hs 4.6 m JONSWAP / alignment .62 spike field.
            new(13.0f, 220000f, 3.0f, 0.9f, 11f, 0f, 26f, 1.45f, 0.68f, 0.22f, 0.80f, 0.10f, 0.18f, OceanSpectrumModel.PiersonMoskowitz, 0.80f, 0.80f, 0.9f, 1.25f, 0.60f, 1.0f,
                ReflectionRoughness: 0.35f, FoamCoverage: 0.12f),
            // windsea: opt-in low-camera open-sea look target (Crest 5.7 video frame, 2026-12-29).
            // A coherent fresh-breeze JONSWAP wind sea (Tp ~6.3 s) plus a moderate 0.55 m / 8.5 s
            // swell at a 22 deg cross angle, with foam off. Chosen over the handoff-10 W1 flags:
            // W1's Hs 2.2-3.0 m + wide cross-swell + alignment .32 / turbulence .42 stack drove the
            // apparent slope RMS to ~1.1 and structure-tensor coherence down to 0.25 (the spiky
            // over-foamed lookup). This row was A/B'd against the attached frame at the crest-open
            // camera: coherence 0.84 / gy:gx 2.42 (reference frame 0.85 / 2.43), water gradient
            // 14.4 (ref 13.3), water mean 54,55,88 (ref 47,54,88), no foam. Look flags: deep blue
            // scatter, restrained sky reflection, low GGX highlight and Cox-Munk glitter off (at
            // low camera angles the default glitter paints broad white ribbons instead of
            // sparkles); F4 crest transmission stays off (SssStrength 0) because the reference low-sun
            // frame has no visible thin-crest teal. The old Jacobian-pinch SSS painted a turquoise
            // horizon band; the physical chord/footprint-gated model is not expected to, but windsea is
            // the explicit art-look preset and keeps the effect off. Sky/camera stay view-level (crest-open).
            new(8.0f, 50000f, 1.6f, 0.55f, 8.5f, 22f, 30f, 1.10f, 0.68f, 0.22f, 0.00f, 0.65f, 0.22f,
                OceanSpectrumModel.Jonswap, 0.90f, 0.85f, 0.95f, 1.15f, 1.05f, 2.1f,
                NormalGain: 1.65f, ReflectionGain: 0.65f, FresnelCap: 0.55f, ReflectionRoughness: 0.5f,
                SunHighlightStrength: 0.18f, DeepColor: new float4(0.045f, 0.26f, 1.65f, 1f),
                SunGlitter: false, SssStrength: 0.0f),
        ];

        /// <summary>Returns the lower-case preset name, or null when the value is not a preset.</summary>
        public static string? Normalize(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            string name = value.Trim().ToLowerInvariant();
            return Array.IndexOf(Names, name) >= 0 ? name : null;
        }

        /// <summary>Applies the named spectral preset to <paramref name="settings"/>; throws for an unknown name.</summary>
        public static void Apply(OceanSettings settings, string name)
        {
            if (settings is null) throw new ArgumentNullException(nameof(settings));
            string normalized = Normalize(name)
                ?? throw new ArgumentException($"Unknown ocean wave preset '{name}'. Valid: {string.Join(", ", Names)}");
            int index = Array.IndexOf(Names, normalized);
            Preset p = Table[index];

            float windDir = float.IsFinite(settings.oceanWindDirectionDeg) ? settings.oceanWindDirectionDeg : 45f;
            windDir = WrapDegrees(windDir);

            // Manual (Off) sea state so the preset Hs and spectral chop are exact and
            // repeatable; Auto remains available for Environment-wind/gust coupling.
            settings.oceanSeaState = OceanSeaStateMode.Off;
            settings.oceanSpectrumModel = p.Model;
            settings.oceanWaveScale = 1f;
            settings.oceanWaveHeight = p.WaveHeightM;
            settings.oceanWindSpeed = p.WindSpeed;
            settings.oceanFetchM = p.FetchM;
            settings.oceanSwellHeightM = p.SwellHeightM;
            settings.oceanSwellPeriodS = p.SwellPeriodS;
            settings.oceanSwellDirectionDeg = WrapDegrees(windDir + p.SwellDirectionOffsetDeg);
            settings.oceanSwellSpreadDeg = p.SwellSpreadDeg;
            settings.oceanSpectrumAlignment = p.Alignment;
            settings.oceanSpectrumTurbulence = p.Turbulence;
            settings.oceanSpectrumChop = p.Chop;
            settings.oceanSpectrumFoldStart = p.FoldStart;
            settings.oceanSpectrumFoldSoftness = p.FoldSoftness;
            settings.oceanSpectrumFoldFoam = 1f;
            settings.oceanFoam = p.Foam;
            settings.oceanFoamCoverage = p.FoamCoverage;
            // Foam model defaults reset by every preset: no residual veil, local cap breakup,
            // Crest-reference fade and wind drift so presets never carry over tuning from
            // another look. Foam now renders at every distance (the old 140 m cutoff is gone).
            settings.oceanFoamResidual = 0f;
            settings.oceanFoamPatchScaleM = 16f;
            settings.oceanFoamCapScaleM = 2.2f;
            settings.oceanFoamFadePerS = 0.8f;
            settings.oceanFoamDrift = 1f;

            // Golden look defaults: legacy calibrated deepColor body (F5 physical transport is
            // opt-in only and presets leave it off), legacy SSS tint, full Fresnel reflection,
            // unboosted FFT slopes. Windsea supplies its own DeepColor override.
            settings.oceanDeepColorFromIops = false;
            settings.oceanSssPhysical = false;
            settings.oceanSpectrumGainSwell = p.GainSwell;
            settings.oceanSpectrumGainWind = p.GainWind;
            settings.oceanSpectrumGainRipple = p.GainRipple;
            settings.oceanSpectrumGainDetail = p.GainDetail;
            settings.oceanSpectrumNormalGain = p.NormalGain;
            settings.oceanReflectionGain = p.ReflectionGain;
            settings.oceanFresnelCap = p.FresnelCap;
            settings.oceanReflectionRoughness = p.ReflectionRoughness;
            settings.oceanSunHighlightStrength = p.SunHighlightStrength;
            settings.oceanSssStrength = p.SssStrength;
            if (p.DeepColor.HasValue) settings.oceanDeepColor = p.DeepColor.Value;
            settings.oceanSunGlitterEnabled = p.SunGlitter;
            settings.oceanSpectrumHorizontalScale = p.HorizontalScale;
            settings.oceanSpectrumWavelengthScale0 = 1f;
            settings.oceanSpectrumWavelengthScale1 = 1f;
            settings.oceanSpectrumWavelengthScale2 = 1f;
            settings.oceanSpectrumWavelengthScale3 = 1f;
            settings.oceanSpectrumWavelengthScale4 = 1f;
            settings.oceanSpectrumWavelengthScale5 = 1f;
            settings.oceanSpectrumWidthScale0 = p.WidthScale0;
            settings.oceanSpectrumWidthScale1 = 1f;
            settings.oceanSpectrumWidthScale2 = 1f;
            settings.oceanSpectrumWidthScale3 = 1f;
            settings.oceanSpectrumWidthScale4 = 1f;
            settings.oceanSpectrumWidthScale5 = 1f;
            settings.oceanSpectrumAmplitudeCurve = OceanCurves.DefaultMultiplierCurve();
            settings.oceanSpectrumWavelengthCurve = OceanCurves.DefaultMultiplierCurve();
            settings.oceanFoamCoverageCurve = OceanCurves.DefaultCoverageCurve();

            settings.oceanShallowWaveAttenuation = 1f;
            settings.oceanShallowsMaxDepthM = 20f;
            settings.oceanSpectrumLodBias = 1f;
        }

        private static float WrapDegrees(float degrees)
        {
            if (!float.IsFinite(degrees)) return 0f;
            float wrapped = degrees % 360f;
            return wrapped < 0f ? wrapped + 360f : wrapped;
        }
    }
}
