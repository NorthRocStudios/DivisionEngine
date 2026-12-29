//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Ocean Fluid Stage-1 outer-surface field shader.
//
// Evaluates the UNPERTURBED Seascape outer surface on a world-space grid and writes the
// field the FLIP/APIC solver and the feedback coupling share. The wave math is copied
// verbatim from OceanSeascapeShader.cs (Seascape by Alexander Alekseev, TDM, Shadertoy
// Ms2SD1, CC BY-NC-SA 3.0, reimplemented from the published mathematics; dispersive
// residual after Jeschke & Wojtan 2023, linear Airy eWave branch only):
//
//     surfaceY(worldXZ) = oceanLevel + SeascapeOctaves(ToFieldXZ(worldXZ), seaTime, 3, 0)
//                         - oceanSeaMean + AiryEta(worldXZ)
//
// The Seascape ladder constants 0.75 / 1.9 / 0.22 / 0.2, SeedOffset, Hash21, ValueNoise,
// SeaOctave and SeascapeOctaves are literal ports of OceanSeascapeShader.cs. The Airy
// residual uses the same bilinear periodic read as OceanSeascapeShader.SampleSimField
// (cell-centred grid, power-of-two wrap, bound clamp, gain scaling), sampled at the
// world XZ directly because this field is already world-anchored. This is the same
// surface the ocean pass traces; the feedback field is added on top of it later by the
// Seascape seam and is NOT baked into this field (FLIP respawn uses the unperturbed
// surface, and the feedback eta is windowed to zero at the cage edge).
//
// This is the Stage-1 Seascape + linear Airy outer. It is not the Wang 2026 /
// Hamiltonian surface of Stage 2; the CPU twin lives in OceanFluidOuterSurface.cs and
// keeps the same formula/constants. CPU/GPU parity is exact for the Airy layer, ocean
// datum and calm limit, but the full-amplitude Seascape height is only statistically
// comparable: Hash21's fract(sin(...)) amplifies GPU-vs-CPU trig/FMA rounding (measured
// limits are in OceanFluidOuterSurface.cs's Parity section). The GPU outerField is
// consistent with the rendered Seascape seam because both use this same math.
//
// ---------------------------------------------------------------------------
// Kernel, dispatch and bindings (the host contract; names must match the pipeline)
// ---------------------------------------------------------------------------
//   Kernel:    Execute, [Kernel(64, 1, 1)]
//   Dispatch:  1D, ceil(outerRes * outerRes / 64) groups; thread id.x is the linear
//              texel index idx = z * outerRes + x (row-major, z = row).
//   SRV  t0:   oceanSimField   StructuredBuffer<float4>  (Airy residual, z*res+x,
//                                                         eta, dEta/dx, dEta/dz, foam)
//   UAV  u0:   outerField      RWStructuredBuffer<float4> float4[outerRes^2]
//   Uniforms (all set by the host):
//     int   outerRes             outer field resolution (OceanFluidConstants.OuterFieldResolution = 96)
//     float outerOriginX         world X of texel (0,0) cell centre minus half a cell (field min X)
//     float outerOriginZ         field min Z
//     float outerExtentM         field side in metres (24 m, follows the cage target)
//     float seaTime              Seascape phase: oceanTime * (0.8 * 0.16 / oceanSeaK0)
//     float oceanLevel           world-Y datum of mean sea level, metres (world surface Y needs it)
//     float oceanSeaAmp0         octave-0 amplitude, metres (0.6 * ampScale)
//     float oceanSeaMean         mean of the 3-octave Seascape height, metres (0.6875 * ampScale)
//     float oceanSeaK0           base wavenumber, rad/m (0.16 in the ocean path)
//     float oceanSeaChop         Seascape choppiness after the 2.2 + 2.8 * chop map
//     float oceanWindDirectionDeg wind heading, degrees in XZ (0 = +X, 90 = +Z)
//     int   oceanSeed            wave seed
//     int   oceanSimEnabled      1 = sample the Airy residual, 0 = exact zero
//     int   oceanSimResolution   Airy grid resolution (power of two: 64 / 128 / 256)
//     float oceanSimDomainM      Airy tile side, metres (world-anchored at origin 0,0)
//     float oceanSimBound        |eta| clamp in metres (0 = no clamp)
//     float oceanSimGain         per-frame gain on eta/slopes/foam (baked into the field)
//     float2 oceanSimAnchorXZ    declared for parity with the ocean path; unused here
//
// Note: oceanLevel is the one uniform beyond DESIGN.md's list. outerField.x is a world
// surface Y (metres), so the ocean datum must enter; the host binds oceanLevel from
// OceanSettings.oceanLevel. oceanSimAnchorXZ is kept so the same uniform block can be
// copied from the ocean path; the field is world-anchored and samples world XZ directly.
//
// ---------------------------------------------------------------------------
// Field layout and meaning (also used by OceanFluidOuterSurface.cs / Prepare / Scatter)
// ---------------------------------------------------------------------------
//   outerField[z * outerRes + x] is the surface at the CELL CENTRE
//     worldX = outerOriginX + (x + 0.5) / outerRes * outerExtentM
//     worldZ = outerOriginZ + (z + 0.5) / outerRes * outerExtentM
//   and stores:
//     .x  surfaceY in world metres, including oceanLevel and the Airy eta
//     .y  dH/dx, dimensionless
//     .z  dH/dz, dimensionless
//     .w  Airy foam proxy = saturate(oceanSimField.w) after gain (0 when Airy is off)
//
// Slopes are central differences of the TOTAL height (Seascape + Airy + oceanLevel) with
// e = 0.15 m, so .yz is consistent with the traced height and includes the Airy
// gradient. .w is the Airy field's foam proxy only: the Seascape crest/slope foam mask
// is not part of this field and stays in the ocean shader (it would need the foam
// uniforms, which the outer pass deliberately does not carry).
//
// Quality/OFF contract: when oceanSimEnabled == 0 every Airy sample is exactly zero, so
// the field is the pure 3-octave Seascape surface. The shader never writes anything
// except outerField.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// Writes the unperturbed Seascape 3-octave + Airy outer surface to
    /// <c>outerField</c> for the FLIP solver and the Stage-1 feedback coupling.
    /// See the file header for the exact kernel, uniforms, bindings and field layout.
    /// </summary>
    [Shader]
    public struct OceanFluidOuterShader
    {
        // ----------------------------------------------------------------------------
        // Uniforms (set by the host; see the file header for the exact contract).
        // ----------------------------------------------------------------------------

        /// <summary>Outer field resolution (96 at the default, OceanFluidConstants.OuterFieldResolution).</summary>
        public int outerRes;

        /// <summary>World X of the outer field's min corner (follows the cage target).</summary>
        public float outerOriginX;

        /// <summary>World Z of the outer field's min corner.</summary>
        public float outerOriginZ;

        /// <summary>Outer field side in metres (24 m, follows the cage target).</summary>
        public float outerExtentM;

        /// <summary>Seascape phase in metres: oceanTime * (0.8 * 0.16 / max(oceanSeaK0, 1e-4)).</summary>
        public float seaTime;

        /// <summary>World-Y datum of mean sea level, metres. Added to the height so .x is world surface Y.</summary>
        public float oceanLevel;

        /// <summary>Seascape octave-0 amplitude in metres (0.6 * ampScale).</summary>
        public float oceanSeaAmp0;

        /// <summary>Mean of the 3-octave Seascape height to subtract, metres.</summary>
        public float oceanSeaMean;

        /// <summary>Seascape base wavenumber in rad/m (0.16 in the ocean path).</summary>
        public float oceanSeaK0;

        /// <summary>Seascape choppiness after the 2.2 + 2.8 * oceanChop map.</summary>
        public float oceanSeaChop;

        /// <summary>Wind heading in degrees in XZ: 0 = +X, 90 = +Z.</summary>
        public float oceanWindDirectionDeg;

        /// <summary>Wave-field seed: world-XZ domain offset in the wind frame.</summary>
        public int oceanSeed;

        /// <summary>1 when the Airy residual layer is active, 0 = exact zero residual.</summary>
        public int oceanSimEnabled;

        /// <summary>Airy grid resolution; power of two (64 / 128 / 256).</summary>
        public int oceanSimResolution;

        /// <summary>World-anchored periodic Airy tile side in metres.</summary>
        public float oceanSimDomainM;

        /// <summary>Conservative clamp on |Airy eta| in metres (0 = no clamp).</summary>
        public float oceanSimBound;

        /// <summary>Per-frame gain on eta/slopes/foam, baked into the outer field.</summary>
        public float oceanSimGain;

        /// <summary>Declared for parity with OceanSeascapeShader; unused because the field samples world XZ directly.</summary>
        public float2 oceanSimAnchorXZ;

        // ----------------------------------------------------------------------------
        // [ShaderResource] fields: declaration order is the host binding contract.
        // ----------------------------------------------------------------------------

        /// <summary>World-anchored periodic Airy residual: index z*res+x, (eta m, d eta/dx, d eta/dz, foam).</summary>
        [ShaderResource] public StructuredBuffer<float4> oceanSimField;

        /// <summary>Outer surface field: index z*outerRes+x, (world surfaceY, dH/dx, dH/dz, airy foam proxy).</summary>
        [ShaderResource] public RWStructuredBuffer<float4> outerField;

        // ----------------------------------------------------------------------------
        // Compile-time constants, copied from OceanSeascapeShader (same ladder).
        // ----------------------------------------------------------------------------

        /// <summary>Seascape anisotropic stretch of the field x axis (original 0.75).</summary>
        private const float SeaXStretch = 0.75f;

        /// <summary>Per-octave wavenumber ratio (original 1.9).</summary>
        private const float SeaFreqRatio = 1.9f;

        /// <summary>Per-octave amplitude ratio (original 0.22).</summary>
        private const float SeaAmpRatio = 0.22f;

        /// <summary>Per-octave choppiness relaxation toward 1 (original 0.2).</summary>
        private const float SeaChopBlend = 0.2f;

        /// <summary>Geometry octaves traced by the ocean and replicated here (3).</summary>
        private const int GeometryOctaves = 3;

        /// <summary>Central-difference epsilon for the outer-field slope, metres (same on CPU).</summary>
        private const float SlopeEpsilonM = 0.15f;

        // ----------------------------------------------------------------------------
        // Kernel.
        // ----------------------------------------------------------------------------

        /// <summary>
        /// One thread per outer-field texel; linear index idx = z * outerRes + x.
        /// Evaluates the total height at the centre and at +/-0.15 m in X and Z, then
        /// stores (world surfaceY, dH/dx, dH/dz, Airy foam proxy).
        /// </summary>
        [Kernel(64, 1, 1)]
        public void Execute(uint3 id)
        {
            int res = outerRes;
            if (res <= 0) return;
            int idx = (int)id.x;
            if (idx >= res * res) return;
            int x = idx % res;
            int z = idx / res;

            float invRes = 1f / (float)res;
            float cell = outerExtentM * invRes;
            float2 worldXZ = new float2(
                outerOriginX + ((float)x + 0.5f) * cell,
                outerOriginZ + ((float)z + 0.5f) * cell);

            // Central differences on the total height (Seascape + Airy + oceanLevel); the
            // datum cancels in the differences but is kept so the sampled height is the
            // same function the CPU provider differentiates.
            float hC = TotalHeight(worldXZ);
            float hL = TotalHeight(worldXZ + new float2(-SlopeEpsilonM, 0f));
            float hR = TotalHeight(worldXZ + new float2(SlopeEpsilonM, 0f));
            float hD = TotalHeight(worldXZ + new float2(0f, -SlopeEpsilonM));
            float hU = TotalHeight(worldXZ + new float2(0f, SlopeEpsilonM));
            float inv2e = 1f / (2f * SlopeEpsilonM);

            float dHdx = (hR - hL) * inv2e;
            float dHdz = (hU - hD) * inv2e;

            // Airy foam proxy: the field's own foam channel after the same gain/saturate
            // the ocean shader applies in SampleSimField. Zero when the Airy layer is off.
            float foam = math.saturate(SampleSimField(worldXZ).w);

            outerField[idx] = new float4(hC, dHdx, dHdz, foam);
        }

        // ----------------------------------------------------------------------------
        // Total height and the verbatim Seascape + Airy helpers.
        // ----------------------------------------------------------------------------

        /// <summary>
        /// Total world surface Y at world XZ: oceanLevel + 3-octave Seascape (mean-zero)
        /// + bilinearly sampled Airy eta. This is the function the slope differences.
        /// </summary>
        private float TotalHeight(float2 worldXZ)
        {
            return oceanLevel + SeascapeGeometry(worldXZ, seaTime) + SampleSimField(worldXZ).x;
        }

        /// <summary>Seed-derived world-XZ domain offset in the wind frame (metres).</summary>
        private float2 SeedOffset()
        {
            float s = (float)(oceanSeed & 1023);
            return new float2(s * 0.61803f, s * 0.38197f) * 9f;
        }

        /// <summary>
        /// Rotate world XZ into the wind frame (the field's +y axis runs downwind) and add
        /// the seed offset. The transform is a proper rotation: (x,z) -> (x*s - z*c, x*c + z*s).
        /// </summary>
        private float2 ToFieldXZ(float2 worldXZ)
        {
            float rad = oceanWindDirectionDeg * 0.017453292f;
            float c = math.cos(rad);
            float s = math.sin(rad);
            float2 f = new float2(worldXZ.x * s - worldXZ.y * c, worldXZ.x * c + worldXZ.y * s);
            return f + SeedOffset();
        }

        /// <summary>Seascape sin-hash lattice corner (fract(sin(dot(p,(127.1,311.7))) * 43758.5453)).</summary>
        private float Hash21(float2 p)
        {
            float h = math.dot(p, new float2(127.1f, 311.7f));
            return math.frac(math.sin(h) * 43758.5453123f);
        }

        /// <summary>Seascape value noise: scalar in [-1,1] with a cubic-smoothstep interpolant.</summary>
        private float ValueNoise(float2 p)
        {
            float2 i = new float2(math.floor(p.x), math.floor(p.y));
            float2 f = p - i;
            float2 u = f * f * (new float2(3f, 3f) - 2f * f);
            float a = Hash21(i);
            float b = Hash21(i + new float2(1f, 0f));
            float c = Hash21(i + new float2(0f, 1f));
            float d = Hash21(i + new float2(1f, 1f));
            float x0 = math.lerp(a, b, u.x);
            float x1 = math.lerp(c, d, u.x);
            return -1f + 2f * math.lerp(x0, x1, u.y);
        }

        /// <summary>
        /// One Seascape sea octave: value-noise domain warp, ridge-product profile
        /// 1 - (w.x*w.y)^0.65, sharpened by the octave's choppiness. Returns 0..1.
        /// </summary>
        private float SeaOctave(float2 uv, float choppy)
        {
            float warp = ValueNoise(uv);
            uv = uv + new float2(warp, warp);
            float wvx = 1f - math.abs(math.sin(uv.x));
            float wvy = 1f - math.abs(math.sin(uv.y));
            float swx = math.abs(math.cos(uv.x));
            float swy = math.abs(math.cos(uv.y));
            wvx = math.lerp(wvx, swx, wvx);
            wvy = math.lerp(wvy, swy, wvy);
            float p = math.saturate(wvx * wvy);
            float ridge = math.saturate(1f - math.pow(p, 0.65f));
            return math.pow(ridge, math.max(choppy, 0.01f));
        }

        /// <summary>
        /// Raw Seascape octave sum (before mean subtraction and before any simulation eta).
        /// Literal port of OceanSeascapeShader.SeascapeOctaves: uv.x is stretched by 0.75,
        /// then each octave applies the orientation-preserving 2*R(36.87 deg) sampling
        /// transform and the 1.9 freq / 0.22 amp / 0.8+0.2 chop ladder. Two counter-
        /// travelling trains per octave: (uv +/- seaTime) * freq. footprintM = 0 always
        /// here (the outer field is the geometry LOD, not the detail-normal LOD).
        /// </summary>
        private float SeascapeOctaves(float2 fieldXZ, float seaTimeValue, int octaves, float footprintM)
        {
            float2 uv = new float2(fieldXZ.x * SeaXStretch, fieldXZ.y);
            float freq = oceanSeaK0;
            float amp = oceanSeaAmp0;
            float chop = oceanSeaChop;
            float wavelength = 6.2831853f / math.max(oceanSeaK0, 1e-4f);
            float h = 0f;
            for (int i = 0; i < 8; i++)
            {
                if (i >= octaves) break;
                float2 phase = new float2(seaTimeValue, seaTimeValue);
                float d = SeaOctave((uv + phase) * freq, chop)
                        + SeaOctave((uv - phase) * freq, chop);
                float octaveWeight = 1f;
                if (footprintM > 0f && i >= 2)
                    octaveWeight = 1f - math.smoothstep(0.16f, 0.60f,
                        footprintM / math.max(wavelength, 1e-3f));
                h += d * amp * octaveWeight;
                uv = new float2(1.6f * uv.x - 1.2f * uv.y, 1.2f * uv.x + 1.6f * uv.y);
                freq *= SeaFreqRatio;
                amp *= SeaAmpRatio;
                chop = math.lerp(chop, 1f, SeaChopBlend);
                wavelength *= 0.2631579f; // 1 / 3.8 effective phase scale per octave
            }
            return h;
        }

        /// <summary>Traced Seascape height (3 octaves, mean-zero) in metres above oceanLevel.</summary>
        private float SeascapeGeometry(float2 worldXZ, float seaTimeValue)
        {
            return SeascapeOctaves(ToFieldXZ(worldXZ), seaTimeValue, GeometryOctaves, 0f) - oceanSeaMean;
        }

        /// <summary>
        /// Bilinear periodic read of the world-anchored Airy field at world XZ, copied
        /// verbatim from OceanSeascapeShader.SampleSimField (cell-centred grid, power-of-
        /// two wrap, bound clamp, gain scaling). Exactly zero when the layer is off.
        /// </summary>
        private float4 SampleSimField(float2 worldXZ)
        {
            if (oceanSimEnabled == 0) return new float4(0f);
            int res = oceanSimResolution;
            if (res < 2) return new float4(0f);
            float invDomain = 1f / math.max(oceanSimDomainM, 1e-3f);
            float fx = worldXZ.x * invDomain * (float)res - 0.5f;
            float fz = worldXZ.y * invDomain * (float)res - 0.5f;
            float bx = math.floor(fx);
            float bz = math.floor(fz);
            float tx = fx - bx;
            float tz = fz - bz;
            int ix = (int)bx;
            int iz = (int)bz;
            int mask = res - 1;
            int x0 = ix & mask;
            int x1 = (ix + 1) & mask;
            int z0 = iz & mask;
            int z1 = (iz + 1) & mask;
            float4 c00 = oceanSimField[z0 * res + x0];
            float4 c10 = oceanSimField[z0 * res + x1];
            float4 c01 = oceanSimField[z1 * res + x0];
            float4 c11 = oceanSimField[z1 * res + x1];
            float4 a = math.lerp(c00, c10, tx);
            float4 b = math.lerp(c01, c11, tx);
            float4 s = math.lerp(a, b, tz);
            if (oceanSimBound > 0f) s.x = math.clamp(s.x, -oceanSimBound, oceanSimBound);
            if (oceanSimGain != 1f)
            {
                // A gust changes the amplitude every frame; the spectral field and its
                // bound stay at the reset amplitude, so the sample is scaled like the
                // Seascape amplitude ladder at this time.
                s.x *= oceanSimGain;
                s.y *= oceanSimGain;
                s.z *= oceanSimGain;
                s.w = math.saturate(s.w * oceanSimGain);
            }
            return s;
        }
    }
}
