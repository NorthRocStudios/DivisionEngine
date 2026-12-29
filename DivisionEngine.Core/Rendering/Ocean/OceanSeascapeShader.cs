//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// World-space spectral ocean surface pass (host name retained from the original
// Seascape integration; the wave field is now GPU FFT only).
//
// Wave field: OceanSpectrumFftShader generates world-space FFT cascades on the GPU
// (c0-c2 geometric height/displacement/Jacobian/fold, c3-c5 normal-only micro detail)
// sampled with direct periodic reads + per-cascade tile phases. The surface pass
// ray-marches a signed heightfield, solves displacement at the hit, shades with
// sky-LUT Fresnel/reflections, GGX or Cox-Munk sun glitter, crest SSS, fold foam,
// shallow tint/waterline and a narrow horizon blend, and writes the SDF G-buffer.
//
// Architecture
// ------------
// One thread per pixel, full-screen 8x8 compute, dispatched after the SDF G-buffer
// block and before SkyDetail. Under checkerboard it covers the same active parity as
// the SDF pass: (width+1)/2 columns mapped through ResolvePixel's parity formula.
// The sea is an implicit heightfield in world metres:
//
//     F(p, t) = p.y - oceanLevel - H(p.xz, t)
//     H(q, t) = c0..c2 FFT heights (displacement-mapped) + FLIP feedback eta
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
//   4. solves the two-iteration c0..c2 displacement map at the hit and shades with FFT
//      normals (c0..c5), fold foam, shallow depth attenuation and the FLIP feedback;
//   5. shades with Schlick F0 = 0.0204, the cloud-inclusive engine sky-view LUT (or the
//      screen-space reflection of terrain/objects traced against the pre-water snapshot),
//      a crest-tinted body, a distance-widened GGX sun highlight or Cox-Munk glitter,
//      optional crest SSS, foam, shallow tint, a soft waterline and a narrow
//      (0.02 rad) horizon blend; direct sun is attenuated by the cloud-shadow map and
//      trough/lee AO darkens body + sky reflection (2D wave shadows were removed 2026-12-29);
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
// Attribution: the retained shading calibration (Fresnel cap, deep/crest tint
// constants) and value-noise foam breakup derive from Alexander Alekseev's Seascape
// (TDM, Shadertoy Ms2SD1, CC BY-NC-SA 3.0); see THIRD_PARTY_NOTICES.md. The Seascape
// wave generator and bridge have been removed.
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering.ShaderUtilities;
using DivisionEngine.Rendering.Terrain;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// World-space spectral ocean surface pass: jittered ray reconstruction, signed-heightfield
    /// first-crossing trace (and submerged exit tracing/underwater shading), FFT cascade
    /// normals/foam, sky-LUT Fresnel shading and the SDF G-buffer write. See the file header.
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

        /// <summary>Crest reference amplitude in metres (0.6 * waveScale * Hs/1.2 * autoScale), used by the foam/SSS/trough height gates.</summary>
        public float oceanSeaAmp0;

        /// <summary>Wave-field seed: world-XZ offset for the foam breakup noise.</summary>
        public int oceanSeed;

        /// <summary>Debug view: 0 normal; 1 (Fresnel, foam, 1); 2 (1, pre.r, t/(far-near));
        /// 3 (breaking, foldCore, envelope); 4 (lace, erosion, foamAlpha); 5 (shoreFoam, bubble, dense);
        /// 6 (fresh, old, foamAlpha); 7 shore diagnostics; 8 (SSR weight, SSR hit distance, SSR steps).</summary>
        public int oceanDebug;

        /// <summary>Quality tier: 0 = Low (cheaper trace: c0+c1 only, lower step budget), 1 = Medium, 2 = High.</summary>
        public int oceanTier;

        /// <summary>Conservative lower bound of H above oceanLevel, including the sim bound.</summary>
        public float oceanHeightMin;

        /// <summary>Conservative upper bound of H above oceanLevel, including the sim bound.</summary>
        public float oceanHeightMax;

        /// <summary>1 = mix in the sky-LUT reflection; 0 = body + sun highlight only.</summary>
        public int oceanReflectionEnabled;

        /// <summary>Gain on the sampled sky reflection (1 = calibrated against the SDF sky).</summary>
        public float oceanReflectionGain;

        /// <summary>Grazing Fresnel cap (0.55 old look, 0.70 stronger horizon reflection).</summary>
        public float oceanFresnelCap;

        /// <summary>Distance/wind sky-reflection roughness (0 = crisp LUT mirror).</summary>
        public float oceanReflectionRoughness;

        /// <summary>1 = trace screen-space reflections of terrain/objects from the pre-water snapshot; 0 = sky LUT only.</summary>
        public int oceanSsrEnabled;

        /// <summary>Strength 0..1 of the screen-space reflection when the trace hits geometry.</summary>
        public float oceanSsrStrength;

        /// <summary>Maximum screen-space reflection ray length in metres before falling back to the sky LUT.</summary>
        public float oceanSsrMaxDistanceM;

        /// <summary>Host gate: 1 when the scene contains SDF geometry in the pre-water snapshot (terrain/objects).</summary>
        public int oceanSsrSceneGeometry;

        /// <summary>1 = the atmosphere aerial-perspective LUT is bound for SSR reflected-hit haze.</summary>
        public int oceanAerialEnabled;

        /// <summary>Strength 0..1 matching SkyDetail's atmosphereAerialStrength.</summary>
        public float oceanAerialStrength;

        /// <summary>Deep-water scatter colour used by the Beer-Lambert body (rgb); alpha ignored.</summary>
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

        /// <summary>Per-channel absorption coefficients (1/m).</summary>
        public float3 oceanWaterAbsorption;

        /// <summary>Per-channel scattering coefficients (1/m); extinction = absorption + scattering.</summary>
        public float3 oceanWaterScattering;

        /// <summary>Cap on the in-water ray path used by Beer-Lambert, metres.</summary>
        public float oceanWaterMaxPathM;

        /// <summary>Crest subsurface-scattering strength (Crest-strength A/B: 0.06-0.15).</summary>
        public float oceanSssStrength;

        /// <summary>Crest SSS tint (Crest _SubSurfaceColour; linear RGB).</summary>
        public float4 oceanSssTint;

        /// <summary>Crest non-directional SSS base (Crest _SubSurfaceBase; default 0).</summary>
        public float oceanSssBase;

        /// <summary>Crest directional/backlit SSS strength (Crest _SubSurfaceSun; default 1.7).</summary>
        public float oceanSssSun;

        /// <summary>Crest backlight falloff power (Crest _SubSurfaceSunFallOff; default 5).</summary>
        public float oceanSssSunFallOff;

        /// <summary>Foam master strength, 0..1 (0 skips the foam path).</summary>
        public float oceanFoam;

        /// <summary>Optional threshold on the foam core (0 = off, neutral).</summary>
        public float oceanFoamThreshold;

        /// <summary>Softness of the optional threshold gate.</summary>
        public float oceanFoamSoftness;

        /// <summary>Crest start in crest-reference units (0.6*waveScale*Hs/1.2*autoScale; default .50).</summary>
        public float oceanFoamCrestStart;

        /// <summary>Crest span in crest-reference units (default .45).</summary>
        public float oceanFoamCrestSpan;

        /// <summary>Shaded-slope start of the slope gate (default .35).</summary>
        public float oceanFoamSlopeStart;

        /// <summary>Shaded-slope full scale of the slope gate (default .90).</summary>
        public float oceanFoamSlopeFull;

        /// <summary>World-anchored patch/group noise scale in metres (default 35 m).</summary>
        public float oceanFoamPatchScaleM;

        /// <summary>Base lace Worley cell size in metres (default 1.8).</summary>
        public float oceanFoamDetailScaleM;

        /// <summary>Lace/erosion strength (default .9; 0 = smooth lobes).</summary>
        public float oceanFoamDetailStrength;

        /// <summary>Coverage target 0..1 resolved on the CPU (Auto from resolved U10/gust or explicit override).</summary>
        public float oceanFoamCoverageGate;

        /// <summary>Wind-aligned lace stretch factor (1..8; default 3).</summary>
        public float oceanFoamWindStretch;

        /// <summary>Near-field surface bubble/air-pocket strength (0..1; default .3); visual only.</summary>
        public float oceanFoamBubbles;

        /// <summary>Stateless residual/patch foam source 0..1 (0 = legacy source; default after handoff 09 tuning).</summary>
        public float oceanFoamResidual;

        /// <summary>Local cap-breakup cell size in metres for the small-caps foam model (default 3 m).</summary>
        public float oceanFoamCapScaleM;

        /// <summary>Foam fade-out distance in metres (0.45x..1x; default 180 m).</summary>
        public float oceanFoamMaxDistanceM;

        /// <summary>1 when the opt-in Plan A persistent foam state is valid this frame; 0 = stateless path only.</summary>
        public int oceanFoamStateValid;

        /// <summary>World X origin of the current Plan A foam state window (metres).</summary>
        public float oceanFoamStateOriginX;

        /// <summary>World Z origin of the current Plan A foam state window (metres).</summary>
        public float oceanFoamStateOriginZ;

        /// <summary>Side of the Plan A foam state window in metres (High 256, Medium 128; 0 = off).</summary>
        public float oceanFoamStateDomainM;

        /// <summary>Terrain shoreline foam strength (0..1; default .5); terrain only.</summary>
        public float oceanShoreFoam;

        /// <summary>Terrain shoreline foam band depth in metres of vertical water column (default 2).</summary>
        public float oceanFoamShoreDepthM;

        /// <summary>1 when the FLIP feedback field is active this frame (the only remaining consumer of oceanSimField).</summary>
        public int oceanSimEnabled;

        /// <summary>World-anchored periodic feedback tile size in metres (fixed at 128 m; origin world XZ 0,0).</summary>
        public float oceanSimDomainM;

        /// <summary>Feedback grid resolution; power of two (64 / 128 / 256 by quality).</summary>
        public int oceanSimResolution;

        /// <summary>Conservative bound on |feedback eta| in metres (0 when off).</summary>
        public float oceanSimBound;

        /// <summary>Amplitude gain applied to sampled feedback eta/slopes/foam (1).</summary>
        public float oceanSimGain;

        /// <summary>
        /// Camera-origin offset inside the periodic sim tile: cameraOrigin mod oceanSimDomainM.
        /// The sim sample coordinate is rayDir.xz*t + this anchor, which is congruent to the
        /// world hit modulo the domain. It is a world-origin tile anchor, never camera-relative:
        /// subtracting the bare camera would camera-lock a non-periodic feedback field.
        /// </summary>
        public float2 oceanSimAnchorXZ;

        // ----------------------------------------------------------------------------
        // Spectral cascade, shallow attenuation and AO uniforms
        // (set by RenderPipeline.OceanRebuild.RunOceanSeascapeSurface).
        // ----------------------------------------------------------------------------

        /// <summary>Count of normal-only detail cascades generated/bound (0 = none, 1 = c3, 2 = c3-c4, 3 = c3-c5).</summary>
        public int oceanSpectrumDetailEnabled;

        /// <summary>1 = terrain height/chunk/metadata buffers hold real terrain for shallow attenuation.</summary>
        public int oceanTerrainPresent;

        /// <summary>Number of valid float4 entries in terrainHeightData (host guard).</summary>
        public int oceanTerrainHeightCount;

        /// <summary>Number of valid int4 entries in terrainChunkInfo (host guard).</summary>
        public int oceanTerrainChunkCount;

        /// <summary>0..1 fold-to-foam strength in spectrum modes.</summary>
        public float oceanSpectrumFoldFoam;

        /// <summary>Jacobian where spectral fold starts (J0, default 0.60).</summary>
        public float oceanSpectrumFoldStart;

        /// <summary>Softness of the fold ramp (default 0.18).</summary>
        public float oceanSpectrumFoldSoftness;

        /// <summary>Metres: upper clamp on the total c0..c2 horizontal displacement length.</summary>
        public float oceanSpectrumDispBound;

        /// <summary>Multiplier on the cascade distance fades (default 1).</summary>
        public float oceanSpectrumLodBias;

        /// <summary>Gain on FFT cascade normal slopes only (height, displacement, Jacobian and fold are unchanged).</summary>
        public float oceanSpectrumNormalGain;

        /// <summary>Per-cascade mean-square normal slope (c0) for the analytic roughness carry.</summary>
        public float oceanSpectrumSlopeVar0;

        /// <summary>Per-cascade mean-square normal slope (c1) for the analytic roughness carry.</summary>
        public float oceanSpectrumSlopeVar1;

        /// <summary>Per-cascade mean-square normal slope (c2) for the analytic roughness carry.</summary>
        public float oceanSpectrumSlopeVar2;

        /// <summary>Per-cascade mean-square normal slope (c3) for the analytic roughness carry.</summary>
        public float oceanSpectrumSlopeVar3;

        /// <summary>Per-cascade mean-square normal slope (c4) for the analytic roughness carry.</summary>
        public float oceanSpectrumSlopeVar4;

        /// <summary>Per-cascade mean-square normal slope (c5) for the analytic roughness carry.</summary>
        public float oceanSpectrumSlopeVar5;

        /// <summary>0..1 strength of the shallow-water attenuation applied to spectral waves.</summary>
        public float oceanShallowWaveAttenuation;

        /// <summary>Metres: cap on the shallow depth fade for every cascade (default 20).</summary>
        public float oceanShallowsMaxDepthM;

        /// <summary>World tile length of cascade 0 in metres (512 Medium / 1024 High).</summary>
        public float oceanSpectrumTile0;

        /// <summary>World tile length of cascade 1 in metres (64).</summary>
        public float oceanSpectrumTile1;

        /// <summary>World tile length of cascade 2 in metres (8).</summary>
        public float oceanSpectrumTile2;

        /// <summary>World tile length of cascade 3 in metres (2, High normal-only detail).</summary>
        public float oceanSpectrumTile3;

        /// <summary>World tile length of cascade 4 in metres (normal-only detail).</summary>
        public float oceanSpectrumTile4;

        /// <summary>World tile length of cascade 5 in metres (normal-only detail).</summary>
        public float oceanSpectrumTile5;

        /// <summary>Half texel in UV for cascade 0 (0.5 / resolution).</summary>
        public float oceanSpectrumHalfTexel0;

        /// <summary>Half texel in UV for cascade 1 (0.5 / resolution).</summary>
        public float oceanSpectrumHalfTexel1;

        /// <summary>Half texel in UV for cascade 2 (0.5 / resolution).</summary>
        public float oceanSpectrumHalfTexel2;

        /// <summary>Half texel in UV for cascade 3 (0.5 / 256).</summary>
        public float oceanSpectrumHalfTexel3;

        /// <summary>Half texel in UV for cascade 4 (0.5 / resolution).</summary>
        public float oceanSpectrumHalfTexel4;

        /// <summary>Half texel in UV for cascade 5 (0.5 / resolution).</summary>
        public float oceanSpectrumHalfTexel5;

        /// <summary>Cascade 0 sampling transform: (axisCos, axisSin, alongScale, widthScale).</summary>
        public float4 oceanSpectrumXform0;

        /// <summary>Cascade 1 sampling transform: (axisCos, axisSin, alongScale, widthScale).</summary>
        public float4 oceanSpectrumXform1;

        /// <summary>Cascade 2 sampling transform: (axisCos, axisSin, alongScale, widthScale).</summary>
        public float4 oceanSpectrumXform2;

        /// <summary>Cascade 3 sampling transform: (axisCos, axisSin, alongScale, widthScale).</summary>
        public float4 oceanSpectrumXform3;

        /// <summary>Cascade 4 sampling transform: (axisCos, axisSin, alongScale, widthScale).</summary>
        public float4 oceanSpectrumXform4;

        /// <summary>Cascade 5 sampling transform: (axisCos, axisSin, alongScale, widthScale).</summary>
        public float4 oceanSpectrumXform5;

        /// <summary>Cascade 0 effective shortest wavelength (base lambdaMin * min(along, width)), for LOD/shallow fades.</summary>
        public float oceanSpectrumLambdaMin0;

        /// <summary>Cascade 1 effective shortest wavelength.</summary>
        public float oceanSpectrumLambdaMin1;

        /// <summary>Cascade 2 effective shortest wavelength.</summary>
        public float oceanSpectrumLambdaMin2;

        /// <summary>Cascade 3 effective shortest wavelength.</summary>
        public float oceanSpectrumLambdaMin3;

        /// <summary>Cascade 4 effective shortest wavelength.</summary>
        public float oceanSpectrumLambdaMin4;

        /// <summary>Cascade 5 effective shortest wavelength.</summary>
        public float oceanSpectrumLambdaMin5;

        /// <summary>1 when the sun-projected cloud light-depth map (atmosphereCloudShadow) is valid this frame.</summary>
        public int cloudShadowEnabled;

        /// <summary>0..1 blend of the cloud-shadow transmittance applied to direct sunlight (spectrum modes).</summary>
        public float cloudShadowStrength;

        /// <summary>0..1 strength of the spectrum-mode trough ambient occlusion.</summary>
        public float oceanSpectrumWaveAo;

        /// <summary>Far field (c0) height bound in metres, used to seed the downward slab past the c1 fade.</summary>
        public float oceanSpectrumFarHeightBound;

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

        /// <summary>FLIP feedback field: index z*res+x, (eta m, d eta/dx, d eta/dz, foam).</summary>
        [ShaderResource] public StructuredBuffer<float4> oceanSimField;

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

        // ---- Handoff 02 spectral resources: appended after sdfObjects (binding order). ----

        /// <summary>Cascade 0 displacement: (Dx m, Dz m, J, 0).</summary>
        [ShaderResource] public Texture2D<float4> oceanSpectrumDisp0;

        /// <summary>Cascade 0 surface: (height m, normalSlopeX, normalSlopeZ, fold).</summary>
        [ShaderResource] public Texture2D<float4> oceanSpectrumSurf0;

        /// <summary>Cascade 1 displacement: (Dx m, Dz m, J, 0).</summary>
        [ShaderResource] public Texture2D<float4> oceanSpectrumDisp1;

        /// <summary>Cascade 1 surface: (height m, normalSlopeX, normalSlopeZ, fold).</summary>
        [ShaderResource] public Texture2D<float4> oceanSpectrumSurf1;

        /// <summary>Cascade 2 displacement: (Dx m, Dz m, J, 0).</summary>
        [ShaderResource] public Texture2D<float4> oceanSpectrumDisp2;

        /// <summary>Cascade 2 surface: (height m, normalSlopeX, normalSlopeZ, fold).</summary>
        [ShaderResource] public Texture2D<float4> oceanSpectrumSurf2;

        /// <summary>Cascade 3 surface (normal-only detail: use only normalSlopeX/normalSlopeZ).</summary>
        [ShaderResource] public Texture2D<float4> oceanSpectrumSurf3;

        /// <summary>Cascade 4 surface (normal-only detail: use only normalSlopeX/normalSlopeZ).</summary>
        [ShaderResource] public Texture2D<float4> oceanSpectrumSurf4;

        /// <summary>Cascade 5 surface (normal-only detail: use only normalSlopeX/normalSlopeZ).</summary>
        [ShaderResource] public Texture2D<float4> oceanSpectrumSurf5;

        /// <summary>Terrain height texels (height, dHdX, dHdZ, ridge), same layout as SDFShader3D.</summary>
        [ShaderResource] public Buffer<float4> terrainHeightData;

        /// <summary>Per-chunk identity records (chunkX, chunkZ, ready, generation).</summary>
        [ShaderResource] public Buffer<int4> terrainChunkInfo;

        /// <summary>Terrain metadata table (same DTO as SDFShader3D).</summary>
        [ShaderResource] public StructuredBuffer<TerrainDTO> terrainMetadata;

        /// <summary>Sun-projected cloud light-depth map (R = sun transmittance), same map as SDFShader3D.</summary>
        [ShaderResource] public Texture2D<float4> atmosphereCloudShadow;

        // ---- Plan A persistent foam state + runtime lace (appended after atmosphereCloudShadow). ----

        /// <summary>R32F foam coverage field for the current camera-following window; sampled at q.</summary>
        [ShaderResource] public Texture2D<float> oceanFoamState;

        /// <summary>Runtime-generated 1024^2 R32F tiled foam lace (Plan B composition; no mip chain).</summary>
        [ShaderResource] public Texture2D<float> oceanFoamLace;

        /// <summary>Atmosphere aerial-perspective LUT (32^3) for SSR reflected-hit haze; dummy when disabled.</summary>
        [ShaderResource] public Texture3D<float4> oceanAerialPerspective;

        // ----------------------------------------------------------------------------
        // Compile-time constants (trace / shading calibration).
        // ----------------------------------------------------------------------------

        /// <summary>Schlick F0 for water (n = 1.333 -> 0.0204).</summary>
        private const float SeaF0 = 0.0204f;

        /// <summary>Atmosphere aerial-perspective LUT resolution (matches SkyDetailShader.AERIAL_SIZE).</summary>
        private const int SeaAerialSize = 32;

        /// <summary>Same sky-view calibration the SDF uses (AtmosphereSkyCalibration = 0.12).</summary>
        private const float SeaSkyCalibration = 0.12f;

        /// <summary>Absolute trace tolerance in metres.</summary>
        private const float SeaHitTolAbs = 0.002f;

        /// <summary>Relative trace tolerance (metres of height per metre of ray length).</summary>
        private const float SeaHitTolRel = 0.0002f;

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

        /// <summary>
        /// Crest subsurface scattering (backlit wave-peak glow), following the classic
        /// Sea of Thieves / Crest approximation: an additive primary-light term
        /// (base + sun * towardsSun^falloff) * sssTint * cloud transmittance on thin wave peaks.
        /// The peak mask uses crest height + FFT fold (choppiness): peaks are thinner, so
        /// the light path through the water is shorter. Intensity is in linear radiance per
        /// unit sun radiance; tuned for this engine's sunIntensity 8 / exposure scale.
        /// </summary>

        // ----------------------------------------------------------------------------
        // Value-noise foam breakup (retained shading calibration).
        // ----------------------------------------------------------------------------

        /// <summary>Seed-derived world-XZ domain offset in the wind frame (metres).</summary>
        private float2 SeedOffset()
        {
            float s = (float)(oceanSeed & 1023);
            return new float2(s * 0.61803f, s * 0.38197f) * 9f;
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

        // ----------------------------------------------------------------------------
        // Clean-room foam pattern helpers (noise, Worley F1/F2, FBM, micro sparkle).
        // Deterministic from world coordinates + oceanSeed; no textures, frame index or RNG.
        // ----------------------------------------------------------------------------

        /// <summary>2-octave value-noise FBM, weights sum to 1, range [-1,1].</summary>
        private float FoamFbm2(float2 p)
        {
            float a = ValueNoise(p);
            float b = ValueNoise(p * 2.03f + new float2(13.7f, 7.3f));
            return 0.62f * a + 0.38f * b;
        }

        /// <summary>3-octave value-noise FBM, weights sum to 1, range [-1,1].</summary>
        private float FoamFbm3(float2 p)
        {
            float a = ValueNoise(p);
            float b = ValueNoise(p * 2.03f + new float2(13.7f, 7.3f));
            float c = ValueNoise(p * 4.11f + new float2(3.1f, 9.4f));
            return 0.55f * a + 0.30f * b + 0.15f * c;
        }

        /// <summary>Stable per-cell jitter in [0,1)^2: integer cell coords plus a seed shade.</summary>
        private float2 FoamCellPoint(float2 cell, float seed)
        {
            float2 p = cell + new float2(seed * 13.37f, seed * 7.91f);
            float h1 = math.frac(math.sin(math.dot(p, new float2(127.1f, 311.7f))) * 43758.5453f);
            float h2 = math.frac(math.sin(math.dot(p, new float2(269.5f, 183.3f))) * 43758.5453f);
            return new float2(h1, h2);
        }

        /// <summary>Clean-room 2D Worley/Voronoi: F1 and F2 in cell units over a 3x3 neighbourhood.</summary>
        private float2 FoamWorleyF1F2(float2 p, float seed)
        {
            float2 ip = math.floor(p);
            float2 fp = p - ip;
            float f1 = 8f;
            float f2 = 8f;
            for (int y = -1; y <= 1; y++)
            {
                for (int x = -1; x <= 1; x++)
                {
                    float2 g = new float2((float)x, (float)y);
                    float2 o = FoamCellPoint(ip + g, seed);
                    float2 r = g + o - fp;
                    float d = math.dot(r, r);
                    // Branchless nearest + second-nearest update.
                    f2 = math.min(f2, math.max(f1, d));
                    f1 = math.min(f1, d);
                }
            }
            return new float2(math.sqrt(f1), math.sqrt(f2));
        }

        /// <summary>One lace octave: cell-border filaments (x) and cell-centre cores (y), footprint-faded.</summary>
        private float2 FoamLaceTap(float2 wf, float cell, float seed, float footprintM)
        {
            float lod = 1f - math.smoothstep(0.40f * cell, 1.20f * cell, footprintM);
            float2 p = wf / math.max(cell, 0.05f) + new float2(seed * 0.137f, seed * 0.219f);
            float2 w = FoamWorleyF1F2(p, seed);
            float edge = 1f - math.saturate((w.y - w.x) * 2.6f);   // 1 on Voronoi boundaries
            float core = math.saturate(1f - w.x * 1.15f);           // 1 near feature points
            return new float2(lod * edge, lod * core);
        }

        /// <summary>Near-camera wet sparkle: high-frequency value noise, footprint-faded to 0 by ~0.35 m.</summary>
        private float FoamMicroSparkle(float2 wf, float footprintM)
        {
            float lod = 1f - math.smoothstep(0.06f, 0.35f, footprintM);
            if (lod <= 0f) return 0f;
            float2 p = wf / 0.22f;
            float n = 0.62f * ValueNoise(p + new float2(5.3f, 1.9f))
                    + 0.38f * ValueNoise(p * 2.1f + new float2(2.7f, 8.1f));
            float v = math.saturate(0.5f + 0.5f * n);
            return math.pow(v, 6f) * lod;
        }

        /// <summary>
        /// Plan B foam coverage from the runtime lace tile and the black-point feather
        /// (Crest OceanFoam.hlsl:29-38, MIT): smoothstep(1 - foam, 1 - foam + 0.40, tex).
        /// The single mip-less 1024^2 tile is sampled at three world scales (32 / 128 / 512 m,
        /// frac-wrapped because the engine's Texture2D sampler is linear/clamp) and blended
        /// by footprint and distance. wf is the wind-stretched world frame already used by
        /// the stateless lace. Called only when oceanFoamStateValid == 1.
        /// </summary>
        private float FoamStateCoverage(float2 wf, float threshold, float feather,
            float footprintM, float distanceM, float seaTime)
        {
            float2 scrollA = new float2(seaTime * 0.012f, seaTime * 0.009f);
            float2 scrollB = new float2(seaTime * 0.004f, seaTime * 0.003f);
            float closeK = 1f - math.smoothstep(3f, 12f, distanceM);
            float2 uvD = math.frac(wf / 8f + scrollA * 1.7f);
            float2 uvA = math.frac(wf / 32f + scrollA);
            float2 uvB = math.frac(wf / 128f + scrollB);
            float2 uvC = math.frac(wf / 512f + scrollB * 0.5f);
            float lA = oceanFoamLace.SampleLevel(uvA, 0f);
            float lB = oceanFoamLace.SampleLevel(uvB, 0f);
            float lC = oceanFoamLace.SampleLevel(uvC, 0f);
            float lD = closeK > 0.001f ? oceanFoamLace.SampleLevel(uvD, 0f) : lA;
            float nearK = math.smoothstep(0.08f, 0.9f, footprintM);
            float farK = math.smoothstep(18f, 90f, distanceM);
            float tex = math.lerp(math.lerp(lA, lB, nearK), lC, farK);
            // Close-range adaptive lace scale: finer detail only when the camera is close, so
            // the 1024^2 runtime tile stays detailed near the viewer and coarse far away.
            tex = math.lerp(tex, lD, closeK * 0.55f);
            return math.smoothstep(threshold, threshold + feather, tex);
        }

        /// <summary>
        /// Small-caps foam breakup: a local, world-anchored cell mask that limits whitecap
        /// patches to roughly oceanFoamCapScaleM metres instead of letting the coverage
        /// envelope merge into broad connected sheets. Two octaves break up the cell centres;
        /// the threshold keeps only the high spots so caps stay sparse and lacy.
        /// </summary>
        private float FoamCapBreakup(float2 wf, float2 seedOff, float capScaleM)
        {
            float cell = math.max(capScaleM, 1f);
            float2 p = wf / cell + seedOff * 0.19f;
            float n = 0.66f * FoamFbm2(p) + 0.34f * FoamFbm2(p * 2.37f + new float2(4.7f, 9.1f));
            return math.smoothstep(0.40f, 0.68f, math.saturate(0.5f + 0.5f * n));
        }

        /// <summary>Fade oil/foam out toward the configured distance so far water does not collapse into low-res bands.</summary>
        private float FoamFarFade(float distanceM)
        {
            float maxD = math.max(oceanFoamMaxDistanceM, 20f);
            return 1f - math.smoothstep(0.45f * maxD, maxD, distanceM);
        }

        /// <summary>
        /// Near-field weight for adaptive foam detail: 1 close to the camera, fading to 0 by
        /// ~24 m. Used to fade in finer cap breakup and lace cells only where the footprint can
        /// resolve them, so open-sea foam never turns into coarse distant bands.
        /// </summary>
        private float FoamNearK(float distanceM)
        {
            return 1f - math.smoothstep(4f, 24f, distanceM);
        }

        /// <summary>
        /// Small-cap mask with adaptive near-field detail. Far water keeps the stable
        /// oceanFoamCapScaleM cells; near the camera a finer (~0.6x) breakup carves the caps
        /// into smaller lace pieces instead of letting a 2 m blob fill in at close range.
        /// </summary>
        private float FoamCapMask(float2 wf, float2 seedOff, float distanceM)
        {
            float cap = FoamCapBreakup(wf, seedOff, oceanFoamCapScaleM);
            float nearK = FoamNearK(distanceM);
            if (nearK > 0.001f)
            {
                float fine = FoamCapBreakup(wf, seedOff + new float2(9.7f, 4.1f),
                    oceanFoamCapScaleM * 0.60f + 0.4f);
                cap = math.lerp(cap, cap * fine, nearK * 0.85f);
            }
            return cap;
        }

        // ----------------------------------------------------------------------------
        // FLIP feedback field sampling (world-anchored periodic tile, cell-centred).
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
                // Optional per-frame gain on sampled feedback eta/slopes/foam (host sends 1).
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

        // ----------------------------------------------------------------------------
        // Spectral wave field: terrain bathymetry -> shallow weights, LOD-weighted
        // cascade sampling and the two-step displacement mapping. See
        // artifacts/ocean-fft/recon/shader-notes.md for the field math and assumptions.
        // ----------------------------------------------------------------------------

        /// <summary>Positive modulo used by the toroidal terrain chunk addressing.</summary>
        private static int TerrainMod(int value, int modulus)
        {
            int r = value % modulus;
            return r < 0 ? r + modulus : r;
        }

        /// <summary>
        /// Reconstructs one terrain chunk from its texel patch (bilinear or Hermite),
        /// mirroring SDFShader3D.SampleTerrainInterp; every buffer index is guarded by
        /// the host counts before it is read.
        /// </summary>
        private float4 SampleOceanTerrainInterp(TerrainDTO meta, float2 texel, int texelBase,
            float texelWorldSize, float fade, int stride, int resolution, out int found)
        {
            found = 0;
            if (texelBase < 0 || stride < 3 || oceanTerrainHeightCount <= 0) return new float4(0f);
            if (meta.interpolation == 0)
            {
                int x0 = (int)math.floor(texel.x);
                int z0 = (int)math.floor(texel.y);
                if (x0 < 0) x0 = 0;
                if (z0 < 0) z0 = 0;
                if (x0 > stride - 2) x0 = stride - 2;
                if (z0 > stride - 2) z0 = stride - 2;
                float fx = texel.x - x0;
                float fz = texel.y - z0;
                int i00 = texelBase + z0 * stride + x0;
                int i11 = texelBase + (z0 + 1) * stride + x0 + 1;
                if (i00 < 0 || i11 >= oceanTerrainHeightCount) return new float4(0f);
                float4 c00 = terrainHeightData[i00];
                float4 c10 = terrainHeightData[i00 + 1];
                float4 c01 = terrainHeightData[i00 + stride];
                float4 c11 = terrainHeightData[i11];
                float4 bilinear = TerrainRendering.BilinearTerrain4(c00, c10, c01, c11, fx, fz,
                    texelWorldSize, texelWorldSize);
                bilinear.x *= fade;
                bilinear.y *= fade;
                bilinear.z *= fade;
                found = 1;
                return bilinear;
            }
            int hx0 = (int)math.floor(texel.x);
            int hz0 = (int)math.floor(texel.y);
            if (hx0 < 0) hx0 = 0;
            if (hz0 < 0) hz0 = 0;
            if (hx0 > stride - 2) hx0 = stride - 2;
            if (hz0 > stride - 2) hz0 = stride - 2;
            float tx = texel.x - hx0;
            float tz = texel.y - hz0;
            int j00 = texelBase + hz0 * stride + hx0;
            int j11 = texelBase + (hz0 + 1) * stride + hx0 + 1;
            if (j00 < 0 || j11 >= oceanTerrainHeightCount) return new float4(0f);
            float4 p00 = terrainHeightData[j00];
            float4 p10 = terrainHeightData[j00 + 1];
            float4 p01 = terrainHeightData[j00 + stride];
            float4 p11 = terrainHeightData[j11];
            float4 terrainSample = TerrainRendering.Hermite4(p00, p10, p01, p11, tx, tz,
                texelWorldSize, texelWorldSize);
            terrainSample.x *= fade;
            terrainSample.y *= fade;
            terrainSample.z *= fade;
            found = 1;
            return terrainSample;
        }

        /// <summary>
        /// Samples the terrain heightfield at a position relative to the terrain origin.
        /// Mirrors SDFShader3D.SampleTerrainData: fixed fast path, quadtree walk with
        /// toroidal chunk slots, outer-ring fade and the infinite-terrain flat fallback.
        /// Metadata is validated against the host counts before any buffer dereference;
        /// the caller handles identity/yaw object placement.
        /// </summary>
        private float4 SampleOceanTerrainData(TerrainDTO meta, float2 localXZ, out int found)
        {
            found = 0;
            if (oceanTerrainPresent == 0 || oceanTerrainHeightCount <= 0 || oceanTerrainChunkCount <= 0)
                return new float4(0f);
            int stride = meta.chunkStride;
            int resolution = meta.resolution.x;
            if (resolution < 2 || resolution > 256) return new float4(0f);
            if (stride < 3 || stride > 258 || stride < resolution + 1) return new float4(0f);
            if (meta.levels < 1 || meta.levels > 10) return new float4(0f);
            if (meta.gridSize < 1 || meta.gridSize > 9) return new float4(0f);
            if (!(meta.chunkSize > 0f) || !(meta.chunkSize < 1e7f)) return new float4(0f);
            if (meta.chunkInfoOffset < 0 || meta.chunkInfoOffset >= oceanTerrainChunkCount)
                return new float4(0f);
            if (meta.bufferOffset < 0 || meta.bufferOffset >= oceanTerrainHeightCount)
                return new float4(0f);

            if (meta.worldSpace == 0 && meta.levels == 1 && meta.gridSize == 1)
            {
                float size = meta.size;
                if (!(size > 0f) || localXZ.x < -size || localXZ.x >= size ||
                    localXZ.y < -size || localXZ.y >= size)
                    return new float4(0f);
                int4 fixedInfo = terrainChunkInfo[meta.chunkInfoOffset];
                if (fixedInfo.z == 0 || fixedInfo.x != 0 || fixedInfo.y != 0) return new float4(0f);
                float2 fixedTexel = (localXZ + new float2(size, size)) / meta.chunkSize
                    * (resolution - 1) + 1.0f;
                float fixedTexelWorldSize = meta.chunkSize / math.max(resolution - 1, 1.0f);
                int fixedBlock = stride * stride;
                if (meta.bufferOffset + fixedBlock > oceanTerrainHeightCount) return new float4(0f);
                return SampleOceanTerrainInterp(meta, fixedTexel, meta.bufferOffset,
                    fixedTexelWorldSize, 1f, stride, resolution, out found);
            }

            int gridSize = meta.gridSize;
            int gridArea = gridSize * gridSize;
            int gridHalf = gridSize / 2;
            float2 anchor = meta.worldSpace == 1 ? new float2(0f, 0f) : new float2(-meta.size, -meta.size);
            if (meta.worldSpace == 0 && !(meta.size > 0f)) return new float4(0f);
            float cameraDistance = math.length(localXZ - meta.lodCenter)
                + math.max(meta.worldMin.x, 0f) * 0.7f;
            int startLevel = meta.levels > 1
                ? TerrainRendering.LodLevel(cameraDistance, meta.lodBaseRadius, meta.levels)
                : 0;
            int chunkBlock = stride * stride;
            for (int level = startLevel; level < meta.levels; level++)
            {
                float levelSize = meta.chunkSize * (float)(1 << level);
                if (!(levelSize > 1e-4f) || !(levelSize < 1e7f)) continue;
                int chunkX = (int)math.floor((localXZ.x - anchor.x) / levelSize);
                int chunkZ = (int)math.floor((localXZ.y - anchor.y) / levelSize);
                int cameraChunkX = (int)math.floor((meta.lodCenter.x - anchor.x) / levelSize);
                int cameraChunkZ = (int)math.floor((meta.lodCenter.y - anchor.y) / levelSize);
                if (chunkX < cameraChunkX - gridHalf || chunkX > cameraChunkX + gridHalf) continue;
                if (chunkZ < cameraChunkZ - gridHalf || chunkZ > cameraChunkZ + gridHalf) continue;
                int slot = level * gridArea + TerrainMod(chunkZ, gridSize) * gridSize
                    + TerrainMod(chunkX, gridSize);
                int infoIndex = meta.chunkInfoOffset + slot;
                if (infoIndex < 0 || infoIndex >= oceanTerrainChunkCount) continue;
                int4 info = terrainChunkInfo[infoIndex];
                if (info.z == 0 || info.x != chunkX || info.y != chunkZ) continue;
                int avail = oceanTerrainHeightCount - meta.bufferOffset;
                if (chunkBlock <= 0 || avail < chunkBlock) continue;
                if (slot < 0 || slot > (avail - chunkBlock) / chunkBlock) continue;
                float2 chunkOrigin = anchor + new float2(chunkX, chunkZ) * levelSize;
                float2 texel = (localXZ - chunkOrigin) / levelSize * (resolution - 1) + 1.0f;
                int texelBase = meta.bufferOffset + slot * chunkBlock;
                float texelWorldSize = levelSize / math.max(resolution - 1, 1.0f);
                float fade = 1.0f;
                if (meta.worldSpace == 1 && meta.smoothStartDistance > 0f)
                {
                    float maxRadius = meta.lodBaseRadius * (float)(1 << (meta.levels - 1));
                    float fadeStart = math.min(meta.smoothStartDistance, maxRadius);
                    fade = math.saturate((maxRadius - cameraDistance)
                        / math.max(maxRadius - fadeStart, 1e-3f));
                }
                return SampleOceanTerrainInterp(meta, texel, texelBase, texelWorldSize,
                    fade, stride, resolution, out found);
            }
            if (meta.worldSpace == 0)
            {
                found = 0;
                return new float4(0f);
            }
            found = 1;
            return new float4(0f, 0f, 0f, 0.5f);
        }

        /// <summary>
        /// Highest valid seabed world Y under a world XZ column, from enabled SDF terrain
        /// objects (type 9). Identity/yaw placement only: a tilted heightfield is not a
        /// graph over world XZ, so it is skipped rather than sampled wrongly.
        /// </summary>
        private float SampleSeabedWorldY(float2 worldXZ, out int found)
        {
            found = 0;
            float best = -1e30f;
            for (int i = 0; i < sdfObjects.Length; i++)
            {
                SDFObjectDTO obj = sdfObjects[i];
                if (obj.type != 9) continue;
                int terrainIndex = obj.terrainDataIndex;
                if (terrainIndex < 0 || terrainIndex >= terrainMetadata.Length) continue;
                if (math.abs(obj.rotation.x) > 1e-4f || math.abs(obj.rotation.z) > 1e-4f) continue;
                TerrainDTO meta = terrainMetadata[terrainIndex];
                float3 delta = new float3(worldXZ.x - obj.position.x, 0f, worldXZ.y - obj.position.z);
                float3 local = ShaderMath.InverseRotateVector(delta, obj.rotation);
                local *= obj.scaling;
                int tfound = 0;
                float4 seabedSample = SampleOceanTerrainData(meta, local.xz, out tfound);
                if (tfound == 0) continue;
                if (!(math.abs(seabedSample.x) < 1e29f)) continue;
                float worldY = obj.position.y + seabedSample.x / math.max(obj.scaling.y, 1e-6f);
                if (!(math.abs(worldY) < 1e29f)) continue;
                if (worldY > best) best = worldY;
            }
            if (best > -1e29f)
            {
                found = 1;
                return best;
            }
            return 0f;
        }

        /// <summary>
        /// Water-column depth in metres at a world XZ (0 at/above the seabed, a large
        /// sentinel when no terrain lies under the column or attenuation is disabled).
        /// shoreElev is the signed seabed height relative to the sea datum (positive = dry
        /// beach above the waterline, negative = underwater); it is the large sentinel when
        /// no terrain lies under the column.
        /// </summary>
        private float SampleShallowDepth(float2 worldXZ, out float shoreElev)
        {
            shoreElev = 1e30f;
            if (oceanTerrainPresent == 0 || oceanShallowWaveAttenuation <= 0f ||
                oceanShallowsMaxDepthM <= 0f)
                return 1e30f;
            int found = 0;
            float seabedY = SampleSeabedWorldY(worldXZ, out found);
            if (found == 0) return 1e30f;
            shoreElev = seabedY - oceanLevel;
            return math.max(-shoreElev, 0f);
        }

        /// <summary>
        /// Depth-aware shallow-water wave response for a cascade: end = min(0.5*lambdaMin, cap).
        /// Instead of the old pure attenuation (which flattened every wave to zero at the
        /// waterline and left the shore static), the weight shoals as the wave feels the
        /// bottom (Green's-law-style growth, peaking around 0.35*end at ~1.55x) and then
        /// dissipates at the depth-limited break (0.42x at the waterline). The long swell
        /// therefore steepens and breaks in the shallow band; 0 still means off.
        /// </summary>
        private float CascadeShallowWeight(float lambdaMin, float depth)
        {
            if (oceanShallowWaveAttenuation <= 0f || oceanShallowsMaxDepthM <= 0f) return 1f;
            float endD = math.max(math.min(0.5f * lambdaMin, oceanShallowsMaxDepthM), 1e-4f);
            float t = math.saturate(depth / endD);
            float shoal;
            if (t < 0.35f) shoal = 0.42f + (1.55f - 0.42f) * math.smoothstep(0f, 0.35f, t);
            else shoal = 1.55f - 0.55f * math.smoothstep(0.35f, 1f, t);
            return math.lerp(1f, shoal, math.saturate(oceanShallowWaveAttenuation));
        }

        /// <summary>
        /// Deterministic shoreline swash/run-up height in metres, added to the spectral
        /// surface only in the narrow band around the waterline. A travelling alongshore
        /// surge (run-up) plus the local wave height lifts the water up the beach; the same
        /// phase drains it back for the receding wash. The band fades as the seabed rises
        /// above the datum (shoreElev 0.55..1.75 m) and as the water deepens offshore
        /// (1.2..3.2 m), so open ocean and dry high ground are never modified. Stateless and
        /// deterministic from world XZ, time and the wave seed (no history/RNG).
        /// </summary>
        private float ShoreSwashHeight(float2 worldXZ, float waveH, float seaAmp, float seaTime,
            float shoreElev, float depth)
        {
            if (oceanTerrainPresent == 0 || oceanShallowWaveAttenuation <= 0f) return 0f;
            // Band scales with the sea: tall storm swash reaches further up the beach, small
            // swell swash stays in a narrow strip, and calm water never lifts a 3 m-deep belt.
            float eh = math.max(seaAmp, 1e-3f);
            float band = (1f - math.smoothstep(0.30f * eh, 1.70f * eh, shoreElev))
                * (1f - math.smoothstep(0.90f * eh + 0.30f, 2.60f * eh + 0.30f, depth));
            if (band <= 0f) return 0f;
            float surge = 0.5f + 0.5f * math.sin(SwashPhase(worldXZ, seaTime));
            float swashAmp = seaAmp * (0.36f + 0.24f * surge);
            return band * (swashAmp * surge + 0.35f * waveH);
        }

        /// <summary>Alongshore swash phase (radians) shared by the surface run-up, the shore foam
        /// band and the wet-sand band so the three never drift apart.</summary>
        private float SwashPhase(float2 worldXZ, float seaTime)
        {
            float2 wd = oceanGlitterWindDir;
            float wl = math.length(wd);
            if (wl > 1e-4f) wd = wd / wl; else wd = new float2(0.70710677f, 0.70710677f);
            float along = math.dot(worldXZ, new float2(-wd.y, wd.x));
            return seaTime * 0.85f - along * 0.22f + (float)(oceanSeed & 63) * 0.37f;
        }

        /// <summary>Reach of a recent run-up above the sea datum in metres (shoaled crest + swash).</summary>
        private float SwashReach(float seaAmp)
        {
            return 0.88f * seaAmp + 0.28f;
        }

        /// <summary>Effective shortest physical wavelength per cascade after horizontal scaling; bound by the host.</summary>
        private float SpectrumLambdaMin(int cascade)
        {
            if (cascade == 0) return oceanSpectrumLambdaMin0;
            if (cascade == 1) return oceanSpectrumLambdaMin1;
            if (cascade == 2) return oceanSpectrumLambdaMin2;
            if (cascade == 3) return oceanSpectrumLambdaMin3;
            if (cascade == 4) return oceanSpectrumLambdaMin4;
            return oceanSpectrumLambdaMin5;
        }

        /// <summary>Cascade sampling transform: (axisCos, axisSin, alongScale, widthScale).</summary>
        private float4 SpectrumXform(int cascade)
        {
            if (cascade == 0) return oceanSpectrumXform0;
            if (cascade == 1) return oceanSpectrumXform1;
            if (cascade == 2) return oceanSpectrumXform2;
            if (cascade == 3) return oceanSpectrumXform3;
            if (cascade == 4) return oceanSpectrumXform4;
            return oceanSpectrumXform5;
        }

        /// <summary>
        /// World XZ to cascade texture space before the base-tile origin offset: rotate into the
        /// wave frame and divide by the along/width scales. An identity transform returns the
        /// input exactly, preserving the default world-aligned path.
        /// </summary>
        private static float2 SpectrumLocalXZ(float2 worldXZ, float4 xform)
        {
            float par = worldXZ.x * xform.x + worldXZ.y * xform.y;
            float perp = -worldXZ.x * xform.y + worldXZ.y * xform.x;
            return new float2(par / math.max(xform.z, 1e-4f), perp / math.max(xform.w, 1e-4f));
        }

        /// <summary>
        /// Geometry LOD weight (c0..c2 only: height, displacement, J, fold). Footprint fade
        /// 0.5..1.5 lambdaMin; distance fade
        /// times lodBias: c0 400..10000, c1 400..2500, c2 150..1500; shallow weight.
        /// </summary>
        private float SpectrumGeometryWeightFor(int cascade, float footprintM, float distanceM, float depth)
        {
            float lambdaMin = SpectrumLambdaMin(cascade);
            float fadeStart = 400f;
            float fadeEnd = 10000f;
            if (cascade == 1)
            {
                fadeStart = 400f;
                fadeEnd = 2500f;
            }
            else if (cascade == 2)
            {
                fadeStart = 150f;
                fadeEnd = 1500f;
            }
            float footprintFade = 1f - math.smoothstep(0.5f * lambdaMin, 1.5f * lambdaMin, footprintM);
            float lodBias = math.max(oceanSpectrumLodBias, 0.01f);
            float distanceFade = 1f - math.smoothstep(fadeStart * lodBias, fadeEnd * lodBias, distanceM);
            return footprintFade * distanceFade * CascadeShallowWeight(lambdaMin, depth);
        }

        /// <summary>
        /// Normal LOD weight (c0..c5: normals only). c0-c2 use a rich 1.5..3.0 lambdaMin
        /// footprint fade; c3-c5 use 1.0..3.5 lambdaMin so micro detail reaches much
        /// farther before the analytic SlopeVariance roughness carry takes over.
        /// Distance fade times lodBias: c0 400..15000, c1 400..5000, c2 200..3000,
        /// c3 120..2500, c4 80..1500, c5 40..800; shallow weight.
        /// </summary>
        private float SpectrumNormalWeightFor(int cascade, float footprintM, float distanceM, float depth)
        {
            float lambdaMin = SpectrumLambdaMin(cascade);
            float fadeStart = 400f;
            float fadeEnd = 15000f;
            if (cascade == 1)
            {
                fadeStart = 400f;
                fadeEnd = 5000f;
            }
            else if (cascade == 2)
            {
                fadeStart = 200f;
                fadeEnd = 3000f;
            }
            else if (cascade == 3)
            {
                fadeStart = 120f;
                fadeEnd = 2500f;
            }
            else if (cascade == 4)
            {
                fadeStart = 80f;
                fadeEnd = 1500f;
            }
            else if (cascade == 5)
            {
                fadeStart = 40f;
                fadeEnd = 800f;
            }
            // c0-c2 carry the visible wind/ripple faceting and use a rich 1.5..3.0 lambdaMin fade.
            // c3-c5 are sub-centimetre micro normals (only ~5-10 texels per lambdaMin) and at the
            // rich fade they alias into a coherent moire/dash band; they use a 0.25..0.5 lambdaMin
            // cutoff. Their lost slope energy still reaches the roughness carry (SlopeVariance).
            float footprintStart = cascade >= 3 ? 1.0f * lambdaMin : 1.5f * lambdaMin;
            float footprintEnd = cascade >= 3 ? 3.5f * lambdaMin : 3.0f * lambdaMin;
            float footprintFade = 1f - math.smoothstep(footprintStart, footprintEnd, footprintM);
            float lodBias = math.max(oceanSpectrumLodBias, 0.01f);
            float distanceFade = 1f - math.smoothstep(fadeStart * lodBias, fadeEnd * lodBias, distanceM);
            return footprintFade * distanceFade * CascadeShallowWeight(lambdaMin, depth);
        }

        /// <summary>Periodic world-anchored cascade UV with a half-texel centre offset.</summary>
        private static float2 SpectrumUv(float2 worldXZ, float tile, float halfTexel)
        {
            float invTile = 1f / math.max(tile, 1e-3f);
            return new float2(math.frac(worldXZ.x * invTile + halfTexel),
                math.frac(worldXZ.y * invTile + halfTexel));
        }

        /// <summary>
        /// World-space tile origin offset per cascade (metres), mirroring
        /// OceanSpectrumCascades.TileOriginFraction. Removes the c0/c1 clamp-sampler wrap
        /// seam near the camera by moving it to half a tile out and decorrelates the tile
        /// phases; no extra taps on the hot path.
        /// </summary>
        private static float2 SpectrumOriginXZ(int cascade, float tile)
        {
            float2 f = new float2(0.283f, 0.711f);
            if (cascade == 0) f = new float2(0.500f, 0.500f);
            else if (cascade == 1) f = new float2(0.371f, 0.643f);
            else if (cascade == 2) f = new float2(0.719f, 0.183f);
            else if (cascade == 3) f = new float2(0.127f, 0.437f);
            else if (cascade == 4) f = new float2(0.593f, 0.829f);
            return f * math.max(tile, 1e-3f);
        }

        /// <summary>Cascade displacement sample at rest coordinate x0: (Dx, Dz, J, 0); c0..c2 only (details are normal-only).</summary>
        private float4 SampleSpectrumDisp(int cascade, float2 x0)
        {
            float2 specPos;
            if (cascade == 1)
            {
                specPos = SpectrumLocalXZ(x0, SpectrumXform(1)) - SpectrumOriginXZ(1, oceanSpectrumTile1);
                return oceanSpectrumDisp1.SampleLevel(SpectrumUv(specPos, oceanSpectrumTile1, oceanSpectrumHalfTexel1), 0f);
            }
            if (cascade == 2)
            {
                specPos = SpectrumLocalXZ(x0, SpectrumXform(2)) - SpectrumOriginXZ(2, oceanSpectrumTile2);
                return oceanSpectrumDisp2.SampleLevel(SpectrumUv(specPos, oceanSpectrumTile2, oceanSpectrumHalfTexel2), 0f);
            }
            specPos = SpectrumLocalXZ(x0, SpectrumXform(0)) - SpectrumOriginXZ(0, oceanSpectrumTile0);
            return oceanSpectrumDisp0.SampleLevel(SpectrumUv(specPos, oceanSpectrumTile0, oceanSpectrumHalfTexel0), 0f);
        }

        /// <summary>Cascade surface sample at rest coordinate x0: (h, nsx, nsz, fold).</summary>
        private float4 SampleSpectrumSurf(int cascade, float2 x0)
        {
            float2 specPos;
            if (cascade == 1)
            {
                specPos = SpectrumLocalXZ(x0, SpectrumXform(1)) - SpectrumOriginXZ(1, oceanSpectrumTile1);
                return oceanSpectrumSurf1.SampleLevel(SpectrumUv(specPos, oceanSpectrumTile1, oceanSpectrumHalfTexel1), 0f);
            }
            if (cascade == 2)
            {
                specPos = SpectrumLocalXZ(x0, SpectrumXform(2)) - SpectrumOriginXZ(2, oceanSpectrumTile2);
                return oceanSpectrumSurf2.SampleLevel(SpectrumUv(specPos, oceanSpectrumTile2, oceanSpectrumHalfTexel2), 0f);
            }
            if (cascade == 3)
            {
                specPos = SpectrumLocalXZ(x0, SpectrumXform(3)) - SpectrumOriginXZ(3, oceanSpectrumTile3);
                return oceanSpectrumSurf3.SampleLevel(SpectrumUv(specPos, oceanSpectrumTile3, oceanSpectrumHalfTexel3), 0f);
            }
            if (cascade == 4)
            {
                specPos = SpectrumLocalXZ(x0, SpectrumXform(4)) - SpectrumOriginXZ(4, oceanSpectrumTile4);
                return oceanSpectrumSurf4.SampleLevel(SpectrumUv(specPos, oceanSpectrumTile4, oceanSpectrumHalfTexel4), 0f);
            }
            if (cascade == 5)
            {
                specPos = SpectrumLocalXZ(x0, SpectrumXform(5)) - SpectrumOriginXZ(5, oceanSpectrumTile5);
                return oceanSpectrumSurf5.SampleLevel(SpectrumUv(specPos, oceanSpectrumTile5, oceanSpectrumHalfTexel5), 0f);
            }
            specPos = SpectrumLocalXZ(x0, SpectrumXform(0)) - SpectrumOriginXZ(0, oceanSpectrumTile0);
            return oceanSpectrumSurf0.SampleLevel(SpectrumUv(specPos, oceanSpectrumTile0, oceanSpectrumHalfTexel0), 0f);
        }

        /// <summary>
        /// Two-step fixed-point displacement solve x0 = worldXZ - D(x0), using the
        /// attenuation weights at the ray's world XZ. D = sum_c w_c*Disp_c(x0);
        /// Jprod = product_c lerp(1, J_c, w_c); D *= smoothstep(-0.15, 0.20, Jprod);
        /// |D| is clamped to oceanSpectrumDispBound. Exactly two iterations, used at the hit.
        /// </summary>
        private float2 SolveSpectrumX0(float2 worldXZ, float footprintM, float distanceM, float depth,
            out float jacobianOut)
        {
            float w0 = SpectrumGeometryWeightFor(0, footprintM, distanceM, depth);
            float w1 = SpectrumGeometryWeightFor(1, footprintM, distanceM, depth);
            float w2 = SpectrumGeometryWeightFor(2, footprintM, distanceM, depth);
            float bound = math.max(oceanSpectrumDispBound, 0f);
            float2 x0 = worldXZ;
            float jacobian = 1f;
            for (int iter = 0; iter < 2; iter++)
            {
                float2 disp = new float2(0f);
                float jp = 1f;
                if (w0 > 0f)
                {
                    float4 d0 = SampleSpectrumDisp(0, x0);
                    disp += w0 * d0.xy;
                    jp *= math.lerp(1f, d0.z, w0);
                }
                if (w1 > 0f)
                {
                    float4 d1 = SampleSpectrumDisp(1, x0);
                    disp += w1 * d1.xy;
                    jp *= math.lerp(1f, d1.z, w1);
                }
                if (w2 > 0f)
                {
                    float4 d2 = SampleSpectrumDisp(2, x0);
                    disp += w2 * d2.xy;
                    jp *= math.lerp(1f, d2.z, w2);
                }
                jacobian = jp;
                float dispFade = math.smoothstep(-0.15f, 0.20f, jp);
                disp *= dispFade;
                float len = math.length(disp);
                if (len > bound && len > 1e-8f) disp *= bound / len;
                x0 = worldXZ - disp;
            }
            jacobianOut = jacobian;
            return x0;
        }

        /// <summary>
        /// Trace-only height field for spectrum modes. Geometry cascades c0..c2 (all three
        /// geometric bands: c2 is restored to the trace so 0.5-5 m ripples displace the
        /// silhouette and crests), one fixed-point displacement iteration shared with the
        /// height solve. The hit uses the full two-iteration c0..c2 solve in
        /// SpectrumShadeField; this cheap path is only for the march. Includes FLIP feedback
        /// eta and the LOD/shallow weights.
        /// </summary>
        private float SpectrumTraceHeightAt(float2 worldXZ, float2 simXZ, float seaTime,
            float footprintM, float distanceM)
        {
            float shoreElev;
            float depth = SampleShallowDepth(worldXZ, out shoreElev);
            float g0 = SpectrumGeometryWeightFor(0, footprintM, distanceM, depth);
            float g1 = SpectrumGeometryWeightFor(1, footprintM, distanceM, depth);
            // Low tier drops c2 from the trace (0.5-5 m ripples stay in hit normals/foam);
            // Medium/High trace all three geometric cascades so ripples displace the crests.
            float g2 = oceanTier >= 1 ? SpectrumGeometryWeightFor(2, footprintM, distanceM, depth) : 0f;
            float2 x0 = worldXZ;
            if (g0 > 0f || g1 > 0f || g2 > 0f)
            {
                float2 disp = new float2(0f);
                float jp = 1f;
                if (g0 > 0f)
                {
                    float4 d0 = SampleSpectrumDisp(0, x0);
                    disp += g0 * d0.xy;
                    jp *= math.lerp(1f, d0.z, g0);
                }
                if (g1 > 0f)
                {
                    float4 d1 = SampleSpectrumDisp(1, x0);
                    disp += g1 * d1.xy;
                    jp *= math.lerp(1f, d1.z, g1);
                }
                if (g2 > 0f)
                {
                    float4 d2 = SampleSpectrumDisp(2, x0);
                    disp += g2 * d2.xy;
                    jp *= math.lerp(1f, d2.z, g2);
                }
                float dispFade = math.smoothstep(-0.15f, 0.20f, jp);
                disp *= dispFade;
                float bound = math.max(oceanSpectrumDispBound, 0f);
                float len = math.length(disp);
                if (len > bound && len > 1e-8f) disp *= bound / len;
                x0 = worldXZ - disp;
            }
            float h = 0f;
            if (g0 > 0f) h += g0 * SampleSpectrumSurf(0, x0).x;
            if (g1 > 0f) h += g1 * SampleSpectrumSurf(1, x0).x;
            if (g2 > 0f) h += g2 * SampleSpectrumSurf(2, x0).x;
            h += SampleSimField(simXZ).x;
            h += ShoreSwashHeight(worldXZ, h, math.max(oceanSeaAmp0, 1e-3f), seaTime, shoreElev, depth);
            return h;
        }

        /// <summary>
        /// Merged spectrum hit field: one two-iteration c0..c2 displacement solve and one
        /// set of surf samples feed height, displaced normal, fold, slope and analytic
        /// roughness carry. Normal cascades are sampled only when their LOD weight is
        /// non-zero, so distant pixels skip the micro-detail fetches entirely. Includes
        /// FLIP feedback height/slopes and shallow depth output.
        /// </summary>
        private float SpectrumShadeField(float2 worldXZ, float seaTime, float tHit,
            float pixelAngle, float footprintM, float distanceM, float4 simSample, out float3 normal,
            out float2 slopeOut, out float foldOut, out float foldCoreOut, out float foldMicroOut,
            out float detailVar, out float jacobianOut, out float depthOut, out float shoreElevOut)
        {
            float shoreElev;
            float depth = SampleShallowDepth(worldXZ, out shoreElev);
            depthOut = depth;
            shoreElevOut = shoreElev;
            float2 x0 = SolveSpectrumX0(worldXZ, footprintM, distanceM, depth, out jacobianOut);
            float g0 = SpectrumGeometryWeightFor(0, footprintM, distanceM, depth);
            float g1 = SpectrumGeometryWeightFor(1, footprintM, distanceM, depth);
            float g2 = SpectrumGeometryWeightFor(2, footprintM, distanceM, depth);
            float w0 = SpectrumNormalWeightFor(0, footprintM, distanceM, depth);
            float w1 = SpectrumNormalWeightFor(1, footprintM, distanceM, depth);
            float w2 = SpectrumNormalWeightFor(2, footprintM, distanceM, depth);
            float ng = math.max(oceanSpectrumNormalGain, 0f);
            float ng2 = ng * ng;
            float d0 = 1f - w0;
            float d1 = 1f - w1;
            float d2 = 1f - w2;
            detailVar = ng2 * (d0 * d0 * math.max(oceanSpectrumSlopeVar0, 0f)
                + d1 * d1 * math.max(oceanSpectrumSlopeVar1, 0f)
                + d2 * d2 * math.max(oceanSpectrumSlopeVar2, 0f));
            float h = 0f;
            float nsx = 0f;
            float nsz = 0f;
            float foldCore = 0f;
            float foldMicro = 0f;
            if (w0 > 0f || g0 > 0f)
            {
                float4 s0 = SampleSpectrumSurf(0, x0);
                h += g0 * s0.x;
                nsx += w0 * s0.y * ng;
                nsz += w0 * s0.z * ng;
                foldCore = math.max(foldCore, s0.w * g0);
            }
            if (w1 > 0f || g1 > 0f)
            {
                float4 s1 = SampleSpectrumSurf(1, x0);
                h += g1 * s1.x;
                nsx += w1 * s1.y * ng;
                nsz += w1 * s1.z * ng;
                foldCore = math.max(foldCore, s1.w * g1);
            }
            if (w2 > 0f || g2 > 0f)
            {
                float4 s2 = SampleSpectrumSurf(2, x0);
                h += g2 * s2.x;
                nsx += w2 * s2.y * ng;
                nsz += w2 * s2.z * ng;
                foldMicro = s2.w * g2;
            }
            // c3-c5 are normal-only: use Surf.yz only, and only fetch when the LOD weight is
            // non-zero (the analytic roughness carry below still accounts for faded detail).
            // The host sends oceanSpectrumDetailEnabled as a count (0, 1, 2, 3).
            if (oceanSpectrumDetailEnabled >= 1)
            {
                float wn3 = SpectrumNormalWeightFor(3, footprintM, distanceM, depth);
                if (wn3 > 0f)
                {
                    float4 s3 = SampleSpectrumSurf(3, x0);
                    nsx += wn3 * s3.y * ng;
                    nsz += wn3 * s3.z * ng;
                }
                float d3 = 1f - wn3;
                detailVar += ng2 * d3 * d3 * math.max(oceanSpectrumSlopeVar3, 0f);
            }
            if (oceanSpectrumDetailEnabled >= 2)
            {
                float wn4 = SpectrumNormalWeightFor(4, footprintM, distanceM, depth);
                if (wn4 > 0f)
                {
                    float4 s4 = SampleSpectrumSurf(4, x0);
                    nsx += wn4 * s4.y * ng;
                    nsz += wn4 * s4.z * ng;
                }
                float d4 = 1f - wn4;
                detailVar += ng2 * d4 * d4 * math.max(oceanSpectrumSlopeVar4, 0f);
            }
            if (oceanSpectrumDetailEnabled >= 3)
            {
                float wn5 = SpectrumNormalWeightFor(5, footprintM, distanceM, depth);
                if (wn5 > 0f)
                {
                    float4 s5 = SampleSpectrumSurf(5, x0);
                    nsx += wn5 * s5.y * ng;
                    nsz += wn5 * s5.z * ng;
                }
                float d5 = 1f - wn5;
                detailVar += ng2 * d5 * d5 * math.max(oceanSpectrumSlopeVar5, 0f);
            }
            // Feedback height/slopes (spectrum modes use oceanSimField as feedback only).
            h += simSample.x;
            h += ShoreSwashHeight(worldXZ, h, math.max(oceanSeaAmp0, 1e-3f), seaTime, shoreElev, depth);
            nsx -= simSample.y;
            nsz -= simSample.z;
            slopeOut = new float2(-nsx, -nsz);
            foldOut = math.saturate(math.max(foldCore, foldMicro));
            foldCoreOut = math.saturate(foldCore);
            foldMicroOut = math.saturate(foldMicro);
            normal = math.normalize(new float3(nsx, 1f, nsz));
            return h;
        }


        /// <summary>Traced-height field used for the camera-inside test and field-at helper.</summary>
        private float OceanHeight(float2 worldXZ, float2 simXZ, float seaTime,
            float footprintM, float distanceM)
        {
            return SpectrumTraceHeightAt(worldXZ, simXZ, seaTime, footprintM, distanceM);
        }

        /// <summary>F(p) = p.y - oceanLevel - H(p.xz) along the ray at parameter t (height residual, not a distance).</summary>
        private float OceanFieldAt(float3 origin, float3 dir, float t, float s0, float seaTime,
            float pixelAngle)
        {
            float2 q = new float2(origin.x + dir.x * t, origin.z + dir.z * t);
            float2 qSim = SimAnchoredXZ(origin, dir, t);
            float footprintM = t * pixelAngle / math.max(0.15f, math.abs(dir.y));
            float distanceM = t * math.max(math.length(new float2(dir.x, dir.z)), 0.01f);
            return s0 + dir.y * t - SpectrumTraceHeightAt(q, qSim, seaTime, footprintM, distanceM);
        }

        /// <summary>
        /// First-crossing heightfield march constants. F is a signed height residual, not
        /// a metric SDF: |F| alone oversteps on steep faces, and a conservative 0.35*|F|
        /// step stalls at grazing incidence until the budget is gone. The march therefore
        /// uses a relaxed base step, a bounded secant step only while the ray has
        /// clearance (&gt; 0.8 m), a 0.08 m isolation scan when a wide step crosses (the
        /// refiner closes the sub-bracket), and strict sign crossings. Budgets are per
        /// branch; all are bounded.
        /// </summary>
        private const float SeaSdfStepScale = 1.0f;
        private const float SeaSdfMinStep = 0.001f;
        private const float SeaSdfMinStepRel = 0.00001f;
        private const float SeaSdfSecantGamma = 0.75f;
        private const float SeaSdfSecMaxStep = 1.0f;
        private const float SeaSdfAccelClear = 0.8f;
        private const float SeaSdfIsolateDt = 0.08f;
        private const float SeaSdfStepCapUp = 16f;
        private const int SeaSdfBudgetUp = 384;
        private const int SeaSdfBudgetInside = 384;

        /// <summary>Final regula falsi with bisection guard for a sign-changing bracket.</summary>
        private bool RefineOceanHit(float3 origin, float3 dir, float s0, float seaTime,
            float pixelAngle, float ta, float fa, float tb, float fb, float tMax, out float tHit)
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
            for (int i = 0; i < 12; i++)
            {
                float den = fa - fb;
                float t;
                if ((i % 3) == 2 || math.abs(den) < 1e-7f)
                    t = 0.5f * (ta + tb);
                else
                    t = ta + (tb - ta) * fa / den;
                if (!(t > ta) || !(t < tb)) t = 0.5f * (ta + tb);
                float f = OceanFieldAt(origin, dir, t, s0, seaTime, pixelAngle);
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
            float pixelAngle, float tStart, float fStart, float tBound, bool isInside,
            int budget, float stepCap, float tMax, out float tHit)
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
                float fNew = OceanFieldAt(origin, dir, tNew, s0, seaTime, pixelAngle);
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
                            float qF = OceanFieldAt(origin, dir, qT, s0, seaTime, pixelAngle);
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
                    return RefineOceanHit(origin, dir, s0, seaTime, pixelAngle, aT, aF, bT, bF, tMax,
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
            float pixelAngle, float f0, float tMax, out float tHit)
        {
            tHit = 0f;
            float f = f0;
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
            return MarchOceanFirstCrossing(origin, dir, s0, seaTime, pixelAngle, 0f, f, tBound, true,
                SeaSdfBudgetInside, SeaSdfStepCapUp, tMax, out tHit);
        }

        /// <summary>
        /// First hit from air for level and upward rays (a crest can tower above the eye).
        /// When the camera starts above the global height bound, no upward hit is possible.
        /// </summary>
        private bool TraceOceanFromAir(float3 origin, float3 dir, float s0, float seaTime,
            float pixelAngle, float f0, float tMax, out float tHit)
        {
            tHit = 0f;
            float f = f0;
            if (f <= SeaHitTolAbs) { tHit = 0f; return true; }
            float tBound = tMax;
            if (dir.y > 1e-5f)
            {
                float tAbove = (oceanHeightMax - s0) / dir.y;
                if (!(tAbove > 0f)) return false;
                tBound = math.min(tMax, tAbove);
            }
            return MarchOceanFirstCrossing(origin, dir, s0, seaTime, pixelAngle, 0f, f, tBound, false,
                SeaSdfBudgetUp, SeaSdfStepCapUp, tMax, out tHit);
        }

        /// <summary>
        /// Signed-heightfield first-crossing trace. From air, the amplitude slab seeds the
        /// march at the upper height bound (skipping empty air); from water it traces the
        /// first exit. First crossing is isolated and refined; a bounded march that runs
        /// out of budget returns miss rather than a later root. Convergence:
        /// |F| &lt;= 0.002 + 2e-4 t. No camera-below-surface rejection.
        /// </summary>
        private bool TraceOcean(float3 origin, float3 dir, float seaTime, float pixelAngle,
            float f0, float tMax, out float tHit)
        {
            tHit = 0f;
            float s0 = origin.y - oceanLevel;
            if (f0 < 0f)
                return TraceOceanFromInside(origin, dir, s0, seaTime, pixelAngle, f0, tMax, out tHit);
            if (dir.y >= -1e-5f)
            {
                // An upward/level ray can hit a crest only if the eye is not above the
                // global height bound. Otherwise this is the fast no-hit case.
                if (s0 > oceanHeightMax + 0.001f) return false;
                return TraceOceanFromAir(origin, dir, s0, seaTime, pixelAngle, f0, tMax, out tHit);
            }
            float invDown = 1f / -dir.y;
            // Far horizon rays: past the c1 geometry fade (2500 m * lodBias) only c0
            // (+ feedback) remains. Seed the slab at that smaller local max instead of the
            // full c1/c2 envelope so the empty upper slab does not burn the downward budget
            // (which left horizon miss bars).
            float topBound = oceanHeightMax;
            // Low tier gets a shorter downward march budget; Medium/High keep the 320-step
            // budget that removed the horizon miss bars (176 left sky-coloured horizon dashes;
            // 256 is clean).
            int downBudget = oceanTier <= 0 ? 256 : 320;
            float tMean = s0 * invDown;
            float farStart = 3000f * math.max(oceanSpectrumLodBias, 1f);
            if (tMean > farStart)
            {
                float localMax = oceanSpectrumFarHeightBound;
                if (oceanSimEnabled == 1) localMax += oceanSimBound;
                topBound = math.min(oceanHeightMax, localMax + 0.01f);
            }
            float ta = math.max(0f, (s0 - topBound) * invDown);
            float tb = math.min(tMax, (s0 - oceanHeightMin) * invDown);
            if (tb <= ta) return false;

            float fa = OceanFieldAt(origin, dir, ta, s0, seaTime, pixelAngle);
            if (fa < 0f)
            {
                return TraceOceanFromInside(origin, dir, s0, seaTime, pixelAngle, fa, tMax, out tHit);
            }
            return MarchOceanFirstCrossing(origin, dir, s0, seaTime, pixelAngle, ta, fa, tb, false,
                downBudget, 1e30f, tMax, out tHit);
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
            // The deep scatter colour is already the bright, light-driven body used above
            // water; from inside the medium it is the volume in-scatter directly (no extra
            // 3x lift, which was calibrated for the old small water-deep colour).
            return oceanDeepColor.rgb * lightTerm;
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
        /// Rough sky reflection: 4 offset LUT taps around the mirror direction, blended toward
        /// the crisp sample by roughness. Used for distant/wind-roughened water so the far field
        /// stops reading as a perfect mirror while the near reflection stays sharp. Returns the
        /// crisp sky when roughness <= 0 (exact legacy arithmetic).
        /// </summary>
        private float3 SampleOceanSkyReflection(float3 reflectionDir, float roughness)
        {
            float3 crisp = SampleOceanSkyView(reflectionDir);
            float r = math.saturate(roughness);
            if (r <= 0.001f) return crisp;
            float3 up = new float3(0f, 1f, 0f);
            float3 tangent = math.cross(reflectionDir, up);
            float tl = math.length(tangent);
            if (tl < 1e-4f) tangent = new float3(1f, 0f, 0f);
            else tangent = tangent / tl;
            float3 bitangent = math.cross(reflectionDir, tangent);
            float spread = 0.06f + 0.20f * r;
            float3 b1 = SampleOceanSkyView(math.normalize(reflectionDir + tangent * spread + bitangent * (spread * 0.6f)));
            float3 b2 = SampleOceanSkyView(math.normalize(reflectionDir - tangent * spread + bitangent * (spread * 0.6f)));
            float3 b3 = SampleOceanSkyView(math.normalize(reflectionDir + tangent * (spread * 0.5f) - bitangent * spread));
            float3 b4 = SampleOceanSkyView(math.normalize(reflectionDir - tangent * (spread * 0.5f) - bitangent * spread));
            float3 blurred = (crisp * 2f + b1 + b2 + b3 + b4) * (1f / 6f);
            return math.lerp(crisp, blurred, r);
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

        /// <summary>
        /// Samples the sun-projected cloud light-depth map at a world-space surface point.
        /// Mirrors SDFShader3D.SampleAtmosphereCloudShadow: the map is built for the
        /// reference plane world y=0 and centred on the camera XZ, so the hit is projected
        /// along the sun direction onto that plane. Returns 1 when disabled, off-map or the
        /// sun is at/below the horizon.
        /// </summary>
        private float SampleOceanCloudShadow(float3 worldPos, float3 lightDir)
        {
            if (cloudShadowEnabled == 0) return 1f;
            SDFWorldDTO world = worldData[0];
            if (lightDir.y <= 0.005f) return 1f;
            float3 projected = worldPos + lightDir * ((0f - worldPos.y) / lightDir.y);
            float2 center = new float2(world.cameraOrigin.x, world.cameraOrigin.z);
            float2 uv = (new float2(projected.x, projected.z) - center) / 16000f + new float2(0.5f);
            if (uv.x < 0f || uv.x > 1f || uv.y < 0f || uv.y > 1f) return 1f;
            float transmittance = atmosphereCloudShadow.SampleLevel(uv, 0f).r;
            return math.lerp(1f, transmittance, math.saturate(cloudShadowStrength));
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
        /// Schlick Fresnel for water: F0 + (1 - F0)(1 - cos)^5, capped at oceanFresnelCap
        /// (0.55 old Seascape cap, 0.70 for Crest-like grazing reflection).
        /// </summary>
        private float FresnelWater(float cosTheta)
        {
            float c = math.saturate(cosTheta);
            float m = 1f - c;
            float m2 = m * m;
            return math.min(SeaF0 + (1f - SeaF0) * m2 * m2 * m,
                math.clamp(oceanFresnelCap, 0.05f, 1f));
        }

        /// <summary>Mirror direction for a camera ray; reflected elevation is clamped to the sky LUT horizon.</summary>
        private float3 ReflectionDirection(float3 rayDir, float3 normal)
        {
            float3 r = math.normalize(rayDir - 2f * math.dot(rayDir, normal) * normal);
            r.y = math.max(r.y, 0.02f);
            return math.normalize(r);
        }

        /// <summary>
        /// Trilinear sample of the 32^3 atmosphere aerial-perspective LUT, matching
        /// SkyDetailShader.SampleAerial so reflected-hit haze agrees with the direct view.
        /// </summary>
        private float4 SampleOceanAerial(float3 uvw)
        {
            float fx = uvw.x * SeaAerialSize - 0.5f;
            float fy = uvw.y * SeaAerialSize - 0.5f;
            float fz = uvw.z * SeaAerialSize - 0.5f;
            int x0 = (int)math.floor(fx);
            int y0 = (int)math.floor(fy);
            int z0 = (int)math.floor(fz);
            float tx = fx - x0;
            float ty = fy - y0;
            float tz = fz - z0;
            int x1 = math.clamp(x0 + 1, 0, SeaAerialSize - 1);
            int y1 = math.clamp(y0 + 1, 0, SeaAerialSize - 1);
            int z1 = math.clamp(z0 + 1, 0, SeaAerialSize - 1);
            x0 = math.clamp(x0, 0, SeaAerialSize - 1);
            y0 = math.clamp(y0, 0, SeaAerialSize - 1);
            z0 = math.clamp(z0, 0, SeaAerialSize - 1);
            float4 c000 = oceanAerialPerspective[new int3(x0, y0, z0)];
            float4 c100 = oceanAerialPerspective[new int3(x1, y0, z0)];
            float4 c010 = oceanAerialPerspective[new int3(x0, y1, z0)];
            float4 c110 = oceanAerialPerspective[new int3(x1, y1, z0)];
            float4 c001 = oceanAerialPerspective[new int3(x0, y0, z1)];
            float4 c101 = oceanAerialPerspective[new int3(x1, y0, z1)];
            float4 c011 = oceanAerialPerspective[new int3(x0, y1, z1)];
            float4 c111 = oceanAerialPerspective[new int3(x1, y1, z1)];
            float4 c00 = math.lerp(c000, c100, tx);
            float4 c10 = math.lerp(c010, c110, tx);
            float4 c01 = math.lerp(c001, c101, tx);
            float4 c11 = math.lerp(c011, c111, tx);
            return math.lerp(math.lerp(c00, c10, ty), math.lerp(c01, c11, ty), tz);
        }

        private static bool SeaAerialFinite(float value)
        {
            return math.abs(value) < 1e30f;
        }

        private static bool SeaAerialFinite(float3 value)
        {
            return SeaAerialFinite(value.x) && SeaAerialFinite(value.y) && SeaAerialFinite(value.z);
        }

        private static bool SeaAerialFinite(float4 value)
        {
            return SeaAerialFinite(value.x) && SeaAerialFinite(value.y) && SeaAerialFinite(value.z)
                && SeaAerialFinite(value.w);
        }

        /// <summary>
        /// One validated screen-space neighbour tap for SSR roughness blur: the sample must
        /// still hit captured geometry facing the reflected ray at roughly the accepted hit's
        /// distance and full material coverage. Returns (colour, 0) on any failure so the
        /// caller's weighted average drops the tap instead of smearing unrelated geometry.
        /// </summary>
        private float4 SampleSsrBlurTap(float2 tapPx, float3 dir, float depthSpan, float expectedDist)
        {
            if (tapPx.x < 1f || tapPx.y < 1f || tapPx.x > width - 2f || tapPx.y > height - 2f)
                return new float4(0f, 0f, 0f, 0f);
            float2 tuv = tapPx / new float2(width, height);
            float4 d = oceanDepthBeforeTex.SampleLevel(tuv, 0f);
            if (math.dot(d.gba, d.gba) <= 0.01f || math.dot(d.gba, -dir) <= 0.02f)
                return new float4(0f, 0f, 0f, 0f);
            if (math.abs(d.r * depthSpan - expectedDist) > math.max(1.5f, 0.10f * expectedDist))
                return new float4(0f, 0f, 0f, 0f);
            if (oceanMaterialBeforeTex.SampleLevel(tuv, 0f).w < 0.85f)
                return new float4(0f, 0f, 0f, 0f);
            float3 c = oceanColorBeforeTex.SampleLevel(tuv, 0f).rgb;
            c = math.min(math.max(c, new float3(0f)), new float3(8f));
            return new float4(c, 1f);
        }

        /// <summary>
        /// Screen-space reflection trace against the pre-water SDF snapshot (SDF-depth SSR).
        /// Marches the mirror ray in world space, projects each sample back to screen space and
        /// compares its camera distance with the pre-water depth (ray length, not view-Z). A
        /// crossing is accepted only when the ray point is within a distance-scaled thickness slab
        /// of the captured surface and the hit normal faces the ray, which rejects ground/seabed
        /// seen through the water and distant overlaps. Returns the pre-water base radiance of the
        /// hit; confidence is 0 when the ray escapes the screen, only crosses sky, or fails the
        /// tests (the caller keeps the sky-LUT reflection). Roughness and screen-edge fades are
        /// folded into the confidence so rough/storm water stays sky-like.
        /// </summary>
        private float3 TraceScreenSpaceReflection(float3 pos, float3 normal, float3 reflectionDir,
            float roughness, float tHit, out float confidence, out float hitDistance, out float stepsTaken,
            out float2 hitUv, out float hitSceneDist)
        {
            confidence = 0f;
            hitDistance = 0f;
            stepsTaken = 0f;
            hitUv = new float2(0f);
            hitSceneDist = 0f;
            if (oceanSsrEnabled == 0 || oceanSsrSceneGeometry == 0 || oceanSsrStrength <= 0f)
                return new float3(0f);
            SDFWorldDTO world = worldData[0];
            float depthSpan = math.max(world.farPlane - world.nearPlane, 1e-4f);
            float maxDist = math.clamp(oceanSsrMaxDistanceM, 10f, 2000f);
            float aspectR = width / math.max(height, 1f);
            // Rough water must not become a mirror: fade the hit out over the same roughness
            // range the sky-LUT blur already uses (0.35 default -> about 0.72 near the camera).
            float roughFade = 1f - 0.65f * math.saturate(roughness * 1.35f);
            if (roughFade <= 0.02f) return new float3(0f);

            float3 origin = world.cameraOrigin;
            float3 dir = math.normalize(reflectionDir);
            // Start just off the surface so the water pixel never self-hits; the start scales a
            // little with distance so far-water depth precision never trips a false crossing.
            float tStart = math.max(0.25f, 0.004f * tHit);
            float3 start = pos + normal * math.max(0.03f, 0.5f * tStart);
            // Exponential world-space spacing with a fixed step count: the last sample lands on
            // maxDist and the 4-step bisection below refines the first crossing.
            const int maxSteps = 28;
            float growth = math.pow(maxDist / tStart, 1f / (float)(maxSteps - 1));
            float t = tStart;
            float prevT = 0f;
            // Signed "ray behind surface" distance at the previous sample; a sky sample counts as
            // far in front so entering a silhouette reads as a crossing.
            float prevDelta = -1e9f;
            bool found = false;
            float foundT = 0f;
            float foundEdge = 0f;
            float foundThickness = 0f;
            for (int i = 0; i < maxSteps; i++)
            {
                if (i > 0) t *= growth;
                float3 p = start + dir * t;
                float3 rel = p - origin;
                float z = math.dot(rel, world.camForward);
                if (z <= 0.05f) break;
                float ndcX = math.dot(rel, world.camRight) / (z * aspectR * world.camScreenDist);
                float ndcY = math.dot(rel, world.camUp) / (z * world.camScreenDist);
                if (ndcX < -1f || ndcX > 1f || ndcY < -1f || ndcY > 1f) break;
                stepsTaken = (float)(i + 1);
                float2 screen = new float2((ndcX * 0.5f + 0.5f) * width, (ndcY * 0.5f + 0.5f) * height);
                int tx = (int)math.floor(math.clamp(screen.x, 0f, width - 1f));
                int ty = (int)math.floor(math.clamp(screen.y, 0f, height - 1f));
                float4 d = oceanDepthBeforeTex[new int2(tx, ty)];
                float3 hitN = d.gba;
                if (math.dot(hitN, hitN) <= 0.01f)
                {
                    // Sky: the ray is above the captured geometry here; keep marching.
                    prevDelta = -1e9f;
                    prevT = t;
                    continue;
                }
                float sceneDist = d.r * depthSpan;
                float rayDist = math.length(rel);
                float delta = rayDist - sceneDist;
                float thickness = math.max(0.6f, 0.08f * sceneDist);
                float facing = math.dot(hitN, -dir);
                // A crossing is either a sign change between samples (the exponential step can
                // jump over a far hill; the thickness slab is validated after bisection) or a
                // sample already inside the thin slab after passing another surface. Deep
                // behind-surface samples with a behind previous sample are overlaps -> skip.
                bool entering = prevDelta <= 0f && delta > 0f;
                bool inSlab = prevDelta > 0f && delta > 0f && delta < thickness;
                if ((entering || inSlab) && facing > 0.02f)
                {
                    found = true;
                    foundT = t;
                    foundEdge = math.min(math.min(screen.x, width - screen.x), math.min(screen.y, height - screen.y));
                    foundThickness = thickness;
                    break;
                }
                prevDelta = facing > 0.02f ? delta : -1e9f;
                prevT = t;
            }
            if (!found) return new float3(0f);

            // Bisection between the last non-hit sample and the hit sample (same predicate) so the
            // look-up pixel is stable frame to frame instead of snapping between step endpoints.
            float lo = prevT;
            float hi = foundT;
            float2 hitScreen = new float2(0f);
            bool haveScreen = false;
            for (int k = 0; k < 4; k++)
            {
                float mid = 0.5f * (lo + hi);
                float3 p = start + dir * mid;
                float3 rel = p - origin;
                float z = math.dot(rel, world.camForward);
                if (z <= 0.05f) break;
                float ndcX = math.dot(rel, world.camRight) / (z * aspectR * world.camScreenDist);
                float ndcY = math.dot(rel, world.camUp) / (z * world.camScreenDist);
                float2 screen = new float2((ndcX * 0.5f + 0.5f) * width, (ndcY * 0.5f + 0.5f) * height);
                int tx = (int)math.floor(math.clamp(screen.x, 0f, width - 1f));
                int ty = (int)math.floor(math.clamp(screen.y, 0f, height - 1f));
                float4 d = oceanDepthBeforeTex[new int2(tx, ty)];
                float3 hitN = d.gba;
                float sceneDist = d.r * depthSpan;
                float rayDist = math.length(rel);
                bool crossed = math.dot(hitN, hitN) > 0.01f && rayDist > sceneDist + 0.02f;
                if (crossed)
                {
                    hi = mid;
                    hitScreen = screen;
                    haveScreen = true;
                }
                else lo = mid;
            }
            if (!haveScreen)
            {
                float3 p = start + dir * foundT;
                float3 rel = p - origin;
                float z = math.max(math.dot(rel, world.camForward), 0.05f);
                float ndcX = math.dot(rel, world.camRight) / (z * aspectR * world.camScreenDist);
                float ndcY = math.dot(rel, world.camUp) / (z * world.camScreenDist);
                hitScreen = new float2((ndcX * 0.5f + 0.5f) * width, (ndcY * 0.5f + 0.5f) * height);
            }
            hitDistance = hi;
            float2 uv = math.clamp(hitScreen / new float2(width, height), new float2(0f), new float2(1f));
            // Validate the refined hit: it must still be inside the thickness slab at the final
            // screen pixel (a bisected silhouette against near ground is not a valid reflection)
            // and the captured normal must face the ray. Reject CTSS silhouette pixels too: the
            // pre-water colour there is a coverage blend with sky, so reflecting it would bleed a
            // bright fringe onto the water.
            float4 hitDepth4 = oceanDepthBeforeTex.SampleLevel(uv, 0f);
            float3 refN = hitDepth4.gba;
            if (math.dot(refN, refN) <= 0.01f || math.dot(refN, -dir) <= 0.02f) return new float3(0f);
            float3 refRel = start + dir * hi - origin;
            float refDelta = math.length(refRel) - hitDepth4.r * depthSpan;
            if (refDelta > 2f * foundThickness + 0.05f) return new float3(0f);
            float coverage = oceanMaterialBeforeTex.SampleLevel(uv, 0f).w;
            if (coverage < 0.85f) return new float3(0f);
            // Reflected-hit identity for aerial-perspective pre-compensation: the captured
            // surface's own screen uv and camera distance, as SkyDetail would see it directly.
            hitUv = uv;
            hitSceneDist = hitDepth4.r * depthSpan;
            float edgeFade = math.saturate(foundEdge / 28f);
            float distFade = 1f - math.smoothstep(0.9f, 1f, hi / maxDist);
            // The facing test above already rejected back-facing surfaces; accepted hits keep the
            // full roughness/edge/distance weight (gentle camera-facing hills have small facing).
            confidence = math.saturate(edgeFade * roughFade * distFade);
            // Pre-water base shading (linear HDR, before SkyDetail's aerial perspective). Clamp
            // bright sun-lit patches so a reflection never becomes a firefly.
            float3 color = oceanColorBeforeTex.SampleLevel(uv, 0f).rgb;
            color = math.min(math.max(color, new float3(0f)), new float3(8f));
            // Roughness blur without tracing extra rays: two validated screen-space taps around
            // the accepted hit, weighted 2:1:1 against the centre. The radius follows roughness
            // and hit distance, so near-mirror/close hits stay crisp while rough-water far hills
            // soften like a rough reflection instead of a hard mirror ghost.
            // Only distant hits get the extra blur taps (>50 m, full by 100 m): near-shore/near-mirror
            // reflections stay single-tap, which keeps the terrain SSR overhead inside the +0.7 ms
            // budget while distant rough hills still soften.
            float blurPx = math.clamp(1.5f + 9f * roughness, 1.5f, 7f) * math.saturate((hi - 50f) / 50f);
            if (blurPx > 0.75f)
            {
                float2 blurOff = new float2(0.78f, 0.62f) * blurPx;
                float4 tapA = SampleSsrBlurTap(hitScreen + blurOff, dir, depthSpan, hitSceneDist);
                float4 tapB = SampleSsrBlurTap(hitScreen - blurOff, dir, depthSpan, hitSceneDist);
                color = (color * 2f + tapA.rgb * tapA.a + tapB.rgb * tapB.a) / (2f + tapA.a + tapB.a);
            }
            return color;
        }

        /// <summary>
        /// Distance-widened GGX sun highlight (Trowbridge-Reitz NDF, height-correlated Smith
        /// visibility, Fresnel at V.H). The Seascape glint widens with distance as a Phong
        /// exponent s = 600 / t; we use the equivalent GGX alpha = sqrt(2 / (s + 2)) so a
        /// near glint is a crisp sparkle and far glints are broad. sunDir points TOWARD the sun.
        /// </summary>
        private float3 SunHighlight(float3 normal, float3 viewDir, float3 sunDir, float3 sunRadiance, float t, float strength, float detailVar)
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
            // Roughness carry from faded cascade detail: widens the GGX lobe as the fine
            // normals fade out; skipped when 0.
            if (detailVar > 0f)
                alpha = math.clamp(math.sqrt(alpha * alpha + detailVar), 0.02f, 0.6f);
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
            float3 sunRadiance, float2 windDir2, float seaStateSlopeVariance, float clampRel,
            float detailVar)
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
            // detailVar is the faded cascade slope variance (0 on the legacy path; added
            // below only when > 0 so the legacy Cox-Munk arithmetic is unchanged).
            float windVar = math.max(seaVar - 0.003f, 0f);
            float su2 = 0.003f + 0.375f * windVar + 0.5f * 0.05f * 0.05f;
            float sc2 = 0.625f * windVar + 0.5f * 0.05f * 0.05f;
            if (detailVar > 0f)
            {
                su2 += detailVar;
                sc2 += detailVar;
            }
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
        // Terrain wet-sand / swash-wetted beach band.
        // ----------------------------------------------------------------------------

        /// <summary>
        /// Wet-sand / swash-wetted beach tint for one terrain pixel. Returns the darkened beach
        /// colour and wet weight (0 = dry). The stateless half of the swash: the surface run-up
        /// moves the actual waterline and this darkens the beach it leaves behind. The band
        /// follows the shared swash phase (freshly washed at the leading edge, drying toward the
        /// top), is noise-broken so it never reads as a ruler-straight tide line, and only reads
        /// the terrain normal for a sky sheen (no unshadowed sun). Used both for terrain pixels
        /// in front of the water and for the pre-water colour inside the soft-waterline band, so
        /// there is no dry lip between the wet beach and the washed waterline. Off when
        /// oceanShoreDepth / terrain / shallow response are off.
        /// </summary>
        private void WetSandTint(int2 pixel, float3 origin, float3 rayDir, float preDist, float seaTime,
            out float3 wetCol, out float wet)
        {
            wet = 0f;
            wetCol = oceanColorBeforeTex[pixel].rgb;
            if (oceanShoreDepth != 1 || oceanTerrainPresent == 0 || oceanShallowWaveAttenuation <= 0f) return;
            if (rayDir.y >= -1e-4f) return;
            uint objectIndex = entityIdBuffer[pixel.x + pixel.y * (int)width].x;
            if (objectIndex == uint.MaxValue || (int)objectIndex >= sdfObjects.Length) return;
            if (sdfObjects[(int)objectIndex].type != 9) return;
            float terrainY = origin.y + rayDir.y * preDist;
            float shoreElev = terrainY - oceanLevel;
            if (shoreElev < -0.05f) return;
            float seaAmp = math.max(oceanSeaAmp0, 1e-3f);
            float reach = SwashReach(seaAmp);
            if (shoreElev > reach * 3.35f + 0.30f) return;
            float2 hitXZ = new float2(origin.x + rayDir.x * preDist, origin.z + rayDir.z * preDist);
            float wash = 0.5f + 0.5f * math.sin(SwashPhase(hitXZ, seaTime));
            float noise = 0.5f + 0.5f * FoamFbm2(hitXZ * 0.35f + new float2(3.7f, 1.9f));
            // The wet band advances with the run-up and retreats on the backwash (receding
            // wash): the same phase as the surface swash and the shore foam.
            float bandReach = reach * (1.95f + 0.85f * wash + 0.28f * noise);
            float wetB = (1f - math.smoothstep(0.05f, bandReach, shoreElev))
                * math.smoothstep(-0.05f, 0.03f, shoreElev);
            float front = 1f - math.smoothstep(0f, 0.32f, shoreElev);
            wet = math.saturate(wetB * (0.70f + 0.30f * wash) + 0.20f * front * wash);
            if (wet <= 0.002f) { wet = 0f; return; }
            float3 dry = oceanColorBeforeTex[pixel].rgb;
            // Wet sand/soil: darker, slightly cooler and more saturated (red darkens a touch more).
            float3 wetMul = new float3(0.44f, 0.48f, 0.52f);
            wetCol = dry * math.lerp(new float3(1f), wetMul, wet);
            // Thin water film: Fresnel sky sheen from the captured terrain normal (no direct
            // sun term: the ocean pass has no object shadows yet, so an unshadowed sun glint
            // would read wrong at the waterline; sky reflection is shadow-free by design).
            float3 tn = math.normalize(oceanDepthBeforeTex[pixel].gba + new float3(0f, 1e-4f, 0f));
            float3 vdir = -rayDir;
            float wetF = 0.02f + 0.98f * math.pow(1f - math.saturate(math.dot(tn, vdir)), 5f);
            float3 rd = ReflectionDirection(rayDir, tn);
            rd.y = math.max(rd.y, 0.02f);
            rd = math.normalize(rd);
            float3 skyRefl = SampleOceanSkyView(rd);
            wetCol += skyRefl * (0.35f * wetF * wet);
            wetCol = math.max(wetCol, new float3(0f));
        }

        /// <summary>Write the wet-sand tint into the colour target for a terrain pixel in front of
        /// (or with no) water. The SDF G-buffer is untouched, so denoise/TAA/reflections still
        /// treat the pixel as terrain. Skipped for debug views so they stay pure.</summary>
        private void ApplyWetSand(int2 pixel, float3 origin, float3 rayDir, float preDist, float seaTime)
        {
            if (oceanDebug != 0 && oceanDebug != 7) return;
            float3 wetCol;
            float wet;
            WetSandTint(pixel, origin, rayDir, preDist, seaTime, out wetCol, out wet);
            if (wet <= 0.002f) return;
            // Debug 7: wet-sand weight on terrain (red), fixed 0.5 green/blue so terrain reads
            // distinct from the water diagnostics (hitDepth, depthColumn, shoreBreak).
            if (oceanDebug == 7)
            {
                outputTexture[pixel] = new float4(wet, 0.5f, 0.5f, 1f);
                return;
            }
            outputTexture[pixel] = new float4(wetCol, 1f);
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

            // Retained for the trace/shade helper signatures; the spectral field reads oceanTime.
            float seaTime = oceanTime;
            float tMax = math.min(world.farPlane, SeaMaxTraceDistance);

            // A camera below the LOCAL heightfield is inside water (a wave crest can be
            // above oceanLevel). That is detected here; it is not just a sea-datum test.
            // Use exactly the same criterion as TraceOcean (f0 < 0): a 0.01 m deadband
            // here left cameras a few millimetres under a crest on the above-water path,
            // where looking down exposed the captured SDF background instead of water.
            // Pixel angle is shared by the camera-height LOD (footprint 0, distance 0)
            // and the trace's per-sample footprint/distance fades.
            float pixelAngle = 2f * world.camScreenDist / math.max(height, 1f);
            float cameraH = OceanHeight(origin.xz, oceanSimAnchorXZ, seaTime, 0f, 0f);
            bool cameraUnderwater = oceanDebug == 0 && origin.y < oceanLevel + cameraH;
            float f0 = origin.y - oceanLevel - cameraH;
            float tHit;
            bool hit = TraceOcean(origin, rayDir, seaTime, pixelAngle, f0, tMax, out tHit);
            if (!hit)
            {
                if (!cameraUnderwater)
                {
                    // Wet-sand / swash-wetted beach: darken the terrain just above the waterline.
                    if (!partial) ApplyWetSand(pixel, origin, rayDir, preDist, seaTime);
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
                    if (!cameraUnderwater)
                    {
                        // Terrain in front of the water: this is beach above the waterline. Apply
                        // the wet-sand band out to the swash reach; the SDF G-buffer is untouched.
                        if (!partial) ApplyWetSand(pixel, origin, rayDir, preDist, seaTime);
                        return;
                    }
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
            // Pixel footprint on the surface in metres; grazing rays see a longer patch.
            float footprintM = tHit * pixelAngle / math.max(0.15f, math.abs(rayDir.y));
            float distanceM = tHit * math.max(math.length(new float2(rayDir.x, rayDir.z)), 0.01f);
            float4 simSample = SampleSimField(qSim);
            float h;
            float2 slopeAtHit;
            float3 normal;
            float foldAtHit = 0f;
            float foldCoreAtHit = 0f;
            float foldMicroAtHit = 0f;
            float detailVar = 0f;
            float jacobianAtHit = 1f;
            float hitDepth = 0f;
            float shoreElev = 1e30f;
            h = SpectrumShadeField(q, seaTime, tHit, pixelAngle, footprintM, distanceM,
                simSample, out normal, out slopeAtHit, out foldAtHit, out foldCoreAtHit,
                out foldMicroAtHit, out detailVar, out jacobianAtHit, out hitDepth, out shoreElev);
            float3 pos = new float3(q.x, oceanLevel + h, q.y);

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
            // Roughness grows with distance / unresolved slope variance so the far field reads
            // as a roughened sky rather than a mirror; 0 keeps the crisp LUT tap exactly.
            float reflRough = math.saturate(oceanReflectionRoughness * (0.35f + 0.65f * math.saturate(tHit / 160f))
                + detailVar * 0.35f);
            float3 skyReflection = SampleOceanSkyReflection(reflectionDir, reflRough);

            // Water depth: ray path and vertical column from the pre-water snapshot. The
            // Beer-Lambert body uses the ray-path depth directly; sky pixels keep the
            // sentinel path/column (400 m / 100 m).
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

            // Direct-sun visibility and a cheap, visible 2D shading mask. The mask comes
            // straight from the hit height/normal/sun direction: sun-facing facets brighten,
            // lee faces and troughs darken (trough/lee AO is the only wave self-shading; the
            // 2D height-field wave-shadow march was removed 2026-12-29). Cloud transmittance
            // comes from the SDF cloud shadow map when enabled.
            float cloudT = cloudShadowEnabled != 0 ? SampleOceanCloudShadow(pos, sunDir) : 1f;
            float ndl = math.dot(normal, sunDir);
            float sunFacing = math.saturate(ndl * 1.35f + 0.35f);
            float lee = 1f - sunFacing;
            float trough = math.saturate(-h / math.max(0.85f * seaAmp, 1e-3f));
            float shadeMask = math.saturate(0.62f * lee + 0.55f * trough);
            float aoStrength = math.saturate(oceanSpectrumWaveAo);
            float ao = 1f - aoStrength * 0.72f * shadeMask;
            // Cloud shadow (and lee/trough shading) only affects direct sunlight; sky
            // reflection is darkened only by the normal-based trough/lee AO below.
            float sunVis = cloudT;
            sunRadiance *= sunVis * (1f - 0.22f * shadeMask);
            skyReflection *= ao;

            // SDF-depth screen-space reflection: trace the mirror ray against the pre-water
            // snapshot and blend terrain/object radiance over the sky-LUT fallback. The hit is
            // darkened by the same trough/lee AO as the sky reflection; the sky LUT stays the
            // fallback when the trace misses, exits the screen or the scene has no geometry (the
            // host-gated oceanSsrSceneGeometry keeps open-ocean views at zero extra cost).
            float ssrWeight = 0f;
            float ssrDistance = 0f;
            float ssrSteps = 0f;
            float3 reflectionColor = skyReflection;
            if (oceanSsrEnabled == 1 && oceanSsrSceneGeometry == 1 && oceanReflectionEnabled == 1 && oceanSsrStrength > 0f)
            {
                float3 ssrColor = TraceScreenSpaceReflection(pos, normal, reflectionDir, reflRough, tHit,
                    out float ssrConfidence, out ssrDistance, out ssrSteps,
                    out float2 ssrHitUv, out float ssrHitDist);
                ssrWeight = math.saturate(ssrConfidence * oceanSsrStrength);
                if (ssrWeight > 0f)
                {
                    float3 ssrRadiance = ssrColor * ao;
                    float3 ssrShaded = ssrRadiance;
                    if (oceanAerialEnabled != 0 && oceanAerialStrength > 0f)
                    {
                        // A reflected hill is seen at its OWN screen uv and camera distance, but
                        // SkyDetail applies aerial perspective at the water pixel's depth tHit.
                        // Pre-compensate so the post-SkyDetail SSR term equals A_hit + T_hit * rad:
                        //   hazed = (A_hit + T_hit * rad - A_water) / T_water,
                        // and SkyDetail's A_water + T_water * lerp(sky, hazed, w) yields exactly
                        // w * (A_hit + T_hit * rad) beside the water's own (1-w) sky/body term.
                        // Identity when the LUT is off or no hit was accepted; skip when the water
                        // path is nearly opaque (T_water < 0.15) to avoid amplifying noise.
                        float aerialMaxKm = math.clamp(math.max(world.farPlane * 0.001f, 0.01f) * 1.15f, 8f, 128f);
                        float aerialK = math.saturate(oceanAerialStrength);
                        float2 waterUv = new float2((pixel.x + 0.5f) / width, (pixel.y + 0.5f) / height);
                        float wWater = math.sqrt(math.saturate(tHit * 0.001f / aerialMaxKm));
                        float wHit = math.sqrt(math.saturate(ssrHitDist * 0.001f / aerialMaxKm));
                        float4 apWater = SampleOceanAerial(new float3(waterUv.x, waterUv.y, wWater));
                        float4 apHit = SampleOceanAerial(new float3(ssrHitUv.x, ssrHitUv.y, wHit));
                        if (SeaAerialFinite(apWater) && SeaAerialFinite(apHit))
                        {
                            float3 aWater = apWater.rgb * aerialK;
                            float3 aHit = apHit.rgb * aerialK;
                            float tWater = 1f - math.saturate(apWater.a * aerialK);
                            float tHitA = 1f - math.saturate(apHit.a * aerialK);
                            if (tWater >= 0.15f)
                            {
                                float3 hazed = (aHit + tHitA * ssrRadiance - aWater) / tWater;
                                if (SeaAerialFinite(hazed))
                                    ssrShaded = math.clamp(hazed, new float3(0f), new float3(12f));
                            }
                        }
                    }
                    reflectionColor = math.lerp(skyReflection, ssrShaded, ssrWeight);
                }
            }

            // Body: Beer-Lambert is the only water-body path. Extinction c = a + b,
            // transmittance exp(-c*path), body = (1-T)*deep*light + T*shallowBottom, with
            // the ray-path depth capped by oceanWaterMaxPathM. The shallow bottom reads
            // oceanShallowColor * oceanShallowTint inside the same optics model; the crest
            // and wrap terms stay additive after the body. Sky pixels take the capped path
            // and therefore read the deep-scatter limit with no bottom contribution.
            float3 extinction = OceanGenera.OceanWaterExtinction(
                oceanWaterAbsorption, oceanWaterScattering);
            // Same light term as OceanGenera.OceanWaterLightTerm, but the direct-sun part
            // respects cloud transmittance (sky part untouched).
            float3 lightTerm = world.sunColor.rgb * (math.saturate(sunDir.y) * sunVis)
                + skyUp / math.max(world.sunIntensity, 1e-3f);
            float3 bottom = oceanShallowColor.rgb * oceanShallowTint;
            float pathM = math.min(depthRay, oceanWaterMaxPathM);
            float3 body = OceanGenera.OceanWaterBody(extinction, oceanDeepColor.rgb,
                lightTerm, bottom, pathM);
            // Trough AO darkens the body (and the sky reflection above) gently; the
            // Fresnel split and the direct sun terms keep their own shadow handling.
            body *= ao;

            // Shallow weight: exponential in the vertical water column, only when geometry is
            // behind the water (a sky pixel has no bottom and stays deep). The optical body
            // above already biases toward the shallow bottom via transmission; shallowK is
            // kept for Fresnel/foam damping and the soft waterline/shore logic.
            float shallowK = 0f;
            if (oceanShoreDepth == 1)
            {
                float shallow = math.exp(-depthColumn / math.max(oceanShallowDepthM, 0.01f));
                shallowK = math.saturate(shallow * oceanShallowTint) * shoreLook;
            }
            // Shallow water should read as water, not a white sky sheet: damp the grazing
            // reflection (and below, the crest foam) by the same shallow-column weight.
            if (shallowK > 0f) fresnel *= 1f - 0.55f * shallowK;

            // Crest ScatterColour approximation (OceanEmission.hlsl:29-50, MIT). Crest derives its
            // SSS mask from the displacement-Jacobian pinch: sss = saturate(0.6 - 0.12 * det), so
            // flat water is ~0.48 and compressed/overlapping crests approach 0.6. There is no
            // crest-height mask, the non-directional base defaults to 0, and the term is gated by
            // the same direct sunlight (clouds + trough/lee shading + wave AO) as the other sun
            // terms. Foam no longer adds this term a second time.
            float towardsSun = math.pow(math.saturate(math.dot(sunDir, rayDir)), oceanSssSunFallOff);
            float sssPinch = math.saturate(0.6f - 0.12f * jacobianAtHit);
            float sssView = 1f - math.saturate(viewDir.y * viewDir.y);
            float sunAboveHorizon = sunDir.y > 0f ? 1f : 0f;
            float3 sss = oceanSssTint.rgb * (oceanSssBase + oceanSssSun * towardsSun)
                * (sunRadiance * (ao * sunAboveHorizon))
                * (sssPinch * sssView * oceanSssStrength);
            body += sss;

            float3 water;
            if (oceanReflectionEnabled == 1)
                water = math.lerp(body, reflectionColor * oceanReflectionGain, fresnel);
            else
                water = body;
            // Keep the shading readable even where the body dominates: a light facet lift
            // and lee/trough attenuation on the combined water before the sun highlight.
            water *= math.lerp(1.06f, 0.88f, shadeMask);
            float3 sunTerm;
            if (oceanSunGlitterEnabled == 1 && oceanSunGlitterStrength > 0f)
            {
                // Replace (never add to) the GGX lobe. Enabling with strength 0 keeps the
                // GGX fallback.
                sunTerm = SunGlitterCoxMunk(normal, viewDir, sunDir, sunRadiance,
                    oceanGlitterWindDir, oceanSeaStateSlopeVariance, oceanSunGlitterClamp, detailVar) *
                    oceanSunGlitterStrength;
            }
            else
            {
                sunTerm = SunHighlight(normal, viewDir, sunDir, sunRadiance, tHit,
                    oceanSunHighlightStrength, detailVar);
            }
            water += sunTerm;

            // Stateless Crest-style foam: calibrated c0/c1 breaking source (c2 micro-froth
            // only) x a target-coverage patch envelope x clean-room Worley lace, shaded as
            // dense cores plus a thin translucent veil; terrain shoreline foam overlays after
            // the soft waterline. No state pass and no persistence fields.
            float foamAmount = 0f;
            float foamBreakingDbg = 0f;
            float foamFoldCoreDbg = 0f;
            float foamEnvelopeDbg = 0f;
            float foamLaceDbg = 0f;
            float foamErosionDbg = 0f;
            float foamDenseDbg = 0f;
            float foamBubbleDbg = 0f;
            float foamFreshDbg = 0f;
                float foamAlphaDbg = 0f;
                float shoreBreakDbg = 0f;
                float shoreFoamAmount = 0f;
            float3 shoreFoamColor = new float3(0f);
            float3 foamColor = new float3(0f);
            if (oceanFoam > 0f)
            {
                // ---- wind-aligned world frame (wind heading is the resolved Sea State heading) ----
                float2 windDirF = oceanGlitterWindDir;
                float windLen = math.length(windDirF);
                if (windLen > 1e-4f) windDirF = windDirF / windLen;
                else windDirF = new float2(0.70710677f, 0.70710677f);
                float stretch = math.clamp(oceanFoamWindStretch, 1f, 8f);
                float2 wp = new float2(math.dot(q, windDirF), math.dot(q, new float2(-windDirF.y, windDirF.x)));
                float2 wf = new float2(wp.x / stretch, wp.y);
                float foamSeed = (float)(oceanSeed & 1023);
                float2 seedOff = SeedOffset();
                float alongshore = wp.y;
                float seedPhase = (float)(oceanSeed & 63) * 0.37f;


                // ---- wind-aligned cover/patch fields (computed first so the missing-wave
                // variance term can ride the same patch distribution) ----
                float coverageTarget = math.saturate(oceanFoamCoverageGate);
                float2 patchCoord = wf / math.max(oceanFoamPatchScaleM, 5f) + seedOff * 0.03f;
                float patchN = FoamFbm2(patchCoord);
                float patch01 = math.saturate(0.5f + 0.5f * patchN);
                float patchCdf = math.smoothstep(0.22f, 0.78f, patch01);
                float patchWeight = 0.65f + 0.35f * patchCdf;   // 0.65..1; patch holes/edges inside crests
                // Wind streaks: long thin foam lanes aligned with the wind (wp is already in
                // wind-aligned metres). Only modulates the patch weight; still stateless.
                float streak = 0.5f + 0.5f * FoamFbm2(new float2(wp.x / 55f, wp.y / 6f) + seedOff * 0.7f);
                patchWeight *= 0.80f + 0.20f * math.smoothstep(0.35f, 0.75f, streak);

                // ---- source: c0/c1 fold + crest/steepness primary; c2 micro-froth only ----
                float crestT = math.saturate((h - oceanFoamCrestStart * seaAmp) /
                    math.max(oceanFoamCrestSpan * seaAmp, 1e-3f));
                float steepT = math.saturate((math.length(slopeAtHit) - oceanFoamSlopeStart) /
                    math.max(oceanFoamSlopeFull - oceanFoamSlopeStart, 0.01f));
                float foldTerm = math.saturate(foldCoreAtHit * oceanSpectrumFoldFoam);
                // Broad steep-face/crest source: the old max(foldCore, crestT*steepT) switched on only
                // at the top third of a crest (crestT starts at 0.5*seaAmp), so foam read as a band
                // at one height. crestWide starts lower and spans more of the face, and the face
                // term lets foam trail down steep faces below the crest top.
                float crestWide = math.saturate((h - 0.45f * oceanFoamCrestStart * seaAmp) /
                    math.max(1.35f * oceanFoamCrestSpan * seaAmp, 1e-3f));
                float faceBreak = crestWide * math.saturate(steepT * 1.2f);
                float foamBreakCore = math.saturate(math.max(math.max(foldTerm, crestT * steepT), 0.65f * faceBreak));
                float foamBreaking = math.saturate(foamBreakCore + 0.18f * foldMicroAtHit * foamBreakCore);
                if (oceanFoamThreshold > 0f)
                    foamBreaking *= math.smoothstep(oceanFoamThreshold, oceanFoamThreshold + oceanFoamSoftness, foamBreaking);
                if (oceanSimEnabled == 1)
                    foamBreaking = math.max(foamBreaking, simSample.w * 0.20f * math.saturate(0.25f + 0.75f * crestT));

                // ---- missing-wave variance compensation (Crest UpdateFoam.compute:82-102, MIT) ----
                // Crest adds foamBase = unresolved wave variance so whitecap coverage does not
                // collapse at distance / Low. Our detailVar already is the faded cascade slope
                // variance (oceanSpectrumSlopeVar0..5 * (1 - w)^2 * normalGain^2): near-field it
                // is small, far-field/Low it carries the missing slopes. Add a bounded froth
                // source distributed by the patch field (not a blanket lift, so troughs stay dark).
                float missingRms = math.sqrt(math.max(detailVar, 0f));
                float foamVarComp = math.saturate(missingRms / 0.30f) * patchCdf;
                foamBreaking = math.saturate(foamBreaking + 0.30f * foamVarComp);

                // ---- depth-aware shore break (Q6): breaking criterion in the shallow band ----
                // Shoaling steepens the swell as it enters shallow water; it breaks where the
                // crest is a significant fraction of the water column (H/depth) and the depth is
                // shallow. An alongshore peel phase turns the breaker line into discrete surf
                // rather than a uniform white ring. Terrain-only; stateless, no history.
                float shoreBreak = 0f;
                if (oceanTerrainPresent == 1 && oceanShallowWaveAttenuation > 0f)
                {
                    // Break depth is the shallower of the seabed column and the ray-to-terrain
                    // column (depthColumn): shoreline views meet terrain in front of deep water,
                    // where the seabed sample alone never registers as shallow, so the column
                    // keeps the surf band attached to the visible waterline.
                    float breakDepth = math.min(hitDepth, depthColumn);
                    float breakBand = (1f - math.smoothstep(0.15f, 2.8f, breakDepth))
                        * math.smoothstep(0.01f, 0.12f, breakDepth + 0.04f);
                    float depthRatio = math.saturate((h + 0.35f * seaAmp) / math.max(0.58f * breakDepth + 0.12f, 0.15f));
                    // The swash zone is already depth-limited, so do not require a tall crest there:
                    // crestT only boosts the breaker where a shoaled crest is present (0.55..1).
                    float breakCrest = math.smoothstep(0.35f, 0.82f, depthRatio) * math.saturate(0.55f + 0.45f * crestT);
                    float peel = 0.62f + 0.38f * math.sin(seaTime * 0.8f - alongshore * 0.16f + 0.9f + seedPhase);
                    shoreBreak = math.saturate(breakBand * breakCrest * peel);
                }
                if (shoreBreak > 0f)
                    foamBreaking = math.max(foamBreaking, shoreBreak * 0.95f);

                // ---- residual/patch foam source (stateless; handoff 09) ----
                // Whitecaps leave thin, patchy foam in the patch bands after a breaking crest has
                // passed. Stateless proxy: the coverage patch CDF times an independent patch-break
                // noise and a broad crest/steepness tail, gated to energetic sea states (crest
                // reference above the ordinary swell band, so golden/calm/swell looks and the
                // shoreline surf stay untouched). It bypasses the breaking coverage envelope below
                // and is mixed in as ragged veil (not dense), so it fills the patch bands around
                // cores without fattening them. oceanFoamResidual = 0 leaves the source exact.
                float residualSea = math.saturate((seaAmp - 0.65f) / 0.55f);
                float residualSource = 0f;
                if (oceanFoamResidual > 0f && residualSea > 0f)
                {
                    float residualDrive = math.saturate(0.55f * crestWide + 0.45f * steepT);
                    float residualN = 0.5f + 0.5f * FoamFbm2(wf / math.max(oceanFoamPatchScaleM * 0.55f, 6f)
                        + seedOff * 0.11f + new float2(4.3f, 8.1f));
                    float residualPatch = patchCdf * (0.55f + 0.45f * residualN);
                    residualSource = math.saturate(oceanFoamResidual * residualSea * residualPatch
                        * (0.55f + 0.45f * residualDrive));
                }
                shoreBreakDbg = shoreBreak;
                foamBreakingDbg = foamBreaking;
                foamFoldCoreDbg = foldCoreAtHit;

                // ---- coverage: select the strongest breaking x patch regions, not open water ----
                // The coverage target sets how high a breaking x patch-field threshold is: C >= 0.30
                // includes essentially all breaking (the breaking area itself is ~17% of the storm
                // frame), lower C selects only the strongest crests. patchWeight carries the patch
                // holes and wind-streak lanes (0.455..1), so weak lanes need higher breaking to
                // survive; the hole mask below then breaks selected cores into lace. A hard quantile
                // on the patch CDF was tried and rejected: one low-patch region wiped out all
                // foreground foam. Shore breakers bypass the open-water gate so surf appears even
                // when sea-state coverage is low; --ocean-foam-coverage 0 turns all foam off, and
                // --ocean-foam 0 skips this whole block.
                float gate = math.saturate(1f - coverageTarget / 0.35f);
                float tGate = gate * 0.24f;
                float foamEnvelope = 0f;
                if (coverageTarget > 0f)
                {
                    if (coverageTarget >= 0.995f) foamEnvelope = 1f;
                    else foamEnvelope = math.smoothstep(tGate, tGate + 0.14f, foamBreaking * patchWeight);
                }
                if (coverageTarget > 0f) foamEnvelope = math.max(foamEnvelope, shoreBreak);
                foamEnvelopeDbg = foamEnvelope;

                // ---- shared foam lighting terms (macro normal; sun already cloud/shadow-attenuated) ----
                // Forward/backlight through thin foam: the camera must look TOWARD the sun.
                // (viewDir points toward the camera, so dot(viewDir, sunDir) was zero exactly
                // when looking toward the sun and the forward-scatter term never fired there.)
                float foamNdl = math.saturate(math.dot(normal, sunDir));
                float foamBack = math.pow(math.saturate(math.dot(sunDir, rayDir)), 3f);
                float foamAmbient = math.lerp(1f, 0.72f, shadeMask);
                float3 foamLight = sunRadiance * (0.36f * foamNdl + 0.06f)
                    + skyUp * (0.46f * foamAmbient) + skyReflection * 0.06f;
                float3 foamOldAlb = new float3(0.70f, 0.77f, 0.79f);
                float3 foamFreshAlb = new float3(0.98f, 0.975f, 0.955f);

                float breakSource = math.saturate(foamBreaking * foamEnvelope);
                // Residual foam is only shown while the coverage gate is active (coverage 0 = no foam).
                float residualDriver = coverageTarget > 0f ? residualSource : 0f;
                float foamSource = math.saturate(breakSource + residualDriver);
                // Small-caps model: limit each cap to a local cell so coverage cannot merge
                // into broad connected foam sheets. The far-field path below is a fade-out,
                // not a coarse FBM replacement.
                float foamNearK = FoamNearK(distanceM);
                foamSource *= FoamCapMask(wf, seedOff, distanceM);
                if (foamSource > 0.002f)
                {
                    // ---- lace: 1/3/5 octaves by tier. Low = one coarse octave; Medium adds the
                    // base cell; High adds 0.63 m, 0.31 m and 0.14 m octaves so close-ups get fine
                    // filament/hole detail instead of 1.4 m blobs. Every octave footprint-fades on
                    // its own cell size, so the extra ALU only runs near the camera. The whole
                    // cell set shrinks toward 0.70x near the camera (adaptive resolution), so
                    // the feature size follows the screen footprint rather than staying 1.4 m
                    // even in a close-up. ----
                    float foamCell = math.max(oceanFoamDetailScaleM, 0.5f)
                        * math.lerp(1f, 0.70f, foamNearK);
                    // Domain warp for the finer octaves breaks the regular Voronoi look; the coarse
                    // far-field octave stays unwarped so the distant pattern does not swim.
                    float2 wfWarp = wf + 0.35f * new float2(
                        FoamFbm2(wf * 0.55f + new float2(1.3f, 7.7f) + seedOff * 0.02f),
                        FoamFbm2(wf * 0.55f + new float2(5.9f, 2.1f) + seedOff * 0.02f));
                    float2 o0 = FoamLaceTap(wf, foamCell * 1.9f, foamSeed + 1f, footprintM);
                    float2 o1 = new float2(0f);
                    if (oceanTier >= 1) o1 = FoamLaceTap(wfWarp, foamCell, foamSeed + 2f, footprintM);
                    float2 o2 = new float2(0f);
                    if (oceanTier >= 2) o2 = FoamLaceTap(wfWarp, foamCell * 0.45f, foamSeed + 3f, footprintM);
                    float2 o3 = new float2(0f);
                    if (oceanTier >= 2) o3 = FoamLaceTap(wfWarp, foamCell * 0.22f, foamSeed + 4f, footprintM);
                    float2 o4 = new float2(0f);
                    if (oceanTier >= 2) o4 = FoamLaceTap(wfWarp, foamCell * 0.10f, foamSeed + 5f, footprintM);
                    // Adaptive weighting: near the camera more energy goes into the fine octaves
                    // so caps break into filaments instead of one smooth 2 m blob; far water
                    // keeps the stable coarse mix.
                    float w0 = math.lerp(0.34f, 0.16f, foamNearK);
                    float w1 = math.lerp(0.27f, 0.14f, foamNearK);
                    float w2 = math.lerp(0.18f, 0.22f, foamNearK);
                    float w3 = math.lerp(0.13f, 0.24f, foamNearK);
                    float w4 = math.lerp(0.08f, 0.24f, foamNearK);
                    float lace = math.saturate((o0.x * w0 + o1.x * w1 + o2.x * w2
                        + o3.x * w3 + o4.x * w4) * 1.9f);
                    float core = math.saturate(math.max(o0.y * 0.55f, o1.y * 1.15f));
                    core = math.saturate(math.max(core, o2.y * 0.90f));
                    core = math.saturate(math.max(core, o3.y * 0.72f));
                    core = math.saturate(math.max(core, o4.y * 0.50f));

                    // ---- 3D foam normal from the lace field (Crest OceanFoam.hlsl:127-140, MIT) ----
                    // Finite-difference the thresholded lace field over a distance-scaled offset
                    // (Crest uses 0.25 * pixelZ * texel) to get a foam normal for diffuse lighting
                    // and a tight wet specular; fades to the macro normal as the footprint grows.
                    float3 foamN = normal;
                    float foamNormalStrength = 2.4f * (1f - math.smoothstep(0.35f, 2.2f, footprintM));
                    if (foamNormalStrength > 0.02f && oceanTier >= 1)
                    {
                        // Use the 0.63 m octave (o2) for the foam normal when it is resolved, so
                        // close-ups get fine wet-specular structure; falls back to the coarse tap.
                        float srcCell = math.max(foamCell * 0.45f, 0.35f);
                        float dd = math.max(0.55f * srcCell, 0.75f * footprintM);
                        float2 tapX = FoamLaceTap(wfWarp + new float2(dd, 0f), srcCell, foamSeed + 3f, footprintM);
                        float2 tapZ = FoamLaceTap(wfWarp + new float2(0f, dd), srcCell, foamSeed + 3f, footprintM);
                        float h0 = o2.x * 0.60f + o2.y * 0.40f;
                        float hx = tapX.x * 0.60f + tapX.y * 0.40f;
                        float hz = tapZ.x * 0.60f + tapZ.y * 0.40f;
                        // wf.x is wind-stretched, so divide the along-wind gradient by the stretch.
                        float2 grad = new float2((hx - h0) / stretch, hz - h0);
                        foamN = math.normalize(normal + new float3(-grad.x, 0f, -grad.y) * foamNormalStrength);
                    }

                    // ---- erosion (breaks edges into ragged holes/froth) ----
                    float erCell = 1.8f * math.lerp(1f, 0.72f, foamNearK);
                    float2 ep = wf / erCell + seedOff * 0.05f + new float2(3.1f, 1.7f);
                    float erN = ValueNoise(ep);
                    if (oceanTier >= 1) erN = FoamFbm3(ep);
                    float erosion = math.saturate(0.5f + 0.5f * erN);

                    // ---- Crest black-point feather (OceanFoam.hlsl:36-38, MIT) as a hole / ragged-edge
                    // mask: strong source -> erosion punches holes inside dense cores; weak source ->
                    // only the peaks of the erosion field survive, giving ragged translucent edges. ----
                    // High adds a 0.42 m hole field to the 1.8 m erosion so close-up cores break into
                    // small lacy holes instead of large smooth bite marks.
                    float holeField = erosion;
                    if (oceanTier >= 2)
                    {
                        float fineCell = 0.42f * math.lerp(1f, 0.70f, foamNearK);
                        float fineE = 0.5f + 0.5f * FoamFbm2(wfWarp / fineCell + seedOff * 0.07f + new float2(7.4f, 2.6f));
                        holeField = math.saturate(erosion * 0.55f + fineE * 0.45f);
                    }
                    // Interior holes: a hard-ish cut of holeField punches alpha and colour inside dense
                    // cores (not just at patch edges), while edgeMask feathers the patch boundary.
                    float holeCut = math.smoothstep(0.50f, 0.64f, holeField);
                    float maskSource = math.saturate(breakSource + 0.65f * residualDriver);
                    float edgeMask = math.smoothstep(1f - maskSource - 0.10f, 1f - maskSource + 0.25f, holeField);
                    float holeMask = math.saturate(math.min(edgeMask, 0.08f + 0.92f * holeCut));

                    // ---- thresholded lace = the foam shape itself (Crest black-point feather) ----
                    // The old lobe-based alpha filled the cap centre with solid white and left only
                    // shallow decorative holes, which read as a smudge. Now the lace filaments are
                    // thresholded directly so holes and ragged edges are structural: only the
                    // strongest lace peaks survive in weak cells, and even dense caps are perforated.
                    // Keep the threshold high (0.54 at full source) because the analytic lace is
                    // distributed around ~0.5: lowering it toward 0.26 for strong crests is what
                    // filled whole caps with solid alpha. Source strength now widens the surviving
                    // peaks instead of collapsing the cut.
                    float threshold = math.saturate(1f - foamSource * 0.54f);
                    float feather = math.lerp(0.30f, 0.16f, foamNearK);
                    float shapeField = math.saturate(lace * 0.74f + core * 0.34f);
                    float whiteFoam = math.smoothstep(threshold, threshold + feather, shapeField);
                    float denseRaw = whiteFoam * (0.16f + 0.84f * holeMask) * (0.72f + 0.28f * core);
                    float dense = math.saturate(denseRaw);
                    // Stateless fresh/old proxy: fresh = breaking core/high fold; old = eroded/thin;
                    // unresolved far foam reads older/cooler.
                    float fresh = math.saturate(0.15f + 0.60f * foamBreakCore + 0.26f * core - 0.35f * erosion);
                    fresh *= 1f - 0.5f * foamVarComp;

                    // ---- bubbles: near-field cellular rims + dark air pockets, dense foam only ----
                    float foamBubble = 0f;
                    float foamBubblePocket = 0f;
                    if (oceanFoamBubbles > 0f && oceanTier >= 1 && dense > 0.03f)
                    {
                        float bLod = 1f - math.smoothstep(0.04f, 0.18f, footprintM);
                        if (bLod > 0f)
                        {
                            float2 bp = wf / 0.18f + new float2(7.1f, 3.3f);
                            float2 bw = FoamWorleyF1F2(bp, foamSeed + 11f);
                            float rim = 1f - math.saturate((bw.y - bw.x) * 3.0f);
                            float pocket = math.saturate(1f - bw.x * 1.35f);
                            foamBubble = math.saturate(rim * 0.95f + pocket * 0.35f) * bLod
                                * (0.35f + 0.65f * dense)
                                * math.saturate(0.45f + 0.55f * foamBreaking) * oceanFoamBubbles;
                            foamBubblePocket = pocket;
                        }
                        if (oceanTier >= 2)
                        {
                            // High: second, wider air-pocket layer for mid-field bubbles.
                            float2 bp2 = wf / 0.55f + new float2(2.3f, 9.7f);
                            float2 bw2 = FoamWorleyF1F2(bp2, foamSeed + 17f);
                            float rim2 = 1f - math.saturate((bw2.y - bw2.x) * 3.2f);
                            float lod2 = 1f - math.smoothstep(0.12f, 0.55f, footprintM);
                            foamBubble = math.saturate(foamBubble + rim2 * lod2 * (0.35f + 0.65f * dense)
                                * oceanFoamBubbles * 0.65f);
                            foamBubblePocket = math.max(foamBubblePocket, math.saturate(1f - bw2.x * 1.3f) * 0.75f);
                        }
                    }

                    // ---- layered lighting (Crest _WaveFoam3DLighting): foam-normal sun + sky ambient,
                    // thin-veil backlight, wet specular and near-camera sparkle ----
                    float microLod = 1f - math.smoothstep(0.06f, 0.35f, footprintM);
                    float micro = 0f;
                    if (microLod > 0f) micro = FoamMicroSparkle(wf, footprintM);
                    float3 foamAlbedo = math.lerp(foamOldAlb, foamFreshAlb, fresh);
                    float foamNdl3 = math.saturate(math.dot(foamN, sunDir));
                    float3 foamLight3 = sunRadiance * (0.34f * foamNdl3 + 0.03f)
                        + skyUp * (0.36f * foamAmbient) + skyReflection * 0.05f;
                    // Pattern AO/tonal variation: cell centres thick and bright, filaments/lace and
                    // holes thinner and cooler, so the internal noise is visible in the colour too.
                    float patternAO = 0.42f + 0.34f * core + 0.24f * holeMask;
                    float3 foamLit = foamAlbedo * foamLight3 * patternAO;
                    float foamThin = 1f - math.saturate(dense * 1.25f);
                    // Sun transmitted through thin translucent foam toward the camera (the old
                    // forward-scatter term used the wrong vector and never applied here).
                    foamLit += foamAlbedo * sunRadiance * (foamBack * 0.30f * foamThin);
                    // Crest foam is an opaque white blend with no SSS; the body SSS is not added
                    // to foam a second time.
                    // Wet specular lobe from the foam normal (Crest falloff 293 / boost 0.15; widened
                    // here because our work footprint is coarser than Crest's foam texture).
                    float3 foamRefl = ReflectionDirection(rayDir, foamN);
                    float foamSpec = math.pow(math.saturate(math.dot(foamRefl, sunDir)), 220f);
                    foamLit += sunRadiance * (foamSpec * 0.24f * (0.30f + 0.70f * dense) * (0.45f + 0.55f * foamAmbient));
                    foamLit += sunRadiance * (0.08f * micro * dense);              // near-camera wet sparkle
                    if (foamBubble > 0f)
                    {
                        float pocketW = math.saturate(foamBubble * foamBubblePocket);
                        float rimW = math.saturate(foamBubble * (1f - foamBubblePocket));
                        // Air pockets read as dark, locally occluded holes; bubble rims catch the
                        // sun/sky as bright wet edges. Both fade with footprint (bLod above).
                        foamLit = math.lerp(foamLit, foamLit * new float3(0.38f, 0.46f, 0.50f), pocketW * 0.95f);
                        foamLit += new float3(0.92f, 0.94f, 0.92f) * (sunRadiance * 0.20f + skyUp * 0.32f)
                            * rimW;
                    }

                    // ---- compose dense caps only; the broad veil is gone ----
                    // Let the tiny air pockets cut a little alpha as well as darken the colour, so
                    // they are visible in close-ups rather than being hidden by opaque foam.
                    float foamDenseAlpha = math.saturate(denseRaw)
                        * (1f - 0.38f * foamBubble * foamBubblePocket);
                    foamColor = foamLit;
                    // Thick cores are slightly dimmer than the fresh 1.0 albedo: the Crest reference has
                    // mean foam L 200 and core 3.0% (our v4 was 203 / 3.8%), so this pulls the brightest
                    // caps toward the veil bucket without lowering the foam mask's coverage.
                    foamColor *= math.lerp(1f, 0.90f, math.saturate(denseRaw * 1.05f));
                    // Slightly thinner than the old 0.9 (Crest demo alpha is 0.686): dense cores stay
                    // opaque, lace edges and veil let the water/sky through.
                    // Shore breakers are exempt from most of the shallow-column damping: the surf
                    // is the white element in the shallow band, not the water it sits on.
                    foamAmount = math.saturate(foamDenseAlpha * oceanFoam * 0.92f)
                        * FoamFarFade(distanceM)
                        * (1f - 0.35f * shallowK * (1f - 0.75f * shoreBreak));

                    foamLaceDbg = lace;
                    foamErosionDbg = erosion;
                    foamDenseDbg = dense;
                    foamBubbleDbg = foamBubble;
                    foamFreshDbg = fresh;
                    foamAlphaDbg = foamAmount;
                }

                // ---- terrain shoreline foam: separate band, no shallowK damping; applied after waterline ----
                if (oceanShoreFoam > 0f && coverageTarget > 0f && oceanShoreDepth == 1 && shoreLook > 0f &&
                    !preIsSky && !partial && rayDir.y < 0f)
                {
                    float shoreDepth = math.max(oceanFoamShoreDepthM, 0.05f);
                    // The band follows the swash: it runs further up the beach at run-up and
                    // drains back on the receding wash, leaving only the persistent thin edge.
                    float wash = 0.5f + 0.5f * math.sin(seaTime * 0.85f - alongshore * 0.22f + seedPhase);
                    float washDepth = shoreDepth * (0.59f + 0.445f * wash);
                    float shoreBand = math.pow(1f - math.smoothstep(0f, washDepth, depthColumn), 1.085f);
                    float shoreBreath = 0.66f + 0.34f * wash;
                    float2 sp = wf / math.max(oceanFoamDetailScaleM * 3f, 2f) + seedOff * 0.02f;
                    float shoreLace = math.saturate(0.50f + 0.50f * FoamFbm2(sp + new float2(1.7f, 4.3f)));
                    // High tiers add a finer alongshore lace so the surf band breaks into ragged,
                    // textured sheets (denser cores, lacy holes) instead of a smooth white ring.
                    if (oceanTier >= 2)
                    {
                        float shoreLace2 = math.saturate(0.50f + 0.5f * FoamFbm2(sp * 2.6f + new float2(5.1f, 2.7f) + seedOff * 0.03f));
                        shoreLace = math.saturate(shoreLace * 0.62f + shoreLace2 * 0.38f + 0.08f);
                    }
                    float shoreEdge = math.saturate(1f - depthColumn / math.max(0.35f * washDepth, 0.08f));
                    float shoreAlpha = shoreBand * shoreBreath * (0.55f + 0.45f * shoreLace)
                        * (0.72f + 0.28f * shoreEdge);
                    // Depth-biased black-point holes: the dense core at the waterline holds the
                    // peak brightness, while the wider outer band breaks into ragged lace instead
                    // of a smooth white swath. The +0.08*shoreEdge bias keeps the immediate
                    // waterline denser so the surf peak survives the hole cut.
                    float shoreHoleFloor = math.lerp(0.43f, 0.17f, shoreBand);
                    float shoreHole = math.smoothstep(shoreHoleFloor, shoreHoleFloor + 0.24f,
                        shoreLace + 0.11f * shoreEdge);
                    // Do not double-count where the breaker/main foam already covers the water.
                    // Crest's shore deposit is strength 2 at 0.65 m; our master field defaults to
                    // 0.5, so the internal gain keeps a default shoreline readable without changing
                    // the authoring range (0 still turns it off).
                    shoreFoamAmount = math.saturate(shoreAlpha * oceanShoreFoam * 2.96f) * shoreHole
                        * (1f - 0.65f * foamAmount) * (1f - 0.5f * shoreBreak);
                    float3 shoreAlb = new float3(0.92f, 0.93f, 0.90f);
                    shoreFoamColor = shoreAlb * foamLight + shoreAlb * sunRadiance * (0.16f * foamBack);
                }

                // ---- Plan A persistent foam + Plan B composition (only when state is valid) ----
                // State off/invalid skips this whole block: the stateless path above is exact.
                if (oceanFoamStateValid == 1)
                {
                    float2 stateUv = (q - new float2(oceanFoamStateOriginX, oceanFoamStateOriginZ)) /
                        math.max(oceanFoamStateDomainM, 1f);
                    float2 stateEdge = math.min(stateUv, new float2(1f, 1f) - stateUv);
                    float stateWeight = math.smoothstep(0f, 0.15f, math.min(stateEdge.x, stateEdge.y));
                    float stateFoam = math.saturate(oceanFoamState.SampleLevel(math.saturate(stateUv), 0f)) * stateWeight;
                    // Blend the state amount with the stateless source over the 15% window edge
                    // and the far field, then drive the shared sharp threshold + lace + feather.
                    float foamField = math.lerp(foamSource, stateFoam, stateWeight);
                    float threshold = math.saturate(1f - foamField);
                    float feather = 0.40f;
                    float whiteFoam = FoamStateCoverage(wf, threshold, feather, footprintM, distanceM, seaTime);
                    // Same small-caps breakup and distance fade as the stateless path so the
                    // persistent state cannot reintroduce broad low-res sheets.
                    whiteFoam *= FoamCapMask(wf, seedOff, distanceM);
                    float3 foamN2 = normal;
                    float normalStrength = 2.4f * (1f - math.smoothstep(0.35f, 2.2f, footprintM));
                    if (normalStrength > 0.02f)
                    {
                        float dd = math.max(0.25f * footprintM, 0.04f);
                        float fx = FoamStateCoverage(wf + new float2(dd / stretch, 0f), threshold, feather,
                            footprintM, distanceM, seaTime);
                        float fz = FoamStateCoverage(wf + new float2(0f, dd), threshold, feather,
                            footprintM, distanceM, seaTime);
                        foamN2 = math.normalize(normal +
                            new float3(-(fx - whiteFoam), 0f, -(fz - whiteFoam)) * normalStrength);
                    }
                    float fresh2 = math.saturate(stateFoam * 1.5f);
                    float3 foamAlbedo2 = math.lerp(foamOldAlb, foamFreshAlb, fresh2);
                    float foamNdl2 = math.saturate(math.dot(foamN2, sunDir));
                    float3 foamLight2 = sunRadiance * (0.52f * foamNdl2 + 0.04f)
                        + skyUp * (0.46f * foamAmbient) + skyReflection * 0.06f;
                    float patternAO2 = 0.62f + 0.38f * whiteFoam;
                    float3 foamLit2 = foamAlbedo2 * foamLight2 * patternAO2;
                    float foamThin2 = 1f - math.saturate(whiteFoam * 1.25f);
                    foamLit2 += foamAlbedo2 * sunRadiance * (foamBack * 0.42f * foamThin2);
                    float3 foamRefl2 = ReflectionDirection(rayDir, foamN2);
                    float foamSpec2 = math.pow(math.saturate(math.dot(foamRefl2, sunDir)), 220f);
                    foamLit2 += sunRadiance * (foamSpec2 * 0.30f * (0.30f + 0.70f * whiteFoam)
                        * (0.45f + 0.55f * foamAmbient));
                    // Lower alpha cap (Crest demo alpha 0.686): lace edges and old foam let water through.
                    foamAmount = math.saturate(whiteFoam * oceanFoam * 0.70f)
                        * FoamFarFade(distanceM)
                        * (1f - 0.35f * shallowK * (1f - 0.75f * shoreBreak));
                    foamColor = foamLit2;
                    foamLaceDbg = foamField;
                    foamErosionDbg = threshold;
                    foamDenseDbg = whiteFoam;
                    foamFreshDbg = fresh2;
                    foamAlphaDbg = foamAmount;
                }

                // ---- near-field froth micro detail (adaptive resolution) ----
                // A close-up camera resolves ~8 cm froth cells that the 0.35-1.4 m lace octaves
                // cannot show: dark pinholes cut the alpha and bright bubble rims lift the
                // colour, so foam reads as frothy lace instead of a smooth milky sheet. Gated on
                // distance + footprint, so high-camera/fixed views (water > ~7 m) are untouched.
                float microNear = (1f - math.smoothstep(2.0f, 10.0f, distanceM))
                    * (1f - math.smoothstep(0.03f, 0.10f, footprintM));
                if (oceanTier >= 2 && microNear > 0.001f && foamAmount > 0.005f)
                {
                    // 8 cm froth cells: pockets are pinholes (alpha removed), cell borders are
                    // bright bubble rims that keep the foam structure.
                    float2 mp = wf / 0.085f + new float2(5.3f, 2.9f);
                    float2 mw = FoamWorleyF1F2(mp, foamSeed + 29f);
                    float mRim = 1f - math.saturate((mw.y - mw.x) * 2.3f);
                    float mPocket = math.saturate(1f - mw.x * 1.35f);
                    float mHole = math.smoothstep(0.20f, 0.85f, mPocket) * (1f - 0.75f * mRim);
                    // 22 cm bubbles add a second scale so the froth is not a uniform stipple.
                    float2 mp2 = wf / 0.22f + new float2(1.7f, 7.3f);
                    float2 mw2 = FoamWorleyF1F2(mp2, foamSeed + 31f);
                    float mRim2 = 1f - math.saturate((mw2.y - mw2.x) * 2.0f);
                    float mPocket2 = math.saturate(1f - mw2.x * 1.25f);
                    float mHole2 = math.smoothstep(0.25f, 0.85f, mPocket2) * (1f - 0.75f * mRim2);
                    float mHoleAll = math.saturate(mHole * 0.65f + mHole2 * 0.45f);
                    float mRimAll = math.saturate(mRim * 0.55f + mRim2 * 0.45f);
                    foamAmount *= math.lerp(1f, 1f - 0.80f * mHoleAll, microNear);
                    foamColor *= math.lerp(1f, 0.45f + 0.75f * mRimAll, microNear);
                }

                foamAlphaDbg = math.saturate(foamAmount + shoreFoamAmount);
                foamFreshDbg = math.max(foamFreshDbg, 0.65f * shoreFoamAmount);
            }
            if (foamAmount > 0f)
                water = math.lerp(water, foamColor, foamAmount);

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
                // Wet sand continues under the soft waterline: tint the pre-water beach before
                // blending so there is no dry lip between the wet beach and the washed edge.
                float3 preCol = oceanColorBeforeTex[pixel].rgb;
                if (shoreLook > 0f && oceanDebug == 0 && fade < 0.999f)
                {
                    float3 wetCol;
                    float wet;
                    WetSandTint(pixel, origin, rayDir, preDist, seaTime, out wetCol, out wet);
                    preCol = wetCol;
                }
                water = math.lerp(preCol, water, fade);
            }

            // Terrain shoreline foam overlay: terrain-only full pixels, applied after the soft
            // waterline so the waterline blend cannot erase it. No shallow damping, no primitives.
            if (shoreFoamAmount > 0f)
                water = math.lerp(water, shoreFoamColor, shoreFoamAmount);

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
            else if (oceanDebug == 3) outColor = new float3(foamBreakingDbg, foamFoldCoreDbg, foamEnvelopeDbg);
            else if (oceanDebug == 4) outColor = new float3(foamLaceDbg, foamErosionDbg, foamAlphaDbg);
            else if (oceanDebug == 5) outColor = new float3(shoreFoamAmount, foamBubbleDbg, foamDenseDbg);
            else if (oceanDebug == 6) outColor = new float3(foamFreshDbg, 1f - foamFreshDbg, foamAlphaDbg);
            else if (oceanDebug == 7) outColor = new float3(math.saturate(hitDepth / 4f), math.saturate(depthColumn / 4f), shoreBreakDbg);
            else if (oceanDebug == 8) outColor = new float3(ssrWeight, math.saturate(ssrDistance / 64f), math.saturate(ssrSteps / 28f));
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
