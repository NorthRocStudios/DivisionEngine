//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering.ShaderUtilities;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// Full-screen ocean surface pass. Handoff 01 reserved the uniform block and dispatch
    /// shape, 02 added the wind-wave fields and WaveHeightAt. Handoff 03 traces the
    /// world-anchored heightfield for sky pixels, depth-tests against the pre-water
    /// depth snapshot, writes the placeholder radiance plus the depth/normal handoff and
    /// exposes the coverage/depth debug views. Handoff 04 replaces the placeholder with
    /// Fresnel/sky/GGX shading; handoff 05 adds a shading-only detail normal band composed
    /// from baseSlope + detailSlope, never into the trace or heightfield. Doc 06 extends
    /// adoption to geometry. The G-buffer handoff contract lives at the top of
    /// RenderPipeline.Ocean.cs.
    /// </summary>
    [Shader]
    public struct OceanSurfaceShader
    {
        /// <summary>Width of the frame in pixels.</summary>
        public float width;

        /// <summary>Height of the frame in pixels.</summary>
        public float height;

        /// <summary>Frame aspect ratio (width / height).</summary>
        public float aspect;

        /// <summary>Temporal anti-aliasing jitter in pixels (zero when TAA is off).</summary>
        public float2 jitter;

        /// <summary>Frame index used for temporal decorrelation.</summary>
        public int frameIndex;

        /// <summary>Ocean clock in seconds: worldData.time * oceanTimeScale.</summary>
        public float oceanTime;

        /// <summary>Sea datum in world metres (world-space Y).</summary>
        public float oceanLevel;

        /// <summary>Global wave amplitude multiplier; 0 = mirror-calm.</summary>
        public float oceanWaveScale;

        /// <summary>Wave/FFT field seed.</summary>
        public int oceanSeed;

        /// <summary>Quality tier: 0 = Low, 1 = Medium, 2 = High.</summary>
        public int oceanQuality;

        /// <summary>Number of directional wave components (clamped 4..16).</summary>
        public int oceanWaveCount;

        /// <summary>Shortest wavelength in the wave ladder, in metres.</summary>
        public float oceanWaveMinWavelength;

        /// <summary>Longest wavelength in the wave ladder, in metres.</summary>
        public float oceanWaveMaxWavelength;

        /// <summary>Significant wave height (4 sigma), in metres.</summary>
        public float oceanWaveHeight;

        /// <summary>Wind heading in degrees in XZ: 0 = +X, 90 = +Z.</summary>
        public float oceanWindDirectionDeg;

        /// <summary>Half-angle fan of directional spread around the wind heading, in degrees.</summary>
        public float oceanWindSpreadDeg;

        /// <summary>Crest choppiness: 0 = plain cosine, 1 = exp-sine crest shape.</summary>
        public float oceanChop;

        /// <summary>1 = sky reflection on; 0 = body + glint only (the 03-neutral A/B switch).</summary>
        public int oceanReflectionEnabled;

        /// <summary>Scale applied to the sky reflection sample (default 1.0).</summary>
        public float oceanReflectionGain;

        /// <summary>Linear deep-water body colour (rgb); alpha ignored.</summary>
        public float4 oceanDeepColor;

        /// <summary>Scale applied to the one GGX sun highlight (0 = no sun specular).</summary>
        public float oceanSunHighlightStrength;

        /// <summary>Doc 05: shading-only detail normal strength; 0 keeps the 04 normal exactly.</summary>
        public float oceanDetailStrength;

        /// <summary>Doc 05: detail wavelength scale (1 = the 2.4 m ladder start).</summary>
        public float oceanDetailScale;

        /// <summary>Doc 05: detail octave count (0..8; 0 skips the detail band).</summary>
        public int oceanDetailOctaves;

        /// <summary>Doc 09: sea-state U10 wind speed in m/s.</summary>
        public float seaStateU10;

        /// <summary>Doc 09: sea-state wind direction in XZ, unit length.</summary>
        public float2 seaStateWindDir;

        /// <summary>Doc 09: sea-state wind direction in degrees (0 = +X, 90 = +Z).</summary>
        public float seaStateWindDirDeg;

        /// <summary>Doc 09: directional spread 0..1 (1 = 90 degree cone).</summary>
        public float seaStateSpread;

        /// <summary>Doc 09: the spread in degrees (bit-exact source for the 02 conversion).</summary>
        public float seaStateSpreadDeg;

        /// <summary>Doc 09: effective chop after U10 coupling (0..1).</summary>
        public float seaStateChop;

        /// <summary>Doc 09: whitecap coverage target (0..1); 07 reads it.</summary>
        public float seaStateFoamCoverage;

        /// <summary>Doc 09: deterministic gust multiplier (1 = none).</summary>
        public float seaStateGust;

        /// <summary>Doc 09: storm hint 0..1 (0 at U10 <= 12, 1 at U10 26).</summary>
        public float seaStateStorm;

        /// <summary>Doc 09: effective wave-height multiplier (1 at U10 = 10).</summary>
        public float seaStateAmplitudeScale;

        /// <summary>Doc 09: Cox-Munk mean-square slope for 16's wind roughness.</summary>
        public float seaStateSlopeVariance;

        /// <summary>Doc 06: 1 = depth-tested geometry adoption + shallow tint + soft waterline.</summary>
        public int oceanShoreDepth;

        /// <summary>Doc 06: strength of the shallow tint.</summary>
        public float oceanShallowTint;

        /// <summary>Doc 06: 1/e depth of the shallow tint in metres of vertical water column.</summary>
        public float oceanShallowDepthM;

        /// <summary>Doc 06: linear shallow/stand-in colour (rgb).</summary>
        public float4 oceanShallowColor;

        /// <summary>Doc 06: soft waterline width in metres of water column.</summary>
        public float oceanShoreFadeM;

        /// <summary>Doc 10: 0 = the 06 body exactly; >0 = per-channel absorption body.</summary>
        public float oceanWaterOptics;

        /// <summary>Doc 10: per-channel absorption coefficients (1/m).</summary>
        public float3 oceanWaterAbsorption;

        /// <summary>Doc 10: per-channel scattering coefficients (1/m).</summary>
        public float3 oceanWaterScattering;

        /// <summary>Doc 10: asymptotic scatter colour, multiplied by the light term.</summary>
        public float4 oceanWaterDeepColor;

        /// <summary>Doc 10: cap on the in-water ray path length in metres.</summary>
        public float oceanWaterMaxPathM;

        /// <summary>Doc 12: far-water horizon blend amount (0 = pre-blend bytes).</summary>
        public float oceanHorizonBlend;

        /// <summary>Doc 12: near edge of the far-water blend in metres (camera-to-water-hit distance).</summary>
        public float oceanHorizonBlendStartM;

        /// <summary>Doc 12: far edge of the far-water blend in metres.</summary>
        public float oceanHorizonBlendEndM;

        /// <summary>Doc 07: foam master strength (0 skips the foam path).</summary>
        public float oceanFoam;

        /// <summary>Doc 07: crest+slope breaking-potential threshold.</summary>
        public float oceanFoamThreshold;

        /// <summary>Doc 07: breaking-potential softness of the crest gate.</summary>
        public float oceanFoamSoftness;

        /// <summary>Doc 07: crest height start in Hs units.</summary>
        public float oceanFoamCrestStart;

        /// <summary>Doc 07: crest height span in Hs units.</summary>
        public float oceanFoamCrestSpan;

        /// <summary>Doc 07: slope magnitude where the slope gate starts.</summary>
        public float oceanFoamSlopeStart;

        /// <summary>Doc 07: slope magnitude where the slope gate saturates.</summary>
        public float oceanFoamSlopeFull;

        /// <summary>Doc 07: world-anchored patch noise scale in metres.</summary>
        public float oceanFoamPatchScaleM;

        /// <summary>Doc 07: world-anchored 3-octave detail noise scale in metres.</summary>
        public float oceanFoamDetailScaleM;

        /// <summary>Doc 07: detail breakup strength.</summary>
        public float oceanFoamDetailStrength;

        /// <summary>Doc 07: effective significant wave height (Hs) for the foam crest mask.</summary>
        public float oceanFoamHsM;

        /// <summary>Doc 16: 1 = Cox-Munk wind-slope sun glitter; 0 = the exact 04 SunHighlight.</summary>
        public int oceanSunGlitterEnabled;

        /// <summary>Doc 16: multiplier on the wind-slope sun glitter.</summary>
        public float oceanSunGlitterStrength;

        /// <summary>Doc 16: component-wise glitter clamp relative to sunColor*sunIntensity.</summary>
        public float oceanSunGlitterClamp;

        /// <summary>Doc 11: master subsurface-scattering strength (0 skips the block).</summary>
        public float oceanSss;

        /// <summary>Doc 11: crest height where translucency starts, metres.</summary>
        public float oceanSssCrestStartM;

        /// <summary>Doc 11: crest height span for full thinness, metres.</summary>
        public float oceanSssCrestSpanM;

        /// <summary>Doc 11: crest thickness proxy at the trough end, metres.</summary>
        public float oceanSssThicknessM;

        /// <summary>Doc 11: exponent of saturate(dot(rayDir, sunDir)).</summary>
        public float oceanSssViewPower;

        /// <summary>Doc 11: calibration gain on the crest-transmitted sun term.</summary>
        public float oceanSssGain;

        /// <summary>Doc 20/21: 1 when the FFT wave source is active and ready this frame.</summary>
        public int oceanFftEnabled;

        /// <summary>Doc 20: FFT grid size (for the half-texel centre and wrap indices).</summary>
        public int oceanFftResolution;

        /// <summary>Doc 21: multiplier on the FFT fold foam source.</summary>
        public float oceanFftFoamStrength;

        /// <summary>Doc 21 cascade 0 tile in metres (band scale applied on the CPU).</summary>
        public float oceanFftTile0;
        public float oceanFftTile1;
        public float oceanFftTile2;
        public float oceanFftLambdaMin0;
        public float oceanFftLambdaMin1;
        public float oceanFftLambdaMin2;
        public float oceanFftFadeStart0;
        public float oceanFftFadeStart1;
        public float oceanFftFadeStart2;
        public float oceanFftFadeEnd0;
        public float oceanFftFadeEnd1;
        public float oceanFftFadeEnd2;

        /// <summary>Doc 15: 1 when the world-space foam state is available this frame.</summary>
        public int oceanFoamAdvectEnabled;

        /// <summary>Doc 15: 1 when the state target was written this frame (0 on gate off).</summary>
        public int oceanFoamStateValid;

        /// <summary>Doc 15: current world-space foam domain origin X/Z and side length (metres).</summary>
        public float oceanFoamOriginX;
        public float oceanFoamOriginZ;
        public float oceanFoamDomainM;

        /// <summary>Doc 19: 1 when the surface writes pre-AP radiance to oceanCurrentTex.</summary>
        public int oceanTemporalEnabled;

        /// <summary>Structured world/scene uniforms: camera ray basis, near/far, time.</summary>
        [ShaderResource] public StructuredBuffer<SDFWorldDTO> worldData;

        /// <summary>Copy of the pre-water depthNormals (r = depth, gba = world normal).</summary>
        [ShaderResource] public Texture2D<float4> oceanDepthBeforeTex;

        /// <summary>Doc 06: pre-water material snapshot (roughness, metallic, flags, CTSS coverage). Read-only.</summary>
        [ShaderResource] public Texture2D<float4> oceanMaterialBeforeTex;

        /// <summary>Doc 06: pre-water renderTex snapshot (linear HDR base shading, before the water).</summary>
        [ShaderResource] public Texture2D<float4> oceanColorBeforeTex;

        /// <summary>Material G-buffer UAV: (roughness, metallic, flags, CTSS coverage). Never read here; use oceanMaterialBeforeTex.</summary>
        [ShaderResource] public RWTexture2D<float4> materialBuffer;

        /// <summary>SDF reflection secondary channel UAV: zeroed on every adopted water pixel (doc 06).</summary>
        [ShaderResource] public RWTexture2D<float4> reflectionTexture;

        /// <summary>SDF refraction secondary channel UAV: zeroed on every adopted water pixel (doc 06).</summary>
        [ShaderResource] public RWTexture2D<float4> refractionTexture;

        /// <summary>Cloud-inclusive equirect sky-view LUT (the SDF's atmosphereSkyView).</summary>
        [ShaderResource] public Texture2D<float4> atmosphereSkyView;

        /// <summary>Colour output (placeholder in 03; doc 04 replaces it with shading).</summary>
        [ShaderResource] public RWTexture2D<float4> outputTexture;

        /// <summary>Depth and normal handoff: r = ray length / (far - near), gba = unit normal.</summary>
        [ShaderResource] public RWTexture2D<float4> depthNormals;

        /// <summary>Doc 21: per-band FFT displacement + height + Jacobian (Dx, h, Dz, J).</summary>
        [ShaderResource] public RWTexture2D<float4> oceanFftDisp0;
        [ShaderResource] public RWTexture2D<float4> oceanFftDisp1;
        [ShaderResource] public RWTexture2D<float4> oceanFftDisp2;

        /// <summary>Doc 21: per-band FFT slopes + fold (sx, sz, fold, 0).</summary>
        [ShaderResource] public RWTexture2D<float4> oceanFftNormal0;
        [ShaderResource] public RWTexture2D<float4> oceanFftNormal1;
        [ShaderResource] public RWTexture2D<float4> oceanFftNormal2;

        /// <summary>Doc 21: screen-resolution RGBA32F aux (weighted J, fold, sum w, dominant band).</summary>
        [ShaderResource] public RWTexture2D<float4> oceanFftAuxTex;

        /// <summary>Doc 15: world-space foam state read (r coverage, g freshness, b source, a 1).</summary>
        [ShaderResource] public Texture2D<float4> oceanFoamState;

        /// <summary>Doc 19: pre-AP water radiance + coverage when temporal is on (RGB, A).</summary>
        [ShaderResource] public RWTexture2D<float4> oceanCurrentTex;

        /// <summary>1 when the camera has CTSS enabled; partial-coverage pixels are skipped.</summary>
        public int enableCtss;

        /// <summary>CPU-computed worst-case crest bound (metres) for the current wave ladder.</summary>
        public float oceanAmplitudeBound;

        /// <summary>Ocean debug view: 0 = off, 1 = coverage, 2 = coverage/background depth/ocean depth.</summary>
        public int oceanDebug;

        /// <summary>1 when checkerboard rendering is active: this dispatch covers half the pixels.</summary>
        public int enableCheckerboard;

        /// <summary>
        /// Four-corner bilinear blend for the manually wrapped FFT lookup.
        /// </summary>
        private float4 FftBilinear(float4 c00, float4 c10, float4 c01, float4 c11, float fx, float fy)
        {
            return math.lerp(math.lerp(c00, c10, fx), math.lerp(c01, c11, fx), fy);
        }

        /// <summary>
        /// Doc 21: manually wrapped bilinear displacement sample for one cascade. The
        /// engine's default sampler is clamp, so the four corners are indexed with wrap and
        /// the exact half-texel centre convention (frac(xz/L) * N with floor) is used.
        /// </summary>
        private float4 SampleOceanFftDisp(int band, float2 xz, float tile)
        {
            int res = oceanFftResolution;
            if (res < 4) return new float4(0f);
            float2 f = OceanGenera.OceanFftUv(xz, tile);
            float px = f.x * (float)res;
            float pz = f.y * (float)res;
            int ix0 = (int)math.floor(px);
            int iz0 = (int)math.floor(pz);
            float fx = px - (float)ix0;
            float fz = pz - (float)iz0;
            if (ix0 >= res) ix0 = res - 1;
            if (iz0 >= res) iz0 = res - 1;
            if (ix0 < 0) ix0 = 0;
            if (iz0 < 0) iz0 = 0;
            int ix1 = ix0 + 1;
            int iz1 = iz0 + 1;
            if (ix1 >= res) ix1 = 0;
            if (iz1 >= res) iz1 = 0;
            if (band == 0)
            {
                float4 a = oceanFftDisp0[new int2(ix0, iz0)];
                float4 b = oceanFftDisp0[new int2(ix1, iz0)];
                float4 c = oceanFftDisp0[new int2(ix0, iz1)];
                float4 d = oceanFftDisp0[new int2(ix1, iz1)];
                return FftBilinear(a, b, c, d, fx, fz);
            }
            if (band == 1)
            {
                float4 a = oceanFftDisp1[new int2(ix0, iz0)];
                float4 b = oceanFftDisp1[new int2(ix1, iz0)];
                float4 c = oceanFftDisp1[new int2(ix0, iz1)];
                float4 d = oceanFftDisp1[new int2(ix1, iz1)];
                return FftBilinear(a, b, c, d, fx, fz);
            }
            float4 a2 = oceanFftDisp2[new int2(ix0, iz0)];
            float4 b2 = oceanFftDisp2[new int2(ix1, iz0)];
            float4 c2 = oceanFftDisp2[new int2(ix0, iz1)];
            float4 d2 = oceanFftDisp2[new int2(ix1, iz1)];
            return FftBilinear(a2, b2, c2, d2, fx, fz);
        }

        /// <summary>Doc 21: manually wrapped bilinear slope/fold sample for one cascade.</summary>
        private float4 SampleOceanFftNormal(int band, float2 xz, float tile)
        {
            int res = oceanFftResolution;
            if (res < 4) return new float4(0f);
            float2 f = OceanGenera.OceanFftUv(xz, tile);
            float px = f.x * (float)res;
            float pz = f.y * (float)res;
            int ix0 = (int)math.floor(px);
            int iz0 = (int)math.floor(pz);
            float fx = px - (float)ix0;
            float fz = pz - (float)iz0;
            if (ix0 >= res) ix0 = res - 1;
            if (iz0 >= res) iz0 = res - 1;
            if (ix0 < 0) ix0 = 0;
            if (iz0 < 0) iz0 = 0;
            int ix1 = ix0 + 1;
            int iz1 = iz0 + 1;
            if (ix1 >= res) ix1 = 0;
            if (iz1 >= res) iz1 = 0;
            if (band == 0)
            {
                float4 a = oceanFftNormal0[new int2(ix0, iz0)];
                float4 b = oceanFftNormal0[new int2(ix1, iz0)];
                float4 c = oceanFftNormal0[new int2(ix0, iz1)];
                float4 d = oceanFftNormal0[new int2(ix1, iz1)];
                return FftBilinear(a, b, c, d, fx, fz);
            }
            if (band == 1)
            {
                float4 a = oceanFftNormal1[new int2(ix0, iz0)];
                float4 b = oceanFftNormal1[new int2(ix1, iz0)];
                float4 c = oceanFftNormal1[new int2(ix0, iz1)];
                float4 d = oceanFftNormal1[new int2(ix1, iz1)];
                return FftBilinear(a, b, c, d, fx, fz);
            }
            float4 a2 = oceanFftNormal2[new int2(ix0, iz0)];
            float4 b2 = oceanFftNormal2[new int2(ix1, iz0)];
            float4 c2 = oceanFftNormal2[new int2(ix0, iz1)];
            float4 d2 = oceanFftNormal2[new int2(ix1, iz1)];
            return FftBilinear(a2, b2, c2, d2, fx, fz);
        }

        /// <summary>
        /// Doc 21: one cascade weight = distance fade (camera XZ) * footprint band-limit.
        /// tHit enters only the footprint; footprint uses the 03 ray length and grazing clamp.
        /// </summary>
        private float SampleOceanFftWeight(int band, float2 xz, float tHit, float rayDirY)
        {
            float tile = oceanFftTile2;
            float lambdaMin = oceanFftLambdaMin2;
            float fadeStart = oceanFftFadeStart2;
            float fadeEnd = oceanFftFadeEnd2;
            if (band == 0)
            {
                tile = oceanFftTile0; lambdaMin = oceanFftLambdaMin0;
                fadeStart = oceanFftFadeStart0; fadeEnd = oceanFftFadeEnd0;
            }
            else if (band == 1)
            {
                tile = oceanFftTile1; lambdaMin = oceanFftLambdaMin1;
                fadeStart = oceanFftFadeStart1; fadeEnd = oceanFftFadeEnd1;
            }
            if (!(tile > 1e-5f)) return 0f;
            SDFWorldDTO w = worldData[0];
            float2 camXZ = new float2(w.cameraOrigin.x, w.cameraOrigin.z);
            float distXZ = math.length(xz - camXZ);
            float footprint = OceanGenera.OceanFootprint(tHit, w.camScreenDist, height)
                / math.max(0.15f, math.abs(rayDirY));
            return OceanGenera.OceanFftBandWeight(distXZ, fadeStart, fadeEnd)
                * OceanGenera.OceanFftFootprintWeight(lambdaMin, footprint);
        }

        /// <summary>
        /// Wave height at a world XZ point, in metres relative to the sea datum
        /// (oceanLevel). Shares the OceanGenera field with CPU queries; the time is the
        /// existing oceanTime uniform and the effective amplitude is oceanWaveHeight *
        /// oceanWaveScale. Doc 03 calls this inside its trace.
        /// </summary>
        private float WaveHeightAt(float2 xz, float tHit, float rayDirY)
        {
            if (oceanFftEnabled == 1)
            {
                float w0 = SampleOceanFftWeight(0, xz, tHit, rayDirY);
                float w1 = SampleOceanFftWeight(1, xz, tHit, rayDirY);
                float w2 = SampleOceanFftWeight(2, xz, tHit, rayDirY);
                float wsum = w0 + w1 + w2;
                if (wsum >= 0.001f)
                {
                    float h = 0f;
                    if (w0 >= 0.002f) h += w0 * SampleOceanFftDisp(0, xz, oceanFftTile0).y;
                    if (w1 >= 0.002f) h += w1 * SampleOceanFftDisp(1, xz, oceanFftTile1).y;
                    if (w2 >= 0.002f) h += w2 * SampleOceanFftDisp(2, xz, oceanFftTile2).y;
                    return h;
                }
            }
            float2 windDir = OceanGenera.WindDirFromDegrees(seaStateWindDirDeg);
            float windSpreadRad = seaStateSpreadDeg * 0.017453292f;
            return OceanGenera.EvaluateWaveHeight(xz, oceanTime, windDir,
                windSpreadRad, oceanWaveMinWavelength, oceanWaveMaxWavelength,
                oceanWaveCount, oceanWaveHeight * oceanWaveScale * seaStateAmplitudeScale,
                seaStateChop, oceanSeed);
        }

        /// <summary>
        /// World-anchored heightfield intersection for one camera ray. Returns true when a
        /// crossing exists inside the far clip and writes its ray distance (metres) to tWater.
        /// Gates run in cost order: flat-plane horizon, amplitude-bound underwater reject
        /// (zero height calls), local f(0), amplitude-bounded bracket, then secant with a
        /// bisection guard every third step.
        /// </summary>
        private bool TraceWater(float3 origin, float3 rayDir, out float tWater)
        {
            tWater = 0f;
            if (rayDir.y >= -1e-4f) return false;

            float farPlane = worldData[0].farPlane;
            float y0 = origin.y - oceanLevel;

            // If the camera is below the lowest possible trough (h <= amplitude bound),
            // f(0) <= 0 is guaranteed and we reject without a height call.
            if (y0 + oceanAmplitudeBound <= 0f) return false;

            float h0 = WaveHeightAt(new float2(origin.x, origin.z), 0f, rayDir.y);
            float f0 = y0 - h0;
            if (f0 <= 0f) return false; // Camera at/below the local surface: doc 17 owns underwater.

            // At tEnd the ray is at y = seaLevel - amp <= seaLevel + h for every crest.
            float tEnd = math.min(farPlane, (y0 + oceanAmplitudeBound) / -rayDir.y);
            float tm = 0f;
            float hm = f0;
            float2 endXZ = new float2(origin.x + rayDir.x * tEnd, origin.z + rayDir.z * tEnd);
            float hx = y0 + rayDir.y * tEnd - WaveHeightAt(endXZ, tEnd, rayDir.y);
            // At wave scale 0 oceanAmplitudeBound is 0, so tEnd is the exact flat-plane
            // crossing and hx is only +/- roundoff. Allow that (amp is a crest bound, so
            // a tiny positive hx is not a real miss) and clamp the bracket end to 0.
            if (hx > 1e-4f) return false; // Even the clipped bracket end is above the sea.
            hx = math.min(hx, 0f);
            float tx = tEnd;

            // Starting budgets: Low 6 / Medium 8 / High 12 (doc 30 tunes these).
            int iterationCount = 8;
            if (oceanQuality == 0) iterationCount = 6;
            else if (oceanQuality == 2) iterationCount = 12;

            for (int i = 0; i < iterationCount; i++)
            {
                // Every third step is a bisection guard against a near-flat secant.
                float denom = hm - hx;
                float tmid;
                if (i % 3 == 2 || math.abs(denom) < 1e-6f)
                {
                    tmid = 0.5f * (tm + tx);
                }
                else
                {
                    tmid = tm + (tx - tm) * (hm / denom);
                }

                float2 midXZ = new float2(origin.x + rayDir.x * tmid, origin.z + rayDir.z * tmid);
                float fmid = y0 + rayDir.y * tmid - WaveHeightAt(midXZ, tmid, rayDir.y);

                // Update the bracket before leaving: the converged sample is then a
                // true bracket endpoint, and we return tmid itself (never a stale midpoint).
                if (fmid < 0f)
                {
                    tx = tmid;
                    hx = fmid;
                }
                else
                {
                    tm = tmid;
                    hm = fmid;
                }

                if (math.abs(fmid) <= 0.002f + 0.00005f * tmid)
                {
                    tWater = tmid;
                    return tWater < farPlane;
                }
            }

            tWater = 0.5f * (tm + tx);
            return tWater < farPlane;
        }

        /// <summary>
        /// Doc 04: cloud-inclusive procedural-sky reflection lookup. Uses the exact
        /// equirect mapping of SDFShader3D.GetProceduralAtmosphereSky (sqrt-elevation v,
        /// atan2(x, z) u) and the same 0.12 calibration, but NEVER adds the analytic
        /// 25 * disc * alpha sun term: the GGX SunHighlight is the only sun in the water.
        /// A non-Procedural world (skyType != 3) returns zero so the caller keeps the
        /// body term only (fail-soft; the pass gate already skips such worlds).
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
                (world.sunIntensity * world.atmosphereExposure * OceanGenera.SkyViewCalibration));
        }

        /// <summary>
        /// Surface intersection kernel: reconstruct the frame's jittered camera ray, apply
        /// the cheap gates in order, trace the heightfield, apply the pre-water depth test,
        /// then shade (Fresnel body/sky mix plus one GGX sun highlight) and write the
        /// depth/normal handoff. When oceanDebug is non-zero a debug vector is written
        /// for every in-bounds pixel instead (coverage 0 for skipped pixels): view 1 is
        /// (fresnel, 0, coverage, 1), view 2 the unchanged 03 (coverage, pre-depth,
        /// ocean-depth, 1). Normal-path skips write nothing.
        /// </summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            // Checkerboard rendering shades half the pixels per frame with the exact same
            // parity mapping SDFShader3D.Execute uses (framePass ^ (y & 1)); the dispatch
            // covers (width+1)/2 columns and the other parity keeps last frame's writes.
            // With checkerboard off this is the plain full-resolution pixel index.
            int2 localPixel = new int2((int)id.x, (int)id.y);
            int2 pixel;
            if (enableCheckerboard == 1)
            {
                int framePass = frameIndex & 1;
                pixel = new int2(localPixel.x * 2 + (framePass ^ (localPixel.y & 1)), localPixel.y);
            }
            else pixel = localPixel;
            if (pixel.x >= (int)width || pixel.y >= (int)height) return;

            // Doc 19: current-frame pre-AP radiance/coverage is written for every pixel when
            // temporal is on. Non-water pixels stay alpha 0 so the temporal pass can clear
            // stale history before a pixel is re-adopted.
            if (oceanTemporalEnabled == 1) oceanCurrentTex[pixel] = new float4(0f, 0f, 0f, 0f);

            SDFWorldDTO world = worldData[0];
            float4 pre = oceanDepthBeforeTex[pixel];
            float4 preMat = oceanMaterialBeforeTex[pixel];
            bool preIsSky = math.dot(pre.gba, pre.gba) <= 0.01f;
            float preSceneDistM = pre.r * (world.farPlane - world.nearPlane);
            float preCoverage = preMat.w;

            float2 uv = ((new float2(pixel.x + 0.5f, pixel.y + 0.5f) + jitter)
                / new float2(width, height)) * 2f - 1f;
            float3 rayDir = ShaderMath.GetCameraRayDirNew(aspect, uv, world.camScreenDist,
                world.camForward, world.camRight, world.camUp);

            // Seam locals kept for doc 06: the hit ray length in metres, the unit water
            // normal, and the pre-water depth snapshot values read above.
            float waterHitDistM = 0f;
            float3 waterNormal = new float3(0f, 1f, 0f);
            bool adopted = false;

            // Doc 06 adoption. With shore depth on, every fully covered pixel is traced and a
            // geometry hit is adopted when the water is at least OceanShoreBiasM in front of
            // the SDF surface (preCoverage >= 0.999 = not a CTSS partial pixel). Sky pixels are
            // adopted exactly as 03 does under the same gate. With shore depth off the pre-06
            // sky-only path is reproduced byte-for-byte.
            bool shoreDepthOn = oceanShoreDepth == 1;
            bool coverageOk = shoreDepthOn
                ? preCoverage >= 0.999f
                : !(enableCtss == 1 && preCoverage < 0.999f);
            if (coverageOk && (shoreDepthOn || preIsSky))
            {
                float tWater;
                bool hit = TraceWater(world.cameraOrigin, rayDir, out tWater);
                if (hit)
                {
                    if (preIsSky)
                    {
                        if (tWater < preSceneDistM - math.max(0.01f, tWater * 1e-4f))
                        {
                            adopted = true;
                            waterHitDistM = tWater;
                        }
                    }
                    else if (shoreDepthOn && tWater < preSceneDistM - OceanGenera.OceanShoreBiasM)
                    {
                        adopted = true;
                        waterHitDistM = tWater;
                    }
                }
            }

            if (oceanDebug != 0 && !adopted)
            {
                // Coverage 0 for skipped pixels. View 1 leaves R = 0 (no water) and view 2
                // keeps the pre-water depth in G, both exactly as 03 wrote them.
                outputTexture[pixel] = oceanDebug == 2
                    ? new float4(0f, pre.r, 0f, 1f)
                    : new float4(0f, 0f, 0f, 1f);
                return;
            }

            if (!adopted) return;

            // Doc 06 exact secondary cleanup: the resolve adds reflection + refraction
            // unconditionally and the denoiser gates on materialBuffer.z, so every adopted
            // pixel clears materialBuffer.z plus both secondary channels. Only the pre-water
            // snapshots are read; the live targets are UAVs in this dispatch.
            if (shoreDepthOn)
            {
                materialBuffer[pixel] = new float4(preMat.x, preMat.y, 0f, 1f);
                reflectionTexture[pixel] = new float4(0f, 0f, 0f, 1f);
                refractionTexture[pixel] = new float4(0f, 0f, 0f, 1f);
            }

            // Doc 06: one shared depth pair per adopted pixel (ray path for 10/14/17; vertical
            // column for tint/waterline/22/23). Never re-derived from primaryPosition later.
            float depthRayM = 0f;
            float depthColumnM = 0f;
            if (shoreDepthOn)
            {
                OceanGenera.OceanWaterDepth(preSceneDistM, waterHitDistM, rayDir.y, preIsSky ? 1 : 0,
                    out depthRayM, out depthColumnM);
            }

            float3 hitPoint = world.cameraOrigin + rayDir * waterHitDistM;
            float2 hitXZ = new float2(hitPoint.x, hitPoint.z);

            float2 windDir = OceanGenera.WindDirFromDegrees(seaStateWindDirDeg);
            float windSpreadRad = seaStateSpreadDeg * 0.017453292f;
            float hitHeight = 0f;
            float2 baseSlope = new float2(0f);
            float hitVerticalVelocity = 0f;
            float fftFold = 0f;
            float fftWSum = 0f;
            float fftJWeighted = 1f;
            int fftDominant = 0;
            bool fftHit = false;
            if (oceanFftEnabled == 1)
            {
                float fw0 = SampleOceanFftWeight(0, hitXZ, waterHitDistM, rayDir.y);
                float fw1 = SampleOceanFftWeight(1, hitXZ, waterHitDistM, rayDir.y);
                float fw2 = SampleOceanFftWeight(2, hitXZ, waterHitDistM, rayDir.y);
                fftWSum = fw0 + fw1 + fw2;
                if (fftWSum >= 0.001f)
                {
                    float fh = 0f;
                    float2 fs = new float2(0f);
                    float fj = 0f;
                    float ff = 0f;
                    if (fw0 >= 0.002f)
                    {
                        float4 d0 = SampleOceanFftDisp(0, hitXZ, oceanFftTile0);
                        float4 n0 = SampleOceanFftNormal(0, hitXZ, oceanFftTile0);
                        fh += fw0 * d0.y; fs += fw0 * n0.xy; fj += fw0 * d0.w; ff = math.max(ff, fw0 * n0.z);
                    }
                    if (fw1 >= 0.002f)
                    {
                        float4 d1 = SampleOceanFftDisp(1, hitXZ, oceanFftTile1);
                        float4 n1 = SampleOceanFftNormal(1, hitXZ, oceanFftTile1);
                        fh += fw1 * d1.y; fs += fw1 * n1.xy; fj += fw1 * d1.w; ff = math.max(ff, fw1 * n1.z);
                    }
                    if (fw2 >= 0.002f)
                    {
                        float4 d2 = SampleOceanFftDisp(2, hitXZ, oceanFftTile2);
                        float4 n2 = SampleOceanFftNormal(2, hitXZ, oceanFftTile2);
                        fh += fw2 * d2.y; fs += fw2 * n2.xy; fj += fw2 * d2.w; ff = math.max(ff, fw2 * n2.z);
                    }
                    float fmax = fw0;
                    if (fw1 > fmax) { fmax = fw1; fftDominant = 1; }
                    if (fw2 > fmax) { fftDominant = 2; }
                    hitHeight = fh;
                    baseSlope = fs;
                    fftJWeighted = fj;
                    fftFold = ff;
                    fftHit = true;
                    oceanFftAuxTex[pixel] = new float4(fj / math.max(fftWSum, 1e-4f),
                        math.saturate(fftFold), fftWSum, (float)fftDominant);
                }
                else
                {
                    oceanFftAuxTex[pixel] = new float4(0f, 0f, 0f, 0f);
                }
            }
            if (!fftHit)
            {
                OceanGenera.EvaluateWaveField(hitXZ, oceanTime, windDir, windSpreadRad,
                    oceanWaveMinWavelength, oceanWaveMaxWavelength, oceanWaveCount,
                    oceanWaveHeight * oceanWaveScale * seaStateAmplitudeScale, seaStateChop, oceanSeed,
                    out hitHeight, out baseSlope, out hitVerticalVelocity);
            }

            // Doc 05: shading-only detail normal band. Compose baseSlope + detailSlope and
            // rebuild the normal only when the effective strength and octave count are
            // non-zero; the branch is skipped entirely so the detail-off path is 04's normal
            // bit-for-bit. detailSlopeVariance is the unresolved per-axis slope variance for
            // doc 16's GGX roughness: GGX alphaAdd = OceanGenera.DetailRoughness(detailSlopeVariance).
            float effectiveDetailStrength = oceanDetailStrength * oceanWaveScale;
            float detailSlopeVariance = 0f;
            float3 normal = OceanGenera.NormalFromSlope(baseSlope);
            if (effectiveDetailStrength > 0f && oceanDetailOctaves > 0)
            {
                float detailFootprint = OceanGenera.OceanFootprint(waterHitDistM, world.camScreenDist, height);
                float2 detailSlope;
                OceanGenera.EvaluateDetail(hitXZ, oceanTime, windDir, windSpreadRad,
                    oceanDetailScale, effectiveDetailStrength, oceanDetailOctaves, oceanSeed,
                    detailFootprint, out detailSlope, out detailSlopeVariance);
                normal = OceanGenera.NormalFromSlope(baseSlope + detailSlope);
            }

            float normalLengthSq = math.dot(normal, normal);
            if (normalLengthSq > 0.5f && normalLengthSq < 2f) waterNormal = normal;

            // Doc 04: shade from the retained (unnormalised) slope normal (doc 05 detail
            // composed above) - never from the depthNormals readback - then: Schlick Fresnel
            // between the water body and the cloud-inclusive sky view, plus exactly one
            // GGX sun highlight. Doc 06 swaps the body for the shallow-tinted body and adds
            // the soft waterline LAST; doc 10 replaces the body with the absorption model.
            float3 viewDir = -rayDir;
            float3 reflectionDir = OceanGenera.ReflectionDirection(rayDir, waterNormal);
            float3 skyReflection = SampleOceanSkyView(reflectionDir);
            float3 sunDir = math.normalize(world.mainLightDir + new float3(1e-6f, 1e-6f, 1e-6f));
            // Doc 16: with glitter on, the one 04 SunHighlight call is replaced by the
            // Cox-Munk wind-slope glitter; off (or strength 0) is the byte-exact 04 fallback.
            float3 sunHighlight;
            if (oceanSunGlitterEnabled == 0 || oceanSunGlitterStrength <= 0f)
            {
                sunHighlight = OceanGenera.SunHighlight(waterNormal, viewDir, sunDir,
                    world.sunColor.rgb, world.sunIntensity, oceanSunHighlightStrength);
            }
            else
            {
                int glitterSamples = OceanGenera.OceanGlitterSamples(oceanQuality);
                sunHighlight = OceanGenera.SunGlitter(waterNormal, viewDir, sunDir,
                    world.sunColor.rgb, world.sunIntensity, seaStateWindDir, seaStateSlopeVariance,
                    detailSlopeVariance, glitterSamples, pixel, width, frameIndex, oceanSunGlitterClamp)
                    * oceanSunGlitterStrength;
            }
            float fresnel;
            float3 reflectionOut;

            float3 body = oceanDeepColor.rgb;
            if (shoreDepthOn)
            {
                // Doc 06 shallow tint: art-directed exponential over the vertical water column.
                float shallow = math.exp(-depthColumnM / math.max(oceanShallowDepthM, 0.01f));
                float k = math.saturate(shallow * oceanShallowTint);
                body = math.lerp(oceanDeepColor.rgb, oceanShallowColor.rgb, k);
            }
            if (shoreDepthOn && oceanWaterOptics > 0f)
            {
                // Doc 10 absorption body: T = exp(-c * pathM), c = a + b, path capped.
                float3 extinction = OceanGenera.OceanWaterExtinction(oceanWaterAbsorption, oceanWaterScattering);
                float pathM = math.min(depthRayM, oceanWaterMaxPathM);
                float3 lightTerm = OceanGenera.OceanWaterLightTerm(world.sunColor.rgb, world.sunIntensity,
                    sunDir, SampleOceanSkyView(new float3(0f, 1f, 0f)));
                float3 bottomStandIn = oceanShallowColor.rgb * oceanShallowTint;
                body = OceanGenera.OceanWaterBody(extinction, oceanWaterDeepColor.rgb, lightTerm,
                    bottomStandIn, pathM);
            }

            // Doc 11: subsurface scattering inside the non-reflected share. The transmitted
            // crest sun is added to the body BEFORE the Fresnel lerp: lerp(body10 + sss, refl,
            // Fresnel) = (1 - F) (body10 + sss) + F refl. oceanSss == 0 skips the block.
            float3 bodyForShade = body;
            if (shoreDepthOn && oceanSss > 0f)
            {
                float sssCosV = math.saturate(math.dot(waterNormal, -rayDir));
                float towardSun = math.saturate(math.dot(rayDir, sunDir));
                float sunFacing = math.dot(waterNormal, sunDir);
                float3 sssExtinction = OceanGenera.OceanWaterExtinction(oceanWaterAbsorption, oceanWaterScattering);
                float3 crestT = OceanGenera.OceanCrestTransmittance(sssExtinction, hitHeight, sssCosV,
                    towardSun, sunFacing, depthRayM, oceanSssCrestStartM, oceanSssCrestSpanM,
                    oceanSssThicknessM, oceanSssViewPower);
                float3 sss = oceanWaterDeepColor.rgb * (world.sunColor.rgb * world.sunIntensity) * crestT
                    * oceanSssGain * oceanSss;
                bodyForShade = body + sss;
            }

            float3 water = OceanGenera.ShadeWaterSurfaceBody(waterNormal, viewDir, skyReflection,
                bodyForShade, sunHighlight, oceanReflectionGain, oceanReflectionEnabled, out fresnel, out reflectionOut);

            // Doc 07 crest foam: after the complete water colour (04/10/11) and BEFORE the
            // 12 horizon blend; the 06 waterline stays last. A zero master skips the path.
            float foamAmount = 0f;
            if (shoreDepthOn && oceanFoam > 0f)
            {
                float foamHs = math.max(oceanFoamHsM, 0.05f);
                float hNorm = hitHeight / foamHs;
                float crestN = math.saturate((hNorm - oceanFoamCrestStart) / math.max(oceanFoamCrestSpan, 0.01f));
                float slopeN = math.saturate((math.length(baseSlope) - oceanFoamSlopeStart)
                    / math.max(oceanFoamSlopeFull - oceanFoamSlopeStart, 0.01f));
                float breakPot = OceanGenera.OceanFoamBreakingPotential(crestN, slopeN, 0f);
                // Doc 21: when the FFT wave source is active, the fold is 07's foam source
                // (scaled by oceanFftFoamStrength); 07's coverage/patch/detail gates stay.
                if (oceanFftEnabled == 1 && fftHit)
                    breakPot = math.saturate(fftFold * oceanFftFoamStrength);
                float seedScalar = (float)(oceanSeed & 1023);
                float2 seedOff = new float2(seedScalar * 0.61803f, seedScalar * 0.38197f);
                float foamFootprint = OceanGenera.OceanFootprint(waterHitDistM, world.camScreenDist, height);
                float patch = OceanGenera.OceanValueNoise2(
                    hitXZ / math.max(oceanFoamPatchScaleM, 5f) + seedOff);
                // 2026-12-26 Phase 1B calibration: the 2-D value noise is not uniform (p50
                // .59, p99 .88, max .98 on the fixed shoreline view), so the literal
                // smoothstep(1-cover,1,patch) selects ~0% at cover .0126. coverGate maps the
                // 09 sea-state coverage anchor onto the measured quantile: edge=1-cover*64.
                // cover stays the sole anchor; never change 09's foamCov.
                float foamCover = math.saturate(seaStateFoamCoverage);
                float coverGate = math.saturate(foamCover * 64f);
                float gateNear = math.smoothstep(1f - coverGate, 1f, patch);
                float patchFade = math.saturate(1f - waterHitDistM / 200f);
                float gate = math.lerp(foamCover, gateNear, patchFade);
                float crest = math.smoothstep(oceanFoamThreshold,
                    oceanFoamThreshold + oceanFoamSoftness, breakPot);
                float detail = OceanGenera.OceanValueNoise3(
                    hitXZ / math.max(oceanFoamDetailScaleM, 0.1f) + seedOff * 1.7f);
                float detailFade = math.saturate(1f - foamFootprint / (0.5f * oceanFoamDetailScaleM));
                float detailFaded = math.lerp(0.5f, detail, detailFade);
                float breakup = math.saturate(1f - oceanFoamDetailStrength * (1f - detailFaded));
                foamAmount = math.saturate(gate * crest * breakup * oceanFoam);
                float foamFreshness = 0.5f;
                if (oceanFoamAdvectEnabled == 1 && oceanFoamStateValid == 1)
                {
                    float2 fuv = (hitXZ - new float2(oceanFoamOriginX, oceanFoamOriginZ))
                        / math.max(oceanFoamDomainM, 1f);
                    float4 fs = oceanFoamState.SampleLevel(fuv, 0f);
                    float edge = math.min(math.min(fuv.x, 1f - fuv.x), math.min(fuv.y, 1f - fuv.y));
                    float edgeFade = math.smoothstep(0f, 0.15f, edge);
                    float stateMask = math.smoothstep(0.05f, 0.55f, fs.r);
                    foamAmount = math.lerp(foamAmount, stateMask, edgeFade);
                    foamFreshness = fs.g;
                }
                if (foamAmount > 0f)
                {
                    float3 foamSunRadiance = world.sunColor.rgb * world.sunIntensity;
                    float3 foamSkyUp = SampleOceanSkyView(new float3(0f, 1f, 0f));
                    float3 foamAlbedo = new float3(0.82f, 0.86f, 0.86f);
                    if (oceanFoamAdvectEnabled == 1 && oceanFoamStateValid == 1)
                    {
                        foamAlbedo = math.lerp(new float3(0.72f, 0.78f, 0.78f),
                            new float3(0.93f, 0.94f, 0.92f), foamFreshness);
                    }
                    // Doc 07 4.4: foam is lit by the 02 macro normal (baseSlope), never the 05 detail normal.
                    float3 foamNormal = OceanGenera.NormalFromSlope(baseSlope);
                    water = OceanGenera.OceanFoamShade(water, foamAmount, foamNormal, sunDir,
                        foamSunRadiance, foamSkyUp, foamAlbedo);
                }
            }

            // Doc 12 far-water horizon blend (shipped because the 08 seam gate failed at
            // 6.05% outlier columns): near/mid water is untouched. The ramp uses the
            // camera-to-water-hit distance, NOT depthRayM: 06 caps depthRayM at 400 m while
            // the 12 defaults are 4000..9000 m. Blends to the same cloud-inclusive sky-view
            // 04 samples, with y clamped to the horizon; SkyDetail still applies its one AP.
            if (shoreDepthOn && oceanHorizonBlend > 0f)
            {
                float distT = math.saturate((waterHitDistM - oceanHorizonBlendStartM)
                    / math.max(oceanHorizonBlendEndM - oceanHorizonBlendStartM, 1f));
                distT = distT * distT;
                // Horizon-elevation term: within 0.05 rad below the horizon the water fades
                // to the same sky-view match (720p / fov 75: rows ~360-386 at a level camera).
                // A distance-only ramp could not get the seam outliers below 5%.
                float elevT = math.saturate((rayDir.y + 0.05f) / 0.05f);
                elevT = elevT * elevT;
                float farT = math.max(distT, elevT);
                float3 flatDir = math.normalize(new float3(rayDir.x, math.max(rayDir.y, 0.001f), rayDir.z));
                float3 skyMatch = SampleOceanSkyView(flatDir);
                water = math.lerp(water, skyMatch, farT * oceanHorizonBlend);
            }

            // Doc 06 soft waterline, LAST (after the 04 glint and the 06/10 body): in the last
            // oceanShoreFadeM of the water column blend back to the pre-water SDF base shading
            // (base only - the SDF secondary channels were cleared above).
            if (shoreDepthOn && !preIsSky)
            {
                float fade = math.smoothstep(0f, 1f, depthColumnM / math.max(oceanShoreFadeM, 1e-3f));
                water = math.lerp(oceanColorBeforeTex[pixel].rgb, water, fade);
            }

            if (oceanDebug == 1)
            {
                outputTexture[pixel] = new float4(fresnel, foamAmount, 1f, 1f);
                return;
            }
            if (oceanDebug == 2)
            {
                outputTexture[pixel] = new float4(1f, pre.r,
                    waterHitDistM / (world.farPlane - world.nearPlane), 1f);
                return;
            }
            if (oceanDebug != 0)
            {
                // Reserved views 3..7 have no 04 channel: write zeros (no coverage).
                outputTexture[pixel] = new float4(0f, 0f, 0f, 1f);
                return;
            }

            if (oceanTemporalEnabled == 1)
            {
                oceanCurrentTex[pixel] = new float4(water, 1f);
            }
            else
            {
                outputTexture[pixel] = new float4(water, 1f);
            }
            depthNormals[pixel] = new float4(waterHitDistM / (world.farPlane - world.nearPlane), waterNormal);
        }
    }
}
