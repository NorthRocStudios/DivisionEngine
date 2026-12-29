//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Ocean Fluid Stage-1 FLIP -> ocean feedback coupling shaders.
//
// ============================================================================
// What this is (Stage 1, interim)
// ============================================================================
// A fixed, world-anchored 48 m x 48 m feedback field (128 x 128, OceanFluidConstants)
// carrying a local elevation/velocity/foam state. Each fixed 1/60 s frame the host runs:
//
//   Prepare  -> clear the per-frame particle scatter buffers, sample the unperturbed
//               outer surface Y into feedbackAux
//   Scatter  -> particles write their column max world Y (fixed point, Atomics.Max) and
//               a speed / near-surface foam amount (fixed point, saturating atomic add)
//   Drive    -> window the particle column height against the outer surface into a
//               target elevation and foam source over the moving 12 m cage footprint
//   Wave     -> advance a damped 2D wave equation for eta and a diffusing/decaying foam
//               field driven by the target; ping-pong state A -> B
//   Surface  -> central-difference slopes of the new eta and write the feedback texture
//               the ocean surface shader samples
//
// Physics intent: the FLIP surface elevation really drives the ocean eta inside the cage
// footprint (target = particle column height - outer surface, clamped), the 2D wave
// equation lets that displacement radiate outward as real travelling waves instead of a
// static mask, and fast particles near/above the water inject foam that diffuses and
// decays. This is an INTERIM, hand-built local wave field, NOT the Wang 2026 /
// Hamiltonian coupling and not a DNO/FAB/relaxation solve.
//
//   Stage 2 replaces the Drive and Wave kernels with the DNO / FAB / relaxation
//   coupling (the particle elevation/velocity/foam still enter through the same
//   flipHeight / foamAccum / feedbackDrive contract; only Drive/Wave change).
//
// ============================================================================
// Buffers (all created by the host; names are binding names, all size feedbackRes^2,
// linear row-major idx = z * feedbackRes + x, texel (x, z) is the world cell centre)
// ============================================================================
//   feedbackStateA/B  RW float4[res^2]  (eta m, etaVel m/s, foam 0..1, spare=0)
//   feedbackDrive     RW float4[res^2]  (targetEta m, weight 0..1, foamSource 0..1, 0)
//   feedbackAux       RW float4[res^2]  (outerEtaY world m, 0, 0, 0)
//   flipHeight        RW int[res^2]     column max world Y in fixed point; int.MinValue = no particle
//   foamAccum         RW int[res^2]     per-frame foam sum in fixed point (saturates at 16x)
//   feedbackSurface   RWTexture2D<float4> res x res: (eta m, dEta/dx, dEta/dz, foam 0..1)
//
// World mapping: cell (x, z) centre = (feedbackOriginX + (x + 0.5) * dx,
// feedbackOriginZ + (z + 0.5) * dx), dx = feedbackExtentM / feedbackRes. The Surface
// kernel writes texel (x, z) at texture uv ((x + 0.5)/res, (z + 0.5)/res) with
// v = z/res, so a bilinear texture sample at uv = (worldXZ - origin)/extent reads the
// same field the grid stores.
//
// State ping-pong: Wave reads its binding `feedbackStateA` (previous state) and writes
// `feedbackStateB` (next state). Surface must be bound to the SAME buffer that the Wave
// dispatch just wrote as `feedbackStateB` (the latest state); the host may then swap the
// A/B handles before the next frame's Wave. Clear zeroes both state buffers (reset).
//
// Fixed point: fixedScale = OceanFluidConstants.FixedPointScale = 65536 (1.0). flipHeight
// is round(worldY * fixedScale); foamAccum is the sum of round(foam * fixedScale) over
// particles in the cell. Drive divides both by fixedScale.
//
// ============================================================================
// Exact structs, kernels, uniforms and bindings (the host contract)
// ============================================================================
// All kernels are [Kernel(64, 1, 1)]. Clear/Prepare/Drive/Wave/Surface dispatch
// ceil(feedbackRes * feedbackRes / 64) groups over the linear texel index; Scatter
// dispatches ceil(particleCount / 64) groups over the particle index.
//
// OceanFluidFeedbackClearShader / Clear   (UAV-only clear on reset)
//   SRV: none
//   UAV u0..u6: feedbackStateA, feedbackStateB, feedbackDrive, feedbackAux,
//               flipHeight, foamAccum, feedbackSurface
//   Uniforms:   feedbackRes
//
// OceanFluidFeedbackPrepareShader / Prepare   (outer surface Y + per-frame reset)
//   SRV t0:     outerField (StructuredBuffer<float4>, bilinear clamped at the field edge)
//   UAV u0..u2: feedbackAux, flipHeight, foamAccum
//   Uniforms:   feedbackRes, feedbackOriginX, feedbackOriginZ, feedbackExtentM,
//               outerRes, outerOriginX, outerOriginZ, outerExtentM
//
// OceanFluidFeedbackScatterShader / Scatter   (per particle; Atomics.Max / saturating add)
//   SRV t0..t1: particlesIn (StructuredBuffer<OceanFluidParticle>), feedbackAux
//   UAV u0..u1: flipHeight, foamAccum
//   Uniforms:   feedbackRes, feedbackOriginX, feedbackOriginZ, feedbackExtentM,
//               particleCount, fixedScale, foamEnabled
//
// OceanFluidFeedbackDriveShader / Drive   (cage-windowed target elevation + foam source)
//   SRV t0..t2: feedbackAux, flipHeight, foamAccum
//   UAV u0:     feedbackDrive
//   Uniforms:   feedbackRes, feedbackOriginX, feedbackOriginZ, feedbackExtentM,
//               feedbackMaxEta, edgeFadeM, cageMinX, cageMinZ, cageSizeM,
//               particleRadius, couplingGain, fixedScale, foamEnabled
//
// OceanFluidFeedbackWaveShader / Wave   (damped 2D wave equation + foam evolution)
//   SRV t0..t1: feedbackStateA, feedbackDrive
//   UAV u0:     feedbackStateB
//   Uniforms:   feedbackRes, feedbackExtentM, feedbackMaxEta, feedbackWaveSpeed,
//               feedbackDamping, feedbackSpongeM, dt, foamEnabled
//
// OceanFluidFeedbackSurfaceShader / Surface   (slopes + feedback texture)
//   SRV t0:     feedbackStateB
//   UAV u0:     feedbackSurface (RWTexture2D<float4>)
//   Uniforms:   feedbackRes, feedbackExtentM
//
// Every struct declares only the uniforms its kernels read; all names are from the
// DESIGN.md feedback uniform list except two host-driven additions: particleRadius (the
// union-of-spheres liquid surface sits one radius above the particle centres) and
// couplingGain (scale on the smooth ocean forcing; 0.6 in OceanFluidConstants
// .FeedbackCouplingGain). UAV counts are 7/3/2/1/1/1 (<= 8).
//
// ============================================================================
// Dynamics (Stage 1; all constants are shader-side and documented here)
// ============================================================================
// Scatter: inside the feedback domain, flipHeight = max over particles of
// round(clamp(y) * fixedScale). Foam is added when foamEnabled != 0, speed > 1.5 m/s and
// y > outerY - 0.25 m, with foam = saturate((speed - 1.5) / 6.0) -> 1.0 at 7.5 m/s.
// foamAccum saturates at 16 * fixedScale; Drive only reads saturate(foamAccum/fixedScale),
// so the cap cannot change the visible foam. A compare-exchange loop is used instead of
// a plain Atomics.Add for the accumulation: an unchecked int add could wrap if tens of
// thousands of fully foamed particles shared one 0.375 m cell in a frame (300k particles
// at 65536 each is ~1.96e10), and the wrapping would read back as zero foam.
//
// Drive: window = smoothstep(0, edgeFadeM, distance inside the cage XZ rectangle), where
// the rectangle is [cageMinX, cageMinX + cageSizeM] x [cageMinZ, cageMinZ + cageSizeM]
// (the 12 m cage footprint, cageMinXZ = cage box min XZ). This fades the local coupling
// to zero over EdgeFadeM at the cage edge so the liquid surface and the perturbed ocean
// blend there. flipHeight is the particle CENTRE column max; the particle SDF renders the
// liquid as union-of-spheres of radius particleRadius, so the rendered FLIP surface is
// flipY + max(particleRadius, 0) (InitParticles/respawn place centres up to
// surfaceY - particleRadius so the sphere tops sit at the outer surface). Only POSITIVE
// elevation above the outer surface drives the ocean:
//   raw       = clamp((flipY + max(particleRadius, 0)) - outerEta,
//                     0, +feedbackMaxEta)
//   targetEta = raw * window * max(couplingGain, 0)   (only when raw > 0)
//   weight    = window                                (only when raw > 0)
//   foamSource = saturate(foamAccum / fixedScale) * window
// With no particles, or when the rendered FLIP surface is at/below the outer surface:
// targetEta = 0, weight = 0. Negative differences are ignored on purpose: forcing them
// would flatten the real ocean/Airy waves inside the cage; the depth-tested ocean
// naturally covers the flatter liquid there. couplingGain (0.6) leaves the detailed 3D
// FLIP surface visible above the smoother, wider ocean response.
//
// Wave: explicit damped 2D wave equation on eta (c = feedbackWaveSpeed, damping =
// feedbackDamping) with a spring toward the driven target inside the footprint:
//   lap    = (etaL + etaR + etaD + etaU - 4 eta) / dx^2
//   accel  = c^2 * lap + k * weight * (target - eta) - (damping + weight * kLocal + spongeDamp) * etaVel
//   etaVel' = etaVel + accel * dt
//   eta'    = eta + etaVel' * dt
// with k = 36 1/s^2 (omega = 6 rad/s), kLocal = 12 1/s (critically damped tracking inside
// the cage), spongeDamp = 14 * (1 - edgeWindow)^2 1/s, and edgeWindow =
// smoothstep(0, feedbackSpongeM, distance to the feedback domain edge). eta' is clamped
// to +/-feedbackMaxEta and etaVel to +/-12 m/s defensively, and eta', etaVel' and foam
// are multiplied by edgeWindow, so the outermost texels are exactly zero (a clean zero
// border for the ocean surface bilinear read and for the sponge). dt is clamped to [0, 0.05];
// the explicit scheme is stable for the fixed 1/60 s step (c = 2.2 m/s, dx = 0.375 m:
// CFL^2 ~= 0.01; sponge + local damping * dt ~= 0.45 < 1).
// Foam: foam' = saturate(foam + dt * (3 * foamSource + 0.6 * foamLap - 0.55 * foam)) *
// edgeWindow; with foamEnabled == 0 the source is exactly zero and existing foam decays.
//
// Surface: dEta/dx = (eta(x+1) - eta(x-1)) / (2 dx), dEta/dz analogously, with zero
// outside the domain (the border is already zero), and writes (eta, dEta/dx, dEta/dz,
// saturate(foam)). The ocean surface seam adds (dEta/dx, dEta/dz) to the traced gradient and
// the ocean height; the liquid pass may sample the same texture for foam.
//
// Off state: when feedback is not dispatched the host does not bind/read these buffers
// and the ocean surface shader's oceanFluidEnabled == 0 path is unchanged.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// Reset clear for every Stage-1 feedback buffer: zeroes state A/B, drive, aux and the
    /// feedback texture, sets the flipHeight sentinel and clears foamAccum. One 64x1x1
    /// dispatch over <c>feedbackRes^2</c>; UAVs only (see the file header for bindings).
    /// </summary>
    [Shader]
    public struct OceanFluidFeedbackClearShader
    {
        /// <summary>Feedback field resolution (128 at the default).</summary>
        public int feedbackRes;

        /// <summary>Ping-pong state A (eta, etaVel, foam, spare); UAV.</summary>
        [ShaderResource] public RWStructuredBuffer<float4> feedbackStateA;

        /// <summary>Ping-pong state B (eta, etaVel, foam, spare); UAV.</summary>
        [ShaderResource] public RWStructuredBuffer<float4> feedbackStateB;

        /// <summary>Per-cell drive (targetEta, weight, foamSource, 0); UAV.</summary>
        [ShaderResource] public RWStructuredBuffer<float4> feedbackDrive;

        /// <summary>Per-cell outer surface Y (outerEtaY, 0, 0, 0); UAV.</summary>
        [ShaderResource] public RWStructuredBuffer<float4> feedbackAux;

        /// <summary>Column max world Y in fixed point, int.MinValue = no particle; UAV.</summary>
        [ShaderResource] public RWStructuredBuffer<int> flipHeight;

        /// <summary>Per-frame fixed-point foam accumulator; UAV.</summary>
        [ShaderResource] public RWStructuredBuffer<int> foamAccum;

        /// <summary>Feedback surface texture (eta, dEta/dx, dEta/dz, foam); UAV.</summary>
        [ShaderResource] public RWTexture2D<float4> feedbackSurface;

        /// <summary>Zeroes the whole feedback state and per-frame scatter buffers.</summary>
        [Kernel(64, 1, 1)]
        public void Clear(uint3 id)
        {
            int res = feedbackRes;
            if (res <= 0) return;
            int idx = (int)id.x;
            if (idx >= res * res) return;
            int x = idx % res;
            int z = idx / res;

            float4 zero = new float4(0f, 0f, 0f, 0f);
            feedbackStateA[idx] = zero;
            feedbackStateB[idx] = zero;
            feedbackDrive[idx] = zero;
            feedbackAux[idx] = zero;
            flipHeight[idx] = int.MinValue;
            foamAccum[idx] = 0;
            feedbackSurface[new int2(x, z)] = zero;
        }
    }

    /// <summary>
    /// Per-frame feedback preparation: bilinearly samples the unperturbed outer surface Y
    /// for every feedback cell into <c>feedbackAux</c>, and resets the per-frame particle
    /// scatter buffers (<c>flipHeight</c> sentinel, <c>foamAccum</c> zero). One 64x1x1
    /// dispatch over <c>feedbackRes^2</c>.
    /// </summary>
    [Shader]
    public struct OceanFluidFeedbackPrepareShader
    {
        // ---- uniforms ----
        /// <summary>Feedback field resolution (128).</summary>
        public int feedbackRes;
        /// <summary>Feedback field world X origin (metres).</summary>
        public float feedbackOriginX;
        /// <summary>Feedback field world Z origin (metres).</summary>
        public float feedbackOriginZ;
        /// <summary>Feedback field side in metres (48).</summary>
        public float feedbackExtentM;
        /// <summary>Outer field resolution (96).</summary>
        public int outerRes;
        /// <summary>Outer field world X origin (metres).</summary>
        public float outerOriginX;
        /// <summary>Outer field world Z origin (metres).</summary>
        public float outerOriginZ;
        /// <summary>Outer field side in metres (24).</summary>
        public float outerExtentM;

        // ---- resources: SRV t0, UAV u0..u2 ----
        /// <summary>Outer surface field (world surfaceY, dH/dx, dH/dz, foam); SRV.</summary>
        [ShaderResource] public StructuredBuffer<float4> outerField;
        /// <summary>Outer surface Y per feedback cell; UAV.</summary>
        [ShaderResource] public RWStructuredBuffer<float4> feedbackAux;
        /// <summary>Column max world Y fixed point; sentinel int.MinValue; UAV.</summary>
        [ShaderResource] public RWStructuredBuffer<int> flipHeight;
        /// <summary>Per-frame fixed-point foam accumulator; UAV.</summary>
        [ShaderResource] public RWStructuredBuffer<int> foamAccum;

        /// <summary>Stores outer surface Y in the aux grid and clears the scatter buffers.</summary>
        [Kernel(64, 1, 1)]
        public void Prepare(uint3 id)
        {
            int res = feedbackRes;
            if (res <= 0) return;
            int idx = (int)id.x;
            if (idx >= res * res) return;
            int x = idx % res;
            int z = idx / res;

            float invRes = 1f / (float)res;
            float extent = math.max(feedbackExtentM, 1e-3f);
            float2 worldXZ = new float2(
                feedbackOriginX + ((float)x + 0.5f) * extent * invRes,
                feedbackOriginZ + ((float)z + 0.5f) * extent * invRes);

            float outerY = SampleOuterField(worldXZ).x;
            feedbackAux[idx] = new float4(outerY, 0f, 0f, 0f);
            flipHeight[idx] = int.MinValue;
            foamAccum[idx] = 0;
        }

        /// <summary>
        /// Clamped bilinear read of outerField at a world XZ: cell-centre grid mapping
        /// g = (worldXZ - origin) / extent * outerRes - 0.5, floor + fraction, the four
        /// texel indices clamped to [0, outerRes-1] (no wrap). This is the same convention
        /// the outer shader uses when it writes the field and the solver uses for respawn.
        /// </summary>
        private float4 SampleOuterField(float2 worldXZ)
        {
            int res = outerRes;
            if (res < 1) return new float4(0f);
            float extent = math.max(outerExtentM, 1e-3f);
            float2 g = (worldXZ - new float2(outerOriginX, outerOriginZ)) * ((float)res / extent)
                - new float2(0.5f, 0.5f);
            float bx = math.floor(g.x);
            float bz = math.floor(g.y);
            float tx = g.x - bx;
            float tz = g.y - bz;
            int ix = (int)bx;
            int iz = (int)bz;
            int x0 = ix < 0 ? 0 : (ix > res - 1 ? res - 1 : ix);
            int x1 = ix + 1 < 0 ? 0 : (ix + 1 > res - 1 ? res - 1 : ix + 1);
            int z0 = iz < 0 ? 0 : (iz > res - 1 ? res - 1 : iz);
            int z1 = iz + 1 < 0 ? 0 : (iz + 1 > res - 1 ? res - 1 : iz + 1);
            float4 c00 = outerField[z0 * res + x0];
            float4 c10 = outerField[z0 * res + x1];
            float4 c01 = outerField[z1 * res + x0];
            float4 c11 = outerField[z1 * res + x1];
            float4 a = math.lerp(c00, c10, tx);
            float4 b = math.lerp(c01, c11, tx);
            return math.lerp(a, b, tz);
        }
    }

    /// <summary>
    /// Per-particle feedback scatter: writes the column max world Y (fixed point,
    /// Atomics.Max) and the speed / near-surface foam contribution (fixed point, saturating
    /// atomic add). One 64x1x1 dispatch over <c>particleCount</c>.
    /// </summary>
    [Shader]
    public struct OceanFluidFeedbackScatterShader
    {
        // ---- uniforms ----
        /// <summary>Feedback field resolution (128).</summary>
        public int feedbackRes;
        /// <summary>Feedback field world X origin (metres).</summary>
        public float feedbackOriginX;
        /// <summary>Feedback field world Z origin (metres).</summary>
        public float feedbackOriginZ;
        /// <summary>Feedback field side in metres (48).</summary>
        public float feedbackExtentM;
        /// <summary>Number of particles in particlesIn.</summary>
        public int particleCount;
        /// <summary>Fixed-point scale (65536 = 1.0).</summary>
        public float fixedScale;
        /// <summary>1 = also accumulate foam, 0 = flipHeight only.</summary>
        public int foamEnabled;

        // ---- resources: SRV t0..t1, UAV u0..u1 ----
        /// <summary>Particle input (pos, vel, C rows; 80 bytes); SRV.</summary>
        [ShaderResource] public StructuredBuffer<OceanFluidParticle> particlesIn;
        /// <summary>Per-cell outer surface Y from Prepare; SRV.</summary>
        [ShaderResource] public StructuredBuffer<float4> feedbackAux;
        /// <summary>Column max world Y fixed point; UAV.</summary>
        [ShaderResource] public RWStructuredBuffer<int> flipHeight;
        /// <summary>Per-frame fixed-point foam accumulator; UAV.</summary>
        [ShaderResource] public RWStructuredBuffer<int> foamAccum;

        /// <summary>Minimum particle speed that generates foam, m/s.</summary>
        private const float FoamSpeedStart = 1.5f;

        /// <summary>Speed above the start at which the per-particle foam amount reaches 1 (6 m/s).</summary>
        private const float FoamSpeedSpan = 6.0f;

        /// <summary>A particle is "near/above local water" when y &gt; outerEta - 0.25 m.</summary>
        private const float FoamNearOuterM = 0.25f;

        /// <summary>
        /// foamAccum saturation in foam units (x fixedScale). Drive reads
        /// saturate(foamAccum / fixedScale), so anything above 1.0 is already full foam;
        /// 16 gives ample headroom while keeping the accumulation far from int32 overflow.
        /// </summary>
        private const float FoamAccumCap = 16f;

        /// <summary>One thread per particle: column max Y and foam accumulation.</summary>
        [Kernel(64, 1, 1)]
        public void Scatter(uint3 id)
        {
            int i = (int)id.x;
            if (i >= particleCount) return;
            int res = feedbackRes;
            if (res <= 0) return;
            if (!(feedbackExtentM > 0f)) return;

            OceanFluidParticle p = particlesIn[i];
            float3 world = p.pos.xyz;

            float invCell = (float)res / feedbackExtentM;
            float gx = (world.x - feedbackOriginX) * invCell;
            float gz = (world.z - feedbackOriginZ) * invCell;
            // Negated comparisons make NaN fall out; a particle outside the 48 m field (or
            // outside the cage, which lies inside the field) writes nothing.
            if (!(gx >= 0f) || !(gx < (float)res)) return;
            if (!(gz >= 0f) || !(gz < (float)res)) return;
            int x = (int)gx;
            int z = (int)gz;
            int idx = z * res + x;

            float scale = math.max(fixedScale, 1f);

            // Column max world Y: clamp to a fixed-point-safe world range (the cage lives
            // within +/-32767 m of the datum by construction) and round to int.
            float y = math.clamp(world.y, -32000f, 32000f);
            int yFixed = (int)math.round(y * scale);
            Atomics.Max(flipHeight, idx, yFixed);

            if (foamEnabled == 0) return;

            // Foam: fast particles near or above the local outer water. The gate is the
            // cell's prepared outer surface Y (feedbackAux.x world Y).
            float3 vel = p.vel.xyz;
            float speed = math.length(vel);
            if (!(speed > FoamSpeedStart)) return;
            float outerY = feedbackAux[idx].x;
            if (!(world.y > outerY - FoamNearOuterM)) return;

            float foam = math.saturate((speed - FoamSpeedStart) / FoamSpeedSpan);
            int add = (int)math.round(foam * scale);
            if (add <= 0) return;
            // Plain integer atomic add is order-independent (deterministic fixed-seed
            // repeat). The saturation the Drive kernel needs is applied when it reads the
            // accumulator; particle density near the splash keeps the sum far below int32
            // overflow (a 0.4 m cell holds order 10 particles, not 300k).
            Atomics.Add(foamAccum, idx, add);
        }

        /// <summary>
        /// Saturating fixed-point foam add: clamps the cell sum at <paramref name="cap"/>.
        /// A CAS loop is used instead of a bare Atomics.Add because an unchecked int add
        /// can wrap when tens of thousands of fully foamed particles land in one cell in a
        /// single frame (final value would read back as zero foam). CompareExchange is the
        /// integer primitive from the backend's Atomics API; final values match what Drive
        /// expects (saturate(foamAccum / fixedScale)).
        /// </summary>
        private void AddFoamSaturating(int idx, int add, int cap)
        {
            int current = foamAccum[idx];
            for (int attempt = 0; attempt < 128; attempt++)
            {
                if (current >= cap) return;
                int next = current + add;
                if (next > cap) next = cap;
                int previous = Atomics.CompareExchange(foamAccum, idx, current, next);
                if (previous == current) return;
                current = previous;
            }
        }
    }

    /// <summary>
    /// Per-frame drive builder: turns the particle column height and foam into a
    /// cage-windowed target elevation and foam source. Reads feedbackAux/flipHeight/
    /// foamAccum, writes feedbackDrive; one 64x1x1 dispatch over <c>feedbackRes^2</c>.
    /// </summary>
    [Shader]
    public struct OceanFluidFeedbackDriveShader
    {
        // ---- uniforms ----
        /// <summary>Feedback field resolution (128).</summary>
        public int feedbackRes;
        /// <summary>Feedback field world X origin (metres).</summary>
        public float feedbackOriginX;
        /// <summary>Feedback field world Z origin (metres).</summary>
        public float feedbackOriginZ;
        /// <summary>Feedback field side in metres (48).</summary>
        public float feedbackExtentM;
        /// <summary>Clamp on the local target elevation, metres (0.85).</summary>
        public float feedbackMaxEta;
        /// <summary>Fade width inside the cage edge, metres (1.5).</summary>
        public float edgeFadeM;
        /// <summary>Cage footprint min X in world metres (cage box min X).</summary>
        public float cageMinX;
        /// <summary>Cage footprint min Z in world metres (cage box min Z).</summary>
        public float cageMinZ;
        /// <summary>Cage footprint side in metres (12).</summary>
        public float cageSizeM;
        /// <summary>Particle SDF sphere radius in metres (0.28/0.24/0.20 by tier); the rendered FLIP surface is flipY + max(particleRadius, 0).</summary>
        public float particleRadius;
        /// <summary>Stage-1 coupling gain: the smooth ocean forcing is this fraction of the positive FLIP elevation above the outer surface, so the detailed 3D FLIP surface still renders on top while the ocean visibly reacts around it (0.6).</summary>
        public float couplingGain;
        /// <summary>Fixed-point scale (65536 = 1.0).</summary>
        public float fixedScale;
        /// <summary>1 = carry foam source, 0 = foamSource exactly zero.</summary>
        public int foamEnabled;

        // ---- resources: SRV t0..t2, UAV u0 ----
        /// <summary>Per-cell outer surface Y; SRV.</summary>
        [ShaderResource] public StructuredBuffer<float4> feedbackAux;
        /// <summary>Column max world Y fixed point; sentinel int.MinValue; SRV.</summary>
        [ShaderResource] public StructuredBuffer<int> flipHeight;
        /// <summary>Per-frame fixed-point foam accumulator; SRV.</summary>
        [ShaderResource] public StructuredBuffer<int> foamAccum;
        /// <summary>Drive output (targetEta, weight, foamSource, 0); UAV.</summary>
        [ShaderResource] public RWStructuredBuffer<float4> feedbackDrive;

        /// <summary>Writes the windowed target elevation, weight and foam source for each cell.</summary>
        [Kernel(64, 1, 1)]
        public void Drive(uint3 id)
        {
            int res = feedbackRes;
            if (res <= 0) return;
            int idx = (int)id.x;
            if (idx >= res * res) return;
            int x = idx % res;
            int z = idx / res;

            float invRes = 1f / (float)res;
            float extent = math.max(feedbackExtentM, 1e-3f);
            float2 worldXZ = new float2(
                feedbackOriginX + ((float)x + 0.5f) * extent * invRes,
                feedbackOriginZ + ((float)z + 0.5f) * extent * invRes);

            // Cage footprint edge window: 0 at/outside the 12 m cage edge, 1 at edgeFadeM
            // or more inside it. The window is in metres inside the nearest cage side.
            float cage = math.max(cageSizeM, 1e-3f);
            float2 cageUV = (worldXZ - new float2(cageMinX, cageMinZ)) / cage;
            float inside = math.min(math.min(cageUV.x, 1f - cageUV.x),
                math.min(cageUV.y, 1f - cageUV.y)) * cage;
            float fade = math.max(edgeFadeM, 1e-3f);
            float window = math.smoothstep(0f, fade, inside);

            float scale = math.max(fixedScale, 1f);
            float maxEta = math.max(feedbackMaxEta, 0f);
            float radius = math.max(particleRadius, 0f);

            float target = 0f;
            float weight = 0f;
            int flipFixed = flipHeight[idx];
            if (flipFixed != int.MinValue)
            {
                // flipHeight is the particle-centre column max; the union-of-spheres liquid
                // surface is one radius higher, so add particleRadius before comparing with
                // the unperturbed outer surface.
                float flipY = (float)flipFixed / scale + radius;
                float outerY = feedbackAux[idx].x;
                // Stage-1 interim forcing: only POSITIVE FLIP elevation above the outer
                // surface drives the ocean. Negative values mean the local FLIP slab is
                // below the ocean/Airy waves; forcing those would flatten real ocean
                // waves inside the cage, so they are ignored (the depth-tested ocean
                // naturally covers the flat liquid there). The gain deliberately leaves
                // the detailed 3D liquid above the smooth ocean response. Stage 2 replaces
                // this with the Wang-style relaxation/inverse-DNO coupling.
                float raw = math.clamp(flipY - outerY, 0f, maxEta);
                if (raw > 0f)
                {
                    target = raw * window * math.max(couplingGain, 0f);
                    weight = window;
                }
            }

            float foamSource = 0f;
            if (foamEnabled != 0)
            {
                float foam = math.saturate((float)foamAccum[idx] / scale);
                foamSource = foam * window;
            }

            feedbackDrive[idx] = new float4(target, weight, foamSource, 0f);
        }
    }

    /// <summary>
    /// Advances the Stage-1 interim local field: a damped 2D wave equation for eta driven
    /// toward the cage-windowed target, plus foam diffusion/decay/source, with an absorbing
    /// sponge and zero edge window at the 48 m feedback boundary. Reads feedbackStateA and
    /// feedbackDrive, writes feedbackStateB. One 64x1x1 dispatch over <c>feedbackRes^2</c>.
    /// Stage 2 replaces this kernel with the DNO/FAB/relaxation coupling.
    /// </summary>
    [Shader]
    public struct OceanFluidFeedbackWaveShader
    {
        // ---- uniforms ----
        /// <summary>Feedback field resolution (128).</summary>
        public int feedbackRes;
        /// <summary>Feedback field side in metres (48); dx = extent / res.</summary>
        public float feedbackExtentM;
        /// <summary>Clamp on |eta| in metres (0.85).</summary>
        public float feedbackMaxEta;
        /// <summary>Wave speed c in m/s (2.2).</summary>
        public float feedbackWaveSpeed;
        /// <summary>Background damping in 1/s (0.9).</summary>
        public float feedbackDamping;
        /// <summary>Absorbing sponge band width at the feedback domain edge, metres (7).</summary>
        public float feedbackSpongeM;
        /// <summary>Fixed step used for the explicit update, seconds (host passes 1/60).</summary>
        public float dt;
        /// <summary>1 = inject foamSource; 0 = source zero and existing foam decays.</summary>
        public int foamEnabled;

        // ---- resources: SRV t0..t1, UAV u0 ----
        /// <summary>Previous state (eta, etaVel, foam, spare); SRV.</summary>
        [ShaderResource] public StructuredBuffer<float4> feedbackStateA;
        /// <summary>Drive (targetEta, weight, foamSource, 0); SRV.</summary>
        [ShaderResource] public StructuredBuffer<float4> feedbackDrive;
        /// <summary>Next state (eta, etaVel, foam, spare); UAV.</summary>
        [ShaderResource] public RWStructuredBuffer<float4> feedbackStateB;

        /// <summary>Spring stiffness pulling eta toward the driven target, 1/s^2 (omega = 6 rad/s).</summary>
        private const float DriveStiffness = 36f;

        /// <summary>Extra velocity damping inside the driven footprint, 1/s (critical for omega = 6).</summary>
        private const float DriveDamping = 12f;

        /// <summary>Extra absorption at the feedback domain edge, 1/s (applied as a quadratic sponge).</summary>
        private const float SpongeRate = 14f;

        /// <summary>Foam diffusion coefficient, m^2/s (explicit stability at dx = 0.375 m, dt = 1/60).</summary>
        private const float FoamDiffusion = 0.6f;

        /// <summary>Foam source rate, 1/s; equilibrium coverage is min(1, rate * source / decay).</summary>
        private const float FoamSourceRate = 3f;

        /// <summary>Foam decay rate, 1/s (~1.8 s e-folding).</summary>
        private const float FoamDecayRate = 0.55f;

        /// <summary>Defensive velocity clamp, m/s.</summary>
        private const float MaxEtaVel = 12f;

        /// <summary>Largest accepted step, seconds (the host uses the fixed 1/60 s step).</summary>
        private const float MaxStep = 0.05f;

        /// <summary>One thread per feedback texel; advances eta, etaVel and foam for this step.</summary>
        [Kernel(64, 1, 1)]
        public void Wave(uint3 id)
        {
            int res = feedbackRes;
            if (res <= 0) return;
            int idx = (int)id.x;
            if (idx >= res * res) return;
            int x = idx % res;
            int z = idx / res;

            float extent = math.max(feedbackExtentM, 1e-3f);
            float dx = extent / (float)res;
            float invDx2 = 1f / (dx * dx);
            float maxEta = math.max(feedbackMaxEta, 0f);
            float speed = math.max(feedbackWaveSpeed, 0f);
            float damp = math.max(feedbackDamping, 0f);

            float step = dt;
            if (!(step > 0f)) step = 0f;
            if (step > MaxStep) step = MaxStep;

            float4 s = feedbackStateA[idx];
            float4 d = feedbackDrive[idx];

            // Neighbouring cells with zero outside the domain (Dirichlet boundary; the
            // edge window below already forces the outermost row/column to zero).
            float4 sL = new float4(0f);
            float4 sR = new float4(0f);
            float4 sD = new float4(0f);
            float4 sU = new float4(0f);
            if (x > 0) sL = feedbackStateA[idx - 1];
            if (x < res - 1) sR = feedbackStateA[idx + 1];
            if (z > 0) sD = feedbackStateA[idx - res];
            if (z < res - 1) sU = feedbackStateA[idx + res];

            // Domain-edge window: index distance to the feedback domain boundary in
            // metres. The outermost row/column is exactly zero; the window ramps to 1 over
            // feedbackSpongeM. sponge = 1 - edgeWindow drives the quadratic absorption.
            float edgeCells = math.min(
                math.min((float)x, (float)(res - 1 - x)),
                math.min((float)z, (float)(res - 1 - z)));
            float edgeDistM = edgeCells * dx;
            float spongeBand = math.max(feedbackSpongeM, 1e-3f);
            float edgeWindow = math.smoothstep(0f, spongeBand, edgeDistM);
            float sponge = 1f - edgeWindow;
            float spongeDamp = SpongeRate * sponge * sponge;

            // ---- eta: damped 2D wave equation + spring toward the cage target ----
            float weight = d.y;
            float target = d.x;
            float lap = (sL.x + sR.x + sD.x + sU.x - 4f * s.x) * invDx2;
            float damping = damp + weight * DriveDamping + spongeDamp;
            float accel = speed * speed * lap
                + DriveStiffness * weight * (target - s.x)
                - damping * s.y;
            float newVel = s.y + accel * step;
            float newEta = s.x + newVel * step;

            // Clamp, then force the outer edge window to zero (eta, velocity and foam).
            newEta = math.clamp(newEta, -maxEta, maxEta);
            newVel = math.clamp(newVel, -MaxEtaVel, MaxEtaVel);
            newEta *= edgeWindow;
            newVel *= edgeWindow;

            // ---- foam: source injection + diffusion - decay, then edge window ----
            float foamLap = (sL.z + sR.z + sD.z + sU.z - 4f * s.z) * invDx2;
            float foamSource = foamEnabled != 0 ? d.z : 0f;
            float foam = s.z + step * (FoamSourceRate * foamSource
                + FoamDiffusion * foamLap - FoamDecayRate * s.z);
            foam = math.saturate(foam) * edgeWindow;

            feedbackStateB[idx] = new float4(newEta, newVel, foam, 0f);
        }
    }

    /// <summary>
    /// Stage-1 feedback surface writer: central-difference slopes of the new eta and the
    /// foam coverage, written to the 128 x 128 <c>feedbackSurface</c> texture that the
    /// ocean surface shader bilinearly samples. Reads feedbackStateB, writes
    /// feedbackSurface; one 64x1x1 dispatch over <c>feedbackRes^2</c>.
    /// </summary>
    [Shader]
    public struct OceanFluidFeedbackSurfaceShader
    {
        // ---- uniforms ----
        /// <summary>Feedback field resolution (128).</summary>
        public int feedbackRes;
        /// <summary>Feedback field side in metres (48); dx = extent / res.</summary>
        public float feedbackExtentM;

        // ---- resources: SRV t0, UAV u0 ----
        /// <summary>Latest wave state (eta, etaVel, foam, spare); SRV. Bind the buffer the Wave dispatch just wrote.</summary>
        [ShaderResource] public StructuredBuffer<float4> feedbackStateB;
        /// <summary>Feedback surface texture (eta, dEta/dx, dEta/dz, foam); UAV.</summary>
        [ShaderResource] public RWTexture2D<float4> feedbackSurface;

        /// <summary>Writes (eta, dEta/dx, dEta/dz, foam) at texel (x, z) with v = z/res.</summary>
        [Kernel(64, 1, 1)]
        public void Surface(uint3 id)
        {
            int res = feedbackRes;
            if (res <= 0) return;
            int idx = (int)id.x;
            if (idx >= res * res) return;
            int x = idx % res;
            int z = idx / res;

            float extent = math.max(feedbackExtentM, 1e-3f);
            float dx = extent / (float)res;
            float inv2dx = 1f / (2f * dx);

            float4 s = feedbackStateB[idx];
            float etaL = 0f;
            float etaR = 0f;
            float etaD = 0f;
            float etaU = 0f;
            if (x > 0) etaL = feedbackStateB[idx - 1].x;
            if (x < res - 1) etaR = feedbackStateB[idx + 1].x;
            if (z > 0) etaD = feedbackStateB[idx - res].x;
            if (z < res - 1) etaU = feedbackStateB[idx + res].x;

            float dEtaDx = (etaR - etaL) * inv2dx;
            float dEtaDz = (etaU - etaD) * inv2dx;

            feedbackSurface[new int2(x, z)] = new float4(s.x, dEtaDx, dEtaDz, math.saturate(s.z));
        }
    }
}
