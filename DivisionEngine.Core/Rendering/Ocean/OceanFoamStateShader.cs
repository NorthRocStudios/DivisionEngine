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
    /// Doc 15 (rebuilt) — world-space foam advection and persistence state pass.
    /// One 8x8 dispatch evaluates this frame's state from the previous state:
    /// semi-Lagrangian advection (rebuilt Seascape wind heading plus orbital motion from
    /// the fixed-LOD Seascape geometry slope and the additive Airy field gradient), a 5-tap
    /// explicit diffusion, exponential coverage/freshness decay, and injection from the
    /// rebuilt Seascape crest/slope/noise/sim foam mask evaluated at the state texels.
    /// </summary>
    /// <remarks>
    /// <para>
    /// State layout is RGBA32F. r = coverage in the SAME units as the main shader's
    /// <c>foamAmount</c> (the rebuilt mask's final pre-shallow amount, i.e. it already
    /// includes oceanFoam * 0.55); g = freshness 0..1 (1 = just born); b = source 0..1
    /// (debug); a = 1. This is deliberately not the old doc-15 normalized coverage mask:
    /// the rebuilt surface blends <c>saturate(r)</c> directly and must not apply the old
    /// smoothstep(0.05, 0.55, r) remap. Shallow damping is applied by the surface after
    /// the state blend, once, and is not part of this state or its source.
    /// </para>
    /// <para>
    /// The camera-following square window is world-anchored: current texels map through
    /// <c>worldXZ = originCur + (id + 0.5) / resolution * oceanFoamDomainM</c>, and the
    /// semi-Lagrangian previous lookup uses the PREVIOUS frame's origin
    /// (<c>uvPrev = (prevXZ - originPrev) / domain</c>). That previous-origin
    /// reprojection is what keeps the foam in world space as the camera moves; there is
    /// no torus and out-of-domain lookups clamp to the edge texel (the surface's 15%
    /// edge fade hands the border and far field back to the stateless mask).
    /// </para>
    /// <para>
    /// Reset (<c>oceanFoamReset != 0</c>) writes <c>(inj, inj, src, 1)</c> and never reads
    /// the previous state. A reset frame is the source injection, not a blank pop.
    /// </para>
    /// <para>
    /// The impulse and velocity use the rebuilt Seascape field only: the Seascape
    /// helpers below are duplicated literally from OceanSeascapeShader (same 3-octave
    /// geometry, wind-frame rotation and seed offset) and the sim sample uses
    /// <c>worldXZ - oceanSimShiftXZ</c>. There is no Gerstner/OceanGenera field, no
    /// screen-space coordinate, no frame index, no wall clock and no global RNG. Time
    /// enters only as the caller-supplied wave phase <c>oceanSeaTime</c>; oceanFoamDt is
    /// the CPU-clamped advection step (<= 0.05 s per step, doc 15).
    /// </para>
    /// </remarks>
    [Shader]
    public struct OceanFoamStateShader
    {
        // -------------------------------------------------------------------------
        // State / dispatch uniforms.
        // -------------------------------------------------------------------------

        /// <summary>Square state grid size in texels (Medium 512, High 1024).</summary>
        public int oceanFoamResolution;

        /// <summary>Wave/foam field seed (same integer as the surface's oceanSeed).</summary>
        public int oceanSeed;

        /// <summary>Non-zero = reset path: ignore the previous state and write injection only.</summary>
        public int oceanFoamReset;

        // -------------------------------------------------------------------------
        // Domain, advection, decay and inject uniforms (doc 15).
        // -------------------------------------------------------------------------

        /// <summary>Square domain side in metres (camera-following, world-anchored).</summary>
        public float oceanFoamDomainM;

        /// <summary>This frame's domain origin X (camera XZ - 0.5 * domain).</summary>
        public float oceanFoamOriginX;

        /// <summary>This frame's domain origin Z.</summary>
        public float oceanFoamOriginZ;

        /// <summary>Previous frame's domain origin X (for the semi-Lagrangian lookup).</summary>
        public float oceanFoamPrevOriginX;

        /// <summary>Previous frame's domain origin Z.</summary>
        public float oceanFoamPrevOriginZ;

        /// <summary>Simulation step in seconds (caller-clamped, <= 0.05 per step).</summary>
        public float oceanFoamDt;

        // -------------------------------------------------------------------------
        // Rebuilt Seascape field uniforms (same values as the rebuilt surface).
        // -------------------------------------------------------------------------

        /// <summary>Seascape wave phase: the surface's post-transport seaTime (oceanTime * 0.8
        /// at the default k0), not raw oceanTime.</summary>
        public float oceanSeaTime;

        /// <summary>Seascape octave-0 amplitude in metres (A0; 0.6 at the default ladder).</summary>
        public float oceanSeaAmp0;

        /// <summary>Seascape height-field mean to subtract, metres.</summary>
        public float oceanSeaMean;

        /// <summary>Seascape base wavenumber, rad/m (0.16 in the rebuilt shader).</summary>
        public float oceanSeaK0;

        /// <summary>Seascape choppiness after the rebuilt 2.2 + 2.8 * oceanChop map.</summary>
        public float oceanSeaChop;

        /// <summary>Wind heading in degrees in XZ: 0 = +X, 90 = +Z.</summary>
        public float oceanWindDirectionDeg;

        // -------------------------------------------------------------------------
        // Rebuilt 07 foam tuning (neutral defaults reproduce the rebuild's mask).
        // -------------------------------------------------------------------------

        /// <summary>Foam master strength, 0..1 (source scales with oceanFoam * 0.55).</summary>
        public float oceanFoam;

        /// <summary>Optional core gate threshold; 0 = gate off (rebuilt neutral default).</summary>
        public float oceanFoamThreshold;

        /// <summary>Softness of the optional core gate threshold.</summary>
        public float oceanFoamSoftness;

        /// <summary>Crest height gate start in oceanSeaAmp0 units (0.70 at neutral).</summary>
        public float oceanFoamCrestStart;

        /// <summary>Crest height gate span in oceanSeaAmp0 units (0.55 at neutral).</summary>
        public float oceanFoamCrestSpan;

        /// <summary>Slope gate start (dimensionless; 0.65 at neutral).</summary>
        public float oceanFoamSlopeStart;

        /// <summary>Slope gate full-scale (dimensionless; 1.25 at neutral).</summary>
        public float oceanFoamSlopeFull;

        /// <summary>World-anchored patch noise scale in metres (35 at neutral).</summary>
        public float oceanFoamPatchScaleM;

        /// <summary>World-anchored detail noise scale in metres (3.5 at neutral).</summary>
        public float oceanFoamDetailScaleM;

        /// <summary>Detail breakup strength; exactly 0.9 selects the neutral raw-noise branch.</summary>
        public float oceanFoamDetailStrength;

        /// <summary>09 coverage gate anchor; negative = no gate (neutral rebuilt default).</summary>
        public float oceanFoamCoverageGate;

        /// <summary>Coverage e-folding decay time in seconds (floor 0.05 in the shader).</summary>
        public float oceanFoamDecaySeconds;

        /// <summary>Diffusion coefficient in m^2/s (explicit kd is capped at 0.2).</summary>
        public float oceanFoamDiffusion;

        /// <summary>Wind drift as a fraction of U10 (vWind = windDir * windDrift * U10).</summary>
        public float oceanFoamWindDrift;

        /// <summary>Orbital velocity gain: vOrb = orbital * 3 * clamp(slope, -1.5, 1.5).</summary>
        public float oceanFoamOrbital;

        /// <summary>Injection gain applied to the rebuilt source: saturate(src * inject).</summary>
        public float oceanFoamInject;

        /// <summary>U10 wind speed in m/s used only for the wind-drift term.</summary>
        public float oceanFoamU10;

        // -------------------------------------------------------------------------
        // Dispersive Airy/eWave residual sampling (same field the surface reads).
        // -------------------------------------------------------------------------

        /// <summary>1 when the additive Airy residual is active this frame.</summary>
        public int oceanSimEnabled;

        /// <summary>Simulation grid resolution; power of two (64 / 128 / 256).</summary>
        public int oceanSimResolution;

        /// <summary>World-anchored periodic simulation tile size in metres.</summary>
        public float oceanSimDomainM;

        /// <summary>Conservative bound on |eta| in metres; 0 = no clamp.</summary>
        public float oceanSimBound;

        /// <summary>Per-frame doc-09 amplitude gain on sampled eta/slopes/foam (1 in Off).</summary>
        public float oceanSimGain;

        /// <summary>Integer tile shift subtracted before the periodic sim sample (world-anchored):
        /// cameraOrigin.xz - oceanSimAnchorXZ (an integer multiple of oceanSimDomainM), so
        /// worldXZ - oceanSimShiftXZ equals the main shader's qSim = rayDir.xz*t + anchor.</summary>
        public float2 oceanSimShiftXZ;

        // -------------------------------------------------------------------------
        // Shader resources: prev SRV / next UAV, never the same target for one dispatch.
        // -------------------------------------------------------------------------

        /// <summary>Periodic Airy residual: index z*res+x, (eta m, d eta/dx, d eta/dz, foam).</summary>
        [ShaderResource] public StructuredBuffer<float4> oceanSimField;

        /// <summary>Previous foam state (r coverage, g freshness, b source, a 1); SRV.</summary>
        [ShaderResource] public Texture2D<float4> oceanFoamStatePrev;

        /// <summary>Next foam state to write (r coverage, g freshness, b source, a 1); UAV.</summary>
        [ShaderResource] public RWTexture2D<float4> oceanFoamStateNext;

        // -------------------------------------------------------------------------
        // Compile-time constants (Seascape ladder + doc-15 transport calibration).
        // -------------------------------------------------------------------------

        /// <summary>Seascape anisotropic stretch of the field x axis (original 0.75).</summary>
        private const float SeaXStretch = 0.75f;

        /// <summary>Per-octave wavenumber ratio (original 1.9).</summary>
        private const float SeaFreqRatio = 1.9f;

        /// <summary>Per-octave amplitude ratio (original 0.22).</summary>
        private const float SeaAmpRatio = 0.22f;

        /// <summary>Per-octave choppiness relaxation toward 1 (original 0.2).</summary>
        private const float SeaChopBlend = 0.2f;

        /// <summary>Orbital velocity per unit slope (doc 15: c_eff ~ 3 m/s).</summary>
        private const float OceanFoamOrbitalSpeed = 3f;

        /// <summary>Freshness decay constant in seconds (doc 15 section 4.2: 1.2 s).</summary>
        private const float OceanFoamFreshnessSeconds = 1.2f;

        /// <summary>Hard advection speed cap in m/s (doc 15 section 4.2).</summary>
        private const float OceanFoamMaxSpeed = 4f;

        /// <summary>Explicit-diffusion stability cap on kd (doc 15 section 4.2).</summary>
        private const float OceanFoamMaxDiffusionK = 0.2f;

        /// <summary>Floor on the coverage decay time in seconds (doc 15 section 4.2).</summary>
        private const float OceanFoamMinDecaySeconds = 0.05f;

        // -------------------------------------------------------------------------
        // Seascape geometry helpers — duplicated literally from OceanSeascapeShader.cs
        // (the state shader is self-contained and must use the rebuilt wave field).
        // -------------------------------------------------------------------------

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
        /// Duplicated from OceanSeascapeShader: uv.x is stretched by 0.75, then each octave
        /// applies the orientation-preserving 2*R(36.87 deg) sampling transform and the
        /// 1.9 freq / 0.22 amp / 0.8+0.2 chop ladder. Two counter-travelling trains per
        /// octave: (uv +/- seaTime) * freq. footprintM > 0 enables normal-only footprint
        /// LOD; the state source passes 0 (fixed source LOD, no footprint fade).
        /// </summary>
        private float SeascapeOctaves(float2 fieldXZ, float seaTime, int octaves, float footprintM)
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
                float2 phase = new float2(seaTime, seaTime);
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
        private float SeascapeGeometry(float2 worldXZ, float seaTime)
        {
            return SeascapeOctaves(ToFieldXZ(worldXZ), seaTime, 3, 0f) - oceanSeaMean;
        }

        // -------------------------------------------------------------------------
        // Sim field and previous-state sampling.
        // -------------------------------------------------------------------------

        /// <summary>
        /// Bilinear periodic read of oceanSimField at a sim tile coordinate. Grid cell
        /// (x,z) is centred at ((x+0.5)*dx, (z+0.5)*dx) with dx = oceanSimDomainM / res;
        /// indices wrap with &amp;(res-1) because the resolution is a power of two. Exactly
        /// zero when the layer is off. Returns (eta, d eta/dx, d eta/dz, foam); eta is
        /// clamped to the conservative bound. Mirrors OceanSeascapeShader.SampleSimField;
        /// the caller supplies the shifted coordinate worldXZ - oceanSimShiftXZ.
        /// </summary>
        private float4 SampleSimField(float2 simXZ)
        {
            if (oceanSimEnabled == 0) return new float4(0f);
            int res = oceanSimResolution;
            if (res < 2) return new float4(0f);
            float invDomain = 1f / math.max(oceanSimDomainM, 1e-3f);
            float fx = simXZ.x * invDomain * (float)res - 0.5f;
            float fz = simXZ.y * invDomain * (float)res - 0.5f;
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
                s.x *= oceanSimGain;
                s.y *= oceanSimGain;
                s.z *= oceanSimGain;
                s.w = math.saturate(s.w * oceanSimGain);
            }
            return s;
        }

        /// <summary>
        /// Manual clamped bilinear fetch of the previous foam state. Takes NO texture
        /// argument: it reads oceanFoamStatePrev directly (the dialect cannot pass a
        /// texture as a helper parameter). UV is clamped to [0,1] first, then mapped with
        /// texel centres at (i + 0.5) / res; the four texel indices are clamped to the
        /// grid, so a lookup outside the previous domain returns the nearest edge texel
        /// (no torus / wrap). Duplicated from OceanFoamShader.cs.
        /// </summary>
        private float4 SampleFoamStatePrev(float2 uv)
        {
            float res = (float)oceanFoamResolution;
            float2 clampedUv = new float2(math.clamp(uv.x, 0f, 1f), math.clamp(uv.y, 0f, 1f));
            float2 coord = clampedUv * res - new float2(0.5f, 0.5f);
            float fx = math.floor(coord.x);
            float fy = math.floor(coord.y);
            int x0 = (int)fx;
            int y0 = (int)fy;
            float tx = coord.x - fx;
            float ty = coord.y - fy;
            int x1 = math.min(x0 + 1, oceanFoamResolution - 1);
            int y1 = math.min(y0 + 1, oceanFoamResolution - 1);
            x0 = math.max(x0, 0);
            y0 = math.max(y0, 0);
            float4 c00 = oceanFoamStatePrev[new int2(x0, y0)];
            float4 c10 = oceanFoamStatePrev[new int2(x1, y0)];
            float4 c01 = oceanFoamStatePrev[new int2(x0, y1)];
            float4 c11 = oceanFoamStatePrev[new int2(x1, y1)];
            float4 top = math.lerp(c00, c10, tx);
            float4 bottom = math.lerp(c01, c11, tx);
            return math.lerp(top, bottom, ty);
        }

        /// <summary>
        /// One 8x8 thread group per tile, one dispatch per state step. Evaluates the
        /// rebuilt Seascape 07 foam source at the state texel (fixed source LOD), then
        /// updates the ping-pong state: saturate(max(decayed diffused coverage, injection)),
        /// max(decayed freshness, injection), unmodified source, alpha 1. On reset it
        /// writes (injection, injection, source, 1) without touching the previous state.
        /// </summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int res = oceanFoamResolution;
            if (res <= 0) return;
            if ((int)id.x >= res || (int)id.y >= res) return;

            int2 texel = new int2((int)id.x, (int)id.y);
            float invRes = 1f / (float)res;
            float2 originCur = new float2(oceanFoamOriginX, oceanFoamOriginZ);
            float2 originPrev = new float2(oceanFoamPrevOriginX, oceanFoamPrevOriginZ);
            float2 worldXZ = originCur + new float2((texel.x + 0.5f) * invRes,
                (texel.y + 0.5f) * invRes) * oceanFoamDomainM;

            // --- Rebuilt Seascape 07 source at this world XZ (fixed source LOD). --------
            // The additive Airy field is sampled at worldXZ - oceanSimShiftXZ (the shift is
            // an integer tile multiple, so this is world-anchored). sim = 0 when disabled.
            float2 simXZ = worldXZ - oceanSimShiftXZ;
            float4 sim = SampleSimField(simXZ);

            float h = SeascapeGeometry(worldXZ, oceanSeaTime) + sim.x;

            // Central-difference Seascape geometry slope at the fixed source epsilon
            // eSrc = max(0.05 m, half a state texel); no footprint fade and no detail
            // octaves. The sim gradient is added, exactly as OceanNormal adds simSlope.
            float eSrc = math.max(0.05f, 0.5f * oceanFoamDomainM * invRes);
            float hL = SeascapeGeometry(worldXZ + new float2(-eSrc, 0f), oceanSeaTime);
            float hR = SeascapeGeometry(worldXZ + new float2(eSrc, 0f), oceanSeaTime);
            float hD = SeascapeGeometry(worldXZ + new float2(0f, -eSrc), oceanSeaTime);
            float hU = SeascapeGeometry(worldXZ + new float2(0f, eSrc), oceanSeaTime);
            float inv2e = 1f / math.max(2f * eSrc, 1e-6f);
            float2 slope = new float2((hR - hL) * inv2e, (hU - hD) * inv2e) + sim.yz;

            float seaAmp = math.max(oceanSeaAmp0, 1e-3f);
            float crestFoam = math.saturate((h - oceanFoamCrestStart * seaAmp)
                / math.max(oceanFoamCrestSpan * seaAmp, 1e-3f));
            float slopeFoam = math.saturate((math.length(slope) - oceanFoamSlopeStart)
                / math.max(oceanFoamSlopeFull - oceanFoamSlopeStart, 0.01f));

            // Breakup: the neutral default (detailStrength exactly 0.9, both scale fields at
            // their neutral values) reduces to the rebuild's original 0.55 + 0.45 * noise
            // at q * 0.35 + SeedOffset, preserving the default mask bytes. Other strengths
            // use the normalized detail01 form.
            float patchK = 35f / math.max(oceanFoamPatchScaleM, 5f);
            float detailK = 3.5f / math.max(oceanFoamDetailScaleM, 0.5f);
            float2 fq = worldXZ * (0.35f * patchK * detailK) + SeedOffset();
            float n = ValueNoise(fq);
            float detail01 = 0.5f + 0.5f * n;
            float breakup01 = oceanFoamDetailStrength == 0.9f
                ? (0.55f + 0.45f * n)
                : (1f - oceanFoamDetailStrength * (1f - detail01));

            float core = crestFoam * crestFoam * slopeFoam * breakup01;

            if (oceanFoamThreshold > 0f)
                core *= math.smoothstep(oceanFoamThreshold,
                    oceanFoamThreshold + oceanFoamSoftness, core);

            // Same sim foam proxy the main shader maxes into its mask (not a second
            // coverage budget): sim.w * 0.20 * saturate(0.25 + 0.75 * crestFoam).
            if (oceanSimEnabled == 1)
                core = math.max(core, sim.w * 0.20f * math.saturate(0.25f + 0.75f * crestFoam));

            // Doc 09 coverage gate applies to the whole mask (sim proxy included), matching
            // the main shader order; -1 means no coverage source (baseline).
            if (oceanFoamCoverageGate >= 0f)
            {
                float patch = 0.5f + 0.5f * ValueNoise(worldXZ
                    / math.max(oceanFoamPatchScaleM, 5f) + SeedOffset() * 1.7f);
                float coverGate = math.saturate(oceanFoamCoverageGate * 64f);
                float gate = coverGate > 0f
                    ? math.smoothstep(1f - coverGate, 1f, patch)
                    : 0f;
                core *= gate;
            }

            // State r is foamAmount units: the rebuilt mask's final pre-shallow amount.
            float src = math.saturate(core * oceanFoam * 0.55f);
            float inj = math.saturate(src * oceanFoamInject);

            // Reset = injection only: never read the previous state. The first frame and
            // every reset frame then look like the rebuilt stateless mask (at source LOD).
            if (oceanFoamReset != 0)
            {
                oceanFoamStateNext[texel] = new float4(inj, inj, src, 1f);
                return;
            }

            // --- Advection velocity: rebuilt wind heading + Seascape/sim orbital slope. ---
            float windRad = oceanWindDirectionDeg * 0.017453292f;
            float2 windDir = new float2(math.cos(windRad), math.sin(windRad));
            float2 vWind = windDir * (oceanFoamWindDrift * oceanFoamU10);
            float2 slopeClamped = new float2(math.clamp(slope.x, -1.5f, 1.5f),
                math.clamp(slope.y, -1.5f, 1.5f));
            float2 vOrb = slopeClamped * (oceanFoamOrbital * OceanFoamOrbitalSpeed);
            float2 vel = vWind + vOrb;
            float v2 = math.dot(vel, vel);
            if (v2 > OceanFoamMaxSpeed * OceanFoamMaxSpeed)
                vel = vel * (OceanFoamMaxSpeed / math.sqrt(v2));

            // --- Semi-Lagrangian back-trace in world space through the PREVIOUS origin. ---
            float2 prevXZ = worldXZ - vel * oceanFoamDt;
            float2 uvPrev = (prevXZ - originPrev) / oceanFoamDomainM;
            float4 s0 = SampleFoamStatePrev(uvPrev);

            // --- 5-tap explicit diffusion at the advected position (all taps from Prev). ---
            float texelSize = oceanFoamDomainM * invRes;
            float kd = math.min(oceanFoamDiffusion * oceanFoamDt / (texelSize * texelSize),
                OceanFoamMaxDiffusionK);
            float lap = SampleFoamStatePrev(uvPrev + new float2(invRes, 0f)).r
                + SampleFoamStatePrev(uvPrev - new float2(invRes, 0f)).r
                + SampleFoamStatePrev(uvPrev + new float2(0f, invRes)).r
                + SampleFoamStatePrev(uvPrev - new float2(0f, invRes)).r
                - 4f * s0.r;

            float cov = s0.r + kd * lap;
            cov *= math.exp(-oceanFoamDt
                / math.max(oceanFoamDecaySeconds, OceanFoamMinDecaySeconds));
            float fresh = s0.g * math.exp(-oceanFoamDt / OceanFoamFreshnessSeconds);

            // Injection is a floor on both fields: foam born on a crest also refreshes it.
            cov = math.saturate(math.max(cov, inj));
            fresh = math.max(fresh, inj);

            oceanFoamStateNext[texel] = new float4(cov, fresh, src, 1f);
        }
    }
}
