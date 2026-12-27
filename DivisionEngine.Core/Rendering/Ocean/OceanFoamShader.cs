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
    /// Doc 15 — world-space foam advection and persistence. One dispatch evaluates the next
    /// foam state from the previous one: semi-Lagrangian advection (wind drift plus the
    /// wave's orbital motion from the same analytic slope the surface shades with), a 5-tap
    /// explicit diffusion, exponential coverage/freshness decay, and injection at the 07
    /// breaking source. The 07 source formula is reproduced at world XZ from the shared
    /// OceanGenera wave field; no FFT fold is wired in this first cut.
    /// </summary>
    /// <remarks>
    /// <para>
    /// State layout is RGBA32F: r = coverage (0..1), g = freshness (0..1, 1 = just born),
    /// b = source (0..1, debug), a = 1. The lead ping-pongs two targets: oceanFoamStatePrev
    /// is the SRV read here and oceanFoamStateNext is the UAV written here; they must never
    /// be the same resource for one dispatch.
    /// </para>
    /// <para>
    /// World mapping matches the surface sample: uv = (worldXZ - origin) / oceanFoamDomainM,
    /// texel centres at (i + 0.5) / resolution. Out-of-domain lookups are clamped to the
    /// edge texel (no torus / wrap); the surface's edge fade hides the border. On a reset
    /// (oceanFoamReset != 0) the previous state is never read: coverage and freshness are
    /// both the injection, so the reset frame is 07's stateless foam rather than blank.
    /// </para>
    /// <para>
    /// Per-step oceanFoamDt is the caller's responsibility (CPU clamps to <= 0.05 s and
    /// substeps, doc 15 §4.5); the shader applies it as given. oceanFoamTime is the wave
    /// phase only (may be the 08 --ocean-time pin), never the dt source.
    /// </para>
    /// </remarks>
    [Shader]
    public struct OceanFoamShader
    {
        // -------------------------------------------------------------------------
        // State / dispatch uniforms.
        // -------------------------------------------------------------------------

        /// <summary>Square state grid size in texels (e.g. Medium 512).</summary>
        public int oceanFoamResolution;

        /// <summary>Wave/foam field seed (same integer as the surface's oceanSeed).</summary>
        public int oceanSeed;

        /// <summary>Non-zero = reset path: ignore the previous state and write injection only.</summary>
        public int oceanFoamReset;

        // -------------------------------------------------------------------------
        // Domain, advection and decay uniforms (doc 15 section 4.2).
        // -------------------------------------------------------------------------

        /// <summary>Square domain side in metres (camera-following, world-anchored).</summary>
        public float oceanFoamDomainM;

        /// <summary>Previous frame's domain origin X (for the semi-Lagrangian look-up).</summary>
        public float oceanFoamPrevOriginX;

        /// <summary>Previous frame's domain origin Z.</summary>
        public float oceanFoamPrevOriginZ;

        /// <summary>Current frame's domain origin X (camera XZ - 0.5 * domain).</summary>
        public float oceanFoamOriginX;

        /// <summary>Current frame's domain origin Z.</summary>
        public float oceanFoamOriginZ;

        /// <summary>Simulation step in seconds (caller-clamped, <= 0.05 per step).</summary>
        public float oceanFoamDt;

        /// <summary>Wave phase clock in seconds (the surface's oceanTime; may be the 08 pin).</summary>
        public float oceanFoamTime;

        /// <summary>Coverage e-folding decay time in seconds (floor 0.05 in the shader).</summary>
        public float oceanFoamDecaySeconds;

        /// <summary>Diffusion coefficient in m^2/s (explicit kd is capped at 0.2).</summary>
        public float oceanFoamDiffusion;

        /// <summary>Wind drift as a fraction of U10 (vWind = windDir * windDrift * U10).</summary>
        public float oceanFoamWindDrift;

        /// <summary>Orbital velocity gain: vOrb = orbital * 3 * clamp(slope, -1.5, 1.5).</summary>
        public float oceanFoamOrbital;

        /// <summary>Injection gain applied to the 07 source before the max(): saturate(src * inject).</summary>
        public float oceanFoamInject;

        // -------------------------------------------------------------------------
        // Doc 09 sea-state uniforms (the analytic field and the 07 coverage prior).
        // -------------------------------------------------------------------------

        /// <summary>Sea-state U10 wind speed in m/s (wind drift velocity).</summary>
        public float seaStateU10;

        /// <summary>Directional spread in degrees (converted to radians for the wave field).</summary>
        public float seaStateSpreadDeg;

        /// <summary>Effective chop after U10 coupling, 0..1 (the wave field's choppiness).</summary>
        public float seaStateChop;

        /// <summary>Effective wave-height multiplier (1 at U10 = 10).</summary>
        public float seaStateAmplitudeScale;

        /// <summary>Wind heading in degrees: 0 = +X, 90 = +Z (the surface's wave-field wind).</summary>
        public float seaStateWindDirDeg;

        /// <summary>Wind direction in XZ as a unit vector (the 09 wind; advection windDir).</summary>
        public float2 seaStateWindDir;

        /// <summary>Doc 09 whitecap coverage anchor (0..1); 07's coverage gate reads this.</summary>
        public float seaStateFoamCoverage;

        // -------------------------------------------------------------------------
        // Doc 02 wave ladder uniforms (must match the surface's EvaluateWaveField call).
        // -------------------------------------------------------------------------

        /// <summary>Global wave amplitude multiplier (folded once into the wave height).</summary>
        public float oceanWaveScale;

        /// <summary>Significant wave height in metres (4 sigma).</summary>
        public float oceanWaveHeight;

        /// <summary>Shortest wavelength in the wave ladder, in metres.</summary>
        public float oceanWaveMinWavelength;

        /// <summary>Longest wavelength in the wave ladder, in metres.</summary>
        public float oceanWaveMaxWavelength;

        /// <summary>Number of directional wave components (clamped 4..16 by OceanGenera).</summary>
        public int oceanWaveCount;

        // -------------------------------------------------------------------------
        // Doc 07 foam source uniforms (identical values to the surface pass).
        // -------------------------------------------------------------------------

        /// <summary>Doc 07 foam master strength (0 skips the source path).</summary>
        public float oceanFoam;

        /// <summary>Doc 07 breaking-potential threshold.</summary>
        public float oceanFoamThreshold;

        /// <summary>Doc 07 softness of the crest gate.</summary>
        public float oceanFoamSoftness;

        /// <summary>Doc 07 crest height start in Hs units.</summary>
        public float oceanFoamCrestStart;

        /// <summary>Doc 07 crest height span in Hs units.</summary>
        public float oceanFoamCrestSpan;

        /// <summary>Doc 07 slope magnitude where the slope gate starts.</summary>
        public float oceanFoamSlopeStart;

        /// <summary>Doc 07 slope magnitude where the slope gate saturates.</summary>
        public float oceanFoamSlopeFull;

        /// <summary>Doc 07 world-anchored patch noise scale in metres.</summary>
        public float oceanFoamPatchScaleM;

        /// <summary>Doc 07 world-anchored 3-octave detail noise scale in metres.</summary>
        public float oceanFoamDetailScaleM;

        /// <summary>Doc 07 detail breakup strength.</summary>
        public float oceanFoamDetailStrength;

        /// <summary>Doc 07 effective significant wave height (Hs) for the crest mask.</summary>
        public float oceanFoamHsM;

        // -------------------------------------------------------------------------
        // Ping-pong state resources (RGBA32F, prev SRV / next UAV, never the same).
        // -------------------------------------------------------------------------

        /// <summary>Previous foam state (r coverage, g freshness, b source, a 1); SRV.</summary>
        [ShaderResource] public Texture2D<float4> oceanFoamStatePrev;

        /// <summary>Next foam state to write (r coverage, g freshness, b source, a 1); UAV.</summary>
        [ShaderResource] public RWTexture2D<float4> oceanFoamStateNext;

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

        /// <summary>Degrees to radians for the sea-state spread (same float literal as the surface).</summary>
        private const float OceanFoamDegToRad = 0.017453292f;

        /// <summary>
        /// Manual clamped bilinear fetch of the previous foam state. Takes NO texture
        /// argument: it reads the oceanFoamStatePrev field directly (the dialect cannot pass
        /// a texture as a helper parameter). UV is clamped to [0, 1] first, then mapped with
        /// texel centres at (i + 0.5) / res; the four texel indices are clamped to the grid,
        /// so a look-up outside the previous domain returns the nearest edge texel (no wrap).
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
        /// One 8x8 thread group per tile, one dispatch per state step. Reads
        /// oceanFoamStatePrev at the advected previous-domain position and writes
        /// oceanFoamStateNext: saturate(max(decayed cov, injection)),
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

            // The same analytic field the surface shades with: 09's wind heading in
            // degrees (WindDirFromDegrees), 09's spread converted to radians, the 02 ladder
            // and the effective wave height. One call gives both the slope used for the
            // orbital velocity and the height/slope the 07 source formula needs.
            float2 waveWindDir = OceanGenera.WindDirFromDegrees(seaStateWindDirDeg);
            float waveSpreadRad = seaStateSpreadDeg * OceanFoamDegToRad;
            float effectiveWaveHeight = oceanWaveHeight * oceanWaveScale * seaStateAmplitudeScale;

            float hitHeight;
            float2 baseSlope;
            float verticalVelocity;
            OceanGenera.EvaluateWaveField(worldXZ, oceanFoamTime, waveWindDir, waveSpreadRad,
                oceanWaveMinWavelength, oceanWaveMaxWavelength, oceanWaveCount, effectiveWaveHeight,
                seaStateChop, oceanSeed, out hitHeight, out baseSlope, out verticalVelocity);

            // --- 07 stateless source (OceanSurfaceShader.cs foam block, lines ~605-638) in
            // world-space form. patchFade is 1 and the detail footprint fade is omitted:
            // this is the injection selector, not the distance-based shade mask. The same
            // coverage anchor gates it, so there is no second whitecap budget.
            float foamHs = math.max(oceanFoamHsM, 0.05f);
            float hNorm = hitHeight / foamHs;
            float crestN = math.saturate((hNorm - oceanFoamCrestStart)
                / math.max(oceanFoamCrestSpan, 0.01f));
            float slopeN = math.saturate((math.length(baseSlope) - oceanFoamSlopeStart)
                / math.max(oceanFoamSlopeFull - oceanFoamSlopeStart, 0.01f));
            float breakPot = OceanGenera.OceanFoamBreakingPotential(crestN, slopeN, 0f);
            float seedScalar = (float)(oceanSeed & 1023);
            float2 seedOff = new float2(seedScalar * 0.61803f, seedScalar * 0.38197f);
            float patch = OceanGenera.OceanValueNoise2(
                worldXZ / math.max(oceanFoamPatchScaleM, 5f) + seedOff);
            float foamCover = math.saturate(seaStateFoamCoverage);
            float coverGate = math.saturate(foamCover * 64f);
            float gate = math.smoothstep(1f - coverGate, 1f, patch);
            float crest = math.smoothstep(oceanFoamThreshold,
                oceanFoamThreshold + oceanFoamSoftness, breakPot);
            float detail = OceanGenera.OceanValueNoise3(
                worldXZ / math.max(oceanFoamDetailScaleM, 0.1f) + seedOff * 1.7f);
            float breakup = math.saturate(1f - oceanFoamDetailStrength * (1f - detail));
            float src = math.saturate(gate * crest * breakup * oceanFoam);
            float inj = math.saturate(src * oceanFoamInject);
            // FFT fold hook (not in this first cut): with 21's fold this becomes
            // src = saturate(max(src, fold)) before the injection gain.

            // Reset = injection only: never read the previous state. The first frame and
            // every reset frame then look like 07's stateless foam, not a blank pop.
            if (oceanFoamReset != 0)
            {
                oceanFoamStateNext[texel] = new float4(inj, inj, src, 1f);
                return;
            }

            // --- Advection velocity: wind drift plus the wave's own orbital motion.
            // seaStateWindDir is the 09 wind vector; +1e-5 keeps a zero vector finite.
            float2 windDir = math.normalize(seaStateWindDir + new float2(1e-5f, 1e-5f));
            float2 vWind = windDir * (oceanFoamWindDrift * seaStateU10);
            float2 slopeClamped = new float2(math.clamp(baseSlope.x, -1.5f, 1.5f),
                math.clamp(baseSlope.y, -1.5f, 1.5f));
            float2 vOrb = slopeClamped * (oceanFoamOrbital * OceanFoamOrbitalSpeed);
            float2 vel = vWind + vOrb;
            float v2 = math.dot(vel, vel);
            if (v2 > OceanFoamMaxSpeed * OceanFoamMaxSpeed)
                vel = vel * (OceanFoamMaxSpeed / math.sqrt(v2));

            // --- Semi-Lagrangian back-trace in world space with the PREVIOUS origin.
            float2 prevXZ = worldXZ - vel * oceanFoamDt;
            float2 uvPrev = (prevXZ - originPrev) / oceanFoamDomainM;

            float4 s0 = SampleFoamStatePrev(uvPrev);

            // --- 5-tap explicit diffusion at the advected position (all taps from Prev),
            // one-texel UV offsets, clamped to the domain by the sampler.
            float texelSize = oceanFoamDomainM * invRes;
            float kd = math.min(oceanFoamDiffusion * oceanFoamDt / (texelSize * texelSize),
                OceanFoamMaxDiffusionK);
            float lap = SampleFoamStatePrev(uvPrev + new float2(invRes, 0f)).r
                + SampleFoamStatePrev(uvPrev - new float2(invRes, 0f)).r
                + SampleFoamStatePrev(uvPrev + new float2(0f, invRes)).r
                + SampleFoamStatePrev(uvPrev - new float2(0f, invRes)).r
                - 4f * s0.r;
            float cov = s0.r + kd * lap;
            cov = cov * math.exp(-oceanFoamDt / math.max(oceanFoamDecaySeconds, OceanFoamMinDecaySeconds));
            float fresh = s0.g * math.exp(-oceanFoamDt / OceanFoamFreshnessSeconds);

            // Injection is a floor on both fields: foam born on a crest also refreshes it.
            cov = math.saturate(math.max(cov, inj));
            fresh = math.max(fresh, inj);

            oceanFoamStateNext[texel] = new float4(cov, fresh, src, 1f);
        }
    }
}

