//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Ported from the MIT-licensed SMAA reference implementation, Copyright (c) 2013
// Jorge Jimenez et al. See THIRD_PARTY_NOTICES.md.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.AntiAliasing
{
    /// <summary>
    /// SMAA pass 1: finds the luminance edges on the top and left boundaries of each
    /// pixel and writes them into the edge texture (R = west/left edge, G = north/top
    /// edge).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Implements the luma edge detection from "SMAA: Enhanced Subpixel Morphological
    /// Antialiasing" (Jimenez et al., 2012), including the local contrast adaptation
    /// that discards edges which are perceptually masked by a much stronger neighbour.
    /// Depth predication additionally lowers the threshold where the SDF depth buffer
    /// says geometry changes, which keeps the global threshold high enough to ignore
    /// texture detail without losing silhouette edges.
    /// </para>
    /// <para>
    /// The reference samples the colour texture with a clamp-addressed point sampler.
    /// DivisionCompute does not bind a sampler, so every tap here is an explicit
    /// clamped <c>Load</c>; that is also what keeps the edge texture free of filtering.
    /// </para>
    /// </remarks>
    [Shader]
    public struct SMAAEdgeDetectShader
    {
        /// <summary>Frame width in pixels.</summary>
        public int width;

        /// <summary>Frame height in pixels.</summary>
        public int height;

        /// <summary>Luma threshold that decides whether a boundary is an edge.</summary>
        public float edgeThreshold;

        /// <summary>Non-zero to lower the threshold where the depth buffer changes.</summary>
        public int depthPredication;

        /// <summary>Relative depth change that counts as a geometric edge.</summary>
        public float predicationThreshold;

        /// <summary>Global threshold multiplier used while predication is enabled.</summary>
        public float predicationScale;

        /// <summary>How much predication lowers the threshold at a depth edge.</summary>
        public float predicationStrength;

        /// <summary>Non-zero to enable the paper's local contrast adaptation.</summary>
        public int localContrast;

        /// <summary>Colour buffer to detect edges in.</summary>
        [ShaderResource] public Texture2D<float4> colorTexture;

        /// <summary>Linear depth in R; only read when predication is enabled.</summary>
        [ShaderResource] public Texture2D<float4> depthTexture;

        /// <summary>Edge texture: R = west edge, G = north edge.</summary>
        [ShaderResource] public RWTexture2D<float4> edgeTexture;

        /// <summary>Local contrast factor: an edge is kept only above 1/factor of its neighbourhood.</summary>
        private const float LOCAL_CONTRAST_FACTOR = 2.0f;

        /// <summary>Smallest depth used as the relative-difference denominator.</summary>
        private const float DEPTH_EPSILON = 1e-5f;

        /// <summary>Rec. 709 luma weights, as used by the paper.</summary>
        private static float Luminance(float4 color)
        {
            return color.x * 0.2126f + color.y * 0.7152f + color.z * 0.0722f;
        }

        private float4 LoadColor(int2 pixel)
        {
            if (pixel.x < 0) pixel.x = 0;
            else if (pixel.x >= width) pixel.x = width - 1;
            if (pixel.y < 0) pixel.y = 0;
            else if (pixel.y >= height) pixel.y = height - 1;
            return colorTexture.Load(pixel);
        }

        private float LoadDepth(int2 pixel)
        {
            if (pixel.x < 0) pixel.x = 0;
            else if (pixel.x >= width) pixel.x = width - 1;
            if (pixel.y < 0) pixel.y = 0;
            else if (pixel.y >= height) pixel.y = height - 1;
            return depthTexture.Load(pixel).x;
        }

        /// <summary>Detects edges on the top and left boundaries of one pixel.</summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            if (pixel.x >= width || pixel.y >= height) return;

            int2 leftPixel = new int2(pixel.x - 1, pixel.y);
            int2 topPixel = new int2(pixel.x, pixel.y - 1);
            int2 rightPixel = new int2(pixel.x + 1, pixel.y);
            int2 bottomPixel = new int2(pixel.x, pixel.y + 1);
            int2 leftLeftPixel = new int2(pixel.x - 2, pixel.y);
            int2 topTopPixel = new int2(pixel.x, pixel.y - 2);

            float luma = Luminance(LoadColor(pixel));
            float lumaLeft = Luminance(LoadColor(leftPixel));
            float lumaTop = Luminance(LoadColor(topPixel));

            float2 threshold = new float2(edgeThreshold, edgeThreshold);

            // Predication lowers the threshold where the depth buffer changes. The
            // difference is measured relative to the local depth so the same setting
            // works near and far from the camera; the engine stores linear depth divided
            // by the far plane, which is not usable as an absolute threshold.
            if (depthPredication != 0)
            {
                float depth = LoadDepth(pixel);
                float depthLeft = LoadDepth(leftPixel);
                float depthTop = LoadDepth(topPixel);
                float2 depthDelta = new float2(math.abs(depth - depthLeft), math.abs(depth - depthTop));
                float2 depthScale = new float2(
                    math.max(depth, depthLeft),
                    math.max(depth, depthTop));
                depthScale = math.max(depthScale, new float2(DEPTH_EPSILON, DEPTH_EPSILON));
                float2 relativeDelta = new float2(depthDelta.x / depthScale.x, depthDelta.y / depthScale.y);
                float2 predicate = math.step(
                    new float2(predicationThreshold, predicationThreshold),
                    relativeDelta);
                float2 scaled = new float2(
                    predicationScale * edgeThreshold,
                    predicationScale * edgeThreshold);
                threshold = new float2(
                    scaled.x * (1f - predicationStrength * predicate.x),
                    scaled.y * (1f - predicationStrength * predicate.y));
            }

            float2 delta = new float2(math.abs(luma - lumaLeft), math.abs(luma - lumaTop));
            float2 edges = math.step(threshold, delta);

            if (edges.x + edges.y == 0f)
            {
                edgeTexture[pixel] = new float4(0f, 0f, 0f, 1f);
                return;
            }

            float lumaRight = Luminance(LoadColor(rightPixel));
            float lumaBottom = Luminance(LoadColor(bottomPixel));
            float2 deltaRightBottom = new float2(
                math.abs(luma - lumaRight),
                math.abs(luma - lumaBottom));
            float2 maxDelta = math.max(delta, deltaRightBottom);

            float lumaLeftLeft = Luminance(LoadColor(leftLeftPixel));
            float lumaTopTop = Luminance(LoadColor(topTopPixel));
            float2 deltaSecond = new float2(
                math.abs(lumaLeft - lumaLeftLeft),
                math.abs(lumaTop - lumaTopTop));
            maxDelta = math.max(maxDelta, deltaSecond);
            float finalDelta = math.max(maxDelta.x, maxDelta.y);

            if (localContrast != 0)
            {
                float2 localFactor = new float2(
                    LOCAL_CONTRAST_FACTOR * delta.x,
                    LOCAL_CONTRAST_FACTOR * delta.y);
                edges = new float2(
                    edges.x * math.step(finalDelta, localFactor.x),
                    edges.y * math.step(finalDelta, localFactor.y));
            }

            edgeTexture[pixel] = new float4(edges.x, edges.y, 0f, 1f);
        }
    }
}
