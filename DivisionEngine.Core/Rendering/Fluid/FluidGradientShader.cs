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
    /// Projection finalizer: subtracts the pressure gradient from the intermediate
    /// velocity, v_new = v - dt * grad(p). Zero-Dirichlet pressure ghost values push
    /// material out through the open domain faces rather than reflecting it inward.
    /// </summary>
    [Shader]
    public struct FluidGradientShader
    {
        public int resolution;
        public int pressureResolution;
        public float3 boxMin;
        public float3 boxSize;
        public float dt;

        [ShaderResource] public Texture3D<float4> velocityRead;
        [ShaderResource] public Texture3D<float4> pressureRead;
        [ShaderResource] public RWTexture3D<float4> velocityWrite;

        private float PressureAtWorld(float3 pos)
        {
            if (pos.x < boxMin.x || pos.y < boxMin.y || pos.z < boxMin.z ||
                pos.x > boxMin.x + boxSize.x || pos.y > boxMin.y + boxSize.y || pos.z > boxMin.z + boxSize.z)
                return 0f;
            float invP = 1f / (float)math.max(pressureResolution, 1);
            float3 local = new float3((pos.x - boxMin.x) / boxSize.x, (pos.y - boxMin.y) / boxSize.y,
                (pos.z - boxMin.z) / boxSize.z);
            float3 uvw = new float3(math.clamp(local.x, 0.5f * invP, 1f - 0.5f * invP),
                math.clamp(local.y, 0.5f * invP, 1f - 0.5f * invP),
                math.clamp(local.z, 0.5f * invP, 1f - 0.5f * invP));
            return pressureRead.SampleLevel(uvw, 0f).x;
        }

        [Kernel(4, 4, 4)]
        public void Execute(uint3 id)
        {
            int x = (int)id.x;
            int y = (int)id.y;
            int z = (int)id.z;
            if (x >= resolution || y >= resolution || z >= resolution) return;
            int3 cell = new int3(x, y, z);
            float invN = 1f / (float)resolution;
            float3 uvw = new float3((x + 0.5f) * invN, (y + 0.5f) * invN, (z + 0.5f) * invN);
            float3 velocity = velocityRead.SampleLevel(uvw, 0f).xyz;
            float hx = boxSize.x / (float)resolution;
            float hy = boxSize.y / (float)resolution;
            float hz = boxSize.z / (float)resolution;
            float3 pos = new float3(boxMin.x + (x + 0.5f) * hx, boxMin.y + (y + 0.5f) * hy,
                boxMin.z + (z + 0.5f) * hz);
            float gradX = (PressureAtWorld(pos + new float3(hx, 0f, 0f)) - PressureAtWorld(pos - new float3(hx, 0f, 0f))) / (2f * hx);
            float gradY = (PressureAtWorld(pos + new float3(0f, hy, 0f)) - PressureAtWorld(pos - new float3(0f, hy, 0f))) / (2f * hy);
            float gradZ = (PressureAtWorld(pos + new float3(0f, 0f, hz)) - PressureAtWorld(pos - new float3(0f, 0f, hz))) / (2f * hz);
            velocity.x -= gradX * dt;
            velocity.y -= gradY * dt;
            velocity.z -= gradZ * dt;
            if (!(math.abs(velocity.x) < 1e30f) || !(math.abs(velocity.y) < 1e30f) || !(math.abs(velocity.z) < 1e30f))
                velocity = new float3(0f, 0f, 0f);
            velocityWrite[cell] = new float4(velocity, 0f);
        }
    }
}
