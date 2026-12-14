//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.AntiAliasing
{
    /// <summary>
    /// Recovers detail the temporal resolve softens: a five-tap unsharp mask over the
    /// resolved image.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Accumulating a history sample is a low-pass filter, so a resolved frame is softer
    /// than a single un-jittered frame. Every shipped TAA pays this back with a small
    /// sharpen; this is the five-tap mask from Unreal Engine's <c>TAASharpenPS</c>, which is
    /// the same neighbourhood Unreal's TAA writes, applied at the same place in the chain
    /// (after the resolve, before anything that measures the image).
    /// </para>
    /// <para>
    /// The pass writes a different texture than the resolve's history target on purpose: the
    /// history must keep the un-sharpened result, or the sharpening would be fed back into
    /// the next frame and compound frame over frame.
    /// </para>
    /// </remarks>
    [Shader]
    public struct TaaSharpenShader
    {
        /// <summary>Frame width in pixels.</summary>
        public int width;

        /// <summary>Frame height in pixels.</summary>
        public int height;

        /// <summary>Sharpening strength; 0 writes the resolved image through unchanged.</summary>
        public float sharpness;

        /// <summary>Resolved image.</summary>
        [ShaderResource] public Texture2D<float4> inputTexture;

        /// <summary>Sharpened image.</summary>
        [ShaderResource] public RWTexture2D<float4> outputTexture;

        private float4 Load(int2 pixel)
        {
            if (pixel.x < 0) pixel.x = 0;
            else if (pixel.x >= width) pixel.x = width - 1;
            if (pixel.y < 0) pixel.y = 0;
            else if (pixel.y >= height) pixel.y = height - 1;
            return inputTexture[pixel];
        }

        /// <summary>Sharpens one texel per thread.</summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            if (pixel.x >= width || pixel.y >= height) return;

            float4 center = Load(pixel);
            float4 neighbours = Load(new int2(pixel.x - 1, pixel.y)) +
                                Load(new int2(pixel.x + 1, pixel.y)) +
                                Load(new int2(pixel.x, pixel.y - 1)) +
                                Load(new int2(pixel.x, pixel.y + 1));
            float3 average = neighbours.rgb * 0.25f;
            float3 color = center.rgb + (center.rgb - average) * math.max(sharpness, 0f);

            // The post chain works in display-referred [0, 1] colour; the unsharp mask can
            // overshoot past white or below black at a hard edge, which is exactly the halo
            // a saturate removes.
            outputTexture[pixel] = new float4(math.saturate(color), center.a);
        }
    }
}
