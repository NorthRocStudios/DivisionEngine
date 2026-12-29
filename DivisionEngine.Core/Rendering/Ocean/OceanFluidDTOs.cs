//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// One FLIP/APIC particle. Layout is mirrored in every Ocean Fluid shader that reads
    /// or writes the particle buffer: five float4s (80 bytes).
    /// pos.w and vel.w are reserved and stay zero; c0..c2 hold the rows of the APIC
    /// affine velocity matrix C (row 0 = xx/xy/xz, row 1 = yx/yy/yz, row 2 = zx/zy/zz).
    /// </summary>
    public struct OceanFluidParticle
    {
        public float4 pos;
        public float4 vel;
        public float4 c0;
        public float4 c1;
        public float4 c2;
    }

    /// <summary>
    /// Read-only accounting snapshot for the Ocean Fluid module. Reported by
    /// <c>RenderPipeline.GetOceanFluidMemoryStats()</c> and the optional diagnostics
    /// line; the module does not read back any simulated field in normal frames.
    /// </summary>
    public readonly record struct OceanFluidMemoryStats(
        bool Active,
        int Quality,
        int GridResolution,
        int ParticleCapacity,
        int SdfResolution,
        long ParticleBufferBytes,
        long GridBytes,
        long SdfBytes,
        long CouplingBytes,
        long RenderTargetBytes,
        long TotalBytes,
        long SimulatedSubsteps,
        int PressureIterations)
    {
        /// <summary>All Ocean Fluid allocations are GPU resources; CPU keeps only settings/state.</summary>
        public long GpuBytes => TotalBytes;
    }

    /// <summary>
    /// On-demand diagnostic probe (never read back during normal frames). Reports the
    /// last pressure residual and a CPU pass over the current particle buffer so tests
    /// can catch NaN/instability and check particle bounds without a test matrix.
    /// </summary>
    public readonly record struct OceanFluidProbeStats(
        int Particles,
        int NanParticles,
        float MinY,
        float MaxY,
        float MaxSpeed,
        float MeanSpeed,
        float LastResidual,
        int PressureIterations,
        float TimeSeconds,
        int InsideHullParticles,
        int NearHullParticles,
        float NearHullMaxSpeed,
        int AboveSurfaceParticles,
        float MinX,
        float MaxX,
        float MinZ,
        float MaxZ,
        int NearColumnParticles,
        int TopNearColumnParticles,
        int AboveMinus1Particles,
        int AboveMinus2Particles,
        int TopBand28Particles,
        int TopBand42Particles,
        float MaxTopOffset,
        float MeanTopOffset,
        float TopNearY,
        int TopNearAboveHullBand);
}
