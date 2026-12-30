//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Unified Crest Foam persistent history: one R32F foam-source field advanced at
// 30 Hz by the host (RenderPipeline.OceanFoamState.cs). Camera-following,
// world-anchored window: texel (x,y) is world XZ = origin + (x+0.5,y+0.5)/res *
// domain. The semi-Lagrangian previous-state lookup uses the PREVIOUS frame's
// origin, so foam stays fixed in world space as the camera moves. Outside the
// previous window the lookup returns 0 (new window cells start empty).
//
// Source (Crest UpdateFoam.compute:82-102, MIT; extended to all wave bands):
//   - c0-c2: FFT surface fold (Surf.w), height x steepness breaking source
//     using the same crest/slope controls as the stateless surface path;
//   - c3-c5: normal-only detail slopes feed the local micro-crest source;
//   - unresolved variance (foamBase) lifts the source where footprint has
//     faded the finest cascades;
//   - the coverage target applies the same open-patch gate as the surface;
//     at high coverage a patterned fill makes foam near-total with sparse holes.
// Flow: wind drift = windDir * 0.06 * U10 * oceanFoamDrift, capped at 4 m/s.
// Fade: coverage *= max(0, 1 - oceanFoamFadePerS * dt). Reset writes injection
// only and does not read prev.
//
// Exact binding contract (host: RenderPipeline.OceanFoamState.cs):
//   kernel Execute [Kernel(8,8,1)], Dispatch2D(oceanFoamResolution, oceanFoamResolution)
//   SRV t0..t5 oceanSpectrumSurf0..5, SRV t6 oceanFoamStatePrev (R32F),
//   UAV u0 oceanFoamStateNext (R32F)
//   uniforms: oceanFoamResolution, oceanFoamReset, oceanFoamDomainM,
//     oceanFoamOriginX/Z, oceanFoamPrevOriginX/Z, oceanFoamDt,
//     oceanFoamCoverage, oceanFoamStrength, oceanFoamFadePerS, oceanFoamDrift,
//     oceanFoamSeaAmp, oceanFoamCrestStart/Span, oceanFoamSlopeStart/Full,
//     oceanFoamThreshold/Softness, oceanSpectrumFoldFoam, oceanFoamFoamBase,
//     oceanFoamU10, oceanFoamWeight0..5, oceanSpectrumTile0..5,
//     oceanSpectrumHalfTexel0..5, oceanSpectrumXform0..5, oceanGlitterWindDir.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>Unified Crest Foam persistent source history update kernel (R32F, 30 Hz).</summary>
    [Shader]
    public struct OceanFoamStateShader
    {
        /// <summary>Square state grid resolution (High 2048, Medium 512, Low 256).</summary>
        public int oceanFoamResolution;
        /// <summary>Non-zero = reset frame: write injection only, ignore previous state.</summary>
        public int oceanFoamReset;
        /// <summary>Square window side in metres (High 512, Medium 256, Low 128).</summary>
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
        /// <summary>Foam coverage target 0..1 (same value as the surface coverage gate).</summary>
        public float oceanFoamCoverage;
        /// <summary>Whitecap injection gain (Crest _WaveFoamStrength-like; calibrated 1.3).</summary>
        public float oceanFoamStrength;
        /// <summary>Foam history fade rate in 1/s (Crest _FoamFadeRate; default 0.8).</summary>
        public float oceanFoamFadePerS;
        /// <summary>Advection gain on the wind-drift flow (0 = stationary history).</summary>
        public float oceanFoamDrift;
        /// <summary>Crest reference amplitude in metres (0.6 * waveScale * Hs/1.2 * autoScale).</summary>
        public float oceanFoamSeaAmp;
        /// <summary>Crest height where crest x steepness breaking starts, in crest-reference units.</summary>
        public float oceanFoamCrestStart;
        /// <summary>Crest height span for the crest x steepness breaking source.</summary>
        public float oceanFoamCrestSpan;
        /// <summary>Shaded normal-slope magnitude where the slope source starts.</summary>
        public float oceanFoamSlopeStart;
        /// <summary>Shaded normal-slope magnitude where the slope source saturates.</summary>
        public float oceanFoamSlopeFull;
        /// <summary>Optional threshold on the combined breaking source (0 = off).</summary>
        public float oceanFoamThreshold;
        /// <summary>Softness of the optional breaking-source threshold.</summary>
        public float oceanFoamSoftness;
        /// <summary>Fold-to-foam strength in spectral modes.</summary>
        public float oceanSpectrumFoldFoam;
        /// <summary>Normalised unresolved slope-variance RMS 0..1 (foamBase).</summary>
        public float oceanFoamFoamBase;
        /// <summary>Resolved U10 wind speed (m/s) for wind-drift advection.</summary>
        public float oceanFoamU10;
        /// <summary>c0 height RMS for local-crest detection.</summary>
        public float oceanFoamHeightSigma0;
        /// <summary>c1 height RMS for local-crest detection.</summary>
        public float oceanFoamHeightSigma1;
        /// <summary>c2 height RMS for local-crest detection.</summary>
        public float oceanFoamHeightSigma2;
        /// <summary>c0 normal-slope RMS for local-crest steepness.</summary>
        public float oceanFoamSlopeRms0;
        /// <summary>c1 normal-slope RMS for local-crest steepness.</summary>
        public float oceanFoamSlopeRms1;
        /// <summary>c2 normal-slope RMS for local-crest steepness.</summary>
        public float oceanFoamSlopeRms2;
        /// <summary>c0..c5 source LOD weights (resolved fraction of each band at the state texel).</summary>
        public float oceanFoamWeight0;
        /// <summary>c1 source LOD weight.</summary>
        public float oceanFoamWeight1;
        /// <summary>c2 source LOD weight.</summary>
        public float oceanFoamWeight2;
        /// <summary>c3 source LOD weight.</summary>
        public float oceanFoamWeight3;
        /// <summary>c4 source LOD weight.</summary>
        public float oceanFoamWeight4;
        /// <summary>c5 source LOD weight.</summary>
        public float oceanFoamWeight5;
        /// <summary>Cascade 0 world tile in metres.</summary>
        public float oceanSpectrumTile0;
        /// <summary>Cascade 1 world tile in metres.</summary>
        public float oceanSpectrumTile1;
        /// <summary>Cascade 2 world tile in metres.</summary>
        public float oceanSpectrumTile2;
        /// <summary>Cascade 3 world tile in metres.</summary>
        public float oceanSpectrumTile3;
        /// <summary>Cascade 4 world tile in metres.</summary>
        public float oceanSpectrumTile4;
        /// <summary>Cascade 5 world tile in metres.</summary>
        public float oceanSpectrumTile5;
        /// <summary>Cascade 0 half texel in UV.</summary>
        public float oceanSpectrumHalfTexel0;
        /// <summary>Cascade 1 half texel in UV.</summary>
        public float oceanSpectrumHalfTexel1;
        /// <summary>Cascade 2 half texel in UV.</summary>
        public float oceanSpectrumHalfTexel2;
        /// <summary>Cascade 3 half texel in UV.</summary>
        public float oceanSpectrumHalfTexel3;
        /// <summary>Cascade 4 half texel in UV.</summary>
        public float oceanSpectrumHalfTexel4;
        /// <summary>Cascade 5 half texel in UV.</summary>
        public float oceanSpectrumHalfTexel5;
        /// <summary>Cascade 0 sampling transform (axisCos, axisSin, alongScale, widthScale).</summary>
        public float4 oceanSpectrumXform0;
        /// <summary>Cascade 1 sampling transform.</summary>
        public float4 oceanSpectrumXform1;
        /// <summary>Cascade 2 sampling transform.</summary>
        public float4 oceanSpectrumXform2;
        /// <summary>Cascade 3 sampling transform.</summary>
        public float4 oceanSpectrumXform3;
        /// <summary>Cascade 4 sampling transform.</summary>
        public float4 oceanSpectrumXform4;
        /// <summary>Cascade 5 sampling transform.</summary>
        public float4 oceanSpectrumXform5;
        /// <summary>Resolved wind heading in XZ (unit; 0 deg = +X, 90 = +Z).</summary>
        public float2 oceanGlitterWindDir;

        /// <summary>Cascade 0 surface: (h, nsx, nsz, fold); SRV.</summary>
        [ShaderResource] public Texture2D<float4> oceanSpectrumSurf0;
        /// <summary>Cascade 1 surface; SRV.</summary>
        [ShaderResource] public Texture2D<float4> oceanSpectrumSurf1;
        /// <summary>Cascade 2 surface; SRV.</summary>
        [ShaderResource] public Texture2D<float4> oceanSpectrumSurf2;
        /// <summary>Cascade 3 surface (normal-only detail); SRV.</summary>
        [ShaderResource] public Texture2D<float4> oceanSpectrumSurf3;
        /// <summary>Cascade 4 surface (normal-only detail); SRV.</summary>
        [ShaderResource] public Texture2D<float4> oceanSpectrumSurf4;
        /// <summary>Cascade 5 surface (normal-only detail); SRV.</summary>
        [ShaderResource] public Texture2D<float4> oceanSpectrumSurf5;
        /// <summary>Previous R32F foam source history (read-only); SRV.</summary>
        [ShaderResource] public Texture2D<float> oceanFoamStatePrev;
        /// <summary>Next R32F foam source history (write-only); UAV.</summary>
        [ShaderResource] public RWTexture2D<float> oceanFoamStateNext;

        /// <summary>All-band breaking/fill source, fade and wind-drift advection.</summary>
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
            float coverage = math.saturate(oceanFoamCoverage);
            float crestCut = math.lerp(1.55f, 1.20f, coverage);

            // ---- wave-band sample: c0-c2 carry geometry/fold, c3-c5 carry micro slopes ----
            float h = 0f;
            float macroNsx = 0f;
            float macroNsz = 0f;
            float microNsx = 0f;
            float microNsz = 0f;
            float fold = 0f;
            float localCrest = 0f;
            if (oceanFoamWeight0 > 0f)
            {
                float4 s = SampleSurf0(worldXZ);
                h += oceanFoamWeight0 * s.x;
                macroNsx += oceanFoamWeight0 * s.y;
                macroNsz += oceanFoamWeight0 * s.z;
                fold = math.max(fold, oceanFoamWeight0 * s.w);
                float crestN = math.smoothstep(crestCut, crestCut + 0.60f, s.x / math.max(oceanFoamHeightSigma0, 0.02f));
                float steepN = math.smoothstep(0.55f, 1.75f,
                    math.length(new float2(s.y, s.z)) / math.max(oceanFoamSlopeRms0, 0.05f));
                localCrest = math.max(localCrest,
                    crestN * (0.40f + 0.60f * math.max(steepN, s.w * 1.2f)) * math.saturate(oceanFoamWeight0));
            }
            if (oceanFoamWeight1 > 0f)
            {
                float4 s = SampleSurf1(worldXZ);
                h += oceanFoamWeight1 * s.x;
                macroNsx += oceanFoamWeight1 * s.y;
                macroNsz += oceanFoamWeight1 * s.z;
                fold = math.max(fold, oceanFoamWeight1 * s.w);
                float crestN = math.smoothstep(crestCut, crestCut + 0.60f, s.x / math.max(oceanFoamHeightSigma1, 0.02f));
                float steepN = math.smoothstep(0.55f, 1.75f,
                    math.length(new float2(s.y, s.z)) / math.max(oceanFoamSlopeRms1, 0.05f));
                localCrest = math.max(localCrest,
                    crestN * (0.40f + 0.60f * math.max(steepN, s.w * 1.2f)) * math.saturate(oceanFoamWeight1));
            }
            if (oceanFoamWeight2 > 0f)
            {
                float4 s = SampleSurf2(worldXZ);
                h += oceanFoamWeight2 * s.x;
                macroNsx += oceanFoamWeight2 * s.y;
                macroNsz += oceanFoamWeight2 * s.z;
                fold = math.max(fold, oceanFoamWeight2 * s.w);
                float crestN = math.smoothstep(crestCut, crestCut + 0.60f, s.x / math.max(oceanFoamHeightSigma2, 0.02f));
                float steepN = math.smoothstep(0.55f, 1.75f,
                    math.length(new float2(s.y, s.z)) / math.max(oceanFoamSlopeRms2, 0.05f));
                localCrest = math.max(localCrest,
                    crestN * (0.40f + 0.60f * math.max(steepN, s.w * 1.2f)) * math.saturate(oceanFoamWeight2));
            }
            if (oceanFoamWeight3 > 0f)
            {
                float4 s = SampleSurf3(worldXZ);
                microNsx += oceanFoamWeight3 * s.y;
                microNsz += oceanFoamWeight3 * s.z;
            }
            if (oceanFoamWeight4 > 0f)
            {
                float4 s = SampleSurf4(worldXZ);
                microNsx += oceanFoamWeight4 * s.y;
                microNsz += oceanFoamWeight4 * s.z;
            }
            if (oceanFoamWeight5 > 0f)
            {
                float4 s = SampleSurf5(worldXZ);
                microNsx += oceanFoamWeight5 * s.y;
                microNsz += oceanFoamWeight5 * s.z;
            }
            if (!(h > -1e30f) || !(h < 1e30f)) h = 0f;
            if (!(fold >= 0f) || !(fold < 1e30f)) fold = 0f;

            // ---- breaking source: same crest/slope/fold model as the surface, plus all bands ----
            float seaAmp = math.max(oceanFoamSeaAmp, 1e-3f);
            float crestStart = math.max(oceanFoamCrestStart, 0f);
            float crestSpan = math.max(oceanFoamCrestSpan, 1e-3f);
            float slopeStart = math.max(oceanFoamSlopeStart, 0f);
            float slopeSpan = math.max(oceanFoamSlopeFull - slopeStart, 0.01f);
            float crestT = math.saturate((h - crestStart * seaAmp) / math.max(crestSpan * seaAmp, 1e-3f));
            float steepT = math.saturate((math.length(new float2(macroNsx, macroNsz)) - slopeStart) / slopeSpan);
            float microT = math.saturate((math.length(new float2(microNsx, microNsz)) - slopeStart) / slopeSpan);
            float crestWide = math.saturate((h - 0.45f * crestStart * seaAmp) /
                math.max(1.35f * crestSpan * seaAmp, 1e-3f));
            float faceBreak = crestWide * math.saturate(steepT * 1.2f);
            float foldTerm = math.saturate(fold * oceanSpectrumFoldFoam);
            // Every band contributes: fold/crest/steepness for the geometric bands, the
            // micro-slope source for the normal-only detail bands, and unresolved variance
            // for whatever the state texel cannot resolve. The local micro term is not
            // gated by the tall-crest height so smaller crests intersperse on their own.
            float microBreak = microT * (0.55f + 0.45f * steepT);
            float breakCore = math.saturate(math.max(math.max(foldTerm, crestT * steepT),
                math.max(0.35f * faceBreak, math.max(0.90f * localCrest, 0.50f * microBreak))));
            float foamBase = math.saturate(oceanFoamFoamBase);
            breakCore = math.saturate(breakCore + 0.22f * foamBase * math.max(localCrest, crestT * crestWide));
            if (oceanFoamThreshold > 0f)
                breakCore *= math.smoothstep(oceanFoamThreshold, oceanFoamThreshold + math.max(oceanFoamSoftness, 0.01f), breakCore);

            float tGate = (1f - coverage) * 0.22f;
            float env = coverage >= 0.995f ? 1f : math.smoothstep(tGate, tGate + 0.14f, breakCore);
            // The history only remembers real breaking (all-band breaking source, gated by
            // coverage). The near-total high-coverage field is applied in the surface pass;
            // keeping history wave-driven means trails/backs stay distinct from the fill and
            // the fill cannot wash the whole field to a uniform old value.
            float source = math.saturate(breakCore * env);
            // Cubic injection keeps weak/local crest signals from accumulating into a uniform
            // old-foam blanket (equilibrium ~8.1*source with strength 1.3 and fade 0.8/s);
            // strong crests still fill the history quickly and leave trails behind.
            source = source * source * source;

            float dt = math.clamp(oceanFoamDt, 0f, 0.05f);
            float add = 5f * dt * math.max(oceanFoamStrength, 0f) * source;

            if (oceanFoamReset != 0)
            {
                // Reset = injection only: deterministic first frame, no blank pop.
                coverage = math.saturate(add);
            }
            else
            {
                float2 wd = oceanGlitterWindDir;
                float wl = math.length(wd);
                if (wl > 1e-4f) wd = wd / wl;
                else wd = new float2(0.70710677f, 0.70710677f);
                float2 vel = wd * (0.06f * math.max(oceanFoamU10, 0f) * math.max(oceanFoamDrift, 0f));
                float v2 = math.dot(vel, vel);
                if (v2 > 16f) vel *= 4f / math.sqrt(v2);
                float2 prevXZ = worldXZ - vel * dt;
                float2 uvPrev = (prevXZ - prevOrigin) / domain;
                float prev = SampleFoamStatePrev(uvPrev);
                float fade = math.max(0f, 1f - math.max(oceanFoamFadePerS, 0f) * dt);
                coverage = math.saturate(prev * fade + add);
            }
            if (!(coverage >= 0f)) coverage = 0f;
            oceanFoamStateNext[texel] = coverage;
        }

        // ------------------------------------------------------------------------
        // FFT cascade sampling (mirrors OceanSeascapeShader.SampleSpectrumSurf).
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

        private float4 SampleSurf0(float2 worldXZ)
        {
            float2 specPos = SpectrumLocalXZ(worldXZ, oceanSpectrumXform0) - SpectrumOriginXZ(0, oceanSpectrumTile0);
            return oceanSpectrumSurf0.SampleLevel(SpectrumUv(specPos, oceanSpectrumTile0, oceanSpectrumHalfTexel0), 0f);
        }

        private float4 SampleSurf1(float2 worldXZ)
        {
            float2 specPos = SpectrumLocalXZ(worldXZ, oceanSpectrumXform1) - SpectrumOriginXZ(1, oceanSpectrumTile1);
            return oceanSpectrumSurf1.SampleLevel(SpectrumUv(specPos, oceanSpectrumTile1, oceanSpectrumHalfTexel1), 0f);
        }

        private float4 SampleSurf2(float2 worldXZ)
        {
            float2 specPos = SpectrumLocalXZ(worldXZ, oceanSpectrumXform2) - SpectrumOriginXZ(2, oceanSpectrumTile2);
            return oceanSpectrumSurf2.SampleLevel(SpectrumUv(specPos, oceanSpectrumTile2, oceanSpectrumHalfTexel2), 0f);
        }

        private float4 SampleSurf3(float2 worldXZ)
        {
            float2 specPos = SpectrumLocalXZ(worldXZ, oceanSpectrumXform3) - SpectrumOriginXZ(3, oceanSpectrumTile3);
            return oceanSpectrumSurf3.SampleLevel(SpectrumUv(specPos, oceanSpectrumTile3, oceanSpectrumHalfTexel3), 0f);
        }

        private float4 SampleSurf4(float2 worldXZ)
        {
            float2 specPos = SpectrumLocalXZ(worldXZ, oceanSpectrumXform4) - SpectrumOriginXZ(4, oceanSpectrumTile4);
            return oceanSpectrumSurf4.SampleLevel(SpectrumUv(specPos, oceanSpectrumTile4, oceanSpectrumHalfTexel4), 0f);
        }

        private float4 SampleSurf5(float2 worldXZ)
        {
            float2 specPos = SpectrumLocalXZ(worldXZ, oceanSpectrumXform5) - SpectrumOriginXZ(5, oceanSpectrumTile5);
            return oceanSpectrumSurf5.SampleLevel(SpectrumUv(specPos, oceanSpectrumTile5, oceanSpectrumHalfTexel5), 0f);
        }

        /// <summary>
        /// Manual bilinear read of the previous R32F history. UV is clamped before the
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
