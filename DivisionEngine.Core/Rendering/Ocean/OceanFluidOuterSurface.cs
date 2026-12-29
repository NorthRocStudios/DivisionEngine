//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Ocean Fluid Stage-1 CPU outer-surface contract and Spectrum provider selection.
//
// ============================================================================
// What this is
// ============================================================================
// OceanFluidOuterShader.cs evaluates the unperturbed spectral outer surface on the GPU
// for the FLIP solver and the feedback coupling. This file holds the CPU twin contract
// and the gameplay / test surface API:
//
//   * IOceanSurfaceProvider + OceanSurfaceSample: the narrow read API a gameplay system
//     (boat buoyancy, probes, tests) uses to ask for the ocean surface at a world XZ.
//   * SpectrumOceanSurfaceProvider (OceanSpectrumProvider.cs): the CPU query provider for
//     the spectral c0..c5 FFT cascades, configured from OceanSettings; it is what makes
//     CPU/GPU parity testable.
//
// The Seascape octave field, the linear Airy residual, the Gerstner sets and the Seascape
// CPU provider were retired. The outer surface is now always the spectral field:
//
//     surfaceY(worldXZ, oceanTime) =
//         oceanLevel + sum_{c=0..2} Surf_c(x0).x
//
// where x0 is the two-iteration displacement fixed point described in
// OceanSpectrumProvider.cs (the same mapping the GPU outer field and the surface trace
// use). c3..c5 are normal-only and only affect the provider's normals.
//
// ============================================================================
// Stage 1 vs Stage 2 (why the contract exists)
// ============================================================================
// Stage 1 is the unperturbed FFT outer surface with an interim local FLIP coupling: FLIP
// writes elevation target / velocity / foam through the feedback contract (flipHeight /
// foamAccum -> Drive -> Wave -> feedbackSurface, see OceanFluidFeedbackShader.cs), and
// the ocean surface pass adds that local eta/slope/foam through its oceanSimField
// feedback transport.
//
// Stage 2 swaps the outer surface to the Hamiltonian / DNO / FAB / relaxation coupling
// (Wang 2026 is NOT implemented here). The plan is that the Stage-2 surface implements
// IOceanSurfaceProvider (or replaces the provider supplied to gameplay) so callers do not
// change, and the FLIP feedback writes become the elevation target, velocity and foam
// inputs of that coupling instead of the interim Drive/Wave wave equation. Nothing in
// this file claims to be that model.
//
// ============================================================================
// Approximations (stage-1 outer, shared by GPU and CPU)
// ============================================================================
//   * Geometry only: c0..c2 FFT cascades; c3..c5 are normal-only and not part of the
//     traced/outer height.
//   * No orbital velocity. OceanSurfaceSample.Velocity is the Eulerian vertical surface
//     velocity dH/dt (finite difference with VelocityTimeStep), with zero horizontal
//     component; it is not the water particle velocity, there is no Stokes drift or
//     orbital motion. Stage 2 / FLIP supplies real velocity.
//   * The provider returns the UNPERTURBED outer field only (the same thing outerField
//     holds and FLIP respawn uses), not the local feedback eta.
//
using DivisionEngine.Components;
using EngineEnvironment = DivisionEngine.Components.Environment;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// One surface query result. <see cref="Height"/> is the world surface Y in metres
    /// (includes the mean sea-level datum); <see cref="Normal"/> is the unit world normal
    /// (Y up); <see cref="Foam"/> is the spectral fold proxy in 0..1;
    /// <see cref="Velocity"/> is the Eulerian vertical surface velocity (0, dH/dt, 0) in
    /// m/s, not an orbital water velocity.
    /// </summary>
    /// <remarks>
    /// <see cref="Fold"/> (default 0), <see cref="Jacobian"/> (default 1) and
    /// <see cref="DisplacementXZ"/> (default 0) are optional extras filled by the spectrum
    /// provider. For <see cref="SpectrumOceanSurfaceProvider"/>, <c>Foam == Fold</c>,
    /// <c>Jacobian</c> is the displacement-mapped Jacobian and
    /// <c>DisplacementXZ = worldXZ - baseXZ</c> of the displacement solve.
    /// </remarks>
    /// <param name="Normal">Unit world-space surface normal (Y up).</param>
    /// <param name="Height">World surface Y in metres, including oceanLevel.</param>
    /// <param name="Foam">Foam proxy in 0..1 (spectral fold; 0 with no source).</param>
    /// <param name="Velocity">Eulerian vertical velocity (0, dH/dt, 0) in m/s; Stage 2 replaces it with the coupled velocity.</param>
    /// <param name="Fold">Spectral fold 0..1; equal to Foam for Spectrum.</param>
    /// <param name="Jacobian">Displacement-mapped surface Jacobian J (1 for undisplaced).</param>
    /// <param name="DisplacementXZ">World XZ minus the displacement-solve base XZ in metres.</param>
    public readonly record struct OceanSurfaceSample(
        float3 Normal,
        float Height,
        float Foam,
        float3 Velocity,
        float Fold = 0f,
        float Jacobian = 1f,
        float2 DisplacementXZ = default);

    /// <summary>
    /// Narrow CPU ocean-surface query contract. Stage 1 is served by
    /// <see cref="SpectrumOceanSurfaceProvider"/> (spectral c0..c5 FFT cascades, the same
    /// unperturbed outer field as the GPU outer shader); Stage 2 can supply the
    /// Hamiltonian / DNO / FAB surface behind the same interface without touching callers.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="Sample"/> returns height, unit normal, foam proxy and velocity;
    /// <see cref="SampleHeight"/> is the cheap height-only query and <see cref="SampleSlope"/>
    /// returns the world-space height gradient <c>(dH/dx, 0, dH/dz)</c> in metres per metre
    /// (the normal is <c>normalize(-dH/dx, 1, -dH/dz)</c>).
    /// </para>
    /// <para>
    /// <c>oceanTime</c> is the ocean clock in seconds (the <c>oceanTime</c> shader uniform,
    /// i.e. world time * oceanTimeScale). World XZ are world-space metres, Y up.
    /// </para>
    /// <para>
    /// Stage-1 coupling: FLIP writes elevation target / velocity / foam through the feedback
    /// contract (column height and foam in flipHeight/foamAccum -> feedbackDrive -> Wave ->
    /// feedbackSurface), and the ocean surface pass adds that local field through its
    /// oceanSimField feedback transport. The provider returns the UNPERTURBED outer field
    /// only (the same thing outerField holds and FLIP respawn uses), not the local feedback
    /// eta. Stage 2 replaces the interim wave equation with the DNO/FAB/relaxation coupling;
    /// the FLIP writes stay elevation target/velocity/foam, and the provider contract is
    /// where the Stage-2 surface can be swapped in.
    /// </para>
    /// </remarks>
    public interface IOceanSurfaceProvider
    {
        /// <summary>Full query at world XZ and ocean clock time: unit normal, world height, foam proxy and velocity.</summary>
        OceanSurfaceSample Sample(float worldX, float worldZ, float oceanTime);

        /// <summary>World surface Y in metres at world XZ and ocean clock time (includes oceanLevel).</summary>
        float SampleHeight(float worldX, float worldZ, float oceanTime);

        /// <summary>World-space height gradient at world XZ: <c>(dH/dx, 0, dH/dz)</c> in metres per metre; normal = normalize(-x, 1, -z).</summary>
        float3 SampleSlope(float worldX, float worldZ, float oceanTime);
    }

    /// <summary>
    /// Selects the CPU ocean-surface provider. The Seascape provider is retired, so every
    /// query returns the spectral FFT-cascade provider; the factory remains as the stable
    /// entry point for gameplay/tests.
    /// </summary>
    /// <remarks>
    /// The Spectrum provider generates its FFT cascades on the CPU and caches them by
    /// oceanTime; it never reads back from the GPU. FromSettings evaluates the sea state
    /// (Environment wind / deterministic gust for Auto); FromSeaState takes an already
    /// evaluated <see cref="OceanSeaState"/> so callers can share the frame's state.
    /// </remarks>
    public static class OceanSurfaceProviderFactory
    {
        /// <summary>
        /// Creates the provider for <paramref name="settings"/> at ocean clock time
        /// <paramref name="oceanTime"/>; <paramref name="resolution"/> 0 = the settings
        /// quality tier's synthesis resolution. Throws on a null settings/environment.
        /// </summary>
        public static IOceanSurfaceProvider FromSettings(
            OceanSettings settings,
            EngineEnvironment environment,
            float oceanTime,
            int resolution = 0)
        {
            if (settings is null) throw new ArgumentNullException(nameof(settings));
            if (environment is null) throw new ArgumentNullException(nameof(environment));
            return SpectrumOceanSurfaceProvider.FromSettings(settings, environment, oceanTime, resolution);
        }

        /// <summary>
        /// Creates the provider from <paramref name="settings"/> and an already evaluated
        /// sea state (no Environment lookup); <paramref name="resolution"/> 0 = the settings
        /// quality tier's synthesis resolution. Throws on a null settings.
        /// </summary>
        public static IOceanSurfaceProvider FromSeaState(
            OceanSettings settings,
            OceanSeaState seaState,
            float oceanTime,
            int resolution = 0)
        {
            if (settings is null) throw new ArgumentNullException(nameof(settings));
            return SpectrumOceanSurfaceProvider.FromSeaState(settings, seaState, oceanTime, resolution);
        }
    }
}
