//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.AntiAliasing
{
    /// <summary>
    /// Subpixel camera jitter for temporal anti-aliasing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// TAA turns one sample per pixel into many by shifting the primary ray a fraction of
    /// a pixel every frame and accumulating the results. The offsets come from a Halton
    /// (2,3) sequence, the standard choice since "High-Quality Temporal Supersampling"
    /// (Karis, SIGGRAPH 2014) and the temporal AA in Unreal Engine: the two bases are
    /// coprime, so the sequence fills the pixel footprint evenly instead of collapsing
    /// onto a line the way a single-base sequence does.
    /// </para>
    /// <para>
    /// The sequence is wrapped at eight samples. That is what Unreal and most shipped TAA
    /// implementations do: it keeps the per-pixel phase set small (so a static camera
    /// converges within a handful of frames) and, because every phase is revisited
    /// indefinitely, it never leaves a slowly rotating pattern on screen. A longer
    /// sequence keeps improving a frozen frame but takes proportionally longer to settle.
    /// </para>
    /// <para>
    /// Offsets are in pixels, in the [-0.5, 0.5) range, and are applied to the pixel
    /// centre before the ray is generated. The resolve shader needs the same offset to
    /// reconstruct the world position a pixel sampled and to undo the previous frame's
    /// offset when it looks up history.
    /// </para>
    /// </remarks>
    public static class TaaJitter
    {
        /// <summary>Number of jitter phases the sequence wraps at.</summary>
        public const int SequenceLength = 8;

        /// <summary>
        /// The subpixel offset, in pixels, for one frame of the sequence.
        /// </summary>
        /// <param name="frameIndex">Frame counter; only its value modulo the sequence length matters.</param>
        /// <param name="scale">Jitter amplitude as a fraction of a pixel; 0 returns no offset.</param>
        /// <returns>An offset in [-0.5, 0.5) pixels on each axis.</returns>
        public static float2 Compute(int frameIndex, float scale)
        {
            if (scale <= 0f) return float2.zero;

            int phase = frameIndex % SequenceLength;
            if (phase < 0) phase += SequenceLength;

            // Halton indexes from 1: index 0 is the origin, which would make the first
            // frame of every sequence a duplicate of the un-jittered image.
            int index = phase + 1;
            float x = Halton(index, 2) - 0.5f;
            float y = Halton(index, 3) - 0.5f;
            float amplitude = math.clamp(scale, 0f, 1f);
            return new float2(x * amplitude, y * amplitude);
        }

        /// <summary>
        /// The radical inverse of <paramref name="index"/> in <paramref name="radix"/>:
        /// the value in [0, 1) whose base-<paramref name="radix"/> digits are those of the
        /// index in reverse order.
        /// </summary>
        private static float Halton(int index, int radix)
        {
            float result = 0f;
            float fraction = 1f;
            while (index > 0)
            {
                fraction /= radix;
                result += fraction * (index % radix);
                index /= radix;
            }

            return result;
        }
    }
}
