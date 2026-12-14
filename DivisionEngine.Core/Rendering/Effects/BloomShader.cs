
//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.

using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Effects
{
    /// <summary>
    /// Bloom effect using bright pass extraction and Gaussian blur.
    /// </summary>
    [Shader]
    public struct BloomShader
    {
        /// <summary>Width of the input texture.</summary>
        public float width;

        /// <summary>Height of the input texture.</summary>
        public float height;

        /// <summary>Threshold for pixels to bloom.</summary>
        public float threshold;

        /// <summary>Smoothness of the transition between blooming and non-blooming pixels.</summary>
        public float knee;

        /// <summary>Intensity of bloom pixels.</summary>
        public float intensity;

        /// <summary>Radius of the bloom blur.</summary>
        public float blurRadius;

        /// <summary>Input render texture.</summary>
        [ShaderResource] public RWTexture2D<float4> inputTexture;

        /// <summary>Output texture with bloom applied.</summary>
        [ShaderResource] public RWTexture2D<float4> outputTexture;

        /// <summary>Scratch texture holding the bright pass.</summary>
        [ShaderResource] public RWTexture2D<float4> brightTexture;

        /// <summary>Scratch texture for the horizontal blur pass.</summary>
        [ShaderResource] public RWTexture2D<float4> blurTempTexture;

        private static float Luminance(float3 rgb)
        {
            return math.dot(rgb, new float3(0.2126f, 0.7152f, 0.0722f));
        }

        private float4 BrightPass(float4 color)
        {
            float3 rgb = color.xyz;
            float luminance = Luminance(rgb);

            // Soft knee threshold
            float knee2 = knee * 2f;
            float bright = luminance - threshold;
            bright = math.max(bright, 0f);
            // knee == 0 is a valid hard threshold. When bright is also zero the
            // original expression is 0/0; keep that case at zero instead of NaN.
            float denominator = bright + knee2;
            bright = denominator > 1e-6f ? (bright * bright) / denominator : 0f;
            bright = math.clamp(bright, 0f, 1f);

            return new float4(rgb * bright, color.w);
        }

        private float4 BlurHorizontal(int2 pixel, float sigma)
        {
            int kernelSize = (int)math.ceil(sigma * 3f);
            kernelSize = math.max(kernelSize, 1);

            float4 result = new float4(0f);
            float totalWeight = 0f;
            for (int x = -kernelSize; x <= kernelSize; x++)
            {
                int2 samplePos = pixel + new int2(x, 0);
                if (samplePos.x < 0 || samplePos.x >= (int)width ||
                    samplePos.y < 0 || samplePos.y >= (int)height)
                    continue;

                float weight = GaussianWeight(x, sigma);
                result = result + brightTexture[samplePos] * weight;
                totalWeight = totalWeight + weight;
            }
            return totalWeight > 0f ? result / totalWeight : brightTexture[pixel];
        }

        private float4 BlurVertical(int2 pixel, float sigma)
        {
            int kernelSize = (int)math.ceil(sigma * 3f);
            kernelSize = math.max(kernelSize, 1);

            float4 result = new float4(0f);
            float totalWeight = 0f;
            for (int y = -kernelSize; y <= kernelSize; y++)
            {
                int2 samplePos = pixel + new int2(0, y);
                if (samplePos.x < 0 || samplePos.x >= (int)width ||
                    samplePos.y < 0 || samplePos.y >= (int)height)
                    continue;

                float weight = GaussianWeight(y, sigma);
                result = result + blurTempTexture[samplePos] * weight; // Use horizontal-blurred result from temp texture
                totalWeight = totalWeight + weight;
            }
            return totalWeight > 0f ? result / totalWeight : blurTempTexture[pixel];
        }

        private static float GaussianWeight(float x, float sigma)
        {
            float sigma2 = sigma * sigma;
            return 1f / math.sqrt(2f * 3.141592654f * sigma2) * math.exp(-(x * x) / (2f * sigma2));
        }

        /// <summary>Extracts the bright pass into <see cref="brightTexture"/>.</summary>
        [Kernel(8, 8, 1)]
        public void ExecuteBright(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            if (pixel.x >= width || pixel.y >= height) return;

            brightTexture[pixel] = BrightPass(inputTexture[pixel]);
        }

        /// <summary>Horizontal pass, reading <see cref="brightTexture"/> into the scratch texture.</summary>
        [Kernel(8, 8, 1)]
        public void ExecuteBlurHorizontal(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            if (pixel.x >= width || pixel.y >= height) return;

            float sigma = math.max(blurRadius * 0.5f, 0.5f);
            blurTempTexture[pixel] = BlurHorizontal(pixel, sigma);
        }

        /// <summary>Vertical pass, writing the result back into <see cref="brightTexture"/>.</summary>
        [Kernel(8, 8, 1)]
        public void ExecuteBlurVertical(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            if (pixel.x >= width || pixel.y >= height) return;

            float sigma = math.max(blurRadius * 0.5f, 0.5f);
            brightTexture[pixel] = BlurVertical(pixel, sigma);
        }

        /// <summary>Adds the final blurred bright texture back over the input image.</summary>
        [Kernel(8, 8, 1)]
        public void ExecuteCombine(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            if (pixel.x >= width || pixel.y >= height) return;

            float4 originalColor = inputTexture[pixel];
            float3 combined = originalColor.xyz + (brightTexture[pixel].xyz * intensity);
            outputTexture[pixel] = new float4(combined, originalColor.w);
        }
    }
}
