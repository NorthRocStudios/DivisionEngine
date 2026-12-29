//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Ocean Fluid liquid render pass (Stage 1).
//
// Full-screen 8x8 compute that reconstructs the same jittered camera ray and checkerboard
// pixel mapping as OceanSeascapeShader, sphere-traces the particle SDF over the 12 m cage,
// depth-tests against the pre-liquid G-buffer snapshot, shades with the matched ocean surface
// Fresnel / sky-LUT / GGX / deep-body / optics / foam look and writes the SDF G-buffer
// records. The pass runs after RunOceanocean surfaceSurface and before SkyDetail. The host only
// dispatches it for debug views None (0), Mask (3) and Particles (6): OceanOnly (1),
// Feedback (4) and Pressure (5) skip the liquid pass, and FlipOnly (2) is this same pass
// with the ocean surface shader's writes suppressed.
//
// Behaviour
// ---------
// 1. Pixel/parity: pixel.x = local.x*2 + ((frameIndex&1) ^ (local.y&1)) when
//    enableCheckerboard == 1; out-of-frame threads return. The host dispatches half width
//    under checkerboard, exactly like the ocean surface pass.
// 2. Snapshot: pre = oceanFluidDepthBefore[pixel], preMat = oceanFluidMaterialBefore[pixel],
//    preColor = oceanFluidColorBefore[pixel]. Partial-coverage pixels (preMat.w < 0.999)
//    are left untouched for CTSS. preDist = pre.r*(far-near); preIsSky = |pre.gba|^2 <= 0.01.
// 3. Camera: a camera origin inside the SDF liquid (SampleSdf(origin) < 0) skips the whole
//    pass (first-person submersion is out of scope). The ray enters the cage AABB; the SDF
//    is traced with conservative steps  step = clamp(max(SampleSdf*traceStepScale, 0.008),
//    ..., 0.4 m)  for at most traceSteps samples, with a hit at d < traceEpsilon. The 0.4 m
//    cap keeps the 4 m empty-space sentinel from leaping through the surface; a hit is then
//    refined on its bracket [prevT, tHit] by a bounded fine scan + bisection to recover the
//    first crossing (see TraceSdf / RefineSdfHit).
// 4. SampleSdf is cell-centred trilinear over oceanFluidSdf (idx = z*res*res + y*res + x)
//    with sdfDx as the voxel size; outside the box it returns a positive distance
//    (4 m + distance to the box).
// 5. Depth test: a sky snapshot always adopts; otherwise the hit must satisfy
//    tHit < preDist - max(0.01, 1e-4*tHit). Edge fade: smoothstep over edgeFadeM from the
//    cage side faces and the bottom; fade <= 0.001 skips the pixel (the G-buffer stays
//    pre-liquid).
// 6. Normal: central differences of SampleSdf with eps = max(0.015, 0.6*sdfDx), normalized
//    and flipped to face the camera.
// 7. Shading (matched to OceanSeascapeShader): Schlick F0 0.0204 capped at 0.55, cloud
//    sky-view LUT reflection with gain, ocean surface deep body + seaBase lift + wrap glow +
//    crest tint (h = pos.y - oceanLevel, default seaAmp 0.6), optional Beer-Lambert body
//    via OceanGenera when oceanWaterOptics > 0, shallow tint from depthRay/depthColumn
//    (OceanSettings defaults: tint 1, 4 m, colour 0.055/0.22/0.20) when optics <= 0,
//    distance-widened GGX sun highlight, and foam mixed with the ocean surface foam colour.
//    Foam amount = saturate(max(feedbackFoam*0.8, speedFoam*0.65)) with
//    speedFoam = saturate((sampleSpeed - 2)/8); oceanFoam is the master gate (<= 0 = no
//    foam) and oceanFluidFoamEnabled must be > 0. oceanFluidFeedback is sampled bilinearly
//    at (pos.xz - (feedbackOriginX, feedbackOriginZ)) / feedbackExtentM with clamped UVs
//    and the ocean surface 24x edge window; oceanFluidSpeed is trilinearly sampled on the SDF
//    grid. Edge blend: color = lerp(preColor.rgb, water, fade).
// 8. Debug: oceanFluidDebug == 3 (Mask) replaces the colour with
//    lerp(preColor.rgb, (0.1,1.0,0.2), fade); == 6 (Particles) tints by speed foam
//    blue -> white -> red, edge-blended the same way. The G-buffer writes are identical
//    for every adopted pixel (debug included).
// 9. G-buffer write: outputTexture = (max(color,0), 1); depthNormals = (tHit/depthSpan,
//    normal); materialBuffer = (0.08 roughness, 0, 0, 1); reflectionTexture and
//    refractionTexture = (0,0,0,1); entityIdBuffer[pixel.x + pixel.y*width] =
//    uint2(uint.MaxValue, uint.MaxValue); primaryPosition = (pos, 0).
//
// Exact kernel / uniforms / resources
// -----------------------------------
// Kernel: Execute [Kernel(8, 8, 1)]
//
// Uniforms (in declaration order; names/types are the host binding contract):
//   float  width
//   float  height
//   float  aspect
//   float2 jitter
//   int    enableCheckerboard
//   int    frameIndex
//   int    sdfResolution
//   float  sdfDx
//   float3 boxMin
//   float3 boxSize
//   float  edgeFadeM
//   int    traceSteps
//   float  traceEpsilon
//   float  traceStepScale
//   float  oceanLevel
//   float4 oceanDeepColor
//   int    oceanReflectionEnabled
//   float  oceanReflectionGain
//   float  oceanSunHighlightStrength
//   float  oceanWaterOptics
//   float3 oceanWaterAbsorption
//   float3 oceanWaterScattering
//   float4 oceanWaterDeepColor
//   float  oceanWaterMaxPathM
//   float  oceanFoam
//   float  oceanFluidFoamEnabled
//   int    oceanFluidDebug
//   float  feedbackOriginX
//   float  feedbackOriginZ
//   float  feedbackExtentM
//
// SRVs (9, in declaration order):
//   StructuredBuffer<SDFWorldDTO>  worldData
//   Texture2D<float4>              atmosphereSkyView
//   Texture2D<float4>              atmosphereClearSkyView
//   StructuredBuffer<float>        oceanFluidSdf      (signed metres, cell-centred)
//   StructuredBuffer<float>        oceanFluidSpeed    (max contributing speed m/s)
//   Texture2D<float4>              oceanFluidDepthBefore
//   Texture2D<float4>              oceanFluidColorBefore
//   Texture2D<float4>              oceanFluidMaterialBefore
//   Texture2D<float4>              oceanFluidFeedback (bilinear 48 m feedback field)
//
// UAVs (7, in declaration order):
//   RWTexture2D<float4> outputTexture
//   RWTexture2D<float4> depthNormals
//   RWTexture2D<float4> materialBuffer
//   RWTexture2D<float4> reflectionTexture
//   RWTexture2D<float4> refractionTexture
//   RWTexture2D<float4> primaryPosition
//   RWBuffer<uint2>     entityIdBuffer
//
// Notes / deliberate choices
// --------------------------
// * `sdfDx` is declared here (the host binds it) so the SDF grid voxel size and normal
//   epsilon do not have to be re-derived from boxSize/sdfResolution.
// * `oceanFluidFoamEnabled` is a float uniform as bound by the host; it is tested as > 0.
// * The SDF cache writes 4 m for empty space, which is not a conservative bound everywhere
//   (Scatter only stamps each particle's voxel AABB). The 0.4 m step cap and the
//   first-crossing refinement are what keep the tracer from stepping 0.7*4 m through the
//   surface; the refinement adds at most 18 samples after a hit.
// * SunHighlight uses the ocean surface baseline GGX alpha formula without the optional
//   oceanWindRoughness add (those uniforms are not part of this pass's set).
// * SampleOceanClearSkyView is carried over for parity with OceanSeascapeShader and
//   atmosphereClearSkyView is bound, while the above-water liquid shading uses the
//   cloud-inclusive sky-view LUT exactly like the ocean surface.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering.ShaderUtilities;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// Full-screen sphere-traced liquid surface pass: SDF trace against the particle field,
    /// ocean-surface-matched shading and the SDF G-buffer write. See the file header for the exact
    /// uniform/resource contract and trace behaviour.
    /// </summary>
    [Shader]
    public struct OceanFluidRenderShader
    {
        // ----------------------------------------------------------------------------
        // Frame / camera uniforms (set by the host from world data and the camera).
        // ----------------------------------------------------------------------------

        /// <summary>Frame width in pixels.</summary>
        public float width;

        /// <summary>Frame height in pixels.</summary>
        public float height;

        /// <summary>Frame aspect ratio (width / height).</summary>
        public float aspect;

        /// <summary>Temporal anti-aliasing jitter in pixels (zero when TAA is off).</summary>
        public float2 jitter;

        /// <summary>1 when checkerboard rendering is active: this dispatch covers half the pixels.</summary>
        public int enableCheckerboard;

        /// <summary>Frame index used for the checkerboard parity (frameIndex &amp; 1).</summary>
        public int frameIndex;

        // ----------------------------------------------------------------------------
        // SDF grid / cage uniforms.
        // ----------------------------------------------------------------------------

        /// <summary>SDF grid resolution per axis (48 / 64 / 80). Cubic grid.</summary>
        public int sdfResolution;

        /// <summary>SDF voxel size in metres (boxSize.x / sdfResolution; 12 m cage).</summary>
        public float sdfDx;

        /// <summary>World-space minimum corner of the cage/SDF box, metres.</summary>
        public float3 boxMin;

        /// <summary>World-space size of the cage/SDF box, metres.</summary>
        public float3 boxSize;

        /// <summary>Soft fade width in metres from the cage side faces and bottom.</summary>
        public float edgeFadeM;

        /// <summary>Maximum number of sphere-trace samples.</summary>
        public int traceSteps;

        /// <summary>Sphere-trace hit threshold, metres (d &lt; traceEpsilon is a hit).</summary>
        public float traceEpsilon;

        /// <summary>Step safety factor on the sampled SDF (0.7; step = d*scale, capped at 0.4 m).</summary>
        public float traceStepScale;

        // ----------------------------------------------------------------------------
        // ocean-surface-matched shading uniforms.
        // ----------------------------------------------------------------------------

        /// <summary>World-Y datum of mean sea level, metres.</summary>
        public float oceanLevel;

        /// <summary>1 when oceanShoreDepth is enabled; non-sky pre pixels adopt the liquid only then (matches the ocean surface depth rule).</summary>
        public int oceanShoreDepth;

        /// <summary>Linear deep-water body colour (rgb); alpha ignored.</summary>
        public float4 oceanDeepColor;

        /// <summary>1 = mix in the sky-LUT reflection; 0 = body + sun highlight only.</summary>
        public int oceanReflectionEnabled;

        /// <summary>Gain on the sampled sky reflection (1 = calibrated against the SDF sky).</summary>
        public float oceanReflectionGain;

        /// <summary>Scale on the GGX sun highlight; 0 removes the glint.</summary>
        public float oceanSunHighlightStrength;

        /// <summary>0 = ocean surface baseline body; &gt;0 = Beer-Lambert absorption/scattering body.</summary>
        public float oceanWaterOptics;

        /// <summary>Per-channel absorption coefficients (1/m).</summary>
        public float3 oceanWaterAbsorption;

        /// <summary>Per-channel scattering coefficients (1/m); extinction = absorption + scattering.</summary>
        public float3 oceanWaterScattering;

        /// <summary>Asymptotic scattering colour (linear) for the Beer-Lambert body.</summary>
        public float4 oceanWaterDeepColor;

        /// <summary>Cap on the in-water ray path used by Beer-Lambert, metres.</summary>
        public float oceanWaterMaxPathM;

        /// <summary>Foam master strength (0 = foam gate off; the liquid foam amount is not scaled by it).</summary>
        public float oceanFoam;

        /// <summary>1/positive = enable FLIP/feedback foam on the liquid (host binds a float).</summary>
        public float oceanFluidFoamEnabled;

        /// <summary>Ocean Fluid debug view id: 3 = Mask, 6 = Particles (other values: normal shading).</summary>
        public int oceanFluidDebug;

        /// <summary>World X origin of the 48 m feedback field, metres.</summary>
        public float feedbackOriginX;

        /// <summary>World Z origin of the 48 m feedback field, metres.</summary>
        public float feedbackOriginZ;

        /// <summary>Side length of the feedback field, metres.</summary>
        public float feedbackExtentM;

        // ----------------------------------------------------------------------------
        // SRVs: bind names and declaration order are the host contract.
        // ----------------------------------------------------------------------------

        /// <summary>World/scene DTOs: camera ray basis, near/far, sun, sky scale, time.</summary>
        [ShaderResource] public StructuredBuffer<SDFWorldDTO> worldData;

        /// <summary>Cloud-inclusive equirect sky-view LUT (same mapping/calibration as the SDF sky).</summary>
        [ShaderResource] public Texture2D<float4> atmosphereSkyView;

        /// <summary>Clear-sky equirect sky-view LUT (bound for parity with the ocean surface pass).</summary>
        [ShaderResource] public Texture2D<float4> atmosphereClearSkyView;

        /// <summary>Particle SDF, signed metres, negative inside; idx = z*res*res + y*res + x, cell-centred.</summary>
        [ShaderResource] public StructuredBuffer<float> oceanFluidSdf;

        /// <summary>Max contributing particle speed per SDF voxel, m/s (same linear layout).</summary>
        [ShaderResource] public StructuredBuffer<float> oceanFluidSpeed;

        /// <summary>Pre-liquid depth snapshot: r = depth/(far-near), gba = world normal.</summary>
        [ShaderResource] public Texture2D<float4> oceanFluidDepthBefore;

        /// <summary>Pre-liquid linear HDR colour snapshot (edge blend / Mask background).</summary>
        [ShaderResource] public Texture2D<float4> oceanFluidColorBefore;

        /// <summary>Pre-liquid material snapshot: w = CTSS captured-surface fraction (&lt; 0.999 = partial).</summary>
        [ShaderResource] public Texture2D<float4> oceanFluidMaterialBefore;

        /// <summary>Local feedback field: (eta, d eta/dx, d eta/dz, foam) over the 48 m world-anchored field.</summary>
        [ShaderResource] public Texture2D<float4> oceanFluidFeedback;

        // ----------------------------------------------------------------------------
        // UAVs: bind names and declaration order are the host contract. The output types
        // and write conventions match OceanSeascapeShader exactly.
        // ----------------------------------------------------------------------------

        /// <summary>Radiance output (linear HDR, pre-AP; alpha 1).</summary>
        [ShaderResource] public RWTexture2D<float4> outputTexture;

        /// <summary>Depth and normal write: r = ray length/(far-near), gba = unit world normal.</summary>
        [ShaderResource] public RWTexture2D<float4> depthNormals;

        /// <summary>Material G-buffer: (roughness 0.08, 0, flags = 0, coverage = 1).</summary>
        [ShaderResource] public RWTexture2D<float4> materialBuffer;

        /// <summary>SDF reflection channel: cleared to zero on every adopted liquid pixel.</summary>
        [ShaderResource] public RWTexture2D<float4> reflectionTexture;

        /// <summary>SDF refraction channel: cleared to zero on every adopted liquid pixel.</summary>
        [ShaderResource] public RWTexture2D<float4> refractionTexture;

        /// <summary>Primary hit position (xyz) and unused w.</summary>
        [ShaderResource] public RWTexture2D<float4> primaryPosition;

        /// <summary>Entity id buffer: cleared to 0xFFFFFFFF on every adopted liquid pixel.</summary>
        [ShaderResource] public RWBuffer<uint2> entityIdBuffer;

        // ----------------------------------------------------------------------------
        // Compile-time constants (ocean surface shading calibration + SDF trace refinement).
        // ----------------------------------------------------------------------------

        /// <summary>Schlick F0 for water (n = 1.333 -> 0.0204).</summary>
        private const float SeaF0 = 0.0204f;

        /// <summary>ocean surface grazing Fresnel cap (keeps the teal body readable).</summary>
        private const float SeaFresnelCap = 0.55f;

        /// <summary>Same sky-view calibration the SDF uses (AtmosphereSkyCalibration = 0.12).</summary>
        private const float SeaSkyCalibration = 0.12f;

        /// <summary>Distance-widened GGX highlight constant: Phong exponent s = 600 / t.</summary>
        private const float SeaGlintDistance = 600f;

        /// <summary>Water roughness written to materialBuffer.x (flags zero: denoisers skip).</summary>
        private const float SeaWaterRoughness = 0.08f;

        /// <summary>Liquid crest-tint reference amplitude, metres (calibrated at 0.6 m).</summary>
        private const float CrestTintAmpM = 0.6f;

        /// <summary>OceanSettings default shallow tint strength (no shallow uniforms in this pass).</summary>
        private const float ShallowTintDefault = 1f;

        /// <summary>OceanSettings default 1/e shallow-tint depth, metres.</summary>
        private const float ShallowDepthDefaultM = 4f;

        /// <summary>Minimum SDF trace step, metres.</summary>
        private const float SdfMinStepM = 0.008f;

        /// <summary>Hard cap on an SDF trace step, metres (empty-space sentinel safety).</summary>
        private const float SdfMaxStepM = 0.4f;

        /// <summary>Minimum fine-scan step used to bracket the first crossing after a coarse hit, metres.</summary>
        private const float SdfRefineScanM = 0.03f;

        /// <summary>Maximum fine-scan samples per hit refinement.</summary>
        private const int SdfRefineMaxScan = 12;

        /// <summary>Bisection iterations after the fine scan (each halves the bracket).</summary>
        private const int SdfRefineBisect = 6;

        /// <summary>Empty-space positive distance written by the SDF finalizer, metres.</summary>
        private const float SdfEmptyDistanceM = 4f;

        // ----------------------------------------------------------------------------
        // SDF grid sampling (cell-centred trilinear, idx = z*res*res + y*res + x).
        // ----------------------------------------------------------------------------

        /// <summary>
        /// Trilinear signed distance at a world position, in metres. Cell (i,j,k) is centred
        /// at boxMin + (i+0.5, j+0.5, k+0.5)*sdfDx. Outside the cage box the SDF is undefined,
        /// so a positive distance (4 m + distance to the box) is returned; the sphere trace
        /// itself only samples inside the box (ray clipped to the cage AABB).
        /// </summary>
        private float SampleSdf(float3 pos)
        {
            float3 boxMax = boxMin + boxSize;
            float outX = math.max(math.max(boxMin.x - pos.x, pos.x - boxMax.x), 0f);
            float outY = math.max(math.max(boxMin.y - pos.y, pos.y - boxMax.y), 0f);
            float outZ = math.max(math.max(boxMin.z - pos.z, pos.z - boxMax.z), 0f);
            if (outX > 0f || outY > 0f || outZ > 0f)
                return SdfEmptyDistanceM + math.sqrt(outX * outX + outY * outY + outZ * outZ);

            int res = math.max(sdfResolution, 2);
            float dx = math.max(sdfDx, 1e-5f);
            float maxCell = (float)res - 1f;
            float gx = math.clamp((pos.x - boxMin.x) / dx - 0.5f, 0f, maxCell);
            float gy = math.clamp((pos.y - boxMin.y) / dx - 0.5f, 0f, maxCell);
            float gz = math.clamp((pos.z - boxMin.z) / dx - 0.5f, 0f, maxCell);

            int x0 = (int)math.floor(gx);
            int y0 = (int)math.floor(gy);
            int z0 = (int)math.floor(gz);
            int x1 = math.min(x0 + 1, res - 1);
            int y1 = math.min(y0 + 1, res - 1);
            int z1 = math.min(z0 + 1, res - 1);
            float tx = gx - (float)x0;
            float ty = gy - (float)y0;
            float tz = gz - (float)z0;

            int plane = res * res;
            int z0Base = z0 * plane;
            int z1Base = z1 * plane;
            int y0Row = y0 * res;
            int y1Row = y1 * res;

            float c000 = oceanFluidSdf[z0Base + y0Row + x0];
            float c100 = oceanFluidSdf[z0Base + y0Row + x1];
            float c010 = oceanFluidSdf[z0Base + y1Row + x0];
            float c110 = oceanFluidSdf[z0Base + y1Row + x1];
            float c001 = oceanFluidSdf[z1Base + y0Row + x0];
            float c101 = oceanFluidSdf[z1Base + y0Row + x1];
            float c011 = oceanFluidSdf[z1Base + y1Row + x0];
            float c111 = oceanFluidSdf[z1Base + y1Row + x1];

            float a00 = math.lerp(c000, c100, tx);
            float a10 = math.lerp(c010, c110, tx);
            float a01 = math.lerp(c001, c101, tx);
            float a11 = math.lerp(c011, c111, tx);
            float b0 = math.lerp(a00, a10, ty);
            float b1 = math.lerp(a01, a11, ty);
            return math.lerp(b0, b1, tz);
        }

        /// <summary>
        /// Trilinear particle speed (m/s) at a world position; same cell-centred layout as
        /// SampleSdf. Outside the cage box the speed field is zero.
        /// </summary>
        private float SampleSpeedField(float3 pos)
        {
            float3 boxMax = boxMin + boxSize;
            if (pos.x < boxMin.x || pos.x > boxMax.x || pos.y < boxMin.y || pos.y > boxMax.y ||
                pos.z < boxMin.z || pos.z > boxMax.z)
                return 0f;

            int res = math.max(sdfResolution, 2);
            float dx = math.max(sdfDx, 1e-5f);
            float maxCell = (float)res - 1f;
            float gx = math.clamp((pos.x - boxMin.x) / dx - 0.5f, 0f, maxCell);
            float gy = math.clamp((pos.y - boxMin.y) / dx - 0.5f, 0f, maxCell);
            float gz = math.clamp((pos.z - boxMin.z) / dx - 0.5f, 0f, maxCell);

            int x0 = (int)math.floor(gx);
            int y0 = (int)math.floor(gy);
            int z0 = (int)math.floor(gz);
            int x1 = math.min(x0 + 1, res - 1);
            int y1 = math.min(y0 + 1, res - 1);
            int z1 = math.min(z0 + 1, res - 1);
            float tx = gx - (float)x0;
            float ty = gy - (float)y0;
            float tz = gz - (float)z0;

            int plane = res * res;
            int z0Base = z0 * plane;
            int z1Base = z1 * plane;
            int y0Row = y0 * res;
            int y1Row = y1 * res;

            float c000 = oceanFluidSpeed[z0Base + y0Row + x0];
            float c100 = oceanFluidSpeed[z0Base + y0Row + x1];
            float c010 = oceanFluidSpeed[z0Base + y1Row + x0];
            float c110 = oceanFluidSpeed[z0Base + y1Row + x1];
            float c001 = oceanFluidSpeed[z1Base + y0Row + x0];
            float c101 = oceanFluidSpeed[z1Base + y0Row + x1];
            float c011 = oceanFluidSpeed[z1Base + y1Row + x0];
            float c111 = oceanFluidSpeed[z1Base + y1Row + x1];

            float a00 = math.lerp(c000, c100, tx);
            float a10 = math.lerp(c010, c110, tx);
            float a01 = math.lerp(c001, c101, tx);
            float a11 = math.lerp(c011, c111, tx);
            float b0 = math.lerp(a00, a10, ty);
            float b1 = math.lerp(a01, a11, ty);
            return math.lerp(b0, b1, tz);
        }

        // ----------------------------------------------------------------------------
        // SDF normal, cage intersection and sphere trace.
        // ----------------------------------------------------------------------------

        /// <summary>
        /// Outward SDF normal from central differences with eps = max(0.015, 0.6*sdfDx).
        /// Returns the fallback direction when the gradient is degenerate.
        /// </summary>
        private float3 SdfNormal(float3 pos, float3 fallback)
        {
            float e = math.max(0.015f, 0.6f * math.max(sdfDx, 1e-5f));
            float gx = SampleSdf(pos + new float3(e, 0f, 0f)) - SampleSdf(pos - new float3(e, 0f, 0f));
            float gy = SampleSdf(pos + new float3(0f, e, 0f)) - SampleSdf(pos - new float3(0f, e, 0f));
            float gz = SampleSdf(pos + new float3(0f, 0f, e)) - SampleSdf(pos - new float3(0f, 0f, e));
            float3 n = new float3(gx, gy, gz);
            float len = math.length(n);
            if (!(len > 1e-6f)) return fallback;
            return math.normalize(n);
        }

        /// <summary>Ray vs cage AABB (slab test); tEnter is clamped to &gt;= 0.</summary>
        private bool IntersectCage(float3 origin, float3 dir, out float tEnter, out float tExit)
        {
            float3 boxMax = boxMin + boxSize;
            float invX = 1f / (math.abs(dir.x) > 1e-6f ? dir.x : (dir.x >= 0f ? 1e-6f : -1e-6f));
            float invY = 1f / (math.abs(dir.y) > 1e-6f ? dir.y : (dir.y >= 0f ? 1e-6f : -1e-6f));
            float invZ = 1f / (math.abs(dir.z) > 1e-6f ? dir.z : (dir.z >= 0f ? 1e-6f : -1e-6f));
            float tx0 = (boxMin.x - origin.x) * invX;
            float tx1 = (boxMax.x - origin.x) * invX;
            float ty0 = (boxMin.y - origin.y) * invY;
            float ty1 = (boxMax.y - origin.y) * invY;
            float tz0 = (boxMin.z - origin.z) * invZ;
            float tz1 = (boxMax.z - origin.z) * invZ;
            float xLo = math.min(tx0, tx1);
            float xHi = math.max(tx0, tx1);
            float yLo = math.min(ty0, ty1);
            float yHi = math.max(ty0, ty1);
            float zLo = math.min(tz0, tz1);
            float zHi = math.max(tz0, tz1);
            tEnter = math.max(math.max(xLo, yLo), math.max(zLo, 0f));
            tExit = math.min(math.min(xHi, yHi), zHi);
            return tExit > tEnter;
        }

        /// <summary>
        /// Recover the first d &lt; eps crossing inside a coarse bracket [t0, t1] where the
        /// sample at t0 was &gt;= eps and the sample at t1 is &lt; eps. A bounded linear scan
        /// brackets the first crossing, then bisection tightens it. The coarse step may have
        /// leapt over the surface because empty cells hold the 4 m sentinel; this keeps the
        /// reported hit on the near surface instead of inside the liquid.
        /// </summary>
        private bool RefineSdfHit(float3 origin, float3 dir, float t0, float t1, float eps, out float tHit)
        {
            tHit = t1;
            float span = t1 - t0;
            if (!(span > 1e-4f)) return true;

            float scanStep = math.max(SdfRefineScanM, 0.25f * math.max(sdfDx, 1e-5f));
            int n = math.clamp((int)math.ceil(span / scanStep), 1, SdfRefineMaxScan);
            float dt = span / (float)n;
            float lo = t0;
            for (int k = 1; k <= n; k++)
            {
                float hi = t0 + dt * (float)k;
                float dHi = SampleSdf(origin + dir * hi);
                if (dHi < eps)
                {
                    for (int b = 0; b < SdfRefineBisect; b++)
                    {
                        float mid = 0.5f * (lo + hi);
                        float dMid = SampleSdf(origin + dir * mid);
                        if (dMid < eps) hi = mid;
                        else lo = mid;
                    }
                    tHit = hi;
                    return true;
                }
                lo = hi;
            }
            tHit = t1;
            return true;
        }

        /// <summary>
        /// Conservative SDF sphere trace over the ray's cage span. Step = clamp(max(d * traceStepScale,
        /// 0.008), ..., 0.4 m); at most traceSteps samples; a hit is d &lt; traceEpsilon. A
        /// hit is refined by RefineSdfHit (at most 18 extra samples) to undo any overshoot
        /// caused by the 4 m empty-space sentinel.
        /// </summary>
        private bool TraceSdf(float3 origin, float3 dir, float tEnter, float tExit, out float tHit)
        {
            tHit = 0f;
            int budget = math.max(traceSteps, 1);
            float eps = math.max(traceEpsilon, 0.0005f);
            float t = tEnter;
            float d = SampleSdf(origin + dir * t);
            if (d < eps)
            {
                tHit = t;
                return true;
            }
            float prevT = t;
            float prevD = d;
            for (int i = 0; i < budget; i++)
            {
                float step = math.max(prevD * traceStepScale, SdfMinStepM);
                step = math.min(step, SdfMaxStepM);
                float tNew = prevT + step;
                if (tNew > tExit) break;
                float dNew = SampleSdf(origin + dir * tNew);
                if (dNew < eps)
                {
                    return RefineSdfHit(origin, dir, prevT, tNew, eps, out tHit);
                }
                prevT = tNew;
                prevD = dNew;
            }
            return false;
        }

        // ----------------------------------------------------------------------------
        // Feedback foam sampling, sky, Fresnel and GGX helpers (copied from
        // OceanSeascapeShader so the liquid matches the ocean surface).
        // ----------------------------------------------------------------------------

        /// <summary>
        /// Local feedback foam at the hit XZ: bilinear oceanFluidFeedback sample at
        /// (pos.xz - (feedbackOriginX, feedbackOriginZ)) / feedbackExtentM with clamped UVs
        /// and the same 24x edge window the ocean surface shader uses, so a texel edge cannot
        /// flash foam. Returns the foam channel in 0..1 (0 outside the field).
        /// </summary>
        private float SampleFluidFoam(float3 pos)
        {
            float extent = math.max(feedbackExtentM, 1f);
            float2 uvRaw = new float2(pos.x - feedbackOriginX, pos.z - feedbackOriginZ) / extent;
            float2 uv = math.saturate(uvRaw);
            float4 s = oceanFluidFeedback.SampleLevel(uv, 0f);
            float2 e = math.min(uv, new float2(1f, 1f) - uv);
            float edge = math.saturate(math.min(e.x, e.y) * 24f);
            return math.saturate(s.w * edge);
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
        /// Cloud-inclusive procedural-sky lookup: the exact SDF/ocean surface equirect mapping and
        /// 0.12 calibration, with no analytic sun disc (GGX is the only sun in the water).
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
        /// Clear-sky lookup with the same mapping and calibration as SampleOceanSkyView;
        /// carried over for parity with OceanSeascapeShader (the above-water liquid path
        /// reflects the cloud-inclusive LUT exactly like the ocean surface).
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
        /// Schlick Fresnel for water: F0 + (1 - F0)(1 - cos)^5, capped at 0.55 so grazing
        /// facets keep their body rather than becoming full sky mirrors (ocean surface cap).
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
        /// visibility, Fresnel at V.H); sunDir points toward the sun. The ocean surface glint
        /// widens with distance as Phong exponent s = 600/t, mapped to GGX alpha =
        /// sqrt(2/(s+2)). Uses the ocean surface baseline alpha (no optional wind-roughness add,
        /// which is not part of this pass's uniform set).
        /// </summary>
        private float3 SunHighlight(float3 normal, float3 viewDir, float3 sunDir, float3 sunRadiance,
            float t, float strength)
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
        /// Liquid kernel: reconstruct the jittered camera ray, trace the SDF, depth-test,
        /// shade, and write the SDF G-buffer data. Skipped pixels are left exactly as the
        /// pre-liquid snapshot holds them.
        /// </summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            // Same parity mapping as SDFShader3D.ResolvePixel / OceanSeascapeShader; the
            // other parity keeps last frame's writes.
            int2 localPixel = new int2((int)id.x, (int)id.y);
            int2 pixel;
            if (enableCheckerboard == 1)
            {
                int framePass = frameIndex & 1;
                pixel = new int2(localPixel.x * 2 + (framePass ^ (localPixel.y & 1)), localPixel.y);
            }
            else pixel = localPixel;
            if (pixel.x >= (int)width || pixel.y >= (int)height) return;

            float4 pre = oceanFluidDepthBefore[pixel];
            float4 preMat = oceanFluidMaterialBefore[pixel];
            float3 preColor = oceanFluidColorBefore[pixel].rgb;
            // CTSS partial-coverage pixels are owned by the SDF pass; the liquid pass leaves
            // their captured colour and G-buffer exactly as they are.
            if (preMat.w < 0.999f) return;
            // Underwater-owned pixels (TIR / volume shading) keep the ocean's medium; the
            // liquid pass must not overwrite them and drop the underwater flag.
            if (((int)preMat.z & 0x10) != 0) return;

            SDFWorldDTO world = worldData[0];
            float depthSpan = math.max(world.farPlane - world.nearPlane, 1e-4f);
            float preDist = pre.r * depthSpan;
            bool preIsSky = math.dot(pre.gba, pre.gba) <= 0.01f;

            float3 origin = world.cameraOrigin;
            // First-person submersion is out of scope: if the eye is inside the SDF liquid,
            // leave the captured frame untouched for this pass.
            if (SampleSdf(origin) < 0f) return;

            float2 uv = ((new float2(pixel.x + 0.5f, pixel.y + 0.5f) + jitter)
                / new float2(width, height)) * 2f - 1f;
            float3 rayDir = ShaderMath.GetCameraRayDirNew(aspect, uv, world.camScreenDist,
                world.camForward, world.camRight, world.camUp);

            float tEnter;
            float tExit;
            if (!IntersectCage(origin, rayDir, out tEnter, out tExit)) return;

            float tHit;
            if (!TraceSdf(origin, rayDir, tEnter, tExit, out tHit)) return;

            // Depth test against the pre-liquid snapshot: a sky snapshot adopts; geometry or
            // ocean surface water only when the liquid is in front (same bias as the ocean pass).
            if (!preIsSky)
            {
                // Same shore-depth rule as the ocean surface pass: captured geometry is only
                // adopted when oceanShoreDepth is enabled.
                if (oceanShoreDepth != 1) return;
                if (!(tHit < preDist - math.max(0.01f, tHit * 1e-4f))) return;
            }

            float3 pos = origin + rayDir * tHit;

            // Soft edge fade toward the cage side faces and the bottom so the liquid blends
            // into the ocean surface/background instead of ending on the cage walls.
            float3 boxMax = boxMin + boxSize;
            float sideX = math.min(pos.x - boxMin.x, boxMax.x - pos.x);
            float sideZ = math.min(pos.z - boxMin.z, boxMax.z - pos.z);
            float bottom = pos.y - boxMin.y;
            float edgeDist = math.min(math.min(sideX, sideZ), bottom);
            float fade = 1f;
            if (edgeFadeM > 1e-4f) fade = math.smoothstep(0f, edgeFadeM, edgeDist);
            if (fade <= 0.001f) return;

            float3 normal = SdfNormal(pos, -rayDir);
            if (math.dot(normal, rayDir) > 0f) normal = -normal;

            float sampleSpeed = SampleSpeedField(pos);
            float speedFoam = math.saturate((sampleSpeed - 2f) / 8f);

            float3 outColor = new float3(0f);
            if (oceanFluidDebug == 3)
            {
                // Coverage mask: liquid tinted green, edge-blended into the pre-liquid colour.
                outColor = math.lerp(preColor, new float3(0.1f, 1.0f, 0.2f), fade);
            }
            else if (oceanFluidDebug == 6)
            {
                // Particle speed/whitewater debug: blue (slow spray) -> white -> red (fast).
                float3 particleColor = math.lerp(new float3(0.05f, 0.25f, 1.0f),
                    new float3(1f, 1f, 1f), math.saturate(speedFoam * 2f));
                particleColor = math.lerp(particleColor, new float3(1f, 0.15f, 0.05f),
                    math.saturate(speedFoam * 2f - 1f));
                outColor = math.lerp(preColor, particleColor, fade);
            }
            else
            {
                float3 viewDir = -rayDir;
                float cosV = math.saturate(math.dot(normal, viewDir));
                float fresnel = FresnelWater(cosV);

                float3 sunDir = math.normalize(world.mainLightDir + new float3(1e-6f, 1e-6f, 1e-6f));
                float3 sunRadiance = world.sunColor.rgb * world.sunIntensity;
                float3 skyUp = SampleOceanSkyView(new float3(0f, 1f, 0f));
                float3 reflectionDir = ReflectionDirection(rayDir, normal);
                float3 skyReflection = SampleOceanSkyView(reflectionDir);

                // Water depth behind the liquid: ray path and vertical column from the
                // pre-liquid snapshot; sky pixels keep the ocean surface sentinel path/column.
                float depthRay = 400f;
                float depthColumn = 100f;
                if (!preIsSky)
                {
                    depthRay = math.clamp(preDist - tHit, 0f, 400f);
                    depthColumn = math.min(depthRay * math.abs(rayDir.y), 100f);
                }

                float h = pos.y - oceanLevel;
                float3 seaBase = new float3(0f, 0.09f, 0.18f);
                float3 seaWater = new float3(0.48f, 0.54f, 0.36f);
                float3 body = oceanDeepColor.rgb + seaBase * 0.5f;

                // Optional Beer-Lambert body: extinction c = a + b, body (1-T)*deep*light +
                // T*bottom over the capped ray-path depth. The ocean surface crest/wrap terms stay
                // additive afterwards, exactly as in OceanSeascapeShader.
                if (oceanWaterOptics > 0f)
                {
                    float3 extinction = OceanGenera.OceanWaterExtinction(
                        oceanWaterAbsorption, oceanWaterScattering);
                    float3 lightTerm = OceanGenera.OceanWaterLightTerm(world.sunColor.rgb,
                        world.sunIntensity, sunDir, skyUp);
                    float3 bottomColor = new float3(0.055f, 0.220f, 0.200f);
                    float pathM = math.min(depthRay, oceanWaterMaxPathM);
                    body = OceanGenera.OceanWaterBody(extinction, oceanWaterDeepColor.rgb,
                        lightTerm, bottomColor, pathM);
                }

                float nDotL = math.dot(normal, sunDir);
                float wrapGlow = math.pow(math.saturate(nDotL * 0.4f + 0.6f), 80f);
                body += seaWater * (0.16f * wrapGlow);
                float crestTint = math.saturate((h - 0.3f * CrestTintAmpM) /
                    (0.8f * CrestTintAmpM));
                float crestAtten = math.saturate(1f - 0.001f * tHit * tHit);
                body += seaWater * (0.22f * crestTint * crestAtten);

                // Shallow tint is deliberately omitted for the liquid: it is not terrain-gated
                // in this pass (no object-id table), and tinting splash surfaces in front of
                // the ocean/boat reintroduces the tinted-silhouette bug class fixed by
                // ocean-underwater-above. The deep body/optics above and the sky reflection
                // still match the ocean surface.

                float3 water;
                if (oceanReflectionEnabled == 1)
                    water = math.lerp(body, skyReflection * oceanReflectionGain, fresnel);
                else
                    water = body;
                water += SunHighlight(normal, viewDir, sunDir, sunRadiance, tHit,
                    oceanSunHighlightStrength);

                // Foam: local feedback foam at the hit XZ (bilinear/clamped oceanFluidFeedback
                // with the ocean surface edge window) plus fast-particle speed foam from
                // oceanFluidSpeed. oceanFoam is the master gate; the amount formula is the
                // contract formula. The ocean surface foam colour is reused verbatim.
                float feedbackFoam = SampleFluidFoam(pos);
                float foamAmount = 0f;
                if (oceanFoam > 0f && oceanFluidFoamEnabled > 0f)
                    foamAmount = math.saturate(math.max(feedbackFoam * 0.8f, speedFoam * 0.65f));
                if (foamAmount > 0f)
                {
                    float foamNdl = math.saturate(math.dot(normal, sunDir));
                    float3 foamLight = sunRadiance * (0.18f * foamNdl) + skyUp * 0.25f;
                    float3 foamColor = new float3(0.68f, 0.74f, 0.74f) * foamLight;
                    water = math.lerp(water, foamColor, foamAmount);
                }

                outColor = math.lerp(preColor, water, fade);
            }

            // SDF G-buffer write, identical field formats to OceanSeascapeShader: linear HDR
            // radiance, ray-length depth, unit world normal, cleared secondaries, no entity id.
            outputTexture[pixel] = new float4(math.max(outColor, new float3(0f)), 1f);
            depthNormals[pixel] = new float4(tHit / depthSpan, normal);
            materialBuffer[pixel] = new float4(SeaWaterRoughness, 0f, 0f, 1f);
            reflectionTexture[pixel] = new float4(0f, 0f, 0f, 1f);
            refractionTexture[pixel] = new float4(0f, 0f, 0f, 1f);
            entityIdBuffer[pixel.x + pixel.y * (int)width] = new uint2(uint.MaxValue, uint.MaxValue);
            primaryPosition[pixel] = new float4(pos, 0f);
        }
    }
}
