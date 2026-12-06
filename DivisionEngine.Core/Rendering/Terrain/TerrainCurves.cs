//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.MathLib;
using DivisionEngine.MathUtilities;

namespace DivisionEngine.Rendering.Terrain
{
    /// <summary>
    /// Bakes authored <see cref="Curve"/> remaps into the fixed lookup tables the shaders
    /// sample (see <see cref="TerrainRendering.CurveLut"/>).
    /// </summary>
    /// <remarks>
    /// Both height curves take a normalized 0..1 height and return a normalized 0..1 height,
    /// so a curve can bias a terrain towards its valleys or peaks, flatten it, or push grass
    /// heights towards tall or short patches. An empty curve (or one that is the straight
    /// 0..1 ramp) is the identity: the baked table is disabled, which costs the shaders
    /// nothing and keeps existing scenes bit-identical.
    /// </remarks>
    public static class TerrainCurves
    {
        /// <summary>
        /// Samples in a baked curve table. Matches <see cref="TerrainRendering.CurveSampleCount"/>.
        /// </summary>
        public const int SampleCount = TerrainRendering.CurveSampleCount;

        /// <summary>
        /// True when a curve maps every normalized input to itself (or is empty), i.e. when
        /// baking it would do nothing.
        /// </summary>
        /// <param name="curve">Curve to test, may be null</param>
        public static bool IsIdentity(Curve? curve)
        {
            if (curve == null || curve.Length == 0) return true;

            for (int i = 0; i <= 32; i++)
            {
                float t = i / 32f;
                if (System.MathF.Abs(curve.Evaluate(t) - t) > 1e-3f) return false;
            }
            return true;
        }

        /// <summary>
        /// Bakes a normalized height curve into four float4 lookup tables.
        /// </summary>
        /// <param name="curve">Authored curve, may be null for the identity</param>
        /// <param name="c0">Table samples 0-3</param>
        /// <param name="c1">Table samples 4-7</param>
        /// <param name="c2">Table samples 8-11</param>
        /// <param name="c3">Table samples 12-15</param>
        /// <param name="enabled">1 when the table is not the identity, 0 otherwise</param>
        public static void Bake(Curve? curve, out float4 c0, out float4 c1, out float4 c2,
            out float4 c3, out int enabled)
        {
            if (IsIdentity(curve))
            {
                // The identity ramp is still baked so a caller that ignores `enabled` reads
                // y = x instead of zeroes.
                enabled = 0;
                float last = SampleCount - 1;
                c0 = new float4(0f / last, 1f / last, 2f / last, 3f / last);
                c1 = new float4(4f / last, 5f / last, 6f / last, 7f / last);
                c2 = new float4(8f / last, 9f / last, 10f / last, 11f / last);
                c3 = new float4(12f / last, 13f / last, 14f / last, 1f);
                return;
            }

            enabled = 1;
            float[] samples = new float[SampleCount];
            for (int i = 0; i < SampleCount; i++)
            {
                float t = i / (float)(SampleCount - 1);
                samples[i] = math.clamp(curve!.Evaluate(t), 0f, 1f);
            }

            c0 = new float4(samples[0], samples[1], samples[2], samples[3]);
            c1 = new float4(samples[4], samples[5], samples[6], samples[7]);
            c2 = new float4(samples[8], samples[9], samples[10], samples[11]);
            c3 = new float4(samples[12], samples[13], samples[14], samples[15]);
        }

        /// <summary>
        /// A stable signature of a baked curve, used to notice that an authored curve changed
        /// (which must rebake a terrain's heightmap).
        /// </summary>
        /// <param name="curve">Authored curve, may be null</param>
        public static int Signature(Curve? curve)
        {
            Bake(curve, out float4 c0, out float4 c1, out float4 c2, out float4 c3, out int enabled);
            var hash = new System.HashCode();
            hash.Add(enabled);
            Hash4(ref hash, c0);
            Hash4(ref hash, c1);
            Hash4(ref hash, c2);
            Hash4(ref hash, c3);
            return hash.ToHashCode();
        }

        private static void Hash4(ref System.HashCode hash, float4 value)
        {
            hash.Add(value.x);
            hash.Add(value.y);
            hash.Add(value.z);
            hash.Add(value.w);
        }

        /// <summary>
        /// Builds a simple power curve (y = x^power) as a set of keys. Used by the CLI tools to
        /// exercise the curves without an editor.
        /// </summary>
        /// <param name="power">Exponent: below 1 lifts the middle of the range, above 1 drops it</param>
        public static Curve Power(float power)
        {
            const int steps = 8;
            CurveKey[] keys = new CurveKey[steps + 1];
            for (int i = 0; i <= steps; i++)
            {
                float t = i / (float)steps;
                keys[i] = new CurveKey(t, math.pow(t, math.max(power, 0.01f)));
            }
            return new Curve(keys);
        }

        /// <summary>
        /// Builds a constant curve that maps the whole range to one value (a flattening remap).
        /// </summary>
        /// <param name="value">Value every input maps to</param>
        public static Curve Constant(float value) => Curve.Constant(0f, 1f, math.saturate(value));
    }
}
