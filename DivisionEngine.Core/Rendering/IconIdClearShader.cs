//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering
{
    /// <summary>
    /// Clears the per-pixel editor icon ID buffer.
    /// </summary>
    /// <remarks>
    /// Each <see cref="IconShader"/> dispatch only writes the pixels its icon covers, so
    /// stale IDs would otherwise remain pickable after an icon moves or is hidden.
    /// </remarks>
    [Shader]
    public struct IconIdClearShader
    {
        /// <summary>Width of the target.</summary>
        public float width;

        /// <summary>Height of the target.</summary>
        public float height;

        /// <summary>Per-pixel icon ID buffer to clear.</summary>
        [ShaderResource] public RWBuffer<uint> iconIdBuffer;

        /// <summary>Clears one texel per thread.</summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            // Trailing threads of the last 8x8 group fall outside the viewport.
            if (pixel.x >= width || pixel.y >= height) return;
            iconIdBuffer[pixel.x + pixel.y * (int)width] = 0;
        }
    }
}
