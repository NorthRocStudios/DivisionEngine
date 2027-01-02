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
    /// Helpers for the spectral cascade multiplier curves and the foam coverage remap curve
    /// on OceanSettings. For the multiplier curves the x axis is the normalized cascade index
    /// (0 = c0 long swell ... 1 = c5 micro detail) and the y axis is a multiplier; an empty,
    /// null or cleared curve is the identity multiplier 1.0, not zero. For the coverage
    /// remap, x is the raw coverage target (0..1) and y is the remapped coverage (0..1); an
    /// empty, null or cleared curve is the identity y = x, so old saves and cleared curves
    /// keep the direct mapping.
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
