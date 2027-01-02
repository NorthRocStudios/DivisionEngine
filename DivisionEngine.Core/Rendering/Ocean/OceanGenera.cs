//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// One shared, texture-free implementation of the wind-driven wave field used by the
    /// ocean wave probe and its CPU/GPU parity check (test-only; it is NOT the live ocean
    /// field), plus the water-optics helpers shared by the ocean surface and Ocean Fluid
    /// shaders. The probe and the CPU reference call this same source, so the analytic
    /// height, slope and vertical velocity cannot drift apart.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Per wave i (0 = longest): theta = k_i (d_i.x x + d_i.y z) - omega_i t + phi_i,
    /// k_i = 2 pi / lambda_i, omega_i = sqrt(g k_i), h_i = A_i shape(theta). The ladder is
    /// lambda_i = lambdaMax r^i with r = pow(lambdaMin / lambdaMax, 1 / (N - 1)) and
    /// A_i = waveHeight w_i / sqrt(8 sum w_j^2), w_i = lambda_i / lambdaMax, so the
    /// cosine basis (c = 0) has 4 sigma = waveHeight. Shape blends a plain cosine
    /// (c = 0) with the zero-mean exp(sin theta - 1) crest (c = 1); the blend mean
    /// square is 0.5 only at c = 0 (0.3209 at c = 1), so with choppiness the realised
    /// sigma is smaller than waveHeight / 4 (4 sigma = 0.753 at the default c = 0.65).
    /// Its derivative gives every slope and the time derivative gives the Eulerian
    /// vertical velocity (d h / d t).
    /// </para>
    /// <para>
    /// Guard policy: waveCount is clamped to 4..16; min/max wavelength are
    /// clamped to [0.5, 64] and [8, 512] then swapped when min > max; a waveHeight that
    /// is zero, negative, NaN or non-finite yields an exactly zero field; choppiness is
    /// clamped to 0..1 and NaN maps to 0; windDir (0, 0) maps to heading 0; a wave index
    /// is clamped to 0..N-1. Comparisons are written negated so NaN takes the clamp
    /// branch; invalid inputs are repaired before any trigonometry.
    /// </para>
    /// <para>
    /// Kept in the DivisionCompute C#-shader dialect: block-bodied static methods only,
    /// const statics only (no mutable state), no arrays/tuples/switch expressions/lambdas
    /// or local functions, math.* calls only, no textures. All formulas are pure and
    /// deterministic: seed and wave index enter only through the integer hash.
    /// </para>
    /// </remarks>
    public static class OceanGenera
    {
        // -----------------------------------------------------------------------------
        // Frozen constants for the wave ladder.
        // -----------------------------------------------------------------------------

        /// <summary>Gravity in m/s^2. Deep-water dispersion only (no finite-depth term).</summary>
        public const float WAVE_GRAVITY = 9.81f;

        /// <summary>2 pi as a float literal.</summary>
        public const float WAVE_TWO_PI = 6.2831853f;

        /// <summary>
        /// Mean of exp(sin theta - 1) = e^-1 I0(1) = 0.46575961. Subtracting it and
        /// dividing by 1 - M gives the zero-mean exp-sine crest shape q(theta).
        /// </summary>
        public const float WAVE_MEAN_EXPSIN = 0.46575961f;

        /// <summary>Upper inclusive wave-count bound; the ladder is defined for 4..16 waves.</summary>
        public const int WAVE_MAX_COUNT = 16;

        /// <summary>Lower inclusive wave-count bound (clamped everywhere).</summary>
        public const int WAVE_MIN_COUNT = 4;

        /// <summary>Salt for the first triangular-spread direction hash.</summary>
        public const uint SALT_DIR_A = 0x1B873593u;

        /// <summary>Salt for the second triangular-spread direction hash.</summary>
        public const uint SALT_DIR_B = 0xCC9E2D51u;

        /// <summary>Salt for the phase hash.</summary>
        public const uint SALT_PHASE = 0x27D4EB2Fu;

        // -----------------------------------------------------------------------------
        // Guard bounds for the wave ladder. OceanGenera repeats the clamp so callers with
        // arbitrary inputs stay safe.
        // -----------------------------------------------------------------------------

        /// <summary>Lower clamp for waveMinWavelength in metres.</summary>
        public const float WAVE_MIN_WAVELENGTH_FLOOR = 0.5f;

        /// <summary>Upper clamp for waveMinWavelength in metres.</summary>
        public const float WAVE_MIN_WAVELENGTH_CEIL = 64f;

        /// <summary>Lower clamp for waveMaxWavelength in metres.</summary>
        public const float WAVE_MAX_WAVELENGTH_FLOOR = 8f;

        /// <summary>Upper clamp for waveMaxWavelength in metres.</summary>
        public const float WAVE_MAX_WAVELENGTH_CEIL = 512f;

        /// <summary>1 - WAVE_MEAN_EXPSIN: the denominator of q(theta) and q'(theta).</summary>
        private const float WAVE_ONE_MINUS_MEAN_EXPSIN = 1f - WAVE_MEAN_EXPSIN;

        /// <summary>Degrees to radians for the optional WindDirFromDegrees convenience.</summary>
        private const float WAVE_DEG_TO_RAD = WAVE_TWO_PI / 360f;

        /// <summary>
        /// Magnitude limit used by the ordered-comparison finite guards. Any value whose
        /// magnitude is at or above this, or that is NaN (both comparisons fail), is
        /// replaced by 0. Values this large are far outside any meaningful world
        /// coordinate, time or angle, so valid inputs are untouched. Deliberately no
        /// float.IsNaN/IsInfinity: the shader translator does not map those to HLSL.
        /// </summary>
        private const float WAVE_SANITY_LIMIT = 1e20f;

        // -----------------------------------------------------------------------------
        // Integer hash: HashUInt/Random01 are the CloudNoiseShader recipe, not a sin hash,
        // so CPU and GPU agree in the low bits. Public so callers can reuse the same hash
        // and salts.
        // -----------------------------------------------------------------------------

        /// <summary>
        /// 32-bit integer avalanche hash (same constants as CloudNoiseShader.HashUInt):
        /// x ^= x &gt;&gt; 16; x *= 0x7feb352d; x ^= x &gt;&gt; 15; x *= 0x846ca68b; x ^= x &gt;&gt; 16.
        /// </summary>
        public static uint HashUInt(uint x)
        {
            x ^= x >> 16;
            x *= 0x7feb352du;
            x ^= x >> 15;
            x *= 0x846ca68bu;
            x ^= x >> 16;
            return x;
        }

        /// <summary>Maps the low 24 hash bits to [0, 1): (h &amp; 0xffffff) / 16777216.</summary>
        public static float Random01(uint hash)
        {
            return (hash & 0xffffffu) / 16777216f;
        }

        /// <summary>
        /// Per-wave hash: uint(seed) * 0x9e3779b1 ^ uint(i) * 0x85ebca77 ^ salt, then
        /// HashUInt. Every seed/wave uses all three salts (SALT_DIR_A, SALT_DIR_B for the
        /// spread, SALT_PHASE for the phase); the index is the caller's (already clamped
        /// ladder index). No global RNG, no time, no position enters this hash.
        /// </summary>
        public static uint WaveHash(int seed, int i, uint salt)
        {
            uint h = ((uint)seed * 0x9e3779b1u) ^ ((uint)i * 0x85ebca77u) ^ salt;
            return HashUInt(h);
        }

        // -----------------------------------------------------------------------------
        // Sanitising helpers (all block-bodied, all branch on negated ordered comparisons
        // so NaN takes the repair branch).
        // -----------------------------------------------------------------------------

        /// <summary>Clamps waveCount to the frozen 4..16 ladder range.</summary>
        public static int SanitizeWaveCount(int waveCount)
        {
            if (waveCount < WAVE_MIN_COUNT) return WAVE_MIN_COUNT;
            if (waveCount > WAVE_MAX_COUNT) return WAVE_MAX_COUNT;
            return waveCount;
        }

        /// <summary>
        /// Repairs a wavelength range before the ladder is built: minWavelength is clamped
        /// to [0.5, 64] m, maxWavelength to [8, 512] m, and the pair is swapped if min > max.
        /// NaN counts as below the floor and +/-infinity as the ceiling. After this call
        /// both values are finite, positive and ordered (minWavelength &lt;= maxWavelength).
        /// </summary>
        public static void SanitizeWavelengths(float minWavelength, float maxWavelength,
            out float safeMinWavelength, out float safeMaxWavelength)
        {
            safeMinWavelength = minWavelength;
            safeMaxWavelength = maxWavelength;

            if (!(safeMinWavelength >= WAVE_MIN_WAVELENGTH_FLOOR)) safeMinWavelength = WAVE_MIN_WAVELENGTH_FLOOR;
            if (safeMinWavelength > WAVE_MIN_WAVELENGTH_CEIL) safeMinWavelength = WAVE_MIN_WAVELENGTH_CEIL;
            if (!(safeMaxWavelength >= WAVE_MAX_WAVELENGTH_FLOOR)) safeMaxWavelength = WAVE_MAX_WAVELENGTH_FLOOR;
            if (safeMaxWavelength > WAVE_MAX_WAVELENGTH_CEIL) safeMaxWavelength = WAVE_MAX_WAVELENGTH_CEIL;

            if (safeMinWavelength > safeMaxWavelength)
            {
                float swap = safeMinWavelength;
                safeMinWavelength = safeMaxWavelength;
                safeMaxWavelength = swap;
            }
        }

        /// <summary>
        /// Returns windAngle for a wind direction vector: atan2(windDir.y, windDir.x), with
        /// the 0 degree = +X, 90 degree = +Z XZ convention and no z flip. windDir (0, 0) is
        /// defined as heading 0; a NaN or out-of-range atan2 result also becomes 0.
        /// </summary>
        public static float WindAngleFromDir(float2 windDir)
        {
            if (windDir.x == 0f && windDir.y == 0f) return 0f;
            float angle = math.atan2(windDir.y, windDir.x);
            if (!(angle >= -WAVE_TWO_PI) || !(angle <= WAVE_TWO_PI)) return 0f;
            return angle;
        }

        /// <summary>Replaces NaN, +/-infinity and absurd magnitudes by 0 (ordered comparisons only).</summary>
        private static float SanitizeFinite(float value)
        {
            if (!(value >= -WAVE_SANITY_LIMIT) || !(value <= WAVE_SANITY_LIMIT)) return 0f;
            return value;
        }

        /// <summary>Negative, NaN or non-finite wind spread is treated as 0 (all waves aligned).</summary>
        private static float SanitizeSpread(float windSpreadRad)
        {
            if (!(windSpreadRad >= 0f) || !(windSpreadRad <= WAVE_SANITY_LIMIT)) return 0f;
            return windSpreadRad;
        }

        /// <summary>Clamps a wave index to 0..waveCount-1 (the caller has already clamped waveCount).</summary>
        private static int ClampWaveIndex(int i, int waveCount)
        {
            if (i < 0) return 0;
            if (i >= waveCount) return waveCount - 1;
            return i;
        }

        // -----------------------------------------------------------------------------
        // Direction and phase helpers. The evaluators call this same code, which keeps the
        // analytic height and slope fields consistent with each other.
        // -----------------------------------------------------------------------------
        /// <summary>
        /// Direction angle (radians) of wave i. Wave 0 always rides exactly downwind: its
        /// angle is windAngleRad. For i &gt; 0 the angle is windAngleRad + windSpreadRad * u_i,
        /// where u_i = Random01(hash(seed, i, SALT_DIR_A)) + Random01(hash(seed, i, SALT_DIR_B)) - 1
        /// is triangular in [-1, 1] (spread 0 = all aligned). The index is clamped to 0..N-1,
        /// windAngleRad is finite-sanitised and a negative or non-finite spread becomes 0.
        /// </summary>
        public static float WaveDirectionAngle(int i, float windAngleRad, float windSpreadRad, int waveCount, int seed)
        {
            int n = SanitizeWaveCount(waveCount);
            int index = ClampWaveIndex(i, n);
            float windAngle = SanitizeFinite(windAngleRad);

            if (index == 0) return windAngle;

            float spread = SanitizeSpread(windSpreadRad);
            float u = Random01(WaveHash(seed, index, SALT_DIR_A))
                + Random01(WaveHash(seed, index, SALT_DIR_B)) - 1f;
            return windAngle + spread * u;
        }

        /// <summary>
        /// Phase offset of wave i in radians: 2 pi * Random01(WaveHash(seed, i, SALT_PHASE)),
        /// in [0, 2 pi). There is no waveCount argument here, so i is clamped to the absolute
        /// ladder range 0..WAVE_MAX_COUNT-1. The same seed and index used by the evaluator
        /// produce exactly this phase.
        /// </summary>
        public static float WavePhase(int i, int seed)
        {
            int index = i;
            if (index < 0) index = 0;
            if (index >= WAVE_MAX_COUNT) index = WAVE_MAX_COUNT - 1;
            return WAVE_TWO_PI * Random01(WaveHash(seed, index, SALT_PHASE));
        }

        /// <summary>
        /// Convenience: wind direction from a heading in degrees in XZ (0 = +X, 90 = +Z),
        /// returning (cos, sin) unnormalised-safe: the result has unit length (up to float
        /// rounding) for any finite heading. A NaN or non-finite heading becomes 0 degrees.
        /// </summary>
        public static float2 WindDirFromDegrees(float deg)
        {
            float radians = deg * WAVE_DEG_TO_RAD;
            if (!(radians >= -WAVE_SANITY_LIMIT) || !(radians <= WAVE_SANITY_LIMIT)) radians = 0f;
            return new float2(math.cos(radians), math.sin(radians));
        }

        // -----------------------------------------------------------------------------
        // Shared ladder and shape terms. The height and slope paths call these same
        // helpers, which is what keeps EvaluateWaveHeight bit-for-bit equal to
        // EvaluateWaveField's height.
        // -----------------------------------------------------------------------------

        /// <summary>
        /// sum w_j^2 over the whole ladder, walked exactly like the evaluation loop:
        /// lambda starts at lambdaMax, w = lambda / lambdaMax, then lambda *= r. Must run
        /// before the evaluation loop so both loops share the same lambda_i sequence.
        /// </summary>
        private static float WaveWeightSquareSum(float maxWavelength, float ratio, int waveCount)
        {
            float sum = 0f;
            float lambda = maxWavelength;
            for (int i = 0; i < waveCount; i++)
            {
                float w = lambda / maxWavelength;
                sum += w * w;
                lambda *= ratio;
            }
            return sum;
        }

        /// <summary>
        /// Zero-mean crest shape: (1 - c) cos theta + c q(theta), with
        /// q(theta) = (exp(sin theta - 1) - M) / (1 - M). c is already clamped to 0..1.
        /// </summary>
        private static float WaveShape(float sinTheta, float cosTheta, float expTerm, float choppiness)
        {
            float q = (expTerm - WAVE_MEAN_EXPSIN) / WAVE_ONE_MINUS_MEAN_EXPSIN;
            return (1f - choppiness) * cosTheta + choppiness * q;
        }

        /// <summary>
        /// Derivative of the crest shape with respect to theta:
        /// (1 - c)(-sin theta) + c q'(theta), q'(theta) = exp(sin theta - 1) cos theta / (1 - M).
        /// </summary>
        private static float WaveShapeDerivative(float sinTheta, float cosTheta, float expTerm, float choppiness)
        {
            float qPrime = expTerm * cosTheta / WAVE_ONE_MINUS_MEAN_EXPSIN;
            return (1f - choppiness) * (-sinTheta) + choppiness * qPrime;
        }

        /// <summary>
        /// Time derivative factor of the crest shape because theta carries -omega t:
        /// (1 - c) sin theta - c q'(theta).
        /// </summary>
        private static float WaveTimeDerivative(float sinTheta, float cosTheta, float expTerm, float choppiness)
        {
            float qPrime = expTerm * cosTheta / WAVE_ONE_MINUS_MEAN_EXPSIN;
            return (1f - choppiness) * sinTheta - choppiness * qPrime;
        }

        // -----------------------------------------------------------------------------
        // The wave-field evaluators.
        // -----------------------------------------------------------------------------

        /// <summary>
        /// Analytic wave height at world XZ (metres relative to the sea datum), with the
        /// same inputs and wave enumeration as EvaluateWaveField. It runs the same loop
        /// without accumulating slope and velocity, and its result is bit-for-bit the
        /// height EvaluateWaveField writes for the same inputs (both use the same sanitised
        /// ladder, per-wave helpers and shape helper).
        /// </summary>
        /// <param name="xz">World-space XZ in metres (not camera-relative).</param>
        /// <param name="time">Seconds already scaled by oceanTimeScale (no extra time offset).</param>
        /// <param name="windDir">Wind vector in XZ; (0, 0) means heading 0 (angle 0 = +X, 90 = +Z).</param>
        /// <param name="windSpreadRad">Half-angle fan in radians; negative/NaN becomes 0.</param>
        /// <param name="minWavelength">Shortest wavelength, clamped to [0.5, 64] m.</param>
        /// <param name="maxWavelength">Longest wavelength, clamped to [8, 512] m; min/max swap if min &gt; max.</param>
        /// <param name="waveCount">Wave count, clamped 4..16.</param>
        /// <param name="waveHeight">Significant wave height (4 sigma); &lt;= 0, NaN or non-finite =&gt; exactly 0.</param>
        /// <param name="choppiness">Cosine (0) to exp-sine (1) blend, clamped 0..1 with NaN =&gt; 0.</param>
        /// <param name="seed">Ocean seed; enters only through the integer hash.</param>
        public static float EvaluateWaveHeight(float2 xz, float time, float2 windDir, float windSpreadRad,
            float minWavelength, float maxWavelength, int waveCount,
            float waveHeight, float choppiness, int seed)
        {
            if (!(waveHeight > 0f) || !(waveHeight < WAVE_SANITY_LIMIT)) return 0f;

            float c = choppiness;
            if (!(c >= 0f)) c = 0f;
            if (c > 1f) c = 1f;

            float windAngle = WindAngleFromDir(windDir);
            float spread = SanitizeSpread(windSpreadRad);

            int n = SanitizeWaveCount(waveCount);
            float lo;
            float hi;
            SanitizeWavelengths(minWavelength, maxWavelength, out lo, out hi);
            float ratio = math.pow(lo / hi, 1f / (float)(n - 1));
            float sumW2 = WaveWeightSquareSum(hi, ratio, n);
            float normaliser = math.sqrt(8f * sumW2);

            float px = SanitizeFinite(xz.x);
            float pz = SanitizeFinite(xz.y);
            float t = SanitizeFinite(time);

            float height = 0f;
            float lambda = hi;
            for (int i = 0; i < n; i++)
            {
                float w = lambda / hi;
                float a = waveHeight * w / normaliser;
                float k = WAVE_TWO_PI / lambda;
                float omega = math.sqrt(WAVE_GRAVITY * k);
                float angle = WaveDirectionAngle(i, windAngle, spread, n, seed);
                float dx = math.cos(angle);
                float dz = math.sin(angle);
                float phase = WavePhase(i, seed);
                float theta = k * (dx * px + dz * pz) - omega * t + phase;

                float s = math.sin(theta);
                float co = math.cos(theta);
                float e = math.exp(s - 1f);
                float shape = WaveShape(s, co, e, c);
                height += a * shape;

                lambda *= ratio;
            }
            return height;
        }

        /// <summary>
        /// Full analytic evaluation at world XZ: height (metres relative to the sea datum),
        /// slope = (d h/dx, d h/dz) and verticalVelocity = d h/dt (m/s, the Eulerian surface
        /// speed, not an orbital particle velocity). All three come from the same theta per
        /// wave; the slope is analytic and never finite-differenced. The normal is always
        /// rebuilt by the consumer as normalize(-slope.x, 1, -slope.y).
        /// </summary>
        /// <remarks>
        /// Same argument list and guard policy as EvaluateWaveHeight; height is bit-for-bit
        /// equal to EvaluateWaveHeight for the same inputs. waveHeight &lt;= 0 or NaN writes
        /// height = 0, slope = (0, 0), verticalVelocity = 0 exactly and returns.
        /// </remarks>
        public static void EvaluateWaveField(float2 xz, float time, float2 windDir, float windSpreadRad,
            float minWavelength, float maxWavelength, int waveCount,
            float waveHeight, float choppiness, int seed,
            out float height, out float2 slope, out float verticalVelocity)
        {
            height = 0f;
            slope = new float2(0f, 0f);
            verticalVelocity = 0f;

            if (!(waveHeight > 0f) || !(waveHeight < WAVE_SANITY_LIMIT)) return;

            float c = choppiness;
            if (!(c >= 0f)) c = 0f;
            if (c > 1f) c = 1f;

            float windAngle = WindAngleFromDir(windDir);
            float spread = SanitizeSpread(windSpreadRad);

            int n = SanitizeWaveCount(waveCount);
            float lo;
            float hi;
            SanitizeWavelengths(minWavelength, maxWavelength, out lo, out hi);
            float ratio = math.pow(lo / hi, 1f / (float)(n - 1));
            float sumW2 = WaveWeightSquareSum(hi, ratio, n);
            float normaliser = math.sqrt(8f * sumW2);

            float px = SanitizeFinite(xz.x);
            float pz = SanitizeFinite(xz.y);
            float t = SanitizeFinite(time);

            float lambda = hi;
            for (int i = 0; i < n; i++)
            {
                float w = lambda / hi;
                float a = waveHeight * w / normaliser;
                float k = WAVE_TWO_PI / lambda;
                float omega = math.sqrt(WAVE_GRAVITY * k);
                float angle = WaveDirectionAngle(i, windAngle, spread, n, seed);
                float dx = math.cos(angle);
                float dz = math.sin(angle);
                float phase = WavePhase(i, seed);
                float theta = k * (dx * px + dz * pz) - omega * t + phase;

                float s = math.sin(theta);
                float co = math.cos(theta);
                float e = math.exp(s - 1f);
                float shape = WaveShape(s, co, e, c);
                float dshape = WaveShapeDerivative(s, co, e, c);
                float dtime = WaveTimeDerivative(s, co, e, c);

                height += a * shape;
                slope.x += a * k * dx * dshape;
                slope.y += a * k * dz * dshape;
                verticalVelocity += a * omega * dtime;

                lambda *= ratio;
            }
        }

        // =============================================================================
        // Water optics: the shared absorption + scattering helper set.
        //
        // Pure and texture-free. Extinction c = a + b (1/m); transmittance is exp(-c * path);
        // inscatter is (1 - T) * deep * lightTerm; the surface body adds T * bottomStandIn.
        // pathM is the ray path length, never the vertical water column.
        // =============================================================================

        /// <summary>
        /// Extinction coefficient c = a + b (1/m), floored per channel at 1e-5 so the
        /// transmittance exponential stays well-conditioned.
        /// </summary>
        public static float3 OceanWaterExtinction(float3 absorption, float3 scattering)
        {
            float3 c = absorption + scattering;
            return math.max(c, new float3(1e-5f));
        }

        /// <summary>
        /// Beer-Lambert transmittance exp(-extinction * max(pathM, 0)) per channel: the
        /// fraction of light that survives a water path of pathM metres.
        /// </summary>
        public static float3 OceanWaterTransmittance(float3 extinction, float pathM)
        {
            return math.exp(-extinction * math.max(pathM, 0f));
        }

        /// <summary>
        /// The surface body: inscatter plus the transmitted bottom stand-in,
        /// (1 - T) * deepColor * lightTerm + T * bottomStandIn.
        /// </summary>
        public static float3 OceanWaterBody(float3 extinction, float3 deepColor, float3 lightTerm,
                                            float3 bottomStandIn, float pathM)
        {
            float3 T = OceanWaterTransmittance(extinction, pathM);
            return (new float3(1f) - T) * deepColor * lightTerm + T * bottomStandIn;
        }

        /// <summary>
        /// Water illumination factor: sunColour * saturate(sunDir.y) + skyUpRadiance /
        /// max(sunIntensity, 1e-3). sunDir points toward the sun; O(1) at clear midday.
        /// </summary>
        public static float3 OceanWaterLightTerm(float3 sunColour, float sunIntensity, float3 sunDir,
                                                 float3 skyUpRadiance)
        {
            return sunColour * math.saturate(sunDir.y) + skyUpRadiance / math.max(sunIntensity, 1e-3f);
        }

        /// <summary>
        /// Optically deep-water in-scatter colour driven by the water's inherent optical
        /// properties. The spectral shape is the Morel &amp; Prieur (1977) deep-water
        /// irradiance-reflectance approximation R_inf = 0.33 * b_b / (a + b_b), with a
        /// molecular backscattering fraction of 0.5 (b_b = 0.5 * scattering).
        /// <para>
        /// Absolute reflectance is far too dark for this renderer's exposure: the old
        /// calibrated WaterTest3 in-scatter colour (0.12, 0.30, 0.55) is roughly 4-22x the
        /// strict reflectance, because the engine's <c>deepColor</c> multiplies the light
        /// term as in-scatter radiance rather than being a measured water-leaving albedo.
        /// The result is therefore normalised to that calibrated baseline at the reference
        /// IOPs. The reference is the current default golden water (absorption
        /// 0.30/0.070/0.020, scattering 0.010/0.014/0.018), so defaults reproduce the
        /// calibrated art anchor exactly; changing absorption or scattering then changes
        /// the art colour from that calibration point. The F5 physical body ignores this
        /// anchor and uses R_inf directly.
        /// </para>
        /// </summary>
        public static float3 OceanDeepScatterFromIops(float3 absorption, float3 scattering)
        {
            float3 raw = RawDeepReflectance(absorption, scattering);
            float3 reference = RawDeepReflectance(
                new float3(0.30f, 0.070f, 0.020f),
                new float3(0.010f, 0.014f, 0.018f));
            return new float3(0.12f, 0.30f, 0.55f) *
                (raw / math.max(reference, new float3(1e-6f)));
        }

        private static float3 RawDeepReflectance(float3 absorption, float3 scattering)
        {
            float3 a = math.max(absorption, new float3(0f));
            float3 bBack = 0.5f * math.max(scattering, new float3(0f));
            return 0.33f * bBack / math.max(a + bBack, new float3(1e-5f));
        }
    }
}
