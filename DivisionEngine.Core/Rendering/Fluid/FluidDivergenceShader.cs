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
    /// Collocated divergence of the intermediate velocity field. Neighbour velocities are
    /// clamped at the domain faces (zero-gradient) while pressure uses a zero-Dirichlet
    /// exterior, which gives an open outflow boundary without a reflecting wall.
    /// </summary>
    [Shader]
    public struct FluidDivergenceShader
    {
        public int resolution;
        public float3 boxSize;

        [ShaderResource] public Texture3D<float4> velocityRead;
        [ShaderResource] public RWTexture3D<float4> divergenceWrite;

        private float3 VelocityAt(int x, int y, int z)
        {
            int cx = math.clamp(x, 0, resolution - 1);
            int cy = math.clamp(y, 0, resolution - 1);
            int cz = math.clamp(z, 0, resolution - 1);
            float invN = 1f / (float)resolution;
            float3 uvw = new float3((cx + 0.5f) * invN, (cy + 0.5f) * invN, (cz + 0.5f) * invN);
            return velocityRead.SampleLevel(uvw, 0f).xyz;
        }

        [Kernel(4, 4, 4)]
        public void Execute(uint3 id)
        {
            int x = (int)id.x;
            int y = (int)id.y;
            int z = (int)id.z;
            if (x >= resolution || y >= resolution || z >= resolution) return;
            float hx = boxSize.x / (float)resolution;
            float hy = boxSize.y / (float)resolution;
            float hz = boxSize.z / (float)resolution;
            float3 vx1 = VelocityAt(x + 1, y, z);
            float3 vx0 = VelocityAt(x - 1, y, z);
            float3 vy1 = VelocityAt(x, y + 1, z);
            float3 vy0 = VelocityAt(x, y - 1, z);
            float3 vz1 = VelocityAt(x, y, z + 1);
            float3 vz0 = VelocityAt(x, y, z - 1);
            float dx = (x == 0 || x == resolution - 1) ? hx : 2f * hx;
            float dy = (y == 0 || y == resolution - 1) ? hy : 2f * hy;
            float dz = (z == 0 || z == resolution - 1) ? hz : 2f * hz;
            float divergence = (vx1.x - vx0.x) / dx + (vy1.y - vy0.y) / dy + (vz1.z - vz0.z) / dz;
            if (!(math.abs(divergence) < 1e30f)) divergence = 0f;
            divergenceWrite[new int3(x, y, z)] = new float4(divergence, 0f, 0f, 0f);
        }
    }
}
