//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Ocean spectrum core for handoff 02 (Crest-class FFT ocean): enums, cascade
// layout, the static spectral setup + cheap level refresh, the CPU reference synthesis
// (+i unnormalized 2D inverse FFT over 4 packed complex fields), periodic bilinear
// sampling helpers.
//
// ============================================================================
// Cascades (6, complementary partition-of-unity band masks, e = 0.15)
// ============================================================================
//   c0 long swell : tile 512 Low / 1024 Medium / 2048 High; all lambda > 25 m; LOD min 25 m
//   c1 wind sea   : tile 128 Low / 256 Medium+High; band 5..25 m; LOD min 5 m
//   c2 ripple     : tile 8 Low / 16 Medium / 32 High; band 0.5..5 m; LOD min 0.5 m
//   c3 detail     : tile 8 m (Low/High) / 4 m (Medium); band 0.15..0.5 m; normal-only; LOD min 0.15 m
//   c4 detail     : tile 4 m (Low/High) / 2 m (Medium); band 0.05..0.15 m; normal-only; LOD min 0.05 m
//   c5 detail     : tile 2 m (Low/High) / 1 m (Medium); band 0.02..0.05 m; normal-only; LOD min 0.02 m
// Geometric synthesis resolution: Low 256, Medium 512, High 1024. Per-cascade resolution:
//   Low [256,256,256,0,0,0], Medium [512,512,512,256,256,256], High [1024,1024,1024,512,512,512].
// The integration grid for the band variance/target sums is min(resolution, 256) on the SAME
// tiles, so every nonzero band mask mode is sampled by both grids (dk = 2*pi/tile is
// independent of N; the band support of every cascade is inside the 256-point Nyquist).
//
//   hp(lambda) = smoothstep(kcut*(1-e), kcut*(1+e), k), kcut = 2*pi/lambda
//   m0 = 1 - hp(25); m1 = hp(25)*(1 - hp(5)); m2 = hp(5)*(1 - hp(0.5));
//   m3 = hp(0.5)*(1 - hp(0.15)); m4 = hp(0.15)*(1 - hp(0.05));
//   m5 = hp(0.05)*(1 - hp(0.02))
//
// Layout (the GPU generator mirrors the same constants and takes WindNorm/SwellNorm from
// the setup): final handoff-02 layout is six cascades - c0..c2 geometric (height, disp,
// J, fold) and c3..c5 normal-only micro-detail, resolutions Low 256 (no details), Medium
// 512/256, High 1024/512; c0 tiles 512/1024/2048 m; sampling uses per-cascade tile phase
// offsets (TileOriginFraction) shared by CPU, main and outer shaders. The public
// OceanSpectrumCascades constants expose the cuts, tiles and resolutions.
//
// ============================================================================
// Spectrum (raw 1D shapes times a directional lobe; deterministic, HLSL mirrorable)
// ============================================================================
// Wind shape U10: Auto -> clamp(oceanWindSpeed>=0 ? oceanWindSpeed : 4+20*windStrength, 0, 40);
//                 Off  -> clamp(oceanWindSpeed>=0 ? oceanWindSpeed : 10, 0, 40).
// Fetch clamp >= 1 m. Peak period Tp = 0.286 * (U10/g) * (g*F/U10^2)^(1/3), g = 9.81,
// omegaP = 2*pi/Tp (U10 < 1e-3 -> omegaP = +inf -> no wind energy).
// JONSWAP/PM raw: S(omega) * omega/(2*k^2) * D_wind, omega = sqrt(g*k),
//   S = omega^-5 * exp(-1.25*(omegaP/omega)^4) * gamma^r, gamma = 3.3 (JONSWAP) or 1 (PM),
//   r = exp(-0.5*((omega-omegaP)/(sigma*omegaP))^2), sigma = 0.07 (omega<=omegaP) else 0.09.
// Phillips raw: exp(-1/(k*Lw)^2) / k^4 * exp(-k^2*ell^2) * D_wind, Lw = U10^2/g, ell = 0.25.
// Swell raw: always JONSWAP gamma = 3.3 with omegaP = 2*pi/SwellPeriodS and D_swell.
// Directional (theta = atan2(kz,kx), delta = wrapPi(theta - heading)):
//   wind  s = 0.5 + 31.5*alignment^2; lobe = cos(delta/2)^(2s) (0 when cos(delta/2)<=0);
//         iso = 0.35*turbulence; D_wind = (1-iso)*lobe + iso*0.5;
//   swell s_s = ln(0.5) / (2*ln(cos(spreadRad/2))) clamped 1..128; D_swell = lobe.
//   (The swell formula is literal: D = 0.5 at |delta| = spreadRad, so its full width is
//   2*spreadRad under this parameterisation; the setting is named spread.)
// Wind and swell are independent additive components. Combined synthesis power per cascade:
//   P(k) = WindNorm[c]*Pw_raw(k) + SwellNorm[c]*Ps_raw(k);  a_k = sqrt(P*mask)/sqrt(2).
// Headings are ABSOLUTE world headings (0 = +X, 90 = +Z): settings.oceanWindDirectionDeg /
// seaState.WindDirDeg and settings.oceanSwellDirectionDeg (OceanWavePresets writes
// windDir + offset into the settings field).
//
// ============================================================================
// Normalization (CPU setup, no per-frame readback)
// ============================================================================
// Per cascade i: Sw_i = sum Pw_raw*mask, Ss_i = sum Ps_raw*mask on the integration grid.
// Totals over the geometric cascades c0..c2 only (SwTot, SsTot).
//   totalHs = oceanWaveHeight * oceanWaveScale * (Auto ? seaState.AmplitudeScale : 1), 0..20
//   totalVar = (totalHs/4)^2; swellTargetHs = min(oceanSwellHeightM*oceanWaveScale*scale, 0.9*totalHs)
//   swellVar = (swellTargetHs/4)^2; windVar = max(totalVar - swellVar, 0)
//   windUnit = windVar/max(SwTot, eps); swellUnit = swellVar/max(SsTot, eps)
//   rawVar_i = 2*(windUnit*Sw_i + swellUnit*Ss_i) for c0..c2
//   rawVar_i = 2*(Sw_i + Ss_i) for c3..c5 (unit norms; the raw physical tail)
// Calibrated multi-scale allocation of the geometric variance (CreateSetup; look-calibrated):
//   rippleVar = clamp(totalVar*0.05, 0.0009, 0.03)                     -> target_2
//   remaining = totalVar - rippleVar
//   target_0 : target_1 = rawVar_0 : rawVar_1 split of remaining, target_0 capped at
//   0.68*remaining (excess moves to target_1; 0.68/0.32 fallback when both raw vars are 0)
//   target_i *= gain_i^2 for c0..c2 (gains [Swell, Wind, Ripple], applied after the split)
// c3..c5 normal-only micro-detail are normalised to a target SLOPE RMS, not the tiny physical
// tail: base slope = [0.08, 0.06, 0.04] * gainDetail (so [0.16, 0.12, 0.08] at gainDetail 2);
//   kCenter_c = 2*pi / sqrt(LambdaMin_c * LambdaMax_c);
//   target_c = (baseSlope_c / kCenter_c)^2 for enabled detail cascades, else 0.
//   Detail cascades keep the raw wind+swell shape inside their band (direction/fetch affect it).
//   scale_i = target_i / max(rawVar_i, eps);
//   WindNorm_i = scale_i*windUnit, SwellNorm_i = scale_i*swellUnit for c0..c2;
//   WindNorm_i = SwellNorm_i = scale_i for c3..c5 (unitW = unitS = 1).
//   HeightBound_i = max(4.0*sqrt(target_i), 0.02); DispBound_i = CascadeChop_i*2.2*sqrt(target_i)+0.05
//   for c0..c2 only; HeightBound/DispBound[c3..c5] = 0.
//   TotalHeightBound/TotalDispBound sum c0..c2 only; TotalHs/SwellTargetHs/WindTargetHs are the
//   geometric readout (detail cascades do not change Hs).
//   SlopeVariance[i] = 2*scale*(unitW*K2W_i + unitS*K2S_i), where K2W/K2S = sum(P*k^2*mask) on the
//   integration grid: the per-cascade mean squared normal slope (mean(nsx^2+nsz^2); exact for
//   c3..c5 where J=1, linear slope variance for c0..c2) - an analytic carry for wind roughness.
// Measured at Medium, swell preset: geometric sigma .428/.294/.060, slope RMS .047/.140/.178,
// total Hs 2.09; exact 2*sum(P*mask) == TargetVariance for every band and detail cascade.
// Per-band chop: CascadeChop = oceanSpectrumChop * [0.85, 0.95, 0.65, 0, 0, 0]; c3..c5 have
// chop 0, so their Jacobian is 1, fold 0, displacement 0 and their normal slopes reduce to
// (-h_x, -h_z) (pure detail slopes); the provider ignores their height/D/J/fold.
//
// ============================================================================
// Synthesis: +i unnormalized 2D inverse DFT and packing sign convention
// ============================================================================
// h(x) = sum_k hhat(k,t) e^{+i k.x}, one N x N grid over ONE tile L (no multi-period
// tiling). dk = 2*pi/L; physical kx = (ix < N/2 ? ix : ix - N)*dk, kz likewise. Skip DC and
// self-conjugate Nyquist lines: ix == N/2 or iz == N/2 or kx^2+kz^2 <= 1e-12.
// Time advance: hhat(k,t) = h0(k) e^{-i omega t} + conj(h0(-k)) e^{+i omega t},
// omega = sqrt(g*k), h0(k) = xi(k)*a_k, xi = Box-Muller(Hash32(mix(ix,iz,seed,cascade))).
// h0(-k) uses the mirrored indices (N-ix)&(N-1),(N-iz)&(N-1) and recomputes P(-k) and the
// directional lobes at the physical -k.
//
// Each inverse DFT is applied to a complex packed array F = A + iB, where A/B are the
// Hermitian spectra of the two real outputs packed in (real, imag). For h = A cos(k.x) the
// chosen packing must give Dx = -A(kx/k)sin, Dz = -A(kz/k)sin, h_x = -A kx sin, h_z = -A kz sin,
// Dxx = -A(kx^2/k)cos, Dzz = -A(kz^2/k)cos, Dxz = -A(kx*kz/k)cos, so the crest (cos=+1) has
// J = 1 - chop*A*k and folds when chop*A*k > 1 while the trough has J = 1 + chop*A*k:
//   pair0 F = hhat*(1 - kx/k)                 -> real h,        imag Dx_unscaled
//   pair1 F = hhat*(-kx + i*kz/k)             -> real Dz_unscaled, imag h_x
//   pair2 F = i*hhat*(kz - kx^2/k)            -> real h_z,      imag Dxx_unscaled
//   pair3 F = hhat*(-kz^2/k - i*kx*kz/k)      -> real Dzz_unscaled, imag Dxz_unscaled
// The briefing printed pair1 as i*hhat*(kx + kz/k), which is wrong: both terms are
// Hermitian, so the IFFT is real (= h_x + Dz_unscaled) and h_x lands in the real lane.
// The corrected pair1 above was derived and independently confirmed (impl-gpu, 2026-12-28);
// it is what the GPU generator and shader must mirror.
//
// Finalize: Dx = chop*pair0.imag; Dz = chop*pair1.real; h = pair0.real; sx = pair1.imag;
// sz = pair2.real; dxx = chop*pair2.imag; dzz = chop*pair3.real; dxz = chop*pair3.imag;
// jxx = 1+dxx; jzz = 1+dzz; J = jxx*jzz - dxz^2; fold = saturate((FoldStart-J)/soft).
// N = (h_z*dxz - jzz*h_x, J, dxz*h_x - h_z*jxx); nsx = clamp(N.x/max(J,0.08),-8,8);
// nsz = clamp(N.z/max(J,0.08),-8,8); world normal = normalize(nsx, 1, nsz).
//
// ============================================================================
// Sampling and LOD
// ============================================================================
// Periodic bilinear node convention: the FFT output index i is the field node at
// x = i*L/N (and z = j*L/N). The GPU samples UV = frac(x/tile + 0.5/N) with hardware
// bilinear (which subtracts the half texel), so the equivalent CPU coordinate is
// fx = frac(x/tile)*N, fz = frac(z/tile)*N with wrap &(N-1) -- NO +0.5. (Earlier
// wording read the brief's +0.5/N as a texel offset; it is the UV half-texel offset.)
// Footprint LOD fade = 1 - smoothstep(0.25*LambdaMin, 0.50*LambdaMin, footprintM); the
// provider applies it to height/displacement/normal slopes (and blends J toward 1 and
// fold toward 0) with FootprintM default 0 (all fades 1).
//
// ============================================================================
// Cost / limits
// ============================================================================
// CPU reference: see core-notes.md for measured timings. Modes with mask == 0 are skipped
// before any spectrum evaluation, so only a few thousand modes per cascade are evaluated;
// the 4 complex inverse FFTs per cascade dominate. Everything is single-threaded float32.
// The provider caches generated cascades by oceanTime and adds time samples t +/- 1/60 s
// for the central-difference vertical velocity (documented in core-notes.md).
//
using System.Collections.Concurrent;
using DivisionEngine.Components;
using EngineEnvironment = DivisionEngine.Components.Environment;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>Wind-sea spectral shape: fetch-limited JONSWAP, fully developed Pierson-Moskowitz, or the legacy Phillips form.</summary>
    public enum OceanSpectrumModel
    {
        Jonswap = 0,
        PiersonMoskowitz = 1,
        Phillips = 2
    }

    /// <summary>
    /// Fixed cascade layout of the handoff 02 spectrum: six complementary bands, the
    /// per-quality resolutions and tile sizes, and the partition-of-unity band masks.
    /// c0..c2 are geometric (height, displacement, Jacobian, fold, bounds); c3..c5 are
    /// normal-only micro-detail cascades (height is generated but the provider ignores it).
    /// </summary>
    public static class OceanSpectrumCascades
    {
        /// <summary>Total cascade count: c0 swell, c1 wind sea, c2 ripple, c3..c5 normal-only detail.</summary>
        public const int Count = 6;

        /// <summary>Geometric cascades that contribute height, displacement, Jacobian, fold and bounds (c0..c2).</summary>
        public const int GeometricCount = 3;

        /// <summary>First normal-only detail cascade index (c3).</summary>
        public const int FirstDetailCascade = 3;

        /// <summary>Gravity in m/s^2 (deep-water dispersion).</summary>
        public const float Gravity = 9.81f;

        /// <summary>Soft edge width of every band-mask transition, as a fraction of the cut wavenumber (0.15).</summary>
        public const float BandEdgeSoftness = 0.15f;

        /// <summary>Wind-sea high-frequency tilt exponent: wind JONSWAP/PM raw shapes only (not swell, not Phillips) multiply S(omega) by (omega/omegaP)^1.5 above the peak, shifting wind energy toward the 5-25 m / 0.5-5 m bands. Mirrored in OceanSpectrumFftShader.RawWind.</summary>
        public const float WindTailTilt = 1.5f;

        /// <summary>Lower clamp for the per-cascade horizontal/wavelength scale (and width scale).</summary>
        public const float HorizontalScaleMin = 0.25f;

        /// <summary>Upper clamp for the per-cascade horizontal/wavelength scale (and width scale).</summary>
        public const float HorizontalScaleMax = 4f;

        /// <summary>Raw wavelength-scale field for a cascade before master/curve/clamp resolution.</summary>
        public static float RequestedWavelengthScale(OceanSettings settings, int cascade) => cascade switch
        {
            0 => settings.oceanSpectrumWavelengthScale0,
            1 => settings.oceanSpectrumWavelengthScale1,
            2 => settings.oceanSpectrumWavelengthScale2,
            3 => settings.oceanSpectrumWavelengthScale3,
            4 => settings.oceanSpectrumWavelengthScale4,
            5 => settings.oceanSpectrumWavelengthScale5,
            _ => throw new ArgumentOutOfRangeException(nameof(cascade)),
        };

        /// <summary>Raw width-scale field for a cascade before clamp resolution.</summary>
        public static float RequestedWidthScale(OceanSettings settings, int cascade) => cascade switch
        {
            0 => settings.oceanSpectrumWidthScale0,
            1 => settings.oceanSpectrumWidthScale1,
            2 => settings.oceanSpectrumWidthScale2,
            3 => settings.oceanSpectrumWidthScale3,
            4 => settings.oceanSpectrumWidthScale4,
            5 => settings.oceanSpectrumWidthScale5,
            _ => throw new ArgumentOutOfRangeException(nameof(cascade)),
        };

        /// <summary>Transforms a world-space vector into a cascade frame (x = along, y = across).</summary>
        public static float2 ToLocal(float2 world, float axisCos, float axisSin) =>
            new(world.x * axisCos + world.y * axisSin, -world.x * axisSin + world.y * axisCos);

        /// <summary>Transforms a cascade-frame vector (x = along, y = across) back to world space.</summary>
        public static float2 ToWorld(float2 local, float axisCos, float axisSin) =>
            new(local.x * axisCos - local.y * axisSin, local.x * axisSin + local.y * axisCos);

        /// <summary>Effective shortest physical wavelength of a cascade after horizontal scaling.</summary>
        public static float EffectiveLambdaMinM(int cascade, float alongScale, float widthScale) =>
            MathF.Min(alongScale, widthScale) * LambdaMinM(cascade);

        /// <summary>Effective nominal longest physical wavelength of a cascade after horizontal scaling.</summary>
        public static float EffectiveLambdaMaxM(int cascade, float alongScale, float widthScale) =>
            MathF.Max(alongScale, widthScale) * LambdaMaxM(cascade);

        private const float TwoPi = 6.2831853071795864769f;
        private static readonly float K25 = TwoPi / 25f;
        private static readonly float K5 = TwoPi / 5f;
        private static readonly float K05 = TwoPi / 0.5f;
        private static readonly float K015 = TwoPi / 0.15f;
        private static readonly float K005 = TwoPi / 0.05f;
        private static readonly float K002 = TwoPi / 0.02f;

        /// <summary>Geometric synthesis resolution by quality tier: Low 256, Medium 512, High 1024.</summary>
        /// <summary>
        /// Per-cascade tile phase offset as a fraction of the tile (0..1). Sampling is
        /// evaluated at worldXZ - fraction*tile. Half a tile on c0 moves its clamp-sampler
        /// edge seam out to half the c0 tile (1024 m High / 512 m Medium) instead of world
        /// x=0/z=0 just ahead of the camera; the other cascades use decorrelated phases so
        /// their tile repetitions do not line up. Mirrored exactly by OceanSpectrumProvider,
        /// OceanSeascapeShader and OceanFluidOuterShader.
        /// </summary>
        public static float2 TileOriginFraction(int cascade) => cascade switch
        {
            0 => new float2(0.500f, 0.500f),
            1 => new float2(0.371f, 0.643f),
            2 => new float2(0.719f, 0.183f),
            3 => new float2(0.127f, 0.437f),
            4 => new float2(0.593f, 0.829f),
            _ => new float2(0.283f, 0.711f),
        };

        /// <summary>World-space sampling origin offset in metres for a cascade at a tile length.</summary>
        public static float2 TileOriginM(int cascade, float tileM) => TileOriginFraction(cascade) * MathF.Max(tileM, 1e-3f);

        public static int ResolutionFor(OceanSettings.OceanQuality quality) => quality switch
        {
            OceanSettings.OceanQuality.Low => 256,
            OceanSettings.OceanQuality.High => 1024,
            _ => 512,
        };

        /// <summary>
        /// Per-cascade synthesis resolution:
        /// Low [256,256,256,0,0,0], Medium [512,512,512,256,256,256],
        /// High [1024,1024,1024,512,512,512]. A zero resolution means the cascade is disabled
        /// at that tier (the detail cascades are off at Low).
        /// </summary>
        public static int ResolutionForCascade(OceanSettings.OceanQuality quality, int cascade)
        {
            if (cascade < 0 || cascade >= Count) throw new ArgumentOutOfRangeException(nameof(cascade));
            if (cascade < GeometricCount) return ResolutionFor(quality);
            return quality switch
            {
                OceanSettings.OceanQuality.Low => 0,
                OceanSettings.OceanQuality.Medium => 256,
                _ => 512,
            };
        }

        /// <summary>
        /// Tile side in metres by quality: c0 High 2048, Medium 1024, Low 512; c1 High/Medium 256,
        /// Low 128; c2 High 32, Medium 16, Low 8; detail c3 8 (Low/High) or 4 (Medium), c4 4 or 2,
        /// c5 2 or 1 (Medium uses the halved detail tiles so the detail bands stay well resolved at 256^2).
        /// </summary>
        public static float TileM(int cascade, OceanSettings.OceanQuality quality)
        {
            if (cascade < 0 || cascade >= Count) throw new ArgumentOutOfRangeException(nameof(cascade));
            return cascade switch
            {
                0 => quality switch { OceanSettings.OceanQuality.High => 2048f, OceanSettings.OceanQuality.Medium => 1024f, _ => 512f },
                1 => quality == OceanSettings.OceanQuality.Low ? 128f : 256f,
                2 => quality switch { OceanSettings.OceanQuality.High => 32f, OceanSettings.OceanQuality.Medium => 16f, _ => 8f },
                3 => quality == OceanSettings.OceanQuality.Medium ? 4f : 8f,
                4 => quality == OceanSettings.OceanQuality.Medium ? 2f : 4f,
                _ => quality == OceanSettings.OceanQuality.Medium ? 1f : 2f,
            };
        }

        /// <summary>
        /// Convenience overload that maps a GEOMETRIC synthesis resolution to its quality tier
        /// (>= 1024 High, >= 512 Medium, otherwise Low). Do not pass a detail resolution (c3..c5)
        /// here; use <see cref="TileM(int, OceanSettings.OceanQuality)"/> with the quality.
        /// </summary>
        public static float TileM(int cascade, int resolution) => TileM(cascade, QualityForResolution(resolution));

        /// <summary>Band-mask shortest wavelength in metres: [25, 5, 0.5, 0.15, 0.05, 0.02] (the lower cut of each band).</summary>
        public static float LambdaMinM(int cascade) => cascade switch
        {
            0 => 25f,
            1 => 5f,
            2 => 0.5f,
            3 => 0.15f,
            4 => 0.05f,
            5 => 0.02f,
            _ => throw new ArgumentOutOfRangeException(nameof(cascade)),
        };

        /// <summary>
        /// Band-mask longest wavelength in metres: [400, 25, 5, 0.5, 0.15, 0.05]. For c0 this is
        /// nominal only: the long-swell band has no upper cut (m0 = 1 - hp(25)), limited only by the tile.
        /// </summary>
        public static float LambdaMaxM(int cascade) => cascade switch
        {
            0 => 400f,
            1 => 25f,
            2 => 5f,
            3 => 0.5f,
            4 => 0.15f,
            5 => 0.05f,
            _ => throw new ArgumentOutOfRangeException(nameof(cascade)),
        };

        /// <summary>
        /// Band centre wavenumber kCenter = 2*pi / sqrt(LambdaMin * LambdaMax) (rad/m); used to
        /// convert the target slope RMS of the detail cascades into a target height variance.
        /// </summary>
        public static float CenterK(int cascade)
        {
            float lmin = LambdaMinM(cascade);
            float lmax = LambdaMaxM(cascade);
            return TwoPi / MathF.Sqrt(lmin * lmax);
        }

        /// <summary>
        /// Complementary partition-of-unity band mask at wavenumber magnitude k (rad/m):
        /// m0 = 1 - hp(25), m1 = hp(25)*(1 - hp(5)), m2 = hp(5)*(1 - hp(0.5)),
        /// m3 = hp(0.5)*(1 - hp(0.15)), m4 = hp(0.15)*(1 - hp(0.05)),
        /// m5 = hp(0.05)*(1 - hp(0.02)), where hp = smoothstep(kcut*(1-e), kcut*(1+e), k),
        /// kcut = 2*pi/lambda and e = 0.15. Depends only on cascade and k (constant data).
        /// </summary>
        public static float BandMask(int cascade, float k)
        {
            switch (cascade)
            {
                case 0: return 1f - HighPass(k, K25);
                case 1: return HighPass(k, K25) * (1f - HighPass(k, K5));
                case 2: return HighPass(k, K5) * (1f - HighPass(k, K05));
                case 3: return HighPass(k, K05) * (1f - HighPass(k, K015));
                case 4: return HighPass(k, K015) * (1f - HighPass(k, K005));
                case 5: return HighPass(k, K005) * (1f - HighPass(k, K002));
                default: throw new ArgumentOutOfRangeException(nameof(cascade));
            }
        }

        /// <summary>HLSL-style smoothstep(edge0, edge1, x); NaN propagates.</summary>
        public static float Smoothstep(float edge0, float edge1, float x)
        {
            float t = (x - edge0) / (edge1 - edge0);
            t = t <= 0f ? 0f : (t >= 1f ? 1f : t);
            return t * t * (3f - 2f * t);
        }

        internal static OceanSettings.OceanQuality QualityForResolution(int resolution) =>
            resolution >= 1024 ? OceanSettings.OceanQuality.High
            : resolution >= 512 ? OceanSettings.OceanQuality.Medium
            : OceanSettings.OceanQuality.Low;

        private static float HighPass(float k, float kCut)
        {
            return Smoothstep(kCut * (1f - BandEdgeSoftness), kCut * (1f + BandEdgeSoftness), k);
        }
    }

    /// <summary>
    /// Static spectral shape cache for one ocean clock frame: everything the FFT generator
    /// needs except time. Built once per <see cref="StaticSignature"/> change;
    /// <see cref="WithLevels"/> refreshes the level-dependent fields (targets, norms, bounds,
    /// chop, fold thresholds, ocean level) without recomputing the raw band sums.
    /// </summary>
    public sealed class OceanSpectrumSetup
    {
        private const float TwoPi = 6.2831853071795864769f;
        private const float InvSqrt2 = 0.7071067811865475244f;
        private const float SpectrumEps = 1e-12f;
        private const float DegToRad = MathF.PI / 180f;

        private sealed class Shape
        {
            public int Resolution;
            public OceanSettings.OceanQuality Quality;
            public int Seed;
            public OceanSpectrumModel Model;
            public float BaseWindU10;
            public float FetchM;
            public float2 WindDir;
            public float2 SwellDir;
            public float SwellPeriodS;
            public float SwellSpreadRad;
            public float Alignment;
            public float Turbulence;
            public float Chop;
            public float FoldStart;
            public float FoldSoftness;
            public float HorizontalScale;
            public float[] AlongScale = new float[OceanSpectrumCascades.Count];
            public float[] WidthScale = new float[OceanSpectrumCascades.Count];
            public float[] AxisCos = new float[OceanSpectrumCascades.Count];
            public float[] AxisSin = new float[OceanSpectrumCascades.Count];
            public int Signature;
        }

        private readonly double[] _rawWindSums;
        private readonly double[] _rawSwellSums;
        private readonly double[] _rawWindK2;
        private readonly double[] _rawSwellK2;

        /// <summary>Quality tier the setup was built for.</summary>
        public OceanSettings.OceanQuality Quality { get; }

        /// <summary>Geometric synthesis resolution (Low 128, Medium 256, High 512; or the provider override).</summary>
        public int Resolution { get; }
        /// <summary>Hash of the static shape inputs (resolution, model, base U10, fetch, headings, swell period/spread, alignment, turbulence, seed, tiles/bands, fold thresholds). Excludes time, wave heights, gains, chop, swell height and Auto amplitude scale.</summary>
        public int Signature { get; }
        /// <summary>Ocean seed (OceanSettings.oceanSeed); drives the Gaussian phases.</summary>
        public int Seed { get; }
        /// <summary>Wind/sea spectral model.</summary>
        public OceanSpectrumModel Model { get; }
        /// <summary>Base U10 used for the spectral SHAPE (m/s, 0..40, without the Auto gust).</summary>
        public float BaseWindU10 { get; }
        /// <summary>Wind fetch in metres (>= 1).</summary>
        public float FetchM { get; }
        /// <summary>Unit wind heading in XZ (cos, sin); 0 deg = +X, 90 deg = +Z.</summary>
        public float2 WindDir { get; }
        /// <summary>Unit swell heading in XZ (cos, sin); absolute heading from settings.oceanSwellDirectionDeg.</summary>
        public float2 SwellDir { get; }
        /// <summary>Swell peak period in seconds.</summary>
        public float SwellPeriodS { get; }
        /// <summary>Swell directional spread in radians (as supplied to the s_s formula).</summary>
        public float SwellSpreadRad { get; }
        /// <summary>Wind-sea directional alignment 0..1.</summary>
        public float Alignment { get; }
        /// <summary>Directional turbulence 0..1.</summary>
        public float Turbulence { get; }
        /// <summary>Master spectral chop (0..2); per-band chop is <see cref="CascadeChop"/>.</summary>
        public float Chop { get; }
        /// <summary>Per-band displacement chop [6]: Chop*[0.85, 0.95, 0.65, 0, 0, 0]; c3..c5 are 0 (no displacement).</summary>
        public float[] CascadeChop { get; }
        /// <summary>Jacobian threshold where fold starts (J0).</summary>
        public float FoldStart { get; }
        /// <summary>Fold ramp softness (>= 1e-4); full fold at J0 - softness.</summary>
        public float FoldSoftness { get; }
        /// <summary>Per-cascade wind spectrum multiplier [6]; P(k) = WindNorm[c]*Pw_raw + SwellNorm[c]*Ps_raw (c3..c5 use unit norms, so WindNorm=SwellNorm=scale).</summary>
        public float[] WindNorm { get; }
        /// <summary>Per-cascade swell spectrum multiplier [6].</summary>
        public float[] SwellNorm { get; }
        /// <summary>Per-cascade target height variance [6] (geometric c0..c2 post gains/allocation; c3..c5 = (baseSlope*gainDetail/kCenter)^2, normal-only).</summary>
        public float[] TargetVariance { get; }
        /// <summary>Per-cascade mean squared normal slope = 2*sum(k^2 * P_final * mask) over the band [6]: mean(nsx^2 + nsz^2) for the cascade (exact for c3..c5 where J=1 and slopes are -h_x,-h_z; a slope-variance carry for the shader/wind-roughness for c0..c2). 0 for disabled/zero cascades.</summary>
        public float[] SlopeVariance { get; }
        /// <summary>Per-cascade nominal height bound [6]: c0..c2 = max(4.0*sigma, 0.02); c3..c5 = 0.</summary>
        public float[] HeightBound { get; }
        /// <summary>Per-cascade displacement bound [6]: c0..c2 = CascadeChop*2.2*sigma + 0.05; c3..c5 = 0.</summary>
        public float[] DispBound { get; }
        /// <summary>Sum of HeightBound over c0..c2 (the trace bracket).</summary>
        public float TotalHeightBound { get; }
        /// <summary>Sum of DispBound over c0..c2 (the displacement clamp).</summary>
        public float TotalDispBound { get; }
        /// <summary>Authored total significant wave height (4 sigma) before cascade gains, 0..20 m.</summary>
        public float TotalHs { get; }
        /// <summary>Target swell significant wave height (4 sigma) after the 0.9*TotalHs cap.</summary>
        public float SwellTargetHs { get; }
        /// <summary>Wind-sea significant wave height implied by the remaining variance (4*sigma_wind).</summary>
        public float WindTargetHs { get; }
        /// <summary>Mean sea-level datum applied by the CPU provider (not part of the wave shape or signature).</summary>
        public float OceanLevel { get; }
        /// <summary>Master along-travel wavelength multiplier (oceanSpectrumHorizontalScale, clamped).</summary>
        public float HorizontalScale { get; }
        /// <summary>Effective per-cascade along-travel wavelength scale [6]: master x per-cascade field x curve factor, clamped.</summary>
        public float[] AlongScale { get; }
        /// <summary>Effective per-cascade widthwise (across-travel) scale [6], clamped.</summary>
        public float[] WidthScale { get; }
        /// <summary>Per-cascade wave-frame axis (cos, sin) [6]; identity for isotropic scales, else c0 swell / c1..c5 wind.</summary>
        public float[] AxisCos { get; }
        /// <summary>Per-cascade wave-frame axis sin component [6].</summary>
        public float[] AxisSin { get; }
        /// <summary>Total geometric height-amplitude scale contributed by the amplitude curve (1 when identity or flat); multiplies the old seaAmp reference exactly.</summary>
        public float AmplitudeCurveScale { get; }

        /// <summary>Effective shortest physical wavelength for a cascade's LOD/shallow fades.</summary>
        public float EffectiveLambdaMinM(int cascade) => OceanSpectrumCascades.EffectiveLambdaMinM(cascade, AlongScale[cascade], WidthScale[cascade]);

        /// <summary>Effective nominal longest physical wavelength for a cascade.</summary>
        public float EffectiveLambdaMaxM(int cascade) => OceanSpectrumCascades.EffectiveLambdaMaxM(cascade, AlongScale[cascade], WidthScale[cascade]);

        private OceanSpectrumSetup(
            Shape shape, float oceanLevel, float[] cascadeChop, float[] windNorm, float[] swellNorm,
            float[] targetVariance, float[] slopeVariance, float[] heightBound, float[] dispBound,
            float totalHeightBound, float totalDispBound, float totalHs, float swellTargetHs, float windTargetHs,
            double[] rawWindSums, double[] rawSwellSums, double[] rawWindK2, double[] rawSwellK2,
            float amplitudeCurveScale)
        {
            Quality = shape.Quality;
            Resolution = shape.Resolution;
            Signature = shape.Signature;
            Seed = shape.Seed;
            Model = shape.Model;
            BaseWindU10 = shape.BaseWindU10;
            FetchM = shape.FetchM;
            WindDir = shape.WindDir;
            SwellDir = shape.SwellDir;
            SwellPeriodS = shape.SwellPeriodS;
            SwellSpreadRad = shape.SwellSpreadRad;
            Alignment = shape.Alignment;
            Turbulence = shape.Turbulence;
            Chop = shape.Chop;
            CascadeChop = cascadeChop;
            FoldStart = shape.FoldStart;
            FoldSoftness = shape.FoldSoftness;
            WindNorm = windNorm;
            SwellNorm = swellNorm;
            TargetVariance = targetVariance;
            SlopeVariance = slopeVariance;
            HeightBound = heightBound;
            DispBound = dispBound;
            TotalHeightBound = totalHeightBound;
            TotalDispBound = totalDispBound;
            TotalHs = totalHs;
            SwellTargetHs = swellTargetHs;
            WindTargetHs = windTargetHs;
            OceanLevel = oceanLevel;
            HorizontalScale = shape.HorizontalScale;
            AlongScale = (float[])shape.AlongScale.Clone();
            WidthScale = (float[])shape.WidthScale.Clone();
            AxisCos = (float[])shape.AxisCos.Clone();
            AxisSin = (float[])shape.AxisSin.Clone();
            AmplitudeCurveScale = amplitudeCurveScale;
            _rawWindSums = rawWindSums;
            _rawSwellSums = rawSwellSums;
            _rawWindK2 = rawWindK2;
            _rawSwellK2 = rawSwellK2;
        }

        // ------------------------------------------------------------------------
        // Static shape + level refresh.
        // ------------------------------------------------------------------------

        /// <summary>
        /// Cheap hash of the static shape inputs for cache invalidation. Hashes resolution,
        /// model, base U10, fetch, wind/swell headings, swell period/spread, alignment,
        /// turbulence, seed, tiles/bands and fold thresholds; it deliberately does NOT hash
        /// time, wave heights, gains, chop, swell height or the Auto amplitude scale (all of
        /// those are refreshed by <see cref="WithLevels"/>).
        /// </summary>
        public static int StaticSignature(OceanSettings settings, OceanSeaState seaState, EngineEnvironment? environment, int resolution)
        {
            if (settings is null) throw new ArgumentNullException(nameof(settings));
            return ResolveShape(settings, seaState, environment, resolution).Signature;
        }

        /// <summary>
        /// Builds the static shape and level fields at <paramref name="resolution"/> (0 = the
        /// settings quality tier's geometric resolution). The environment is needed only for
        /// the Auto wind-speed shape path (oceanWindSpeed &lt; 0); when null, the base U10 falls
        /// back to seaState.U10 / seaState.Gust. Pass the same Environment that produced
        /// <paramref name="seaState"/>.
        /// </summary>
        public static OceanSpectrumSetup Build(OceanSettings settings, OceanSeaState seaState, EngineEnvironment? environment, int resolution)
        {
            if (settings is null) throw new ArgumentNullException(nameof(settings));
            Shape shape = ResolveShape(settings, seaState, environment, resolution);
            int grid = Math.Min(shape.Resolution, 256);
            double[] rawWind = new double[OceanSpectrumCascades.Count];
            double[] rawSwell = new double[OceanSpectrumCascades.Count];
            double[] rawWindK2 = new double[OceanSpectrumCascades.Count];
            double[] rawSwellK2 = new double[OceanSpectrumCascades.Count];
            for (int c = 0; c < OceanSpectrumCascades.Count; c++)
            {
                if (c >= OceanSpectrumCascades.GeometricCount && OceanSpectrumCascades.ResolutionForCascade(shape.Quality, c) <= 0) continue;
                ComputeRawBandSums(shape, c, grid, out rawWind[c], out rawSwell[c], out rawWindK2[c], out rawSwellK2[c]);
            }
            return CreateSetup(shape, settings, seaState, rawWind, rawSwell, rawWindK2, rawSwellK2);
        }

        /// <summary>
        /// Refreshes the cheap level-dependent fields for a new frame without recomputing the
        /// raw band sums: wave height / swell height / Auto amplitude scale (total Hs, targets,
        /// norms), cascade gains, chop (per-band chop + displacement bounds), fold thresholds,
        /// ocean level and the level bounds. A different resolution rebuilds the setup instead.
        /// Static shape inputs (base wind, fetch, headings, model, seed, alignment, turbulence)
        /// must be unchanged; use <see cref="StaticSignature"/> to detect those.
        /// </summary>
        public OceanSpectrumSetup WithLevels(OceanSettings settings, OceanSeaState seaState, int resolution)
        {
            if (settings is null) throw new ArgumentNullException(nameof(settings));
            if (resolution > 0 && resolution != Resolution) return Build(settings, seaState, null, resolution);
            Shape shape = ShapeFromSetup();
            shape.Chop = ClampFinite(settings.oceanSpectrumChop, 0f, 2f);
            shape.FoldStart = ClampFinite(settings.oceanSpectrumFoldStart, -2f, 2f);
            shape.FoldSoftness = MathF.Max(ClampFinite(settings.oceanSpectrumFoldSoftness, 1e-4f, 4f), 1e-4f);
            shape.Signature = ComputeSignature(shape);
            return CreateSetup(shape, settings, seaState, _rawWindSums, _rawSwellSums, _rawWindK2, _rawSwellK2);
        }

        /// <summary>
        /// Provider-only view at a different synthesis grid for c0..c2: keeps the quality
        /// (tile, c3..c5 resolutions), static shape, norms and bounds; the signature stays the
        /// build signature (this is not a new static shape).
        /// </summary>
        internal OceanSpectrumSetup WithResolution(int resolution)
        {
            if (resolution == Resolution) return this;
            if (resolution < 256) resolution = 256; // keeps every band inside the 256-point integration grid
            if ((resolution & (resolution - 1)) != 0) throw new ArgumentException("Resolution override must be a power of two.", nameof(resolution));
            Shape shape = ShapeFromSetup();
            shape.Resolution = resolution;
            return new OceanSpectrumSetup(shape, OceanLevel, CascadeChop, WindNorm, SwellNorm, TargetVariance, SlopeVariance,
                HeightBound, DispBound, TotalHeightBound, TotalDispBound, TotalHs, SwellTargetHs, WindTargetHs,
                _rawWindSums, _rawSwellSums, _rawWindK2, _rawSwellK2, AmplitudeCurveScale);
        }

        private Shape ShapeFromSetup() => new Shape
        {
            Resolution = Resolution,
            Quality = Quality,
            Seed = Seed,
            Model = Model,
            BaseWindU10 = BaseWindU10,
            FetchM = FetchM,
            WindDir = WindDir,
            SwellDir = SwellDir,
            SwellPeriodS = SwellPeriodS,
            SwellSpreadRad = SwellSpreadRad,
            Alignment = Alignment,
            Turbulence = Turbulence,
            Chop = Chop,
            FoldStart = FoldStart,
            FoldSoftness = FoldSoftness,
            HorizontalScale = HorizontalScale,
            AlongScale = (float[])AlongScale.Clone(),
            WidthScale = (float[])WidthScale.Clone(),
            AxisCos = (float[])AxisCos.Clone(),
            AxisSin = (float[])AxisSin.Clone(),
            Signature = Signature,
        };

        private static Shape ResolveShape(OceanSettings settings, OceanSeaState seaState, EngineEnvironment? environment, int resolution)
        {
            if (settings is null) throw new ArgumentNullException(nameof(settings));
            if (resolution <= 0) resolution = OceanSpectrumCascades.ResolutionFor(settings.oceanQuality);
            if (resolution < 128 || (resolution & (resolution - 1)) != 0)
                throw new ArgumentException("Spectral resolution must be a power of two >= 128.", nameof(resolution));

            OceanSpectrumModel model = settings.oceanSpectrumModel;
            if ((int)model < 0 || (int)model > 2) model = OceanSpectrumModel.Jonswap;

            float baseU10 = ShapeU10(settings, seaState, environment);
            float fetchM = ClampFinite(settings.oceanFetchM, 1f, 1e7f);
            float windDeg = ResolveWindDegrees(settings, seaState);
            float2 windDir = OceanGenera.WindDirFromDegrees(windDeg);
            float swellDeg = float.IsFinite(settings.oceanSwellDirectionDeg) ? settings.oceanSwellDirectionDeg : 0f;
            float2 swellDir = OceanGenera.WindDirFromDegrees(swellDeg);
            float swellPeriod = ClampFinite(settings.oceanSwellPeriodS, 0.25f, 120f);
            float swellSpreadRad = ClampFinite(settings.oceanSwellSpreadDeg, 0.5f, 179f) * DegToRad;

            float horizontalScale = ClampFinite(settings.oceanSpectrumHorizontalScale,
                OceanSpectrumCascades.HorizontalScaleMin, OceanSpectrumCascades.HorizontalScaleMax);
            float[] alongScale = new float[OceanSpectrumCascades.Count];
            float[] widthScale = new float[OceanSpectrumCascades.Count];
            float[] axisCos = new float[OceanSpectrumCascades.Count];
            float[] axisSin = new float[OceanSpectrumCascades.Count];
            for (int c = 0; c < OceanSpectrumCascades.Count; c++)
            {
                float requestedWavelength = ClampFinite(OceanSpectrumCascades.RequestedWavelengthScale(settings, c),
                    OceanSpectrumCascades.HorizontalScaleMin, OceanSpectrumCascades.HorizontalScaleMax);
                float wavelengthCurve = OceanCurves.EvaluateFactor(settings.oceanSpectrumWavelengthCurve, c / 5f);
                if (!float.IsFinite(wavelengthCurve)) wavelengthCurve = 1f;
                alongScale[c] = Math.Clamp(horizontalScale * requestedWavelength * wavelengthCurve,
                    OceanSpectrumCascades.HorizontalScaleMin, OceanSpectrumCascades.HorizontalScaleMax);
                widthScale[c] = ClampFinite(OceanSpectrumCascades.RequestedWidthScale(settings, c),
                    OceanSpectrumCascades.HorizontalScaleMin, OceanSpectrumCascades.HorizontalScaleMax);

                // Isotropic scales need no wave-axis rotation: keeping the world-aligned frame
                // preserves the exact baseline (and keeps uniform scaling free of direction
                // coupling). Anisotropic width follows the cascade axis: c0 swell, c1..c5 wind.
                bool isotropic = MathF.Abs(alongScale[c] - widthScale[c]) <= 1e-7f;
                float2 axis = isotropic ? new float2(1f, 0f) : (c == 0 ? swellDir : windDir);
                float axisLength = MathF.Sqrt(axis.x * axis.x + axis.y * axis.y);
                if (!(axisLength > 1e-5f) || !float.IsFinite(axisLength)) axis = new float2(1f, 0f);
                else if (MathF.Abs(axisLength - 1f) > 1e-6f) axis /= axisLength;
                axisCos[c] = axis.x;
                axisSin[c] = axis.y;
            }

            var shape = new Shape
            {
                Resolution = resolution,
                Quality = OceanSpectrumCascades.QualityForResolution(resolution),
                Seed = settings.oceanSeed,
                Model = model,
                BaseWindU10 = baseU10,
                FetchM = fetchM,
                WindDir = windDir,
                SwellDir = swellDir,
                SwellPeriodS = swellPeriod,
                SwellSpreadRad = swellSpreadRad,
                Alignment = ClampFinite(settings.oceanSpectrumAlignment, 0f, 1f),
                Turbulence = ClampFinite(settings.oceanSpectrumTurbulence, 0f, 1f),
                Chop = ClampFinite(settings.oceanSpectrumChop, 0f, 2f),
                FoldStart = ClampFinite(settings.oceanSpectrumFoldStart, -2f, 2f),
                FoldSoftness = MathF.Max(ClampFinite(settings.oceanSpectrumFoldSoftness, 1e-4f, 4f), 1e-4f),
                HorizontalScale = horizontalScale,
                AlongScale = alongScale,
                WidthScale = widthScale,
                AxisCos = axisCos,
                AxisSin = axisSin,
            };
            shape.Signature = ComputeSignature(shape);
            return shape;
        }

        private static float ShapeU10(OceanSettings settings, OceanSeaState seaState, EngineEnvironment? environment)
        {
            float windSpeed = settings.oceanWindSpeed;
            float u10;
            if (settings.oceanSeaState == OceanSeaStateMode.Auto)
            {
                if (windSpeed >= 0f)
                {
                    u10 = windSpeed;
                }
                else if (environment is not null)
                {
                    u10 = 4f + 20f * ClampFinite(environment.windStrength, 0f, 1f);
                }
                else
                {
                    float gust = float.IsFinite(seaState.Gust) ? MathF.Max(seaState.Gust, 1e-3f) : 1f;
                    float gusted = float.IsFinite(seaState.U10) ? seaState.U10 : 10f;
                    u10 = gusted / gust;
                }
            }
            else
            {
                u10 = windSpeed >= 0f ? windSpeed : 10f;
            }
            return ClampFinite(u10, 0f, 40f);
        }

        private static float ResolveWindDegrees(OceanSettings settings, OceanSeaState seaState)
        {
            float deg = seaState.WindDirDeg;
            float2 dir = seaState.WindDir;
            bool hasVector = float.IsFinite(dir.x) && float.IsFinite(dir.y) && (dir.x != 0f || dir.y != 0f);
            if (float.IsFinite(deg) && hasVector) return deg;
            return float.IsFinite(settings.oceanWindDirectionDeg) ? settings.oceanWindDirectionDeg : 0f;
        }

        private static int ComputeSignature(Shape shape)
        {
            uint hash = 2166136261u;
            MixU(ref hash, 1u);
            MixU(ref hash, (uint)shape.Resolution);
            MixU(ref hash, (uint)shape.Quality);
            MixU(ref hash, (uint)shape.Model);
            MixU(ref hash, (uint)shape.Seed);
            MixF(ref hash, shape.BaseWindU10);
            MixF(ref hash, shape.FetchM);
            MixF(ref hash, shape.WindDir.x);
            MixF(ref hash, shape.WindDir.y);
            MixF(ref hash, shape.SwellDir.x);
            MixF(ref hash, shape.SwellDir.y);
            MixF(ref hash, shape.SwellPeriodS);
            MixF(ref hash, shape.SwellSpreadRad);
            MixF(ref hash, shape.Alignment);
            MixF(ref hash, shape.Turbulence);
            MixF(ref hash, shape.FoldStart);
            MixF(ref hash, shape.FoldSoftness);
            MixF(ref hash, shape.HorizontalScale);
            for (int c = 0; c < OceanSpectrumCascades.Count; c++)
            {
                MixF(ref hash, OceanSpectrumCascades.TileM(c, shape.Quality));
                MixF(ref hash, OceanSpectrumCascades.LambdaMinM(c));
                MixF(ref hash, OceanSpectrumCascades.LambdaMaxM(c));
                MixF(ref hash, shape.AlongScale[c]);
                MixF(ref hash, shape.WidthScale[c]);
                MixF(ref hash, shape.AxisCos[c]);
                MixF(ref hash, shape.AxisSin[c]);
            }
            return (int)hash;
        }

        private static void MixU(ref uint hash, uint value)
        {
            unchecked
            {
                hash ^= value;
                hash *= 16777619u;
            }
        }

        private static void MixF(ref uint hash, float value) => MixU(ref hash, BitConverter.SingleToUInt32Bits(value));

        private static void ComputeRawBandSums(Shape shape, int cascade, int grid, out double sumWind, out double sumSwell, out double sumWindK2, out double sumSwellK2)
        {
            sumWind = 0d;
            sumSwell = 0d;
            sumWindK2 = 0d;
            sumSwellK2 = 0d;
            int n = grid;
            int half = n / 2;
            float tileM = OceanSpectrumCascades.TileM(cascade, shape.Quality);
            float dk = TwoPi / tileM;
            float axisCos = shape.AxisCos[cascade];
            float axisSin = shape.AxisSin[cascade];
            float2 localWind = OceanSpectrumCascades.ToLocal(shape.WindDir, axisCos, axisSin);
            float2 localSwell = OceanSpectrumCascades.ToLocal(shape.SwellDir, axisCos, axisSin);
            float windAngle = MathF.Atan2(localWind.y, localWind.x);
            float swellAngle = MathF.Atan2(localSwell.y, localSwell.x);
            float invAlong2 = 1f / (shape.AlongScale[cascade] * shape.AlongScale[cascade]);
            float invWidth2 = 1f / (shape.WidthScale[cascade] * shape.WidthScale[cascade]);
            for (int iz = 0; iz < n; iz++)
            {
                if (iz == half) continue;
                float kz = (iz < half ? iz : iz - n) * dk;
                for (int ix = 0; ix < n; ix++)
                {
                    if (ix == half) continue;
                    float kx = (ix < half ? ix : ix - n) * dk;
                    float k2 = kx * kx + kz * kz;
                    if (k2 <= 1e-12f) continue;
                    float k = MathF.Sqrt(k2);
                    float mask = OceanSpectrumCascades.BandMask(cascade, k);
                    if (mask <= 0f) continue;
                    float pw = RawWindSpectrumCore(shape.Model, shape.BaseWindU10, shape.FetchM, windAngle, shape.Alignment, shape.Turbulence, kx, kz, k);
                    float ps = RawSwellSpectrumCore(swellAngle, shape.SwellPeriodS, shape.SwellSpreadRad, kx, kz, k);
                    // Physical k for slope variance after the sampling/derivative remap:
                    // k_q = (k_par / sAlong, k_perp / sWidth). Band mask and raw shape stay on
                    // the base texture grid k, so band coverage is unchanged.
                    float kPhys2 = kx * kx * invAlong2 + kz * kz * invWidth2;
                    sumWind += (double)(pw * mask);
                    sumSwell += (double)(ps * mask);
                    sumWindK2 += (double)(pw * mask) * kPhys2;
                    sumSwellK2 += (double)(ps * mask) * kPhys2;
                }
            }
        }

        private static OceanSpectrumSetup CreateSetup(Shape shape, OceanSettings settings, OceanSeaState seaState, double[] rawWindSums, double[] rawSwellSums, double[] rawWindK2, double[] rawSwellK2)
        {
            float autoScale = AutoScale(settings, seaState);
            float totalHs = ClampFinite(settings.oceanWaveHeight * settings.oceanWaveScale * autoScale, 0f, 20f);
            float swellRaw = settings.oceanSwellHeightM * settings.oceanWaveScale * autoScale;
            float swellTargetHs = MathF.Min(MathF.Max(float.IsFinite(swellRaw) ? swellRaw : 0f, 0f), 0.9f * totalHs);
            float totalVar = (totalHs * 0.25f) * (totalHs * 0.25f);
            float swellVar = (swellTargetHs * 0.25f) * (swellTargetHs * 0.25f);
            float windVar = MathF.Max(totalVar - swellVar, 0f);
            float windTargetHs = 4f * MathF.Sqrt(windVar);

            double swGeom = rawWindSums[0] + rawWindSums[1] + rawWindSums[2];
            double ssGeom = rawSwellSums[0] + rawSwellSums[1] + rawSwellSums[2];
            float windUnit = windVar / MathF.Max((float)swGeom, SpectrumEps);
            float swellUnit = swellVar / MathF.Max((float)ssGeom, SpectrumEps);

            float chop = shape.Chop;
            float[] cascadeChop = new float[OceanSpectrumCascades.Count];
            cascadeChop[0] = chop * 0.85f;
            cascadeChop[1] = chop * 0.95f;
            cascadeChop[2] = chop * 0.65f;
            cascadeChop[3] = 0f;

            float[] rawVar = new float[OceanSpectrumCascades.Count];
            for (int c = 0; c < OceanSpectrumCascades.Count; c++)
            {
                bool enabled = c < OceanSpectrumCascades.GeometricCount
                    || OceanSpectrumCascades.ResolutionForCascade(shape.Quality, c) > 0;
                float rv;
                if (!enabled) rv = 0f;
                else if (c < OceanSpectrumCascades.GeometricCount) rv = 2f * (windUnit * (float)rawWindSums[c] + swellUnit * (float)rawSwellSums[c]);
                else rv = 2f * ((float)rawWindSums[c] + (float)rawSwellSums[c]); // detail: unit norms
                rawVar[c] = float.IsFinite(rv) && rv > 0f ? rv : 0f;
            }

            float[] gain =
            {
                ClampFinite(settings.oceanSpectrumGainSwell, 0f, 4f),
                ClampFinite(settings.oceanSpectrumGainWind, 0f, 4f),
                ClampFinite(settings.oceanSpectrumGainRipple, 0f, 4f),
                0f,
            };
            float gainDetail = ClampFinite(settings.oceanSpectrumGainDetail, 0f, 4f);

            // Multi-scale energy allocation calibrated from the look target. The ripple
            // cascade holds about 5% of total variance (capped at 0.03) so 0.5-5 m ripples are
            // genuinely 3D; the long-swell/wind split follows the physical band mix with the
            // long cascade capped at 68% of the residual variance. Without this cap a 25-50 m
            // wind peak left the wind cascade nearly empty and the hero read as smooth swells;
            // with it the swell preset carries roughly 64/31/5% of variance and steep 5-25 m
            // chop stays visible. Hs (total variance) is unchanged.
            float[] target = new float[OceanSpectrumCascades.Count];
            if (totalVar > SpectrumEps)
            {
                float rippleVar = Math.Clamp(totalVar * 0.05f, 0.0009f, 0.03f);
                float remaining = MathF.Max(totalVar - rippleVar, 0f);
                float base0 = rawVar[0] * 0.5f;
                float base1 = rawVar[1] * 0.5f;
                float baseSum = base0 + base1;
                if (baseSum > SpectrumEps)
                {
                    target[0] = remaining * (base0 / baseSum);
                    target[1] = remaining * (base1 / baseSum);
                }
                else
                {
                    target[0] = remaining * 0.68f;
                    target[1] = remaining * 0.32f;
                }
                float cap0 = 0.68f * remaining;
                if (target[0] > cap0)
                {
                    target[1] += target[0] - cap0;
                    target[0] = cap0;
                }
                target[2] = rippleVar;
            }
            for (int c = 0; c < OceanSpectrumCascades.GeometricCount; c++) target[c] *= gain[c] * gain[c];

            // c3..c5: normal-only micro-detail cascades, normalised to a target SLOPE RMS rather
            // than the tiny physical high-frequency tail. Base slope targets are [0.08, 0.06, 0.04]
            // metres per metre at gainDetail = 1 and scale linearly with gainDetail (gainDetail = 2
            // gives [0.16, 0.12, 0.08], matching the look calibration). A height variance of
            // (baseSlope * gainDetail / kCenter)^2 produces that slope RMS at the band centre.
            // Disabled tiers (Low) and gainDetail = 0 give 0; a zero raw spectrum (U10 = 0 and no
            // swell) cannot shape detail and also gives 0.
            for (int c = OceanSpectrumCascades.GeometricCount; c < OceanSpectrumCascades.Count; c++)
            {
                bool detailEnabled = OceanSpectrumCascades.ResolutionForCascade(shape.Quality, c) > 0;
                if (detailEnabled && gainDetail > 0f && rawVar[c] > 0f)
                {
                    float baseSlope = DetailBaseSlope(c) * gainDetail;
                    float kCenter = OceanSpectrumCascades.CenterK(c);
                    float sigma = baseSlope / kCenter;
                    // Horizontal scaling changes the physical slope at the base normals
                    // target. Compensate the detail height variance so the normal-slope RMS
                    // stays the base target: isotropic scales multiply by s^2; anisotropic
                    // scales divide by the mean physical k^2 ratio, giving
                    // 2*sAlong^2*sWidth^2 / (sAlong^2 + sWidth^2).
                    float along = shape.AlongScale[c];
                    float width = shape.WidthScale[c];
                    float slopeCompensation = 1f;
                    if (along != 1f || width != 1f)
                    {
                        float denom = along * along + width * width;
                        if (denom > SpectrumEps)
                            slopeCompensation = 2f * along * along * width * width / denom;
                    }
                    target[c] = sigma * sigma * slopeCompensation;
                }
                else
                {
                    target[c] = 0f;
                }
            }

            // Per-cascade amplitude envelope (x = c/5, y = amplitude multiplier 0..4). It
            // multiplies each target amplitude, so variance scales by y^2. After the curve is
            // applied, the geometric height total is used to scale the crest/seaAmp reference;
            // that keeps foam/crest thresholds proportional to the actual geometric amplitude
            // interpolation while the old waveScale*waveHeight*auto formula is unchanged at y=1.
            float[] amplitudeFactor = new float[OceanSpectrumCascades.Count];
            for (int c = 0; c < OceanSpectrumCascades.Count; c++)
            {
                amplitudeFactor[c] = ClampFinite(
                    OceanCurves.EvaluateFactor(settings.oceanSpectrumAmplitudeCurve, c / 5f), 0f, 4f);
            }
            float[] targetBeforeCurve = new float[OceanSpectrumCascades.Count];
            for (int c = 0; c < OceanSpectrumCascades.Count; c++) targetBeforeCurve[c] = target[c];
            for (int c = 0; c < OceanSpectrumCascades.Count; c++) target[c] *= amplitudeFactor[c] * amplitudeFactor[c];

            bool amplitudeIdentity = true;
            for (int c = 0; c < OceanSpectrumCascades.Count; c++)
                if (amplitudeFactor[c] != 1f) { amplitudeIdentity = false; break; }
            float amplitudeCurveScale = 1f;
            if (!amplitudeIdentity)
            {
                double baseGeom = targetBeforeCurve[0] + targetBeforeCurve[1] + targetBeforeCurve[2];
                double curveGeom = target[0] + target[1] + target[2];
                if (baseGeom > SpectrumEps && curveGeom >= 0d)
                    amplitudeCurveScale = (float)Math.Sqrt(curveGeom / baseGeom);
                if (!float.IsFinite(amplitudeCurveScale)) amplitudeCurveScale = 1f;
                amplitudeCurveScale = Math.Clamp(amplitudeCurveScale, 0f, 4f);
            }

            float[] windNorm = new float[OceanSpectrumCascades.Count];
            float[] swellNorm = new float[OceanSpectrumCascades.Count];
            for (int c = 0; c < OceanSpectrumCascades.Count; c++)
            {
                if (target[c] > 0f && rawVar[c] > 1e-20f)
                {
                    float scale = target[c] / rawVar[c];
                    float unitW = c < OceanSpectrumCascades.GeometricCount ? windUnit : 1f;
                    float unitS = c < OceanSpectrumCascades.GeometricCount ? swellUnit : 1f;
                    float wn = scale * unitW;
                    float sn = scale * unitS;
                    windNorm[c] = float.IsFinite(wn) ? wn : 0f;
                    swellNorm[c] = float.IsFinite(sn) ? sn : 0f;
                }
            }

            // Analytic slope-variance carry: 2*sum(k^2 * P_final * mask) over the band, i.e. the
            // mean of (h_x^2 + h_z^2) for the cascade. For c3..c5 (J=1, slopes = -h_x,-h_z) this is
            // exactly mean(nsx^2 + nsz^2); for c0..c2 it is the linear slope variance before the
            // 1/max(J,0.08) normalisation (a carry for wind roughness / detailVar).
            float[] slopeVariance = new float[OceanSpectrumCascades.Count];
            for (int c = 0; c < OceanSpectrumCascades.Count; c++)
            {
                if (target[c] > 0f && rawVar[c] > 1e-20f)
                {
                    float scale = target[c] / rawVar[c];
                    float unitW = c < OceanSpectrumCascades.GeometricCount ? windUnit : 1f;
                    float unitS = c < OceanSpectrumCascades.GeometricCount ? swellUnit : 1f;
                    double sv = 2.0 * scale * ((double)unitW * rawWindK2[c] + (double)unitS * rawSwellK2[c]);
                    slopeVariance[c] = double.IsFinite(sv) && sv > 0.0 ? (float)sv : 0f;
                }
            }

            float[] heightBound = new float[OceanSpectrumCascades.Count];
            float[] dispBound = new float[OceanSpectrumCascades.Count];
            for (int c = 0; c < OceanSpectrumCascades.GeometricCount; c++)
            {
                float sigma = MathF.Sqrt(MathF.Max(target[c], 0f));
                heightBound[c] = MathF.Max(4.0f * sigma, 0.02f);
                dispBound[c] = cascadeChop[c] * 2.2f * sigma + 0.05f;
            }
            float totalHeightBound = heightBound[0] + heightBound[1] + heightBound[2];
            float totalDispBound = dispBound[0] + dispBound[1] + dispBound[2];
            float oceanLevel = float.IsFinite(settings.oceanLevel) ? settings.oceanLevel : 0f;

            return new OceanSpectrumSetup(shape, oceanLevel, cascadeChop, windNorm, swellNorm, target, slopeVariance,
                heightBound, dispBound, totalHeightBound, totalDispBound, totalHs, swellTargetHs, windTargetHs,
                rawWindSums, rawSwellSums, rawWindK2, rawSwellK2, amplitudeCurveScale);
        }

        // Base slope RMS (m/m) of the normal-only detail cascades at gainDetail = 1; multiplied by
        // gainDetail in CreateSetup (gainDetail = 2 -> 0.16 / 0.12 / 0.08).
        private static float DetailBaseSlope(int cascade) => cascade switch
        {
            3 => 0.08f,
            4 => 0.06f,
            5 => 0.04f,
            _ => 0f,
        };

        private static float AutoScale(OceanSettings settings, OceanSeaState seaState)
        {
            if (settings.oceanSeaState != OceanSeaStateMode.Auto) return 1f;
            float s = seaState.AmplitudeScale;
            return float.IsFinite(s) ? Math.Clamp(s, 0f, 8f) : 1f;
        }

        // ------------------------------------------------------------------------
        // Raw spectrum helpers (float formulas mirrorable in HLSL).
        // ------------------------------------------------------------------------

        private static float WrapPi(float a)
        {
            a %= TwoPi;
            if (a > MathF.PI) a -= TwoPi;
            else if (a < -MathF.PI) a += TwoPi;
            return a;
        }

        private static float PeakOmega(float u10, float fetchM)
        {
            if (!(u10 > 1e-3f)) return float.PositiveInfinity;
            float t = OceanSpectrumCascades.Gravity * fetchM / (u10 * u10);
            float tp = 0.286f * (u10 / OceanSpectrumCascades.Gravity) * MathF.Pow(t, 1f / 3f);
            return tp > 0f ? TwoPi / tp : float.PositiveInfinity;
        }

        private static float JonswapShape(float omega, float omegaP, float gamma)
        {
            if (!(omega > 0f) || !float.IsFinite(omegaP) || !(omegaP > 0f)) return 0f;
            float ratio = omegaP / omega;
            float ratio2 = ratio * ratio;
            float s = MathF.Exp(-1.25f * ratio2 * ratio2);
            if (gamma > 1f)
            {
                float sigma = omega <= omegaP ? 0.07f : 0.09f;
                float d = (omega - omegaP) / (sigma * omegaP);
                s *= MathF.Pow(gamma, MathF.Exp(-0.5f * d * d));
            }
            float w2 = omega * omega;
            return s / (w2 * w2 * omega);
        }

        private static float WindDirectional(float kx, float kz, float windAngle, float alignment, float turbulence)
        {
            float theta = MathF.Atan2(kz, kx);
            float delta = WrapPi(theta - windAngle);
            float cosHalf = MathF.Cos(0.5f * delta);
            float lobe = 0f;
            if (cosHalf > 0f)
            {
                float s = 0.5f + 31.5f * alignment * alignment;
                lobe = MathF.Pow(cosHalf, 2f * s);
            }
            float iso = 0.35f * turbulence;
            return (1f - iso) * lobe + iso * 0.5f;
        }

        private static float SwellSpreadExponent(float spreadRad)
        {
            float c = MathF.Cos(0.5f * spreadRad);
            if (!(c > 0f) || c >= 1f) return 128f;
            float denom = 2f * MathF.Log(c);
            if (!(denom < 0f)) return 128f;
            float s = -0.69314718f / denom;
            if (!float.IsFinite(s)) return 128f;
            return s < 1f ? 1f : (s > 128f ? 128f : s);
        }

        private static float SwellDirectional(float kx, float kz, float swellAngle, float spreadRad)
        {
            float theta = MathF.Atan2(kz, kx);
            float delta = WrapPi(theta - swellAngle);
            float cosHalf = MathF.Cos(0.5f * delta);
            if (!(cosHalf > 0f)) return 0f;
            float s = SwellSpreadExponent(spreadRad);
            return MathF.Pow(cosHalf, 2f * s);
        }

        private static float RawWindSpectrumCore(
            OceanSpectrumModel model, float baseU10, float fetchM, float windAngle,
            float alignment, float turbulence, float kx, float kz, float k)
        {
            float dir = WindDirectional(kx, kz, windAngle, alignment, turbulence);
            float shape;
            if (model == OceanSpectrumModel.Phillips)
            {
                float lw = baseU10 * baseU10 / OceanSpectrumCascades.Gravity;
                if (!(lw > 0f)) return 0f;
                float t = k * lw;
                float k2 = k * k;
                shape = MathF.Exp(-1f / (t * t)) / (k2 * k2) * MathF.Exp(-k2 * 0.0625f);
            }
            else
            {
                float omega = MathF.Sqrt(OceanSpectrumCascades.Gravity * k);
                float omegaP = PeakOmega(baseU10, fetchM);
                float gamma = model == OceanSpectrumModel.Jonswap ? 3.3f : 1f;
                float sOmega = JonswapShape(omega, omegaP, gamma);
                // Wind-sea high-frequency tilt: only wind JONSWAP/PM, only above omegaP.
                if (float.IsFinite(omegaP) && omegaP > 0f && omega > omegaP)
                    sOmega *= MathF.Pow(omega / omegaP, OceanSpectrumCascades.WindTailTilt);
                shape = sOmega * omega / (2f * k * k);
            }
            return shape * dir;
        }

        private static float RawSwellSpectrumCore(float swellAngle, float swellPeriodS, float swellSpreadRad, float kx, float kz, float k)
        {
            float dir = SwellDirectional(kx, kz, swellAngle, swellSpreadRad);
            if (dir <= 0f) return 0f;
            float omega = MathF.Sqrt(OceanSpectrumCascades.Gravity * k);
            float omegaP = TwoPi / swellPeriodS;
            float shape = JonswapShape(omega, omegaP, 3.3f) * omega / (2f * k * k);
            return shape * dir;
        }

        // Shared raw-spectrum entry points used by the public CPU reference helpers and by
        // the CPU FFT reference (the latter reads the same setup fields).
        internal static float RawWindSpectrumForSetup(OceanSpectrumSetup setup, float kx, float kz, float k)
        {
            float windAngle = MathF.Atan2(setup.WindDir.y, setup.WindDir.x);
            return RawWindSpectrumCore(setup.Model, setup.BaseWindU10, setup.FetchM, windAngle, setup.Alignment, setup.Turbulence, kx, kz, k);
        }

        internal static float RawSwellSpectrumForSetup(OceanSpectrumSetup setup, float kx, float kz, float k)
        {
            float swellAngle = MathF.Atan2(setup.SwellDir.y, setup.SwellDir.x);
            return RawSwellSpectrumCore(swellAngle, setup.SwellPeriodS, setup.SwellSpreadRad, kx, kz, k);
        }

        // Per-cascade variants: the FFT grid is the cascade's wave frame, so the wind/swell
        // headings are rotated into that frame before the directional lobes are evaluated.
        // At the identity scales the axis is (1, 0), which is exactly the old global case.
        internal static float RawWindSpectrumForSetup(OceanSpectrumSetup setup, int cascade, float kx, float kz, float k)
        {
            float2 local = OceanSpectrumCascades.ToLocal(setup.WindDir, setup.AxisCos[cascade], setup.AxisSin[cascade]);
            float windAngle = MathF.Atan2(local.y, local.x);
            return RawWindSpectrumCore(setup.Model, setup.BaseWindU10, setup.FetchM, windAngle, setup.Alignment, setup.Turbulence, kx, kz, k);
        }

        internal static float RawSwellSpectrumForSetup(OceanSpectrumSetup setup, int cascade, float kx, float kz, float k)
        {
            float2 local = OceanSpectrumCascades.ToLocal(setup.SwellDir, setup.AxisCos[cascade], setup.AxisSin[cascade]);
            float swellAngle = MathF.Atan2(local.y, local.x);
            return RawSwellSpectrumCore(swellAngle, setup.SwellPeriodS, setup.SwellSpreadRad, kx, kz, k);
        }

        internal static float ClampFinite(float value, float min, float max) => float.IsNaN(value) ? min : Math.Clamp(value, min, max);
    }

    /// <summary>One bilinear sample of a generated cascade at world XZ (no LOD fade applied).</summary>
    public readonly record struct OceanSpectrumCascadeSample(
        float Height,
        float DispX,
        float DispZ,
        float Jacobian,
        float Fold,
        float NormalSlopeX,
        float NormalSlopeZ);

    /// <summary>
    /// One generated cascade: the seven float fields on the N x N tile plus population
    /// statistics, and periodic bilinear sampling helpers over the tile.
    /// </summary>
    public sealed class OceanSpectrumCascadeData
    {
        internal OceanSpectrumCascadeData(
            int resolution, int cascade, float tileM, float lambdaMinM, float lambdaMaxM, float chop, float oceanTime,
            float scaleAlong, float scaleWidth, float axisCos, float axisSin,
            float[] height, float[] dispX, float[] dispZ, float[] jacobian, float[] fold,
            float[] normalSlopeX, float[] normalSlopeZ, float targetStd)
        {
            Resolution = resolution;
            Cascade = cascade;
            TileM = tileM;
            LambdaMinM = lambdaMinM;
            LambdaMaxM = lambdaMaxM;
            ScaleAlong = scaleAlong;
            ScaleWidth = scaleWidth;
            AxisCos = axisCos;
            AxisSin = axisSin;
            Chop = chop;
            OceanTime = oceanTime;
            Height = height;
            DispX = dispX;
            DispZ = dispZ;
            Jacobian = jacobian;
            Fold = fold;
            NormalSlopeX = normalSlopeX;
            NormalSlopeZ = normalSlopeZ;
            TargetStd = targetStd;
        }

        /// <summary>Synthesis grid side N; 0 for a cascade disabled at this quality tier (empty arrays).</summary>
        public int Resolution { get; }
        /// <summary>Cascade index 0..3.</summary>
        public int Cascade { get; }
        /// <summary>True when this cascade was generated (Resolution &gt; 0).</summary>
        public bool Enabled => Resolution > 0;
        /// <summary>Base tile side in metres used for synthesis and sampling (before horizontal scale).</summary>
        public float TileM { get; }
        /// <summary>Shortest effective physical wavelength in metres (base lambdaMin * min(along, width)); LOD fade reference.</summary>
        public float LambdaMinM { get; }
        /// <summary>Nominal longest effective physical wavelength in metres (base lambdaMax * max(along, width); c0: 400 nominal, no hard cut).</summary>
        public float LambdaMaxM { get; }
        /// <summary>Along-travel wavelength scale used for sampling; 1 is the base field.</summary>
        public float ScaleAlong { get; }
        /// <summary>Across-travel (widthwise) scale used for sampling; 1 is the base field.</summary>
        public float ScaleWidth { get; }
        /// <summary>Wave-frame axis cosine; (1,0) for isotropic scales, else c0 swell / c1..c5 wind.</summary>
        public float AxisCos { get; }
        /// <summary>Wave-frame axis sine.</summary>
        public float AxisSin { get; }
        /// <summary>Per-band displacement chop used for this cascade (0 for c3..c5).</summary>
        public float Chop { get; }
        /// <summary>Ocean clock time the arrays were generated at.</summary>
        public float OceanTime { get; }
        /// <summary>Height h(x0), metres, [z*N + x]; ignores displacement (sample at the base point).</summary>
        public float[] Height { get; }
        /// <summary>Horizontal x displacement Dx(x0) in metres, already multiplied by chop.</summary>
        public float[] DispX { get; }
        /// <summary>Horizontal z displacement Dz(x0) in metres, already multiplied by chop.</summary>
        public float[] DispZ { get; }
        /// <summary>Jacobian J(x0) = (1+Dxx)(1+Dzz) - Dxz^2; 1 where displacement is zero.</summary>
        public float[] Jacobian { get; }
        /// <summary>Fold in 0..1: saturate((FoldStart - J)/FoldSoftness).</summary>
        public float[] Fold { get; }
        /// <summary>Normal slope N.x/max(J,0.08) clamped to [-8,8]; world normal = normalize(nsx, 1, nsz).</summary>
        public float[] NormalSlopeX { get; }
        /// <summary>Normal slope N.z/max(J,0.08) clamped to [-8,8].</summary>
        public float[] NormalSlopeZ { get; }

        /// <summary>Population mean height (m); analytically ~0 (DC skipped).</summary>
        public float MeanHeight { get; internal set; }
        /// <summary>Population standard deviation of height (m); should match <see cref="TargetStd"/> within sampling noise.</summary>
        public float StdHeight { get; internal set; }
        /// <summary>sqrt(TargetVariance[cascade]) the synthesis was normalised to.</summary>
        public float TargetStd { get; internal set; }
        /// <summary>Minimum height on the tile (m).</summary>
        public float MinHeight { get; internal set; }
        /// <summary>Maximum height on the tile (m).</summary>
        public float MaxHeight { get; internal set; }
        /// <summary>Maximum |height| on the tile (m).</summary>
        public float MaxAbsHeight { get; internal set; }
        /// <summary>Maximum |(Dx,Dz)| on the tile (m); compare with OceanSpectrumSetup.DispBound.</summary>
        public float MaxAbsDisp { get; internal set; }
        /// <summary>Mean Jacobian on the tile.</summary>
        public float MeanJacobian { get; internal set; }
        /// <summary>Minimum Jacobian on the tile.</summary>
        public float MinJacobian { get; internal set; }
        /// <summary>Fraction of tile nodes with fold &gt; 0 (raw fold area).</summary>
        public float FoldCoverage { get; internal set; }
        /// <summary>Fraction of tile nodes with fold &gt; 0.5.</summary>
        public float FoldHalfCoverage { get; internal set; }
        /// <summary>Mean fold on the tile.</summary>
        public float MeanFold { get; internal set; }
        /// <summary>Maximum fold on the tile.</summary>
        public float MaxFold { get; internal set; }

        /// <summary>
        /// All seven fields at world XZ using the periodic bilinear node convention:
        /// node i sits at x = i*L/N, so the bilinear tap is fx = frac(x/tile)*N, wrap with
        /// &amp;(N-1) (equivalent to sampling UV = frac(x/tile + 0.5/N) on the GPU). Returns
        /// the identity sample (zeros, Jacobian 1) for a disabled cascade.
        /// </summary>
        public OceanSpectrumCascadeSample Sample(float worldX, float worldZ)
        {
            if (Resolution <= 0) return new OceanSpectrumCascadeSample(0f, 0f, 0f, 1f, 0f, 0f, 0f);
            int n = Resolution;
            float2 tex = ToTextureXZ(worldX, worldZ);
            OceanSpectrumCpuReference.SampleTap(tex.x, tex.y, TileM, n, out int x0, out int x1, out int z0, out int z1, out float tx, out float tz);
            return new OceanSpectrumCascadeSample(
                OceanSpectrumCpuReference.Bilinear(Height, n, x0, x1, z0, z1, tx, tz),
                OceanSpectrumCpuReference.Bilinear(DispX, n, x0, x1, z0, z1, tx, tz),
                OceanSpectrumCpuReference.Bilinear(DispZ, n, x0, x1, z0, z1, tx, tz),
                OceanSpectrumCpuReference.Bilinear(Jacobian, n, x0, x1, z0, z1, tx, tz),
                OceanSpectrumCpuReference.Bilinear(Fold, n, x0, x1, z0, z1, tx, tz),
                OceanSpectrumCpuReference.Bilinear(NormalSlopeX, n, x0, x1, z0, z1, tx, tz),
                OceanSpectrumCpuReference.Bilinear(NormalSlopeZ, n, x0, x1, z0, z1, tx, tz));
        }

        /// <summary>Height only at world XZ (periodic bilinear node convention); 0 for a disabled cascade.</summary>
        public float SampleHeight(float worldX, float worldZ)
        {
            if (Resolution <= 0) return 0f;
            int n = Resolution;
            float2 tex = ToTextureXZ(worldX, worldZ);
            OceanSpectrumCpuReference.SampleTap(tex.x, tex.y, TileM, n, out int x0, out int x1, out int z0, out int z1, out float tx, out float tz);
            return OceanSpectrumCpuReference.Bilinear(Height, n, x0, x1, z0, z1, tx, tz);
        }

        /// <summary>Footprint LOD fade for this cascade at <paramref name="footprintM"/> using its effective physical lambdaMin.</summary>
        public float FootprintFade(float footprintM) => OceanSpectrumCpuReference.FootprintFade(Cascade, footprintM, LambdaMinM);

        /// <summary>
        /// World XZ to periodic texture/sampling space: rotate into the cascade's wave frame,
        /// divide by the along/width scales, then subtract the base-tile origin offset. This
        /// stretches physical wavelengths by (along, width) while keeping the base tile/band.
        /// </summary>
        private float2 ToTextureXZ(float worldX, float worldZ)
        {
            float par = worldX * AxisCos + worldZ * AxisSin;
            float perp = -worldX * AxisSin + worldZ * AxisCos;
            float2 local = new(par / ScaleAlong, perp / ScaleWidth);
            return local - OceanSpectrumCascades.TileOriginM(Cascade, TileM);
        }
    }

    /// <summary>
    /// CPU reference for the handoff 02 spectrum: +i unnormalized 2D inverse FFT on the
    /// N x N tile for the 4 packed complex pairs, plus single-mode synthesis and sampling
    /// helpers. This is the numerical mirror the GPU generator/FFT/shader must match.
    /// </summary>
    public static class OceanSpectrumCpuReference
    {
        private const float TwoPi = 6.2831853071795864769f;
        private const float InvSqrt2 = 0.7071067811865475244f;
        private const float Gravity = OceanSpectrumCascades.Gravity;

        private sealed class FftPlan
        {
            public int N = 0;
            public int[] Rev = Array.Empty<int>();
            public float[] Cos = Array.Empty<float>();
            public float[] Sin = Array.Empty<float>();
        }

        private static readonly ConcurrentDictionary<int, FftPlan> Plans = new();

        // ------------------------------------------------------------------------
        // Public generation API (locked names/signatures).
        // ------------------------------------------------------------------------

        /// <summary>
        /// Generates one cascade at <paramref name="oceanTime"/> (ocean clock, seconds).
        /// c0..c2 use setup.Resolution; c3..c5 use their per-cascade detail resolution
        /// (Medium 256, High 512) and return a disabled (Resolution 0, empty arrays) result at Low.
        /// </summary>
        public static OceanSpectrumCascadeData GenerateCascade(OceanSpectrumSetup setup, int cascade, float oceanTime)
        {
            if (setup is null) throw new ArgumentNullException(nameof(setup));
            if (cascade < 0 || cascade >= OceanSpectrumCascades.Count) throw new ArgumentOutOfRangeException(nameof(cascade));
            int n = cascade < OceanSpectrumCascades.GeometricCount
                ? setup.Resolution
                : OceanSpectrumCascades.ResolutionForCascade(setup.Quality, cascade);
            if (n <= 0) return CreateDisabled(cascade);
            if (n < 8 || (n & (n - 1)) != 0)
                throw new ArgumentException("Spectral resolution must be a power of two >= 8.", nameof(setup));
            float tileM = OceanSpectrumCascades.TileM(cascade, setup.Quality);
            int count = n * n;
            float[] re = new float[count];
            float[] im = new float[count];
            var active = new List<int>();
            BuildH0(setup, cascade, n, tileM, re, im, active);
            float targetSigma = MathF.Sqrt(MathF.Max(setup.TargetVariance[cascade], 0f));
            return Synthesize(n, cascade, tileM, setup.AlongScale[cascade], setup.WidthScale[cascade],
                setup.AxisCos[cascade], setup.AxisSin[cascade],
                setup.CascadeChop[cascade], setup.FoldStart, setup.FoldSoftness, re, im, active, oceanTime, targetSigma);
        }

        /// <summary>Generates all six cascades at <paramref name="oceanTime"/>; disabled detail cascades (Low) are returned as Resolution-0 results.</summary>
        public static OceanSpectrumCascadeData[] GenerateAll(OceanSpectrumSetup setup, float oceanTime)
        {
            if (setup is null) throw new ArgumentNullException(nameof(setup));
            var result = new OceanSpectrumCascadeData[OceanSpectrumCascades.Count];
            for (int c = 0; c < OceanSpectrumCascades.Count; c++) result[c] = GenerateCascade(setup, c, oceanTime);
            return result;
        }

        /// <summary>
        /// Reference/test helper: synthesizes a single complex mode pair with the same
        /// packing, FFT and finalize path as <see cref="GenerateCascade"/>. The field is
        /// h = amplitude*cos(k.x + phase - omega*t) where k = (ix,iz) mapped through the
        /// cascade tile (no random phases, no norm). Used by the single-mode sign and
        /// displacement/derivative checks; ix/iz must not be DC or on a Nyquist line.
        /// </summary>
        public static OceanSpectrumCascadeData GenerateSingleMode(
            int resolution, int cascade, float chop, float foldStart, float foldSoftness,
            int ix, int iz, float amplitude, float phase, float oceanTime,
            float scaleAlong = 1f, float scaleWidth = 1f, float axisCos = 1f, float axisSin = 0f)
        {
            if (cascade < 0 || cascade >= OceanSpectrumCascades.Count) throw new ArgumentOutOfRangeException(nameof(cascade));
            int n = resolution;
            if (n < 8 || (n & (n - 1)) != 0) throw new ArgumentException("Resolution must be a power of two >= 8.", nameof(resolution));
            int half = n / 2;
            if (ix < 0 || ix >= n) throw new ArgumentOutOfRangeException(nameof(ix));
            if (iz < 0 || iz >= n) throw new ArgumentOutOfRangeException(nameof(iz));
            if (ix == half || iz == half) throw new ArgumentException("Nyquist lines are self-conjugate and skipped by the synthesis.");
            if (ix == 0 && iz == 0) throw new ArgumentException("DC is skipped by the synthesis.");
            float tileM = OceanSpectrumCascades.TileM(cascade, OceanSpectrumCascades.QualityForResolution(n));
            int count = n * n;
            float[] re = new float[count];
            float[] im = new float[count];
            int mirror = (((n - iz) & (n - 1)) << Log2(n)) | ((n - ix) & (n - 1));
            int idx = iz * n + ix;
            float ph = float.IsFinite(phase) ? phase : 0f;
            float halfAmp = float.IsFinite(amplitude) ? amplitude * 0.5f : 0f;
            re[idx] = halfAmp * MathF.Cos(ph);
            im[idx] = halfAmp * MathF.Sin(ph);
            var active = new List<int>(2) { idx, mirror };
            float targetSigma = MathF.Abs(halfAmp) * 1.41421356f;
            return Synthesize(n, cascade, tileM, scaleAlong, scaleWidth, axisCos, axisSin,
                chop, foldStart, foldSoftness, re, im, active, oceanTime, targetSigma);
        }

        // ------------------------------------------------------------------------
        // Sampling helpers shared by the cascade data and the provider.
        // ------------------------------------------------------------------------

        /// <summary>LOD fade for a cascade at footprintM: 1 - smoothstep(0.25*LambdaMin, 0.50*LambdaMin, footprintM); 1 at footprint &lt;= 0.</summary>
        public static float FootprintFade(int cascade, float footprintM)
        {
            if (cascade < 0 || cascade >= OceanSpectrumCascades.Count) throw new ArgumentOutOfRangeException(nameof(cascade));
            return FootprintFade(cascade, footprintM, OceanSpectrumCascades.LambdaMinM(cascade));
        }

        /// <summary>LOD fade for a cascade using its effective physical lambdaMin after horizontal scaling.</summary>
        public static float FootprintFade(int cascade, float footprintM, float lambdaMinM)
        {
            if (cascade < 0 || cascade >= OceanSpectrumCascades.Count) throw new ArgumentOutOfRangeException(nameof(cascade));
            if (!float.IsFinite(footprintM) || footprintM <= 0f) return 1f;
            float lmin = lambdaMinM;
            return 1f - OceanSpectrumCascades.Smoothstep(0.25f * lmin, 0.50f * lmin, footprintM);
        }

        /// <summary>Periodic bilinear sample of a field on the cascade tile; node i sits at x = i*L/N (fx = frac(x/tile)*N, wrap with &amp;(N-1)), matching GPU UV = frac(x/tile + 0.5/N).</summary>
        public static float PeriodicBilinear(float[] field, int resolution, float tileM, float worldX, float worldZ)
        {
            if (field is null) throw new ArgumentNullException(nameof(field));
            int n = resolution;
            if (n < 2 || (n & (n - 1)) != 0) throw new ArgumentException("Resolution must be a power of two >= 2.", nameof(resolution));
            if (!(tileM > 0f) || !float.IsFinite(tileM)) throw new ArgumentException("Tile side must be positive finite.", nameof(tileM));
            if (field.Length < n * n) throw new ArgumentException("Field must contain at least resolution^2 samples.", nameof(field));
            SampleTap(worldX, worldZ, tileM, n, out int x0, out int x1, out int z0, out int z1, out float tx, out float tz);
            return Bilinear(field, n, x0, x1, z0, z1, tx, tz);
        }

        // ------------------------------------------------------------------------
        // Raw spectrum / noise exposure for parity and CLI diagnostics.
        // ------------------------------------------------------------------------

        /// <summary>Raw wind-sea shape Pw_raw(k) (without mask and without WindNorm) at world input wavevector (kx,kz); k = |k|. For a cascade-local grid use <see cref="SpectrumPower"/>.</summary>
        public static float RawWindSpectrum(OceanSpectrumSetup setup, float kx, float kz, float k)
        {
            if (setup is null) throw new ArgumentNullException(nameof(setup));
            return OceanSpectrumSetup.RawWindSpectrumForSetup(setup, kx, kz, k);
        }

        /// <summary>Raw swell shape Ps_raw(k) (JONSWAP gamma 3.3, own heading/spread; without mask and SwellNorm) at world input wavevector.</summary>
        public static float RawSwellSpectrum(OceanSpectrumSetup setup, float kx, float kz, float k)
        {
            if (setup is null) throw new ArgumentNullException(nameof(setup));
            return OceanSpectrumSetup.RawSwellSpectrumForSetup(setup, kx, kz, k);
        }

        /// <summary>
        /// Combined synthesis power P(k)*mask = (WindNorm[c]*Pw_raw + SwellNorm[c]*Ps_raw)*mask for
        /// a cascade-local grid wavevector (kx,kz); the per-mode amplitude is sqrt(that)/sqrt(2)
        /// and the mode is skipped when DC/Nyquist. The grid is the base tile/band; horizontal
        /// scales enter physical k_q for dispersion/derivatives, not this base spectral power.
        /// Wind/swell headings are transformed into the cascade wave frame.
        /// </summary>
        public static float SpectrumPower(OceanSpectrumSetup setup, int cascade, float kx, float kz)
        {
            if (setup is null) throw new ArgumentNullException(nameof(setup));
            if (cascade < 0 || cascade >= OceanSpectrumCascades.Count) throw new ArgumentOutOfRangeException(nameof(cascade));
            float k2 = kx * kx + kz * kz;
            if (k2 <= 1e-12f) return 0f;
            float k = MathF.Sqrt(k2);
            float mask = OceanSpectrumCascades.BandMask(cascade, k);
            if (mask <= 0f) return 0f;
            float p = setup.WindNorm[cascade] * OceanSpectrumSetup.RawWindSpectrumForSetup(setup, cascade, kx, kz, k)
                    + setup.SwellNorm[cascade] * OceanSpectrumSetup.RawSwellSpectrumForSetup(setup, cascade, kx, kz, k);
            return p * mask;
        }

        /// <summary>32-bit integer avalanche hash used for the Gaussian phases (uint32 arithmetic).</summary>
        public static uint Hash32(uint x)
        {
            unchecked
            {
                x ^= x >> 16;
                x *= 0x7feb352du;
                x ^= x >> 15;
                x *= 0x846ca68bu;
                x ^= x >> 16;
                return x;
            }
        }

        /// <summary>
        /// Box-Muller Gaussian pair for mode (ix,iz) of a cascade: mix = (uint)ix*0x9E3779B1 ^
        /// (uint)iz*0x85EBCA77 ^ (uint)(seed*0xC2B2AE3D + (cascade+1)*0x9E3779B1); u = ((float)h+0.5)/2^32.
        /// </summary>
        public static float2 Gaussian(int ix, int iz, int cascade, int seed)
        {
            uint mix = unchecked((uint)ix * 0x9E3779B1u) ^ unchecked((uint)iz * 0x85EBCA77u)
                ^ unchecked((uint)seed * 0xC2B2AE3Du + (uint)(cascade + 1) * 0x9E3779B1u);
            uint h = Hash32(mix);
            uint h2 = Hash32(h ^ 0x68E31DA4u);
            float u1 = ((float)h + 0.5f) / 4294967296f;
            float u2 = ((float)h2 + 0.5f) / 4294967296f;
            u1 = MathF.Max(u1, 1e-7f);
            float radius = MathF.Sqrt(-2f * MathF.Log(u1));
            float angle = TwoPi * u2;
            return new float2(radius * MathF.Cos(angle), radius * MathF.Sin(angle));
        }

        // ------------------------------------------------------------------------
        // +i unnormalized 2D inverse FFT (row then column, radix-2 bit reversal).
        // ------------------------------------------------------------------------

        /// <summary>
        /// In-place unnormalized +i 2D inverse DFT on an N x N complex grid: X[k] = sum_n x[n]
        /// e^{+i 2*pi*n*k/N}, rows first then columns. resolution must be a power of two >= 2.
        /// </summary>
        public static void Fft2D(float[] re, float[] im, int resolution)
        {
            if (re is null) throw new ArgumentNullException(nameof(re));
            if (im is null) throw new ArgumentNullException(nameof(im));
            int n = resolution;
            if (n < 2 || (n & (n - 1)) != 0) throw new ArgumentException("Resolution must be a power of two >= 2.", nameof(resolution));
            if (re.Length < n * n || im.Length < n * n) throw new ArgumentException("Arrays must contain at least resolution^2 samples.");
            FftPlan plan = GetPlan(n);
            for (int z = 0; z < n; z++) Fft1D(re, im, z * n, 1, plan);
            for (int x = 0; x < n; x++) Fft1D(re, im, x, n, plan);
        }

        private static FftPlan GetPlan(int n)
        {
            return Plans.GetOrAdd(n, static size =>
            {
                int bits = 0;
                while ((1 << bits) < size) bits++;
                int[] rev = new int[size];
                for (int i = 0; i < size; i++)
                {
                    int r = 0;
                    for (int b = 0; b < bits; b++)
                    {
                        if ((i & (1 << b)) != 0) r |= 1 << (bits - 1 - b);
                    }
                    rev[i] = r;
                }
                int half = size / 2;
                var cos = new float[Math.Max(half, 1)];
                var sin = new float[Math.Max(half, 1)];
                for (int j = 0; j < half; j++)
                {
                    double angle = 2.0 * Math.PI * j / size;
                    cos[j] = (float)Math.Cos(angle);
                    sin[j] = (float)Math.Sin(angle);
                }
                return new FftPlan { N = size, Rev = rev, Cos = cos, Sin = sin };
            });
        }

        private static void Fft1D(float[] re, float[] im, int offset, int stride, FftPlan plan)
        {
            int n = plan.N;
            int[] rev = plan.Rev;
            for (int i = 0; i < n; i++)
            {
                int j = rev[i];
                if (j > i)
                {
                    int a = offset + i * stride;
                    int b = offset + j * stride;
                    float tr = re[a]; re[a] = re[b]; re[b] = tr;
                    float ti = im[a]; im[a] = im[b]; im[b] = ti;
                }
            }
            float[] cos = plan.Cos;
            float[] sin = plan.Sin;
            for (int len = 2; len <= n; len <<= 1)
            {
                int half = len >> 1;
                int step = n / len;
                for (int block = 0; block < n; block += len)
                {
                    int i0 = offset + block * stride;
                    int i1 = i0 + half * stride;
                    int root = 0;
                    for (int j = 0; j < half; j++, root += step, i0 += stride, i1 += stride)
                    {
                        float wr = cos[root];
                        float wi = sin[root];
                        float br = re[i1];
                        float bi = im[i1];
                        float vr = br * wr - bi * wi;
                        float vi = br * wi + bi * wr;
                        float ur = re[i0];
                        float ui = im[i0];
                        re[i0] = ur + vr;
                        im[i0] = ui + vi;
                        re[i1] = ur - vr;
                        im[i1] = ui - vi;
                    }
                }
            }
        }

        // ------------------------------------------------------------------------
        // Synthesis internals.
        // ------------------------------------------------------------------------

        private static int Log2(int n)
        {
            int s = 0;
            while ((1 << s) < n) s++;
            return s;
        }

        private static OceanSpectrumCascadeData CreateDisabled(int cascade)
        {
            return new OceanSpectrumCascadeData(0, cascade, OceanSpectrumCascades.TileM(cascade, OceanSettings.OceanQuality.Medium),
                OceanSpectrumCascades.LambdaMinM(cascade), OceanSpectrumCascades.LambdaMaxM(cascade), 0f, 0f,
                1f, 1f, 1f, 0f,
                Array.Empty<float>(), Array.Empty<float>(), Array.Empty<float>(), Array.Empty<float>(), Array.Empty<float>(),
                Array.Empty<float>(), Array.Empty<float>(), 0f);
        }

        private static void BuildH0(OceanSpectrumSetup setup, int cascade, int n, float tileM, float[] re, float[] im, List<int> active)
        {
            float normW = setup.WindNorm[cascade];
            float normS = setup.SwellNorm[cascade];
            bool hasWind = normW != 0f;
            bool hasSwell = normS != 0f;
            if (!hasWind && !hasSwell) return;
            float dk = TwoPi / tileM;
            int half = n / 2;
            for (int iz = 0; iz < n; iz++)
            {
                if (iz == half) continue;
                float kz = (iz < half ? iz : iz - n) * dk;
                int row = iz * n;
                for (int ix = 0; ix < n; ix++)
                {
                    if (ix == half) continue;
                    if (ix == 0 && iz == 0) continue;
                    float kx = (ix < half ? ix : ix - n) * dk;
                    float k2 = kx * kx + kz * kz;
                    if (k2 <= 1e-12f) continue;
                    float k = MathF.Sqrt(k2);
                    float mask = OceanSpectrumCascades.BandMask(cascade, k);
                    if (mask <= 0f) continue;
                    int idx = row + ix;
                    active.Add(idx);
                    float pm = 0f;
                    if (hasWind)
                    {
                        float pw = OceanSpectrumSetup.RawWindSpectrumForSetup(setup, cascade, kx, kz, k);
                        if (pw > 0f) pm += normW * pw;
                    }
                    if (hasSwell)
                    {
                        float ps = OceanSpectrumSetup.RawSwellSpectrumForSetup(setup, cascade, kx, kz, k);
                        if (ps > 0f) pm += normS * ps;
                    }
                    float pmMasked = pm * mask;
                    if (pmMasked > 0f)
                    {
                        float amplitude = MathF.Sqrt(pmMasked) * InvSqrt2;
                        float2 xi = Gaussian(ix, iz, cascade, setup.Seed);
                        re[idx] = xi.x * amplitude;
                        im[idx] = xi.y * amplitude;
                    }
                }
            }
        }

        private static void AdvanceInPlace(float[] re, float[] im, List<int> active, int n, float tileM,
            float scaleAlong, float scaleWidth, float oceanTime)
        {
            float t = float.IsFinite(oceanTime) ? oceanTime : 0f;
            float dk = TwoPi / tileM;
            float invAlong = 1f / scaleAlong;
            float invWidth = 1f / scaleWidth;
            int half = n / 2;
            int mask = n - 1;
            int shift = Log2(n);
            for (int a = 0; a < active.Count; a++)
            {
                int idx = active[a];
                int ix = idx & mask;
                int iz = idx >> shift;
                int mirror = (((n - iz) & mask) << shift) | ((n - ix) & mask);
                if (mirror <= idx) continue;
                // Dispersion uses physical k_q = (k_par / sAlong, k_perp / sWidth).
                float kx = (ix < half ? ix : ix - n) * dk * invAlong;
                float kz = (iz < half ? iz : iz - n) * dk * invWidth;
                float k = MathF.Sqrt(kx * kx + kz * kz);
                float omega = MathF.Sqrt(Gravity * k);
                float wt = omega * t;
                float c = MathF.Cos(wt);
                float s = MathF.Sin(wt);
                float ar = re[idx], ai = im[idx];
                float br = re[mirror], bi = im[mirror];
                float hr = (ar + br) * c + (ai + bi) * s;
                float hi = (ai - bi) * c - (ar - br) * s;
                re[idx] = hr;
                im[idx] = hi;
                re[mirror] = hr;
                im[mirror] = -hi;
            }
        }

        private static OceanSpectrumCascadeData Synthesize(
            int n, int cascade, float tileM, float scaleAlong, float scaleWidth, float axisCos, float axisSin,
            float chop, float foldStart, float foldSoftness,
            float[] re, float[] im, List<int> active, float oceanTime, float targetStd)
        {
            int count = n * n;
            float[] height = new float[count];
            float[] dispX = new float[count];
            float[] dispZ = new float[count];
            float[] jacobian = new float[count];
            float[] fold = new float[count];
            float[] normalSlopeX = new float[count];
            float[] normalSlopeZ = new float[count];
            float[]? tmpDxz = null;
            float t = float.IsFinite(oceanTime) ? oceanTime : 0f;
            chop = float.IsFinite(chop) ? MathF.Max(chop, 0f) : 0f;
            foldStart = float.IsFinite(foldStart) ? foldStart : 0.6f;
            foldSoftness = MathF.Max(float.IsFinite(foldSoftness) ? foldSoftness : 0.18f, 1e-4f);
            scaleAlong = float.IsFinite(scaleAlong) ? MathF.Max(scaleAlong, 1e-4f) : 1f;
            scaleWidth = float.IsFinite(scaleWidth) ? MathF.Max(scaleWidth, 1e-4f) : 1f;
            float axisLength = MathF.Sqrt(axisCos * axisCos + axisSin * axisSin);
            if (!(axisLength > 1e-5f) || !float.IsFinite(axisLength)) { axisCos = 1f; axisSin = 0f; }
            else if (MathF.Abs(axisLength - 1f) > 1e-6f) { axisCos /= axisLength; axisSin /= axisLength; }

            if (active.Count > 0)
            {
                AdvanceInPlace(re, im, active, n, tileM, scaleAlong, scaleWidth, oceanTime);
                float[] fre = new float[count];
                float[] fim = new float[count];
                tmpDxz = new float[count];
                int half = n / 2;
                int mask = n - 1;
                int shift = Log2(n);
                float dk = TwoPi / tileM;
                float invAlong = 1f / scaleAlong;
                float invWidth = 1f / scaleWidth;

                // pair 0: F = hhat*(1 - kx/k) -> Height = real, DispX = chop*imag.
                for (int a = 0; a < active.Count; a++)
                {
                    int idx = active[a];
                    int ix = idx & mask;
                    int iz = idx >> shift;
                    float kx = (ix < half ? ix : ix - n) * dk * invAlong;
                    float kz = (iz < half ? iz : iz - n) * dk * invWidth;
                    float k2 = kx * kx + kz * kz;
                    float invK = k2 > 1e-12f ? 1f / MathF.Sqrt(k2) : 0f;
                    float c = 1f - kx * invK;
                    fre[idx] = re[idx] * c;
                    fim[idx] = im[idx] * c;
                }
                Fft2D(fre, fim, n);
                for (int i = 0; i < count; i++)
                {
                    height[i] = fre[i];
                    dispX[i] = chop * fim[i];
                }
                Array.Clear(fre, 0, count);
                Array.Clear(fim, 0, count);

                // pair 1: F = hhat*(-kx + i*kz/k) -> DispZ = chop*real, h_x = imag.
                for (int a = 0; a < active.Count; a++)
                {
                    int idx = active[a];
                    int ix = idx & mask;
                    int iz = idx >> shift;
                    float kx = (ix < half ? ix : ix - n) * dk * invAlong;
                    float kz = (iz < half ? iz : iz - n) * dk * invWidth;
                    float k2 = kx * kx + kz * kz;
                    float invK = k2 > 1e-12f ? 1f / MathF.Sqrt(k2) : 0f;
                    float q = kz * invK;
                    float hr = re[idx];
                    float hi = im[idx];
                    fre[idx] = -kx * hr - q * hi;
                    fim[idx] = q * hr - kx * hi;
                }
                Fft2D(fre, fim, n);
                for (int i = 0; i < count; i++)
                {
                    dispZ[i] = chop * fre[i];
                    normalSlopeX[i] = fim[i];
                }
                Array.Clear(fre, 0, count);
                Array.Clear(fim, 0, count);

                // pair 2: F = i*hhat*(kz - kx^2/k) -> h_z = real, Dxx = chop*imag.
                for (int a = 0; a < active.Count; a++)
                {
                    int idx = active[a];
                    int ix = idx & mask;
                    int iz = idx >> shift;
                    float kx = (ix < half ? ix : ix - n) * dk * invAlong;
                    float kz = (iz < half ? iz : iz - n) * dk * invWidth;
                    float k2 = kx * kx + kz * kz;
                    float invK = k2 > 1e-12f ? 1f / MathF.Sqrt(k2) : 0f;
                    float c2 = kz - kx * kx * invK;
                    fre[idx] = -im[idx] * c2;
                    fim[idx] = re[idx] * c2;
                }
                Fft2D(fre, fim, n);
                for (int i = 0; i < count; i++)
                {
                    normalSlopeZ[i] = fre[i];
                    jacobian[i] = chop * fim[i];
                }
                Array.Clear(fre, 0, count);
                Array.Clear(fim, 0, count);

                // pair 3: F = hhat*(-kz^2/k - i*kx*kz/k) -> Dzz = chop*real, Dxz = chop*imag.
                for (int a = 0; a < active.Count; a++)
                {
                    int idx = active[a];
                    int ix = idx & mask;
                    int iz = idx >> shift;
                    float kx = (ix < half ? ix : ix - n) * dk * invAlong;
                    float kz = (iz < half ? iz : iz - n) * dk * invWidth;
                    float k2 = kx * kx + kz * kz;
                    float invK = k2 > 1e-12f ? 1f / MathF.Sqrt(k2) : 0f;
                    float cre = -kz * kz * invK;
                    float cim = -kx * kz * invK;
                    float hr = re[idx];
                    float hi = im[idx];
                    fre[idx] = hr * cre - hi * cim;
                    fim[idx] = hr * cim + hi * cre;
                }
                Fft2D(fre, fim, n);
                for (int i = 0; i < count; i++)
                {
                    fold[i] = chop * fre[i];
                    tmpDxz[i] = chop * fim[i];
                }
            }

            // Finalize: Jacobian, fold, world normal slopes and population statistics.
            float soft = MathF.Max(foldSoftness, 1e-4f);
            double sumH = 0d, sumH2 = 0d, sumJ = 0d, sumFold = 0d;
            float minH = float.PositiveInfinity, maxH = float.NegativeInfinity;
            float maxAbsH = 0f, maxAbsDisp = 0f, minJ = float.PositiveInfinity, maxFold = 0f;
            int foldCount = 0, foldHalfCount = 0;
            for (int i = 0; i < count; i++)
            {
                float dxx = jacobian[i];
                float dzz = fold[i];
                float dxz = tmpDxz is not null ? tmpDxz[i] : 0f;
                float jxx = 1f + dxx;
                float jzz = 1f + dzz;
                float j = jxx * jzz - dxz * dxz;
                float f = OceanSpectrumSetup.ClampFinite((foldStart - j) / soft, 0f, 1f);
                float hx = normalSlopeX[i];
                float hz = normalSlopeZ[i];
                float nx = hz * dxz - jzz * hx;
                float nz = dxz * hx - hz * jxx;
                float jden = MathF.Max(j, 0.08f);
                float nsx = OceanSpectrumSetup.ClampFinite(nx / jden, -8f, 8f);
                float nsz = OceanSpectrumSetup.ClampFinite(nz / jden, -8f, 8f);
                // The FFT grid is the cascade's wave frame. Rotate displacement and world
                // normal slopes back into world XZ so trace/shading remain frame-agnostic.
                float localDx = dispX[i];
                float localDz = dispZ[i];
                dispX[i] = axisCos * localDx - axisSin * localDz;
                dispZ[i] = axisSin * localDx + axisCos * localDz;
                jacobian[i] = j;
                fold[i] = f;
                normalSlopeX[i] = axisCos * nsx - axisSin * nsz;
                normalSlopeZ[i] = axisSin * nsx + axisCos * nsz;

                float h = height[i];
                sumH += h;
                sumH2 += (double)h * h;
                if (h < minH) minH = h;
                if (h > maxH) maxH = h;
                float ah = MathF.Abs(h);
                if (ah > maxAbsH) maxAbsH = ah;
                float dxv = dispX[i];
                float dzv = dispZ[i];
                float dm = MathF.Sqrt(dxv * dxv + dzv * dzv);
                if (dm > maxAbsDisp) maxAbsDisp = dm;
                sumJ += j;
                if (j < minJ) minJ = j;
                sumFold += f;
                if (f > maxFold) maxFold = f;
                if (f > 0f) foldCount++;
                if (f > 0.5f) foldHalfCount++;
            }
            double invCount = 1.0 / count;
            double meanH = sumH * invCount;
            double varH = sumH2 * invCount - meanH * meanH;

            float effectiveLambdaMin = OceanSpectrumCascades.EffectiveLambdaMinM(cascade, scaleAlong, scaleWidth);
            float effectiveLambdaMax = OceanSpectrumCascades.EffectiveLambdaMaxM(cascade, scaleAlong, scaleWidth);
            var result = new OceanSpectrumCascadeData(n, cascade, tileM, effectiveLambdaMin,
                effectiveLambdaMax, chop, t, scaleAlong, scaleWidth, axisCos, axisSin, height, dispX, dispZ, jacobian, fold,
                normalSlopeX, normalSlopeZ, targetStd)
            {
                MeanHeight = (float)meanH,
                StdHeight = (float)Math.Sqrt(Math.Max(varH, 0d)),
                TargetStd = targetStd,
                MinHeight = minH,
                MaxHeight = maxH,
                MaxAbsHeight = maxAbsH,
                MaxAbsDisp = maxAbsDisp,
                MeanJacobian = (float)(sumJ * invCount),
                MinJacobian = minJ,
                FoldCoverage = (float)(foldCount * invCount),
                FoldHalfCoverage = (float)(foldHalfCount * invCount),
                MeanFold = (float)(sumFold * invCount),
                MaxFold = maxFold,
            };
            return result;
        }

        // ------------------------------------------------------------------------
        // Periodic bilinear tap helpers.
        // ------------------------------------------------------------------------

        internal static void SampleTap(float worldX, float worldZ, float tileM, int n, out int x0, out int x1, out int z0, out int z1, out float tx, out float tz)
        {
            double invTile = 1.0 / tileM;
            double u = worldX * invTile;
            u -= Math.Floor(u);
            double v = worldZ * invTile;
            v -= Math.Floor(v);
            double fx = u * n;
            double fz = v * n;
            double bx = Math.Floor(fx);
            double bz = Math.Floor(fz);
            tx = (float)(fx - bx);
            tz = (float)(fz - bz);
            int ix = (int)bx;
            int iz = (int)bz;
            int mask = n - 1;
            x0 = ix & mask;
            x1 = (ix + 1) & mask;
            z0 = iz & mask;
            z1 = (iz + 1) & mask;
        }

        internal static float Bilinear(float[] field, int n, int x0, int x1, int z0, int z1, float tx, float tz)
        {
            int r0 = z0 * n;
            int r1 = z1 * n;
            float a0 = field[r0 + x0];
            float a1 = field[r0 + x1];
            float b0 = field[r1 + x0];
            float b1 = field[r1 + x1];
            float a = a0 + (a1 - a0) * tx;
            float b = b0 + (b1 - b0) * tx;
            return a + (b - a) * tz;
        }
    }
}
