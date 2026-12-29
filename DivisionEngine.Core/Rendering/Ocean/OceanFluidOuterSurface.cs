//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Ocean Fluid Stage-1 CPU outer-surface contract and Seascape provider.
//
// ============================================================================
// What this is
// ============================================================================
// OceanFluidOuterShader.cs evaluates the unperturbed outer surface on the GPU for the
// FLIP solver and the feedback coupling. This file is the CPU twin and the gameplay /
// test surface contract:
//
//   * IOceanSurfaceProvider + OceanSurfaceSample: the narrow read API a gameplay system
//     (boat buoyancy, probes, tests) uses to ask for the ocean surface at a world XZ.
//   * SeascapeOceanSurfaceProvider: a formula-identical C# port of the GPU outer field
//     (Seascape 3-octave geometry + linear Airy residual), configured from OceanSettings
//     (plus an optional float4[] Airy field). It is what makes CPU/GPU parity testable.
//
// The surface is:
//
//     surfaceY(worldXZ, oceanTime) =
//         oceanLevel
//       + SeascapeOctaves(ToFieldXZ(worldXZ), seaTime, 3, 0) - oceanSeaMean
//       + AiryEta(worldXZ)
//
// with seaTime = oceanTime * (0.8 * 0.16 / max(oceanSeaK0, 1e-4)) (the same phase
// transport the Seascape shader uses), the ladder constants 0.75 / 1.9 / 0.22 / 0.2,
// SeedOffset, Hash21, ValueNoise, SeaOctave and the cell-centred bilinear periodic Airy
// read from OceanSeascapeShader.SampleSimField. The GPU outer shader, the CPU provider
// and the ocean trace are intended to agree; see "Parity" below.
//
// ============================================================================
// Stage 1 vs Stage 2 (why the contract exists)
// ============================================================================
// Stage 1 is Seascape + the linear Airy eWave residual as the outer surface, with an
// interim local FLIP coupling: FLIP writes elevation target / velocity / foam through the
// feedback contract (flipHeight / foamAccum -> Drive -> Wave -> feedbackSurface, see
// OceanFluidFeedbackShader.cs), and the Seascape seam adds that local eta/slope/foam.
//
// Stage 2 swaps the outer surface to the Hamiltonian / DNO / FAB / relaxation coupling
// (Wang 2026 is NOT implemented here). The plan is that the Stage-2 surface implements
// IOceanSurfaceProvider (or replaces the provider supplied to gameplay) so callers do not
// change, and the FLIP feedback writes become the elevation target, velocity and foam
// inputs of that coupling instead of the interim Drive/Wave wave equation. Nothing in
// this file claims to be that model; it is the Stage-1 reference and fallback.
//
// ============================================================================
// Approximations (stage-1 outer, shared by GPU and CPU)
// ============================================================================
//   * Geometry only: 3 Seascape octaves, mean-zero, no detail-normal octaves; the ocean
//     shader's 4/5-octave detail ladder is a normal-only LOD and is not in the traced
//     height, so it is not here either.
//   * Airy is the linear, constant-depth, non-breaking finite-depth eWave residual (Jeschke
//     & Wojtan 2023, linear branch) on a world-anchored periodic tile. It adds elevation
//     only; the "Airy" slope here is the central difference of the total height (e =
//     0.15 m), identical to the GPU outer field. The Airy foam channel is a smooth look
//     heuristic, not a breaking model.
//   * No orbital velocity. OceanSurfaceSample.Velocity is the Eulerian vertical surface
//     velocity dH/dt (finite difference with VelocityTimeStep), with zero horizontal
//     component; it is not the water particle velocity, there is no Stokes drift or
//     orbital motion, and the supplied Airy array is treated as static in time (it has no
//     time-derivative channel). Stage 2 / FLIP supplies real velocity.
//   * The Seascape field is anchored to the ocean clock only through its wave phase; the
//     CPU port is float32 like the shader. The formula is identical, but Hash21 is
//     frac(sin(dot(p, (127.1, 311.7))) * 43758.5453): its integer lattice coordinates
//     hash to hundreds-to-thousands of radians, where a 1-ULP GPU-vs-CPU trig/FMA
//     difference changes fract() completely. See "Parity" below for the measured limits.
//
// ============================================================================
// Parity with the GPU outer field
// ============================================================================
// The outer shader writes, per texel centre,
//     (world surfaceY, dH/dx, dH/dz, saturate(Airy.w))
// with slopes from central differences of the TOTAL height at e = 0.15 m. The provider
// returns the same things:
//     SampleHeight  -> world surface Y (includes oceanLevel)
//     SampleSlope   -> (dH/dx, 0, dH/dz) from the same central difference, e = 0.15 m
//     Sample / normal -> unit normal normalize(-dH/dx, 1, -dH/dz)
//     Sample.Foam   -> saturate(Airy.w) after gain (0 when no Airy field is attached)
//     Sample.Velocity -> (0, dH/dt, 0) via a central time difference (not in the GPU field)
// SeaTimeFor(oceanTime) applies the shader's seaTime transform; ComputeSeaParams mirrors
// the host's Seascape parameter derivation (0.6 * ampScale, 0.6875 * ampScale, k0 0.16,
// chop = 2.2 + 2.8 * chop01, effective wind heading, seed, level).
//
// Measured against OceanFluidOuterShader on a D3D12 harness (Release build, 2026-12-28):
//   * Smooth limits match: oceanWaveScale = 0 with an Airy field => height/slope/foam
//     match to <= 1e-5 (Airy bilinear, oceanLevel datum, e = 0.15 m slope and foam are
//     exact plumbing parity); tiny Seascape amplitude (A0 = 1e-4) => max height error
//     1.1e-4 m. Use this regime for pointwise CPU/GPU parity tests.
//   * Full Seascape at finite amplitude does NOT match pointwise even though both sides
//     run the same float32 formula; Hash21's fract(sin(...)) diverges on trig/FMA
//     rounding. Measured outerField.x vs SampleHeight:
//       seed 0, wind 0, t 0, A0 0.15, +/-6 m around origin: RMS 0.031 m, max 0.138 m
//       seed 0, wind 0, t 0, A0 0.15, +/-24 m:               RMS 0.119 m, max 0.348 m
//       default seed 1, wind 45, +/-12 m, A0 0.6:            RMS 0.351 m, max 1.331 m
//       seed 7, wind 30, +/-12 m, A0 0.96:                   RMS 0.418 m, max 1.623 m
//     Slopes follow the same field; the Airy foam channel still matches exactly because
//     it does not go through Hash21. The GPU outerField IS consistent with the rendered
//     Seascape seam (identical GPU hash); only the CPU approximation differs. Full-
//     amplitude parity tests should assert the analytic envelope
//     (|H| <= 1.5221 * ampScale - seaMean), finiteness and wave statistics instead of
//     pointwise equality.
//
using System;
using DivisionEngine.Components;
using DivisionEngine.MathLib;
using EngineEnvironment = DivisionEngine.Components.Environment;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// One surface query result. <see cref="Height"/> is the world surface Y in metres
    /// (includes <see cref="SeascapeSeaParams.OceanLevel"/>); <see cref="Normal"/> is the
    /// unit world normal (Y up); <see cref="Foam"/> is the Stage-1 Airy foam proxy in 0..1
    /// (0 when no Airy field is attached); <see cref="Velocity"/> is the Stage-1 Eulerian
    /// vertical surface velocity (0, dH/dt, 0) in m/s, not an orbital water velocity.
    /// </summary>
    /// <param name="Normal">Unit world-space surface normal (Y up).</param>
    /// <param name="Height">World surface Y in metres, including oceanLevel and the Airy residual.</param>
    /// <param name="Foam">Stage-1 Airy foam proxy in 0..1 (0 with no Airy field).</param>
    /// <param name="Velocity">Stage-1 Eulerian vertical velocity (0, dH/dt, 0) in m/s; Stage 2 replaces it with the coupled velocity.</param>
    public readonly record struct OceanSurfaceSample(float3 Normal, float Height, float Foam, float3 Velocity);

    /// <summary>
    /// Narrow CPU ocean-surface query contract. Stage 1 is served by
    /// <see cref="SeascapeOceanSurfaceProvider"/> (Seascape 3-octave + linear Airy, the
    /// same unperturbed outer surface as the GPU outer field); Stage 2 can supply the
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
    /// i.e. world time * oceanTimeScale), NOT the transported Seascape phase; the provider
    /// applies the same <c>oceanTime * (0.8 * 0.16 / k0)</c> transform as the shader. World
    /// XZ are world-space metres, Y up.
    /// </para>
    /// <para>
    /// Stage-1 coupling: FLIP writes elevation target / velocity / foam through the feedback
    /// contract (column height and foam in flipHeight/foamAccum -> feedbackDrive -> Wave ->
    /// feedbackSurface), and the Seascape seam adds that local field to the outer surface.
    /// The provider returns the UNPERTURBED outer field only (the same thing outerField
    /// holds and FLIP respawn uses), not the local feedback eta. Stage 2 replaces the
    /// interim wave equation with the DNO/FAB/relaxation coupling; the FLIP writes stay
    /// elevation target/velocity/foam, and the provider contract is where the Stage-2
    /// surface can be swapped in.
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
    /// Seascape parameter block for the Stage-1 outer surface, mirroring the values the
    /// host binds to OceanSeascapeShader / OceanFluidOuterShader. Immutable snapshot.
    /// </summary>
    /// <param name="SeaAmp0">Octave-0 amplitude in metres (0.6 * ampScale).</param>
    /// <param name="SeaMean">Mean of the 3-octave Seascape height to subtract, metres (0.6875 * ampScale).</param>
    /// <param name="SeaK0">Base wavenumber in rad/m (0.16 in the ocean path).</param>
    /// <param name="SeaChop">Seascape choppiness after the 2.2 + 2.8 * chop map (default 4.02).</param>
    /// <param name="WindDirectionDeg">Wind heading in degrees in XZ: 0 = +X, 90 = +Z.</param>
    /// <param name="Seed">Wave seed (same integer as OceanSettings.oceanSeed).</param>
    /// <param name="OceanLevel">World-Y datum of mean sea level, metres.</param>
    public readonly record struct SeascapeSeaParams(
        float SeaAmp0,
        float SeaMean,
        float SeaK0,
        float SeaChop,
        float WindDirectionDeg,
        int Seed,
        float OceanLevel)
    {
        /// <summary>Default OceanSettings manual/Off-equivalent params: A0 0.6, mean 0.6875, k0 0.16, chop 4.02, wind 45 deg, seed 1, level 0.</summary>
        public static SeascapeSeaParams Default { get; } = new SeascapeSeaParams(
            SeaAmp0: 0.6f,
            SeaMean: 0.6875f,
            SeaK0: 0.16f,
            SeaChop: 2.2f + 2.8f * 0.65f,
            WindDirectionDeg: 45f,
            Seed: 1,
            OceanLevel: 0f);
    }

    /// <summary>
    /// Stage-1 CPU Seascape outer-surface provider: a float32 port of the Seascape
    /// 3-octave geometry + linear Airy residual used by OceanSeascapeShader and
    /// OceanFluidOuterShader, with an optional world-anchored bilinear Airy field.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Configure from <see cref="OceanSettings"/> with <see cref="FromSettings(OceanSettings, float4[], int, float, float, float)"/>
    /// (manual/Off-equivalent fields), <see cref="FromSeaState"/> (an evaluated
    /// <see cref="OceanSeaState"/>), or <see cref="FromEnvironment"/> (evaluates the sea
    /// state from the active Environment and ocean clock, matching the host). The explicit
    /// constructor takes a <see cref="SeascapeSeaParams"/> directly.
    /// </para>
    /// <para>
    /// The optional Airy field is the <c>float4[]</c> layout of OceanDispersiveSimulation
    /// (index <c>z * res + x</c>, cell-centred, power-of-two resolution, periodic), exactly
    /// the buffer bound to OceanFluidOuterShader.oceanSimField. When attached, the provider
    /// keeps the array REFERENCE, so advancing the simulation updates the CPU surface
    /// without rebuilding the provider (not thread-safe against a concurrent Advance). The
    /// layer is active whenever a non-null field is supplied; pass null to mirror
    /// OceanSettings.oceanSimEnabled == false and the provider then returns an exact zero
    /// residual. The same bound clamp and gain scaling as the shader are applied.
    /// </para>
    /// <para>
    /// <b>Approximations.</b> Linear Airy residual only (no breaking, no nonlinear
    /// steepening, constant depth); 3 geometry octaves, no detail-normal octaves; slopes
    /// are central differences of the total height (e = 0.15 m), not analytic; foam is a
    /// look proxy; no orbital velocity (Velocity is only the vertical Eulerian dH/dt and
    /// the Airy array is treated as static in time). CPU/GPU parity is exact in the calm
    /// and Airy-only limits, but the full-amplitude Seascape height is not pointwise
    /// equal to the GPU field because Hash21's fract(sin(...)) amplifies trig/FMA rounding
    /// differences (measured numbers are in the file header's Parity section). See the
    /// file header for the full list.
    /// </para>
    /// <para>
    /// <b>Stage2.</b> This provider is the Stage-1 outer surface. Stage 2 replaces it with
    /// the Hamiltonian / DNO / FAB / relaxation coupled surface (Wang 2026 is not
    /// implemented here), while FLIP continues to write elevation target / velocity / foam
    /// through the feedback contract. Gameplay should keep talking to
    /// <see cref="IOceanSurfaceProvider"/>, not to this class directly.
    /// </para>
    /// </remarks>
    public sealed class SeascapeOceanSurfaceProvider : IOceanSurfaceProvider
    {
        // ----------------------------------------------------------------------------
        // Shader-mirroring constants.
        // ----------------------------------------------------------------------------

        /// <summary>Seascape anisotropic stretch of the field x axis (original 0.75).</summary>
        public const float SeaXStretch = 0.75f;

        /// <summary>Per-octave wavenumber ratio (original 1.9).</summary>
        public const float SeaFreqRatio = 1.9f;

        /// <summary>Per-octave amplitude ratio (original 0.22).</summary>
        public const float SeaAmpRatio = 0.22f;

        /// <summary>Per-octave choppiness relaxation toward 1 (original 0.2).</summary>
        public const float SeaChopBlend = 0.2f;

        /// <summary>Geometry octaves traced by the ocean and replicated here (3).</summary>
        public const int GeometryOctaves = 3;

        /// <summary>Base wavenumber the host binds (0.16 rad/m).</summary>
        public const float DefaultSeaK0 = 0.16f;

        /// <summary>Central-difference epsilon for slope / normal, metres; same as the GPU outer field.</summary>
        public const float SlopeEpsilonM = 0.15f;

        /// <summary>Central-difference step for the Eulerian vertical velocity, seconds.</summary>
        public const float VelocityTimeStep = 1f / 60f;

        /// <summary>Octave-0 amplitude per unit ampScale, metres.</summary>
        public const float SeaAmp0PerScale = 0.6f;

        /// <summary>3-octave Seascape mean per unit ampScale, metres.</summary>
        public const float SeaMeanPerScale = 0.6875f;

        // ----------------------------------------------------------------------------
        // Configuration (immutable snapshot of settings + optional Airy field reference).
        // ----------------------------------------------------------------------------

        /// <summary>Seascape parameter snapshot (amplitude, mean, k0, chop, wind heading, seed, datum).</summary>
        public SeascapeSeaParams SeaParams { get; }

        /// <summary>Optional Airy residual array (OceanDispersiveSimulation.Field layout); null = Airy off.</summary>
        public float4[]? AiryField { get; }

        /// <summary>Airy grid resolution (power of two); 0 when no Airy field is attached.</summary>
        public int AiryResolution { get; }

        /// <summary>World-anchored periodic Airy tile side in metres; 0 when no Airy field is attached.</summary>
        public float AiryDomainM { get; }

        /// <summary>|Airy eta| clamp in metres (0 = no clamp).</summary>
        public float AiryBound { get; }

        /// <summary>Per-frame gain applied to sampled Airy eta/slopes/foam (1 = unchanged).</summary>
        public float AiryGain { get; }

        /// <summary>True when an Airy field is attached (non-null, valid resolution and domain).</summary>
        public bool AiryEnabled => AiryField is not null && AiryResolution >= 2;

        /// <summary>
        /// Creates a provider from an explicit Seascape parameter block and an optional
        /// Airy field. <paramref name="airyResolution"/> defaults to 128 and must be a power
        /// of two; <paramref name="airyDomainM"/> must be positive when a field is supplied.
        /// A null field disables Airy exactly (the extra arguments are then ignored).
        /// </summary>
        /// <exception cref="ArgumentException">The Airy field is supplied with an invalid resolution, domain or length.</exception>
        public SeascapeOceanSurfaceProvider(
            SeascapeSeaParams seaParams,
            float4[]? airyField = null,
            int airyResolution = 128,
            float airyDomainM = 128f,
            float airyBound = 0f,
            float airyGain = 1f)
        {
            SeaParams = seaParams;

            if (airyField is null)
            {
                AiryField = null;
                AiryResolution = 0;
                AiryDomainM = 0f;
                AiryBound = 0f;
                AiryGain = 1f;
                return;
            }

            if (airyResolution < 2 || (airyResolution & (airyResolution - 1)) != 0)
                throw new ArgumentException("Airy resolution must be a power of two >= 2 (the shader wraps with &(res-1)).", nameof(airyResolution));
            if (!float.IsFinite(airyDomainM) || airyDomainM <= 0f)
                throw new ArgumentException("Airy domain must be a positive finite side length in metres.", nameof(airyDomainM));
            if (airyField.Length < airyResolution * airyResolution)
                throw new ArgumentException("Airy field must contain at least resolution^2 elements (z * res + x).", nameof(airyField));

            AiryField = airyField;
            AiryResolution = airyResolution;
            AiryDomainM = airyDomainM;
            AiryBound = float.IsFinite(airyBound) && airyBound > 0f ? airyBound : 0f;
            AiryGain = float.IsFinite(airyGain) ? airyGain : 1f;
        }

        // ----------------------------------------------------------------------------
        // Factories and parameter helpers.
        // ----------------------------------------------------------------------------

        /// <summary>Airy grid resolution by ocean quality tier (Low 64, Medium 128, High 256), matching the host.</summary>
        public static int AiryResolutionFor(OceanSettings.OceanQuality quality) => quality switch
        {
            OceanSettings.OceanQuality.Low => 64,
            OceanSettings.OceanQuality.High => 256,
            _ => 128,
        };

        /// <summary>
        /// Seascape phase transport: seaTime = oceanTime * (0.8 * 0.16 / max(k0, 1e-4)).
        /// Use this when comparing against the GPU <c>seaTime</c> uniform.
        /// </summary>
        public static float SeaTimeFor(float oceanTime, float seaK0)
        {
            return oceanTime * (0.8f * 0.16f / MathF.Max(seaK0, 1e-4f));
        }

        /// <summary>SeaTimeFor at the host's k0 = 0.16 (oceanTime * 0.8).</summary>
        public static float SeaTimeFor(float oceanTime) => SeaTimeFor(oceanTime, DefaultSeaK0);

        /// <summary>
        /// Seascape params from OceanSettings' manual fields, equivalent to OceanSeaStateMode.Off:
        /// amplitude scale 1, chop and wind heading straight from the settings.
        /// </summary>
        public static SeascapeSeaParams ComputeSeaParams(OceanSettings settings)
        {
            if (settings is null) throw new ArgumentNullException(nameof(settings));
            float windDeg = float.IsFinite(settings.oceanWindDirectionDeg) ? settings.oceanWindDirectionDeg : 0f;
            return BuildSeaParams(settings, 1f, windDeg, Clamp01(settings.oceanChop));
        }

        /// <summary>
        /// Seascape params from OceanSettings plus an evaluated sea state: exactly the
        /// values the host binds (amplitude scale, chop, effective wind heading).
        /// </summary>
        public static SeascapeSeaParams ComputeSeaParams(OceanSettings settings, OceanSeaState seaState)
        {
            if (settings is null) throw new ArgumentNullException(nameof(settings));
            float windDeg = float.IsFinite(seaState.WindDirDeg) ? seaState.WindDirDeg : 0f;
            return BuildSeaParams(settings, seaState.AmplitudeScale, windDeg, Clamp01(seaState.Chop));
        }

        /// <summary>
        /// Seascape params from OceanSettings plus the active Environment and ocean clock
        /// (runs OceanSeaState.Evaluate, matching the host frame's sea state).
        /// </summary>
        public static SeascapeSeaParams ComputeSeaParams(OceanSettings settings, EngineEnvironment environment, float oceanTime)
        {
            if (settings is null) throw new ArgumentNullException(nameof(settings));
            if (environment is null) throw new ArgumentNullException(nameof(environment));
            return ComputeSeaParams(settings, OceanSeaState.Evaluate(settings, environment, oceanTime));
        }

        /// <summary>
        /// Provider from OceanSettings' manual/Off-equivalent fields plus an optional Airy
        /// field. Airy resolution defaults to the tier's resolution and the domain to
        /// settings.oceanSimDomainM; pass null <paramref name="airyField"/> for no Airy.
        /// </summary>
        public static SeascapeOceanSurfaceProvider FromSettings(
            OceanSettings settings,
            float4[]? airyField = null,
            int airyResolution = 0,
            float airyDomainM = 0f,
            float airyBound = 0f,
            float airyGain = 1f)
        {
            if (settings is null) throw new ArgumentNullException(nameof(settings));
            SeascapeSeaParams para = ComputeSeaParams(settings);
            int res = airyResolution > 0 ? airyResolution : AiryResolutionFor(settings.oceanQuality);
            float domain = airyDomainM > 0f ? airyDomainM : settings.oceanSimDomainM;
            return new SeascapeOceanSurfaceProvider(para, airyField, res, domain, airyBound, airyGain);
        }

        /// <summary>Provider from OceanSettings plus an evaluated sea state (Auto sea-state path).</summary>
        public static SeascapeOceanSurfaceProvider FromSeaState(
            OceanSettings settings,
            OceanSeaState seaState,
            float4[]? airyField = null,
            int airyResolution = 0,
            float airyDomainM = 0f,
            float airyBound = 0f,
            float airyGain = 1f)
        {
            if (settings is null) throw new ArgumentNullException(nameof(settings));
            SeascapeSeaParams para = ComputeSeaParams(settings, seaState);
            int res = airyResolution > 0 ? airyResolution : AiryResolutionFor(settings.oceanQuality);
            float domain = airyDomainM > 0f ? airyDomainM : settings.oceanSimDomainM;
            return new SeascapeOceanSurfaceProvider(para, airyField, res, domain, airyBound, airyGain);
        }

        /// <summary>Provider from OceanSettings, the active Environment and ocean clock (evaluates the sea state).</summary>
        public static SeascapeOceanSurfaceProvider FromEnvironment(
            OceanSettings settings,
            EngineEnvironment environment,
            float oceanTime,
            float4[]? airyField = null,
            int airyResolution = 0,
            float airyDomainM = 0f,
            float airyBound = 0f,
            float airyGain = 1f)
        {
            if (settings is null) throw new ArgumentNullException(nameof(settings));
            if (environment is null) throw new ArgumentNullException(nameof(environment));
            SeascapeSeaParams para = ComputeSeaParams(settings, environment, oceanTime);
            int res = airyResolution > 0 ? airyResolution : AiryResolutionFor(settings.oceanQuality);
            float domain = airyDomainM > 0f ? airyDomainM : settings.oceanSimDomainM;
            return new SeascapeOceanSurfaceProvider(para, airyField, res, domain, airyBound, airyGain);
        }

        // ----------------------------------------------------------------------------
        // IOceanSurfaceProvider.
        // ----------------------------------------------------------------------------

        /// <summary>World surface Y in metres at world XZ and ocean clock time (includes oceanLevel).</summary>
        public float SampleHeight(float worldX, float worldZ, float oceanTime)
        {
            return HeightAt(new float2(worldX, worldZ), SeaTimeFor(oceanTime, SeaParams.SeaK0));
        }

        /// <summary>
        /// World-space height gradient <c>(dH/dx, 0, dH/dz)</c> in metres per metre from
        /// central differences of the total height with e = 0.15 m (the same difference
        /// the GPU outer field writes). Normal = normalize(-x, 1, -z).
        /// </summary>
        public float3 SampleSlope(float worldX, float worldZ, float oceanTime)
        {
            return SlopeAt(new float2(worldX, worldZ), SeaTimeFor(oceanTime, SeaParams.SeaK0));
        }

        /// <summary>Unit world normal at world XZ (Y up) from the central-difference slope.</summary>
        public float3 SampleNormal(float worldX, float worldZ, float oceanTime)
        {
            return NormalFromSlope(SampleSlope(worldX, worldZ, oceanTime));
        }

        /// <summary>
        /// Full surface query: unit normal, world height, Airy foam proxy (0 with no Airy
        /// field) and Eulerian vertical velocity (0, dH/dt, 0) in m/s, with the time
        /// derivative taken in the ocean clock (oceanTime +/- VelocityTimeStep). The Airy
        /// array is treated as static in time, so velocity comes from the Seascape wave
        /// phase only.
        /// </summary>
        public OceanSurfaceSample Sample(float worldX, float worldZ, float oceanTime)
        {
            float2 worldXZ = new float2(worldX, worldZ);
            float seaTime = SeaTimeFor(oceanTime, SeaParams.SeaK0);

            float height = HeightAt(worldXZ, seaTime);
            float3 slope = SlopeAt(worldXZ, seaTime);
            float3 normal = NormalFromSlope(slope);
            float foam = Clamp01(SampleAiry(worldXZ).w);

            // Eulerian vertical surface velocity: central difference in the OCEAN CLOCK
            // (oceanTime +/- VelocityTimeStep), so the seaTime transport factor is included
            // and the result is dH/d(oceanTime) in m/s. Differentiate the height above the
            // datum: oceanLevel cancels analytically, and leaving it out avoids float
            // cancellation when the datum is large.
            float vdt = VelocityTimeStep;
            float seaTimeBefore = SeaTimeFor(oceanTime - vdt, SeaParams.SeaK0);
            float seaTimeAfter = SeaTimeFor(oceanTime + vdt, SeaParams.SeaK0);
            float hBefore = WaveHeightAt(worldXZ, seaTimeBefore);
            float hAfter = WaveHeightAt(worldXZ, seaTimeAfter);
            float verticalVelocity = (hAfter - hBefore) / (2f * vdt);

            return new OceanSurfaceSample(normal, height, foam, new float3(0f, verticalVelocity, 0f));
        }

        // ----------------------------------------------------------------------------
        // Total height / slope helpers (shared by every query).
        // ----------------------------------------------------------------------------

        /// <summary>Height of the outer surface above the ocean datum: mean-zero 3-octave Seascape + bilinear Airy eta.</summary>
        private float WaveHeightAt(float2 worldXZ, float seaTime)
        {
            return SeascapeGeometry(worldXZ, seaTime) + SampleAiry(worldXZ).x;
        }

        /// <summary>Total world surface Y: oceanLevel + mean-zero 3-octave Seascape + bilinear Airy eta.</summary>
        private float HeightAt(float2 worldXZ, float seaTime)
        {
            return SeaParams.OceanLevel + WaveHeightAt(worldXZ, seaTime);
        }

        /// <summary>
        /// Central-difference slope of the total height at e = 0.15 m, as (dH/dx, 0, dH/dz).
        /// Differentiates the height above the datum (mathematically the same as the total
        /// height since oceanLevel is constant; avoids float cancellation for large datums).
        /// </summary>
        private float3 SlopeAt(float2 worldXZ, float seaTime)
        {
            const float e = SlopeEpsilonM;
            float hL = WaveHeightAt(worldXZ + new float2(-e, 0f), seaTime);
            float hR = WaveHeightAt(worldXZ + new float2(e, 0f), seaTime);
            float hD = WaveHeightAt(worldXZ + new float2(0f, -e), seaTime);
            float hU = WaveHeightAt(worldXZ + new float2(0f, e), seaTime);
            float inv2e = 1f / (2f * e);
            return new float3((hR - hL) * inv2e, 0f, (hU - hD) * inv2e);
        }

        /// <summary>Unit normal from a (dH/dx, 0, dH/dz) gradient: normalize(-dH/dx, 1, -dH/dz).</summary>
        private static float3 NormalFromSlope(float3 slope)
        {
            return math.normalize(new float3(-slope.x, 1f, -slope.z));
        }

        // ----------------------------------------------------------------------------
        // Seascape geometry, ported literally from OceanSeascapeShader.cs (float32).
        // ----------------------------------------------------------------------------

        /// <summary>Seed-derived world-XZ domain offset in the wind frame (metres).</summary>
        private float2 SeedOffset()
        {
            float s = (float)(SeaParams.Seed & 1023);
            return new float2(s * 0.61803f, s * 0.38197f) * 9f;
        }

        /// <summary>
        /// Rotate world XZ into the wind frame (the field's +y axis runs downwind) and add
        /// the seed offset. Proper rotation: (x,z) -> (x*s - z*c, x*c + z*s).
        /// </summary>
        private float2 ToFieldXZ(float2 worldXZ)
        {
            float rad = SeaParams.WindDirectionDeg * 0.017453292f;
            float c = MathF.Cos(rad);
            float s = MathF.Sin(rad);
            float2 f = new float2(worldXZ.x * s - worldXZ.y * c, worldXZ.x * c + worldXZ.y * s);
            return f + SeedOffset();
        }

        /// <summary>Seascape sin-hash lattice corner: frac(sin(dot(p,(127.1,311.7))) * 43758.5453123).</summary>
        private static float Hash21(float2 p)
        {
            float h = p.x * 127.1f + p.y * 311.7f;
            return Frac(MathF.Sin(h) * 43758.5453123f);
        }

        /// <summary>Seascape value noise: scalar in [-1,1] with a cubic-smoothstep interpolant.</summary>
        private static float ValueNoise(float2 p)
        {
            float2 i = new float2(MathF.Floor(p.x), MathF.Floor(p.y));
            float2 f = p - i;
            float2 u = f * f * (new float2(3f, 3f) - 2f * f);
            float a = Hash21(i);
            float b = Hash21(i + new float2(1f, 0f));
            float c = Hash21(i + new float2(0f, 1f));
            float d = Hash21(i + new float2(1f, 1f));
            float x0 = Lerp(a, b, u.x);
            float x1 = Lerp(c, d, u.x);
            return -1f + 2f * Lerp(x0, x1, u.y);
        }

        /// <summary>
        /// One Seascape sea octave: value-noise domain warp, ridge-product profile
        /// 1 - (w.x*w.y)^0.65, sharpened by the octave's choppiness. Returns 0..1.
        /// </summary>
        private static float SeaOctave(float2 uv, float choppy)
        {
            float warp = ValueNoise(uv);
            uv = uv + new float2(warp, warp);
            float wvx = 1f - MathF.Abs(MathF.Sin(uv.x));
            float wvy = 1f - MathF.Abs(MathF.Sin(uv.y));
            float swx = MathF.Abs(MathF.Cos(uv.x));
            float swy = MathF.Abs(MathF.Cos(uv.y));
            wvx = Lerp(wvx, swx, wvx);
            wvy = Lerp(wvy, swy, wvy);
            float p = Saturate(wvx * wvy);
            float ridge = Saturate(1f - MathF.Pow(p, 0.65f));
            return MathF.Pow(ridge, MathF.Max(choppy, 0.01f));
        }

        /// <summary>
        /// Raw Seascape octave sum (before mean subtraction and before any Airy eta),
        /// literal port of OceanSeascapeShader.SeascapeOctaves. The provider always calls
        /// it with 3 octaves and footprintM = 0 (the traced geometry LOD).
        /// </summary>
        private float SeascapeOctaves(float2 fieldXZ, float seaTime, int octaves, float footprintM)
        {
            float2 uv = new float2(fieldXZ.x * SeaXStretch, fieldXZ.y);
            float freq = SeaParams.SeaK0;
            float amp = SeaParams.SeaAmp0;
            float chop = SeaParams.SeaChop;
            float wavelength = 6.2831853f / MathF.Max(SeaParams.SeaK0, 1e-4f);
            float h = 0f;
            for (int i = 0; i < 8; i++)
            {
                if (i >= octaves) break;
                float2 phase = new float2(seaTime, seaTime);
                float d = SeaOctave((uv + phase) * freq, chop)
                        + SeaOctave((uv - phase) * freq, chop);
                float octaveWeight = 1f;
                if (footprintM > 0f && i >= 2)
                    octaveWeight = 1f - Smoothstep(0.16f, 0.60f,
                        footprintM / MathF.Max(wavelength, 1e-3f));
                h += d * amp * octaveWeight;
                uv = new float2(1.6f * uv.x - 1.2f * uv.y, 1.2f * uv.x + 1.6f * uv.y);
                freq *= SeaFreqRatio;
                amp *= SeaAmpRatio;
                chop = Lerp(chop, 1f, SeaChopBlend);
                wavelength *= 0.2631579f; // 1 / 3.8 effective phase scale per octave
            }
            return h;
        }

        /// <summary>Traced Seascape height (3 octaves, mean-zero) in metres above oceanLevel.</summary>
        private float SeascapeGeometry(float2 worldXZ, float seaTime)
        {
            return SeascapeOctaves(ToFieldXZ(worldXZ), seaTime, GeometryOctaves, 0f) - SeaParams.SeaMean;
        }

        // ----------------------------------------------------------------------------
        // Airy residual sampling, ported literally from OceanSeascapeShader.SampleSimField.
        // ----------------------------------------------------------------------------

        /// <summary>
        /// Cell-centred bilinear periodic read of the Airy field at world XZ: same mapping,
        /// power-of-two wrap, bound clamp and gain scaling as the GPU SampleSimField. The
        /// array is world-anchored, so world XZ is sampled directly. Exactly zero when no
        /// field is attached.
        /// </summary>
        private float4 SampleAiry(float2 worldXZ)
        {
            float4[]? field = AiryField;
            int res = AiryResolution;
            if (field is null || res < 2) return new float4(0f);

            float invDomain = 1f / MathF.Max(AiryDomainM, 1e-3f);
            float fx = worldXZ.x * invDomain * (float)res - 0.5f;
            float fz = worldXZ.y * invDomain * (float)res - 0.5f;
            float bx = MathF.Floor(fx);
            float bz = MathF.Floor(fz);
            float tx = fx - bx;
            float tz = fz - bz;
            int ix = (int)bx;
            int iz = (int)bz;
            int mask = res - 1;
            int x0 = ix & mask;
            int x1 = (ix + 1) & mask;
            int z0 = iz & mask;
            int z1 = (iz + 1) & mask;
            float4 c00 = field[z0 * res + x0];
            float4 c10 = field[z0 * res + x1];
            float4 c01 = field[z1 * res + x0];
            float4 c11 = field[z1 * res + x1];
            float4 a = Lerp4(c00, c10, tx);
            float4 b = Lerp4(c01, c11, tx);
            float4 s = Lerp4(a, b, tz);
            if (AiryBound > 0f) s.x = Math.Clamp(s.x, -AiryBound, AiryBound);
            if (AiryGain != 1f)
            {
                s.x *= AiryGain;
                s.y *= AiryGain;
                s.z *= AiryGain;
                s.w = Saturate(s.w * AiryGain);
            }
            return s;
        }

        // ----------------------------------------------------------------------------
        // Small float helpers that mirror the HLSL intrinsics used by the shader.
        // ----------------------------------------------------------------------------

        private static float Frac(float x) => x - MathF.Floor(x);
        private static float Lerp(float a, float b, float t) => a + (b - a) * t;
        private static float4 Lerp4(float4 a, float4 b, float t) =>
            new float4(a.x + (b.x - a.x) * t, a.y + (b.y - a.y) * t,
                a.z + (b.z - a.z) * t, a.w + (b.w - a.w) * t);
        private static float Saturate(float x) => x < 0f ? 0f : (x > 1f ? 1f : x);
        private static float Clamp01(float x) => float.IsFinite(x) ? Saturate(x) : 0f;
        private static float Smoothstep(float edge0, float edge1, float x)
        {
            float t = Saturate((x - edge0) / (edge1 - edge0));
            return t * t * (3f - 2f * t);
        }

        /// <summary>Mirrors the host's Seascape parameter derivation from settings and an amplitude scale.</summary>
        private static SeascapeSeaParams BuildSeaParams(OceanSettings settings, float amplitudeScale, float windDeg, float chop01)
        {
            // Same order as RenderPipeline.OceanRebuild: A0 = 0.6 * (Hs / 1.2) * waveScale * seaStateAmpScale;
            // mean = 0.6875 * ampScale; chop = 2.2 + 2.8 * chop01; k0 = 0.16.
            float ampScale = settings.oceanWaveScale * (settings.oceanWaveHeight / 1.2f) * amplitudeScale;
            if (!float.IsFinite(ampScale) || ampScale < 0f) ampScale = 0f;
            float seaAmp0 = SeaAmp0PerScale * ampScale;
            float seaMean = SeaMeanPerScale * ampScale;
            float seaChop = 2.2f + 2.8f * chop01;
            return new SeascapeSeaParams(
                seaAmp0,
                seaMean,
                DefaultSeaK0,
                seaChop,
                windDeg,
                settings.oceanSeed,
                settings.oceanLevel);
        }
    }
}
