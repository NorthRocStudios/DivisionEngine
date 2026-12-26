//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.MathLib;
using EngineEnvironment = DivisionEngine.Components.Environment;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// Doc 09 sea-state mode: Auto couples wind and gust to the 02 wave inputs; Off is the
    /// complete bypass back to 02's manual fields.
    /// </summary>
    public enum OceanSeaStateMode
    {
        Auto = 0,
        Off = 1
    }

    /// <summary>
    /// Doc 09 - the one per-frame sea-state block: U10, wind direction, spread, chop, foam
    /// coverage, gust, storm, amplitude scale and Cox-Munk slope variance. <see cref="Evaluate"/>
    /// is the only place the coupled values are derived.
    /// </summary>
    /// <remarks>
    /// Plain CPU C# (not shader-translatable, not in <see cref="OceanGenera"/>).
    /// <see cref="WindDirDeg"/> is atan2(WindDir.y, WindDir.x) in degrees normalised to
    /// 0..360 (0 = +X, 90 = +Z); <see cref="Spread"/> is 0..1 (1 = a 90 degree cone), so
    /// spreadDeg = Spread * 90; <see cref="Chop"/> is 02's oceanChop shape blend directly;
    /// <see cref="AmplitudeScale"/> is the wave-height multiplier (1 at U10 = 10); and
    /// <see cref="Storm"/> is a 0..1 hint that alters no term by itself.
    /// <para>
    /// NaN and non-finite inputs are repaired before use: time, wind angle, chop, gust
    /// strength and gust rate fall back to zero; NaN windStrength, spread, windSpeed and
    /// foamOverride take the clamp floor or the auto path; a zero or non-finite wind
    /// vector falls back to normalize(0.8, 0.2). All clamps of doc 09 section 4.3 are
    /// applied as written.
    /// </para>
    /// </remarks>
    public readonly record struct OceanSeaState(
        float U10,
        float WindDirDeg,
        float2 WindDir,
        float Spread,
        float Chop,
        float FoamCoverage,
        float Gust,
        float Storm,
        float AmplitudeScale,
        float SlopeVariance)
    {
        /// <summary>
        /// The neutral block (doc 09 section 4.4): the default 02 manual fields at U10 = 10,
        /// with gust 1, storm 0 and amplitude scale 1. It equals Off at the default settings
        /// and Evaluate at the default Environment wind with gust strength 0.
        /// </summary>
        public static OceanSeaState Neutral { get; } = new OceanSeaState(
            U10: 10f,
            WindDirDeg: 45f,
            WindDir: new float2(0.70710677f, 0.70710677f), // normalize(0.5, 0.5)
            Spread: 35f / 90f,
            Chop: 0.65f,
            FoamCoverage: FoamPrior(10f),
            Gust: 1f,
            Storm: 0f,
            AmplitudeScale: 1f,
            SlopeVariance: 0.003f + 0.00512f * 10f);

        /// <summary>
        /// Evaluates the doc 09 section 4.3 sea-state ladder from the shared wind and the
        /// deterministic seed gust, or returns the complete Off bypass (section 4.4) built
        /// from 02's manual fields. <paramref name="time"/> is the ocean clock in seconds.
        /// </summary>
        public static OceanSeaState Evaluate(OceanSettings s, EngineEnvironment env, float time)
        {
            if (s is null) throw new ArgumentNullException(nameof(s));
            if (env is null) throw new ArgumentNullException(nameof(env));

            float foamOverride = s.oceanFoamCoverage;
            bool hasFoamOverride = foamOverride >= 0f; // NaN takes the derived prior

            // Section 4.4: complete Off bypass from 02's manual fields.
            if (s.oceanSeaState == OceanSeaStateMode.Off)
            {
                float offDirectionDeg = Sanitize(s.oceanWindDirectionDeg);
                float offSpreadDeg = ClampFinite(s.oceanWindSpreadDeg, 0f, 90f);
                float offChop = ClampFinite(s.oceanChop, 0f, 1f);
                float offFoam = hasFoamOverride ? ClampFinite(foamOverride, 0f, 1f) : FoamPrior(10f);
                return new OceanSeaState(
                    U10: 10f,
                    WindDirDeg: offDirectionDeg,
                    WindDir: OceanGenera.WindDirFromDegrees(offDirectionDeg),
                    Spread: offSpreadDeg / 90f,
                    Chop: offChop,
                    FoamCoverage: offFoam,
                    Gust: 1f,
                    Storm: 0f,
                    AmplitudeScale: 1f,
                    SlopeVariance: 0.003f + 0.00512f * 10f);
            }

            // Section 4.2: wind map (saturate windStrength; the atmosphere's (0.8, 0.2) fallback).
            float windStrength = ClampFinite(env.windStrength, 0f, 1f);
            float2 wind2 = NormalizeWind(env.windDirection);

            float windSpeed = s.oceanWindSpeed;
            float u10Base = windSpeed >= 0f // NaN takes the auto path
                ? ClampFinite(windSpeed, 0f, 40f)
                : 4f + 20f * windStrength;

            // Section 4.3: deterministic gust phases from the integer seed (no RNG, no time hash).
            double seed = s.oceanSeed;
            double phi1 = Frac(Math.Sin(seed * 12.9898 + 1.17) * 43758.5453) * (2.0 * Math.PI);
            double phi2 = Frac(Math.Sin(seed * 78.233 + 4.31) * 43758.5453) * (2.0 * Math.PI);
            float gustRate = Sanitize(s.oceanGustRate);
            float gustStrength = Sanitize(s.oceanGustStrength);
            float t = Sanitize(time);
            float omega = 2f * MathF.PI * gustRate;
            float gust = 1f + gustStrength * (0.6f * MathF.Sin(omega * t + (float)phi1) + 0.4f * MathF.Sin(2.17f * omega * t + (float)phi2));

            float u10 = Math.Clamp(u10Base * gust, 0f, 40f);

            float spreadDeg = ClampFinite(s.oceanWindSpreadDeg, 0f, 90f);
            float spread = spreadDeg / 90f;

            // Guard the 1.5 power at U10 = 0 with a small epsilon (pow(0, 3.41) is fine below).
            float chopRatio = MathF.Max(u10, 1e-6f) / 10f;
            float chop = ClampFinite(Sanitize(s.oceanChop) * (0.15f + 0.85f * MathF.Pow(chopRatio, 1.5f)), 0f, 1f);

            float u10Over10 = u10 / 10f;
            float amplitudeScale = ClampFinite(u10Over10 * u10Over10, 0f, 8f);
            float storm = ClampFinite((u10 - 12f) / 14f, 0f, 1f);
            float foamCoverage = hasFoamOverride ? ClampFinite(foamOverride, 0f, 1f) : FoamPrior(u10);
            float slopeVariance = ClampFinite(0.003f + 0.00512f * u10, 0f, 1f);

            // Double atan2 so +X -> exactly 0 and +Z -> exactly 90 in float (test D).
            float windDirDeg = (float)(Math.Atan2(wind2.y, wind2.x) * (180.0 / Math.PI));
            if (windDirDeg < 0f) windDirDeg += 360f;
            if (windDirDeg >= 360f) windDirDeg -= 360f;

            return new OceanSeaState(
                u10, windDirDeg, wind2, spread, chop, foamCoverage, gust, storm,
                amplitudeScale, slopeVariance);
        }

        // Whitecap coverage prior (doc 09 section 4.3/4.4): 3.84e-6 * U10^3.41, clamped 0..1.
        private static float FoamPrior(float u10) =>
            ClampFinite(3.84e-6f * MathF.Pow(u10, 3.41f), 0f, 1f);

        // Math.Clamp does not repair NaN; map NaN to the lower bound (the safe end) so a
        // NaN windStrength / spread / wind speed reads as calm (windStrength 0, spread 0).
        private static float ClampFinite(float value, float min, float max) =>
            float.IsNaN(value) ? min : Math.Clamp(value, min, max);

        // Non-finite scalar guard for the unclamped inputs: fall back to 0.
        private static float Sanitize(float value) => float.IsFinite(value) ? value : 0f;

        // frac(x) = x - floor(x), as written in the doc 09 section 4.3 seed hash.
        private static double Frac(double value) => value - Math.Floor(value);

        // Section 4.2 wind normalisation: unit vector, or normalize(0.8, 0.2) for a zero/NaN vector.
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
