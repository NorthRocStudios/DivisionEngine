//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using EngineEnvironment = DivisionEngine.Components.Environment;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// Sea-state mode: Auto couples the wind base (and deterministic gust) to the spectral
    /// wave inputs and heading; Off is the complete bypass back to the manual wind fields.
    /// </summary>
    public enum OceanSeaStateMode
    {
        Auto = 0,
        Off = 1
    }

    /// <summary>
    /// The one per-frame sea-state block: U10, wind direction, foam coverage override, gust,
    /// storm, amplitude scale and Cox-Munk slope variance. <see cref="Evaluate"/> is the only
    /// place the coupled values are derived.
    /// </summary>
    /// <remarks>
    /// Plain CPU C# (not shader-translatable, not in <see cref="OceanGenera"/>).
    /// <see cref="WindDirDeg"/> is atan2(WindDir.y, WindDir.x) in degrees normalised to
    /// 0..360 (0 = +X, 90 = +Z); <see cref="AmplitudeScale"/> is the wave-height multiplier
    /// (1 at U10 = 10); <see cref="FoamCoverage"/> is the raw oceanFoamCoverage override
    /// (0..1) or -1 when Auto is requested; <see cref="EffectiveFoamCoverage"/> resolves that
    /// override (explicit target, else Auto from the resolved U10/gust). <see cref="Gust"/> is the deterministic Auto
    /// wind multiplier (1 in Off); Auto's <see cref="U10"/> is base wind times gust and
    /// <see cref="SlopeVariance"/> is 0.003 + 0.00512 * U10.
    /// <para>
    /// Off uses the manual fields: U10 = oceanWindSpeed (or 10 when -1), heading =
    /// oceanWindDirectionDeg, no gust, amplitude scale 1. Auto derives the base wind speed from
    /// oceanWindSpeed when >= 0, otherwise from Environment.windStrength (4 + 20*windStrength),
    /// heading from Environment.windDirection, and modulates U10 with a deterministic gust
    /// seeded from oceanSeed and shaped by oceanGustStrength/oceanGustRate.
    /// </para>
    /// <para>
    /// NaN and non-finite inputs are repaired before use: time, wind angle, chop, gust
    /// strength and gust rate fall back to zero; NaN windStrength, windSpeed and
    /// foamOverride take the safe path; a zero or non-finite wind vector falls back to
    /// normalize(0.8, 0.2).
    /// </para>
    /// </remarks>
    public readonly record struct OceanSeaState(
        float U10,
        float WindDirDeg,
        float2 WindDir,
        float FoamCoverage,
        float Gust,
        float AmplitudeScale,
        float SlopeVariance)
    {
        /// <summary>
        /// The neutral block: the default manual fields at U10 = 10, with gust 1,
        /// foam coverage off and amplitude scale 1. It equals Off at the default settings.
        /// </summary>
        public static OceanSeaState Neutral { get; } = new OceanSeaState(
            U10: 10f,
            WindDirDeg: 45f,
            WindDir: new float2(0.70710677f, 0.70710677f), // normalize(0.5, 0.5)
            FoamCoverage: -1f,
            Gust: 1f,
            AmplitudeScale: 1f,
            SlopeVariance: SlopeVarianceFor(10f));

        /// <summary>Monahan and O Muircheartaigh (1980) whitecap fraction prior W = 3.84e-6 * U10^3.41.</summary>
        public static float WhitecapPrior(float u10)
        {
            float u = ClampFinite(u10, 0f, 40f);
            return Math.Clamp(3.84e-6f * MathF.Pow(u, 3.41f), 0f, 1f);
        }

        /// <summary>
        /// Auto foam envelope coverage target: the whitecap prior x 8, capped at 0.60. The raw
        /// prior is the fraction of whitecap-covered sea surface; the shader envelope is a
        /// broader open-patch mask whose visible dense/veil lace is only part of it, and the
        /// current storm preset resolves to U10 = 14 (raw prior 3.1%, too sparse for Crest-heavy).
        /// x8 maps storm to ~25% envelope while calm stays ~0.13%.
        /// </summary>
        public static float AutoFoamCoverageFor(float u10) =>
            Math.Clamp(WhitecapPrior(u10) * 8f, 0f, 0.60f);

        /// <summary>Explicit oceanFoamCoverage target when >= 0, else Auto from resolved U10 (incl. gust).</summary>
        public float EffectiveFoamCoverage => FoamCoverage >= 0f ? FoamCoverage : AutoFoamCoverageFor(U10);

        /// <summary>
        /// Evaluates the sea-state ladder from the shared wind and the deterministic seed
        /// gust, or returns the complete Off bypass built from the manual fields.
        /// <paramref name="time"/> is the ocean clock in seconds.
        /// </summary>
        public static OceanSeaState Evaluate(OceanSettings s, EngineEnvironment env, float time)
        {
            if (s is null) throw new ArgumentNullException(nameof(s));
            if (env is null) throw new ArgumentNullException(nameof(env));

            float foamOverride = s.oceanFoamCoverage;
            bool hasFoamOverride = foamOverride >= 0f; // NaN takes the disabled path
            float foamCoverage = hasFoamOverride ? ClampFinite(foamOverride, 0f, 1f) : -1f;

            // Complete Off bypass from the manual fields: the manual wind speed/heading
            // also drive U10-dependent roughness and glitter, and there is no gust.
            if (s.oceanSeaState == OceanSeaStateMode.Off)
            {
                float manualSpeed = s.oceanWindSpeed;
                float offU10 = ClampFinite(manualSpeed >= 0f ? manualSpeed : 10f, 0f, 40f);
                float offDirectionDeg = Sanitize(s.oceanWindDirectionDeg);
                return new OceanSeaState(
                    U10: offU10,
                    WindDirDeg: offDirectionDeg,
                    WindDir: OceanGenera.WindDirFromDegrees(offDirectionDeg),
                    FoamCoverage: foamCoverage,
                    Gust: 1f,
                    AmplitudeScale: 1f,
                    SlopeVariance: SlopeVarianceFor(offU10));
            }

            // Auto: wind map (saturate windStrength; the atmosphere's (0.8, 0.2) fallback).
            float windStrength = ClampFinite(env.windStrength, 0f, 1f);
            float2 wind2 = NormalizeWind(env.windDirection);

            // Base wind speed (un-gusted): explicit oceanWindSpeed, otherwise Environment
            // wind strength. The spectral wind shape uses this base so the static signature
            // only changes with the wind base, not with the per-frame gust.
            float windSpeed = s.oceanWindSpeed;
            float baseU10 = windSpeed >= 0f // NaN takes the auto path
                ? ClampFinite(windSpeed, 0f, 40f)
                : ClampFinite(4f + 20f * windStrength, 0f, 40f);

            // Deterministic gust phases from the integer seed (no RNG, no time hash).
            double seed = s.oceanSeed;
            double phi1 = Frac(Math.Sin(seed * 12.9898 + 1.17) * 43758.5453) * (2.0 * Math.PI);
            double phi2 = Frac(Math.Sin(seed * 78.233 + 4.31) * 43758.5453) * (2.0 * Math.PI);
            float gustRate = Sanitize(s.oceanGustRate);
            float gustStrength = Sanitize(s.oceanGustStrength);
            float t = Sanitize(time);
            float omega = 2f * MathF.PI * gustRate;
            float gust = 1f + gustStrength * (0.6f * MathF.Sin(omega * t + (float)phi1) + 0.4f * MathF.Sin(2.17f * omega * t + (float)phi2));

            float u10 = Math.Clamp(baseU10 * gust, 0f, 40f);
            float amplitudeScale = ClampFinite((u10 / 10f) * (u10 / 10f), 0f, 8f);
            float slopeVariance = SlopeVarianceFor(u10);

            // Double atan2 so +X -> exactly 0 and +Z -> exactly 90 in float.
            float windDirDeg = (float)(Math.Atan2(wind2.y, wind2.x) * (180.0 / Math.PI));
            if (windDirDeg < 0f) windDirDeg += 360f;
            if (windDirDeg >= 360f) windDirDeg -= 360f;

            return new OceanSeaState(
                u10, windDirDeg, wind2, foamCoverage, gust, amplitudeScale, slopeVariance);
        }

        // Cox-Munk slope variance from wind speed; shared by Off and Auto.
        private static float SlopeVarianceFor(float u10) =>
            ClampFinite(0.003f + 0.00512f * u10, 0f, 1f);

        // Math.Clamp does not repair NaN; map NaN to the lower bound (the safe end) so a
        // NaN windStrength / wind speed reads as calm.
        private static float ClampFinite(float value, float min, float max) =>
            float.IsNaN(value) ? min : Math.Clamp(value, min, max);

        // Non-finite scalar guard for the unclamped inputs: fall back to 0.
        private static float Sanitize(float value) => float.IsFinite(value) ? value : 0f;

        // frac(x) = x - floor(x), for the gust seed hash.
        private static double Frac(double value) => value - Math.Floor(value);

        // Wind normalisation: unit vector, or normalize(0.8, 0.2) for a zero/NaN vector.
        private static float2 NormalizeWind(float2 w)
        {
            double length = Math.Sqrt((double)w.x * w.x + (double)w.y * w.y);
            if (!(length > 1e-5) || !double.IsFinite(length))
            {
                float fallbackLength = MathF.Sqrt(0.8f * 0.8f + 0.2f * 0.2f);
                return new float2(0.8f / fallbackLength, 0.2f / fallbackLength);
            }
            return new float2((float)(w.x / length), (float)(w.y / length));
        }
    }
}
