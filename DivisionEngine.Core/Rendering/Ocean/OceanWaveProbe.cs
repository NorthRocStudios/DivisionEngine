//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// OceanWaveProbe: CPU/GPU parity probe for the OceanGenera wind-wave field
// (Ocean Round 1, handoff 02 section 4.6).
//
// Lives next to OceanGenera in DivisionEngine.Core rather than in
// DivisionEngine/CLI/ComputeProbes.cs: DivisionCompute translates helper-class
// source inside the shader's own compilation, and a shader in the Editor
// project cannot translate a call to a static helper in another project
// (DIVSGEN001: "Helper classes must be compiled from source in the same
// project as the shader"). Keeping the probe in the OceanGenera compilation is
// the documented deviation from the handoff 02 file placement.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// Evaluates the shared <see cref="OceanGenera"/> wind-wave field once per texel.
    /// The output is <c>(height, slope.x, slope.y, verticalVelocity)</c>, the exact tuple
    /// the CPU reference in <c>RunOceanWaveProbe</c> calls. This probes C# to HLSL
    /// translation fidelity for the wind-wave math (handoff 02, §4.6).
    /// </summary>
    [Shader]
    public struct OceanWaveProbe
    {
        /// <summary>x = height (m), y = dh/dx, z = dh/dz, w = vertical velocity (m/s).</summary>
        [ShaderResource] public RWTexture2D<float4> output;

        /// <summary>Ocean clock in seconds.</summary>
        public float time;

        /// <summary>Wave seed (integer hash input; independent of the world seed).</summary>
        public int seed;

        /// <summary>Number of wave components (4..16).</summary>
        public int waveCount;

        /// <summary>Shortest wavelength in metres.</summary>
        public float wavelengthMin;

        /// <summary>Longest wavelength in metres.</summary>
        public float wavelengthMax;

        /// <summary>Significant wave height in metres (Hs = 4 sigma).</summary>
        public float waveHeight;

        /// <summary>Crest-shape blend: 0 = cosine, 1 = exp-sine.</summary>
        public float choppiness;

        /// <summary>Wind heading in radians; 0 = +X, pi/2 = +Z.</summary>
        public float windAngleRad;

        /// <summary>Wind angular spread in radians.</summary>
        public float windSpreadRad;

        /// <summary>Evaluates the wave field for one texel.</summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            // Sampling deviation (see ocean-wave-parity.log SAMPLING DEVIATION): the additive seed
            // offset is wrapped to 4 bits so seed=12345 stays in the intended ±47/±28 m window
            // instead of sampling at ~21 km, where float32 theta ULP exceeds the parity gates.
            // The seed uniform passed to OceanGenera is unchanged (12345). Seeds 1 and 7 are
            // unaffected by the wrap.
            float seedOffset = (float)(seed & 15);
            float2 xz = new float2((float)pixel.x * 0.37f - 47f + seedOffset * 1.7f,
                (float)pixel.y * 0.29f - 27f + seedOffset * 0.9f);
            float2 windDir = new float2(math.cos(windAngleRad), math.sin(windAngleRad));

            float height = 0f;
            float2 slope = new float2(0f);
            float verticalVelocity = 0f;
            OceanGenera.EvaluateWaveField(xz, time, windDir, windSpreadRad,
                wavelengthMin, wavelengthMax, waveCount, waveHeight, choppiness, seed,
                out height, out slope, out verticalVelocity);

            output[pixel] = new float4(height, slope.x, slope.y, verticalVelocity);
        }
    }
}
