//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// World-space Seascape ocean surface pass.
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
// block and before SkyDetail. Under checkerboard it covers the same active parity as
// the SDF pass: (width+1)/2 columns mapped through ResolvePixel's parity formula.
// The sea is an implicit heightfield in world metres:
//
//     F(p, t) = p.y - oceanLevel - H(p.xz, t)
//     H(q, t) = SeascapeOctaves(q, t; 3 geometry octaves) - oceanSeaMean
//               + optional bilinear Airy residual eta(q, t) [oceanSimField]
//
// The pass:
//   1. reconstructs the jittered camera ray exactly like the SDF shader;
//   2. treats the sea as a signed field: positive in air, negative in water. From air
//      the height slab seeds a bounded first-crossing march; a clearance-gated secant
//      step accelerates grazing rays, a 0.02 m isolation scan finds the first crossing
//      when a step spans several roots, and regula falsi/bisection closes the hit
//      (|F| <= 0.002 + 2e-4 t; no full-bracket fallback, so a later wave can never be
//      returned). A camera below the LOCAL heightfield is inside a wave crest: the trace
//      then starts in negative field and marches to the first exit surface (Snell
//      window, critical-angle TIR, Beer-Lambert path absorption; no-surface rays shade
//      the pre-water scene through an underwater volume);
//   3. depth-tests the ray hit against the pre-water snapshot (a sky pixel always
//      passes; shore geometry only with oceanShoreDepth == 1 and water in front);
//      a CTSS partial-coverage pixel that mixes captured geometry with pre-water sky is
//      not skipped: the sky share is replaced with water (see Execute);
//   4. shows 5-octave (Low: 4) detail normals with a footprint-scaled epsilon,
//      plus the simulation slope;
//   5. shades with Schlick F0 = 0.0204, the cloud-inclusive engine sky-view LUT,
//      a Seascape crest-tinted body, a distance-widened GGX sun highlight,
//      optional crest SSS, foam, shallow tint, a soft waterline and a narrow
//      (0.02 rad) horizon blend;
//   6. writes the G-buffer data: linear HDR radiance (pre-AP, no pow(.65)),
//      ray-length depth, unit world normal, cleared secondaries, no entity id.
//      Underwater pixels write the same G-buffer data plus the underwater flag in
//      materialBuffer.z bit 4 so SkyDetail skips cloud compositing; partial pixels
//      write only the blended colour and keep the captured SDF G-buffer.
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
    /// World-space Seascape ocean surface pass: jittered ray reconstruction, signed-heightfield
    /// SDF sphere trace (and submerged exit tracing/underwater shading), footprint-LOD detail
    /// normals, sky-LUT Fresnel shading and the SDF G-buffer write. See the file header.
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

        /// <summary>Detail-normal strength: 1 = rebuilt baseline, 0 = geometry normal only.</summary>
        public float oceanDetailStrength;

        /// <summary>Detail sampling coordinate scale multiplier; 1 = rebuilt baseline.</summary>
        public float oceanDetailScale;

        /// <summary>Detail octaves: 0 = auto by tier (Low 4, Medium/High 5), otherwise 1..8.</summary>
        public int oceanDetailOctaves;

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

        /// <summary>1 = use restored Cox-Munk wind-slope glitter instead of the rebuilt GGX lobe.</summary>
        public int oceanSunGlitterEnabled;

        /// <summary>Multiplier on the Cox-Munk sun glitter when enabled.</summary>
        public float oceanSunGlitterStrength;

        /// <summary>Component-wise cap relative to sunColor*sunIntensity for Cox-Munk glitter.</summary>
        public float oceanSunGlitterClamp;

        /// <summary>Wind-roughness gain over the GGX alpha (0 = baseline).</summary>
        public float oceanWindRoughness;

        /// <summary>Cox-Munk slope variance (0.003 + 0.00512 U10); always evaluated by the host.</summary>
        public float oceanSeaStateSlopeVariance;

        /// <summary>Unit wind heading in XZ used by Cox-Munk anisotropy (0=+X, 90=+Z).</summary>
        public float2 oceanGlitterWindDir;

        /// <summary>Frame index kept for the glitter sample hash (single sample for now).</summary>
        public int oceanFrameIndex;

        /// <summary>1 when checkerboard rendering is active: this dispatch covers half the pixels.</summary>
        public int enableCheckerboard;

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

        /// <summary>0 = Seascape baseline body; &gt;0 = Beer-Lambert absorption/scattering body.</summary>
        public float oceanWaterOptics;

        /// <summary>Per-channel absorption coefficients (1/m).</summary>
        public float3 oceanWaterAbsorption;

        /// <summary>Per-channel scattering coefficients (1/m); extinction = absorption + scattering.</summary>
        public float3 oceanWaterScattering;

        /// <summary>Asymptotic scattering colour (linear).</summary>
        public float4 oceanWaterDeepColor;

        /// <summary>Cap on the in-water ray path used by Beer-Lambert, metres.</summary>
        public float oceanWaterMaxPathM;

        /// <summary>Foam master strength, 0..1 (0 skips the foam path).</summary>
        public float oceanFoam;

        /// <summary>Optional threshold on the foam core (0 = off, neutral).</summary>
        public float oceanFoamThreshold;

        /// <summary>Softness of the optional threshold gate.</summary>
        public float oceanFoamSoftness;

        /// <summary>Crest start in Seascape A0 units (default .70).</summary>
        public float oceanFoamCrestStart;

        /// <summary>Crest span in Seascape A0 units (default .55).</summary>
        public float oceanFoamCrestSpan;

        /// <summary>Detail-slope start of the slope gate (default .65).</summary>
        public float oceanFoamSlopeStart;

        /// <summary>Detail-slope full scale of the slope gate (default 1.25).</summary>
        public float oceanFoamSlopeFull;

        /// <summary>World-anchored breakup/coverage noise scale (default 35 m).</summary>
        public float oceanFoamPatchScaleM;

        /// <summary>Relative breakup detail scale (default 3.5).</summary>
        public float oceanFoamDetailScaleM;

        /// <summary>Breakup strength (default .9).</summary>
        public float oceanFoamDetailStrength;

        /// <summary>Coverage gate in 0..1, or &lt;0 when no coverage source is active.</summary>
        public float oceanFoamCoverageGate;

        /// <summary>1 when the world-space foam state is valid for this frame.</summary>
        public int oceanFoamStateValid;

        /// <summary>Camera-following world-space foam domain origin (metres).</summary>
        public float oceanFoamOriginX;

        /// <summary>Camera-following world-space foam domain origin Z (metres).</summary>
        public float oceanFoamOriginZ;

        /// <summary>Square foam-state domain side in metres.</summary>
        public float oceanFoamDomainM;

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

        /// <summary>Crest height where translucency starts, metres above mean.</summary>
        public float oceanSssCrestStartM;

        /// <summary>Crest height span for full thinness, metres.</summary>
        public float oceanSssCrestSpanM;

        /// <summary>Crest thickness reference, metres (.8 = neutral).</summary>
        public float oceanSssThicknessM;

        /// <summary>Exponent of saturate(dot(rayDir, sunDir)).</summary>
        public float oceanSssViewPower;

        /// <summary>1 when the dispersive residual field is active this frame.</summary>
        public int oceanSimEnabled;

        /// <summary>World-anchored periodic simulation tile size in metres (origin world XZ 0,0).</summary>
        public float oceanSimDomainM;

        /// <summary>Simulation grid resolution; power of two (64 / 128 / 256).</summary>
        public int oceanSimResolution;

        /// <summary>Conservative bound on |simulation residual| in metres (0 when off).</summary>
        public float oceanSimBound;

        /// <summary>Per-frame sea-state amplitude gain applied to sampled eta/slopes/foam (1 in Off).</summary>
        /// <summary>The field/bound stay at the reset amplitude; Auto's gust gain is applied at sample time so it tracks every frame without a reset.</summary>
        public float oceanSimGain;

        /// <summary>
        /// Camera-origin offset inside the periodic sim tile: cameraOrigin mod oceanSimDomainM.
        /// The sim sample coordinate is rayDir.xz*t + this anchor, which is congruent to the
        /// world hit modulo the domain. It is a world-origin tile anchor, never camera-relative:
        /// subtracting the bare camera would camera-lock a non-periodic field (the Seascape).
        /// </summary>
        public float2 oceanSimAnchorXZ;

        // ----------------------------------------------------------------------------
        // [ShaderResource] fields: bind names and declaration order are the host contract.
        // ----------------------------------------------------------------------------

        /// <summary>World/scene DTOs: camera ray basis, near/far, sun, sky scale, time.</summary>
        [ShaderResource] public StructuredBuffer<SDFWorldDTO> worldData;

        /// <summary>Cloud-inclusive equirect sky-view LUT (same mapping as the SDF sky).</summary>
        [ShaderResource] public Texture2D<float4> atmosphereSkyView;

        /// <summary>Clear-sky equirect sky-view LUT: the same map without clouds, for underwater light and the Snell window.</summary>
        [ShaderResource] public Texture2D<float4> atmosphereClearSkyView;

        /// <summary>Pre-water depth snapshot: r = depth/(far-near), gba = SDF world normal.</summary>
        [ShaderResource] public Texture2D<float4> oceanDepthBeforeTex;

        /// <summary>Pre-water material snapshot: z = SDF flags + underwater bit + CTSS sky fraction, w = CTSS captured-surface fraction.</summary>
        [ShaderResource] public Texture2D<float4> oceanMaterialBeforeTex;

        /// <summary>Pre-water linear HDR base shading snapshot (shore fade / sky horizon match).</summary>
        [ShaderResource] public Texture2D<float4> oceanColorBeforeTex;

        /// <summary>Periodic Airy residual: index z*res+x, (eta m, d eta/dx, d eta/dz, foam).</summary>
        [ShaderResource] public StructuredBuffer<float4> oceanSimField;

        /// <summary>World-space foam state: r coverage (foamAmount units), g freshness, b source, a 1.</summary>
        [ShaderResource] public Texture2D<float4> oceanFoamState;

        /// <summary>Radiance output (linear HDR, pre-AP; alpha 1).</summary>
        [ShaderResource] public RWTexture2D<float4> outputTexture;

        /// <summary>Depth and normal write: r = ray length/(far-near), gba = unit world normal.</summary>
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

        /// <summary>Pre-water SDF object table (entityIdBuffer.x indexes it). Used to keep
        /// the shallow tint / soft waterline shoreline look on terrain only.</summary>
        [ShaderResource] public StructuredBuffer<SDFObjectDTO> sdfObjects;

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
        /// 0.5 so the teal body stays readable; 0.55 is the calibrated value.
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
        /// raised to 0.075 to low-pass the busy mid/far detail normal.
        /// </summary>
        private const float SeaEpsK = 0.075f;

        /// <summary>Angular width, radians below the horizon, of the horizon softening band.</summary>
        private const float SeaHorizonAngle = 0.025f;

        /// <summary>
        /// Minimum sine of the downward ray angle used by the soft-waterline fade. At
        /// grazing angles the raw water-column estimate collapses even when the captured
        /// geometry is far behind the water, so the fade would repaint a horizontal band of
        /// open water with the distant terrain colour at the horizon. Flooring the sine
        /// bounds the fade's reach behind the water hit to oceanShoreFadeM / 0.05 (~24 m
        /// at the 1.2 m default); rays steeper than this are unchanged.
        /// </summary>
        private const float SeaShoreFadeMinSlope = 0.05f;

        /// <summary>Hard cap on ray length, metres (the sea is finite before the far plane).</summary>
        private const float SeaMaxTraceDistance = 8000f;

        /// <summary>Water roughness written to materialBuffer.x (flags are zero: denoisers skip).</summary>
        private const float SeaWaterRoughness = 0.08f;

        /// <summary>
        /// materialBuffer.z bit 4: the ocean shaded this surface underwater. SkyDetail skips
        /// cloud compositing for the bit, and the denoisers ignore it (they test bits 0..2).
        /// </summary>
        private const int UnderwaterFlag = 0x10;

        /// <summary>
        /// materialBuffer.z bit 5: this CTSS partial pixel was already blended by the ocean
        /// from a sky-captured SDF G-buffer. SkyDetail must keep the colour instead of
        /// treating the zero captured normal as sky and overwriting the blended pixel.
        /// </summary>
        private const int PartialBlendedFlag = 0x20;

        /// <summary>Shift of the CTSS sky-fraction field in materialBuffer.z (bits 8..23).</summary>
        private const int SkyFractionShift = 8;

        /// <summary>Mask of the CTSS sky-fraction field in materialBuffer.z.</summary>
        private const int SkyFractionMask = 0xFFFF;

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
        /// pixel footprint exceeds ~0.16..0.60 of their wavelength.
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

        /// <summary>
        /// Detailed Seascape height for the normal. The rebuilt baseline is 5 octaves at
        /// Medium/High and 4 at Low; oceanDetailOctaves = 0 keeps that auto-by-tier ladder,
        /// 1..8 overrides it. oceanDetailScale changes the detail sample coordinate, and
        /// oceanDetailStrength scales the detail departure from the mean (0 falls back to
        /// the 3-octave geometry normal in OceanNormal). Never used for the trace.
        /// </summary>
        private float SeascapeDetail(float2 worldXZ, float seaTime, float footprintM)
        {
            // Neutral fast path: the default detail ladder and sample coordinate.
            if (oceanDetailStrength == 1f && oceanDetailScale == 1f && oceanDetailOctaves <= 0)
                return SeascapeOctaves(ToFieldXZ(worldXZ), seaTime, oceanQuality <= 0 ? 4 : 5, footprintM)
                    - oceanSeaMean;
            if (oceanDetailStrength <= 0f) return SeascapeGeometry(worldXZ, seaTime);
            int octaves = oceanDetailOctaves;
            if (octaves <= 0) octaves = oceanQuality <= 0 ? 4 : 5;
            if (octaves > 8) octaves = 8;
            float invScale = 1f / math.max(oceanDetailScale, 0.25f);
            float detail = SeascapeOctaves(ToFieldXZ(worldXZ) * invScale, seaTime, octaves, footprintM)
                - oceanSeaMean;
            if (oceanDetailStrength == 1f) return detail;
            return detail * oceanDetailStrength;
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
            if (oceanSimGain != 1f)
            {
                // A gust changes the amplitude every frame. The spectral field and
                // its bound remain at the Reset amplitude; scaling the sample makes the
                // residual exactly as strong as the Seascape amplitude ladder at this time.
                s.x *= oceanSimGain;
                s.y *= oceanSimGain;
                s.z *= oceanSimGain;
                s.w = math.saturate(s.w * oceanSimGain);
            }
            return s;
        }

        /// <summary>Periodic sim coordinate for a ray point: ray-local XZ + camera mod tile.</summary>
        private float2 SimAnchoredXZ(float3 origin, float3 dir, float t)
        {
            return new float2(dir.x * t + oceanSimAnchorXZ.x, dir.z * t + oceanSimAnchorXZ.y);
        }

        /// <summary>Total traced height above oceanLevel: Seascape (mean-zero) + sim eta.</summary>
        private float OceanHeight(float2 worldXZ, float2 simXZ, float seaTime)
        {
            return SeascapeGeometry(worldXZ, seaTime) + SampleSimField(simXZ).x;
        }

        /// <summary>F(p) = p.y - oceanLevel - H(p.xz) along the ray at parameter t (height residual, not a distance).</summary>
        private float OceanFieldAt(float3 origin, float3 dir, float t, float s0, float seaTime)
        {
            float2 q = new float2(origin.x + dir.x * t, origin.z + dir.z * t);
            float2 qSim = SimAnchoredXZ(origin, dir, t);
            return s0 + dir.y * t - OceanHeight(q, qSim, seaTime);
        }

        /// <summary>
        /// First-crossing heightfield march constants. F is a signed height residual, not
        /// a metric SDF: |F| alone oversteps on steep faces, and a conservative 0.35*|F|
        /// step stalls at grazing incidence until the budget is gone. The march therefore
        /// uses a relaxed base step, a bounded secant step only while the ray has
        /// clearance (&gt; 0.8 m), a small 0.02 m isolation scan when a sample crosses,
        /// and strict sign crossings. Budgets are per branch; all are bounded.
        /// </summary>
        private const float SeaSdfStepScale = 1.0f;
        private const float SeaSdfMinStep = 0.001f;
        private const float SeaSdfMinStepRel = 0.00001f;
        private const float SeaSdfSecantGamma = 0.75f;
        private const float SeaSdfSecMaxStep = 1.0f;
        private const float SeaSdfAccelClear = 0.8f;
        private const float SeaSdfIsolateDt = 0.02f;
        private const float SeaSdfStepCapUp = 16f;
        private const int SeaSdfBudgetDown = 576;
        private const int SeaSdfBudgetUp = 384;
        private const int SeaSdfBudgetInside = 384;

        /// <summary>Final regula falsi with bisection guard for a sign-changing bracket.</summary>
        private bool RefineOceanHit(float3 origin, float3 dir, float s0, float seaTime,
            float ta, float fa, float tb, float fb, float tMax, out float tHit)
        {
            tHit = 0f;
            // Callers pass the bracket in either order: air->water has fa > 0 / fb < 0,
            // but a water->air exit arrives with fa < 0 / fb >= 0. Regula falsi below
            // assumes ta is the air side and tb the water side; without this swap an
            // exit's first negative sample overwrites the positive endpoint and the
            // refiner can converge inside the water instead of on the exit surface.
            if (fa < 0f)
            {
                float swapT = ta;
                ta = tb;
                tb = swapT;
                float swapF = fa;
                fa = fb;
                fb = swapF;
            }
            for (int i = 0; i < 32; i++)
            {
                float den = fa - fb;
                float t;
                if ((i % 3) == 2 || math.abs(den) < 1e-7f)
                    t = 0.5f * (ta + tb);
                else
                    t = ta + (tb - ta) * fa / den;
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
            tHit = 0.5f * (ta + tb);
            return tHit < tMax;
        }

        /// <summary>
        /// March along the ray from tStart to tBound and return the FIRST sign crossing
        /// (air: F &lt;= 0, inside: F &gt;= 0). Never falls back to the whole slab bracket:
        /// that bracket can contain many roots, and regula falsi on it was returning a
        /// later wave surface. If a step crosses, a 0.02 m scan isolates the first
        /// sub-bracket before refining. Step budget is bounded per caller.
        /// </summary>
        private bool MarchOceanFirstCrossing(float3 origin, float3 dir, float s0, float seaTime,
            float tStart, float fStart, float tBound, bool isInside, int budget, float stepCap,
            float tMax, out float tHit)
        {
            tHit = 0f;
            float t = tStart;
            float f = fStart;
            float prevT = t;
            float prevF = f;
            for (int i = 0; i < budget; i++)
            {
                float step = math.min(stepCap,
                    math.max(SeaSdfMinStep + SeaSdfMinStepRel * t, math.abs(f) * SeaSdfStepScale));
                float dtPrev = t - prevT;
                bool toward = isInside ? (f > prevF) : (f < prevF);
                if (dtPrev > 1e-6f && math.abs(f) > SeaSdfAccelClear && toward)
                {
                    float m = (f - prevF) / dtPrev;
                    float dRoot = -f / m;
                    step = math.max(step, math.min(SeaSdfSecantGamma * dRoot, SeaSdfSecMaxStep));
                }

                float tNew = math.min(t + step, tBound);
                if (!(tNew > t)) return false;
                float fNew = OceanFieldAt(origin, dir, tNew, s0, seaTime);
                bool crossed = isInside ? (fNew >= 0f) : (fNew <= 0f);
                if (crossed)
                {
                    float aT = t;
                    float aF = f;
                    float bT = tNew;
                    float bF = fNew;
                    // A wide accelerated step may contain several crossings. Scan it at
                    // 0.02 m so RefineOceanHit sees only the first sub-bracket.
                    if (tNew - t > SeaSdfIsolateDt)
                    {
                        float pT = t;
                        float pF = f;
                        int n = (int)math.ceil((tNew - t) / SeaSdfIsolateDt);
                        for (int k = 1; k <= n; k++)
                        {
                            float qT = math.min(t + k * SeaSdfIsolateDt, tNew);
                            float qF = OceanFieldAt(origin, dir, qT, s0, seaTime);
                            bool qCross = isInside ? (qF >= 0f) : (qF <= 0f);
                            if (qCross)
                            {
                                aT = pT;
                                aF = pF;
                                bT = qT;
                                bF = qF;
                                break;
                            }
                            pT = qT;
                            pF = qF;
                        }
                    }
                    return RefineOceanHit(origin, dir, s0, seaTime, aT, aF, bT, bF, tMax,
                        out tHit);
                }
                if (tNew >= tBound - 1e-9f) return false;
                prevT = t;
                prevF = f;
                t = tNew;
                f = fNew;
            }
            return false;
        }

        /// <summary>
        /// First exit from an underwater camera (inside a wave crest). Bounds the search
        /// by the top of the global crest envelope when climbing and by a floor below the
        /// global trough when descending; rays that stay underwater return false and are
        /// shaded as a water volume by Execute.
        /// </summary>
        private bool TraceOceanFromInside(float3 origin, float3 dir, float s0, float seaTime,
            float tMax, out float tHit)
        {
            tHit = 0f;
            float f = OceanFieldAt(origin, dir, 0f, s0, seaTime);
            if (f >= 0f) return false;
            float tBound;
            if (dir.y > 1e-5f)
            {
                tBound = math.min(tMax, (oceanHeightMax - s0) / dir.y);
            }
            else if (dir.y < -1e-12f)
            {
                float floorY = oceanHeightMin - 0.05f;
                if (s0 <= floorY) return false;
                tBound = math.min(tMax, (s0 - floorY) / -dir.y);
            }
            else
            {
                if (s0 <= oceanHeightMin - 0.05f) return false;
                tBound = tMax;
            }
            if (!(tBound > 0f)) return false;
            return MarchOceanFirstCrossing(origin, dir, s0, seaTime, 0f, f, tBound, true,
                SeaSdfBudgetInside, SeaSdfStepCapUp, tMax, out tHit);
        }

        /// <summary>
        /// First hit from air for level and upward rays (a crest can tower above the eye).
        /// When the camera starts above the global height bound, no upward hit is possible.
        /// </summary>
        private bool TraceOceanFromAir(float3 origin, float3 dir, float s0, float seaTime,
            float tMax, out float tHit)
        {
            tHit = 0f;
            float f = OceanFieldAt(origin, dir, 0f, s0, seaTime);
            if (f <= SeaHitTolAbs) { tHit = 0f; return true; }
            float tBound = tMax;
            if (dir.y > 1e-5f)
            {
                float tAbove = (oceanHeightMax - s0) / dir.y;
                if (!(tAbove > 0f)) return false;
                tBound = math.min(tMax, tAbove);
            }
            return MarchOceanFirstCrossing(origin, dir, s0, seaTime, 0f, f, tBound, false,
                SeaSdfBudgetUp, SeaSdfStepCapUp, tMax, out tHit);
        }

        /// <summary>
        /// Signed-heightfield first-crossing trace. From air, the amplitude slab seeds the
        /// march at the upper height bound (skipping empty air); from water it traces the
        /// first exit. First crossing is isolated and refined; a bounded march that runs
        /// out of budget returns miss rather than a later root. Convergence:
        /// |F| &lt;= 0.002 + 2e-4 t. No camera-below-surface rejection.
        /// </summary>
        private bool TraceOcean(float3 origin, float3 dir, float seaTime, float tMax, out float tHit)
        {
            tHit = 0f;
            float s0 = origin.y - oceanLevel;
            float f0 = OceanFieldAt(origin, dir, 0f, s0, seaTime);
            if (f0 < 0f)
                return TraceOceanFromInside(origin, dir, s0, seaTime, tMax, out tHit);
            if (dir.y >= -1e-5f)
            {
                // An upward/level ray can hit a crest only if the eye is not above the
                // global height bound. Otherwise this is the fast no-hit case.
                if (s0 > oceanHeightMax + 0.001f) return false;
                return TraceOceanFromAir(origin, dir, s0, seaTime, tMax, out tHit);
            }
            float invDown = 1f / -dir.y;
            float ta = math.max(0f, (s0 - oceanHeightMax) * invDown);
            float tb = math.min(tMax, (s0 - oceanHeightMin) * invDown);
            if (tb <= ta) return false;

            float fa = OceanFieldAt(origin, dir, ta, s0, seaTime);
            if (fa < 0f)
            {
                return TraceOceanFromInside(origin, dir, s0, seaTime, tMax, out tHit);
            }
            return MarchOceanFirstCrossing(origin, dir, s0, seaTime, ta, fa, tb, false,
                SeaSdfBudgetDown, 1e30f, tMax, out tHit);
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
        // Underwater and inside-a-crest shading.
        // A camera below the LOCAL heightfield (not merely below oceanLevel) is inside
        // water. Surface hits are approached from below: Snell's window (n=1.333),
        // critical-angle TIR, and Beer-Lambert absorption on the path. Rays that never
        // cross the surface are shaded as a water volume over the pre-water snapshot.
        // ----------------------------------------------------------------------------

        /// <summary>Deep-water in-scatter term from the shared water helpers.</summary>
        private float3 UnderwaterDeepColor(out float3 extinction, out float3 lightTerm)
        {
            SDFWorldDTO world = worldData[0];
            float3 sunDir = math.normalize(world.mainLightDir + new float3(1e-6f, 1e-6f, 1e-6f));
            // Clear-sky LUT: clouds are not part of the in-water light term (SkyDetail skips
            // cloud compositing on underwater pixels and clouds below the sea must not show).
            float3 skyUp = SampleOceanClearSkyView(new float3(0f, 1f, 0f));
            lightTerm = OceanGenera.OceanWaterLightTerm(world.sunColor.rgb,
                world.sunIntensity, sunDir, skyUp);
            extinction = OceanGenera.OceanWaterExtinction(oceanWaterAbsorption,
                oceanWaterScattering);
            // The deep colour was calibrated for the surface seen from ABOVE;
            // from inside the medium the same hue needs more in-scatter to read as water
            // rather than black. 3x preserves the hue and lifts the volume into view.
            return oceanWaterDeepColor.rgb * lightTerm * 3.0f;
        }

        /// <summary>
        /// Shade the underside of the surface seen from inside a crest. Incident ray is
        /// camera→surface (upward); normal is the heightfield normal (up). Snell window:
        /// sin(theta_t)=1.333 sin(theta_i), critical angle 48.6° -> TIR (deep colour).
        /// Inside the window the transmitted sky is mixed by the exact unpolarised Fresnel
        /// reflectance; the path from camera to surface uses the shared water extinction.
        /// </summary>
        private float3 ShadeUnderwaterSurface(float3 rayDir, float3 normal, float tHit,
            bool geometryBehind, float3 geometryColor)
        {
            float3 extinction;
            float3 lightTerm;
            float3 deep = UnderwaterDeepColor(out extinction, out lightTerm);
            float cosI = math.saturate(math.dot(rayDir, normal));
            float eta = 1.333f;
            float sinT2 = eta * eta * (1f - cosI * cosI);
            float3 underColor = deep;
            if (sinT2 < 1f)
            {
                float cosT = math.sqrt(math.saturate(1f - sinT2));
                float rs = (eta * cosI - cosT) / math.max(eta * cosI + cosT, 1e-5f);
                float rp = (cosI - eta * cosT) / math.max(cosI + eta * cosT, 1e-5f);
                float f = math.saturate(0.5f * (rs * rs + rp * rp));
                float3 tdir = math.normalize(eta * rayDir + (cosT - eta * cosI) * normal);
                // The Snell window transmits the clear sky: clouds are outside the water
                // depth write (SkyDetail skips them on underwater pixels). When captured
                // SDF geometry sits above the surface behind this pixel, transmit that
                // geometry instead: the depth test above already established that the
                // surface is in front, so hiding it made objects above the horizon vanish
                // from below while their submerged parts remained visible.
                float3 through = geometryBehind
                    ? geometryColor
                    : SampleOceanClearSkyView(tdir);
                underColor = math.lerp(through, deep, f);
            }
            float pathM = math.min(tHit, oceanWaterMaxPathM);
            float3 tt = math.exp(-extinction * pathM);
            return deep * (1f - tt) + underColor * tt;
        }

        /// <summary>
        /// Underwater volume when no surface crossing is in front (e.g. looking down from
        /// inside a wave at the seabed, or looking along a trough): Beer-Lambert absorption
        /// of the pre-water scene plus deep in-scatter. The pre-water depth is the path.
        /// </summary>
        private float3 ShadeUnderwaterVolume(float preDist, bool preIsSky, float3 preColor)
        {
            float3 extinction;
            float3 lightTerm;
            float3 deep = UnderwaterDeepColor(out extinction, out lightTerm);
            float pathM = preIsSky ? oceanWaterMaxPathM
                : math.min(preDist, oceanWaterMaxPathM);
            float3 tt = math.exp(-extinction * math.max(pathM, 0f));
            return deep * (1f - tt) + preColor * tt;
        }

        /// <summary>Write an underwater-adopted pixel with the usual water G-buffer write.</summary>
        private void WriteUnderwaterPixel(int2 pixel, float3 water, float3 normal,
            float tHit, float depthSpan, float3 pos)
        {
            outputTexture[pixel] = new float4(water, 1f);
            depthNormals[pixel] = new float4(tHit / depthSpan, normal);
            materialBuffer[pixel] = new float4(SeaWaterRoughness, 0f, (float)UnderwaterFlag, 1f);
            reflectionTexture[pixel] = new float4(0f, 0f, 0f, 1f);
            refractionTexture[pixel] = new float4(0f, 0f, 0f, 1f);
            entityIdBuffer[pixel.x + pixel.y * (int)width] = new uint2(uint.MaxValue, uint.MaxValue);
            primaryPosition[pixel] = new float4(pos, 0f);
        }

        /// <summary>
        /// Writes the ocean-blended colour of a CTSS partial-coverage pixel. Only the colour
        /// target is replaced: the captured SDF depth, normals, material, secondary channels,
        /// entity id and primary position stay as the SDF pass wrote them so the CTSS edge
        /// and its terrain reflection/refraction survive. Underwater partial pixels set the
        /// underwater flag; sky-captured partial pixels set the partial-blended flag so
        /// SkyDetail keeps this colour rather than overwriting a zero captured normal as sky.
        /// </summary>
        private void WritePartialPixel(int2 pixel, float3 radiance, float4 preMat,
            int sdfFlags, bool underwater, bool keepSource)
        {
            outputTexture[pixel] = new float4(math.max(radiance, new float3(0f)), 1f);
            int flags = sdfFlags;
            if (underwater) flags |= UnderwaterFlag;
            if (keepSource) flags |= PartialBlendedFlag;
            if (underwater || keepSource)
                materialBuffer[pixel] = new float4(preMat.x, preMat.y,
                    (float)flags, preMat.w);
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
            float4 skySample = atmosphereSkyView.SampleLevel(SkyViewUv(direction), 0f);
            return skySample.rgb * (world.sunColor.rgb *
                (world.sunIntensity * world.atmosphereExposure * SeaSkyCalibration));
        }

        /// <summary>
        /// Clear-sky lookup with the same mapping and calibration as SampleOceanSkyView.
        /// Underwater shading uses this map so cloud radiance is never baked into the
        /// Snell window or the in-water light term: SkyDetail skips clouds on underwater
        /// pixels, and clouds below the sea datum must not appear through the water.
        /// </summary>
        private float3 SampleOceanClearSkyView(float3 direction)
        {
            SDFWorldDTO world = worldData[0];
            if (world.skyType != 3) return new float3(0f);
            float4 skySample = atmosphereClearSkyView.SampleLevel(SkyViewUv(direction), 0f);
            return skySample.rgb * (world.sunColor.rgb *
                (world.sunIntensity * world.atmosphereExposure * SeaSkyCalibration));
        }

        /// <summary>Equirectangular sky-view lookup coordinates for a world direction.</summary>
        private float2 SkyViewUv(float3 direction)
        {
            float3 dir = math.normalize(direction + new float3(1e-7f, 1e-7f, 1e-7f));
            float y = math.clamp(dir.y, -1f, 1f);
            float signY = y >= 0f ? 1f : -1f;
            float v = 0.5f - 0.5f * signY * math.sqrt(math.abs(y));
            float u = math.atan2(dir.x, dir.z) / 6.28318530718f + 0.5f;
            return new float2(u, v);
        }

        /// <summary>
        /// The exact pre-water procedural sky colour the SDF pass writes for a direction:
        /// the cloud-inclusive sky-view LUT times the shared calibration, plus the analytic
        /// sun disc. Used only to swap the sky share of a CTSS partial-coverage pixel for
        /// water, so it must match the SDF sky sample (including the disc) rather than the
        /// disc-free reflection lookup above.
        /// </summary>
        private float3 SkyBase(float3 direction)
        {
            SDFWorldDTO world = worldData[0];
            if (world.skyType != 3) return new float3(0f);
            float3 dir = math.normalize(direction + new float3(1e-7f, 1e-7f, 1e-7f));
            float3 sunDir = math.normalize(world.mainLightDir + new float3(1e-6f, 1e-6f, 1e-6f));
            float4 skySample = atmosphereSkyView.SampleLevel(SkyViewUv(dir), 0f);
            float3 sky = skySample.rgb * (world.sunColor.rgb *
                (world.sunIntensity * world.atmosphereExposure * SeaSkyCalibration));
            float disc = AtmosphereMath.LimbDarkenedSun(dir, sunDir,
                world.sunDiscSize, world.sunFalloff);
            if (disc > 0f)
                sky += world.sunColor.rgb *
                    (world.sunIntensity * world.atmosphereExposure * 25f * disc * skySample.a);
            return sky;
        }

        /// <summary>
        /// Schlick Fresnel for water: F0 + (1 - F0)(1 - cos)^5, capped at SeaFresnelCap so
        /// grazing facets keep their body rather than becoming full sky mirrors (the
        /// Seascape look cap).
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
            // Wind roughness: optional Cox-Munk slope variance as an alpha^2 add. The
            // branch is skipped at 0 so the default GGX arithmetic is exact.
            if (oceanWindRoughness > 0f)
            {
                float windVar = math.max(oceanSeaStateSlopeVariance - 0.003f, 0f);
                float su2 = 0.003f + 0.375f * windVar;
                float sc2 = 0.625f * windVar;
                alpha = math.clamp(math.sqrt(alpha * alpha +
                    oceanWindRoughness * (su2 + sc2)), 0.02f, 0.6f);
            }
            float a2 = alpha * alpha;
            float dn = noH * noH * (a2 - 1f) + 1f;
            float d = a2 / (3.14159265f * dn * dn);
            float vis = 0.5f / (noL * math.sqrt(noV * noV * (1f - a2) + a2)
                              + noV * math.sqrt(noL * noL * (1f - a2) + a2) + 1e-5f);
            float f = FresnelWater(math.saturate(math.dot(viewDir, hv)));
            return sunRadiance * (d * vis * f * noL * strength);
        }

        /// <summary>True when a scalar is finite (NaN and infinity compare false).</summary>
        private bool GlitterFinite(float value)
        {
            return math.abs(value) < 1e30f;
        }

        /// <summary>True when all three components are finite.</summary>
        private bool GlitterFinite3(float3 value)
        {
            return GlitterFinite(value.x) && GlitterFinite(value.y) && GlitterFinite(value.z);
        }

        /// <summary>Cox-Munk slope PDF lobe: exp(-q/2)/(2*pi*sqrt(su2*sc2)), q &gt; 40 = 0.</summary>
        private float GlitterLobe(float su, float sc, float su2, float sc2)
        {
            float q = su * su / su2 + sc * sc / sc2;
            if (!(q <= 40f)) return 0f;
            return math.exp(-0.5f * q) / (2f * 3.14159265f * math.sqrt(su2 * sc2));
        }

        /// <summary>
        /// Cox-Munk sun glitter on the Seascape lighting. The wind-aligned frame splits slope
        /// variance into upwind (0.375) and crosswind (0.625) parts from the sea-state slope
        /// variance plus the fixed 0.05 base. The single centre sample is the baseline: the
        /// Seascape has no unresolved-detail slope-variance output, so multiple Gaussian
        /// quadrature samples would repeat sample 0. Replaces the GGX lobe (never added to
        /// it); Fresnel uses the same .55 cap. sunDir points toward the sun, viewDir = -rayDir.
        /// Component-wise clamped to sunRadiance * oceanSunGlitterClamp and guarded against
        /// non-finite values.
        /// </summary>
        private float3 SunGlitterCoxMunk(float3 normal, float3 viewDir, float3 sunDir,
            float3 sunRadiance, float2 windDir2, float seaStateSlopeVariance, float clampRel)
        {
            float3 L = math.normalize(sunDir);
            float3 V = math.normalize(viewDir);
            if (!(L.y > 0.01f)) return new float3(0f);
            if (!(math.dot(normal, L) > 0f)) return new float3(0f);

            float3 H = math.normalize(L + V);
            float Hn = math.dot(normal, H);
            if (!(Hn > 1e-3f)) return new float3(0f);

            float seaVar = seaStateSlopeVariance;
            if (!(seaVar >= 0f) || !(seaVar < 1e30f)) seaVar = 0f;
            // No unresolved-detail variance source on the rebuilt field yet; detail is
            // already in the resolved normal. Keep the field's variance contribution at 0.
            float detailVar = 0f;
            float windVar = math.max(seaVar - 0.003f, 0f);
            float su2 = 0.003f + 0.375f * windVar + detailVar + 0.5f * 0.05f * 0.05f;
            float sc2 = 0.625f * windVar + detailVar + 0.5f * 0.05f * 0.05f;
            su2 = math.max(su2, 1e-4f);
            sc2 = math.max(sc2, 1e-4f);

            float3 windDir = new float3(windDir2.x, 0f, windDir2.y);
            float3 Tw = windDir - normal * math.dot(windDir, normal) + new float3(1e-5f, 0f, 0f);
            Tw = math.normalize(Tw);
            float3 Bw = math.cross(normal, Tw);
            float su = math.dot(H, Tw) / Hn;
            float sc = math.dot(H, Bw) / Hn;

            float cosV = math.max(math.dot(normal, V), 0.02f);
            float aG = math.sqrt(su2 + sc2);
            float aG2 = aG * aG;
            float G1V = 2f * cosV / (cosV + math.sqrt(aG2 + (1f - aG2) * cosV * cosV));
            float cosL = math.max(math.dot(normal, L), 0f);
            float G1L = 2f * cosL / (cosL + math.sqrt(aG2 + (1f - aG2) * cosL * cosL));
            float fres = FresnelWater(math.saturate(math.dot(V, H)));
            float3 E = sunRadiance;

            float p = GlitterLobe(su, sc, su2, sc2);
            float3 spec = E * fres * (G1V * G1L) * p / (4f * cosV * Hn * Hn * Hn * Hn);
            if (!GlitterFinite3(spec)) return new float3(0f);
            float3 capped = math.min(spec, E * clampRel);
            if (!GlitterFinite3(capped)) return new float3(0f);
            return capped;
        }

        // ----------------------------------------------------------------------------
        // Kernel.
        // ----------------------------------------------------------------------------

        /// <summary>
        /// Surface kernel: reconstruct the jittered ray, trace, depth-test, shade and write
        /// the G-buffer data. Debug views (oceanDebug != 0) are written for adopted pixels
        /// only; skipped pixels are left exactly as the SDF pass left them.
        /// </summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            // Same parity mapping as SDFShader3D.ResolvePixel; other parity keeps last frame's writes.
            int2 localPixel = new int2((int)id.x, (int)id.y);
            int2 pixel;
            if (enableCheckerboard == 1)
            {
                int framePass = oceanFrameIndex & 1;
                pixel = new int2(localPixel.x * 2 + (framePass ^ (localPixel.y & 1)), localPixel.y);
            }
            else pixel = localPixel;
            if (pixel.x >= (int)width || pixel.y >= (int)height) return;

            float4 pre = oceanDepthBeforeTex[pixel];
            float4 preMat = oceanMaterialBeforeTex[pixel];
            // materialBuffer.z packs the SDF flags in bits 0..3, the ocean underwater flag
            // in bit 4 and the CTSS sky fraction in bits 8..23. A partial-coverage pixel is
            // the 2x2 average of the captured surface and the other samples: only its sky
            // share can be ocean background, so a partial pixel with no sky samples is left
            // to the SDF pass untouched. Debug views skip partial pixels.
            int sdfFlags = (int)preMat.z;
            float skyFrac = (float)((sdfFlags >> SkyFractionShift) & SkyFractionMask) / 65535f;
            bool partial = preMat.w < 0.999f;
            if (partial && (skyFrac <= 0f || oceanDebug != 0)) return;
            bool preIsSky = math.dot(pre.gba, pre.gba) <= 0.01f;
            // Partial pixels are blended as sky pixels: the water replaces the sky share of
            // the pixel, so the depth sentinels, the horizon sky match and the waterline
            // rule all use the sky conventions.
            bool shadeAsSky = preIsSky || partial;

            SDFWorldDTO world = worldData[0];
            float depthSpan = math.max(world.farPlane - world.nearPlane, 1e-4f);
            float preDist = pre.r * depthSpan;

            float2 uv = ((new float2(pixel.x + 0.5f, pixel.y + 0.5f) + jitter)
                / new float2(width, height)) * 2f - 1f;
            float3 rayDir = ShaderMath.GetCameraRayDirNew(aspect, uv, world.camScreenDist,
                world.camForward, world.camRight, world.camUp);
            float3 origin = world.cameraOrigin;
            float3 skyBase = partial ? SkyBase(rayDir) : new float3(0f);

            // Phase transport in metres: the original Seascape speed 0.8 at k0 = 0.16.
            float seaTime = oceanTime * (0.8f * 0.16f / math.max(oceanSeaK0, 1e-4f));
            float tMax = math.min(world.farPlane, SeaMaxTraceDistance);

            // A camera below the LOCAL heightfield is inside water (a wave crest can be
            // above oceanLevel). That is detected here; it is not just a sea-datum test.
            // Use exactly the same criterion as TraceOcean (f0 < 0): a 0.01 m deadband
            // here left cameras a few millimetres under a crest on the above-water path,
            // where looking down exposed the captured SDF background instead of water.
            float cameraH = OceanHeight(origin.xz, oceanSimAnchorXZ, seaTime);
            bool cameraUnderwater = oceanDebug == 0 && origin.y < oceanLevel + cameraH;

            float tHit;
            bool hit = TraceOcean(origin, rayDir, seaTime, tMax, out tHit);
            if (!hit)
            {
                if (!cameraUnderwater)
                {
                    // Above the water horizon a sky-captured partial pixel still carries its
                    // terrain share. Mark it so SkyDetail keeps the SDF blend instead of
                    // overwriting it with sky; a captured-geometry pixel stays as written.
                    if (partial && preIsSky)
                        WritePartialPixel(pixel, oceanColorBeforeTex[pixel].rgb, preMat, sdfFlags, false, true);
                    return;
                }
                if (partial)
                {
                    // Underwater no-surface ray: the captured-geometry share is absorbed at
                    // the SDF hit distance and the sky share becomes the deep water volume.
                    float3 terrainBase = ShadeUnderwaterVolume(preDist, false,
                        oceanColorBeforeTex[pixel].rgb);
                    float3 skyAtTerrain = ShadeUnderwaterVolume(preDist, false, skyBase);
                    float3 skyWater = ShadeUnderwaterVolume(0f, true,
                        SampleOceanClearSkyView(rayDir));
                    WritePartialPixel(pixel,
                        terrainBase + skyFrac * (skyWater - skyAtTerrain), preMat, sdfFlags, true, false);
                    return;
                }
                // Looking down / sideways from inside water with no surface exit in front:
                // absorb the pre-water scene as a water volume. A sky pixel's snapshot is
                // the cloud-inclusive SDF sky, so use the clear-sky LUT for it: clouds are
                // skipped on underwater pixels and must not be baked into the volume.
                float3 backdrop = preIsSky
                    ? SampleOceanClearSkyView(rayDir)
                    : oceanColorBeforeTex[pixel].rgb;
                float3 volume = ShadeUnderwaterVolume(preDist, preIsSky, backdrop);
                // A no-surface underwater ray must still be marked as geometry; otherwise
                // SkyDetail treats the original sky pixel as sky and overwrites the volume.
                float3 volNormal = preIsSky ? new float3(0f, 1f, 0f) : pre.gba;
                float volDist = preIsSky ? tMax : preDist;
                float3 volPos = origin + rayDir * math.min(volDist, tMax);
                WriteUnderwaterPixel(pixel, volume, volNormal, volDist, depthSpan, volPos);
                return;
            }

            // Depth test against the pre-water snapshot. Sky always adopts; shore geometry
            // only when enabled and the water is in front (same bias as the depth test).
            if (!shadeAsSky)
            {
                if (oceanShoreDepth != 1) return;
                if (!(tHit < preDist - math.max(0.01f, tHit * 1e-4f)))
                {
                    if (!cameraUnderwater) return;
                    // From below, this SDF geometry is in front of the surface exit and is
                    // therefore submerged. Returning would leave its raw SDF colour (the
                    // bright band at the waterline); apply the same underwater volume as the
                    // no-surface branch so the depth rule and the water medium agree.
                    float3 submerged = ShadeUnderwaterVolume(preDist, false,
                        oceanColorBeforeTex[pixel].rgb);
                    float3 submergedPos = origin + rayDir * math.min(preDist, tMax);
                    WriteUnderwaterPixel(pixel, submerged, pre.gba, preDist, depthSpan, submergedPos);
                    return;
                }
            }

            // Shallow tint and the soft waterline are shoreline effects for terrain.
            // Measuring a water column to a submerged SDF primitive gave the giant teal
            // silhouette and red waterline band when a large cube straddled the surface.
            // Gate only those two terrain-look features by the pre-water object type (terrain
            // is SDF type 9); the depth test above is unchanged for every surface and every
            // camera side.
            uint preObjectIndex = entityIdBuffer[pixel.x + pixel.y * (int)width].x;
            bool preIsTerrain = preObjectIndex != uint.MaxValue &&
                (int)preObjectIndex < sdfObjects.Length &&
                sdfObjects[(int)preObjectIndex].type == 9;
            float shoreLook = preIsTerrain ? 1f : 0f;

            float2 q = new float2(origin.x + rayDir.x * tHit, origin.z + rayDir.z * tHit);
            float2 qSim = SimAnchoredXZ(origin, rayDir, tHit);
            float h = OceanHeight(q, qSim, seaTime);
            float3 pos = new float3(q.x, oceanLevel + h, q.y);

            float4 simSample = SampleSimField(qSim);
            float pixelAngle = 2f * world.camScreenDist / math.max(height, 1f);
            // Pixel footprint on the surface in metres; grazing rays see a longer patch.
            float footprintM = tHit * pixelAngle / math.max(0.15f, math.abs(rayDir.y));
            float2 slopeAtHit;
            float3 normal = OceanNormal(q, seaTime, tHit, pixelAngle, footprintM,
                simSample.yz, out slopeAtHit);

            if (cameraUnderwater)
            {
                if (partial)
                {
                    // Underwater surface exit: the sky share sees the Snell-window surface
                    // and the captured-geometry share is absorbed at the SDF hit distance.
                    float3 terrainBase = ShadeUnderwaterVolume(preDist, false,
                        oceanColorBeforeTex[pixel].rgb);
                    float3 skyAtTerrain = ShadeUnderwaterVolume(preDist, false, skyBase);
                    float3 belowSky = ShadeUnderwaterSurface(rayDir, normal, tHit, false,
                        new float3(0f));
                    WritePartialPixel(pixel,
                        terrainBase + skyFrac * (belowSky - skyAtTerrain), preMat, sdfFlags, true, false);
                    return;
                }
                // Seen from inside a crest: Snell window / critical-angle TIR / path
                // absorption only. No above-water Fresnel sky mirror, foam, or horizon mix.
                // If captured geometry is behind the surface (it is above the waterline),
                // transmit it through the window rather than replacing it with sky.
                float3 below = ShadeUnderwaterSurface(rayDir, normal, tHit, !preIsSky,
                    oceanColorBeforeTex[pixel].rgb);
                WriteUnderwaterPixel(pixel, below, normal, tHit, depthSpan, pos);
                return;
            }

            float3 viewDir = -rayDir;
            float cosV = math.saturate(math.dot(normal, viewDir));
            float fresnel = FresnelWater(cosV);

            float3 sunDir = math.normalize(world.mainLightDir + new float3(1e-6f, 1e-6f, 1e-6f));
            float3 sunRadiance = world.sunColor.rgb * world.sunIntensity;
            float3 skyUp = SampleOceanSkyView(new float3(0f, 1f, 0f));

            float3 reflectionDir = ReflectionDirection(rayDir, normal);
            float3 skyReflection = SampleOceanSkyView(reflectionDir);

            // Water depth: ray path and vertical column from the pre-water snapshot. These
            // are the rebuilt formulas unchanged; moving the pure reads above the body lets
            // the optional Beer-Lambert branch use the ray-path depth without a second
            // derivation. Sky pixels keep the sentinel path/column (400 m / 100 m).
            float depthRay = 400f;
            float depthColumn = 100f;
            if (!shadeAsSky)
            {
                depthRay = math.clamp(preDist - tHit, 0f, 400f);
                // Vertical water column between the surface hit and the captured
                // pre-water geometry. Using abs keeps the estimate meaningful for
                // upward rays too: a crest above the eye can sit in front of terrain
                // behind it, and saturate(-rayDir.y) used to collapse this to zero,
                // which made the soft waterline below replace the whole crest with
                // the pre-water SDF colour.
                depthColumn = math.min(depthRay * math.abs(rayDir.y), 100f);
            }

            float seaAmp = math.max(oceanSeaAmp0, 1e-3f);
            float3 seaBase = new float3(0f, 0.09f, 0.18f);
            float3 seaWater = new float3(0.48f, 0.54f, 0.36f);

            // Body: the settings deep colour plus a Seascape teal base lift so the deep water
            // is neither black nor a plain sky mirror, then the Seascape wrap-lit crest glow
            // and crest tint, recalibrated for linear HDR (no pow(.65) post).
            float3 body = oceanDeepColor.rgb + seaBase * 0.50f;
            if (oceanWaterOptics > 0f)
            {
                // Beer-Lambert body: extinction c = a + b, transmittance exp(-c*path), body
                // (1-T)*deep*light + T*bottom, with the ray-path depth capped by
                // oceanWaterMaxPathM. The Seascape crest, wrap and SSS terms stay additive
                // after this body.
                float3 extinction = OceanGenera.OceanWaterExtinction(
                    oceanWaterAbsorption, oceanWaterScattering);
                float3 lightTerm = OceanGenera.OceanWaterLightTerm(world.sunColor.rgb,
                    world.sunIntensity, sunDir, skyUp);
                float3 bottom = oceanShallowColor.rgb * oceanShallowTint;
                float pathM = math.min(depthRay, oceanWaterMaxPathM);
                body = OceanGenera.OceanWaterBody(extinction, oceanWaterDeepColor.rgb,
                    lightTerm, bottom, pathM);
            }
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
                float sssCrest = math.saturate((h - oceanSssCrestStartM) /
                    math.max(oceanSssCrestSpanM, 0.01f));
                float towardSun = math.saturate(math.dot(rayDir, sunDir));
                float sssView = math.pow(towardSun, math.max(oceanSssViewPower, 0.01f));
                float sssBack = math.saturate(-math.dot(normal, sunDir));
                // oceanSssThicknessM is a neutral-reference thickness proxy: at the default
                // .8 m the factor is exactly 1; thicker crests attenuate the term, thinner
                // crests transmit more.
                float sssThin = 1f - 0.75f * sssCrest;
                float sssThickness = math.exp(-(oceanSssThicknessM - 0.80f) * sssThin * 0.5f);
                float sssWeight = sssCrest * sssView * sssBack * oceanSss * oceanSssGain * sssThickness;
                body += seaWater * sunRadiance * (0.02f * sssWeight);
            }

            // Shallow tint: exponential in the vertical water column, only when geometry is
            // behind the water (a sky pixel has no bottom and stays deep).
            float shallowK = 0f;
            if (oceanShoreDepth == 1)
            {
                float shallow = math.exp(-depthColumn / math.max(oceanShallowDepthM, 0.01f));
                shallowK = math.saturate(shallow * oceanShallowTint) * shoreLook;
                // The Beer-Lambert body replaces the shallow tint; keep shallowK for
                // the Fresnel/foam damping below either way.
                if (oceanWaterOptics <= 0f) body = math.lerp(body, oceanShallowColor.rgb, shallowK);
            }
            // Shallow water should read as water, not a white sky sheet: damp the grazing
            // reflection (and below, the crest foam) by the same shallow-column weight.
            if (shallowK > 0f) fresnel *= 1f - 0.55f * shallowK;

            float3 water;
            if (oceanReflectionEnabled == 1)
                water = math.lerp(body, skyReflection * oceanReflectionGain, fresnel);
            else
                water = body;
            float3 sunTerm;
            if (oceanSunGlitterEnabled == 1 && oceanSunGlitterStrength > 0f)
            {
                // Replace (never add to) the GGX lobe. Enabling with strength 0 keeps the
                // GGX fallback.
                sunTerm = SunGlitterCoxMunk(normal, viewDir, sunDir, sunRadiance,
                    oceanGlitterWindDir, oceanSeaStateSlopeVariance, oceanSunGlitterClamp) *
                    oceanSunGlitterStrength;
            }
            else
            {
                sunTerm = SunHighlight(normal, viewDir, sunDir, sunRadiance, tHit,
                    oceanSunHighlightStrength);
            }
            water += sunTerm;

            // Modest crest foam: crest height gate x detail-slope gate x world-anchored noise
            // breakup, plus the simulation's foam proxy when the residual layer is active.
            float foamAmount = 0f;
            if (oceanFoam > 0f)
            {
                float slopeLen = math.length(slopeAtHit);
                float crestFoam = math.saturate((h - oceanFoamCrestStart * seaAmp) /
                    math.max(oceanFoamCrestSpan * seaAmp, 1e-3f));
                float slopeSpanFoam = math.max(oceanFoamSlopeFull - oceanFoamSlopeStart, 0.01f);
                float slopeFoam = math.saturate((slopeLen - oceanFoamSlopeStart) / slopeSpanFoam);
                // Both scale fields normalize the one world-anchored breakup noise around the
                // defaults (35 m / 3.5 relative); the detailStrength == .9 branch reproduces
                // the 0.55 + 0.45 * noise mask.
                float patchScaleK = 35f / math.max(oceanFoamPatchScaleM, 5f);
                float detailScaleK = 3.5f / math.max(oceanFoamDetailScaleM, 0.5f);
                float2 foamQ = q * (0.35f * patchScaleK * detailScaleK) + SeedOffset();
                float foamNoise = ValueNoise(foamQ);
                float detail01 = 0.5f + 0.5f * foamNoise;
                float breakup;
                if (oceanFoamDetailStrength == 0.9f) breakup = 0.55f + 0.45f * foamNoise;
                else breakup = 1f - oceanFoamDetailStrength * (1f - detail01);
                float foamMask = crestFoam * crestFoam * slopeFoam * breakup;
                // Optional core threshold; default 0 keeps the baseline mask.
                if (oceanFoamThreshold > 0f)
                    foamMask *= math.smoothstep(oceanFoamThreshold,
                        oceanFoamThreshold + oceanFoamSoftness, foamMask);
                if (oceanSimEnabled == 1)
                    foamMask = math.max(foamMask,
                        simSample.w * 0.20f * math.saturate(0.25f + 0.75f * crestFoam));
                // Coverage anchor (or explicit oceanFoamCoverage override): the patch-scale
                // noise gates the complete foam mask, including the sim foam proxy. -1 = no
                // coverage source (default manual mode) = baseline mask.
                if (oceanFoamCoverageGate >= 0f)
                {
                    float patch01 = 0.5f + 0.5f * ValueNoise(
                        q / math.max(oceanFoamPatchScaleM, 5f) + SeedOffset() * 1.7f);
                    float coverGate = math.saturate(oceanFoamCoverageGate * 64f);
                    float coverageMask = 0f;
                    if (coverGate > 0f)
                        coverageMask = math.smoothstep(1f - coverGate, 1f, patch01);
                    foamMask *= coverageMask;
                }
                foamAmount = math.saturate(foamMask * oceanFoam * 0.55f);
                // State replaces the stateless mask inside the world-anchored domain (no add or
                // double-count).
                // State r is in foamAmount units; the 15% domain edge fades back to stateless.
                if (oceanFoamStateValid == 1)
                {
                    float2 fuv = (q - new float2(oceanFoamOriginX, oceanFoamOriginZ)) /
                        math.max(oceanFoamDomainM, 1f);
                    float edge = math.min(math.min(fuv.x, 1f - fuv.x),
                        math.min(fuv.y, 1f - fuv.y));
                    float edgeFade = math.smoothstep(0f, 0.15f, edge);
                    float4 foamState = oceanFoamState.SampleLevel(math.saturate(fuv), 0f);
                    foamAmount = math.lerp(foamAmount, math.saturate(foamState.r), edgeFade);
                }
                foamAmount *= 1f - 0.6f * shallowK;
            }
            if (foamAmount > 0f)
            {
                float foamNdl = math.saturate(math.dot(normal, sunDir));
                float3 foamLight = sunRadiance * (0.18f * foamNdl) + skyUp * 0.25f;
                float3 foamColor = new float3(0.68f, 0.74f, 0.74f) * foamLight;
                water = math.lerp(water, foamColor, foamAmount);
            }

            // Horizon softening: the 0.025 rad band below the horizon is only for the distant
            // horizon seam, never for near crests. Gating it by distance (full blend within
            // 25% of the start..end span) and ignoring upward rays keeps a 3D crest above the
            // eye intact while still fading the far water into the sky. A sky pixel matches
            // the pre-water sky colour (a partial pixel matches its sky share); geometry
            // pixels match the sky LUT at the flattened direction.
            if (oceanHorizonBlend > 0f)
            {
                float spanM = math.max(oceanHorizonBlendEndM - oceanHorizonBlendStartM, 1f);
                float distT = math.saturate((tHit - oceanHorizonBlendStartM) / spanM);
                distT = distT * distT;
                float farGate = math.saturate((tHit - oceanHorizonBlendStartM) /
                    math.max(spanM * 0.25f, 1f));
                float angX = math.saturate(1f + rayDir.y / SeaHorizonAngle);
                float angT = rayDir.y < 0f ? angX * angX * (3f - 2f * angX) : 0f;
                float hb = math.saturate(math.max(distT, angT * farGate) * oceanHorizonBlend);
                if (hb > 0f)
                {
                    if (shadeAsSky)
                    {
                        // Full sky pixels match the pre-water sky. A partial pixel's snapshot
                        // is a terrain/sky average, so match the actual sky sample instead.
                        float3 skyMatch = partial ? skyBase : oceanColorBeforeTex[pixel].rgb;
                        water = math.lerp(water, skyMatch, hb);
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
            // Only for downward rays: an upward/level hit is the wave surface in front of the
            // captured geometry, not a shoreline seen through a shallow column of water. For
            // those pixels the depth test above already decided that the water is in front;
            // applying the shallow-column fade here hid every crest above the horizon that
            // overlapped terrain or an object.
            if (oceanShoreDepth == 1 && !preIsSky && !partial && rayDir.y < 0f)
            {
                // Bound the fade's reach at grazing angles (SeaShoreFadeMinSlope): the raw
                // column collapses toward the eye-level horizon, which used to fade a dark
                // horizontal band of open water into the distant terrain colour.
                float shoreColumn = depthRay * math.max(-rayDir.y, SeaShoreFadeMinSlope);
                float fade = math.smoothstep(0f, 1f, shoreColumn / math.max(oceanShoreFadeM, 1e-3f));
                // Only terrain keeps the soft waterline blend; SDF primitives are occluded
                // cleanly by the surface.
                fade = math.lerp(1f, fade, shoreLook);
                water = math.lerp(oceanColorBeforeTex[pixel].rgb, water, fade);
            }

            if (partial)
            {
                // Above water only the sky share turns into water; the captured geometry
                // share stays the SDF base shading and keeps its secondary channels.
                float3 blended = oceanColorBeforeTex[pixel].rgb + skyFrac * (water - skyBase);
                // A sky-captured G-buffer has a zero normal, so SkyDetail would otherwise treat
                // the pixel as sky; mark it so the blended colour is kept unchanged.
                WritePartialPixel(pixel, blended, preMat, sdfFlags, false, preIsSky);
                return;
            }

            // Debug views replace the radiance only; the G-buffer data is still written for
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
