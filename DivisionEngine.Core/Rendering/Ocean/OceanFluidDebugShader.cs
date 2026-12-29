//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Ocean Fluid debug overlay (Feedback and Pressure AOVs).
//
// The normal ocean surface shader is untouched for the off state, so the feedback/pressure
// debug overlays are their own light full-screen pass: intersect the camera ray with the
// sea-level plane and paint the world-space feedback field or the cage-footprint
// pressure/divergence/density slice over the ocean. Only those pixels are overwritten;
// the ocean/pass depth stays untouched and SkyDetail/gas are skipped for AOV frames.
//
// Exact bindings:
//   Kernel: Execute [Kernel(8,8,1)] (same camera ray/jitter/checkerboard parity as ocean)
//   SRVs: worldData, feedbackSurface (Texture2D<float4>), debugField (Texture2D<float4>)
//   UAV:  outputTexture (RWTexture2D<float4>)
//   Uniforms: width, height, aspect, jitter, enableCheckerboard, frameIndex,
//             oceanLevel, debugMode, feedbackOriginX, feedbackOriginZ, feedbackExtentM,
//             feedbackMaxEta, cageMinX, cageMinZ, cageSizeM
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering.ShaderUtilities;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// World-space debug overlay: mode 4 paints (eta, foam, slope) from the feedback
    /// field; mode 5 paints (pressure, divergence, density) from the 64^2 cage slice.
    /// </summary>
    [Shader]
    public struct OceanFluidDebugOverlayShader
    {
        public float width;
        public float height;
        public float aspect;
        public float2 jitter;
        public int enableCheckerboard;
        public int frameIndex;
        public float oceanLevel;
        public int debugMode;
        public float feedbackOriginX;
        public float feedbackOriginZ;
        public float feedbackExtentM;
        public float feedbackMaxEta;
        public float cageMinX;
        public float cageMinZ;
        public float cageSizeM;

        [ShaderResource] public StructuredBuffer<SDFWorldDTO> worldData;
        [ShaderResource] public Texture2D<float4> feedbackSurface;
        [ShaderResource] public Texture2D<float4> debugField;
        [ShaderResource] public RWTexture2D<float4> outputTexture;

        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int2 localPixel = new int2((int)id.x, (int)id.y);
            int2 pixel;
            if (enableCheckerboard == 1)
            {
                int framePass = frameIndex & 1;
                pixel = new int2(localPixel.x * 2 + (framePass ^ (localPixel.y & 1)), localPixel.y);
            }
            else pixel = localPixel;
            if (pixel.x >= (int)width || pixel.y >= (int)height) return;

            SDFWorldDTO world = worldData[0];
            float3 origin = world.cameraOrigin;
            float2 uvNdc = ((new float2(pixel.x + 0.5f, pixel.y + 0.5f) + jitter)
                / new float2(width, height)) * 2f - 1f;
            float3 rayDir = ShaderMath.GetCameraRayDirNew(aspect, uvNdc, world.camScreenDist,
                world.camForward, world.camRight, world.camUp);
            if (math.abs(rayDir.y) < 1e-4f) return;
            float planeY = oceanLevel + 0.02f;
            float t = (planeY - origin.y) / rayDir.y;
            if (t <= 0f || t > 2000f) return;
            float3 pos = origin + rayDir * t;
            float2 xz = new float2(pos.x, pos.z);

            if (debugMode == 4)
            {
                float2 uv = (xz - new float2(feedbackOriginX, feedbackOriginZ)) /
                    math.max(feedbackExtentM, 1e-3f);
                if (uv.x <= 0f || uv.x >= 1f || uv.y <= 0f || uv.y >= 1f) return;
                float4 fb = feedbackSurface.SampleLevel(uv, 0f);
                float bound = math.max(feedbackMaxEta, 0.01f);
                float e = math.clamp(fb.x / bound, -1f, 1f);
                outputTexture[pixel] = new float4(
                    math.saturate(0.12f + 0.88f * math.max(e, 0f)),
                    math.saturate(fb.w),
                    math.saturate(0.12f + 0.88f * math.max(-e, 0f)), 1f);
            }
            else if (debugMode == 5)
            {
                float2 uv = (xz - new float2(cageMinX, cageMinZ)) / math.max(cageSizeM, 1e-3f);
                if (uv.x <= 0f || uv.x >= 1f || uv.y <= 0f || uv.y >= 1f) return;
                float4 d = debugField.SampleLevel(uv, 0f);
                outputTexture[pixel] = new float4(
                    math.saturate(0.5f + 0.5f * d.x / 60f),
                    math.saturate(0.5f + d.y * 0.25f),
                    math.saturate(d.z * 0.4f), 1f);
            }
        }
    }
}
