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
    /// Helpers for the two spectral cascade multiplier curves on OceanSettings. The curve x
    /// axis is the normalized cascade index (0 = c0 long swell ... 1 = c5 micro detail); the
    /// y axis is a multiplier. An empty, null or cleared curve is the identity multiplier 1.0,
    /// not zero: that keeps old saves and a cleared editor curve looking unchanged.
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
