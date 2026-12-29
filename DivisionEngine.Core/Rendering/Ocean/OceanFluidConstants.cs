//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>Quality tier for the bounded Ocean Fluid FLIP/APIC cage.</summary>
    public enum OceanFluidQuality
    {
        Low = 0,
        Medium = 1,
        High = 2,
    }

    /// <summary>
    /// Debug view for Ocean Fluid. <see cref="None"/> is the normal frame.
    /// <see cref="OceanOnly"/> keeps the simulation and feedback alive but skips the
    /// liquid surface; <see cref="FlipOnly"/> skips the ocean surface so the liquid
    /// surface is judged on its own; <see cref="Mask"/> tints the liquid coverage;
    /// <see cref="Feedback"/> visualises the local coupling field in the ocean shader;
    /// <see cref="Pressure"/> visualises the pressure/divergence slice in the ocean
    /// shader; <see cref="Particles"/> tints the liquid by particle-density coverage.
    /// </summary>
    public enum OceanFluidDebugView
    {
        None = 0,
        OceanOnly = 1,
        FlipOnly = 2,
        Mask = 3,
        Feedback = 4,
        Pressure = 5,
        Particles = 6,
    }

    /// <summary>
    /// Fixed tuning for the Stage-1 Ocean Fluid module. One 12 m cube cage follows the
    /// hero target; the sea surface sits 5 m above the cage floor with 7 m of air for
    /// splashes. Values are shared by the C# host and shaders (uniforms are set from
    /// these constants), and are deliberately small enough to keep the module honest
    /// about being a local FLIP window inside a spectral ocean outer, not a global solver.
    /// </summary>
    public static class OceanFluidConstants
    {
        /// <summary>Fixed simulation step, matching the fire/smoke 60 Hz convention.</summary>
        public const float FixedDelta = 1f / 60f;
        /// <summary>Cube cage side in metres.</summary>
        public const float CageSizeM = 12f;
        /// <summary>Water depth below the sea datum at rest (cage floor to surface).</summary>
        public const float WaterDepthM = 5f;
        /// <summary>Air headroom above the sea datum inside the cage (for splashes).</summary>
        public const float AirHeightM = 7f;
        /// <summary>Buffer band thickness in FLIP cells; particles in it are reseeded from the outer surface.</summary>
        public const float BufferBandCells = 2f;
        /// <summary>Render/feedback margin in metres at the cage edge: the liquid surface fades into the ocean here.</summary>
        public const float EdgeFadeM = 1.5f;
        /// <summary>Density threshold (fraction of rest mass per cell) for a fluid pressure node.</summary>
        public const float FluidMassThreshold = 0.12f;
        /// <summary>Fixed-point scale used for deterministic integer P2G and SDF accumulation.</summary>
        public const float FixedPointScale = 65536f;
        /// <summary>Particle speed clamp in m/s; also keeps fixed-point momentum sums in int32 range.</summary>
        public const float MaxParticleSpeedMps = 32f;
        /// <summary>FLIP/PIC blend used for G2P (APIC C is still transferred and reconstructed).</summary>
        public const float FlipRatio = 0.95f;
        /// <summary>Gravity in m/s^2.</summary>
        public const float Gravity = 9.81f;
        /// <summary>Water density used to scale the pressure solve (kg/m^3); forces are scaled consistently.</summary>
        public const float WaterDensity = 1000f;
        /// <summary>Spray droplets beyond this speed start shrinking in the particle SDF.</summary>
        public const float SpraySpeedMps = 9f;
        /// <summary>Minimum radius scale for fast spray droplets.</summary>
        public const float SprayRadiusScale = 0.55f;

        // ---- coupling fields -------------------------------------------------------
        /// <summary>Outer surface field resolution over <see cref="OuterFieldExtentM"/>.</summary>
        public const int OuterFieldResolution = 96;
        /// <summary>Outer surface field side in metres; follows the cage target so the cage is always covered.</summary>
        public const float OuterFieldExtentM = 24f;
        /// <summary>Feedback field resolution over <see cref="FeedbackExtentM"/> (0.4 m cells; tuned so a 10 s, 22 m hero run stays inside one world-anchored field).</summary>
        public const int FeedbackResolution = 160;
        /// <summary>Feedback field side in metres; world-anchored so the wake trails behind the moving boat. Large enough for the whole 10 s hero run plus a sponge margin.</summary>
        public const float FeedbackExtentM = 64f;
        /// <summary>Periodic feedback transport domain side in metres (world-anchored; replaces the retired user setting oceanSimDomainM).</summary>
        public const float FeedbackFieldDomainM = 128f;
        /// <summary>Maximum local feedback elevation in metres; widens the ocean trace height bound and clamps the feedback source.</summary>
        public const float FeedbackMaxEtaM = 0.85f;
        /// <summary>Stage-1 positive forcing gain: smooth ocean response = gain * (FLIP surface above outer surface); keeps the 3D FLIP surface visible above the ocean.</summary>
        public const float FeedbackCouplingGain = 0.6f;
        /// <summary>Gain applied when the feedback foam is added into the ocean surface's foam proxy; the ocean foam mask then scales the proxy by its own crest/slope/coverage masks.</summary>
        public const float FeedbackFoamInjectionGain = 10f;
        /// <summary>Local feedback wave speed (m/s) for the Stage-1 interim damped wave equation.</summary>
        public const float FeedbackWaveSpeed = 2.2f;
        /// <summary>Local feedback damping (1/s).</summary>
        public const float FeedbackDamping = 0.9f;
        /// <summary>Width of the absorbing sponge band at the feedback field edge in metres.</summary>
        public const float FeedbackSpongeM = 8f;

        // ---- quality tiers ---------------------------------------------------------
        public static int GridResolution(OceanFluidQuality q) => q switch
        {
            OceanFluidQuality.Low => 40,
            OceanFluidQuality.High => 64,
            _ => 48,
        };

        public static int ParticleCapacity(OceanFluidQuality q) => q switch
        {
            OceanFluidQuality.Low => 80000,
            OceanFluidQuality.High => 300000,
            _ => 140000,
        };

        /// <summary>Parcels per second (fixed 60 Hz): 1, 2, 3.</summary>
        public static int Substeps(OceanFluidQuality q) => q switch
        {
            OceanFluidQuality.Low => 1,
            OceanFluidQuality.High => 3,
            _ => 2,
        };

        public static int PressureIterations(OceanFluidQuality q) => q switch
        {
            OceanFluidQuality.Low => 36,
            OceanFluidQuality.High => 64,
            _ => 48,
        };

        public static int SdfResolution(OceanFluidQuality q) => q switch
        {
            OceanFluidQuality.Low => 48,
            OceanFluidQuality.High => 80,
            _ => 64,
        };

        public static int TraceSteps(OceanFluidQuality q) => q switch
        {
            OceanFluidQuality.Low => 64,
            OceanFluidQuality.High => 96,
            _ => 80,
        };

        /// <summary>Particle radius for the union-of-spheres SDF, in metres.</summary>
        public static float ParticleRadiusM(OceanFluidQuality q) => q switch
        {
            OceanFluidQuality.Low => 0.28f,
            OceanFluidQuality.High => 0.20f,
            _ => 0.24f,
        };

        /// <summary>Particles per cell at rest for the given grid and capacity (water fills 5/12 of the cube).</summary>
        public static float RestParticlesPerCell(OceanFluidQuality q)
        {
            int n = GridResolution(q);
            return ParticleCapacity(q) / ((float)n * n * n * (WaterDepthM / CageSizeM));
        }

        /// <summary>Number of PCG blocks for a grid and thread-group size.</summary>
        public static int PcgBlockCount(int gridResolution, int blockSize = 64)
            => (gridResolution * gridResolution * gridResolution + blockSize - 1) / blockSize;
    }
}
