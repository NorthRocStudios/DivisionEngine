//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.MathUtilities;
using Math = System.Math;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// Helpers for the spectral cascade multiplier curves, the foam coverage remap curve and
    /// the SDF coastline wave-height curve on OceanSettings. For the multiplier curves the x
    /// axis is the normalized cascade index (0 = c0 long swell ... 1 = c5 micro detail) and
    /// the y axis is a multiplier; an empty, null or cleared curve is the identity multiplier
    /// 1.0, not zero. For the coverage remap, x is the raw coverage target (0..1) and y is
    /// the remapped coverage (0..1); an empty, null or cleared curve is the identity y = x,
    /// so old saves and cleared curves keep the direct mapping. For the coastline curve, x is
    /// the normalized SDF coast distance (0 at contact, 1 at the reach) and y is the wave
    /// height multiplier clamped to 0..1; an empty, null or cleared curve is the identity
    /// 1.0 (full wave height), not a flat sea.
    /// </summary>
    public static class OceanCurves
    {
        /// <summary>Tolerance used when deciding whether a curve is the constant-1 identity.</summary>
        public const float IdentityTolerance = 1e-3f;

        /// <summary>Number of samples used by <see cref="IsIdentity"/> and <see cref="Signature"/>.</summary>
        private const int SampleSteps = 32;

        /// <summary>Curve factory for a new multiplier curve: a flat y = 1 line.</summary>
        public static Curve DefaultMultiplierCurve() => Curve.Constant(0f, 1f, 1f);

        /// <summary>
        /// Curve factory for a new coverage remap curve. Low targets keep the direct mapping
        /// (0.12 -> 0.117, so sparse storm caps stay calibrated), while the upper range is
        /// lifted (0.5 -> 0.53, 0.75 -> 0.84) so dense crest foam arrives before the slider top.
        /// Piecewise-linear segments make the authored key values exact and easy to edit.
        /// </summary>
        public static Curve DefaultCoverageCurve()
        {
            Curve curve = new()
            {
                PreWrapMode = CurveWrapMode.Clamp,
                PostWrapMode = CurveWrapMode.Clamp,
            };
            curve.AddKey(new CurveKey(0f, 0f, 0.9714286f, 0.9714286f));
            curve.AddKey(new CurveKey(0.35f, 0.34f, 0.9714286f, 1.25f));
            curve.AddKey(new CurveKey(0.75f, 0.84f, 1.25f, 0.64f));
            curve.AddKey(new CurveKey(1f, 1f, 0.64f, 0f));
            return curve;
        }

        /// <summary>
        /// Coverage remap adopted from the user's TestWater9 world (the default water look).
        /// Sparse targets lift early (0.1375 -> 0.593) and the mid/upper range arrives sooner
        /// (0.584 -> 0.814, 0.75 -> ~0.888); keys mirror the saved world curve exactly.
        /// </summary>
        public static Curve TestWater9CoverageCurve()
        {
            Curve curve = new()
            {
                PreWrapMode = CurveWrapMode.Clamp,
                PostWrapMode = CurveWrapMode.Clamp,
            };
            curve.AddKey(new CurveKey(0f, 0f, 0.971428573f, 0.971428573f));
            curve.AddKey(new CurveKey(0.137500018f, 0.592991531f, 0.971428573f, -1.07870078f));
            curve.AddKey(new CurveKey(0.584375024f, 0.813846231f, 11.1589756f, 0.639999986f));
            curve.AddKey(new CurveKey(1f, 1f, 0.639999986f, 0f));
            return curve;
        }

        /// <summary>
        /// Default SDF coastline wave-height response, tuned to real surf-zone references.
        /// x = normalized distance from the nearest SDF surface sampled at sea level (0 at
        /// contact, 1 at the reach); y = wave-height multiplier 0..1. The shape follows
        /// 0.18 + 0.82 * smoothstep(0,1,x): a low inner toe, the steepest height loss through
        /// the breaker zone (x=0.5 -> 0.59), and a soft outer shoulder back to full swell height
        /// (x=0.8 -> 0.92, x=1 -> 1). The 0.18 inner floor keeps some wave shape and breaking
        /// energy at the waterline; a true zero there left the inner surf looking like a dead
        /// calm sheet in the current foam/break model. Set the curve to 0 at x=0 if a fully flat
        /// waterline is wanted. c2 ripple and c3-c5 micro-detail weights are retained separately
        /// in the shader so sheltered water does not become a mirror. Exact key values:
        /// (0, .18), (.15, .229815), (.35, .411035), (.55, .651295), (.75, .871875), (.90, .97704), (1, 1).
        /// </summary>
        public static Curve DefaultCoastWaveCurve()
        {
            Curve curve = new()
            {
                PreWrapMode = CurveWrapMode.Clamp,
                PostWrapMode = CurveWrapMode.Clamp,
            };
            // Cubic Hermite keys sampled from 0.18 + 0.82 * smoothstep(0,1,t): value
            // 0.18 + 0.82*(3t^2 - 2t^3), slope 0.82*6t(1-t). Flat endpoint tangents keep the
            // inner floor and the full-height endpoint exact.
            curve.AddKey(new CurveKey(0f, 0.18f, 0f, 0f));
            curve.AddKey(new CurveKey(0.15f, 0.229815f, 0.6273f, 0.6273f));
            curve.AddKey(new CurveKey(0.35f, 0.411035f, 1.1193f, 1.1193f));
            curve.AddKey(new CurveKey(0.55f, 0.651295f, 1.2177f, 1.2177f));
            curve.AddKey(new CurveKey(0.75f, 0.871875f, 0.9225f, 0.9225f));
            curve.AddKey(new CurveKey(0.90f, 0.97704f, 0.4428f, 0.4428f));
            curve.AddKey(new CurveKey(1f, 1f, 0f, 0f));
            return curve;
        }

        /// <summary>
        /// Evaluates the foam coverage remap curve and clamps the result to 0..1. A null,
        /// empty or non-finite curve is the identity y = x; non-finite samples fall back to
        /// the raw target so a malformed curve cannot remove or explode foam.
        /// </summary>
        public static float EvaluateCoverage(Curve? curve, float target)
        {
            float t = float.IsFinite(target) ? Math.Clamp(target, 0f, 1f) : 0f;
            if (curve is null || curve.Length == 0) return t;
            float value = curve.Evaluate(t);
            return float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : t;
        }

        /// <summary>True when a coverage remap curve is empty or evaluates to y = x across 0..1.</summary>
        public static bool IsCoverageIdentity(Curve? curve)
        {
            if (curve is null || curve.Length == 0) return true;
            for (int i = 0; i <= SampleSteps; i++)
            {
                float x = i / (float)SampleSteps;
                if (MathF.Abs(EvaluateCoverage(curve, x) - x) > IdentityTolerance) return false;
            }
            return true;
        }

        /// <summary>Deterministic sampled signature of the coverage remap for cache invalidation.</summary>
        public static int CoverageSignature(Curve? curve)
        {
            uint hash = 2166136261u;
            if (curve is not null && curve.Length > 0)
            {
                for (int i = 0; i <= SampleSteps; i++)
                {
                    float x = i / (float)SampleSteps;
                    uint bits = BitConverter.SingleToUInt32Bits(EvaluateCoverage(curve, x));
                    hash ^= bits;
                    hash *= 16777619u;
                }
            }
            return unchecked((int)hash);
        }

        /// <summary>
        /// Evaluates the SDF coastline wave-height curve at a normalized distance 0..1 and
        /// clamps the result to 0..1. The result is a multiplier on wave height (and the
        /// matching displacement/slopes/fold), so 1 = untouched open-sea height and 0 = flat.
        /// A null, empty or non-finite curve is the identity 1.0, and malformed samples fall
        /// back to 1.0 so a bad curve can never blow up or erase the whole sea. The shader
        /// reads the same curve through a 256-sample LUT.
        /// </summary>
        public static float EvaluateCoastWaveFactor(Curve? curve, float x)
        {
            if (curve is null || curve.Length == 0) return 1f;
            float t = float.IsFinite(x) ? Math.Clamp(x, 0f, 1f) : 0f;
            float value = curve.Evaluate(t);
            return float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 1f;
        }

        /// <summary>True when a coastline curve is empty or evaluates to the identity 1.0 across 0..1.</summary>
        public static bool IsCoastWaveIdentity(Curve? curve)
        {
            if (curve is null || curve.Length == 0) return true;
            for (int i = 0; i <= SampleSteps; i++)
            {
                float x = i / (float)SampleSteps;
                if (MathF.Abs(EvaluateCoastWaveFactor(curve, x) - 1f) > IdentityTolerance) return false;
            }
            return true;
        }

        /// <summary>Deterministic sampled signature of the coastline curve for LUT cache invalidation.</summary>
        public static int CoastWaveSignature(Curve? curve)
        {
            uint hash = 2166136261u;
            if (curve is not null && curve.Length > 0)
            {
                for (int i = 0; i <= SampleSteps; i++)
                {
                    float x = i / (float)SampleSteps;
                    uint bits = BitConverter.SingleToUInt32Bits(EvaluateCoastWaveFactor(curve, x));
                    hash ^= bits;
                    hash *= 16777619u;
                }
            }
            return unchecked((int)hash);
        }

        /// <summary>
        /// Evaluates a multiplier curve at a normalized cascade position. Null, empty and
        /// non-finite curves/values are the identity 1.0; the caller clamps for its own domain
        /// (amplitude 0..4, wavelength 0.25..4).
        /// </summary>
        /// <param name="curve">Authored multiplier curve, may be null.</param>
        /// <param name="x">Normalized cascade position, 0 = c0, 1 = c5.</param>
        public static float EvaluateFactor(Curve? curve, float x)
        {
            if (curve is null || curve.Length == 0) return 1f;
            float t = float.IsFinite(x) ? Math.Clamp(x, 0f, 1f) : 0f;
            float value = curve.Evaluate(t);
            return float.IsFinite(value) ? value : 1f;
        }

        /// <summary>
        /// True when a curve has no keys or evaluates to the identity multiplier 1.0 across
        /// the normalized cascade range.
        /// </summary>
        /// <param name="curve">Authored multiplier curve, may be null.</param>
        public static bool IsIdentity(Curve? curve)
        {
            if (curve is null || curve.Length == 0) return true;
            for (int i = 0; i <= SampleSteps; i++)
            {
                float x = i / (float)SampleSteps;
                if (MathF.Abs(EvaluateFactor(curve, x) - 1f) > IdentityTolerance) return false;
            }
            return true;
        }

        /// <summary>
        /// Deterministic signature of the sampled multiplier curve, for setup/FLIP cache
        /// invalidation. Empty, null and constant-1 curves share a signature because they have
        /// the same visual effect.
        /// </summary>
        /// <param name="curve">Authored multiplier curve, may be null.</param>
        public static int Signature(Curve? curve)
        {
            uint hash = 2166136261u;
            if (curve is not null && curve.Length > 0)
            {
                for (int i = 0; i <= SampleSteps; i++)
                {
                    float x = i / (float)SampleSteps;
                    uint bits = BitConverter.SingleToUInt32Bits(EvaluateFactor(curve, x));
                    hash ^= bits;
                    hash *= 16777619u;
                }
            }
            return unchecked((int)hash);
        }
    }
}
