//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Atmosphere
{
    /// <summary>
    /// Doc 18 — screen-space sun shafts, pass 1 (half resolution): derives a bright sky /
    /// cloud-gap visibility mask from the pre-tonemap atmosphere composite. Sky pixels are
    /// selected by the same depth-normal convention SkyDetailShader uses (no geometry normal =
    /// sky); brightness is luminance above a threshold; the sun-facing term fades the mask
    /// away from the sun direction so no shafts are seeded from the anti-solar sky.
    /// </summary>
    [Shader]
    public struct SunShaftMaskShader
    {
        public float width;
        public float height;
        public float aspect;
        public float camScreenDist;
        public float threshold;
        public float range;
        public float facingLow;
        public float facingHigh;

        [ShaderResource] public Texture2D<float4> composite;
        [ShaderResource] public Texture2D<float4> depthNormals;
        [ShaderResource] public StructuredBuffer<SDFWorldDTO> worldData;
        [ShaderResource] public RWTexture2D<float> maskOut;

        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int hw = ((int)width + 1) / 2;
            int hh = ((int)height + 1) / 2;
            int2 p = new int2((int)id.x, (int)id.y);
            if (p.x >= hw || p.y >= hh) return;

            // 2x2 box average in full-res pixels: the half-res mask must not alias thin gaps.
            int fx = math.min(p.x * 2, (int)width - 1);
            int fy = math.min(p.y * 2, (int)height - 1);
            int fx1 = math.min(fx + 1, (int)width - 1);
            int fy1 = math.min(fy + 1, (int)height - 1);
            float3 lw = new float3(0.2126f, 0.7152f, 0.0722f);
            float lum = 0.25f * (
                math.dot(composite[new int2(fx, fy)].rgb, lw) +
                math.dot(composite[new int2(fx1, fy)].rgb, lw) +
                math.dot(composite[new int2(fx, fy1)].rgb, lw) +
                math.dot(composite[new int2(fx1, fy1)].rgb, lw));

            float3 n00 = depthNormals[new int2(fx, fy)].gba;
            float3 n10 = depthNormals[new int2(fx1, fy)].gba;
            float3 n01 = depthNormals[new int2(fx, fy1)].gba;
            float3 n11 = depthNormals[new int2(fx1, fy1)].gba;
            float sky = 0.25f * (
                (math.dot(n00, n00) <= 0.01f ? 1f : 0f) +
                (math.dot(n10, n10) <= 0.01f ? 1f : 0f) +
                (math.dot(n01, n01) <= 0.01f ? 1f : 0f) +
                (math.dot(n11, n11) <= 0.01f ? 1f : 0f));

            // Sun-facing term: the view ray of this half-res pixel dotted with the sun direction.
            float2 uv = (new float2(p.x + 0.5f, p.y + 0.5f) / new float2(hw, hh)) * 2f - 1f;
            SDFWorldDTO world = worldData[0];
            float3 sunDir = math.normalize(world.mainLightDir + new float3(1e-6f, 1e-6f, 1e-6f));
            float3 viewDir = math.normalize(world.camForward
                + world.camRight * (uv.x * aspect * camScreenDist)
                + world.camUp * (uv.y * camScreenDist));
            float facing = math.dot(viewDir, sunDir);
            float face = math.smoothstep(facingLow, facingHigh, facing);

            float bright = math.saturate((lum - threshold) / range);
            maskOut[p] = bright * face * sky;
        }
    }

    /// <summary>
    /// Doc 18 — screen-space sun shafts, pass 2 (half resolution): radial blur of the mask
    /// toward the sun's screen position. One sample sequence per pixel, offset by a stable
    /// interleaved-gradient-noise jitter so the 32-tap streak does not band.
    /// </summary>
    [Shader]
    public struct SunShaftBlurShader
    {
        public float width;
        public float height;
        public float2 sunScreen;
        public int sampleCount;
        public float decay;
        public float bias;
        public float gain;

        [ShaderResource] public Texture2D<float> maskIn;
        [ShaderResource] public RWTexture2D<float> blurOut;

        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int2 p = new int2((int)id.x, (int)id.y);
            if (p.x >= (int)width || p.y >= (int)height) return;
            float2 pos = new float2(p.x + 0.5f, p.y + 0.5f);
            float2 delta = sunScreen - pos;
            float jitter = math.frac(52.9829189f * math.frac(math.dot(pos, new float2(0.06711056f, 0.00583715f))));
            int n = math.clamp(sampleCount, 1, 64);
            float sum = 0f;
            float wsum = 0f;
            for (int i = 0; i < n; i++)
            {
                float t = (i + jitter) / (float)n;
                float2 q = (pos + delta * t) / new float2(width, height);
                float m = maskIn.SampleLevel(q, 0f);
                float w = 1f - decay * t;
                sum += m * w;
                wsum += w;
            }
            float avg = sum / math.max(wsum, 1e-5f);
            blurOut[p] = math.saturate((avg - bias) * gain);
        }
    }

    /// <summary>
    /// Doc 18 — screen-space sun shafts, pass 3 (full resolution): additive warm composite
    /// of the half-res shaft buffer onto the pre-tonemap atmosphere composite. Alpha is
    /// preserved so the sky coverage invariant is unchanged.
    /// </summary>
    [Shader]
    public struct SunShaftCompositeShader
    {
        public float width;
        public float height;
        public float strength;
        public float gain;
        public float radialFade;
        public float2 sunScreen;
        public float3 sunTint;
        public int debugView;

        [ShaderResource] public Texture2D<float4> composite;
        [ShaderResource] public Texture2D<float> shaftBlur;
        [ShaderResource] public Texture2D<float> debugMask;
        [ShaderResource] public RWTexture2D<float4> output;

        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int2 p = new int2((int)id.x, (int)id.y);
            if (p.x >= (int)width || p.y >= (int)height) return;
            float4 baseColor = composite[p];
            if (debugView != 0)
            {
                float2 uv0 = new float2(p.x + 0.5f, p.y + 0.5f) / new float2(width, height);
                float ds = debugView == 2 ? debugMask.SampleLevel(uv0, 0f) : shaftBlur.SampleLevel(uv0, 0f);
                output[p] = new float4(ds, ds, ds, 1f);
                return;
            }
            float2 uv = new float2(p.x + 0.5f, p.y + 0.5f) / new float2(width, height);
            float s = shaftBlur.SampleLevel(uv, 0f);
            float2 dp = (new float2(p.x + 0.5f, p.y + 0.5f) - sunScreen) / math.max(height, 1f);
            float fade = math.saturate(1f - radialFade * math.length(dp));
            fade *= fade;
            float3 add = sunTint * (s * strength * gain * fade);
            output[p] = new float4(baseColor.rgb + add, baseColor.a);
        }
    }
}
