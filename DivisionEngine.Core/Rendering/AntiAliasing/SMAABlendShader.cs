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
    /// SMAA pass 3: blends each pixel with the neighbour its coverage weight points at,
    /// reproducing the reference's bilinear "soft" mix without a sampler. Also renders
    /// the edge and blend-weight debug views.
    /// </summary>
    /// <remarks>
    /// Port of <c>SMAANeighborhoodBlendingPS</c> from "SMAA: Enhanced Subpixel
    /// Morphological Antialiasing" (Jimenez et al., 2012). The reference fetches the
    /// colour buffer at a fractional offset and weights that fetch by the normalised
    /// coverage; the manual bilinear fetch here is numerically the same operation with a
    /// clamped point-sampled texture.
    /// </remarks>
    [Shader]
    public struct SMAABlendShader
    {
        /// <summary>Frame width in pixels.</summary>
        public int width;

        /// <summary>Frame height in pixels.</summary>
        public int height;

        /// <summary>Debug view: 0 = final image, 1 = edge texture, 2 = blend weights.</summary>
        public int debug;

        /// <summary>Colour buffer to antialias.</summary>
        [ShaderResource] public Texture2D<float4> colorTexture;

        /// <summary>Edge texture from pass 1, for the debug view.</summary>
        [ShaderResource] public Texture2D<float4> edgeTexture;

        /// <summary>Blend weights from pass 2.</summary>
        [ShaderResource] public Texture2D<float4> blendTexture;

        /// <summary>Antialiased output.</summary>
        [ShaderResource] public RWTexture2D<float4> outputTexture;

        private float4 LoadColor(int2 pixel)
        {
            if (pixel.x < 0) pixel.x = 0;
            else if (pixel.x >= width) pixel.x = width - 1;
            if (pixel.y < 0) pixel.y = 0;
            else if (pixel.y >= height) pixel.y = height - 1;
            return colorTexture.Load(pixel);
        }

        private float4 LoadBlend(int2 pixel)
        {
            if (pixel.x < 0) pixel.x = 0;
            else if (pixel.x >= width) pixel.x = width - 1;
            if (pixel.y < 0) pixel.y = 0;
            else if (pixel.y >= height) pixel.y = height - 1;
            return blendTexture.Load(pixel);
        }

        private float4 LoadEdge(int2 pixel)
        {
            if (pixel.x < 0) pixel.x = 0;
            else if (pixel.x >= width) pixel.x = width - 1;
            if (pixel.y < 0) pixel.y = 0;
            else if (pixel.y >= height) pixel.y = height - 1;
            return edgeTexture.Load(pixel);
        }

        /// <summary>
        /// Manual bilinear fetch of the colour buffer. Positions are in texel space with
        /// pixel centres at <c>i + 0.5</c>.
        /// </summary>
        private float4 SampleColor(float2 position)
        {
            float2 texel = new float2(position.x - 0.5f, position.y - 0.5f);
            int x0 = (int)math.floor(texel.x);
            int y0 = (int)math.floor(texel.y);
            float fx = texel.x - (float)x0;
            float fy = texel.y - (float)y0;

            float4 c00 = LoadColor(new int2(x0, y0));
            float4 c10 = LoadColor(new int2(x0 + 1, y0));
            float4 c01 = LoadColor(new int2(x0, y0 + 1));
            float4 c11 = LoadColor(new int2(x0 + 1, y0 + 1));

            float4 top = math.lerp(c00, c10, fx);
            float4 bottom = math.lerp(c01, c11, fx);
            return math.lerp(top, bottom, fy);
        }

        /// <summary>Resolves one pixel.</summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            if (pixel.x >= width || pixel.y >= height) return;

            if (debug == 1)
            {
                float4 edge = LoadEdge(pixel);
                outputTexture[pixel] = new float4(edge.x, edge.y, 0f, 1f);
                return;
            }

            if (debug == 2)
            {
                float4 weight = LoadBlend(pixel);
                // Keep the alpha weight: the debug image ignores it, but the raw dump is
                // then a complete blend texture for offline comparisons.
                outputTexture[pixel] = weight;
                return;
            }

            float4 center = LoadBlend(pixel);
            float4 a = new float4(
                LoadBlend(new int2(pixel.x + 1, pixel.y)).w,
                LoadBlend(new int2(pixel.x, pixel.y + 1)).y,
                center.z,
                center.x);

            if (a.x + a.y + a.z + a.w < 1e-5f)
            {
                outputTexture[pixel] = LoadColor(pixel);
                return;
            }

            bool horizontal = math.max(a.x, a.z) > math.max(a.y, a.w);

            float4 blendingOffset;
            float2 blendingWeight;
            if (horizontal)
            {
                blendingOffset = new float4(a.x, 0f, a.z, 0f);
                blendingWeight = new float2(a.x, a.z);
            }
            else
            {
                blendingOffset = new float4(0f, a.y, 0f, a.w);
                blendingWeight = new float2(a.y, a.w);
            }

            float weightSum = blendingWeight.x + blendingWeight.y;
            blendingWeight = new float2(
                blendingWeight.x / weightSum,
                blendingWeight.y / weightSum);

            float2 first = new float2(
                pixel.x + 0.5f + blendingOffset.x,
                pixel.y + 0.5f + blendingOffset.y);
            float2 second = new float2(
                pixel.x + 0.5f - blendingOffset.z,
                pixel.y + 0.5f - blendingOffset.w);

            float4 firstColor = SampleColor(first);
            float4 secondColor = SampleColor(second);
            float4 color = new float4(
                blendingWeight.x * firstColor.x + blendingWeight.y * secondColor.x,
                blendingWeight.x * firstColor.y + blendingWeight.y * secondColor.y,
                blendingWeight.x * firstColor.z + blendingWeight.y * secondColor.z,
                blendingWeight.x * firstColor.w + blendingWeight.y * secondColor.w);

            outputTexture[pixel] = color;
        }
    }
}
