//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Ocean Fluid Stage-1 coupling injector.
//
// The Seascape shader already samples the Airy/eWave residual field
// (oceanSimField: eta, d eta/dx, d eta/dz, foam) in world space and adds its height,
// slope and foam to the ocean. Instead of editing that delicate shader (which would
// alter the byte-identical off state), the host uploads the unperturbed Airy field into
// a second combined buffer and this kernel adds the FLIP-driven local feedback from the
// world-anchored feedbackSurface texture into it. The untouched Seascape shader then
// reads the combined buffer as its normal residual layer. Off state = the original
// buffer is bound and this kernel never runs.
//
// The residual tile is periodic over simDomainM; feedback is a finite world-anchored
// field, so each tile texel gathers feedback at every periodic image of its world XZ
// that falls inside the feedback field (at most a 3x3 set of k*domain offsets).
//
// Exact bindings:
//   Kernel:     Inject [Kernel(64,1,1)], 1D over simResolution^2, row-major z*res+x
//   SRV  t0:    feedbackSurface  Texture2D<float4> (eta m, dEta/dx, dEta/dz, foam)
//   UAV  u0:    simField         RWStructuredBuffer<float4> (combined Airy + feedback)
//   Uniforms:   int simResolution; float simDomainM;
//               float feedbackOriginX; float feedbackOriginZ; float feedbackExtentM;
//               float foamGain
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// Adds the finite world-anchored FLIP feedback field into a periodic copy of the
    /// Airy residual buffer so the untouched Seascape shader picks it up as a local
    /// height/slope/foam perturbation. Stage-2 replaces this interim injection with the
    /// Hamiltonian surface coupling.
    /// </summary>
    [Shader]
    public struct OceanFluidInjectShader
    {
        /// <summary>Residual tile resolution (64 / 128 / 256).</summary>
        public int simResolution;
        /// <summary>Residual tile side in metres (world-anchored, periodic).</summary>
        public float simDomainM;
        /// <summary>World X origin of the feedback field in metres.</summary>
        public float feedbackOriginX;
        /// <summary>World Z origin of the feedback field in metres.</summary>
        public float feedbackOriginZ;
        /// <summary>Feedback field side in metres.</summary>
        public float feedbackExtentM;
        /// <summary>Gain applied to the feedback foam when adding it to the residual foam proxy.</summary>
        public float foamGain;

        /// <summary>Finite world-anchored feedback: (eta m, dEta/dx, dEta/dz, foam 0..1).</summary>
        [ShaderResource] public Texture2D<float4> feedbackSurface;

        /// <summary>Combined periodic residual field: Airy uploaded by the host, feedback added here.</summary>
        [ShaderResource] public RWStructuredBuffer<float4> simField;

        [Kernel(64, 1, 1)]
        public void Inject(uint3 id)
        {
            int res = simResolution;
            if (res <= 0) return;
            int idx = (int)id.x;
            if (idx >= res * res) return;
            int x = idx % res;
            int z = idx / res;
            float domain = math.max(simDomainM, 1e-3f);
            float extent = math.max(feedbackExtentM, 1e-3f);
            float2 tileWorld = new float2(
                ((float)x + 0.5f) / (float)res * domain,
                ((float)z + 0.5f) / (float)res * domain);

            float4 add = new float4(0f);
            for (int kz = -1; kz <= 1; kz++)
            {
                for (int kx = -1; kx <= 1; kx++)
                {
                    float2 world = tileWorld + new float2((float)kx * domain, (float)kz * domain);
                    float2 uv = (world - new float2(feedbackOriginX, feedbackOriginZ)) / extent;
                    if (uv.x <= 0f || uv.x >= 1f || uv.y <= 0f || uv.y >= 1f) continue;
                    float4 fb = feedbackSurface.SampleLevel(uv, 0f);
                    float2 e = math.min(uv, 1f - uv);
                    float edge = math.saturate(math.min(e.x, e.y) * 24f);
                    add.x += fb.x * edge;
                    add.y += fb.y * edge;
                    add.z += fb.z * edge;
                    add.w += fb.w * edge;
                }
            }
            float4 field = simField[idx];
            field.x += add.x;
            field.y += add.y;
            field.z += add.z;
            field.w += add.w * math.max(foamGain, 0f);
            simField[idx] = field;
        }
    }
}
