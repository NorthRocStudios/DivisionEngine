//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Ocean Fluid particle -> SDF field shaders (Stage 1).
//
// Builds the union-of-spheres signed distance field and the maximum particle-speed field
// over the cell-centred SDF grid that covers the 12 m FLIP cage (see
// artifacts/ocean-fluid/DESIGN.md). There are no triangles: every particle contributes
// the exact sphere SDF
//
//     d(x) = |x - p| - radius
//
// so d = 0 is the particle surface, and the field is the minimum over all contributing
// spheres. Fast spray droplets shrink toward sprayRadiusScale of the particle radius.
//
// Two shaders, because a resource has one binding kind (SRV or UAV) per shader struct:
//
//   OceanFluidSdfScatterShader [Shader]
//     Clear   [Kernel(64,1,1)]  one thread per SDF voxel: sdfRawMin = sdfSentinel,
//                               sdfRawSpeed = 0.
//     Scatter [Kernel(64,1,1)]  one thread per particle: radius = particleRadius *
//                               lerp(sprayRadiusScale, 1, saturate(1 - speed/spraySpeed)),
//                               iterate the integer voxel AABB around the particle (clamped
//                               to 0..res-1), d = |voxelCentre - p| - radius,
//                               Atomics.Min(sdfRawMin, idx, round(clamp(d,-32,32)*fixedScale)),
//                               Atomics.Max(sdfRawSpeed, idx, round(clamp(speed,0,64)*fixedScale)).
//                               Fast particles therefore burn a smaller sphere (spray) while
//                               still stamping their speed into the speed field.
//
//   OceanFluidSdfFinalizeShader [Shader]
//     Finalize [Kernel(64,1,1)] one thread per SDF voxel: convert the fixed-point minimum
//                               to float metres; where sdfRawMin is the sentinel write an
//                               empty-space positive distance of 4 m (the sentinel divided by
//                               fixedScale, capped at 4 m) and speed 0; otherwise
//                               raw/fixedScale in metres and m/s.
//
// Grid layout (identical in both structs)
// ---------------------------------------
//   linear index  idx = z*res*res + y*res + x
//   voxel centre  boxMin + (i + 0.5) * sdfDx   (cubic grid, sdfDx = boxSize.x / sdfResolution)
// The union-of-spheres field is only written inside each particle's voxel AABB; voxels no
// particle reached stay at the sentinel and finalize to a positive empty-space distance.
//
// Fixed-point contract
// --------------------
// Raw int fields use fixedScale (host: 65536 = 1.0) with round-to-nearest. SDF distances
// are clamped to +/-32 m and speeds to 0..64 m/s before scaling, so a non-sentinel raw
// value stays within +/-2,097,152 (speed 4,194,304), far outside the sentinel's range and
// well inside int32. The sentinel is a large positive int (host: 0x30000000), so
// Atomics.Min(sdfRawMin, ...) against the cleared field always keeps the smallest signed
// distance and every real contribution (including -32 m) beats the sentinel. Signed int
// atomics are used for both fields; speed is non-negative so Max is the contributing
// particle's speed. Atomics indices are int (backend Atomics API accepts int or uint).
//
// Exact kernels / uniforms / resources
// ------------------------------------
// OceanFluidSdfScatterShader [Shader]
//   Kernels:
//     Clear   [Kernel(64, 1, 1)]
//     Scatter [Kernel(64, 1, 1)]
//   Uniforms (in declaration order):
//     int    sdfResolution
//     float  sdfDx
//     float3 boxMin
//     float3 boxSize
//     int    particleCount
//     float  particleRadius
//     float  spraySpeed
//     float  sprayRadiusScale
//     float  fixedScale
//     int    sdfSentinel
//   SRV:  StructuredBuffer<OceanFluidParticle> particlesIn   (80-byte particle, pos/vel/c0..c2)
//   UAVs: RWStructuredBuffer<int> sdfRawMin                  (fixed metres, sentinel)
//         RWStructuredBuffer<int> sdfRawSpeed                (fixed m/s, 0 = empty)
//
// OceanFluidSdfFinalizeShader [Shader]
//   Kernel:
//     Finalize [Kernel(64, 1, 1)]
//   Uniforms (same ten fields, in declaration order; the host may bind one set to both):
//     int    sdfResolution
//     float  sdfDx
//     float3 boxMin
//     float3 boxSize
//     int    particleCount
//     float  particleRadius
//     float  spraySpeed
//     float  sprayRadiusScale
//     float  fixedScale
//     int    sdfSentinel
//   SRVs: StructuredBuffer<int> sdfRawMin
//         StructuredBuffer<int> sdfRawSpeed
//   UAVs: RWStructuredBuffer<float> sdfField                  (signed metres, negative inside)
//         RWStructuredBuffer<float> sdfSpeedField            (max contributing speed m/s)
//
// Host dispatch: Clear and Finalize over ceil(sdfResolution^3 / 64) groups (one thread per
// voxel, in-kernel bounds check); Scatter over ceil(particleCount / 64) groups (one thread
// per particle, in-kernel bounds check). No triangles, no other resources, no bindings
// beyond the lists above.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// Particle -> fixed-point SDF builder. Clear resets the raw min/speed grids; Scatter
    /// stamps every particle's union-of-spheres distance and speed with int atomics. See
    /// the file header for the exact grid layout, fixed-point contract and bindings.
    /// </summary>
    [Shader]
    public struct OceanFluidSdfScatterShader
    {
        // -------------------------------------------------------------------------
        // Grid / scatter uniforms (set by the host from OceanFluidConstants and the
        // quality tier; identical set on the finalize struct).
        // -------------------------------------------------------------------------

        /// <summary>SDF grid resolution per axis (48 / 64 / 80). Cubic grid.</summary>
        public int sdfResolution;

        /// <summary>Voxel size in metres (boxSize.x / sdfResolution; 12 m cage).</summary>
        public float sdfDx;

        /// <summary>World-space minimum corner of the cage/SDF box, metres.</summary>
        public float3 boxMin;

        /// <summary>World-space size of the cage/SDF box, metres.</summary>
        public float3 boxSize;

        /// <summary>Number of live particles to scatter (host: particle capacity).</summary>
        public int particleCount;

        /// <summary>Rest particle radius in metres (Low 0.28, Medium 0.24, High 0.20).</summary>
        public float particleRadius;

        /// <summary>Speed in m/s above which spray droplets start shrinking toward the minimum radius.</summary>
        public float spraySpeed;

        /// <summary>Minimum radius scale for fast spray droplets (0.55 default).</summary>
        public float sprayRadiusScale;

        /// <summary>Fixed-point scale for the raw int fields (65536 = 1.0).</summary>
        public float fixedScale;

        /// <summary>Large positive int marking an untouched sdfRawMin voxel (host: 0x30000000).</summary>
        public int sdfSentinel;

        // -------------------------------------------------------------------------
        // Resources: particles SRV + the two raw int UAVs.
        // -------------------------------------------------------------------------

        /// <summary>Particle buffer: pos.xyz world metres, vel.xyz m/s, APIC c0..c2 (unused here).</summary>
        [ShaderResource] public StructuredBuffer<OceanFluidParticle> particlesIn;

        /// <summary>Fixed-point minimum signed distance per voxel (sentinel = empty). UAV.</summary>
        [ShaderResource] public RWStructuredBuffer<int> sdfRawMin;

        /// <summary>Fixed-point maximum contributing particle speed per voxel (0 = empty). UAV.</summary>
        [ShaderResource] public RWStructuredBuffer<int> sdfRawSpeed;

        // -------------------------------------------------------------------------
        // Compile-time fixed-point clamps.
        // -------------------------------------------------------------------------

        /// <summary>Lower bound on a stamped sphere distance, metres.</summary>
        private const float SdfMinDistanceM = -32f;

        /// <summary>Upper bound on a stamped sphere distance, metres.</summary>
        private const float SdfMaxDistanceM = 32f;

        /// <summary>Upper bound on a stamped particle speed, m/s.</summary>
        private const float SdfMaxSpeedMps = 64f;

        /// <summary>Minimum voxel size guard so a bad uniform can never divide by zero.</summary>
        private const float SdfMinDx = 1e-5f;

        /// <summary>Clear: one thread per SDF voxel writes sentinel + zero speed.</summary>
        [Kernel(64, 1, 1)]
        public void Clear(uint3 id)
        {
            int res = math.max(sdfResolution, 1);
            int cells = res * res * res;
            int idx = (int)id.x;
            if (idx >= cells) return;
            sdfRawMin[idx] = sdfSentinel;
            sdfRawSpeed[idx] = 0;
        }

        /// <summary>
        /// Scatter: one thread per particle. Stamps the particle's sphere distance into the
        /// min field and its speed into the speed field over the particle's voxel AABB.
        /// </summary>
        [Kernel(64, 1, 1)]
        public void Scatter(uint3 id)
        {
            int p = (int)id.x;
            if (p >= particleCount) return;

            int res = math.max(sdfResolution, 1);
            float dx = math.max(sdfDx, SdfMinDx);
            float fix = math.max(fixedScale, 1f);

            OceanFluidParticle particle = particlesIn[p];
            float3 pos = particle.pos.xyz;
            float speed = math.length(particle.vel.xyz);

            // Spray radius: full particle radius at rest, shrinking to sprayRadiusScale as
            // the speed approaches spraySpeed (and beyond). spraySpeed <= 0 is treated as
            // "no shrink" so the division can never produce a NaN.
            float shrink = 1f;
            if (spraySpeed > 1e-4f) shrink = math.saturate(1f - speed / spraySpeed);
            float radius = particleRadius * math.lerp(sprayRadiusScale, 1f, shrink);
            radius = math.max(radius, 0.001f);

            // Integer voxel AABB whose cell centres can lie in the sphere's AABB. floor/ceil
            // adds at most one voxel layer on each side (safe superset), then the range is
            // clamped to the grid.
            float loFx = (pos.x - radius - boxMin.x) / dx - 0.5f;
            float loFy = (pos.y - radius - boxMin.y) / dx - 0.5f;
            float loFz = (pos.z - radius - boxMin.z) / dx - 0.5f;
            float hiFx = (pos.x + radius - boxMin.x) / dx - 0.5f;
            float hiFy = (pos.y + radius - boxMin.y) / dx - 0.5f;
            float hiFz = (pos.z + radius - boxMin.z) / dx - 0.5f;

            // A particle fully outside the cage contributes nothing to any in-box voxel.
            if (pos.x + radius < boxMin.x || pos.x - radius > boxMin.x + boxSize.x ||
                pos.y + radius < boxMin.y || pos.y - radius > boxMin.y + boxSize.y ||
                pos.z + radius < boxMin.z || pos.z - radius > boxMin.z + boxSize.z)
                return;

            int ix0 = math.clamp((int)math.floor(loFx), 0, res - 1);
            int iy0 = math.clamp((int)math.floor(loFy), 0, res - 1);
            int iz0 = math.clamp((int)math.floor(loFz), 0, res - 1);
            int ix1 = math.clamp((int)math.ceil(hiFx), 0, res - 1);
            int iy1 = math.clamp((int)math.ceil(hiFy), 0, res - 1);
            int iz1 = math.clamp((int)math.ceil(hiFz), 0, res - 1);

            int fixedSpeed = (int)math.round(math.clamp(speed, 0f, SdfMaxSpeedMps) * fix);
            int plane = res * res;

            for (int iz = iz0; iz <= iz1; iz++)
            {
                float cz = boxMin.z + ((float)iz + 0.5f) * dx;
                float dz = cz - pos.z;
                int zBase = iz * plane;
                for (int iy = iy0; iy <= iy1; iy++)
                {
                    float cy = boxMin.y + ((float)iy + 0.5f) * dx;
                    float dy = cy - pos.y;
                    int yBase = zBase + iy * res;
                    for (int ix = ix0; ix <= ix1; ix++)
                    {
                        float cx = boxMin.x + ((float)ix + 0.5f) * dx;
                        float ddx = cx - pos.x;
                        float d = math.sqrt(ddx * ddx + dy * dy + dz * dz) - radius;
                        int fixedDistance = (int)math.round(
                            math.clamp(d, SdfMinDistanceM, SdfMaxDistanceM) * fix);
                        int idx = yBase + ix;
                        // Union of spheres = minimum distance; maximum speed among contributors.
                        Atomics.Min(sdfRawMin, idx, fixedDistance);
                        Atomics.Max(sdfRawSpeed, idx, fixedSpeed);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Fixed-point -> float SDF finalizer. One thread per voxel; the sentinel becomes a
    /// positive empty-space distance (4 m) with zero speed. See the file header.
    /// </summary>
    [Shader]
    public struct OceanFluidSdfFinalizeShader
    {
        // -------------------------------------------------------------------------
        // Uniforms: the same ten fields as OceanFluidSdfScatterShader so the host can
        // apply one uniform set to both dispatches.
        // -------------------------------------------------------------------------

        /// <summary>SDF grid resolution per axis (48 / 64 / 80). Cubic grid.</summary>
        public int sdfResolution;

        /// <summary>Voxel size in metres (boxSize.x / sdfResolution; 12 m cage).</summary>
        public float sdfDx;

        /// <summary>World-space minimum corner of the cage/SDF box, metres.</summary>
        public float3 boxMin;

        /// <summary>World-space size of the cage/SDF box, metres.</summary>
        public float3 boxSize;

        /// <summary>Number of live particles (unused here; kept for the shared uniform set).</summary>
        public int particleCount;

        /// <summary>Rest particle radius in metres (unused here; kept for the shared uniform set).</summary>
        public float particleRadius;

        /// <summary>Spray shrink speed threshold in m/s (unused here; kept for the shared uniform set).</summary>
        public float spraySpeed;

        /// <summary>Minimum spray radius scale (unused here; kept for the shared uniform set).</summary>
        public float sprayRadiusScale;

        /// <summary>Fixed-point scale for the raw int fields (65536 = 1.0).</summary>
        public float fixedScale;

        /// <summary>Large positive int marking an untouched sdfRawMin voxel (host: 0x30000000).</summary>
        public int sdfSentinel;

        // -------------------------------------------------------------------------
        // Resources: raw int SRVs + float field UAVs.
        // -------------------------------------------------------------------------

        /// <summary>Fixed-point minimum signed distance per voxel from Scatter. SRV.</summary>
        [ShaderResource] public StructuredBuffer<int> sdfRawMin;

        /// <summary>Fixed-point maximum particle speed per voxel from Scatter. SRV.</summary>
        [ShaderResource] public StructuredBuffer<int> sdfRawSpeed;

        /// <summary>Signed distance output in metres (negative inside the liquid). UAV.</summary>
        [ShaderResource] public RWStructuredBuffer<float> sdfField;

        /// <summary>Max contributing particle speed output in m/s (0 = empty). UAV.</summary>
        [ShaderResource] public RWStructuredBuffer<float> sdfSpeedField;

        /// <summary>Empty-space positive distance written for sentinel voxels, metres.</summary>
        private const float SdfEmptyDistanceM = 4f;

        /// <summary>Finalize: convert fixed distances/speeds to float metres and m/s.</summary>
        [Kernel(64, 1, 1)]
        public void Finalize(uint3 id)
        {
            int res = math.max(sdfResolution, 1);
            int cells = res * res * res;
            int idx = (int)id.x;
            if (idx >= cells) return;

            int rawDistance = sdfRawMin[idx];
            float fix = math.max(fixedScale, 1f);
            if (rawDistance == sdfSentinel)
            {
                // Sentinel = no particle touched this voxel. Interpret it as a large positive
                // empty-space distance (sentinel / fixedScale is ~12288 m at 0x30000000 and
                // 65536, clamped to 4 m) so the tracer can step over empty air, with no speed.
                float empty = math.clamp((float)sdfSentinel / fix, SdfEmptyDistanceM, SdfEmptyDistanceM);
                sdfField[idx] = empty;
                sdfSpeedField[idx] = 0f;
                return;
            }
            sdfField[idx] = (float)rawDistance / fix;
            sdfSpeedField[idx] = (float)sdfRawSpeed[idx] / fix;
        }
    }
}
