//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//

using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// Doc 20/21 spectral sea generator for one FFT band: in-place shared-memory radix-2
    /// DIT inverse DFT over 8 real fields packed as four complex transforms.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For each pair p = 0..3 the host sets oceanFftPair = p and dispatches
    /// BuildSpectrum -> FftRows -> FftColumns -> Finalize, all [Kernel(8,8,1)] and
    /// Dispatch2D(N, N): p=0 (h, Dx), p=1 (Dz, sx), p=2 (sz, dxx), p=3 (dzz, dxz).
    /// BuildSpectrum writes the pair as the complex spectrum fa + i*fb into
    /// oceanFftScratchA.xy; FftRows transforms rows into scratchB; FftColumns transforms
    /// columns back into scratchA; Finalize reads the transform (real = fa, imag = fb)
    /// and RMW-packs oceanFftDisp0 = (Dx, h, Dz, J) and oceanFftNormal0 = (sx, sz, fold, 0).
    /// The transform is the unnormalised +i inverse DFT: h(x) = sum hhat(k) e^{+ikx}.
    /// </para>
    /// <para>
    /// Time advance: hhat(k,t) = h0(k) e^{-i omega t} + conj(h0(-k)) e^{+i omega t},
    /// omega = sqrt(g k), so a crest travels downwind (+k for wind +x). The DFT line
    /// kernels map a group-uniform line index onto the first N 8x8 groups of the square
    /// dispatch and early-return for group >= N; every remaining thread reaches every
    /// group barrier.
    /// </para>
    /// </remarks>
    [Shader]
    public struct OceanSpectrumShader
    {
        /// <summary>FFT grid size N: 128, 256 or 512 (the shared line buffer holds 512).</summary>
        public int oceanFftResolution;

        /// <summary>Ocean field seed (integer hash input; independent of --seed).</summary>
        public int oceanSeed;

        /// <summary>Pair selector 0..3: (h,Dx), (Dz,sx), (sz,dxx), (dzz,dxz).</summary>
        public int oceanFftPair;

        /// <summary>1 = single-cosine spike spectrum (BuildSpectrum), 0 = full Phillips.</summary>
        public int oceanFftSpikeMode;

        /// <summary>Ocean clock in seconds.</summary>
        public float oceanFftTime;

        /// <summary>U10 wind speed in m/s.</summary>
        public float oceanFftWindSpeed;

        /// <summary>Shortest band wavelength in metres (band-mask high-k edge).</summary>
        public float oceanFftLambdaMin;

        /// <summary>Longest band wavelength in metres (band-mask low-k edge).</summary>
        public float oceanFftLambdaMax;

        /// <summary>FFT tile size L in metres; dx = L / N.</summary>
        public float oceanFftTileSize;

        /// <summary>Choppiness lambda for the displacement and Jacobian fields.</summary>
        public float oceanFftChoppiness;

        /// <summary>CPU normalisation: sigma_target / sqrt(2 sum_k P(k) M(k)).</summary>
        public float oceanFftNormScale;

        /// <summary>Wind direction in XZ (unit length; 0 degrees = +X).</summary>
        public float2 oceanFftWindDir;

        /// <summary>Ping-pong scratch A: BuildSpectrum output, FftColumns output (xy = re, im).</summary>
        [ShaderResource] public RWTexture2D<float4> oceanFftScratchA;

        /// <summary>Ping-pong scratch B: FftRows output (xy = re, im).</summary>
        [ShaderResource] public RWTexture2D<float4> oceanFftScratchB;

        /// <summary>Output displacement + height + Jacobian: (Dx, h, Dz, J).</summary>
        [ShaderResource] public RWTexture2D<float4> oceanFftDisp0;

        /// <summary>Output slopes + fold: (dh/dx, dh/dz, fold, 0).</summary>
        [ShaderResource] public RWTexture2D<float4> oceanFftNormal0;

        /// <summary>One N-point complex line (up to 512 samples) in group-shared memory.</summary>
        [GroupShared(512)] public float2[] sharedLine;

        private const float FFT_TWO_PI = 6.28318530717959f;
        private const float FFT_GRAVITY = 9.81f;
        private const float FFT_SMALL_WAVE_CUTOFF = 0.25f;
        private const float FFT_INV_SQRT2 = 0.7071067811865476f;
        private const float FFT_FOLD_J0 = 0.4f;
        private const float FFT_FOLD_SOFT = 0.25f;

        /// <summary>Doc 20 section 4.3 32-bit integer avalanche hash (uint arithmetic).</summary>
        private static uint FftHash32(uint x)
        {
            x ^= x >> 16;
            x *= 0x7feb352du;
            x ^= x >> 15;
            x *= 0x846ca68bu;
            x ^= x >> 16;
            return x;
        }

        /// <summary>Box-Muller pair from the two hashes of one (ix, iz) cell.</summary>
        private static float2 FftGaussian(int ix, int iz, int seed)
        {
            uint h = FftHash32(((uint)ix * 0x9E3779B1u) ^ ((uint)iz * 0x85EBCA77u) ^ ((uint)seed * 0xC2B2AE3Du));
            uint h2 = FftHash32(h ^ 0x68E31DA4u);
            float u1 = ((float)h + 0.5f) / 4294967296f;
            float u2 = ((float)h2 + 0.5f) / 4294967296f;
            float radius = math.sqrt(-2f * math.log(math.max(u1, 1e-7f)));
            float angle = FFT_TWO_PI * u2;
            return new float2(radius * math.cos(angle), radius * math.sin(angle));
        }

        /// <summary>Reverses the low <paramref name="bits"/> bits of a value.</summary>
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

        /// <summary>Number of bits in a power-of-two FFT size N.</summary>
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

        /// <summary>+i twiddle e^{+i 2 pi j / step} for one radix-2 stage.</summary>
        private static float2 FftTwiddle(int j, int step)
        {
            float angle = FFT_TWO_PI * (float)j / (float)step;
            return new float2(math.cos(angle), math.sin(angle));
        }

        /// <summary>Complex multiply: (a.x + i a.y) * (b.x + i b.y).</summary>
        private static float2 FftComplexMultiply(float2 a, float2 b)
        {
            return new float2(a.x * b.x - a.y * b.y, a.x * b.y + a.y * b.x);
        }

        /// <summary>
        /// Runs one N-point +i inverse DFT line in sharedLine (unnormalised, DIT,
        /// bit-reversed load, log2(N) radix-2 stages). rowPass 1: x varies, fixed z
        /// (scratchA -> scratchB); rowPass 0: z varies, fixed x (scratchB -> scratchA).
        /// Every thread of the group calls this and reaches every barrier.
        /// </summary>
        private void FftLine(int lineIndex, int tid, int n, int logN, int rowPass)
        {
            for (int i = tid; i < n; i += 64)
            {
                int r = FftBitReverse(i, logN);
                float2 value;
                if (rowPass != 0)
                    value = oceanFftScratchA[new int2(i, lineIndex)].xy;
                else
                    value = oceanFftScratchB[new int2(lineIndex, i)].xy;
                sharedLine[r] = value;
            }

            Barriers.GroupMemoryBarrierWithGroupSync();

            for (int stage = 1; stage <= logN; stage++)
            {
                int halfSize = 1 << (stage - 1);
                int span = 1 << stage;
                for (int b = tid; b < (n >> 1); b += 64)
                {
                    int blockIndex = b >> (stage - 1);
                    int twiddle = b - blockIndex * halfSize;
                    int i0 = blockIndex * span + twiddle;
                    int i1 = i0 + halfSize;
                    float2 u = sharedLine[i0];
                    float2 t = FftComplexMultiply(FftTwiddle(twiddle, span), sharedLine[i1]);
                    sharedLine[i0] = new float2(u.x + t.x, u.y + t.y);
                    sharedLine[i1] = new float2(u.x - t.x, u.y - t.y);
                }
                Barriers.GroupMemoryBarrierWithGroupSync();
            }

            for (int i = tid; i < n; i += 64)
            {
                float2 value = sharedLine[i];
                if (rowPass != 0)
                    oceanFftScratchB[new int2(i, lineIndex)] = new float4(value.x, value.y, 0f, 0f);
                else
                    oceanFftScratchA[new int2(lineIndex, i)] = new float4(value.x, value.y, 0f, 0f);
            }
        }

        /// <summary>
        /// Builds the time-advanced pair spectrum (fa + i fb) for one texel into scratchA.
        /// Full Phillips mode uses the doc 20 hash/Box-Muller h0 and the Hermitian time
        /// advance. Spike mode seeds h0(+1,0) = 0.5 (single cosine) and lets the same
        /// advance produce the conjugate at (N-1,0): h = cos(2 pi x / L - omega t).
        /// </summary>
        [Kernel(8, 8, 1)]
        public void BuildSpectrum(uint3 id)
        {
            int n = oceanFftResolution;
            int ix = (int)id.x;
            int iz = (int)id.y;
            if (ix < n && iz < n)
            {
                int2 texel = new int2(ix, iz);
                float2 f = new float2(0f, 0f);

                if (oceanFftSpikeMode != 0)
                {
                    // Single-mode spike: h0 is seeded only at +k = (1,0), real 0.5, and
                    // h0(-k) = h0(N-1,0) stays zero. The Hermitian advance's conj(h0(-k))
                    // e^{+i theta} term then supplies the (N-1,0) mode automatically, so
                    // h(x,t) = cos(kx - omega t): amplitude 1, crest x=0 at t=0, moving +x.
                    // Every other pair/mode is left zero.
                    if (oceanFftPair == 0 && iz == 0 && (ix == 1 || ix == n - 1))
                    {
                        float2 h0 = new float2(0f, 0f);
                        float2 h0neg = new float2(0f, 0f);
                        if (ix == 1) h0 = new float2(0.5f, 0f);
                        if (ix == n - 1) h0neg = new float2(0.5f, 0f);
                        float kSpike = FFT_TWO_PI / math.max(oceanFftTileSize, 1e-4f);
                        float angle = math.sqrt(FFT_GRAVITY * kSpike) * oceanFftTime;
                        angle = angle - math.floor(angle / FFT_TWO_PI) * FFT_TWO_PI;
                        float c = math.cos(angle);
                        float s = math.sin(angle);
                        f = new float2((h0.x + h0neg.x) * c + (h0.y + h0neg.y) * s,
                            (h0.y - h0neg.y) * c + (h0neg.x - h0.x) * s);
                    }
                }
                else
                {
                    int nx = ix < (n >> 1) ? ix : ix - n;
                    int nz = iz < (n >> 1) ? iz : iz - n;
                    float invTile = 1f / math.max(oceanFftTileSize, 1e-4f);
                    float kx = FFT_TWO_PI * (float)nx * invTile;
                    float kz = FFT_TWO_PI * (float)nz * invTile;
                    float k2 = kx * kx + kz * kz;

                    // DC and both Nyquist lines are self-conjugate: zero their spectrum.
                    if (ix != (n >> 1) && iz != (n >> 1) && k2 > 1e-12f)
                    {
                        float k = math.sqrt(k2);
                        float mask = OceanGenera.OceanFftBandMask(k, oceanFftLambdaMin, oceanFftLambdaMax);
                        float phillips = OceanGenera.OceanFftPhillips(new float2(kx, kz),
                            oceanFftWindSpeed, oceanFftWindDir, FFT_SMALL_WAVE_CUTOFF);
                        float amp = math.sqrt(phillips * mask) * oceanFftNormScale * FFT_INV_SQRT2;
                        if (amp > 0f)
                        {
                            float2 h0 = FftGaussian(ix, iz, oceanSeed) * amp;
                            // h0(-k) is evaluated from the mirrored index (independent hash);
                            // P and M are even, so the same amp applies there.
                            int mirrorX = (n - ix) & (n - 1);
                            int mirrorZ = (n - iz) & (n - 1);
                            float2 h0neg = FftGaussian(mirrorX, mirrorZ, oceanSeed) * amp;

                            float omega = math.sqrt(FFT_GRAVITY * k);
                            float angle = omega * oceanFftTime;
                            angle = angle - math.floor(angle / FFT_TWO_PI) * FFT_TWO_PI;
                            float c = math.cos(angle);
                            float s = math.sin(angle);

                            // hhat = h0(k) e^{-i omega t} + conj(h0(-k)) e^{+i omega t}
                            float hr = (h0.x + h0neg.x) * c + (h0.y + h0neg.y) * s;
                            float hi = (h0.y - h0neg.y) * c + (h0neg.x - h0.x) * s;

                            float chop = oceanFftChoppiness;
                            if (oceanFftPair == 0)
                            {
                                // F = hhat + i DxSpec = hhat * (1 + chop kx / k)
                                float factor = 1f + chop * kx / k;
                                f = new float2(hr * factor, hi * factor);
                            }
                            else if (oceanFftPair == 1)
                            {
                                // F = DzSpec + i sxSpec
                                float kzOverK = kz / k;
                                f = new float2(hi * kzOverK * chop - hr * kx,
                                    -hr * kzOverK * chop - hi * kx);
                            }
                            else if (oceanFftPair == 2)
                            {
                                // F = szSpec + i dxxSpec = i hhat (kz + kx^2/k)
                                float slopeSum = kz + kx * kx / k;
                                f = new float2(-hi * slopeSum, hr * slopeSum);
                            }
                            else
                            {
                                // F = dzzSpec + i dxzSpec
                                float kzOverK = kz / k;
                                f = new float2((hr * kz - hi * kx) * kzOverK,
                                    (hi * kz + hr * kx) * kzOverK);
                            }
                        }
                    }
                }

                oceanFftScratchA[texel] = new float4(f.x, f.y, 0f, 0f);
            }
        }

        /// <summary>Row inverse DFT pass: scratchA -> scratchB, one group per row.</summary>
        [Kernel(8, 8, 1)]
        public void FftRows(uint3 id)
        {
            int n = oceanFftResolution;
            int groupsX = n >> 3;
            int groupX = (int)id.x >> 3;
            int groupY = (int)id.y >> 3;
            int lineIndex = groupY * groupsX + groupX;
            if (lineIndex >= n) return;
            int tid = ((int)id.y & 7) * 8 + ((int)id.x & 7);
            FftLine(lineIndex, tid, n, FftLog2(n), 1);
        }

        /// <summary>Column inverse DFT pass: scratchB -> scratchA, one group per column.</summary>
        [Kernel(8, 8, 1)]
        public void FftColumns(uint3 id)
        {
            int n = oceanFftResolution;
            int groupsX = n >> 3;
            int groupX = (int)id.x >> 3;
            int groupY = (int)id.y >> 3;
            int lineIndex = groupY * groupsX + groupX;
            if (lineIndex >= n) return;
            int tid = ((int)id.y & 7) * 8 + ((int)id.x & 7);
            FftLine(lineIndex, tid, n, FftLog2(n), 0);
        }

        /// <summary>
        /// Packs the four pair transforms into the final fields. Pair 0 sets
        /// disp=(Dx,h,0,0)/normal=0; 1 sets disp.z=Dz and normal.x=sx; 2 sets
        /// normal.y=sz and normal.w=dxx; 3 computes J, fold and the final layout
        /// disp=(Dx,h,Dz,J), normal=(sx,sz,fold,0).
        /// </summary>
        [Kernel(8, 8, 1)]
        public void Finalize(uint3 id)
        {
            int n = oceanFftResolution;
            int ix = (int)id.x;
            int iz = (int)id.y;
            if (ix < n && iz < n)
            {
                int2 texel = new int2(ix, iz);
                float4 d = oceanFftDisp0[texel];
                float4 nr = oceanFftNormal0[texel];
                float2 z = oceanFftScratchA[texel].xy;
                int pair = oceanFftPair;

                if (pair == 0)
                {
                    // z.y = Dx, z.x = h
                    d = new float4(z.y, z.x, 0f, 0f);
                    nr = new float4(0f, 0f, 0f, 0f);
                }
                else if (pair == 1)
                {
                    // z.x = Dz, z.y = sx
                    d = new float4(d.x, d.y, z.x, d.w);
                    nr = new float4(z.y, nr.y, nr.z, nr.w);
                }
                else if (pair == 2)
                {
                    // z.x = sz, z.y = dxx (temporarily stored in normal.w)
                    nr = new float4(nr.x, z.x, nr.z, z.y);
                }
                else
                {
                    // z.x = dzz, z.y = dxz; normal.w holds dxx from pair 2.
                    float chop = oceanFftChoppiness;
                    float jxx = 1f + chop * nr.w;
                    float jzz = 1f + chop * z.x;
                    float jxz = chop * z.y;
                    float jacobian = jxx * jzz - jxz * jxz;
                    float fold = math.saturate((FFT_FOLD_J0 - jacobian) / FFT_FOLD_SOFT);
                    d = new float4(d.x, d.y, d.z, jacobian);
                    nr = new float4(nr.x, nr.y, fold, 0f);
                }

                oceanFftDisp0[texel] = d;
                oceanFftNormal0[texel] = nr;
            }
        }
    }
}