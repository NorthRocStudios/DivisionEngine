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
    /// Bends the frame with a selectable lens profile: barrel, pincushion, fisheye,
    /// spherical or mustache.
    /// </summary>
    [Shader]
    public struct LensDistortionShader
    {
        /// <summary>Width of the input texture.</summary>
        public float width;

        /// <summary>Height of the input texture.</summary>
        public float height;

        /// <summary>Lens profile, matching PostProcessing.LensDistortionMode.</summary>
        public int mode;

        /// <summary>Strength of the profile, 0 leaves the image unchanged.</summary>
        public float intensity;

        /// <summary>Zoom applied after the distortion; larger values crop the frame.</summary>
        public float scale;

        /// <summary>Field of view used by the fisheye and spherical profiles, in degrees.</summary>
        public float fieldOfView;

        /// <summary>Screen-space centre of the distortion, in 0..1 UV coordinates.</summary>
        public float2 center;

        /// <summary>Edge fill mode, matching PostProcessing.LensDistortionEdgeMode.</summary>
        public int edgeMode;

        /// <summary>Input render texture.</summary>
        [ShaderResource] public RWTexture2D<float4> inputTexture;

        /// <summary>Output texture with the distortion applied.</summary>
        [ShaderResource] public RWTexture2D<float4> outputTexture;

        /// <summary>
        /// Folds a coordinate back into 0..1 so the image mirrors across the frame edge.
        /// </summary>
        private static float MirrorCoordinate(float value)
        {
            float folded = math.frac(value * 0.5f);
            return 1f - math.abs(folded * 2f - 1f);
        }

        /// <summary>Bilinear blend of four texels.</summary>
        private static float4 Bilinear(float4 c00, float4 c10, float4 c01, float4 c11, float2 fraction)
        {
            float4 top = math.lerp(c00, c10, fraction.x);
            float4 bottom = math.lerp(c01, c11, fraction.x);
            return math.lerp(top, bottom, fraction.y);
        }

        /// <summary>Distorts one texel per thread.</summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            if (pixel.x >= (int)width || pixel.y >= (int)height) return;

            // A disabled profile with no zoom is an exact copy; this also avoids the
            // texel-centre rounding that a resample would introduce.
            if (intensity <= 0.0001f && math.abs(scale - 1f) <= 0.0001f)
            {
                outputTexture[pixel] = inputTexture[pixel];
                return;
            }

            // Sample at pixel centres so a zero-strength distortion is exactly identity.
            float2 uv = new float2((pixel.x + 0.5f) / width, (pixel.y + 0.5f) / height);
            float aspect = width / height;
            float2 aspectScale = new float2(aspect, 1f);
            float2 delta = (uv - center) * aspectScale;

            // Normalize to the farthest corner, so every profile receives 0..1 at the
            // frame edge no matter where the distortion centre is.
            float2 cornerA = new float2(-center.x * aspect, -center.y);
            float2 cornerB = new float2((1f - center.x) * aspect, -center.y);
            float2 cornerC = new float2(-center.x * aspect, 1f - center.y);
            float2 cornerD = new float2((1f - center.x) * aspect, 1f - center.y);
            float maxRadius = math.max(
                math.max(math.length(cornerA), math.length(cornerB)),
                math.max(math.length(cornerC), math.length(cornerD)));

            float radius = maxRadius > 0.0001f ? math.length(delta) / maxRadius : 0f;

            float factor = 1f;
            if (intensity > 0.0001f)
            {
                if (mode == 0) // Barrel
                {
                    float k = intensity * 1.2f;
                    factor = 1f + k * radius * radius;
                }
                else if (mode == 1) // Pincushion
                {
                    float k = intensity * 0.9f;
                    factor = math.max(1f - k * radius * radius, 0.05f);
                }
                else if (mode == 2) // Fisheye: equidistant projection, centre magnified.
                {
                    float angle = math.min(math.radians(fieldOfView) * 0.5f * intensity, 1.45f);
                    if (angle > 0.0001f)
                    {
                        float tangent = math.min(radius * angle, 1.45f);
                        float sourceRadius = math.tan(tangent) / math.tan(angle);
                        factor = radius > 0.0001f ? sourceRadius / radius : 1f;
                        factor = math.clamp(factor, 0f, 8f);
                    }
                }
                else if (mode == 3) // Spherical: equal-area projection.
                {
                    float angle = math.min(math.radians(fieldOfView) * 0.5f * intensity, 1.45f);
                    if (angle > 0.0001f)
                    {
                        float sourceRadius = math.sin(radius * angle) / math.sin(angle);
                        factor = radius > 0.0001f ? sourceRadius / radius : 1f;
                    }
                }
                else // Mustache: barrel centre that turns into a pincushion rim.
                {
                    float k = intensity * 0.9f;
                    float radiusSquared = radius * radius;
                    factor = 1f + k * (1.4f * radiusSquared - 2.2f * radiusSquared * radiusSquared);
                }
            }

            float zoom = math.max(scale, 0.05f);
            float2 sourceUv = center + (delta * factor / zoom) / aspectScale;

            if (edgeMode == 2) // Black
            {
                if (sourceUv.x < 0f || sourceUv.x > 1f || sourceUv.y < 0f || sourceUv.y > 1f)
                {
                    outputTexture[pixel] = new float4(0f, 0f, 0f, 1f);
                    return;
                }
            }
            else if (edgeMode == 1) // Mirror
            {
                sourceUv = new float2(MirrorCoordinate(sourceUv.x), MirrorCoordinate(sourceUv.y));
            }
            else // Clamp
            {
                sourceUv = math.saturate(sourceUv);
            }

            float2 position = sourceUv * new float2(width, height) - 0.5f;
            float2 basePosition = math.floor(position);
            float2 fraction = position - basePosition;
            int2 basePixel = new int2((int)basePosition.x, (int)basePosition.y);
            int2 lastPixel = new int2((int)width - 1, (int)height - 1);
            int2 zero = new int2(0, 0);

            int2 p00 = math.clamp(basePixel, zero, lastPixel);
            int2 p10 = math.clamp(basePixel + new int2(1, 0), zero, lastPixel);
            int2 p01 = math.clamp(basePixel + new int2(0, 1), zero, lastPixel);
            int2 p11 = math.clamp(basePixel + new int2(1, 1), zero, lastPixel);

            float4 color = Bilinear(
                inputTexture[p00],
                inputTexture[p10],
                inputTexture[p01],
                inputTexture[p11],
                fraction);

            outputTexture[pixel] = color;
        }
    }
}
