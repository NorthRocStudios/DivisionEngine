//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Effects
{
    /// <summary>
    /// Splits the colour channels outward from the centre, with radial, horizontal or
    /// vertical geometry and several fringe colour ramps.
    /// </summary>
    /// <remarks>
    /// The original effect shifted each channel by a fixed diagonal offset, which made the
    /// fringing point the same way regardless of pixel position, and it sampled the nearest
    /// texel, which added stair-step aliasing. This version offsets along the selected
    /// geometry and samples bilinearly, clamping the edge texels so the frame border never
    /// turns black.
    /// </remarks>
    [Shader]
    public struct ChromaticAberrationShader
    {
        /// <summary>Width of the input texture.</summary>
        public float width;

        /// <summary>Height of the input texture.</summary>
        public float height;

        /// <summary>Channel split geometry, matching PostProcessing.ChromaticAberrationMode.</summary>
        public int mode;

        /// <summary>Fringe colour ramp, matching PostProcessing.ChromaticAberrationColorMode.</summary>
        public int colorMode;

        /// <summary>Maximum channel separation as a fraction of the frame.</summary>
        public float intensity;

        /// <summary>Radial falloff; higher values keep the centre cleaner.</summary>
        public float falloff;

        /// <summary>Screen-space centre of the separation, in 0..1 UV coordinates.</summary>
        public float2 center;

        /// <summary>Input render texture.</summary>
        [ShaderResource] public RWTexture2D<float4> inputTexture;

        /// <summary>Output texture with the aberration applied.</summary>
        [ShaderResource] public RWTexture2D<float4> outputTexture;

        /// <summary>Bilinear sample of the input at an arbitrary UV.</summary>
        private float4 Sample(float2 uv)
        {
            float2 position = uv * new float2(width, height) - 0.5f;
            float2 basePosition = math.floor(position);
            float2 fraction = position - basePosition;
            int2 basePixel = new int2((int)basePosition.x, (int)basePosition.y);
            int2 lastPixel = new int2((int)width - 1, (int)height - 1);
            int2 zero = new int2(0, 0);

            int2 p00 = math.clamp(basePixel, zero, lastPixel);
            int2 p10 = math.clamp(basePixel + new int2(1, 0), zero, lastPixel);
            int2 p01 = math.clamp(basePixel + new int2(0, 1), zero, lastPixel);
            int2 p11 = math.clamp(basePixel + new int2(1, 1), zero, lastPixel);

            float4 top = math.lerp(inputTexture[p00], inputTexture[p10], fraction.x);
            float4 bottom = math.lerp(inputTexture[p01], inputTexture[p11], fraction.x);
            return math.lerp(top, bottom, fraction.y);
        }

        /// <summary>Applies chromatic aberration to one texel per thread.</summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            if (pixel.x >= (int)width || pixel.y >= (int)height) return;

            float2 uv = new float2((pixel.x + 0.5f) / width, (pixel.y + 0.5f) / height);
            float aspect = width / height;
            float2 aspectScale = new float2(aspect, 1f);
            float2 delta = (uv - center) * aspectScale;

            float2 cornerA = new float2(-center.x * aspect, -center.y);
            float2 cornerB = new float2((1f - center.x) * aspect, -center.y);
            float2 cornerC = new float2(-center.x * aspect, 1f - center.y);
            float2 cornerD = new float2((1f - center.x) * aspect, 1f - center.y);
            float maxRadius = math.max(
                math.max(math.length(cornerA), math.length(cornerB)),
                math.max(math.length(cornerC), math.length(cornerD)));

            float distance = maxRadius > 0.0001f ? math.length(delta) / maxRadius : 0f;
            float amount = intensity * math.pow(
                math.saturate(distance),
                math.max(falloff, 0.01f));

            float2 direction;
            if (mode == 1) direction = new float2(1f, 0f);
            else if (mode == 2) direction = new float2(0f, 1f);
            else
            {
                float deltaLength = math.length(delta);
                direction = deltaLength > 0.0001f ? delta / deltaLength : new float2(0f, 0f);
            }

            // amount is a screen-space fraction; convert it back to UV units.
            float2 offset = (direction * amount) / aspectScale;

            float4 baseSample = Sample(uv);
            if (intensity <= 0f)
            {
                // Keep a disabled effect bit-exact; the spectral path averages several
                // taps and would otherwise leave a rounding residue.
                outputTexture[pixel] = baseSample;
                return;
            }

            float4 plusSample = Sample(uv + offset);
            float4 minusSample = Sample(uv - offset);

            float3 color;
            if (colorMode == 0) // Rgb
            {
                color = new float3(plusSample.x, baseSample.y, minusSample.z);
            }
            else if (colorMode == 1) // Red/Cyan
            {
                color = new float3(plusSample.x, minusSample.y, minusSample.z);
            }
            else if (colorMode == 2) // Blue/Yellow
            {
                color = new float3(minusSample.x, minusSample.y, plusSample.z);
            }
            else if (colorMode == 3) // Magenta/Green
            {
                color = new float3(plusSample.x, minusSample.y, plusSample.z);
            }
            else // Spectral: five weighted taps across a red-green-blue ramp.
            {
                color = new float3(0f, 0f, 0f);
                float3 totalWeight = new float3(0f, 0f, 0f);
                for (int i = 0; i < 5; i++)
                {
                    float t = (i / 4f) * 2f - 1f;
                    float phase = (t + 1f) * 0.5f;
                    float3 weight = new float3(
                        math.saturate(1f - phase * 3f),
                        math.saturate(1f - math.abs(phase - 0.5f) * 3f),
                        math.saturate(1f - (1f - phase) * 3f));
                    float4 tap = Sample(uv + offset * t);
                    color += tap.xyz * weight;
                    totalWeight += weight;
                }

                color = color / math.max(totalWeight, new float3(0.0001f, 0.0001f, 0.0001f));
            }

            outputTexture[pixel] = new float4(color, baseSample.w);
        }
    }
}
