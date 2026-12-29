//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// ============================================================================
// Ocean Fluid Stage-1 solver shaders - all non-PCG structs.
// Host: RenderPipeline.OceanFluid.cs (binds every field by the names below).
// ============================================================================
//
// KERNELS / DISPATCH CONTRACT
// ---------------------------
// Every kernel is `[Kernel(64, 1, 1)]` and uses a flat linear `id.x`. Host groups:
//   OceanFluidClearShader.Clear .......... ceil(N*N*(N+1) / 64) groups
//   OceanFluidP2GShader.P2G .............. ceil(particleCount / 64) groups
//   OceanFluidAnalyzeShader.Analyze ...... ceil(N^3 / 64) groups
//   OceanFluidDivergenceShader.Divergence  ceil(N^3 / 64) groups
//   OceanFluidProjectShader.ProjectU ..... ceil(faceCountU / 64) groups
//   OceanFluidProjectShader.ProjectV ..... ceil(faceCountV / 64) groups
//   OceanFluidProjectShader.ProjectW ..... ceil(faceCountW / 64) groups
//   OceanFluidParticleUpdateShader.ParticleUpdate .. ceil(particleCount / 64) groups
//   OceanFluidInitParticlesShader.Init ... ceil(particleCount / 64) groups
//   OceanFluidDebugSliceShader.DebugSlice  ceil(debugRes*debugRes / 64) groups
//
// Exact struct -> resource field names in declaration order (SRV slot order is
// t0.., UAV slot order is u0.., per DivisionComputeContext.GetResourceLayout):
//
//   OceanFluidInitParticlesShader
//     kernel: Init
//     uniforms: int particleCount; float3 boxMin; float3 boxSize; int outerRes;
//               float outerOriginX; float outerOriginZ; float outerExtentM;
//               int stepSeed; float3 boundaryVel; float particleRadius
//     SRV: t0 outerField (StructuredBuffer<float4>)
//     UAV: u0 particlesOut (RWStructuredBuffer<OceanFluidParticle>)
//
//   OceanFluidClearShader
//     kernel: Clear
//     uniforms: int gridN
//     SRV: none
//     UAV: u0 massAccum; u1 uNum; u2 uDen; u3 vNum; u4 vDen; u5 wNum; u6 wDen
//          (all RWStructuredBuffer<int>)
//     Clear is dispatched over N*N*(N+1) threads = the face count (all three
//     face grids have N*N*(N+1) entries, and N*N*(N+1) = N^3 + N^2). Threads
//     with index < N^3 also zero massAccum[index]; u/v/w num+den[index] are
//     zeroed for every index in [0, N*N*(N+1)).
//
//   OceanFluidP2GShader
//     kernel: P2G
//     uniforms: int gridN; float gridDx; float3 boxMin; float fixedScale;
//               int particleCount; float maxParticleSpeed
//     SRV: t0 particlesIn (StructuredBuffer<OceanFluidParticle>)
//     UAV: u0 massAccum; u1 uNum; u2 uDen; u3 vNum; u4 vDen; u5 wNum; u6 wDen
//
//   OceanFluidAnalyzeShader
//     kernel: Analyze
//     uniforms: int gridN; float gridDx; float3 boxMin; float fixedScale;
//               float restParticlesPerCell; float fluidMassThreshold;
//               int hullEnabled; float3 hullCenter; float3 hullRadii;
//               float3 hullAxisX; float3 hullAxisY; float3 hullAxisZ
//     SRV: t0 massAccum (StructuredBuffer<int>)
//     UAV: u0 cellType (RWStructuredBuffer<int>)
//
//   OceanFluidDivergenceShader
//     kernel: Divergence
//     uniforms: int gridN; float gridDx; float dt; float gravity;
//               float3 boundaryVel; float3 hullVelocity
//     SRV: t0 massAccum; t1 uNum; t2 uDen; t3 vNum; t4 vDen; t5 wNum; t6 wDen;
//          t7 cellType  (all StructuredBuffer<int>; massAccum is bound per the
//          DESIGN table but not read here - cellType carries the classification)
//     UAV: u0 rhs (RWStructuredBuffer<float>)
//
//   OceanFluidProjectShader
//     kernels: ProjectU, ProjectV, ProjectW
//     uniforms: int gridN; float gridDx; float dt; float gravity;
//               float3 boundaryVel; float3 hullVelocity
//     SRV: t0 massAccum; t1 uNum; t2 uDen; t3 vNum; t4 vDen; t5 wNum; t6 wDen;
//          t7 cellType; t8 pressure  (all StructuredBuffer; massAccum bound per
//          the DESIGN table but not read)
//     UAV: u0 uVel; u1 vVel; u2 wVel  (all RWStructuredBuffer<float>)
//
//   OceanFluidParticleUpdateShader
//     kernel: ParticleUpdate
//     uniforms: int gridN; float gridDx; float3 boxMin; float3 boxSize;
//               int particleCount; float dt; float gravity; float3 boundaryVel;
//               float flipRatio; float maxParticleSpeed; float particleRadius;
//               int stepSeed;
//               int hullEnabled; float3 hullCenter; float3 hullRadii;
//               float3 hullAxisX; float3 hullAxisY; float3 hullAxisZ;
//               float3 hullVelocity; int outerRes; float outerOriginX;
//               float outerOriginZ; float outerExtentM
//     SRV: t0 particlesIn (StructuredBuffer<OceanFluidParticle>); t1 uVel;
//          t2 vVel; t3 wVel; t4 massAccum; t5 uNum; t6 uDen; t7 vNum; t8 vDen;
//          t9 wNum; t10 wDen; t11 cellType; t12 outerField
//          (t1..t12 are StructuredBuffer<float>/<int>/<float4> respectively;
//           massAccum and cellType are bound per the DESIGN table but not read)
//     UAV: u0 particlesOut (RWStructuredBuffer<OceanFluidParticle>)
//
//   OceanFluidDebugSliceShader
//     kernel: DebugSlice
//     uniforms: int gridN; float gridDx; float3 boxMin; float3 boxSize;
//               float oceanLevel; int debugRes; float restParticlesPerCell;
//               float fixedScale
//     SRV: t0 pressure; t1 cellType; t2 uVel; t3 vVel; t4 wVel;
//          t5 massAccum  (StructuredBuffer<float>/<int>/<float>/...)
//     UAV: u0 debugField (RWTexture2D<float4>, debugRes x debugRes; host uses
//          64x64; pixel (x, z) covers cage XZ, y = oceanLevel - 0.8 m)
//
// Two uniforms beyond DESIGN.md's shared list are used and are already supplied
// by the host: `float fluidMassThreshold` (Analyze) and `int debugRes`
// (DebugSlice). All other uniforms are the DESIGN names, camelCase.
//
// GRID / INDEX CONVENTIONS
// ------------------------
//   cell (i,j,k): index i + N*(j + N*k); centre boxMin + (i+0.5,j+0.5,k+0.5)*dx.
//   u face: i in [0..N], j,k in [0..N-1]; index i + (N+1)*(j + N*k);
//           position boxMin + (i, j+0.5, k+0.5)*dx.
//   v face: i,k in [0..N-1], j in [0..N]; index i + N*(j + (N+1)*k);
//           position boxMin + (i+0.5, j, k+0.5)*dx.
//   w face: i,j in [0..N-1], k in [0..N]; index i + N*(j + N*k);
//           position boxMin + (i+0.5, j+0.5, k)*dx.
//   All three face grids have N*N*(N+1) entries.
//   Cell types: 0 = air, 1 = fluid, 2 = solid.
//
// FIXED POINT
// -----------
//   Q16.16 int accumulators, 1.0 = fixedScale (host: 65536). massAccum stores
//   particle weights (in particles); u/v/w Num store weight * velocity (m/s)
//   and u/v/w Den store weight. Contributions are round(clamp(x, -limit,
//   limit) * fixedScale) with limit = 1 for weights and ±maxParticleSpeed for
//   velocity numerators, so realistic sums stay inside int32 and the per-face
//   raw velocity num/den is clamped to the particle speed range. Read-side
//   code treats den <= 0 as "no particles" (raw speed 0) and clamps negative
//   mass to zero.
//
// OUTER FIELD SAMPLING (shared with OceanFluidOuterShader / Feedback)
// -------------------------------------------------------------------
//   outerField is row-major z*outerRes + x. Texel (ix, iz) is the world XZ
//   (outerOriginX + (ix+0.5)/outerRes*outerExtentM,
//    outerOriginZ + (iz+0.5)/outerRes*outerExtentM); .x = surface Y (metres).
//   Bilinear sample at (x,z): g = (x,z - origin)/extent*res - 0.5; base =
//   floor(g); frac = g - base; texel indices clamped to [0, outerRes-1].
//
// PARTICLE SURFACE OFFSET
// -----------------------
//   The rendered liquid top is the union-of-spheres surface = particle centre +
//   particleRadius. Init therefore caps centres at `surfaceY - particleRadius - 0.02`
//   (bottom at boxMin.y + 0.02); side respawn caps centres at
//   `surfaceY - particleRadius - 0.01` (bottom at boxMin.y, band placement otherwise
//   unchanged). This aligns the rendered liquid surface with the ocean surface outer
//   surface at rest and at the cage edge. (Feedback Drive adds +particleRadius
//   separately when mapping particle centres to surface height.)
//
// All kernels write only their own elements; the only cross-thread writes are
// the Atomics.Add calls in P2G (seven int accumulator UAVs).
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Ocean
{
    // ========================================================================
    // OceanFluidInitParticlesShader - deterministic reset initializer.
    // ========================================================================
    /// <summary>
    /// Reset initializer (run once after the outer field is generated): seeds each
    /// particle index deterministically inside the cage below the sampled outer
    /// surface. Kernel: <c>Init</c>; uniforms: <c>particleCount</c>, <c>boxMin</c>,
    /// <c>boxSize</c>, <c>outerRes</c>, <c>outerOriginX</c>, <c>outerOriginZ</c>,
    /// <c>outerExtentM</c>, <c>stepSeed</c>, <c>boundaryVel</c>, <c>particleRadius</c>;
    /// SRV: <c>outerField</c>; UAV: <c>particlesOut</c>.
    /// Centres are placed uniformly in y over
    /// [boxMin.y+0.02, max(boxMin.y+0.02, surfaceY - particleRadius - 0.02)].
    /// </summary>
    [Shader]
    public struct OceanFluidInitParticlesShader
    {
        public int particleCount;
        public float3 boxMin;
        public float3 boxSize;
        public int outerRes;
        public float outerOriginX;
        public float outerOriginZ;
        public float outerExtentM;
        public int stepSeed;
        public float3 boundaryVel;
        public float particleRadius;

        [ShaderResource] public StructuredBuffer<float4> outerField;
        [ShaderResource] public RWStructuredBuffer<OceanFluidParticle> particlesOut;

        /// <summary>Clearance between initial particle centres and the cage floor (metres).</summary>
        private const float InitFloorMarginM = 0.02f;

        /// <summary>Additional clearance below the sampled outer surface after subtracting particleRadius.</summary>
        private const float InitSurfaceMarginM = 0.02f;

        /// <summary>Low-bias 32-bit integer hash (well distributed over particle index and seed).</summary>
        private static uint HashUint(uint x)
        {
            x ^= x >> 16;
            x *= 0x7feb352du;
            x ^= x >> 15;
            x *= 0x846ca68bu;
            x ^= x >> 16;
            return x;
        }

        /// <summary>Maps the top 24 hash bits to [0, 1).</summary>
        private static float HashToUnit(uint h)
        {
            return (float)(h & 0x00FFFFFFu) * (1f / 16777216f);
        }

        /// <summary>Bilinear sample of outerField.x (world surface Y) at cage XZ.</summary>
        private float SampleOuterSurfaceY(float x, float z)
        {
            int res = math.max(outerRes, 1);
            float invExtent = 1f / math.max(outerExtentM, 1e-4f);
            float gx = (x - outerOriginX) * invExtent * (float)res - 0.5f;
            float gz = (z - outerOriginZ) * invExtent * (float)res - 0.5f;
            int ix = (int)math.floor(gx);
            int iz = (int)math.floor(gz);
            float tx = gx - (float)ix;
            float tz = gz - (float)iz;
            int x0 = math.clamp(ix, 0, res - 1);
            int x1 = math.clamp(ix + 1, 0, res - 1);
            int z0 = math.clamp(iz, 0, res - 1);
            int z1 = math.clamp(iz + 1, 0, res - 1);
            float y00 = outerField[z0 * res + x0].x;
            float y10 = outerField[z0 * res + x1].x;
            float y01 = outerField[z1 * res + x0].x;
            float y11 = outerField[z1 * res + x1].x;
            return math.lerp(math.lerp(y00, y10, tx), math.lerp(y01, y11, tx), tz);
        }

        [Kernel(64, 1, 1)]
        public void Init(uint3 id)
        {
            int index = (int)id.x;
            if (index >= particleCount) return;

            uint h = (uint)index * 0x9E3779B1u + (uint)stepSeed * 0x85EBCA77u + 0xC2B2AE3Du;
            h = HashUint(h);
            float rx = HashToUnit(h);
            h = HashUint(h + 0x9E3779B9u);
            float rz = HashToUnit(h);
            h = HashUint(h + 0x9E3779B9u);
            float ry = HashToUnit(h);

            float x = boxMin.x + rx * boxSize.x;
            float z = boxMin.z + rz * boxSize.z;
            float surfaceY = SampleOuterSurfaceY(x, z);
            // Keep sphere centres low enough that the rendered union-of-spheres top
            // (centre + particleRadius) sits just below the sampled outer sea surface.
            float bottomY = boxMin.y + InitFloorMarginM;
            float topY = math.max(bottomY, surfaceY - particleRadius - InitSurfaceMarginM);
            float y = math.lerp(bottomY, topY, ry);

            OceanFluidParticle p;
            p.pos = new float4(x, y, z, 0f);
            p.vel = new float4(boundaryVel.x, boundaryVel.y, boundaryVel.z, 0f);
            p.c0 = new float4(0f, 0f, 0f, 0f);
            p.c1 = new float4(0f, 0f, 0f, 0f);
            p.c2 = new float4(0f, 0f, 0f, 0f);
            particlesOut[index] = p;
        }
    }

    // ========================================================================
    // OceanFluidClearShader - zero the seven fixed-point accumulators.
    // ========================================================================
    /// <summary>
    /// Clears every fixed-point accumulator. Kernel: <c>Clear</c>; uniform:
    /// <c>gridN</c>; UAVs (u0..u6): <c>massAccum</c>, <c>uNum</c>, <c>uDen</c>,
    /// <c>vNum</c>, <c>vDen</c>, <c>wNum</c>, <c>wDen</c>.
    /// Dispatched over all N*N*(N+1) face slots; massAccum exists only for the
    /// first N^3 indices.
    /// </summary>
    [Shader]
    public struct OceanFluidClearShader
    {
        public int gridN;

        [ShaderResource] public RWStructuredBuffer<int> massAccum;
        [ShaderResource] public RWStructuredBuffer<int> uNum;
        [ShaderResource] public RWStructuredBuffer<int> uDen;
        [ShaderResource] public RWStructuredBuffer<int> vNum;
        [ShaderResource] public RWStructuredBuffer<int> vDen;
        [ShaderResource] public RWStructuredBuffer<int> wNum;
        [ShaderResource] public RWStructuredBuffer<int> wDen;

        [Kernel(64, 1, 1)]
        public void Clear(uint3 id)
        {
            int index = (int)id.x;
            int cellCount = gridN * gridN * gridN;
            int faceCount = gridN * gridN * (gridN + 1);
            if (index >= faceCount) return;

            if (index < cellCount) massAccum[index] = 0;
            uNum[index] = 0;
            uDen[index] = 0;
            vNum[index] = 0;
            vDen[index] = 0;
            wNum[index] = 0;
            wDen[index] = 0;
        }
    }

    // ========================================================================
    // OceanFluidP2GShader - particle -> grid (mass to cells, affine velocity to faces).
    // ========================================================================
    /// <summary>
    /// Particle-to-grid transfer. Kernel: <c>P2G</c>; SRV: <c>particlesIn</c>
    /// (t0); UAVs (u0..u6): <c>massAccum</c>, <c>uNum</c>, <c>uDen</c>, <c>vNum</c>,
    /// <c>vDen</c>, <c>wNum</c>, <c>wDen</c>. Trilinear mass to the eight cell
    /// nodes (outside nodes skipped); u/v/w face weight and APIC affine face
    /// velocity <c>v + C*(x_face - p)</c> accumulated in Q16.16 via Atomics.Add.
    /// </summary>
    [Shader]
    public struct OceanFluidP2GShader
    {
        public int gridN;
        public float gridDx;
        public float3 boxMin;
        public float fixedScale;
        public int particleCount;
        public float maxParticleSpeed;

        [ShaderResource] public StructuredBuffer<OceanFluidParticle> particlesIn;
        [ShaderResource] public RWStructuredBuffer<int> massAccum;
        [ShaderResource] public RWStructuredBuffer<int> uNum;
        [ShaderResource] public RWStructuredBuffer<int> uDen;
        [ShaderResource] public RWStructuredBuffer<int> vNum;
        [ShaderResource] public RWStructuredBuffer<int> vDen;
        [ShaderResource] public RWStructuredBuffer<int> wNum;
        [ShaderResource] public RWStructuredBuffer<int> wDen;

        /// <summary>Fixed-point weight contribution: weight in [0,1] (mass or face denominator).</summary>
        private int FixedWeight(float weight)
        {
            float scale = math.max(fixedScale, 1f);
            return (int)math.round(math.clamp(weight, 0f, 1f) * scale);
        }

        /// <summary>Fixed-point clamped momentum contribution (weight * velocity, m/s).</summary>
        private int FixedVelocityContribution(float value)
        {
            float scale = math.max(fixedScale, 1f);
            float limit = math.max(maxParticleSpeed, 0.01f);
            return (int)math.round(math.clamp(value, -limit, limit) * scale);
        }

        /// <summary>Scatter one particle's u-component to the 2x2x2 u faces around it.</summary>
        private void ScatterUFaces(float3 pos, float3 vel, float3 cRow, float3 grid)
        {
            float gx = grid.x;
            float gy = grid.y - 0.5f;
            float gz = grid.z - 0.5f;
            int i0 = (int)math.floor(gx);
            int j0 = (int)math.floor(gy);
            int k0 = (int)math.floor(gz);
            float tx = gx - (float)i0;
            float ty = gy - (float)j0;
            float tz = gz - (float)k0;
            for (int corner = 0; corner < 8; corner++)
            {
                int sx = corner & 1;
                int sy = (corner >> 1) & 1;
                int sz = (corner >> 2) & 1;
                int i = i0 + sx;
                int j = j0 + sy;
                int k = k0 + sz;
                if (i < 0 || i > gridN || j < 0 || j >= gridN || k < 0 || k >= gridN) continue;
                float wx = sx == 0 ? 1f - tx : tx;
                float wy = sy == 0 ? 1f - ty : ty;
                float wz = sz == 0 ? 1f - tz : tz;
                float weight = wx * wy * wz;
                if (weight <= 0f) continue;
                int den = FixedWeight(weight);
                if (den <= 0) continue;
                float3 facePos = boxMin + new float3((float)i * gridDx,
                    ((float)j + 0.5f) * gridDx, ((float)k + 0.5f) * gridDx);
                float faceVel = vel.x + math.dot(cRow, facePos - pos);
                int faceIndex = i + (gridN + 1) * (j + gridN * k);
                Atomics.Add(uDen, faceIndex, den);
                Atomics.Add(uNum, faceIndex, FixedVelocityContribution(weight * faceVel));
            }
        }

        /// <summary>Scatter one particle's v-component to the 2x2x2 v faces around it.</summary>
        private void ScatterVFaces(float3 pos, float3 vel, float3 cRow, float3 grid)
        {
            float gx = grid.x - 0.5f;
            float gy = grid.y;
            float gz = grid.z - 0.5f;
            int i0 = (int)math.floor(gx);
            int j0 = (int)math.floor(gy);
            int k0 = (int)math.floor(gz);
            float tx = gx - (float)i0;
            float ty = gy - (float)j0;
            float tz = gz - (float)k0;
            for (int corner = 0; corner < 8; corner++)
            {
                int sx = corner & 1;
                int sy = (corner >> 1) & 1;
                int sz = (corner >> 2) & 1;
                int i = i0 + sx;
                int j = j0 + sy;
                int k = k0 + sz;
                if (i < 0 || i >= gridN || j < 0 || j > gridN || k < 0 || k >= gridN) continue;
                float wx = sx == 0 ? 1f - tx : tx;
                float wy = sy == 0 ? 1f - ty : ty;
                float wz = sz == 0 ? 1f - tz : tz;
                float weight = wx * wy * wz;
                if (weight <= 0f) continue;
                int den = FixedWeight(weight);
                if (den <= 0) continue;
                float3 facePos = boxMin + new float3(((float)i + 0.5f) * gridDx,
                    (float)j * gridDx, ((float)k + 0.5f) * gridDx);
                float faceVel = vel.y + math.dot(cRow, facePos - pos);
                int faceIndex = i + gridN * (j + (gridN + 1) * k);
                Atomics.Add(vDen, faceIndex, den);
                Atomics.Add(vNum, faceIndex, FixedVelocityContribution(weight * faceVel));
            }
        }

        /// <summary>Scatter one particle's w-component to the 2x2x2 w faces around it.</summary>
        private void ScatterWFaces(float3 pos, float3 vel, float3 cRow, float3 grid)
        {
            float gx = grid.x - 0.5f;
            float gy = grid.y - 0.5f;
            float gz = grid.z;
            int i0 = (int)math.floor(gx);
            int j0 = (int)math.floor(gy);
            int k0 = (int)math.floor(gz);
            float tx = gx - (float)i0;
            float ty = gy - (float)j0;
            float tz = gz - (float)k0;
            for (int corner = 0; corner < 8; corner++)
            {
                int sx = corner & 1;
                int sy = (corner >> 1) & 1;
                int sz = (corner >> 2) & 1;
                int i = i0 + sx;
                int j = j0 + sy;
                int k = k0 + sz;
                if (i < 0 || i >= gridN || j < 0 || j >= gridN || k < 0 || k > gridN) continue;
                float wx = sx == 0 ? 1f - tx : tx;
                float wy = sy == 0 ? 1f - ty : ty;
                float wz = sz == 0 ? 1f - tz : tz;
                float weight = wx * wy * wz;
                if (weight <= 0f) continue;
                int den = FixedWeight(weight);
                if (den <= 0) continue;
                float3 facePos = boxMin + new float3(((float)i + 0.5f) * gridDx,
                    ((float)j + 0.5f) * gridDx, (float)k * gridDx);
                float faceVel = vel.z + math.dot(cRow, facePos - pos);
                int faceIndex = i + gridN * (j + gridN * k);
                Atomics.Add(wDen, faceIndex, den);
                Atomics.Add(wNum, faceIndex, FixedVelocityContribution(weight * faceVel));
            }
        }

        [Kernel(64, 1, 1)]
        public void P2G(uint3 id)
        {
            int index = (int)id.x;
            if (index >= particleCount) return;

            OceanFluidParticle particle = particlesIn[index];
            float3 pos = particle.pos.xyz;
            float3 vel = particle.vel.xyz;
            float3 c0 = particle.c0.xyz;
            float3 c1 = particle.c1.xyz;
            float3 c2 = particle.c2.xyz;
            float3 grid = (pos - boxMin) / math.max(gridDx, 1e-6f);

            // Mass -> 8 cell nodes (cell centres sit at node + 0.5 in grid units).
            float3 nodeCoord = grid - new float3(0.5f, 0.5f, 0.5f);
            int nx = (int)math.floor(nodeCoord.x);
            int ny = (int)math.floor(nodeCoord.y);
            int nz = (int)math.floor(nodeCoord.z);
            float fx = nodeCoord.x - (float)nx;
            float fy = nodeCoord.y - (float)ny;
            float fz = nodeCoord.z - (float)nz;
            for (int corner = 0; corner < 8; corner++)
            {
                int sx = corner & 1;
                int sy = (corner >> 1) & 1;
                int sz = (corner >> 2) & 1;
                int ci = nx + sx;
                int cj = ny + sy;
                int ck = nz + sz;
                if (ci < 0 || ci >= gridN || cj < 0 || cj >= gridN || ck < 0 || ck >= gridN) continue;
                float wx = sx == 0 ? 1f - fx : fx;
                float wy = sy == 0 ? 1f - fy : fy;
                float wz = sz == 0 ? 1f - fz : fz;
                float weight = wx * wy * wz;
                if (weight <= 0f) continue;
                int cellIndex = ci + gridN * (cj + gridN * ck);
                Atomics.Add(massAccum, cellIndex, FixedWeight(weight));
            }

            ScatterUFaces(pos, vel, c0, grid);
            ScatterVFaces(pos, vel, c1, grid);
            ScatterWFaces(pos, vel, c2, grid);
        }
    }

    // ========================================================================
    // OceanFluidAnalyzeShader - air / fluid / solid classification.
    // ========================================================================
    /// <summary>
    /// Cell classification. Kernel: <c>Analyze</c>; SRV: <c>massAccum</c> (t0);
    /// UAV: <c>cellType</c> (u0). Solid = centre inside the analytic hull
    /// ellipsoid (when hullEnabled != 0); fluid = not solid and mass (particles)
    /// &gt; fluidMassThreshold * restParticlesPerCell; otherwise air.
    /// </summary>
    [Shader]
    public struct OceanFluidAnalyzeShader
    {
        public int gridN;
        public float gridDx;
        public float3 boxMin;
        public float fixedScale;
        public float restParticlesPerCell;
        public float fluidMassThreshold;
        public int hullEnabled;
        public float3 hullCenter;
        public float3 hullRadii;
        public float3 hullAxisX;
        public float3 hullAxisY;
        public float3 hullAxisZ;

        [ShaderResource] public StructuredBuffer<int> massAccum;
        [ShaderResource] public RWStructuredBuffer<int> cellType;

        /// <summary>True when the point lies inside the analytic hull ellipsoid.</summary>
        private bool InsideHull(float3 pos)
        {
            float3 d = pos - hullCenter;
            float3 local = new float3(math.dot(d, hullAxisX), math.dot(d, hullAxisY), math.dot(d, hullAxisZ));
            float3 radii = new float3(math.max(hullRadii.x, 1e-4f), math.max(hullRadii.y, 1e-4f),
                math.max(hullRadii.z, 1e-4f));
            float3 q = local / radii;
            return math.dot(q, q) <= 1f;
        }

        [Kernel(64, 1, 1)]
        public void Analyze(uint3 id)
        {
            int index = (int)id.x;
            int cellCount = gridN * gridN * gridN;
            if (index >= cellCount) return;

            int i = index % gridN;
            int rest = index / gridN;
            int j = rest % gridN;
            int k = rest / gridN;
            float3 pos = boxMin + new float3(((float)i + 0.5f) * gridDx,
                ((float)j + 0.5f) * gridDx, ((float)k + 0.5f) * gridDx);

            int type = 0;
            if (hullEnabled != 0 && InsideHull(pos))
            {
                type = 2;
            }
            else
            {
                int fixedMass = massAccum[index];
                float mass = 0f;
                if (fixedMass > 0)
                    mass = (float)fixedMass / math.max(fixedScale, 1f);
                float threshold = fluidMassThreshold * restParticlesPerCell;
                if (mass > threshold) type = 1;
            }
            cellType[index] = type;
        }
    }

    // ========================================================================
    // OceanFluidDivergenceShader - raw MAC divergence / pressure RHS.
    // ========================================================================
    /// <summary>
    /// Pressure RHS. Kernel: <c>Divergence</c>; SRVs (t0..t7): <c>massAccum</c>,
    /// <c>uNum</c>, <c>uDen</c>, <c>vNum</c>, <c>vDen</c>, <c>wNum</c>, <c>wDen</c>,
    /// <c>cellType</c>; UAV: <c>rhs</c> (u0).
    /// For a fluid cell with a non-zero non-solid neighbour count:
    /// rhs = -(uR-uL + vU-vD + wB-wF) * dx / dt, where raw interior faces are
    /// num/den (v includes -gravity*dt), boundary faces use boundaryVel and
    /// solid-adjacent faces use hullVelocity. Air, solid and isolated fluid
    /// cells (diag == 0, treated as air) get RHS 0 (identity row).
    /// </summary>
    [Shader]
    public struct OceanFluidDivergenceShader
    {
        public int gridN;
        public float gridDx;
        public float dt;
        public float gravity;
        public float3 boundaryVel;
        public float3 hullVelocity;

        [ShaderResource] public StructuredBuffer<int> massAccum;
        [ShaderResource] public StructuredBuffer<int> uNum;
        [ShaderResource] public StructuredBuffer<int> uDen;
        [ShaderResource] public StructuredBuffer<int> vNum;
        [ShaderResource] public StructuredBuffer<int> vDen;
        [ShaderResource] public StructuredBuffer<int> wNum;
        [ShaderResource] public StructuredBuffer<int> wDen;
        [ShaderResource] public StructuredBuffer<int> cellType;
        [ShaderResource] public RWStructuredBuffer<float> rhs;

        private int Cell(int i, int j, int k)
        {
            return i + gridN * (j + gridN * k);
        }

        private float RawU(int i, int j, int k)
        {
            int faceIndex = i + (gridN + 1) * (j + gridN * k);
            int den = uDen[faceIndex];
            if (den <= 0) return 0f;
            return (float)uNum[faceIndex] / (float)den;
        }

        private float RawV(int i, int j, int k)
        {
            int faceIndex = i + gridN * (j + (gridN + 1) * k);
            int den = vDen[faceIndex];
            if (den <= 0) return 0f;
            return (float)vNum[faceIndex] / (float)den;
        }

        private float RawW(int i, int j, int k)
        {
            int faceIndex = i + gridN * (j + gridN * k);
            int den = wDen[faceIndex];
            if (den <= 0) return 0f;
            return (float)wNum[faceIndex] / (float)den;
        }

        [Kernel(64, 1, 1)]
        public void Divergence(uint3 id)
        {
            int index = (int)id.x;
            int cellCount = gridN * gridN * gridN;
            if (index >= cellCount) return;

            if (cellType[index] != 1)
            {
                rhs[index] = 0f;
                return;
            }

            int i = index % gridN;
            int rest = index / gridN;
            int j = rest % gridN;
            int k = rest / gridN;

            // Fluid-cell diagonal: in-domain neighbours that are not solid.
            int diag = 0;
            if (i > 0 && cellType[Cell(i - 1, j, k)] != 2) diag++;
            if (i < gridN - 1 && cellType[Cell(i + 1, j, k)] != 2) diag++;
            if (j > 0 && cellType[Cell(i, j - 1, k)] != 2) diag++;
            if (j < gridN - 1 && cellType[Cell(i, j + 1, k)] != 2) diag++;
            if (k > 0 && cellType[Cell(i, j, k - 1)] != 2) diag++;
            if (k < gridN - 1 && cellType[Cell(i, j, k + 1)] != 2) diag++;
            if (diag == 0)
            {
                // Treated as air: identity row, p = 0.
                rhs[index] = 0f;
                return;
            }

            float uL;
            if (i == 0) uL = boundaryVel.x;
            else if (cellType[Cell(i - 1, j, k)] == 2) uL = hullVelocity.x;
            else uL = RawU(i, j, k);

            float uR;
            if (i == gridN - 1) uR = boundaryVel.x;
            else if (cellType[Cell(i + 1, j, k)] == 2) uR = hullVelocity.x;
            else uR = RawU(i + 1, j, k);

            float vD;
            if (j == 0) vD = boundaryVel.y;
            else if (cellType[Cell(i, j - 1, k)] == 2) vD = hullVelocity.y;
            else vD = RawV(i, j, k) - gravity * dt;

            float vU;
            if (j == gridN - 1) vU = boundaryVel.y;
            else if (cellType[Cell(i, j + 1, k)] == 2) vU = hullVelocity.y;
            else vU = RawV(i, j + 1, k) - gravity * dt;

            float wF;
            if (k == 0) wF = boundaryVel.z;
            else if (cellType[Cell(i, j, k - 1)] == 2) wF = hullVelocity.z;
            else wF = RawW(i, j, k);

            float wB;
            if (k == gridN - 1) wB = boundaryVel.z;
            else if (cellType[Cell(i, j, k + 1)] == 2) wB = hullVelocity.z;
            else wB = RawW(i, j, k + 1);

            float divergence = (uR - uL) + (vU - vD) + (wB - wF);
            float value = -divergence * gridDx / math.max(dt, 1e-6f);
            if (!(math.abs(value) < 1e30f)) value = 0f;
            rhs[index] = value;
        }
    }

    // ========================================================================
    // OceanFluidProjectShader - pressure-gradient projection of MAC faces.
    // ========================================================================
    /// <summary>
    /// Projects the MAC face velocities. Kernels: <c>ProjectU</c>, <c>ProjectV</c>,
    /// <c>ProjectW</c>; SRVs (t0..t8): <c>massAccum</c>, <c>uNum</c>, <c>uDen</c>,
    /// <c>vNum</c>, <c>vDen</c>, <c>wNum</c>, <c>wDen</c>, <c>cellType</c>,
    /// <c>pressure</c>; UAVs (u0..u2): <c>uVel</c>, <c>vVel</c>, <c>wVel</c>.
    /// Boundary faces = boundaryVel; solid-adjacent faces = hullVelocity; air-air
    /// faces keep the raw accumulator velocity; a face with at least one fluid side
    /// gets raw - (dt/dx)*(p_plus - p_minus) with p_air = 0.
    /// </summary>
    [Shader]
    public struct OceanFluidProjectShader
    {
        public int gridN;
        public float gridDx;
        public float dt;
        public float gravity;
        public float3 boundaryVel;
        public float3 hullVelocity;

        [ShaderResource] public StructuredBuffer<int> massAccum;
        [ShaderResource] public StructuredBuffer<int> uNum;
        [ShaderResource] public StructuredBuffer<int> uDen;
        [ShaderResource] public StructuredBuffer<int> vNum;
        [ShaderResource] public StructuredBuffer<int> vDen;
        [ShaderResource] public StructuredBuffer<int> wNum;
        [ShaderResource] public StructuredBuffer<int> wDen;
        [ShaderResource] public StructuredBuffer<int> cellType;
        [ShaderResource] public StructuredBuffer<float> pressure;
        [ShaderResource] public RWStructuredBuffer<float> uVel;
        [ShaderResource] public RWStructuredBuffer<float> vVel;
        [ShaderResource] public RWStructuredBuffer<float> wVel;

        private int Cell(int i, int j, int k)
        {
            return i + gridN * (j + gridN * k);
        }

        private float RawU(int i, int j, int k)
        {
            int faceIndex = i + (gridN + 1) * (j + gridN * k);
            int den = uDen[faceIndex];
            if (den <= 0) return 0f;
            return (float)uNum[faceIndex] / (float)den;
        }

        private float RawV(int i, int j, int k)
        {
            int faceIndex = i + gridN * (j + (gridN + 1) * k);
            int den = vDen[faceIndex];
            if (den <= 0) return 0f;
            return (float)vNum[faceIndex] / (float)den;
        }

        private float RawW(int i, int j, int k)
        {
            int faceIndex = i + gridN * (j + gridN * k);
            int den = wDen[faceIndex];
            if (den <= 0) return 0f;
            return (float)wNum[faceIndex] / (float)den;
        }

        [Kernel(64, 1, 1)]
        public void ProjectU(uint3 id)
        {
            int index = (int)id.x;
            int faceCount = (gridN + 1) * gridN * gridN;
            if (index >= faceCount) return;

            int i = index % (gridN + 1);
            int rest = index / (gridN + 1);
            int j = rest % gridN;
            int k = rest / gridN;

            float value;
            if (i == 0 || i == gridN)
            {
                value = boundaryVel.x;
            }
            else
            {
                int cellL = Cell(i - 1, j, k);
                int cellR = Cell(i, j, k);
                int typeL = cellType[cellL];
                int typeR = cellType[cellR];
                if (typeL == 2 || typeR == 2)
                {
                    value = hullVelocity.x;
                }
                else
                {
                    float raw = RawU(i, j, k);
                    if (typeL != 1 && typeR != 1)
                    {
                        value = raw;
                    }
                    else
                    {
                        float pL = typeL == 1 ? pressure[cellL] : 0f;
                        float pR = typeR == 1 ? pressure[cellR] : 0f;
                        value = raw - (dt / math.max(gridDx, 1e-6f)) * (pR - pL);
                    }
                }
            }
            if (!(math.abs(value) < 1e30f)) value = 0f;
            uVel[index] = value;
        }

        [Kernel(64, 1, 1)]
        public void ProjectV(uint3 id)
        {
            int index = (int)id.x;
            int faceCount = gridN * (gridN + 1) * gridN;
            if (index >= faceCount) return;

            int i = index % gridN;
            int rest = index / gridN;
            int j = rest % (gridN + 1);
            int k = rest / (gridN + 1);

            float value;
            if (j == 0 || j == gridN)
            {
                value = boundaryVel.y;
            }
            else
            {
                int cellD = Cell(i, j - 1, k);
                int cellU = Cell(i, j, k);
                int typeD = cellType[cellD];
                int typeU = cellType[cellU];
                if (typeD == 2 || typeU == 2)
                {
                    value = hullVelocity.y;
                }
                else
                {
                    float raw = RawV(i, j, k) - gravity * dt;
                    if (typeD != 1 && typeU != 1)
                    {
                        value = raw;
                    }
                    else
                    {
                        float pD = typeD == 1 ? pressure[cellD] : 0f;
                        float pU = typeU == 1 ? pressure[cellU] : 0f;
                        value = raw - (dt / math.max(gridDx, 1e-6f)) * (pU - pD);
                    }
                }
            }
            if (!(math.abs(value) < 1e30f)) value = 0f;
            vVel[index] = value;
        }

        [Kernel(64, 1, 1)]
        public void ProjectW(uint3 id)
        {
            int index = (int)id.x;
            int faceCount = gridN * gridN * (gridN + 1);
            if (index >= faceCount) return;

            int i = index % gridN;
            int rest = index / gridN;
            int j = rest % gridN;
            int k = rest / gridN;

            float value;
            if (k == 0 || k == gridN)
            {
                value = boundaryVel.z;
            }
            else
            {
                int cellF = Cell(i, j, k - 1);
                int cellB = Cell(i, j, k);
                int typeF = cellType[cellF];
                int typeB = cellType[cellB];
                if (typeF == 2 || typeB == 2)
                {
                    value = hullVelocity.z;
                }
                else
                {
                    float raw = RawW(i, j, k);
                    if (typeF != 1 && typeB != 1)
                    {
                        value = raw;
                    }
                    else
                    {
                        float pF = typeF == 1 ? pressure[cellF] : 0f;
                        float pB = typeB == 1 ? pressure[cellB] : 0f;
                        value = raw - (dt / math.max(gridDx, 1e-6f)) * (pB - pF);
                    }
                }
            }
            if (!(math.abs(value) < 1e30f)) value = 0f;
            wVel[index] = value;
        }
    }

    // ========================================================================
    // OceanFluidParticleUpdateShader - G2P (APIC C + FLIP/PIC), advect, collide, respawn.
    // ========================================================================
    /// <summary>
    /// Grid-to-particle update. Kernel: <c>ParticleUpdate</c>; SRVs (t0..t12):
    /// <c>particlesIn</c>, <c>uVel</c>, <c>vVel</c>, <c>wVel</c>, <c>massAccum</c>,
    /// <c>uNum</c>, <c>uDen</c>, <c>vNum</c>, <c>vDen</c>, <c>wNum</c>, <c>wDen</c>,
    /// <c>cellType</c>, <c>outerField</c>; UAV: <c>particlesOut</c> (u0).
    /// Samples new projected face velocities and old raw accumulator velocities at
    /// the particle, blends PIC/FLIP, rebuilds APIC C from cell-centre velocities
    /// (average of each cell's 6 faces, 8 trilinear cells), clamps speed, advects,
    /// resolves the analytic hull ellipsoid in two relaxation passes, and
    /// deterministically respawns particles in the buffer band or outside the box
    /// from the bilinearly sampled outer surface. Side respawn places y uniformly in
    /// [boxMin.y, max(boxMin.y, surfaceY - particleRadius - 0.01)]; the bottom band
    /// is unchanged.
    /// </summary>
    [Shader]
    public struct OceanFluidParticleUpdateShader
    {
        public int gridN;
        public float gridDx;
        public float3 boxMin;
        public float3 boxSize;
        public int particleCount;
        public float dt;
        public float gravity;
        public float3 boundaryVel;
        public float flipRatio;
        public float maxParticleSpeed;
        public float particleRadius;
        public int stepSeed;
        public int hullEnabled;
        public float3 hullCenter;
        public float3 hullRadii;
        public float3 hullAxisX;
        public float3 hullAxisY;
        public float3 hullAxisZ;
        public float3 hullVelocity;
        public int outerRes;
        public float outerOriginX;
        public float outerOriginZ;
        public float outerExtentM;

        [ShaderResource] public StructuredBuffer<OceanFluidParticle> particlesIn;
        [ShaderResource] public StructuredBuffer<float> uVel;
        [ShaderResource] public StructuredBuffer<float> vVel;
        [ShaderResource] public StructuredBuffer<float> wVel;
        [ShaderResource] public StructuredBuffer<int> massAccum;
        [ShaderResource] public StructuredBuffer<int> uNum;
        [ShaderResource] public StructuredBuffer<int> uDen;
        [ShaderResource] public StructuredBuffer<int> vNum;
        [ShaderResource] public StructuredBuffer<int> vDen;
        [ShaderResource] public StructuredBuffer<int> wNum;
        [ShaderResource] public StructuredBuffer<int> wDen;
        [ShaderResource] public StructuredBuffer<int> cellType;
        [ShaderResource] public StructuredBuffer<float4> outerField;
        [ShaderResource] public RWStructuredBuffer<OceanFluidParticle> particlesOut;

        /// <summary>Buffer band thickness in FLIP cells (mirrors OceanFluidConstants.BufferBandCells).</summary>
        private const float BufferBandCells = 2f;

        /// <summary>Tangential relative velocity retained on each hull contact (light friction).</summary>
        private const float HullFriction = 0.9f;

        private static bool IsFinite(float value)
        {
            return math.abs(value) < 1e30f;
        }

        private static uint HashUint(uint x)
        {
            x ^= x >> 16;
            x *= 0x7feb352du;
            x ^= x >> 15;
            x *= 0x846ca68bu;
            x ^= x >> 16;
            return x;
        }

        private static float HashToUnit(uint h)
        {
            return (float)(h & 0x00FFFFFFu) * (1f / 16777216f);
        }

        /// <summary>Bilinear outerField.x (world surface Y) at world XZ.</summary>
        private float SampleOuterSurfaceY(float x, float z)
        {
            int res = math.max(outerRes, 1);
            float invExtent = 1f / math.max(outerExtentM, 1e-4f);
            float gx = (x - outerOriginX) * invExtent * (float)res - 0.5f;
            float gz = (z - outerOriginZ) * invExtent * (float)res - 0.5f;
            int ix = (int)math.floor(gx);
            int iz = (int)math.floor(gz);
            float tx = gx - (float)ix;
            float tz = gz - (float)iz;
            int x0 = math.clamp(ix, 0, res - 1);
            int x1 = math.clamp(ix + 1, 0, res - 1);
            int z0 = math.clamp(iz, 0, res - 1);
            int z1 = math.clamp(iz + 1, 0, res - 1);
            float y00 = outerField[z0 * res + x0].x;
            float y10 = outerField[z0 * res + x1].x;
            float y01 = outerField[z1 * res + x0].x;
            float y11 = outerField[z1 * res + x1].x;
            return math.lerp(math.lerp(y00, y10, tx), math.lerp(y01, y11, tx), tz);
        }

        // ---- new projected face velocity sampling (component trilinear) ---------

        private float SampleUNew(float3 pos)
        {
            float3 g = (pos - boxMin) / math.max(gridDx, 1e-6f);
            float gx = g.x;
            float gy = g.y - 0.5f;
            float gz = g.z - 0.5f;
            int i0 = (int)math.floor(gx);
            int j0 = (int)math.floor(gy);
            int k0 = (int)math.floor(gz);
            float tx = gx - (float)i0;
            float ty = gy - (float)j0;
            float tz = gz - (float)k0;
            float sum = 0f;
            for (int corner = 0; corner < 8; corner++)
            {
                int sx = corner & 1;
                int sy = (corner >> 1) & 1;
                int sz = (corner >> 2) & 1;
                int i = math.clamp(i0 + sx, 0, gridN);
                int j = math.clamp(j0 + sy, 0, gridN - 1);
                int k = math.clamp(k0 + sz, 0, gridN - 1);
                float wx = sx == 0 ? 1f - tx : tx;
                float wy = sy == 0 ? 1f - ty : ty;
                float wz = sz == 0 ? 1f - tz : tz;
                int faceIndex = i + (gridN + 1) * (j + gridN * k);
                sum += wx * wy * wz * uVel[faceIndex];
            }
            return sum;
        }

        private float SampleVNew(float3 pos)
        {
            float3 g = (pos - boxMin) / math.max(gridDx, 1e-6f);
            float gx = g.x - 0.5f;
            float gy = g.y;
            float gz = g.z - 0.5f;
            int i0 = (int)math.floor(gx);
            int j0 = (int)math.floor(gy);
            int k0 = (int)math.floor(gz);
            float tx = gx - (float)i0;
            float ty = gy - (float)j0;
            float tz = gz - (float)k0;
            float sum = 0f;
            for (int corner = 0; corner < 8; corner++)
            {
                int sx = corner & 1;
                int sy = (corner >> 1) & 1;
                int sz = (corner >> 2) & 1;
                int i = math.clamp(i0 + sx, 0, gridN - 1);
                int j = math.clamp(j0 + sy, 0, gridN);
                int k = math.clamp(k0 + sz, 0, gridN - 1);
                float wx = sx == 0 ? 1f - tx : tx;
                float wy = sy == 0 ? 1f - ty : ty;
                float wz = sz == 0 ? 1f - tz : tz;
                int faceIndex = i + gridN * (j + (gridN + 1) * k);
                sum += wx * wy * wz * vVel[faceIndex];
            }
            return sum;
        }

        private float SampleWNew(float3 pos)
        {
            float3 g = (pos - boxMin) / math.max(gridDx, 1e-6f);
            float gx = g.x - 0.5f;
            float gy = g.y - 0.5f;
            float gz = g.z;
            int i0 = (int)math.floor(gx);
            int j0 = (int)math.floor(gy);
            int k0 = (int)math.floor(gz);
            float tx = gx - (float)i0;
            float ty = gy - (float)j0;
            float tz = gz - (float)k0;
            float sum = 0f;
            for (int corner = 0; corner < 8; corner++)
            {
                int sx = corner & 1;
                int sy = (corner >> 1) & 1;
                int sz = (corner >> 2) & 1;
                int i = math.clamp(i0 + sx, 0, gridN - 1);
                int j = math.clamp(j0 + sy, 0, gridN - 1);
                int k = math.clamp(k0 + sz, 0, gridN);
                float wx = sx == 0 ? 1f - tx : tx;
                float wy = sy == 0 ? 1f - ty : ty;
                float wz = sz == 0 ? 1f - tz : tz;
                int faceIndex = i + gridN * (j + gridN * k);
                sum += wx * wy * wz * wVel[faceIndex];
            }
            return sum;
        }

        // ---- old raw face velocity sampling from the fixed-point accumulators ----

        private float SampleUOld(float3 pos)
        {
            float3 g = (pos - boxMin) / math.max(gridDx, 1e-6f);
            float gx = g.x;
            float gy = g.y - 0.5f;
            float gz = g.z - 0.5f;
            int i0 = (int)math.floor(gx);
            int j0 = (int)math.floor(gy);
            int k0 = (int)math.floor(gz);
            float tx = gx - (float)i0;
            float ty = gy - (float)j0;
            float tz = gz - (float)k0;
            float sum = 0f;
            for (int corner = 0; corner < 8; corner++)
            {
                int sx = corner & 1;
                int sy = (corner >> 1) & 1;
                int sz = (corner >> 2) & 1;
                int i = math.clamp(i0 + sx, 0, gridN);
                int j = math.clamp(j0 + sy, 0, gridN - 1);
                int k = math.clamp(k0 + sz, 0, gridN - 1);
                float wx = sx == 0 ? 1f - tx : tx;
                float wy = sy == 0 ? 1f - ty : ty;
                float wz = sz == 0 ? 1f - tz : tz;
                int faceIndex = i + (gridN + 1) * (j + gridN * k);
                int den = uDen[faceIndex];
                float value = den > 0 ? (float)uNum[faceIndex] / (float)den : 0f;
                if (!IsFinite(value)) value = 0f;
                sum += wx * wy * wz * value;
            }
            return sum;
        }

        private float SampleVOld(float3 pos)
        {
            float3 g = (pos - boxMin) / math.max(gridDx, 1e-6f);
            float gx = g.x - 0.5f;
            float gy = g.y;
            float gz = g.z - 0.5f;
            int i0 = (int)math.floor(gx);
            int j0 = (int)math.floor(gy);
            int k0 = (int)math.floor(gz);
            float tx = gx - (float)i0;
            float ty = gy - (float)j0;
            float tz = gz - (float)k0;
            float sum = 0f;
            for (int corner = 0; corner < 8; corner++)
            {
                int sx = corner & 1;
                int sy = (corner >> 1) & 1;
                int sz = (corner >> 2) & 1;
                int i = math.clamp(i0 + sx, 0, gridN - 1);
                int j = math.clamp(j0 + sy, 0, gridN);
                int k = math.clamp(k0 + sz, 0, gridN - 1);
                float wx = sx == 0 ? 1f - tx : tx;
                float wy = sy == 0 ? 1f - ty : ty;
                float wz = sz == 0 ? 1f - tz : tz;
                int faceIndex = i + gridN * (j + (gridN + 1) * k);
                int den = vDen[faceIndex];
                float value = den > 0 ? (float)vNum[faceIndex] / (float)den : 0f;
                // The raw v field includes gravity: v = vNum/vDen - g*dt.
                value -= gravity * dt;
                if (!IsFinite(value)) value = 0f;
                sum += wx * wy * wz * value;
            }
            return sum;
        }

        private float SampleWOld(float3 pos)
        {
            float3 g = (pos - boxMin) / math.max(gridDx, 1e-6f);
            float gx = g.x - 0.5f;
            float gy = g.y - 0.5f;
            float gz = g.z;
            int i0 = (int)math.floor(gx);
            int j0 = (int)math.floor(gy);
            int k0 = (int)math.floor(gz);
            float tx = gx - (float)i0;
            float ty = gy - (float)j0;
            float tz = gz - (float)k0;
            float sum = 0f;
            for (int corner = 0; corner < 8; corner++)
            {
                int sx = corner & 1;
                int sy = (corner >> 1) & 1;
                int sz = (corner >> 2) & 1;
                int i = math.clamp(i0 + sx, 0, gridN - 1);
                int j = math.clamp(j0 + sy, 0, gridN - 1);
                int k = math.clamp(k0 + sz, 0, gridN);
                float wx = sx == 0 ? 1f - tx : tx;
                float wy = sy == 0 ? 1f - ty : ty;
                float wz = sz == 0 ? 1f - tz : tz;
                int faceIndex = i + gridN * (j + gridN * k);
                int den = wDen[faceIndex];
                float value = den > 0 ? (float)wNum[faceIndex] / (float)den : 0f;
                if (!IsFinite(value)) value = 0f;
                sum += wx * wy * wz * value;
            }
            return sum;
        }

        /// <summary>Cell-centre velocity: average of the cell's six projected MAC faces.</summary>
        private float3 CellVelocity(int i, int j, int k)
        {
            int uIndex = i + (gridN + 1) * (j + gridN * k);
            float uL = uVel[uIndex];
            float uR = uVel[uIndex + 1];
            int vIndex = i + gridN * (j + (gridN + 1) * k);
            float vD = vVel[vIndex];
            float vU = vVel[vIndex + gridN];
            int wIndex = i + gridN * (j + gridN * k);
            float wF = wVel[wIndex];
            float wB = wVel[wIndex + gridN * gridN];
            return new float3((uL + uR) * 0.5f, (vD + vU) * 0.5f, (wF + wB) * 0.5f);
        }

        /// <summary>
        /// Two relaxation passes against the analytic hull ellipsoid: project the
        /// position out along the ellipsoid gradient, then remove the inward relative
        /// normal velocity, add the hull normal velocity component and apply light
        /// friction to the tangential relative velocity. The velocity is resolved against
        /// the outward normal at the projected point, because a gradient-ray push lands on
        /// a slightly different surface point whose normal differs from the starting one.
        /// </summary>
        private void CollideHull(ref float3 pos, ref float3 vel)
        {
            if (hullEnabled == 0) return;
            // Particle centres collide with the hull; the rendered SDF sphere radius is a
            // visual/reconstruction radius, not a collision offset. Offsetting the centre
            // by particleRadius would empty the one-cell fluid layer next to the hull and
            // decouple the moving solid faces from the pressure solve.
            float3 radii = new float3(math.max(hullRadii.x, 1e-4f), math.max(hullRadii.y, 1e-4f),
                math.max(hullRadii.z, 1e-4f));
            for (int relax = 0; relax < 2; relax++)
            {
                float3 d = pos - hullCenter;
                float3 local = new float3(math.dot(d, hullAxisX), math.dot(d, hullAxisY), math.dot(d, hullAxisZ));
                float3 q = local / radii;
                float q2 = math.dot(q, q);
                if (q2 >= 1f) break;
                // Outward gradient of 0.5*(|q|^2 - 1) in world space.
                float3 g = hullAxisX * (local.x / (radii.x * radii.x)) +
                    hullAxisY * (local.y / (radii.y * radii.y)) +
                    hullAxisZ * (local.z / (radii.z * radii.z));
                float glen = math.length(g);
                float3 n = glen > 1e-6f ? g / glen : hullAxisY;
                // Move along n until the ellipsoid equation is satisfied again:
                // |q + t*aq|^2 = 1 with aq = A*n / radii; positive root.
                float3 aq = new float3(math.dot(n, hullAxisX) / radii.x,
                    math.dot(n, hullAxisY) / radii.y, math.dot(n, hullAxisZ) / radii.z);
                float a = math.dot(aq, aq);
                float b = math.dot(q, aq);
                float c = q2 - 1f;
                float disc = math.max(b * b - a * c, 0f);
                float t = (-b + math.sqrt(disc)) / math.max(a, 1e-12f);
                if (t > 0f) pos += n * t;

                // Resolve velocity against the surface normal at the projected point.
                float3 d2 = pos - hullCenter;
                float3 local2 = new float3(math.dot(d2, hullAxisX), math.dot(d2, hullAxisY),
                    math.dot(d2, hullAxisZ));
                float3 g2 = hullAxisX * (local2.x / (radii.x * radii.x)) +
                    hullAxisY * (local2.y / (radii.y * radii.y)) +
                    hullAxisZ * (local2.z / (radii.z * radii.z));
                float glen2 = math.length(g2);
                float3 nFinal = glen2 > 1e-6f ? g2 / glen2 : n;

                float vn = math.dot(vel - hullVelocity, nFinal);
                if (vn < 0f)
                {
                    // Remove the inward relative normal velocity (leaves hullVelocity.n),
                    // then damp the remaining tangential relative velocity.
                    vel -= nFinal * vn;
                    float3 rel = vel - hullVelocity;
                    vel = hullVelocity + rel * HullFriction;
                }
            }
        }

        [Kernel(64, 1, 1)]
        public void ParticleUpdate(uint3 id)
        {
            int index = (int)id.x;
            if (index >= particleCount) return;

            OceanFluidParticle particle = particlesIn[index];
            float3 pos = particle.pos.xyz;
            float3 oldVel = particle.vel.xyz;

            // ---- G2P: new projected faces + old raw accumulator faces -----------
            float3 vNew = new float3(SampleUNew(pos), SampleVNew(pos), SampleWNew(pos));
            float3 vOld = new float3(SampleUOld(pos), SampleVOld(pos), SampleWOld(pos));
            float3 vFlip = oldVel + (vNew - vOld);
            float3 v = math.lerp(vNew, vFlip, math.clamp(flipRatio, 0f, 1f));
            if (!IsFinite(v.x) || !IsFinite(v.y) || !IsFinite(v.z)) v = new float3(0f, 0f, 0f);

            // ---- APIC C from the 8 trilinear cells around the particle ----------
            // Cell centres are at i+0.5 in grid units, so g = pos/dx - 0.5 and
            // t = frac(g). D_axis = max(t*(1-t), 0.01)*dx^2; C = S * diag(1/D).
            float invDx = 1f / math.max(gridDx, 1e-6f);
            float3 cellCoord = (pos - boxMin) * invDx - new float3(0.5f, 0.5f, 0.5f);
            int bx = (int)math.floor(cellCoord.x);
            int by = (int)math.floor(cellCoord.y);
            int bz = (int)math.floor(cellCoord.z);
            float tx = cellCoord.x - (float)bx;
            float ty = cellCoord.y - (float)by;
            float tz = cellCoord.z - (float)bz;
            float dx2 = math.max(gridDx * gridDx, 1e-12f);
            float3 dinv = new float3(
                1f / (math.max(tx * (1f - tx), 0.01f) * dx2),
                1f / (math.max(ty * (1f - ty), 0.01f) * dx2),
                1f / (math.max(tz * (1f - tz), 0.01f) * dx2));
            float s00 = 0f; float s01 = 0f; float s02 = 0f;
            float s10 = 0f; float s11 = 0f; float s12 = 0f;
            float s20 = 0f; float s21 = 0f; float s22 = 0f;
            for (int corner = 0; corner < 8; corner++)
            {
                int sx = corner & 1;
                int sy = (corner >> 1) & 1;
                int sz = (corner >> 2) & 1;
                int ci = math.clamp(bx + sx, 0, gridN - 1);
                int cj = math.clamp(by + sy, 0, gridN - 1);
                int ck = math.clamp(bz + sz, 0, gridN - 1);
                float wx = sx == 0 ? 1f - tx : tx;
                float wy = sy == 0 ? 1f - ty : ty;
                float wz = sz == 0 ? 1f - tz : tz;
                float weight = wx * wy * wz;
                float3 cellCentre = boxMin + new float3(((float)ci + 0.5f) * gridDx,
                    ((float)cj + 0.5f) * gridDx, ((float)ck + 0.5f) * gridDx);
                float3 dc = cellCentre - pos;
                float3 vc = CellVelocity(ci, cj, ck);
                s00 += weight * vc.x * dc.x;
                s01 += weight * vc.x * dc.y;
                s02 += weight * vc.x * dc.z;
                s10 += weight * vc.y * dc.x;
                s11 += weight * vc.y * dc.y;
                s12 += weight * vc.y * dc.z;
                s20 += weight * vc.z * dc.x;
                s21 += weight * vc.z * dc.y;
                s22 += weight * vc.z * dc.z;
            }
            float3 cRow0 = new float3(s00 * dinv.x, s01 * dinv.y, s02 * dinv.z);
            float3 cRow1 = new float3(s10 * dinv.x, s11 * dinv.y, s12 * dinv.z);
            float3 cRow2 = new float3(s20 * dinv.x, s21 * dinv.y, s22 * dinv.z);
            if (!IsFinite(cRow0.x) || !IsFinite(cRow0.y) || !IsFinite(cRow0.z)) cRow0 = new float3(0f, 0f, 0f);
            if (!IsFinite(cRow1.x) || !IsFinite(cRow1.y) || !IsFinite(cRow1.z)) cRow1 = new float3(0f, 0f, 0f);
            if (!IsFinite(cRow2.x) || !IsFinite(cRow2.y) || !IsFinite(cRow2.z)) cRow2 = new float3(0f, 0f, 0f);

            // ---- clamp particle speed -------------------------------------------
            float speedLimit = math.max(maxParticleSpeed, 0.001f);
            float speed = math.length(v);
            if (speed > speedLimit) v = v * (speedLimit / math.max(speed, 1e-6f));

            // ---- advect, hull collision -----------------------------------------
            pos += v * dt;
            CollideHull(ref pos, ref v);

            // ---- deterministic open-boundary respawn ----------------------------
            // Trigger: inside the buffer band on any of the six cage faces, or outside
            // the box. Placement: uniform in the band of one of -X/+X/-Z/+Z or the
            // bottom; side placements take y uniform in [floor, sampled outer surface].
            float band = BufferBandCells * gridDx;
            float minX = boxMin.x;
            float minY = boxMin.y;
            float minZ = boxMin.z;
            float maxX = boxMin.x + boxSize.x;
            float maxY = boxMin.y + boxSize.y;
            float maxZ = boxMin.z + boxSize.z;
            bool outside = pos.x < minX || pos.x > maxX || pos.y < minY || pos.y > maxY ||
                pos.z < minZ || pos.z > maxZ;
            bool inBand = pos.x < minX + band || pos.x > maxX - band ||
                pos.y < minY + band || pos.y > maxY - band ||
                pos.z < minZ + band || pos.z > maxZ - band;
            // Side placements keep the sphere centre below (surfaceY - particleRadius - 0.01)
            // so the rendered union-of-spheres top meets the outer surface; bottom keeps
            // the original band placement.
            float sideLowY = minY;
            if (outside || inBand)
            {
                uint h = (uint)index * 0x9E3779B1u + (uint)stepSeed * 0x85EBCA77u + 0xC2B2AE3Du;
                h = HashUint(h);
                float r0 = HashToUnit(h);
                h = HashUint(h + 0x9E3779B9u);
                float r1 = HashToUnit(h);
                h = HashUint(h + 0x9E3779B9u);
                float r2 = HashToUnit(h);
                h = HashUint(h + 0x9E3779B9u);
                float r3 = HashToUnit(h);
                int choice = (int)(r0 * 5f);
                float rx = minX;
                float ry = minY;
                float rz = minZ;
                if (choice == 0)
                {
                    // -X side.
                    rx = minX + r1 * band;
                    rz = minZ + r2 * boxSize.z;
                    ry = sideLowY + r3 * math.max(
                        SampleOuterSurfaceY(rx, rz) - particleRadius - 0.01f - sideLowY, 0f);
                }
                else if (choice == 1)
                {
                    // +X side.
                    rx = maxX - r1 * band;
                    rz = minZ + r2 * boxSize.z;
                    ry = sideLowY + r3 * math.max(
                        SampleOuterSurfaceY(rx, rz) - particleRadius - 0.01f - sideLowY, 0f);
                }
                else if (choice == 2)
                {
                    // -Z side.
                    rz = minZ + r1 * band;
                    rx = minX + r2 * boxSize.x;
                    ry = sideLowY + r3 * math.max(
                        SampleOuterSurfaceY(rx, rz) - particleRadius - 0.01f - sideLowY, 0f);
                }
                else if (choice == 3)
                {
                    // +Z side.
                    rz = maxZ - r1 * band;
                    rx = minX + r2 * boxSize.x;
                    ry = sideLowY + r3 * math.max(
                        SampleOuterSurfaceY(rx, rz) - particleRadius - 0.01f - sideLowY, 0f);
                }
                else
                {
                    // Bottom band.
                    rx = minX + r1 * boxSize.x;
                    rz = minZ + r2 * boxSize.z;
                    ry = minY + r3 * band;
                }
                pos = new float3(rx, ry, rz);
                v = boundaryVel;
                cRow0 = new float3(0f, 0f, 0f);
                cRow1 = new float3(0f, 0f, 0f);
                cRow2 = new float3(0f, 0f, 0f);
            }

            // ---- final finite guards --------------------------------------------
            if (!IsFinite(pos.x) || !IsFinite(pos.y) || !IsFinite(pos.z))
                pos = new float3((minX + maxX) * 0.5f, (minY + maxY) * 0.5f, (minZ + maxZ) * 0.5f);
            if (!IsFinite(v.x) || !IsFinite(v.y) || !IsFinite(v.z)) v = new float3(0f, 0f, 0f);
            if (!IsFinite(cRow0.x) || !IsFinite(cRow0.y) || !IsFinite(cRow0.z)) cRow0 = new float3(0f, 0f, 0f);
            if (!IsFinite(cRow1.x) || !IsFinite(cRow1.y) || !IsFinite(cRow1.z)) cRow1 = new float3(0f, 0f, 0f);
            if (!IsFinite(cRow2.x) || !IsFinite(cRow2.y) || !IsFinite(cRow2.z)) cRow2 = new float3(0f, 0f, 0f);

            OceanFluidParticle result;
            result.pos = new float4(pos.x, pos.y, pos.z, 0f);
            result.vel = new float4(v.x, v.y, v.z, 0f);
            result.c0 = new float4(cRow0.x, cRow0.y, cRow0.z, 0f);
            result.c1 = new float4(cRow1.x, cRow1.y, cRow1.z, 0f);
            result.c2 = new float4(cRow2.x, cRow2.y, cRow2.z, 0f);
            particlesOut[index] = result;
        }
    }

    // ========================================================================
    // OceanFluidDebugSliceShader - pressure/divergence/density/speed slice.
    // ========================================================================
    /// <summary>
    /// Builds the pressure debug slice over the cage XZ footprint. Kernel:
    /// <c>DebugSlice</c>; SRVs (t0..t5): <c>pressure</c>, <c>cellType</c>,
    /// <c>uVel</c>, <c>vVel</c>, <c>wVel</c>, <c>massAccum</c>; UAV: <c>debugField</c>
    /// (u0, RWTexture2D&lt;float4&gt;). Pixel (x, z)=(id.x % debugRes, id.x / debugRes)
    /// covers cage XZ; samples at y = oceanLevel - 0.8 m (clamped to valid cells) and
    /// writes RGBA = (pressure, divergence, mass/restParticlesPerCell, speed).
    /// </summary>
    [Shader]
    public struct OceanFluidDebugSliceShader
    {
        public int gridN;
        public float gridDx;
        public float3 boxMin;
        public float3 boxSize;
        public float oceanLevel;
        public int debugRes;
        public float restParticlesPerCell;
        public float fixedScale;

        [ShaderResource] public StructuredBuffer<float> pressure;
        [ShaderResource] public StructuredBuffer<int> cellType;
        [ShaderResource] public StructuredBuffer<float> uVel;
        [ShaderResource] public StructuredBuffer<float> vVel;
        [ShaderResource] public StructuredBuffer<float> wVel;
        [ShaderResource] public StructuredBuffer<int> massAccum;
        [ShaderResource] public RWTexture2D<float4> debugField;

        [Kernel(64, 1, 1)]
        public void DebugSlice(uint3 id)
        {
            int index = (int)id.x;
            int res = math.max(debugRes, 1);
            if (index >= res * res) return;

            int px = index % res;
            int pz = index / res;
            float x = boxMin.x + ((float)px + 0.5f) / (float)res * boxSize.x;
            float z = boxMin.z + ((float)pz + 0.5f) / (float)res * boxSize.z;
            float y = oceanLevel - 0.8f;
            float invDx = 1f / math.max(gridDx, 1e-6f);
            int i = math.clamp((int)math.floor((x - boxMin.x) * invDx), 0, gridN - 1);
            int j = math.clamp((int)math.floor((y - boxMin.y) * invDx), 0, gridN - 1);
            int k = math.clamp((int)math.floor((z - boxMin.z) * invDx), 0, gridN - 1);
            int cellIndex = i + gridN * (j + gridN * k);
            int uIndex = i + (gridN + 1) * (j + gridN * k);
            int vIndex = i + gridN * (j + (gridN + 1) * k);
            int wIndex = i + gridN * (j + gridN * k);
            float uL = uVel[uIndex];
            float uR = uVel[uIndex + 1];
            float vD = vVel[vIndex];
            float vU = vVel[vIndex + gridN];
            float wF = wVel[wIndex];
            float wB = wVel[wIndex + gridN * gridN];

            float pressureValue = pressure[cellIndex];
            float divergence = ((uR - uL) + (vU - vD) + (wB - wF)) * invDx;
            int fixedMass = massAccum[cellIndex];
            float mass = fixedMass > 0 ? (float)fixedMass / math.max(fixedScale, 1f) : 0f;
            float density = mass / math.max(restParticlesPerCell, 1e-5f);
            float3 cellVelocity = new float3((uL + uR) * 0.5f, (vD + vU) * 0.5f, (wF + wB) * 0.5f);
            float speed = math.length(cellVelocity);

            if (!(math.abs(pressureValue) < 1e30f)) pressureValue = 0f;
            if (!(math.abs(divergence) < 1e30f)) divergence = 0f;
            if (!(math.abs(density) < 1e30f)) density = 0f;
            if (!(math.abs(speed) < 1e30f)) speed = 0f;
            debugField[new int2(px, pz)] = new float4(pressureValue, divergence, density, speed);
        }
    }
}
