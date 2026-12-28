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
    /// One Jacobi iteration of the pressure Poisson solve: grad^2 p = div / dt, with a
    /// zero-Dirichlet exterior (open boundaries). The host ping-pongs pressure A/B and
    /// runs an even iteration count so the result lands back in pressure A.
    /// </summary>
    [Shader]
    public struct FluidPressureShader
    {
        public int resolution;
        public float3 boxSize;
        public float dt;

        [ShaderResource] public Texture3D<float4> pressureRead;
        [ShaderResource] public Texture3D<float4> divergenceRead;
        [ShaderResource] public RWTexture3D<float4> pressureWrite;

        private float PressureAt(int x, int y, int z)
        {
            if (x < 0 || y < 0 || z < 0 || x >= resolution || y >= resolution || z >= resolution) return 0f;
            float invN = 1f / (float)resolution;
            float3 uvw = new float3((x + 0.5f) * invN, (y + 0.5f) * invN, (z + 0.5f) * invN);
            return pressureRead.SampleLevel(uvw, 0f).x;
        }

        private float DivergenceAt(int x, int y, int z)
        {
            float invN = 1f / (float)resolution;
            float3 uvw = new float3((x + 0.5f) * invN, (y + 0.5f) * invN, (z + 0.5f) * invN);
            return divergenceRead.SampleLevel(uvw, 0f).x;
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
            float invHx2 = 1f / (hx * hx);
            float invHy2 = 1f / (hy * hy);
            float invHz2 = 1f / (hz * hz);
            float sum = (PressureAt(x - 1, y, z) + PressureAt(x + 1, y, z)) * invHx2
                + (PressureAt(x, y - 1, z) + PressureAt(x, y + 1, z)) * invHy2
                + (PressureAt(x, y, z - 1) + PressureAt(x, y, z + 1)) * invHz2;
            float denom = 2f * invHx2 + 2f * invHy2 + 2f * invHz2;
            float rhs = DivergenceAt(x, y, z) / math.max(dt, 0.0001f);
            float pressure = (sum - rhs) / denom;
            if (!(math.abs(pressure) < 1e30f)) pressure = 0f;
            pressureWrite[new int3(x, y, z)] = new float4(pressure, 0f, 0f, 0f);
        }
    }
}
