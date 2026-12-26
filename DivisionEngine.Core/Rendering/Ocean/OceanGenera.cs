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
    /// One shared, texture-free implementation of the wind-driven Gerstner swell field
    /// (ocean handoff 02). CPU queries and the surface shader call this same source, so
    /// the analytic height, slope and vertical velocity cannot drift apart.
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
    /// Guard policy (lead): waveCount is clamped to 4..16; min/max wavelength are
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
        // Frozen constants (doc 02 section 4.2).
        // -----------------------------------------------------------------------------

        /// <summary>Gravity in m/s^2. Deep-water dispersion only in 02 (no finite-depth term).</summary>
        public const float WAVE_GRAVITY = 9.81f;

        /// <summary>2 pi, as the frozen float literal of doc 02 section 4.2.</summary>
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

        /// <summary>Salt for the first triangular-spread direction hash (doc 02 section 4.4).</summary>
        public const uint SALT_DIR_A = 0x1B873593u;

        /// <summary>Salt for the second triangular-spread direction hash (doc 02 section 4.4).</summary>
        public const uint SALT_DIR_B = 0xCC9E2D51u;

        /// <summary>Salt for the phase hash (doc 02 section 4.4).</summary>
        public const uint SALT_PHASE = 0x27D4EB2Fu;

        // -----------------------------------------------------------------------------
        // Guard bounds (lead policy). These are the ranges the 02 settings fields offer;
        // OceanGenera repeats the clamp so the field is safe for any caller.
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
        // Integer hash (doc 02 section 4.4): HashUInt/Random01 are the CloudNoiseShader
        // recipe, not a sin hash, so CPU and GPU agree in the low bits. Public so 05/07/31
        // can reuse exactly the same hash and salts.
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
        // Wavelength / amplitude / dispersion / direction / phase helpers (doc 02 sections
        // 4.3-4.4). They are public so 31 can build double-precision anchors and 05 can
        // reuse the hash convention; the evaluators call the same code.
        // -----------------------------------------------------------------------------

        /// <summary>
        /// Wavelength of wave i (i clamped to 0..N-1), metres: lambda_i = lambdaMax * r^i
        /// with r = pow(lambdaMin / lambdaMax, 1 / (N - 1)) computed once. The ladder is
        /// walked by repeated multiplication by r, exactly as the two-loop evaluator does.
        /// </summary>
        public static float WaveWavelength(int i, float minWavelength, float maxWavelength, int waveCount)
        {
            int n = SanitizeWaveCount(waveCount);
            // DivisionTranslator workaround: its out-argument hoisting map is cleared when a helper
            // body is translated on demand inside the argument list, which emitted blank arguments for
            // inline "out float lo" declarations. Predeclared locals keep the same signature and maths.
            float lo;
            float hi;
            SanitizeWavelengths(minWavelength, maxWavelength, out lo, out hi);
            int index = ClampWaveIndex(i, n);
            float ratio = math.pow(lo / hi, 1f / (float)(n - 1));

            float lambda = hi;
            for (int j = 0; j < index; j++)
            {
                lambda *= ratio;
            }
            return lambda;
        }

        /// <summary>
        /// Amplitude of wave i, metres: waveHeight * w_i / sqrt(8 * sum w_j^2) with
        /// w_i = lambda_i / lambdaMax (so 4 sigma = waveHeight). Same sanitised ladder and
        /// same float expression as EvaluateWaveField's per-wave term. A waveHeight that
        /// is zero, negative, NaN or non-finite gives exactly 0.
        /// </summary>
        public static float WaveAmplitude(int i, float minWavelength, float maxWavelength, int waveCount, float waveHeight)
        {
            if (!(waveHeight > 0f) || !(waveHeight < WAVE_SANITY_LIMIT)) return 0f;

            int n = SanitizeWaveCount(waveCount);
            float lo;
            float hi;
            SanitizeWavelengths(minWavelength, maxWavelength, out lo, out hi);
            int index = ClampWaveIndex(i, n);
            float ratio = math.pow(lo / hi, 1f / (float)(n - 1));
            float sumW2 = WaveWeightSquareSum(hi, ratio, n);

            float lambda = hi;
            for (int j = 0; j < index; j++)
            {
                lambda *= ratio;
            }
            float w = lambda / hi;
            return waveHeight * w / math.sqrt(8f * sumW2);
        }

        /// <summary>
        /// Deep-water angular frequency of wave i, rad/s: k = 2 pi / lambda, omega = sqrt(g k).
        /// No finite-depth tanh term in 02 (that is doc 22).
        /// </summary>
        public static float WaveOmega(int i, float minWavelength, float maxWavelength, int waveCount)
        {
            float lambda = WaveWavelength(i, minWavelength, maxWavelength, waveCount);
            float k = WAVE_TWO_PI / lambda;
            return math.sqrt(WAVE_GRAVITY * k);
        }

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
        // The frozen evaluators (doc 02 section 4.5).
        // -----------------------------------------------------------------------------

        /// <summary>
        /// Analytic wave height at world XZ (metres relative to the sea datum), same inputs
        /// and same wave enumeration as EvaluateWaveField. This is the height 03 calls
        /// inside its trace: it runs the same loop without accumulating slope and velocity,
        /// and its result is bit-for-bit the height EvaluateWaveField writes for the same
        /// inputs (both use the same sanitised ladder, per-wave helpers and shape helper).
        /// </summary>
        /// <param name="xz">World-space XZ in metres (not camera-relative; 02 does no rebasing).</param>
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

        /// <summary>
        /// Writes the worst-case crest bound sum A_i (metres) for the same sanitised ladder
        /// the evaluators use. With defaults this is 1.14 m for Hs = 1.2 m and stays at or
        /// below 1.414 * waveHeight for N &lt;= 16; 03 uses it to bracket its trace. It is not
        /// Hs: individual crests can reach the sum of amplitudes. A flat field (waveHeight
        /// &lt;= 0, NaN or non-finite) writes bound = 0 exactly.
        /// </summary>
        public static void EvaluateWaveAmplitudeBound(float minWavelength, float maxWavelength,
            int waveCount, float waveHeight, out float bound)
        {
            bound = 0f;
            if (!(waveHeight > 0f) || !(waveHeight < WAVE_SANITY_LIMIT)) return;

            int n = SanitizeWaveCount(waveCount);
            float lo;
            float hi;
            SanitizeWavelengths(minWavelength, maxWavelength, out lo, out hi);
            float ratio = math.pow(lo / hi, 1f / (float)(n - 1));
            float sumW2 = WaveWeightSquareSum(hi, ratio, n);
            float normaliser = math.sqrt(8f * sumW2);

            float sum = 0f;
            float lambda = hi;
            for (int i = 0; i < n; i++)
            {
                float w = lambda / hi;
                sum += waveHeight * w / normaliser;
                lambda *= ratio;
            }
            bound = sum;
        }

        /// <summary>
        /// Unit surface normal from the analytic height slope (d h/dx, d h/dz):
        /// normalize(-slope.x, 1, -slope.y). The slope is never normalised here;
        /// callers keep the raw float2 for detail composition. A zero slope maps to (0, 1, 0).
        /// </summary>
        public static float3 NormalFromSlope(float2 slope)
        {
            return math.normalize(new float3(-slope.x, 1f, -slope.y));
        }

        // -----------------------------------------------------------------------------
        // Doc 04: Fresnel, sky reflection and the single GGX sun highlight. Constants
        // are frozen by handoff 04 section 4.2-4.4; the 04 seam is ShadeWaterSurface
        // plus the SunHighlight call site in OceanSurfaceShader.Execute.
        // -----------------------------------------------------------------------------

        /// <summary>Schlick F0 for water: n ~ 1.333 gives 0.0204 exact; 0.02 is the constant.</summary>
        public const float WaterF0 = 0.02f;

        /// <summary>Schlick exponent; the shipped Fresnel is F0 + (1-F0)(1-cos)^5, never capped.</summary>
        public const float FresnelPower = 5f;

        /// <summary>GGX alpha for the 04 sun glint (not perceptual roughness; doc 16 replaces this).</summary>
        public const float SunGlintAlpha04 = 0.05f;

        /// <summary>Same sky-view calibration the SDF uses (SDFShader3D.AtmosphereSkyCalibration).</summary>
        public const float SkyViewCalibration = 0.12f;

        /// <summary>
        /// Unpolarised dielectric Schlick Fresnel for water: F0 + (1 - F0)(1 - cos)^5.
        /// Call with cos = saturate(dot(N, V)) for the mirror term and saturate(dot(V, H))
        /// for the microfacet term. The result is never capped at 0.5 (that is the
        /// Ms2SD1 look hack) and never negative; NaN saturates to 0.
        /// </summary>
        public static float FresnelWater(float cosTheta)
        {
            float c = math.saturate(cosTheta);
            float m = 1f - c;
            float m2 = m * m;
            return WaterF0 + (1f - WaterF0) * m2 * m2 * m;
        }

        /// <summary>
        /// Mirror reflection direction for a camera ray (camera -> surface) and a unit
        /// world normal: R = normalize(rayDir - 2 dot(rayDir, N) N). R.y is clamped to
        /// 0.001 so the sky-view LUT is never sampled below its horizon rows.
        /// </summary>
        public static float3 ReflectionDirection(float3 rayDir, float3 normal)
        {
            float3 r = math.normalize(rayDir - 2f * math.dot(rayDir, normal) * normal);
            r.y = math.max(r.y, 0.001f);
            return math.normalize(r);
        }

        /// <summary>
        /// The one 04 sun-specular term: a single GGX (Trowbridge-Reitz) NDF with a
        /// height-correlated Smith visibility and the shared Fresnel helper evaluated
        /// at V.H (not N.V). sunDir points TOWARD the sun; viewDir = -rayDir.
        /// No shadow, roughness variation or path widening (doc 16 replaces this call).
        /// </summary>
        public static float3 SunHighlight(float3 normal, float3 viewDir, float3 sunDir,
            float3 sunColor, float sunIntensity, float gain)
        {
            float3 hv = math.normalize(viewDir + sunDir);
            float noH = math.saturate(math.dot(normal, hv));
            float noL = math.saturate(math.dot(normal, sunDir));
            float noV = math.saturate(math.dot(normal, viewDir));
            if (noL <= 0f) return new float3(0f);
            float a2 = SunGlintAlpha04 * SunGlintAlpha04;
            float dn = noH * noH * (a2 - 1f) + 1f;
            float d = a2 / (3.14159265f * dn * dn);
            float vis = 0.5f / (noL * math.sqrt(noV * noV * (1f - a2) + a2)
                              + noV * math.sqrt(noL * noL * (1f - a2) + a2) + 1e-5f);
            float f = FresnelWater(math.saturate(math.dot(viewDir, hv)));
            return sunColor * sunIntensity * (d * vis * f * noL) * gain;
        }

        /// <summary>
        /// The 04 water composite: lerp(body, skyReflection * gain, F) + sunHighlight,
        /// where F = FresnelWater(saturate(dot(N, V))). reflectionEnabled == 0 is the
        /// 03-neutral A/B switch: the sky term is gone and the result is body + glint
        /// (not (1 - F) body). fresnelOut always returns the Schlick weight for debug.
        /// This signature is the seam 05/06/10/11/13/16 extend: keep it. The body goes
        /// through ShadeWaterSurfaceBody so this 04 signature and its math are unchanged.
        /// </summary>
        public static float3 ShadeWaterSurface(float3 normal, float3 viewDir,
            float3 skyReflection, float3 deepColor, float3 sunHighlight,
            float reflectionGain, int reflectionEnabled,
            out float fresnelOut, out float3 reflectionOut)
        {
            return ShadeWaterSurfaceBody(normal, viewDir, skyReflection, deepColor, sunHighlight,
                reflectionGain, reflectionEnabled, out fresnelOut, out reflectionOut);
        }

        /// <summary>
        /// The 04 water composite with an arbitrary body: lerp(body, skyReflection * gain,
        /// F) + sunHighlight, where F = FresnelWater(saturate(dot(N, V))). 06/10/11 replace
        /// the body through this seam while the 04 signature above stays intact.
        /// reflectionEnabled == 0 is the same 03-neutral A/B switch: it returns
        /// body + sunHighlight (not (1 - F) body). fresnelOut always returns the Schlick
        /// weight and reflectionOut the scaled reflection for debug.
        /// </summary>
        public static float3 ShadeWaterSurfaceBody(float3 normal, float3 viewDir,
            float3 skyReflection, float3 body, float3 sunHighlight,
            float reflectionGain, int reflectionEnabled,
            out float fresnelOut, out float3 reflectionOut)
        {
            float f = FresnelWater(math.saturate(math.dot(normal, viewDir)));
            float3 refl = skyReflection * reflectionGain;
            fresnelOut = f;
            reflectionOut = refl;
            if (reflectionEnabled == 0)
                return body + sunHighlight;
            return math.lerp(body, refl, f) + sunHighlight;
        }

        // =============================================================================
        // Doc 05: detail normals and footprint LOD (shading only).
        //
        // Additive analytic detail slope band: 5 octaves by default, at most 8; wavelengths
        // 2.40, 1.32, .726, .399, .220 m at detailScale 1. Every octave (including 0) draws
        // its direction from the u_i triangular hash with 0.5 * the 02 wind spread. The
        // per-octave Gaussian footprint weight w_i splits the slope into coherent
        // detailSlope (w_i) and unresolved per-axis slope variance (1 - w_i) * 0.25 * s_i^2.
        // The band is a shading-normal overlay only: no height, no trace change, no textures.
        // Constants and formulas are frozen by handoff 05 sections 4.1-4.3 and 4.5.
        // =============================================================================

        /// <summary>Wavelength in metres of detail octave 0 at detailScale 1 (doc 05 section 4.1).</summary>
        public const float DETAIL_LAMBDA0 = 2.4f;

        /// <summary>Wavelength ratio between detail octaves: lambda_i = 2.4 * detailScale * 0.55^i.</summary>
        public const float DETAIL_LAMBDA_RATIO = 0.55f;

        /// <summary>Peak slope of detail octave 0 at effective detail strength 1 (dimensionless).</summary>
        public const float DETAIL_SLOPE0 = 0.11f;

        /// <summary>Per-octave peak-slope falloff: s_i = 0.11 * strength * 0.82^i.</summary>
        public const float DETAIL_SLOPE_FALLOFF = 0.82f;

        /// <summary>Gaussian footprint kernel width (same value as CloudGenera.LOD_SIGMA).</summary>
        public const float DETAIL_LOD_SIGMA = 0.70f;

        /// <summary>Detail wind spread is this fraction of 02's windSpreadRad, applied inside EvaluateDetail.</summary>
        public const float DETAIL_SPREAD_FACTOR = 0.5f;

        /// <summary>Upper clamp for detailOctaves (doc 30's High tier may raise the default to 8).</summary>
        public const int DETAIL_MAX_OCTAVES = 8;

        /// <summary>Salt for the first detail direction hash (doc 02's WaveHash convention).</summary>
        public const uint SALT_DETAIL_DIR_A = 0x165667B1u;

        /// <summary>Salt for the second detail direction hash.</summary>
        public const uint SALT_DETAIL_DIR_B = 0xD3A2646Cu;

        /// <summary>Salt for the detail phase hash.</summary>
        public const uint SALT_DETAIL_PHASE = 0xFD7046C5u;

        /// <summary>detailScale field/CLI lower bound, repeated as an evaluator guard (doc 05 section 4.6).</summary>
        private const float DETAIL_SCALE_MIN = 0.25f;

        /// <summary>detailScale field/CLI upper bound, repeated as an evaluator guard.</summary>
        private const float DETAIL_SCALE_MAX = 4f;

        /// <summary>DetailRoughness is a GGX alpha and is clamped to this value (doc 05 section 4.3).</summary>
        private const float DETAIL_ROUGHNESS_MAX = 0.6f;

        /// <summary>
        /// World size in metres of one pixel of the consuming pass at the water hit:
        /// 2 * rayDistanceM * camScreenDist / max(heightPx, 1). rayDistanceM is the hit ray
        /// length (not view-Z); camScreenDist is tan(fovY / 2) (not its reciprocal);
        /// heightPx is the full-resolution height that produced the uv (720 at 1280x720).
        /// Unlike CloudGenera.Footprint this is in metres, not km, and has no step floor.
        /// NaN or negative distance/screen distance clamp to 0 and NaN heightPx to 1;
        /// absurd magnitudes (above WAVE_SANITY_LIMIT) become 0 as in 02.
        /// </summary>
        public static float OceanFootprint(float rayDistanceM, float camScreenDist, float heightPx)
        {
            float distanceM = SanitizeFinite(rayDistanceM);
            float screenDist = SanitizeFinite(camScreenDist);
            if (!(distanceM > 0f)) distanceM = 0f;
            if (!(screenDist > 0f)) screenDist = 0f;
            float height = heightPx;
            if (!(height >= 1f)) height = 1f;
            return SanitizeFinite(2f * distanceM * screenDist / height);
        }

        /// <summary>
        /// Per-octave Gaussian footprint weight:
        /// exp(-(DETAIL_LOD_SIGMA * footprintM / wavelengthM)^2), 1 fully resolved and 0
        /// fully sub-pixel. A non-positive or non-finite wavelength returns 0; the footprint
        /// is finite-sanitised and clamped to 0 (so a NaN footprint becomes 0 m and weight 1).
        /// </summary>
        public static float DetailLodWeight(float wavelengthM, float footprintM)
        {
            float lambda = wavelengthM;
            if (!(lambda > 0f) || !(lambda < WAVE_SANITY_LIMIT)) return 0f;
            float foot = SanitizeFinite(footprintM);
            if (!(foot >= 0f)) foot = 0f;
            float x = DETAIL_LOD_SIGMA * foot / lambda;
            return math.exp(-x * x);
        }

        /// <summary>
        /// GGX alpha from the unresolved per-axis slope variance: clamp(sqrt(2 v), 0, 0.6).
        /// This is the doc 16 roughness contract: alphaAdd in quadrature with 16's baseline.
        /// Non-positive or NaN variance returns 0 exactly; the result is always 0..0.6.
        /// </summary>
        public static float DetailRoughness(float slopeVariance)
        {
            if (!(slopeVariance > 0f)) return 0f;
            float alpha = math.sqrt(2f * slopeVariance);
            if (alpha > DETAIL_ROUGHNESS_MAX) alpha = DETAIL_ROUGHNESS_MAX;
            return alpha;
        }

        /// <summary>
        /// Evaluates the shading-only detail band at world XZ (doc 05 sections 4.1-4.3).
        /// detailStrength is the EFFECTIVE strength (caller: oceanDetailStrength * oceanWaveScale).
        /// Writes the coherent detail slope and the unresolved per-axis slope variance
        /// (slope^2) for 16; never a height, a trace or a normal. Writes exact zeros when
        /// detailStrength is non-positive or NaN, or detailOctaves is non-positive; octaves
        /// are clamped to 0..DETAIL_MAX_OCTAVES and detailScale to 0.25..4. xz/time are
        /// finite-sanitised (absurd magnitude or NaN becomes 0) and a NaN footprint is
        /// finite-sanitised to 0 m. Every octave i (including 0) draws its direction from
        /// the u_i triangular hash with 0.5 * spread; there is no i == 0 downwind special case.
        /// </summary>
        public static void EvaluateDetail(float2 xz, float time, float2 windDir, float windSpreadRad,
            float detailScale, float detailStrength, int detailOctaves, int seed, float footprint,
            out float2 detailSlope, out float slopeVariance)
        {
            detailSlope = new float2(0f, 0f);
            slopeVariance = 0f;

            if (!(detailStrength > 0f) || !(detailStrength < WAVE_SANITY_LIMIT)) return;

            int n = detailOctaves;
            if (n < 0) n = 0;
            if (n > DETAIL_MAX_OCTAVES) n = DETAIL_MAX_OCTAVES;
            if (n == 0) return;

            float scale = detailScale;
            if (!(scale >= DETAIL_SCALE_MIN)) scale = DETAIL_SCALE_MIN;
            if (scale > DETAIL_SCALE_MAX) scale = DETAIL_SCALE_MAX;

            float px = SanitizeFinite(xz.x);
            float pz = SanitizeFinite(xz.y);
            float t = SanitizeFinite(time);
            float foot = SanitizeFinite(footprint);
            if (!(foot >= 0f)) foot = 0f;

            float windAngle = WindAngleFromDir(windDir);
            float spread = SanitizeSpread(windSpreadRad);

            float lambda = DETAIL_LAMBDA0 * scale;
            float peakSlope = DETAIL_SLOPE0 * detailStrength;

            for (int i = 0; i < n; i++)
            {
                float k = WAVE_TWO_PI / lambda;
                float omega = math.sqrt(WAVE_GRAVITY * k);

                float u = Random01(WaveHash(seed, i, SALT_DETAIL_DIR_A))
                    + Random01(WaveHash(seed, i, SALT_DETAIL_DIR_B)) - 1f;
                float angle = windAngle + spread * DETAIL_SPREAD_FACTOR * u;
                float dx = math.cos(angle);
                float dz = math.sin(angle);

                float phase = WAVE_TWO_PI * Random01(WaveHash(seed, i, SALT_DETAIL_PHASE));
                float theta = k * (dx * px + dz * pz) - omega * t + phase;
                float co = math.cos(theta);

                float w = DetailLodWeight(lambda, foot);
                detailSlope.x += w * peakSlope * dx * co;
                detailSlope.y += w * peakSlope * dz * co;
                slopeVariance += (1f - w) * 0.25f * peakSlope * peakSlope;

                lambda *= DETAIL_LAMBDA_RATIO;
                peakSlope *= DETAIL_SLOPE_FALLOFF;
            }
        }

        // =============================================================================
        // Doc 06: the shared shoreline depth field (frozen contract, section 4.1).
        //
        // All distances are ray lengths in metres from the camera: the same convention as
        // depthNormals.r * (farPlane - nearPlane) and 03's waterHitDistM. Never mix view-Z
        // in. 10/14/17 read the ray path; 06/22/23 read the column. Compute the pair once
        // after the hit via OceanWaterDepth and pass it through shading.
        // =============================================================================

        /// <summary>Ray-path clamp: no bottom inside this range means deep (400 m, doc 06 section 4.1).</summary>
        public const float OceanDepthPathMaxM = 400f;

        /// <summary>Water-column clamp: deep enough for depth masks (100 m, doc 06 section 4.1).</summary>
        public const float OceanDepthColumnMaxM = 100f;

        /// <summary>Water must be this much in front of the pre-water surface to adopt (0.02 m).</summary>
        public const float OceanShoreBiasM = 0.02f;

        /// <summary>
        /// Ray-path water depth in metres: clamp(preSceneDistM - waterHitDistM, 0, 400).
        /// A pre-water sky pixel (preIsSky == 1) has no bottom in front and reports
        /// OceanDepthPathMaxM. This is the Beer-Lambert path for 10/14/17, not a vertical depth.
        /// </summary>
        public static float OceanWaterDepthRay(float preSceneDistM, float waterHitDistM, int preIsSky)
        {
            if (preIsSky == 1) return OceanDepthPathMaxM;
            return math.clamp(preSceneDistM - waterHitDistM, 0f, OceanDepthPathMaxM);
        }

        /// <summary>
        /// Water-column depth in metres: min(depthRayM * saturate(-rayDirY), 100). The
        /// vertical drop is already applied, so never divide by |rayDir.y| again. A ray
        /// looking up at a wave face (rayDirY &gt;= 0) has column 0 and reads as waterline.
        /// </summary>
        public static float OceanWaterDepthColumn(float depthRayM, float rayDirY)
        {
            return math.min(depthRayM * math.saturate(-rayDirY), OceanDepthColumnMaxM);
        }

        /// <summary>
        /// Canonical one-call depth pair: depthRayM is the clamped ray path (the
        /// Beer-Lambert path) and depthColumnM is the vertical water column. Pre-water
        /// sky, or a raw path at or above OceanDepthPathMaxM, reports the maxima
        /// (400 m path, 100 m column). Compute once and pass the pair through shading.
        /// </summary>
        public static void OceanWaterDepth(
            float preSceneDistM, float waterHitDistM, float rayDirY, int preIsSky,
            out float depthRayM, out float depthColumnM)
        {
            depthRayM = OceanWaterDepthRay(preSceneDistM, waterHitDistM, preIsSky);
            float raw = preSceneDistM - waterHitDistM;
            if (preIsSky == 1 || raw >= OceanDepthPathMaxM)
                depthColumnM = OceanDepthColumnMaxM;
            else
                depthColumnM = OceanWaterDepthColumn(depthRayM, rayDirY);
        }

        // =============================================================================
        // Doc 10: OceanWaterOptics - the shared absorption + scattering helper set.
        //
        // Pure, texture-free and frozen by handoff 10 section 4.1 for 14 and 17. Extinction
        // c = a + b (1/m); transmittance is exp(-c * path); inscatter is (1 - T) * deep *
        // lightTerm; the surface body adds T * bottomStandIn. pathM is 06's depthRayM
        // (the ray path), never depthColumnM.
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
        /// In-scattered water body without the transmitted bottom: (1 - T) * deepColor *
        /// lightTerm. 17's underwater fog uses this directly.
        /// </summary>
        public static float3 OceanWaterInscatter(float3 extinction, float3 deepColor, float3 lightTerm, float pathM)
        {
            float3 T = OceanWaterTransmittance(extinction, pathM);
            return (new float3(1f) - T) * deepColor * lightTerm;
        }

        /// <summary>
        /// The 10 surface body: inscatter plus the transmitted bottom stand-in,
        /// (1 - T) * deepColor * lightTerm + T * bottomStandIn. 14 replaces
        /// bottomStandIn/pathM with its traced bottom radiance and in-water path.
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
    }
}
