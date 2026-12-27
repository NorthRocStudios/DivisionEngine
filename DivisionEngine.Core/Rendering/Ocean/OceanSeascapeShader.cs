//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Ocean rebuild: world-space Seascape ocean surface pass.
//
// Wave-field design after "Seascape" by Alexander Alekseev (TDM), Shadertoy Ms2SD1
// (2014), Creative Commons Attribution-NonCommercial-ShareAlike 3.0 Unported
// (https://www.shadertoy.com/view/Ms2SD1) - reimplemented at the project owner's
// request from the published mathematics; not copied. Dispersive residual
// composition follows Jeschke & Wojtan, "Generalizing Shallow Water Simulations
// with Dispersive Surface Waves", ACM TOG 42(4), 2023, DOI 10.1145/3592098
// (Airy eWave surface branch only; this is not the paper's split bulk-SWE model).
//
// Architecture
// ------------
// One thread per pixel, full-screen 8x8 compute, dispatched after the SDF G-buffer
// block and before SkyDetail. The sea is an implicit heightfield in world metres:
//
//     F(p, t) = p.y - oceanLevel - H(p.xz, t)
//     H(q, t) = SeascapeOctaves(q, t; 3 geometry octaves) - oceanSeaMean
//               + optional bilinear Airy residual eta(q, t) [oceanSimField]
//
// The pass:
//   1. reconstructs the jittered camera ray exactly like the SDF shader;
//   2. slab-brackets the field with oceanHeightMin / oceanHeightMax and solves the
//      root with regula falsi plus a bisection guard every third iteration (32 max,
//      |F| <= 0.002 + 2e-4 t). No 1000-unit fake hit, no sphere trace;
//   3. depth-tests the ray hit against the pre-water snapshot (a sky pixel always
//      passes; shore geometry only with oceanShoreDepth == 1 and water in front);
//   4. shows 5-octave (Low: 4) detail normals with a footprint-scaled epsilon,
//      plus the simulation slope;
//   5. shades with Schlick F0 = 0.0204, the cloud-inclusive engine sky-view LUT,
//      a Seascape crest-tinted body, a distance-widened GGX sun highlight,
//      optional crest SSS, foam, shallow tint, a soft waterline and a narrow
//      (0.02 rad) horizon blend;
//   6. writes the G-buffer handoff: linear HDR radiance (pre-AP, no pow(.65)),
//      ray-length depth, unit world normal, cleared secondaries, no entity id.
//
// The pass never touches SDFShader3D.cs. Reflection/refraction channels are zero
// cleared because DenoiseResolve adds them unconditionally and material.z gates
// the denoisers. SkyDetail applies aerial perspective and cloud clipping exactly
// once for the adopted water because the written normal is non-zero.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering.ShaderUtilities;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// World-space Seascape ocean surface pass: jittered ray reconstruction, slab-bracketed
    /// heightfield intersection, footprint-LOD detail normals, sky-LUT Fresnel shading and
    /// the SDF G-buffer handoff. See the file header for the pass contract and attribution.
    /// </summary>
    [Shader]
    public struct OceanSeascapeShader
    {
        // ----------------------------------------------------------------------------
        // Frame / camera uniforms (set by RenderPipeline.OceanRebuild.RunOceanSeascapeSurface).
        // ----------------------------------------------------------------------------

        /// <summary>Frame width in pixels.</summary>
        public float width;

        /// <summary>Frame height in pixels.</summary>
        public float height;

        /// <summary>Frame aspect ratio (width / height).</summary>
        public float aspect;

        /// <summary>Temporal anti-aliasing jitter in pixels (zero when TAA is off).</summary>
        public float2 jitter;

        /// <summary>Ocean clock in seconds: worldData.time * oceanTimeScale.</summary>
        public float oceanTime;

        /// <summary>World-Y datum of mean sea level, metres.</summary>
        public float oceanLevel;

        /// <summary>Amplitude of Seascape octave 0 in metres (default 0.6).</summary>
        public float oceanSeaAmp0;

        /// <summary>Mean of the (3-octave) Seascape height field to subtract, metres.</summary>
        public float oceanSeaMean;

        /// <summary>Base wavenumber in rad/m (default 0.16 -> 39.27 m octave-0 wavelength).</summary>
        public float oceanSeaK0;

        /// <summary>Initial crest choppiness of the Seascape octave ladder (default ~4).</summary>
        public float oceanSeaChop;

        /// <summary>Wind heading in degrees in XZ: 0 = +X, 90 = +Z.</summary>
        public float oceanWindDirectionDeg;

        /// <summary>Wave-field seed: a world-XZ domain offset in the wind frame.</summary>
        public int oceanSeed;

        /// <summary>Quality tier: 0 = Low (4 normal octaves), 1 = Medium, 2 = High (5).</summary>
        public int oceanQuality;

        /// <summary>Debug view: 0 normal, 1 (Fresnel, foam, coverage), 2 (1, pre.r, t/(far-near)).</summary>
        public int oceanDebug;

        /// <summary>Conservative lower bound of H above oceanLevel, including the sim bound.</summary>
        public float oceanHeightMin;

        /// <summary>Conservative upper bound of H above oceanLevel, including the sim bound.</summary>
        public float oceanHeightMax;

        /// <summary>1 = mix in the sky-LUT reflection; 0 = body + sun highlight only.</summary>
        public int oceanReflectionEnabled;

        /// <summary>Gain on the sampled sky reflection (1 = calibrated against the SDF sky).</summary>
        public float oceanReflectionGain;

        /// <summary>Linear deep-water body colour (rgb); alpha ignored.</summary>
        public float4 oceanDeepColor;

        /// <summary>Scale on the GGX sun highlight; 0 removes the glint.</summary>
        public float oceanSunHighlightStrength;

        /// <summary>1 = also adopt depth-tested geometry pixels; 0 = sky pixels only.</summary>
        public int oceanShoreDepth;

        /// <summary>Strength of the shallow tint (0 = no tint).</summary>
        public float oceanShallowTint;

        /// <summary>1/e depth of the shallow tint in metres of vertical water column.</summary>
        public float oceanShallowDepthM;

        /// <summary>Linear shallow colour mixed toward in shallow water (rgb).</summary>
        public float4 oceanShallowColor;

        /// <summary>Soft waterline width in metres of water column.</summary>
        public float oceanShoreFadeM;

        /// <summary>Foam master strength, 0..1 (0 skips the foam path).</summary>
        public float oceanFoam;

        /// <summary>Horizon blend amount, 0..1 (0 = off).</summary>
        public float oceanHorizonBlend;

        /// <summary>Distance where the far-water horizon blend starts, metres.</summary>
        public float oceanHorizonBlendStartM;

        /// <summary>Distance where the far-water horizon blend saturates, metres.</summary>
        public float oceanHorizonBlendEndM;

        /// <summary>Crest subsurface-scattering master, 0..1 (0 skips the block).</summary>
        public float oceanSss;

        /// <summary>Calibration gain on the crest SSS term.</summary>
        public float oceanSssGain;

        /// <summary>1 when the dispersive residual field is active this frame.</summary>
        public int oceanSimEnabled;

        /// <summary>World-anchored periodic simulation tile size in metres (origin world XZ 0,0).</summary>
        public float oceanSimDomainM;

        /// <summary>Simulation grid resolution; power of two (64 / 128 / 256).</summary>
        public int oceanSimResolution;

        /// <summary>Conservative bound on |simulation residual| in metres (0 when off).</summary>
        public float oceanSimBound;

        // ----------------------------------------------------------------------------
        // [ShaderResource] fields: bind names and declaration order are the host contract.
        // ----------------------------------------------------------------------------

        /// <summary>World/scene DTOs: camera ray basis, near/far, sun, sky scale, time.</summary>
        [ShaderResource] public StructuredBuffer<SDFWorldDTO> worldData;

        /// <summary>Cloud-inclusive equirect sky-view LUT (same mapping as the SDF sky).</summary>
        [ShaderResource] public Texture2D<float4> atmosphereSkyView;

        /// <summary>Pre-water depth snapshot: r = depth/(far-near), gba = SDF world normal.</summary>
        [ShaderResource] public Texture2D<float4> oceanDepthBeforeTex;

        /// <summary>Pre-water material snapshot: w = CTSS captured-surface coverage.</summary>
        [ShaderResource] public Texture2D<float4> oceanMaterialBeforeTex;

        /// <summary>Pre-water linear HDR base shading snapshot (shore fade / sky horizon match).</summary>
        [ShaderResource] public Texture2D<float4> oceanColorBeforeTex;

        /// <summary>Periodic Airy residual: index z*res+x, (eta m, d eta/dx, d eta/dz, foam).</summary>
        [ShaderResource] public StructuredBuffer<float4> oceanSimField;

        /// <summary>Radiance output (linear HDR, pre-AP; alpha 1).</summary>
        [ShaderResource] public RWTexture2D<float4> outputTexture;

        /// <summary>Depth and normal handoff: r = ray length/(far-near), gba = unit world normal.</summary>
        [ShaderResource] public RWTexture2D<float4> depthNormals;

        /// <summary>Material G-buffer: (roughness, 0, flags=0, coverage=1).</summary>
        [ShaderResource] public RWTexture2D<float4> materialBuffer;

        /// <summary>SDF reflection channel: cleared to zero on every adopted water pixel.</summary>
        [ShaderResource] public RWTexture2D<float4> reflectionTexture;

        /// <summary>SDF refraction channel: cleared to zero on every adopted water pixel.</summary>
        [ShaderResource] public RWTexture2D<float4> refractionTexture;

        /// <summary>Entity id buffer: cleared to 0xFFFFFFFF on every adopted water pixel.</summary>
        [ShaderResource] public RWBuffer<uint2> entityIdBuffer;

        /// <summary>Primary hit position (xyz) and unused w; optional downstream, written for consistency.</summary>
        [ShaderResource] public RWTexture2D<float4> primaryPosition;

        // ----------------------------------------------------------------------------
        // Compile-time constants (Seascape ladder ratios and trace / shading calibration).
        // ----------------------------------------------------------------------------

        /// <summary>Seascape anisotropic stretch of the field x axis (original 0.75).</summary>
        private const float SeaXStretch = 0.75f;

        /// <summary>Per-octave wavenumber ratio (original 1.9).</summary>
        private const float SeaFreqRatio = 1.9f;

        /// <summary>Per-octave amplitude ratio (original 0.22).</summary>
        private const float SeaAmpRatio = 0.22f;

        /// <summary>Per-octave choppiness relaxation toward 1 (original 0.2).</summary>
        private const float SeaChopBlend = 0.2f;

        /// <summary>Schlick F0 for water (n = 1.333 -> 0.0204).</summary>
        private const float SeaF0 = 0.0204f;

        /// <summary>
        /// Art cap on the grazing Schlick weight: the Ms2SD1 Seascape look caps Fresnel at
        /// 0.5 so the teal body stays readable; 0.55 is the calibrated rebuild value.
        /// </summary>
        private const float SeaFresnelCap = 0.55f;

        /// <summary>Same sky-view calibration the SDF uses (AtmosphereSkyCalibration = 0.12).</summary>
        private const float SeaSkyCalibration = 0.12f;

        /// <summary>Absolute trace tolerance in metres.</summary>
        private const float SeaHitTolAbs = 0.002f;

        /// <summary>Relative trace tolerance (metres of height per metre of ray length).</summary>
        private const float SeaHitTolRel = 0.0002f;

        /// <summary>Floor on the normal finite-difference epsilon in metres.</summary>
        private const float SeaEpsMin = 0.001f;

        /// <summary>
        /// Pixel-angle to normal-epsilon coefficient. The source-literal 0.0563 has been
        /// raised to 0.075 to low-pass the busy mid/far detail normal (round-1 review V3/V4).
        /// </summary>
        private const float SeaEpsK = 0.075f;

        /// <summary>Angular width, radians below the horizon, of the horizon softening band.</summary>
        private const float SeaHorizonAngle = 0.025f;

        /// <summary>Hard cap on ray length, metres (the sea is finite before the far plane).</summary>
        private const float SeaMaxTraceDistance = 8000f;

        /// <summary>Water roughness written to materialBuffer.x (flags are zero: denoisers skip).</summary>
        private const float SeaWaterRoughness = 0.08f;

        /// <summary>Distance-widened GGX highlight constant: Phong exponent s = 600 / t.</summary>
        private const float SeaGlintDistance = 600f;

        // ----------------------------------------------------------------------------
        // Seascape wave field (world metres; wind-rotated; seed-offset).
        // ----------------------------------------------------------------------------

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
        /// uv.x is stretched by 0.75; then each octave applies the orientation-preserving
        /// 2*R(36.87 deg) sampling transform and the 1.9 freq / 0.22 amp / 0.8+0.2 chop ladder.
        /// Two counter-travelling trains per octave: (uv +/- seaTime) * freq.
        /// footprintM > 0 enables normal-only footprint LOD: octaves 2+ fade out when the
        /// pixel footprint exceeds ~0.16..0.60 of their wavelength (round-1 review V3).
        /// </summary>
        private float SeascapeOctaves(float2 fieldXZ, float seaTime, int octaves, float footprintM)
        {
            float2 uv = new float2(fieldXZ.x * SeaXStretch, fieldXZ.y);
            float freq = oceanSeaK0;
            float amp = oceanSeaAmp0;
            float chop = oceanSeaChop;
            float wavelength = 6.2831853f / math.max(oceanSeaK0, 1e-4f);
            float h = 0f;
            for (int i = 0; i < 5; i++)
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

        /// <summary>
        /// Detailed Seascape height for the normal: 5 octaves at Medium/High, 4 at Low.
        /// The two extra octaves change the silhouette by millimetres but carry ~30% of the
        /// slope amplitude - the Seascape 'free detail' trick. Never used for the trace.
        /// </summary>
        private float SeascapeDetail(float2 worldXZ, float seaTime, float footprintM)
        {
            int octaves = oceanQuality <= 0 ? 4 : 5;
            return SeascapeOctaves(ToFieldXZ(worldXZ), seaTime, octaves, footprintM) - oceanSeaMean;
        }

        // ----------------------------------------------------------------------------
        // Dispersive Airy residual sampling (world-anchored periodic tile, cell-centred).
        // ----------------------------------------------------------------------------

        /// <summary>
        /// Bilinear periodic read of oceanSimField. Grid cell (x,z) is centred at
        /// ((x+0.5)*dx, (z+0.5)*dx) with dx = oceanSimDomainM / res; indices wrap with
        /// &amp;(res-1) because the resolution is a power of two. Exactly zero when the layer is off.
        /// Returns (eta, d eta/dx, d eta/dz, foam); eta is clamped to the conservative bound.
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
            return s;
        }

        /// <summary>Eta only (the trace loop needs nothing else); exactly zero when sim is off.</summary>
        private float SimEtaAt(float2 worldXZ)
        {
            if (oceanSimEnabled == 0) return 0f;
            return SampleSimField(worldXZ).x;
        }

        /// <summary>Total traced height above oceanLevel: Seascape (mean-zero) + sim eta.</summary>
        private float OceanHeight(float2 worldXZ, float seaTime)
        {
            return SeascapeGeometry(worldXZ, seaTime) + SimEtaAt(worldXZ);
        }

        /// <summary>F(p) = p.y - oceanLevel - H(p.xz) along the ray at parameter t (height residual, not a distance).</summary>
        private float OceanFieldAt(float3 origin, float3 dir, float t, float s0, float seaTime)
        {
            float2 q = new float2(origin.x + dir.x * t, origin.z + dir.z * t);
            return s0 + dir.y * t - OceanHeight(q, seaTime);
        }

        /// <summary>
        /// Slab-bracket heightfield intersection. Rejects rays that do not point down.
        /// Brackets between the conservative amplitude slab bounds, evaluates F at both
        /// ends, then runs regula falsi with a bisection step every third iteration (32
        /// max). Convergence: |F| <= 0.002 + 2e-4 t. Returns false for a miss, for a
        /// camera at/below the local surface, or when the bracket has no sign change.
        /// </summary>
        private bool TraceOcean(float3 origin, float3 dir, float seaTime, float tMax, out float tHit)
        {
            tHit = 0f;
            if (dir.y >= -1e-5f) return false;
            float s0 = origin.y - oceanLevel;
            float invDown = 1f / -dir.y;
            float ta = math.max(0f, (s0 - oceanHeightMax) * invDown);
            float tb = math.min(tMax, (s0 - oceanHeightMin) * invDown);
            if (tb <= ta) return false;

            float fa = OceanFieldAt(origin, dir, ta, s0, seaTime);
            if (fa < 0f)
            {
                // The ray starts inside the conservatively bounded crest envelope. If the
                // camera is below the local surface, this is an underwater view: leave the
                // SDF pixel untouched. Otherwise trace from the camera.
                ta = 0f;
                fa = OceanFieldAt(origin, dir, 0f, s0, seaTime);
                if (fa < 0f) return false;
            }
            float fb = OceanFieldAt(origin, dir, tb, s0, seaTime);
            if (fb > 0f) return false;

            for (int i = 0; i < 32; i++)
            {
                float den = fa - fb;
                float t;
                if ((i % 3) == 2 || math.abs(den) < 1e-7f)
                    t = 0.5f * (ta + tb);
                else
                    t = ta + (tb - ta) * fa / den;
                // Secant must stay strictly inside the bracket; fall back to bisection.
                if (!(t > ta) || !(t < tb)) t = 0.5f * (ta + tb);
                float f = OceanFieldAt(origin, dir, t, s0, seaTime);
                if (f < 0f)
                {
                    tb = t;
                    fb = f;
                }
                else
                {
                    ta = t;
                    fa = f;
                }
                if (math.abs(f) <= SeaHitTolAbs + SeaHitTolRel * t)
                {
                    tHit = t;
                    return true;
                }
            }
            // 32 iterations exhausted: the bracket still brackets a sign change, so the
            // midpoint is a valid crossing (small residual). Never fabricate a far hit.
            tHit = 0.5f * (ta + tb);
            return tHit < tMax;
        }

        /// <summary>
        /// Detail normal from central differences on the Seascape detail height with the
        /// Seascape footprint epsilon e = max(0.001, 0.0563 t^2 pixelAngle); the simulation
        /// slope (field.y, field.z) is added to the Seascape height gradient. Slope out is
        /// in world metres per metre (dH/dx, dH/dz).
        /// </summary>
        private float3 OceanNormal(float2 worldXZ, float seaTime, float t, float pixelAngle,
            float footprintM, float2 simSlope, out float2 slopeOut)
        {
            float e = math.max(SeaEpsMin, SeaEpsK * t * t * pixelAngle);
            float hL = SeascapeDetail(new float2(worldXZ.x - e, worldXZ.y), seaTime, footprintM);
            float hR = SeascapeDetail(new float2(worldXZ.x + e, worldXZ.y), seaTime, footprintM);
            float hD = SeascapeDetail(new float2(worldXZ.x, worldXZ.y - e), seaTime, footprintM);
            float hU = SeascapeDetail(new float2(worldXZ.x, worldXZ.y + e), seaTime, footprintM);
            float inv2e = 1f / math.max(2f * e, 1e-6f);
            // The simulation's shortest nominal wavelength is ~6 m; fade its normal slope
            // with the same footprint rule so it cannot shimmer at the horizon.
            float simFade = 1f - math.smoothstep(0.16f, 0.60f, footprintM / 6.1f);
            float dhdx = (hR - hL) * inv2e + simSlope.x * simFade;
            float dhdz = (hU - hD) * inv2e + simSlope.y * simFade;
            slopeOut = new float2(dhdx, dhdz);
            return math.normalize(new float3(-dhdx, 1f, -dhdz));
        }

        // ----------------------------------------------------------------------------
        // Sky, Fresnel and GGX sun highlight.
        // ----------------------------------------------------------------------------

        /// <summary>
        /// Cloud-inclusive procedural-sky lookup: the exact SDF equirect mapping
        /// (sqrt-elevation v, atan2(x,z) u) and the same 0.12 calibration. Never adds the
        /// analytic sun disc: the GGX highlight is the only sun in the water.
        /// Returns zero for a non-Procedural world (the pass gate skips those anyway).
        /// </summary>
        private float3 SampleOceanSkyView(float3 direction)
        {
            SDFWorldDTO world = worldData[0];
            if (world.skyType != 3) return new float3(0f);
            float3 dir = math.normalize(direction + new float3(1e-7f, 1e-7f, 1e-7f));
            float y = math.clamp(dir.y, -1f, 1f);
            float signY = y >= 0f ? 1f : -1f;
            float v = 0.5f - 0.5f * signY * math.sqrt(math.abs(y));
            float u = math.atan2(dir.x, dir.z) / 6.28318530718f + 0.5f;
            float4 skySample = atmosphereSkyView.SampleLevel(new float2(u, v), 0f);
            return skySample.rgb * (world.sunColor.rgb *
                (world.sunIntensity * world.atmosphereExposure * SeaSkyCalibration));
        }

        /// <summary>
        /// Schlick Fresnel for water: F0 + (1 - F0)(1 - cos)^5, capped at SeaFresnelCap so
        /// grazing facets keep their body rather than becoming full sky mirrors (the
        /// Seascape look-cap; see round-1 visual review V1).
        /// </summary>
        private float FresnelWater(float cosTheta)
        {
            float c = math.saturate(cosTheta);
            float m = 1f - c;
            float m2 = m * m;
            return math.min(SeaF0 + (1f - SeaF0) * m2 * m2 * m, SeaFresnelCap);
        }

        /// <summary>Mirror direction for a camera ray; reflected elevation is clamped to the sky LUT horizon.</summary>
        private float3 ReflectionDirection(float3 rayDir, float3 normal)
        {
            float3 r = math.normalize(rayDir - 2f * math.dot(rayDir, normal) * normal);
            r.y = math.max(r.y, 0.02f);
            return math.normalize(r);
        }

        /// <summary>
        /// Distance-widened GGX sun highlight (Trowbridge-Reitz NDF, height-correlated Smith
        /// visibility, Fresnel at V.H). The Seascape glint widens with distance as a Phong
        /// exponent s = 600 / t; we use the equivalent GGX alpha = sqrt(2 / (s + 2)) so a
        /// near glint is a crisp sparkle and far glints are broad. sunDir points TOWARD the sun.
        /// </summary>
        private float3 SunHighlight(float3 normal, float3 viewDir, float3 sunDir, float3 sunRadiance, float t, float strength)
        {
            if (strength <= 0f) return new float3(0f);
            float noL = math.saturate(math.dot(normal, sunDir));
            if (noL <= 0f) return new float3(0f);
            float3 hv = math.normalize(viewDir + sunDir);
            float noH = math.saturate(math.dot(normal, hv));
            float noV = math.saturate(math.dot(normal, viewDir));
            float s = SeaGlintDistance / math.max(t, 0.5f);
            float alpha = math.clamp(math.sqrt(2f / (s + 2f)), 0.02f, 0.6f);
            float a2 = alpha * alpha;
            float dn = noH * noH * (a2 - 1f) + 1f;
            float d = a2 / (3.14159265f * dn * dn);
            float vis = 0.5f / (noL * math.sqrt(noV * noV * (1f - a2) + a2)
                              + noV * math.sqrt(noL * noL * (1f - a2) + a2) + 1e-5f);
            float f = FresnelWater(math.saturate(math.dot(viewDir, hv)));
            return sunRadiance * (d * vis * f * noL * strength);
        }

        // ----------------------------------------------------------------------------
        // Kernel.
        // ----------------------------------------------------------------------------

        /// <summary>
        /// Surface kernel: reconstruct the jittered ray, trace, depth-test, shade and write
        /// the G-buffer handoff. Debug views (oceanDebug != 0) are written for adopted pixels
        /// only; skipped pixels are left exactly as the SDF pass left them.
        /// </summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            if (pixel.x >= (int)width || pixel.y >= (int)height) return;

            float4 pre = oceanDepthBeforeTex[pixel];
            float4 preMat = oceanMaterialBeforeTex[pixel];
            if (preMat.w < 0.999f) return;
            bool preIsSky = math.dot(pre.gba, pre.gba) <= 0.01f;

            SDFWorldDTO world = worldData[0];
            float depthSpan = math.max(world.farPlane - world.nearPlane, 1e-4f);
            float preDist = pre.r * depthSpan;

            float2 uv = ((new float2(pixel.x + 0.5f, pixel.y + 0.5f) + jitter)
                / new float2(width, height)) * 2f - 1f;
            float3 rayDir = ShaderMath.GetCameraRayDirNew(aspect, uv, world.camScreenDist,
                world.camForward, world.camRight, world.camUp);
            float3 origin = world.cameraOrigin;

            // Phase transport in metres: the original Seascape speed 0.8 at k0 = 0.16.
            float seaTime = oceanTime * (0.8f * 0.16f / math.max(oceanSeaK0, 1e-4f));
            float tMax = math.min(world.farPlane, SeaMaxTraceDistance);

            float tHit;
            bool hit = TraceOcean(origin, rayDir, seaTime, tMax, out tHit);
            if (!hit) return;

            // Depth test against the pre-water snapshot. Sky always adopts; shore geometry
            // only when enabled and the water is in front (same bias as the old pass).
            if (!preIsSky)
            {
                if (oceanShoreDepth != 1) return;
                if (!(tHit < preDist - math.max(0.01f, tHit * 1e-4f))) return;
            }

            float2 q = new float2(origin.x + rayDir.x * tHit, origin.z + rayDir.z * tHit);
            float h = OceanHeight(q, seaTime);
            float3 pos = new float3(q.x, oceanLevel + h, q.y);

            float4 simSample = SampleSimField(q);
            float pixelAngle = 2f * world.camScreenDist / math.max(height, 1f);
            // Pixel footprint on the surface in metres; grazing rays see a longer patch.
            float footprintM = tHit * pixelAngle / math.max(0.15f, math.abs(rayDir.y));
            float2 slopeAtHit;
            float3 normal = OceanNormal(q, seaTime, tHit, pixelAngle, footprintM,
                simSample.yz, out slopeAtHit);

            float3 viewDir = -rayDir;
            float cosV = math.saturate(math.dot(normal, viewDir));
            float fresnel = FresnelWater(cosV);

            float3 sunDir = math.normalize(world.mainLightDir + new float3(1e-6f, 1e-6f, 1e-6f));
            float3 sunRadiance = world.sunColor.rgb * world.sunIntensity;
            float3 skyUp = SampleOceanSkyView(new float3(0f, 1f, 0f));

            float3 reflectionDir = ReflectionDirection(rayDir, normal);
            float3 skyReflection = SampleOceanSkyView(reflectionDir);

            float seaAmp = math.max(oceanSeaAmp0, 1e-3f);
            float3 seaBase = new float3(0f, 0.09f, 0.18f);
            float3 seaWater = new float3(0.48f, 0.54f, 0.36f);

            // Body: the settings deep colour plus a Seascape teal base lift so the deep water
            // is neither black nor a plain sky mirror, then the Seascape wrap-lit crest glow
            // and crest tint, recalibrated for linear HDR (no pow(.65) post).
            float3 body = oceanDeepColor.rgb + seaBase * 0.50f;
            float nDotL = math.dot(normal, sunDir);
            float wrapGlow = math.pow(math.saturate(nDotL * 0.4f + 0.6f), 80f);
            body += seaWater * (0.16f * wrapGlow);
            float crestTint = math.saturate((h - 0.3f * seaAmp) / (0.8f * seaAmp));
            float crestAtten = math.saturate(1f - 0.001f * tHit * tHit);
            body += seaWater * (0.22f * crestTint * crestAtten);

            // Optional crest translucency: thin, back-lit, crest-facing water transmits a
            // little sun through the wave (a Seascape-style SSS read, kept low amplitude).
            if (oceanSss > 0f)
            {
                float sssCrest = math.saturate((h - 0.35f * seaAmp) / (0.55f * seaAmp));
                float towardSun = math.saturate(math.dot(rayDir, sunDir));
                float sssView = math.pow(towardSun, 4f);
                float sssBack = math.saturate(-math.dot(normal, sunDir));
                float sssWeight = sssCrest * sssView * sssBack * oceanSss * oceanSssGain;
                body += seaWater * sunRadiance * (0.02f * sssWeight);
            }

            // Water depth: ray path and vertical column from the pre-water snapshot.
            float depthRay = 400f;
            float depthColumn = 100f;
            if (!preIsSky)
            {
                depthRay = math.clamp(preDist - tHit, 0f, 400f);
                depthColumn = math.min(depthRay * math.saturate(-rayDir.y), 100f);
            }

            // Shallow tint: exponential in the vertical water column, only when geometry is
            // behind the water (a sky pixel has no bottom and stays deep).
            float shallowK = 0f;
            if (oceanShoreDepth == 1)
            {
                float shallow = math.exp(-depthColumn / math.max(oceanShallowDepthM, 0.01f));
                shallowK = math.saturate(shallow * oceanShallowTint);
                body = math.lerp(body, oceanShallowColor.rgb, shallowK);
            }
            // Shallow water should read as water, not a white sky sheet: damp the grazing
            // reflection (and below, the crest foam) by the same shallow-column weight.
            if (shallowK > 0f) fresnel *= 1f - 0.55f * shallowK;

            float3 water;
            if (oceanReflectionEnabled == 1)
                water = math.lerp(body, skyReflection * oceanReflectionGain, fresnel);
            else
                water = body;
            water += SunHighlight(normal, viewDir, sunDir, sunRadiance, tHit, oceanSunHighlightStrength);

            // Modest crest foam: crest height gate x detail-slope gate x world-anchored noise
            // breakup, plus the simulation's foam proxy when the residual layer is active.
            float foamAmount = 0f;
            if (oceanFoam > 0f)
            {
                float slopeLen = math.length(slopeAtHit);
                float crestFoam = math.saturate((h - 0.70f * seaAmp) / math.max(0.55f * seaAmp, 1e-3f));
                float slopeFoam = math.saturate((slopeLen - 0.65f) / 0.60f);
                float2 foamQ = new float2(q.x * 0.35f, q.y * 0.35f) + SeedOffset();
                float breakup = 0.55f + 0.45f * ValueNoise(foamQ);
                float foamMask = crestFoam * crestFoam * slopeFoam * breakup;
                if (oceanSimEnabled == 1)
                    foamMask = math.max(foamMask,
                        simSample.w * 0.20f * math.saturate(0.25f + 0.75f * crestFoam));
                foamAmount = math.saturate(foamMask * oceanFoam * 0.55f);
                foamAmount *= 1f - 0.6f * shallowK;
            }
            if (foamAmount > 0f)
            {
                float foamNdl = math.saturate(math.dot(normal, sunDir));
                float3 foamLight = sunRadiance * (0.18f * foamNdl) + skyUp * 0.25f;
                float3 foamColor = new float3(0.68f, 0.74f, 0.74f) * foamLight;
                water = math.lerp(water, foamColor, foamAmount);
            }

            // Horizon softening: the old pass washed out everything within ~3 degrees of the
            // horizon; here the angular band is only 0.02 rad and is capped by a distance ramp
            // (oceanHorizonBlendStartM..EndM). A sky pixel matches the pre-water sky colour;
            // geometry pixels match the sky LUT at the flattened direction.
            if (oceanHorizonBlend > 0f)
            {
                float spanM = math.max(oceanHorizonBlendEndM - oceanHorizonBlendStartM, 1f);
                float distT = math.saturate((tHit - oceanHorizonBlendStartM) / spanM);
                distT = distT * distT;
                float angX = math.saturate(1f + rayDir.y / SeaHorizonAngle);
                float angT = angX * angX * (3f - 2f * angX);
                float hb = math.saturate(math.max(distT, angT) * oceanHorizonBlend);
                if (hb > 0f)
                {
                    if (preIsSky)
                    {
                        water = math.lerp(water, oceanColorBeforeTex[pixel].rgb, hb);
                    }
                    else
                    {
                        float3 flatDir = math.normalize(new float3(rayDir.x, math.max(rayDir.y, 0.001f), rayDir.z));
                        water = math.lerp(water, SampleOceanSkyView(flatDir), hb);
                    }
                }
            }

            // Soft waterline last: within oceanShoreFadeM of water column, blend back toward
            // the pre-water SDF shading (base only; the secondary channels are cleared below).
            if (oceanShoreDepth == 1 && !preIsSky)
            {
                float fade = math.smoothstep(0f, 1f, depthColumn / math.max(oceanShoreFadeM, 1e-3f));
                water = math.lerp(oceanColorBeforeTex[pixel].rgb, water, fade);
            }

            // Debug views replace the radiance only; the G-buffer handoff is still written for
            // an adopted pixel so downstream TAA / denoise stay consistent.
            float3 outColor = water;
            if (oceanDebug == 1) outColor = new float3(fresnel, foamAmount, 1f);
            else if (oceanDebug == 2) outColor = new float3(1f, pre.r, tHit / depthSpan);
            else if (oceanDebug != 0) outColor = new float3(0f);

            outputTexture[pixel] = new float4(outColor, 1f);
            depthNormals[pixel] = new float4(tHit / depthSpan, normal);
            materialBuffer[pixel] = new float4(SeaWaterRoughness, 0f, 0f, 1f);
            reflectionTexture[pixel] = new float4(0f, 0f, 0f, 1f);
            refractionTexture[pixel] = new float4(0f, 0f, 0f, 1f);
            entityIdBuffer[pixel.x + pixel.y * (int)width] = new uint2(uint.MaxValue, uint.MaxValue);
            primaryPosition[pixel] = new float4(pos, 0f);
        }
    }
}
