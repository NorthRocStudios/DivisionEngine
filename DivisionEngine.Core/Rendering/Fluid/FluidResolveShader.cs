//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Fluid
{
    /// <summary>
    /// Full-resolution fluid composite with a depth-aware bilateral upsample of the
    /// half/quarter-res trace. Taps whose low-res background geometry is farther than the
    /// full-res pixel are rejected so smoke behind foreground geometry does not leak in
    /// front of it. The output is linear HDR with alpha = background alpha * fluid
    /// transmittance, preserving the cloud/fluid attenuation contract of DenoiseResolve.
    /// </summary>
    [Shader]
    public struct FluidResolveShader
    {
        public float width;
        public float height;
        public float traceWidth;
        public float traceHeight;
        public float nearPlane;
        public float farPlane;
        public int debugView;

        [ShaderResource] public Texture2D<float4> sceneColor;
        [ShaderResource] public Texture2D<float4> depthNormals;
        [ShaderResource] public Texture2D<float4> fluidTrace;
        [ShaderResource] public RWTexture2D<float4> output;

        private float DepthAtPixel(int x, int y)
        {
            int2 p = new int2(math.clamp(x, 0, (int)width - 1), math.clamp(y, 0, (int)height - 1));
            float4 dn = depthNormals.Load(p);
            if (math.dot(dn.gba, dn.gba) <= 0.01f) return farPlane;
            return dn.r * (farPlane - nearPlane);
        }

        private void AccumulateTap(int2 q, float bilinearWeight, float fullDepth,
            ref float3 radiance, ref float transmittance, ref float weightSum)
        {
            int tx = math.clamp(q.x, 0, (int)traceWidth - 1);
            int ty = math.clamp(q.y, 0, (int)traceHeight - 1);
            float4 trace = fluidTrace.Load(new int2(tx, ty));
            int fx = (int)((tx + 0.5f) * width / math.max(traceWidth, 1f));
            int fy = (int)((ty + 0.5f) * height / math.max(traceHeight, 1f));
            float lowDepth = DepthAtPixel(fx, fy);
            float tolerance = math.max(0.35f, fullDepth * 0.004f);
            float accept = 1f;
            if (lowDepth > fullDepth + tolerance) accept = 0f;
            float w = bilinearWeight * accept;
            radiance += trace.rgb * w;
            transmittance += trace.a * w;
            weightSum += w;
        }

        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int x = (int)id.x;
            int y = (int)id.y;
            if (x >= (int)width || y >= (int)height) return;
            int2 pixel = new int2(x, y);
            float2 tp = (new float2(x + 0.5f, y + 0.5f) * new float2(traceWidth, traceHeight)
                / new float2(width, height)) - new float2(0.5f, 0.5f);
            float floorX = math.floor(tp.x);
            float floorY = math.floor(tp.y);
            int2 basePixel = new int2((int)floorX, (int)floorY);
            float fx = tp.x - floorX;
            float fy = tp.y - floorY;
            float w00 = (1f - fx) * (1f - fy);
            float w10 = fx * (1f - fy);
            float w01 = (1f - fx) * fy;
            float w11 = fx * fy;

            if (debugView != 0)
            {
                float3 debugColor = new float3(0f);
                debugColor += fluidTrace.Load(new int2(math.clamp(basePixel.x, 0, (int)traceWidth - 1),
                    math.clamp(basePixel.y, 0, (int)traceHeight - 1))).rgb * w00;
                debugColor += fluidTrace.Load(new int2(math.clamp(basePixel.x + 1, 0, (int)traceWidth - 1),
                    math.clamp(basePixel.y, 0, (int)traceHeight - 1))).rgb * w10;
                debugColor += fluidTrace.Load(new int2(math.clamp(basePixel.x, 0, (int)traceWidth - 1),
                    math.clamp(basePixel.y + 1, 0, (int)traceHeight - 1))).rgb * w01;
                debugColor += fluidTrace.Load(new int2(math.clamp(basePixel.x + 1, 0, (int)traceWidth - 1),
                    math.clamp(basePixel.y + 1, 0, (int)traceHeight - 1))).rgb * w11;
                if (!(math.abs(debugColor.x) < 1e30f) || !(math.abs(debugColor.y) < 1e30f) || !(math.abs(debugColor.z) < 1e30f))
                    debugColor = new float3(0f);
                output[pixel] = new float4(debugColor, 1f);
                return;
            }

            float4 bg = sceneColor.Load(pixel);
            float fullDepth = DepthAtPixel(x, y);
            float3 radiance = new float3(0f);
            float transmittance = 0f;
            float weightSum = 0f;
            // Depth-aware 3x3 Gaussian in trace space: suppresses per-pixel raymarch jitter
            // while the depth gate rejects taps whose low-res background lies behind the
            // full-res pixel (so smoke never leaks in front of a nearer object).
            int2 center = new int2((int)math.floor(tp.x + 0.5f), (int)math.floor(tp.y + 0.5f));
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    int2 q = new int2(center.x + dx, center.y + dy);
                    float distSq = (float)(dx * dx + dy * dy);
                    float weight = math.exp(-distSq * 0.72f);
                    AccumulateTap(q, weight, fullDepth, ref radiance, ref transmittance, ref weightSum);
                }
            }

            if (weightSum <= 0.00001f)
            {
                output[pixel] = bg;
                return;
            }
            float invWeight = 1f / weightSum;
            float3 fluidRadiance = radiance * invWeight;
            float fluidTransmittance = math.saturate(transmittance * invWeight);
            float3 color = new float3(bg.rgb.x * fluidTransmittance + fluidRadiance.x,
                bg.rgb.y * fluidTransmittance + fluidRadiance.y,
                bg.rgb.z * fluidTransmittance + fluidRadiance.z);
            if (!(math.abs(color.x) < 1e30f) || !(math.abs(color.y) < 1e30f) || !(math.abs(color.z) < 1e30f))
                color = bg.rgb;
            output[pixel] = new float4(color, math.saturate(bg.a * fluidTransmittance));
        }
    }
}
