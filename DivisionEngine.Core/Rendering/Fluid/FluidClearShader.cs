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
    /// Clears the ping-pong gas fields. ClearAll runs once on reset or whenever the
    /// domain/resolution/seed signature changes; ClearPressure runs before each
    /// pressure solve so every step starts from a deterministic zero guess.
    /// </summary>
    [Shader]
    public struct FluidClearShader
    {
        public int resolution;
        public int pressureResolution;

        [ShaderResource] public RWTexture3D<float4> velocityA;
        [ShaderResource] public RWTexture3D<float4> velocityB;
        [ShaderResource] public RWTexture3D<float4> scalarA;
        [ShaderResource] public RWTexture3D<float4> scalarB;
        [ShaderResource] public RWTexture3D<float4> pressureA;
        [ShaderResource] public RWTexture3D<float4> pressureB;

        [Kernel(4, 4, 4)]
        public void ClearAll(uint3 id)
        {
            int x = (int)id.x;
            int y = (int)id.y;
            int z = (int)id.z;
            if (x >= resolution || y >= resolution || z >= resolution) return;
            int3 p = new int3(x, y, z);
            float4 zero = new float4(0f, 0f, 0f, 0f);
            velocityA[p] = zero;
            velocityB[p] = zero;
            scalarA[p] = zero;
            scalarB[p] = zero;
            if (x < pressureResolution && y < pressureResolution && z < pressureResolution)
            {
                pressureA[p] = zero;
                pressureB[p] = zero;
            }
        }

        [Kernel(4, 4, 4)]
        public void ClearPressure(uint3 id)
        {
            int x = (int)id.x;
            int y = (int)id.y;
            int z = (int)id.z;
            if (x >= pressureResolution || y >= pressureResolution || z >= pressureResolution) return;
            pressureA[new int3(x, y, z)] = new float4(0f, 0f, 0f, 0f);
        }
    }
}
