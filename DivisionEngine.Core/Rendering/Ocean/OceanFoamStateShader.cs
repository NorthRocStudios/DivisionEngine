//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Plan A bounded persistent foam state: one R32F foam-coverage field advanced at
// 30 Hz by the host (RenderPipeline.OceanFoamState.cs). Camera-following,
// world-anchored window: texel (x,y) is world XZ = origin + (x+0.5,y+0.5)/res *
// domain. The semi-Lagrangian previous-state lookup uses the PREVIOUS frame's
// origin, so foam stays fixed in world space as the camera moves. Outside the
// previous window the lookup returns 0 (new window cells start empty).
//
// Source (Crest UpdateFoam.compute:82-102, MIT, clean-room translation):
//   J      = product_c lerp(1, J_c, w_c), raw per-cascade FFT displacement
//            Jacobian (disp.z) sampled at worldXZ, c0..c2; at High/Medium state
//            texel 0.25 m, c2..c5 are below the source LOD and carry as variance.
//   base   = saturate(CPU unresolved slope-variance RMS / 0.30)   // foamBase
//   src    = saturate(coverage - J + base * 0.12)   // our base is normalised RMS, not Crest's raw variance
//   add    = 5 * dt * strength * src
// Flow: wind drift = windDir * 0.03 * U10 * flow, capped at 4 m/s; velocity
// scaled by oceanFoamStateFlow. Fade: coverage *= max(0, 1 - fadePerS * dt).
// Reset (oceanFoamReset != 0) writes injection only and does not read prev.
//
// Exact binding contract (host: RenderPipeline.OceanFoamState.cs):
//   kernel Execute [Kernel(8,8,1)], Dispatch2D(oceanFoamResolution, oceanFoamResolution)
//   SRV t0 oceanSpectrumDisp0, t1 oceanSpectrumDisp1, t2 oceanSpectrumDisp2
//   SRV t3 oceanFoamStatePrev (R32F), UAV u0 oceanFoamStateNext (R32F)
//   uniforms: oceanFoamResolution, oceanFoamReset, oceanFoamDomainM,
//     oceanFoamOriginX/Z, oceanFoamPrevOriginX/Z, oceanFoamDt,
//     oceanFoamStateCoverage, oceanFoamStateStrength, oceanFoamStateFadePerS,
//     oceanFoamStateFlow, oceanFoamStateFoamBase, oceanFoamStateWeight0/1/2,
//     oceanFoamStateU10, oceanSpectrumTile0/1/2, oceanSpectrumHalfTexel0/1/2,
//     oceanSpectrumXform0/1/2, oceanGlitterWindDir.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>Plan A persistent foam state update kernel (R32F coverage, 30 Hz).</summary>
    [Shader]
    public struct OceanFoamStateShader
    {
        /// <summary>Square state grid resolution (High 1024, Medium 512).</summary>
        public int oceanFoamResolution;
        /// <summary>Non-zero = reset frame: write injection only, ignore previous state.</summary>
        public int oceanFoamReset;
        /// <summary>Square window side in metres (High 256, Medium 128).</summary>
        public float oceanFoamDomainM;
        /// <summary>This step's window origin X in world metres.</summary>
        public float oceanFoamOriginX;
        /// <summary>This step's window origin Z in world metres.</summary>
        public float oceanFoamOriginZ;
        /// <summary>Previous state window origin X (semi-Lagrangian lookup).</summary>
        public float oceanFoamPrevOriginX;
        /// <summary>Previous state window origin Z.</summary>
        public float oceanFoamPrevOriginZ;
        /// <summary>Simulation step in seconds (host: 1/30; clamped to 0.05 here).</summary>
        public float oceanFoamDt;
        /// <summary>Raw-Jacobian threshold (Crest _WaveFoamCoverage; calibrated 0.65 default for our J distribution).</summary>
        public float oceanFoamStateCoverage;
        /// <summary>Whitecap injection strength (Crest _WaveFoamStrength; calibrated 1.3 default).</summary>
        public float oceanFoamStateStrength;
        /// <summary>Coverage fade rate in 1/s (Crest _FoamFadeRate; 0.8 default).</summary>
        public float oceanFoamStateFadePerS;
        /// <summary>Advection gain on the wind-drift flow (0 = stationary foam).</summary>
        public float oceanFoamStateFlow;
        /// <summary>CPU-normalised unresolved variance foamBase 0..1 (c2..c5 slope variance).</summary>
        public float oceanFoamStateFoamBase;
        /// <summary>c0 raw-Jacobian weight for the state source LOD.</summary>
        public float oceanFoamStateWeight0;
        /// <summary>c1 raw-Jacobian weight for the state source LOD.</summary>
        public float oceanFoamStateWeight1;
        /// <summary>c2 raw-Jacobian weight (0 at the 0.25 m state texel; variance carries it).</summary>
        public float oceanFoamStateWeight2;
        /// <summary>Resolved U10 wind speed (m/s) for wind-drift advection.</summary>
        public float oceanFoamStateU10;
        /// <summary>Cascade 0 world tile in metres.</summary>
        public float oceanSpectrumTile0;
        /// <summary>Cascade 1 world tile in metres.</summary>
        public float oceanSpectrumTile1;
        /// <summary>Cascade 2 world tile in metres.</summary>
        public float oceanSpectrumTile2;
        /// <summary>Cascade 0 half texel in UV.</summary>
        public float oceanSpectrumHalfTexel0;
        /// <summary>Cascade 1 half texel in UV.</summary>
        public float oceanSpectrumHalfTexel1;
        /// <summary>Cascade 2 half texel in UV.</summary>
        public float oceanSpectrumHalfTexel2;
        /// <summary>Cascade 0 sampling transform (axisCos, axisSin, alongScale, widthScale).</summary>
        public float4 oceanSpectrumXform0;
        /// <summary>Cascade 1 sampling transform.</summary>
        public float4 oceanSpectrumXform1;
        /// <summary>Cascade 2 sampling transform.</summary>
        public float4 oceanSpectrumXform2;
        /// <summary>Resolved wind heading in XZ (unit; 0 deg = +X, 90 = +Z).</summary>
        public float2 oceanGlitterWindDir;

        /// <summary>Cascade 0 displacement (Dx, Dz, raw J, 0); SRV.</summary>
        [ShaderResource] public Texture2D<float4> oceanSpectrumDisp0;
        /// <summary>Cascade 1 displacement; SRV.</summary>
        [ShaderResource] public Texture2D<float4> oceanSpectrumDisp1;
        /// <summary>Cascade 2 displacement; SRV.</summary>
        [ShaderResource] public Texture2D<float4> oceanSpectrumDisp2;
        /// <summary>Previous R32F foam coverage (read-only); SRV.</summary>
        [ShaderResource] public Texture2D<float> oceanFoamStatePrev;
        /// <summary>Next R32F foam coverage (write-only); UAV.</summary>
        [ShaderResource] public RWTexture2D<float> oceanFoamStateNext;

        /// <summary>Raw per-cascade J product + variance source, fade and wind-drift advection.</summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int res = oceanFoamResolution;
            if (res <= 0) return;
            int x = (int)id.x;
            int y = (int)id.y;
            if (x >= res || y >= res) return;
            int2 texel = new int2(x, y);
            float invRes = 1f / (float)res;
            float domain = math.max(oceanFoamDomainM, 1f);
            float2 curOrigin = new float2(oceanFoamOriginX, oceanFoamOriginZ);
            float2 prevOrigin = new float2(oceanFoamPrevOriginX, oceanFoamPrevOriginZ);
            float2 worldXZ = curOrigin + new float2((float)x + 0.5f, (float)y + 0.5f) * invRes * domain;

            // Raw displacement Jacobian: product of per-cascade disp.z, weighted at the
            // state source LOD. c2 is usually below the 0.25 m source texel (weight 0) and
            // its slope variance is folded into foamBase by the host.
            float j = 1f;
            if (oceanFoamStateWeight0 > 0f)
                j *= math.lerp(1f, SampleDisp0(worldXZ).z, oceanFoamStateWeight0);
            if (oceanFoamStateWeight1 > 0f)
                j *= math.lerp(1f, SampleDisp1(worldXZ).z, oceanFoamStateWeight1);
            if (oceanFoamStateWeight2 > 0f)
                j *= math.lerp(1f, SampleDisp2(worldXZ).z, oceanFoamStateWeight2);
            if (!(j > -1e30f) || !(j < 1e30f)) j = 1f;

            float foamBase = math.saturate(oceanFoamStateFoamBase);
            // foamBase here is a normalised unresolved slope RMS (0..1), much larger than
            // Crest's raw AnimatedWaves.w variance; calibrated so the foam source stays
            // discrete around J < coverage instead of lifting the whole sea.
            float source = math.saturate(oceanFoamStateCoverage - j + foamBase * 0.12f);
            float dt = math.clamp(oceanFoamDt, 0f, 0.05f);
            float add = 5f * dt * math.max(oceanFoamStateStrength, 0f) * source;

            float coverage;
            if (oceanFoamReset != 0)
            {
                // Reset = injection only: deterministic first frame, no blank pop.
                coverage = math.saturate(add);
            }
            else
            {
                // World-space wind drift, capped at 4 m/s, then semi-Lagrangian lookup.
                float2 wd = oceanGlitterWindDir;
                float wl = math.length(wd);
                if (wl > 1e-4f) wd = wd / wl;
                else wd = new float2(0.70710677f, 0.70710677f);
                float2 vel = wd * (0.03f * math.max(oceanFoamStateU10, 0f) * math.max(oceanFoamStateFlow, 0f));
                float v2 = math.dot(vel, vel);
                if (v2 > 16f) vel *= 4f / math.sqrt(v2);
                float2 prevXZ = worldXZ - vel * dt;
                float2 uvPrev = (prevXZ - prevOrigin) / domain;
                float prev = SampleFoamStatePrev(uvPrev);
                float fade = math.max(0f, 1f - math.max(oceanFoamStateFadePerS, 0f) * dt);
                coverage = math.saturate(prev * fade + add);
            }
            if (!(coverage >= 0f)) coverage = 0f;
            oceanFoamStateNext[texel] = coverage;
        }

        // ------------------------------------------------------------------------
        // FFT cascade sampling (mirrors OceanSeascapeShader.SampleSpectrumDisp).
        // ------------------------------------------------------------------------

        /// <summary>World XZ to cascade texture space before the base-tile origin offset.</summary>
        private static float2 SpectrumLocalXZ(float2 worldXZ, float4 xform)
        {
            float par = worldXZ.x * xform.x + worldXZ.y * xform.y;
            float perp = -worldXZ.x * xform.y + worldXZ.y * xform.x;
            return new float2(par / math.max(xform.z, 1e-4f), perp / math.max(xform.w, 1e-4f));
        }

        /// <summary>Periodic world-anchored cascade UV with a half-texel centre offset.</summary>
        private static float2 SpectrumUv(float2 worldXZ, float tile, float halfTexel)
        {
            float invTile = 1f / math.max(tile, 1e-3f);
            return new float2(math.frac(worldXZ.x * invTile + halfTexel),
                math.frac(worldXZ.y * invTile + halfTexel));
        }

        /// <summary>World-space tile origin offset per cascade (mirrors OceanSpectrumCascades.TileOriginFraction).</summary>
        private static float2 SpectrumOriginXZ(int cascade, float tile)
        {
            float2 f = new float2(0.283f, 0.711f);
            if (cascade == 0) f = new float2(0.500f, 0.500f);
            else if (cascade == 1) f = new float2(0.371f, 0.643f);
            else if (cascade == 2) f = new float2(0.719f, 0.183f);
            return f * math.max(tile, 1e-3f);
        }

        private float4 SampleDisp0(float2 worldXZ)
        {
            float2 specPos = SpectrumLocalXZ(worldXZ, oceanSpectrumXform0) - SpectrumOriginXZ(0, oceanSpectrumTile0);
            return oceanSpectrumDisp0.SampleLevel(SpectrumUv(specPos, oceanSpectrumTile0, oceanSpectrumHalfTexel0), 0f);
        }

        private float4 SampleDisp1(float2 worldXZ)
        {
            float2 specPos = SpectrumLocalXZ(worldXZ, oceanSpectrumXform1) - SpectrumOriginXZ(1, oceanSpectrumTile1);
            return oceanSpectrumDisp1.SampleLevel(SpectrumUv(specPos, oceanSpectrumTile1, oceanSpectrumHalfTexel1), 0f);
        }

        private float4 SampleDisp2(float2 worldXZ)
        {
            float2 specPos = SpectrumLocalXZ(worldXZ, oceanSpectrumXform2) - SpectrumOriginXZ(2, oceanSpectrumTile2);
            return oceanSpectrumDisp2.SampleLevel(SpectrumUv(specPos, oceanSpectrumTile2, oceanSpectrumHalfTexel2), 0f);
        }

        /// <summary>
        /// Manual bilinear read of the previous R32F state. UV is clamped before the
        /// texel-centre mapping (i + 0.5)/res; outside [0,1] returns 0 so cells revealed
        /// by camera motion start empty instead of smearing the old window edge.
        /// </summary>
        private float SampleFoamStatePrev(float2 uv)
        {
            int res = oceanFoamResolution;
            if (res < 2) return 0f;
            if (!(uv.x >= 0f) || !(uv.x <= 1f) || !(uv.y >= 0f) || !(uv.y <= 1f)) return 0f;
            float2 coord = uv * (float)res - new float2(0.5f, 0.5f);
            float fx = math.floor(coord.x);
            float fy = math.floor(coord.y);
            int x0 = (int)fx;
            int y0 = (int)fy;
            float tx = coord.x - fx;
            float ty = coord.y - fy;
            int x1 = math.min(x0 + 1, res - 1);
            int y1 = math.min(y0 + 1, res - 1);
            x0 = math.max(x0, 0);
            y0 = math.max(y0, 0);
            float c00 = oceanFoamStatePrev[new int2(x0, y0)];
            float c10 = oceanFoamStatePrev[new int2(x1, y0)];
            float c01 = oceanFoamStatePrev[new int2(x0, y1)];
            float c11 = oceanFoamStatePrev[new int2(x1, y1)];
            float top = math.lerp(c00, c10, tx);
            float bottom = math.lerp(c01, c11, tx);
            return math.lerp(top, bottom, ty);
        }
    }
}
