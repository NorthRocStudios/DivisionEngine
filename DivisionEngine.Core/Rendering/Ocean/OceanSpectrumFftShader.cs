//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// ============================================================================
// Spectral ocean FFT cascade generator (six cascades, 8 real fields).
// Host: RenderPipeline.OceanSpectrum.cs (binds every field by the names below).
// CPU reference: OceanSpectrum.cs (same formulas, same operation order).
// ============================================================================
//
// KERNELS / DISPATCH CONTRACT
// ---------------------------
// OceanSpectrumFftShader: kernels BuildSpectrum, FftRows, FftColumns, Finalize.
//   * BuildSpectrum [Kernel(8,8,1)], Dispatch2D(N, N): evaluates the time-advanced
//     spectrum for one cascade and writes both packed complex pairs immediately:
//       scratchA = (pair0 = (h, Dx_un) x/y, pair1 = (Dz_un, h_x) z/w)
//       scratchB = (pair2 = (h_z, Dxx_un) x/y, pair3 = (Dzz_un, Dxz_un) z/w)
//   * FftRows [Kernel(8,8,1)], host Dispatch(kernel, N, 1, 1): one 64-thread group
//     per row, in-place unnormalised +i radix-2 DIT inverse DFT of all four complex
//     pairs through shared memory (two pairs per batch; scratchA then scratchB).
//   * FftColumns [Kernel(8,8,1)], host Dispatch(kernel, N, 1, 1): one group per
//     column, in-place. A separate dispatch, so the matrix transpose is the texture
//     itself (rows read x, columns read y).
//   * Finalize [Kernel(8,8,1)], Dispatch2D(N, N): reads A = (h, Dx_un, Dz_un, h_x)
//     and B = (h_z, Dxx_un, Dzz_un, Dxz_un), applies the per-cascade chop, computes
//     the displacement Jacobian, fold and world normal slopes, and writes
//       dispTarget = (Dx, Dz, J, 0)
//       surfTarget = (h, nsx, nsz, fold).
//
// PACKING (confirmed against the CPU reference; the archived spike's pair1 had the
// opposite sign and was not used):
//   hhat(k,t) = h0(k) e^{-i w t} + conj(h0(-k)) e^{+i w t}, w = sqrt(g k)
//   pair0 F = hhat * (1 - kx/k)              -> (h, Dx_un)
//   pair1 F = hhat * (-kx + i kz/k)          -> (Dz_un, h_x)      [= i hhat (i kx + kz/k)]
//   pair2 F = i hhat * (kz - kx^2/k)         -> (h_z, Dxx_un)
//   pair3 F = hhat * (-kz^2/k - i kx kz/k)   -> (Dzz_un, Dxz_un)
// With the +i inverse DFT, h = A cos(kx) gives Dx = -A sin(kx), h_x = -Ak sin(kx),
// Dxx = -Ak cos(kx), so J < 1 at crests when chop*A*k is large.
//
// SPECTRUM
// --------
// Six cascades: c0 long swell, c1 wind sea, c2 ripple, c3..c5 normal-only detail
// (complementary partition-of-unity masks, high-pass cut wavelengths
// 25, 5, 0.5, 0.15, 0.05, 0.02 m, smooth edge e = 0.15):
//   m0 = 1 - hp(25); m1 = hp(25)(1 - hp(5)); m2 = hp(5)(1 - hp(0.5));
//   m3 = hp(0.5)(1 - hp(0.15)); m4 = hp(0.15)(1 - hp(0.05));
//   m5 = hp(0.05)(1 - hp(0.02)); hp(l) = smoothstep(kcut*(1-e), kcut*(1+e), k).
// P(k) = windNorm * Pw_raw(k) + swellNorm * Ps_raw(k) (norms fold in gains,
// target variance and the unit swell split). Wind raw is JONSWAP / PM / Phillips
// with directional spreading; swell raw is always JONSWAP at 2*pi/SwellPeriodS.
// h0 = BoxMuller(hash(ix,iz,cascade,seed)) * sqrt(max(P*mask,0)) / sqrt(2).
// DC, both Nyquist lines and |k|^2 <= 1e-12 are zeroed. h0(-k) is the hash at the
// mirrored index (n-ix)&(n-1),(n-iz)&(n-1).
//
// UNIFORMS: resolution, cascade, seed, model, time, tile, windU10, fetchM,
// swellPeriodS, swellSpreadRad, alignment, turbulence, chop (per-cascade),
// foldStart, foldSoftness, windNorm, swellNorm, windDir, swellDir.
// RESOURCES: UAVs u0 scratchA, u1 scratchB, u2 dispTarget, u3 surfTarget.
// SHARED: float2[2560] = 2*N values (two complex lines at 0 and N) + N/2 roots at 2N.
// N is 128..1024 (Low 256, Medium 512, High 1024 geometric; detail 256/512); the
// roots table holds up to 512 entries. Two pairs are transformed at a time (scratchA
// then scratchB) so N=1024 stays under the 32 KB group-shared limit (20 KB here).
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// Six-cascade spectral FFT generator. Kernels: <c>BuildSpectrum</c>,
    /// <c>FftRows</c>, <c>FftColumns</c>, <c>Finalize</c> (all 8x8x1). Row and column
    /// passes are dispatched as N one-dimensional groups; all four complex pairs
    /// (8 real fields) transform in shared memory in two batches. Writes
    /// <c>dispTarget</c> = (Dx, Dz, J, 0) and <c>surfTarget</c> = (h, nsx, nsz, fold).
    /// </summary>
    [Shader]
    public struct OceanSpectrumFftShader
    {
        /// <summary>FFT grid size N: 256, 512 or 1024 (up to 1024; 128 also valid).</summary>
        public int resolution;
        /// <summary>Cascade index 0..3 (selects the complementary band mask).</summary>
        public int cascade;
        /// <summary>Ocean seed (integer hash input; independent of --seed).</summary>
        public int seed;
        /// <summary>Spectrum model: 0 = JONSWAP, 1 = Pierson-Moskowitz, 2 = Phillips.</summary>
        public int model;
        /// <summary>Ocean clock in seconds.</summary>
        public float time;
        /// <summary>FFT tile length L in metres; dk = 2*pi/L.</summary>
        public float tile;
        /// <summary>Wind U10 in m/s used for the spectral shape (already resolved).</summary>
        public float windU10;
        /// <summary>Wind fetch in metres (JONSWAP/PM peak period).</summary>
        public float fetchM;
        /// <summary>Swell peak period in seconds.</summary>
        public float swellPeriodS;
        /// <summary>Swell directional spread FWHM in radians.</summary>
        public float swellSpreadRad;
        /// <summary>Wind-sea directional alignment 0..1 (narrower lobe for larger values).</summary>
        public float alignment;
        /// <summary>Directional turbulence 0..1 (broadens the wind lobe).</summary>
        public float turbulence;
        /// <summary>Per-cascade choppiness (setup.CascadeChop[cascade]; c3 is normal-only = 0).</summary>
        public float chop;
        /// <summary>Jacobian where fold starts (J0).</summary>
        public float foldStart;
        /// <summary>Softness of the fold ramp.</summary>
        public float foldSoftness;
        /// <summary>Wind spectrum multiplier (folds target variance and gains).</summary>
        public float windNorm;
        /// <summary>Swell spectrum multiplier (folds target variance and gains).</summary>
        public float swellNorm;
        /// <summary>Wind heading unit vector in XZ (0 deg = +X, 90 = +Z).</summary>
        public float2 windDir;
        /// <summary>Swell heading unit vector in XZ (absolute).</summary>
        public float2 swellDir;
        /// <summary>Along-travel wavelength scale for this cascade (1 = base). Band/raw selection stays on the base grid.</summary>
        public float scaleAlong;
        /// <summary>Across-travel width scale for this cascade (1 = base).</summary>
        public float scaleWidth;
        /// <summary>Cascade wave-frame axis cosine; (1, 0) for isotropic scales, else c0 swell / c1..c5 wind.</summary>
        public float axisCos;
        /// <summary>Cascade wave-frame axis sine.</summary>
        public float axisSin;

        /// <summary>Scratch A: BuildSpectrum output, FftRows rows, FftColumns columns.</summary>
        [ShaderResource] public RWTexture2D<float4> scratchA;
        /// <summary>Scratch B: BuildSpectrum output, FftRows rows, FftColumns columns.</summary>
        [ShaderResource] public RWTexture2D<float4> scratchB;
        /// <summary>Output displacement + Jacobian: (Dx, Dz, J, 0).</summary>
        [ShaderResource] public RWTexture2D<float4> dispTarget;
        /// <summary>Output surface: (h, nsx, nsz, fold).</summary>
        [ShaderResource] public RWTexture2D<float4> surfTarget;

        /// <summary>Two N-point complex lines (at 0 and N) plus N/2 twiddle roots at 2N (N up to 1024).</summary>
        [GroupShared(2560)] public float2[] sharedLine;

        private const float TwoPi = 6.28318530717959f;
        private const float Gravity = 9.81f;
        private const float InvSqrt2 = 0.7071067811865476f;
        private const float BandEdge = 0.15f;
        private const float SwellGamma = 3.3f;
        private const float WindTailTilt = 1.5f;
        private const float MaxSlope = 8f;
        private const float MinJacobianDenom = 0.08f;

        // ---- deterministic hash / Box-Muller (same constants as the CPU reference) ----

        private static uint Hash32(uint x)
        {
            x ^= x >> 16;
            x *= 0x7feb352du;
            x ^= x >> 15;
            x *= 0x846ca68bu;
            x ^= x >> 16;
            return x;
        }

        private float2 Gaussian(int ix, int iz)
        {
            // mix = ix*0x9E3779B1 ^ iz*0x85EBCA77 ^ (seed*0xC2B2AE3D + (cascade+1)*0x9E3779B1)
            uint mix = ((uint)ix * 0x9E3779B1u) ^ ((uint)iz * 0x85EBCA77u)
                ^ ((uint)seed * 0xC2B2AE3Du + (uint)(cascade + 1) * 0x9E3779B1u);
            uint h = Hash32(mix);
            uint h2 = Hash32(h ^ 0x68E31DA4u);
            float u1 = ((float)h + 0.5f) / 4294967296f;
            float u2 = ((float)h2 + 0.5f) / 4294967296f;
            u1 = math.max(u1, 1e-7f);
            float radius = math.sqrt(-2f * math.log(u1));
            float angle = TwoPi * u2;
            return new float2(radius * math.cos(angle), radius * math.sin(angle));
        }

        // ---- directional spreading ----

        // delta wrapped to [-pi,pi] (equivalent to the CPU's WrapPi for headings).
        private static float WrapPi(float angle)
        {
            return angle - TwoPi * math.floor((angle + 3.14159265358979f) / TwoPi);
        }

        private float WindDirectional(float kx, float kz, float k)
        {
            float theta = math.atan2(kz, kx);
            float windAngle = math.atan2(windDir.y, windDir.x);
            float delta = WrapPi(theta - windAngle);
            float cosHalf = math.cos(0.5f * delta);
            float lobe = 0f;
            if (cosHalf > 0f)
            {
                float s = 0.5f + 31.5f * alignment * alignment;
                lobe = math.pow(cosHalf, 2f * s);
            }
            float iso = 0.35f * turbulence;
            return (1f - iso) * lobe + iso * 0.5f;
        }

        private float SwellSpreadExponent()
        {
            float c = math.cos(0.5f * swellSpreadRad);
            if (!(c > 0f) || c >= 1f) return 128f;
            float denom = 2f * math.log(c);
            if (!(denom < 0f)) return 128f;
            float s = -0.69314718f / denom;
            if (!(math.abs(s) < 1e30f)) return 128f;
            if (s < 1f) return 1f;
            if (s > 128f) return 128f;
            return s;
        }

        private float SwellDirectional(float kx, float kz, float k)
        {
            float theta = math.atan2(kz, kx);
            float swellAngle = math.atan2(swellDir.y, swellDir.x);
            float delta = WrapPi(theta - swellAngle);
            float cosHalf = math.cos(0.5f * delta);
            if (!(cosHalf > 0f)) return 0f;
            float s = SwellSpreadExponent();
            return math.pow(cosHalf, 2f * s);
        }

        // ---- raw 2D spectra (unit-normalised later by windNorm / swellNorm) ----

        private float PeakOmega()
        {
            if (!(windU10 > 1e-3f)) return 1e30f; // sentinel for +inf: no wind energy
            float t = Gravity * fetchM / (windU10 * windU10);
            float tp = 0.286f * (windU10 / Gravity) * math.pow(t, 1f / 3f);
            return tp > 0f ? TwoPi / tp : 1e30f;
        }

        // S = exp(-1.25*(omegaP/omega)^4) * gamma^r, divided by omega^5 (via w2*w2*omega).
        private static float JonswapShape(float omega, float omegaP, float gamma)
        {
            if (!(omega > 0f) || !(omegaP < 1e30f) || !(omegaP > 0f)) return 0f;
            float ratio = omegaP / omega;
            float ratio2 = ratio * ratio;
            float s = math.exp(-1.25f * ratio2 * ratio2);
            if (gamma > 1f)
            {
                float sigma = omega <= omegaP ? 0.07f : 0.09f;
                float d = (omega - omegaP) / (sigma * omegaP);
                s *= math.pow(gamma, math.exp(-0.5f * d * d));
            }
            float w2 = omega * omega;
            return s / (w2 * w2 * omega);
        }

        private float RawWind(float kx, float kz, float k)
        {
            float dir = WindDirectional(kx, kz, k);
            float shape;
            if (model == 2)
            {
                // Phillips: exp(-1/(k Lw)^2) / k^4 * exp(-k^2 ell^2) * D(theta).
                float lw = windU10 * windU10 / Gravity;
                if (!(lw > 0f)) return 0f;
                float t = k * lw;
                float k2 = k * k;
                shape = math.exp(-1f / (t * t)) / (k2 * k2) * math.exp(-k2 * 0.0625f);
            }
            else
            {
                // JONSWAP (gamma 3.3) / PM (gamma 1): S(omega) * omega / (2 k^2) * D(theta).
                float omega = math.sqrt(Gravity * k);
                float omegaP = PeakOmega();
                float gamma = model == 0 ? 3.3f : 1f;
                float sOmega = JonswapShape(omega, omegaP, gamma);
                // Wind-sea high-frequency chop tilt (JONSWAP/PM wind only; not swell, not Phillips).
                if (omega > omegaP) sOmega *= math.pow(omega / omegaP, WindTailTilt);
                shape = sOmega * omega / (2f * k * k);
            }
            return shape * dir;
        }

        private float RawSwell(float kx, float kz, float k)
        {
            // Swell is always JONSWAP (gamma 3.3) at omegaP = 2*pi/SwellPeriodS.
            float dir = SwellDirectional(kx, kz, k);
            if (dir <= 0f) return 0f;
            float omega = math.sqrt(Gravity * k);
            float omegaP = TwoPi / swellPeriodS;
            float shape = JonswapShape(omega, omegaP, SwellGamma) * omega / (2f * k * k);
            return shape * dir;
        }

        private float SpectrumAmplitude(float kx, float kz, float k, float mask)
        {
            float pm = 0f;
            if (windNorm != 0f)
            {
                float pw = RawWind(kx, kz, k);
                if (pw > 0f) pm += windNorm * pw;
            }
            if (swellNorm != 0f)
            {
                float ps = RawSwell(kx, kz, k);
                if (ps > 0f) pm += swellNorm * ps;
            }
            float pmMasked = pm * mask;
            if (!(pmMasked > 0f)) return 0f;
            return math.sqrt(pmMasked) * InvSqrt2;
        }

        // ---- complementary band masks ----

        private static float BandHp(float kcut, float k)
        {
            return math.smoothstep(kcut * (1f - BandEdge), kcut * (1f + BandEdge), k);
        }

        private static float BandMask(int c, float k)
        {
            float k25 = TwoPi / 25f;
            float k5 = TwoPi / 5f;
            float k05 = TwoPi / 0.5f;
            float k015 = TwoPi / 0.15f;
            float k005 = TwoPi / 0.05f;
            float k002 = TwoPi / 0.02f;
            if (c == 0) return 1f - BandHp(k25, k);
            if (c == 1) return BandHp(k25, k) * (1f - BandHp(k5, k));
            if (c == 2) return BandHp(k5, k) * (1f - BandHp(k05, k));
            if (c == 3) return BandHp(k05, k) * (1f - BandHp(k015, k));
            if (c == 4) return BandHp(k015, k) * (1f - BandHp(k005, k));
            return BandHp(k005, k) * (1f - BandHp(k002, k));
        }

        // ---- FFT helpers ----

        private static int FftLog2(int n)
        {
            int bits = 0;
            int v = n;
            while (v > 1)
            {
                v = v >> 1;
                bits++;
            }
            return bits;
        }

        private static int FftBitReverse(int value, int bits)
        {
            int result = 0;
            for (int i = 0; i < bits; i++)
            {
                result = (result << 1) | (value & 1);
                value = value >> 1;
            }
            return result;
        }

        // ---- kernels ----

        /// <summary>
        /// Builds the time-advanced spectrum and writes the packed pairs into scratchA/B:
        /// A = (h, Dx_un, Dz_un, h_x), B = (h_z, Dxx_un, Dzz_un, Dxz_un).
        /// </summary>
        [Kernel(8, 8, 1)]
        public void BuildSpectrum(uint3 id)
        {
            int n = resolution;
            int ix = (int)id.x;
            int iz = (int)id.y;
            if (ix < n && iz < n)
            {
                int2 texel = new int2(ix, iz);
                float4 a = new float4(0f, 0f, 0f, 0f);
                float4 b = new float4(0f, 0f, 0f, 0f);

                int nx = ix < (n >> 1) ? ix : ix - n;
                int nz = iz < (n >> 1) ? iz : iz - n;
                float dk = TwoPi / math.max(tile, 1e-4f);
                float kx = dk * (float)nx;
                float kz = dk * (float)nz;
                float k2 = kx * kx + kz * kz;

                // DC and both Nyquist lines are self-conjugate: zero their spectrum.
                if (ix != (n >> 1) && iz != (n >> 1) && k2 > 1e-12f)
                {
                    float k = math.sqrt(k2);
                    float mask = BandMask(cascade, k);
                    // h0(-k): mirrored index and the same seed term. P is recomputed at -k
                    // because directional spreading is not even in k. The mirror's own
                    // amplitude can underflow/flush to zero on the GPU while the conjugate
                    // term from this mode is still significant; enter whenever EITHER side
                    // has power so the conjugate is written at the mirror (matches the CPU
                    // reference, whose subnormal mirror pmMasked stays active and advances
                    // the pair symmetrically).
                    float amp = SpectrumAmplitude(kx, kz, k, mask);
                    float ampNeg = SpectrumAmplitude(-kx, -kz, k, mask);
                    if (amp > 0f || ampNeg > 0f)
                    {
                        // Band mask and raw spectrum select on the base wave-frame grid k.
                        // Physical k_q = (k_par / sAlong, k_perp / sWidth) drives dispersion
                        // and every derivative/operator factor; sampling stretches world
                        // q into the same wave frame, so physical wavelengths scale by
                        // (sAlong, sWidth) while the base band coverage is preserved.
                        float invAlong = 1f / math.max(scaleAlong, 1e-4f);
                        float invWidth = 1f / math.max(scaleWidth, 1e-4f);
                        float kqx = kx * invAlong;
                        float kqz = kz * invWidth;
                        float kq2 = kqx * kqx + kqz * kqz;
                        float kq = math.sqrt(kq2);

                        float2 xi = Gaussian(ix, iz);
                        float2 h0 = new float2(xi.x * amp, xi.y * amp);

                        int mirrorX = (n - ix) & (n - 1);
                        int mirrorZ = (n - iz) & (n - 1);
                        float2 xiNeg = Gaussian(mirrorX, mirrorZ);
                        float2 h0neg = new float2(xiNeg.x * ampNeg, xiNeg.y * ampNeg);

                        // hhat(k,t) = h0(k) e^{-i w t} + conj(h0(-k)) e^{+i w t}.
                        float omega = math.sqrt(Gravity * kq);
                        float angle = omega * time;
                        angle = angle - math.floor(angle / TwoPi) * TwoPi;
                        float c = math.cos(angle);
                        float s = math.sin(angle);
                        float hr = (h0.x + h0neg.x) * c + (h0.y + h0neg.y) * s;
                        float hi = (h0.y - h0neg.y) * c + (h0neg.x - h0.x) * s;

                        float invK = kq2 > 1e-12f ? 1f / kq : 0f;
                        float kxOverK = kqx * invK;
                        float kzOverK = kqz * invK;

                        // pair0 F = hhat * (1 - kx/k) -> (h, Dx_un).
                        float c0 = 1f - kxOverK;
                        float p0r = hr * c0;
                        float p0i = hi * c0;

                        // pair1 F = hhat * (-kx + i kz/k) -> (Dz_un, h_x).
                        float p1r = -kqx * hr - kzOverK * hi;
                        float p1i = kzOverK * hr - kqx * hi;

                        // pair2 F = i hhat * (kz - kx^2/k) -> (h_z, Dxx_un).
                        float c2 = kqz - kqx * kxOverK;
                        float p2r = -hi * c2;
                        float p2i = hr * c2;

                        // pair3 F = hhat * (-kz^2/k - i kx kz/k) -> (Dzz_un, Dxz_un).
                        float cre = -kqz * kzOverK;
                        float cim = -kqx * kzOverK;
                        float p3r = hr * cre - hi * cim;
                        float p3i = hr * cim + hi * cre;

                        a = new float4(p0r, p0i, p1r, p1i);
                        b = new float4(p2r, p2i, p3r, p3i);
                    }
                }

                scratchA[texel] = a;
                scratchB[texel] = b;
            }
        }

        /// <summary>
        /// In-place +i inverse DFT of four complex lines (two per shared batch) through shared memory. rowPass 1:
        /// x varies at fixed z (scratchA/B at (i, lineIndex)); rowPass 0: z varies at fixed x
        /// (scratchA/B at (lineIndex, i)). Every thread reaches every barrier.
        /// </summary>
        private void FftLine(int lineIndex, int tid, int n, int rowPass)
        {
            int logN = FftLog2(n);
            int rootBase = 2 * n;

            // +i twiddle roots e^{+i 2 pi j / n} for j = 0..n/2-1 (up to 512 entries;
            // 64 threads cover N=1024 in 8 strided passes). Loaded once per line.
            for (int j = tid; j < (n >> 1); j += 64)
            {
                float angle = TwoPi * (float)j / (float)n;
                sharedLine[rootBase + j] = new float2(math.cos(angle), math.sin(angle));
            }

            // Two pairs at a time so the shared buffer stays at 20 KB for N=1024:
            // batch 0 = pair0/pair1 (scratchA), batch 1 = pair2/pair3 (scratchB).
            for (int batch = 0; batch < 2; batch++)
            {
                // Bit-reversed load of the two complex lines into shared memory.
                for (int i = tid; i < n; i += 64)
                {
                    int r = FftBitReverse(i, logN);
                    float4 v;
                    if (batch == 0)
                    {
                        if (rowPass != 0) v = scratchA[new int2(i, lineIndex)];
                        else v = scratchA[new int2(lineIndex, i)];
                    }
                    else
                    {
                        if (rowPass != 0) v = scratchB[new int2(i, lineIndex)];
                        else v = scratchB[new int2(lineIndex, i)];
                    }
                    sharedLine[r] = v.xy;
                    sharedLine[n + r] = v.zw;
                }

                Barriers.GroupMemoryBarrierWithGroupSync();

                for (int stage = 1; stage <= logN; stage++)
                {
                    int halfSize = 1 << (stage - 1);
                    int span = 1 << stage;
                    int rootStride = n / span;
                    for (int b = tid; b < (n >> 1); b += 64)
                    {
                        int blockIndex = b >> (stage - 1);
                        int twiddleIndex = b - blockIndex * halfSize;
                        int i0 = blockIndex * span + twiddleIndex;
                        int i1 = i0 + halfSize;
                        float2 root = sharedLine[rootBase + twiddleIndex * rootStride];
                        for (int p = 0; p < 2; p++)
                        {
                            int baseIndex = p * n;
                            float2 u = sharedLine[baseIndex + i0];
                            float2 v = sharedLine[baseIndex + i1];
                            float tx = root.x * v.x - root.y * v.y;
                            float ty = root.x * v.y + root.y * v.x;
                            sharedLine[baseIndex + i0] = new float2(u.x + tx, u.y + ty);
                            sharedLine[baseIndex + i1] = new float2(u.x - tx, u.y - ty);
                        }
                    }
                    Barriers.GroupMemoryBarrierWithGroupSync();
                }

                // Store the two transformed lines back in place.
                for (int i = tid; i < n; i += 64)
                {
                    float2 p0 = sharedLine[i];
                    float2 p1 = sharedLine[n + i];
                    int2 texel;
                    if (rowPass != 0) texel = new int2(i, lineIndex);
                    else texel = new int2(lineIndex, i);
                    if (batch == 0)
                        scratchA[texel] = new float4(p0.x, p0.y, p1.x, p1.y);
                    else
                        scratchB[texel] = new float4(p0.x, p0.y, p1.x, p1.y);
                }
                // Keep every thread in the group together before the next batch overwrites
                // sharedLine, and to keep the barrier count uniform at the end of the line.
                Barriers.GroupMemoryBarrierWithGroupSync();
            }
        }

        /// <summary>Row pass: one group per row (host dispatches N groups along X, 1D).</summary>
        [Kernel(8, 8, 1)]
        public void FftRows(uint3 id)
        {
            int n = resolution;
            int lineIndex = (int)id.x >> 3;
            int tid = (((int)id.y) & 7) * 8 + (((int)id.x) & 7);
            if (lineIndex < n)
                FftLine(lineIndex, tid, n, 1);
        }

        /// <summary>Column pass: one group per column (host dispatches N groups along X, 1D).</summary>
        [Kernel(8, 8, 1)]
        public void FftColumns(uint3 id)
        {
            int n = resolution;
            int lineIndex = (int)id.x >> 3;
            int tid = (((int)id.y) & 7) * 8 + (((int)id.x) & 7);
            if (lineIndex < n)
                FftLine(lineIndex, tid, n, 0);
        }

        /// <summary>
        /// Finalises a cascade: scales displacement/Jacobian by chop, computes fold and the
        /// world normal slopes from the displaced surface. c3 (chop = 0) naturally yields
        /// Disp = 0, J = 1, fold = 0 and slopes = (-h_x, -h_z) (pure detail normal).
        /// </summary>
        [Kernel(8, 8, 1)]
        public void Finalize(uint3 id)
        {
            int n = resolution;
            int ix = (int)id.x;
            int iz = (int)id.y;
            if (ix < n && iz < n)
            {
                int2 texel = new int2(ix, iz);
                float4 a = scratchA[texel];
                float4 b = scratchB[texel];

                float h = a.x;
                float dxUn = a.y;
                float dzUn = a.z;
                float hx = a.w;
                float hz = b.x;
                float dxxUn = b.y;
                float dzzUn = b.z;
                float dxzUn = b.w;

                float dx = chop * dxUn;
                float dz = chop * dzUn;
                float dxx = chop * dxxUn;
                float dzz = chop * dzzUn;
                float dxz = chop * dxzUn;
                float jxx = 1f + dxx;
                float jzz = 1f + dzz;
                float jxz = dxz;
                float jacobian = jxx * jzz - jxz * jxz;
                float fold = math.saturate((foldStart - jacobian) / math.max(foldSoftness, 1e-4f));

                // N = (h_z*jxz - jzz*h_x, J, jxz*h_x - h_z*jxx); store slopes N.xz / max(J, 0.08).
                float nx = hz * jxz - jzz * hx;
                float nz = jxz * hx - hz * jxx;
                float denom = math.max(jacobian, MinJacobianDenom);
                float nsx = math.clamp(nx / denom, -MaxSlope, MaxSlope);
                float nsz = math.clamp(nz / denom, -MaxSlope, MaxSlope);

                // Rotate local wave-frame displacement/slopes back to world XZ. At the
                // identity axes (1, 0) this is exactly the old world-aligned output.
                float worldDx = axisCos * dx - axisSin * dz;
                float worldDz = axisSin * dx + axisCos * dz;
                float worldNsx = axisCos * nsx - axisSin * nsz;
                float worldNsz = axisSin * nsx + axisCos * nsz;
                dispTarget[texel] = new float4(worldDx, worldDz, jacobian, 0f);
                surfTarget[texel] = new float4(h, worldNsx, worldNsz, fold);
            }
        }
    }
}
