//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// OceanDispersiveSimulation: bounded CPU spectral Airy/eWave residual layer for the
// Seascape world-space ocean rebuild. This is the linear, finite-depth, constant-depth
// surface-wave branch of Jeschke & Wojtan, "Generalizing Shallow Water Simulations with
// Dispersive Surface Waves", ACM TOG 42(4), 2023: Eq. 2 dispersion, and the eWave update
// of Algorithm 2 reduced to its exact exponential (spectral) form.
//
// This is NOT the paper's split bulk-SWE model. There is no depth-dependent diffusion
// decomposition, no staggered flux state, no finite-volume height reconstruction, no
// transport, no wet/dry, no flooding, no wave breaking and no wind forcing. The Seascape
// field is the background; this class is only an additive residual R, evaluated at the
// origin of the same world XZ plane.
//
using System;
using System.Runtime.CompilerServices;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// Immutable parameter block accepted by <see cref="OceanDispersiveSimulation.Reset(in OceanDispersiveConfig)"/>.
    /// The values are the same six arguments as the scalar Reset overload, so a host can keep
    /// one signature for change detection. Defaults match: resolution 128, 128 m tile, 8 m
    /// depth, 0.25 m RMS, seed 1337 and a 45 degree wind heading (0 = +X, 90 = +Z).
    /// </summary>
    public readonly record struct OceanDispersiveConfig(
        int Resolution = 128,
        float DomainM = 128f,
        float DepthM = 8f,
        float AmplitudeM = 0.25f,
        int Seed = 1337,
        float WindDirDeg = 45f)
    {
        /// <summary>The default configuration used by the parameterless constructor.</summary>
        public static OceanDispersiveConfig Default => new OceanDispersiveConfig();
    }

    /// <summary>
    /// CPU spectral Airy/eWave residual for the world-space Seascape ocean: a tile-periodic,
    /// bounded, linear finite-depth dispersive wave field that is added on top of Seascape.
    /// </summary>
    /// <remarks>
    /// <para><b>What this is.</b> A 2-D Fourier state of complex surface elevation amplitudes
    /// <c>etaHat(k)</c> at integer wave vectors <c>k = 2*pi*(nx, nz)/DomainM</c>. Each mode is a
    /// linear Airy wave with finite-depth dispersion
    /// <c>omega(k) = sqrt(g |k| tanh(|k| DepthM))</c> (Eq. 2, Jeschke &amp; Wojtan 2023) and g = 9.81,
    /// advanced by the exact phase factor <c>exp(-i omega(k) t)</c> (the exponential k-space
    /// eWave update of Algorithm 2). The field at time t is rebuilt by inverse 2-D FFT:
    /// eta and its exact spectral derivatives d eta/dx, d eta/dz and the spectral
    /// Laplacian are all obtained from the same <c>etaHat</c> in one reconstruction pass.
    /// </para>
    /// <para><b>What this is not.</b> It is not the paper's split SWE scheme: there is
    /// no low/high-frequency decomposition (Eqs. 11-13), no bulk SWE step (Eqs. 18-20),
    /// no staggered flux state q, no finite-volume height reconstruction from flux
    /// divergence (Eqs. 8/17; the state here is the elevation only), no transport, no wet/dry,
    /// no flooding or run-up and no breaking. The paper's beta correction (Eq. 27, App. B)
    /// cancels the error of mixing a spectral gradient with a finite-volume divergence; this
    /// solver uses the exact spectral gradient and spectral divergence, so beta == 1 and no
    /// correction is applied. There are no depth bands: the single constant DepthM is exact
    /// for every mode. It is the linear, constant-depth eWave branch only.</para>
    /// <para><b>World anchoring.</b> The tile is fixed at world XZ origin (0, 0) and covers
    /// <c>[0, DomainM) x [0, DomainM)</c> (world X = x axis, world Z = z axis; +Y up).
    /// <c>Field[z*Resolution + x]</c> is the value at the cell centre
    /// <c>((x + 0.5)*dx, (z + 0.5)*dx)</c>, dx = DomainM/Resolution. The tile is periodic;
    /// a caller sampling world coordinates should map u = worldXZ/DomainM and use
    /// <see cref="SamplePeriodic(float, float)"/> (cell-centred bilinear, wrapping).
    /// <see cref="EdgeWindow"/> is an optional smooth edge window; <b>no window or taper is
    /// baked into Field</b>.</para>
    /// <para><b>Initial condition.</b> Reset builds a deterministic, zero-mean, band-limited
    /// directional random spectral field (one wavevector per +/- pair, random phase from an
    /// integer hash of Seed, nx, nz; amplitude weighted by a log-normal band around 16 m and a
    /// Gaussian directional spread about WindDirDeg). Modes are restricted to wavelengths
    /// ~6-48 m and to |n| &lt;= Resolution/4 (Nyquist/2), so the surface stays smooth. The
    /// realised RMS is normalised to AmplitudeM. The field is rich immediately at t = 0 and
    /// dephases with the finite-depth dispersion over time (the visible dispersive
    /// interference).</para>
    /// <para><b>Safety bounds.</b> <see cref="HeightBound"/> is the actual max |eta| of the
    /// current field plus a margin (>= 0.05 m). Reset and Advance also apply a depth guard:
    /// if max |eta| would exceed DepthM/4 the whole spectrum is scaled down (a safety limiter,
    /// not physics). At default settings it does not engage. AmplitudeM == 0 yields an exact
    /// all-zero field and HeightBound == 0; Advance is then an exact no-op on Field.</para>
    /// <para><b>Foam.</b> Field.w is a cheap smooth heuristic proxy from slope, crest
    /// curvature (-Laplacian) and an energy-like combination, in 0..1. It is a look heuristic,
    /// not a breaking model: the paper models no breaking and this solver claims none.</para>
    /// <para><b>Stability and cost.</b> Each mode is a unit-modulus rotation, so the linear
    /// update is unconditionally stable for any dt. Advance clamps dt to [0, 0.1] s; the phase
    /// is evaluated as omega*ElapsedSeconds in double precision, so the state at a given time
    /// is independent of step subdivision and does not accumulate rotation error. Advance
    /// performs no managed allocations. At Resolution 128 the two complex 2-D inverse FFTs plus
    /// the readout run in the low milliseconds on a Ryzen 5 5600X in Release. Not thread-safe.
    /// </para>
    /// </remarks>
    public sealed class OceanDispersiveSimulation
    {
        // ------------------------------------------------------------------------------------
        // Public constants and defaults.
        // ------------------------------------------------------------------------------------

        /// <summary>Gravity used by the dispersion relation, m/s^2 (same value as OceanGenera).</summary>
        public const float Gravity = 9.81f;

        /// <summary>Default tile resolution (power of two; 64, 128 and 256 are the supported set).</summary>
        public const int DefaultResolution = 128;

        /// <summary>Default tile side in metres.</summary>
        public const float DefaultDomainM = 128f;

        /// <summary>Default still-water depth in metres.</summary>
        public const float DefaultDepthM = 8f;

        /// <summary>Default target RMS elevation in metres.</summary>
        public const float DefaultAmplitudeM = 0.25f;

        /// <summary>Default deterministic seed.</summary>
        public const int DefaultSeed = 1337;

        /// <summary>Default wind heading in degrees: 0 = +X, 90 = +Z.</summary>
        public const float DefaultWindDirDeg = 45f;

        /// <summary>Largest dt accepted by Advance, seconds. Larger values are clamped to this.</summary>
        public const float MaxAdvanceDt = 0.1f;

        /// <summary>Minimum HeightBound margin above the measured max |eta|, metres.</summary>
        public const float HeightMarginM = 0.05f;

        /// <summary>Nominal shortest wavelength of the initial spectrum, metres.</summary>
        public const float NominalMinWavelengthM = 6f;

        /// <summary>Nominal longest wavelength of the initial spectrum, metres.</summary>
        public const float NominalMaxWavelengthM = 48f;

        // ------------------------------------------------------------------------------------
        // Tuning constants for the initial spectrum (deterministic; not part of the contract).
        // ------------------------------------------------------------------------------------

        private const double TwoPi = 6.28318530717958647692;
        private const double PeakWavelengthM = 16.0;
        private const double LogWavelengthSigma = 0.60;
        private const double DirectionSigmaRad = 0.3490658503988659; // 20 degrees
        private const double ModeWeightCutoff = 1.0e-3;

        private const float DepthCeilingFraction = 0.25f; // |eta| < DepthM/4
        private const float DepthGuardStart = 0.90f;
        private const float DepthGuardTarget = 0.85f;

        // Foam heuristic thresholds/weights: dimensionless multiples of the reset-invariant
        // RMS slope, RMS crest curvature and mean energy proxy. Kept conservative: foam marks
        // only the steepest upper tail and never claims breaking.
        private const float FoamSlopeOnset = 1.0f;
        private const float FoamSlopeFull = 2.0f;
        private const float FoamCurvatureOnset = 1.0f;
        private const float FoamCurvatureFull = 2.0f;
        private const float FoamEnergyOnset = 1.2f;
        private const float FoamEnergyFull = 2.4f;
        private const float FoamWeightSlope = 0.55f;
        private const float FoamWeightCurvature = 0.30f;
        private const float FoamWeightEnergy = 0.15f;

        // ------------------------------------------------------------------------------------
        // Public state (see the class remarks for the exact contract).
        // ------------------------------------------------------------------------------------

        /// <summary>Tile resolution: a power of two (default 128; 64/128/256 supported).</summary>
        public int Resolution { get; private set; } = DefaultResolution;

        /// <summary>Tile side length in metres (default 128).</summary>
        public float DomainM { get; private set; } = DefaultDomainM;

        /// <summary>Still-water depth in metres used by the Airy dispersion (default 8).</summary>
        public float DepthM { get; private set; } = DefaultDepthM;

        /// <summary>Effective target RMS elevation in metres (default 0.25). Reduced only when the
        /// DepthM/4 ceiling guard has to scale the spectrum at Reset.</summary>
        public float AmplitudeM { get; private set; } = DefaultAmplitudeM;

        /// <summary>Seed passed to the last Reset.</summary>
        public int Seed { get; private set; } = DefaultSeed;

        /// <summary>Wind heading in degrees, normalised to [0, 360): 0 = +X, 90 = +Z.</summary>
        public float WindDirDeg { get; private set; } = DefaultWindDirDeg;

        /// <summary>
        /// max |eta| of the current field plus a safe margin (>= 0.05 m); 0 when the field is
        /// exactly zero. Recomputed by Reset and every Advance from the actual reconstructed
        /// field, not from an analytic worst-case bound.
        /// </summary>
        public float HeightBound { get; private set; }

        /// <summary>
        /// Current residual field, length Resolution*Resolution, index = z*Resolution + x.
        /// x = eta (m), y = d eta/dx (m/m), z = d eta/dz (m/m), w = foam proxy 0..1.
        /// The value at index (x, z) is at the cell centre ((x+0.5)*dx, (z+0.5)*dx).
        /// The reference is stable while Resolution is unchanged; Reset rewrites it in place.
        /// </summary>
        public float4[] Field { get; private set; } = new float4[DefaultResolution * DefaultResolution];

        /// <summary>True after a successful Reset (a valid field exists).</summary>
        public bool Initialized { get; private set; }

        /// <summary>Measured max |eta| of the current field (m); 0 for the zero field.</summary>
        public float CurrentMaxAbsEtaM { get; private set; }

        /// <summary>Measured RMS of the current eta field (m); 0 for the zero field.</summary>
        public float CurrentRmsEtaM { get; private set; }

        /// <summary>Simulation time in seconds since the last Reset (clamped Advance sum).</summary>
        public double ElapsedSeconds => _elapsedSeconds;

        /// <summary>Shortest wavelength present in the initial spectrum, metres (0 before Reset).</summary>
        public float WavelengthMinM { get; private set; }

        /// <summary>Longest wavelength present in the initial spectrum, metres (0 before Reset).</summary>
        public float WavelengthMaxM { get; private set; }

        /// <summary>Number of Fourier modes (one per +/- wavevector pair) currently in the state.</summary>
        public int ModeCount { get; private set; }

        /// <summary>Cell size DomainM / Resolution in metres (uniform on both axes).</summary>
        public float CellSizeM => DomainM / Resolution;

        /// <summary>Current parameter block (after sanitising and effective AmplitudeM).</summary>
        public OceanDispersiveConfig Config => new OceanDispersiveConfig(Resolution, DomainM, DepthM, AmplitudeM, Seed, WindDirDeg);

        // ------------------------------------------------------------------------------------
        // Private state. All large arrays are allocated in Reset and reused by every Advance.
        // ------------------------------------------------------------------------------------

        private int _n;
        private int _nSquared;
        private float _dx;
        private double _elapsedSeconds;
        private float _depthCeiling;
        private float _requestedAmplitude;

        // FFT tables for the unnormalised, sign +1 (inverse) radix-2 transform.
        private float[] _fftCos = Array.Empty<float>();
        private float[] _fftSin = Array.Empty<float>();
        private int[] _bitRev = Array.Empty<int>();

        // Sparse spectral state: one entry per +/- wavevector pair (the -k coefficient is
        // always the complex conjugate of +k). _modePhase also carries the half-cell shift
        // that puts the sampled nodes at cell centres.
        private int[] _modePlus = Array.Empty<int>();
        private int[] _modeMinus = Array.Empty<int>();
        private float[] _modeKx = Array.Empty<float>();
        private float[] _modeKz = Array.Empty<float>();
        private float[] _modeK2 = Array.Empty<float>();
        private float[] _modeAmp = Array.Empty<float>();
        private double[] _modePhase = Array.Empty<double>();
        private double[] _modeOmega = Array.Empty<double>();

        // Reconstruction scratch. ReA/ImA become (eta, d eta/dx); ReB/ImB become
        // (d eta/dz, Laplacian eta) after the two packed inverse FFTs.
        private float[] _specReA = Array.Empty<float>();
        private float[] _specImA = Array.Empty<float>();
        private float[] _specReB = Array.Empty<float>();
        private float[] _specImB = Array.Empty<float>();

        // Foam normalisation references derived from the active spectrum at Reset.
        private float _foamSlopeInv;
        private float _foamCurvatureInv;
        private float _foamEnergyInv;
        private float _kRefSquared;

        // ------------------------------------------------------------------------------------
        // Construction.
        // ------------------------------------------------------------------------------------

        /// <summary>
        /// Creates an uninitialised instance whose configuration properties hold the documented
        /// defaults and whose Field is a zero-filled 128^2 array. Call <see cref="Reset(int, float, float, float, int, float)"/>
        /// (or the config overload) before reading a field or calling Advance.
        /// </summary>
        public OceanDispersiveSimulation()
        {
        }

        /// <summary>Creates an instance and immediately initialises it with <paramref name="config"/>.</summary>
        public OceanDispersiveSimulation(in OceanDispersiveConfig config) : this()
        {
            Reset(config);
        }

        // ------------------------------------------------------------------------------------
        // Reset.
        // ------------------------------------------------------------------------------------

        /// <summary>Initialises (or re-initialises) the deterministic field for the given tile, depth, amplitude, seed and wind heading.</summary>
        /// <param name="resolution">Power of two; rounded to the nearest supported power of two in [16, 512] (default 128).</param>
        /// <param name="domainM">Tile side in metres; finite value clamped to [4, 4096] (default 128).</param>
        /// <param name="depthM">Still-water depth in metres; finite positive value clamped to [0.05, 1024] (default 8).</param>
        /// <param name="amplitudeM">Target RMS eta in metres; finite non-negative (default 0.25); 0 gives an exact zero field.</param>
        /// <param name="seed">Integer seed for the deterministic phase hash.</param>
        /// <param name="windDirDeg">Wind heading in degrees (0 = +X, 90 = +Z); finite, wrapped to [0, 360).</param>
        public void Reset(
            int resolution = DefaultResolution,
            float domainM = DefaultDomainM,
            float depthM = DefaultDepthM,
            float amplitudeM = DefaultAmplitudeM,
            int seed = DefaultSeed,
            float windDirDeg = DefaultWindDirDeg)
        {
            int n = SanitizeResolution(resolution);
            float domain = SanitizeDomain(domainM);
            float depth = SanitizeDepth(depthM);
            float requestedAmplitude = SanitizeAmplitude(amplitudeM);
            float wind = SanitizeWindDirection(windDirDeg);

            Resolution = n;
            DomainM = domain;
            DepthM = depth;
            Seed = seed;
            WindDirDeg = wind;
            _requestedAmplitude = requestedAmplitude;

            _n = n;
            _nSquared = n * n;
            _dx = domain / n;
            _depthCeiling = DepthCeilingFraction * depth;
            _elapsedSeconds = 0.0;

            EnsureBuffers();
            BuildFftTables();
            BuildModes();

            if (requestedAmplitude <= 0f || ModeCount == 0)
            {
                MakeZeroField();
                AmplitudeM = 0f;
                WavelengthMinM = 0f;
                WavelengthMaxM = 0f;
                Initialized = true;
                return;
            }

            RecomputeMomentRefs();
            ReconstructField(0.0);

            // Depth guard at Reset: keep |eta| comfortably below DepthM/4. For defaults this
            // does not engage (max|eta| is ~1 m against a 2 m ceiling).
            bool reduced = false;
            for (int guard = 0; guard < 3 && CurrentMaxAbsEtaM > DepthGuardStart * _depthCeiling; guard++)
            {
                float scale = (DepthGuardTarget * _depthCeiling) / CurrentMaxAbsEtaM;
                ScaleAmplitudes(scale);
                RecomputeMomentRefs();
                ReconstructField(0.0);
                reduced = true;
            }

            AmplitudeM = reduced ? CurrentRmsEtaM : requestedAmplitude;
            WavelengthMinM = domain / MaxIncludedHarmonic();
            WavelengthMaxM = domain / MinIncludedHarmonic();
            Initialized = true;
        }

        /// <summary>Convenience overload accepting an <see cref="OceanDispersiveConfig"/>.</summary>
        public void Reset(in OceanDispersiveConfig config)
        {
            Reset(config.Resolution, config.DomainM, config.DepthM, config.AmplitudeM, config.Seed, config.WindDirDeg);
        }

        // ------------------------------------------------------------------------------------
        // Advance.
        // ------------------------------------------------------------------------------------

        /// <summary>
        /// Advances the exact spectral phase by <paramref name="dt"/> seconds and rebuilds
        /// Field, slopes, foam and HeightBound. dt is clamped to [0, 0.1]; non-finite and
        /// non-positive dt are ignored. No allocations. Safe to call before Reset (no-op).
        /// </summary>
        /// <param name="dt">Elapsed time in seconds, typically 1/60.</param>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void Advance(float dt)
        {
            if (!Initialized) return;
            if (float.IsNaN(dt) || dt <= 0f) return;
            if (dt > MaxAdvanceDt) dt = MaxAdvanceDt;

            _elapsedSeconds += dt;

            if (ModeCount == 0)
            {
                // AmplitudeM == 0 (or an empty band): the exact zero field stays exactly zero.
                HeightBound = 0f;
                return;
            }

            ReconstructField(_elapsedSeconds);

            // Depth guard during evolution: only a safety net for extreme amplitudes. When it
            // engages, the whole spectrum is scaled down uniformly and the field is rebuilt.
            for (int guard = 0; guard < 3 && CurrentMaxAbsEtaM > _depthCeiling; guard++)
            {
                float scale = (DepthGuardTarget * _depthCeiling) / CurrentMaxAbsEtaM;
                ScaleAmplitudes(scale);
                RecomputeMomentRefs();
                ReconstructField(_elapsedSeconds);
            }
        }

        /// <summary>
        /// Sets the exact linear-phase clock at <paramref name="seconds"/> and rebuilds
        /// Field/slopes/foam/HeightBound without stepping. The linear Airy state is
        /// closed-form (<c>phase - omega*t</c>), so this is the exact counterpart to a
        /// pre-roll. Non-finite or negative values become 0. Safe before Reset (no-op).
        /// No allocations.
        /// </summary>
        /// <param name="seconds">Ocean-clock seconds since t = 0; may exceed 4 s.</param>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void SetElapsedSeconds(double seconds)
        {
            if (!Initialized) return;
            _elapsedSeconds = double.IsFinite(seconds) && seconds > 0.0 ? seconds : 0.0;
            if (ModeCount == 0)
            {
                HeightBound = 0f;
                return;
            }

            ReconstructField(_elapsedSeconds);

            // Same extreme-amplitude safety net as Advance; at normal amplitudes this
            // loop is not entered and the exact field is unchanged.
            for (int guard = 0; guard < 3 && CurrentMaxAbsEtaM > _depthCeiling; guard++)
            {
                float scale = (DepthGuardTarget * _depthCeiling) / CurrentMaxAbsEtaM;
                ScaleAmplitudes(scale);
                RecomputeMomentRefs();
                ReconstructField(_elapsedSeconds);
            }
        }

        // ------------------------------------------------------------------------------------
        // Public helpers: dispersion, sampling, window.
        // ------------------------------------------------------------------------------------

        /// <summary>Airy finite-depth angular frequency omega = sqrt(g k tanh(k DepthM)) (paper Eq. 2).</summary>
        /// <param name="wavenumberRadPerM">Wavenumber |k| in rad/m. Non-positive or non-finite gives 0.</param>
        /// <param name="depthM">Still-water depth h in metres.</param>
        public static float AiryOmega(float wavenumberRadPerM, float depthM)
        {
            if (!(wavenumberRadPerM > 0f) || !float.IsFinite(wavenumberRadPerM)) return 0f;
            double k = wavenumberRadPerM;
            double h = float.IsFinite(depthM) ? Math.Max(0.0, depthM) : 0.0;
            return (float)Math.Sqrt(Gravity * k * Math.Tanh(k * h));
        }

        /// <summary>Airy finite-depth angular frequency for a wavelength in metres.</summary>
        public static float AiryOmegaForWavelength(float wavelengthM, float depthM)
        {
            if (!(wavelengthM > 0f) || !float.IsFinite(wavelengthM)) return 0f;
            return AiryOmega((float)(TwoPi / wavelengthM), depthM);
        }

        /// <summary>
        /// Cell-centred periodic bilinear sample of Field in world XZ metres. Wraps both axes,
        /// so world coordinates outside the origin tile repeat it (the field is periodic).
        /// No window is applied. Returns default(float4) before Reset.
        /// </summary>
        public float4 SamplePeriodic(float worldX, float worldZ)
        {
            if (!Initialized) return default;
            int n = Resolution;
            float fx = (float)(WrapUnit((double)worldX / DomainM) * n - 0.5);
            float fz = (float)(WrapUnit((double)worldZ / DomainM) * n - 0.5);
            int x0 = (int)MathF.Floor(fx);
            int z0 = (int)MathF.Floor(fz);
            float tx = fx - x0;
            float tz = fz - z0;
            int mask = n - 1;
            int xa = x0 & mask;
            int xb = (x0 + 1) & mask;
            int za = z0 & mask;
            int zb = (z0 + 1) & mask;
            float4 v00 = Field[za * n + xa];
            float4 v10 = Field[za * n + xb];
            float4 v01 = Field[zb * n + xa];
            float4 v11 = Field[zb * n + xb];
            float4 a = new float4(
                v00.x + (v10.x - v00.x) * tx,
                v00.y + (v10.y - v00.y) * tx,
                v00.z + (v10.z - v00.z) * tx,
                v00.w + (v10.w - v00.w) * tx);
            float4 b = new float4(
                v01.x + (v11.x - v01.x) * tx,
                v01.y + (v11.y - v01.y) * tx,
                v01.z + (v11.z - v01.z) * tx,
                v01.w + (v11.w - v01.w) * tx);
            return new float4(
                a.x + (b.x - a.x) * tz,
                a.y + (b.y - a.y) * tz,
                a.z + (b.z - a.z) * tz,
                a.w + (b.w - a.w) * tz);
        }

        /// <summary>
        /// Optional smooth tile edge window for merging Field into the Seascape ocean: 0 at the
        /// tile boundary and outside the origin tile, 1 at least fadeWidthM inside all edges,
        /// smoothstep in between. The simulation Field itself is NOT windowed; apply this (or
        /// your own) only when sampling the residual. Typical fadeWidthM = 0.15 * DomainM.
        /// </summary>
        public static float EdgeWindow(float worldX, float worldZ, float domainM, float fadeWidthM)
        {
            if (!(domainM > 0f) || !float.IsFinite(domainM)) return 0f;
            if (!(worldX > 0f) || !(worldX < domainM) || !(worldZ > 0f) || !(worldZ < domainM)) return 0f;
            float ex = MathF.Min(worldX, domainM - worldX);
            float ez = MathF.Min(worldZ, domainM - worldZ);
            float e = MathF.Min(ex, ez);
            if (!(fadeWidthM > 0f) || !float.IsFinite(fadeWidthM)) return e > 0f ? 1f : 0f;
            float t = e / fadeWidthM;
            if (t >= 1f) return 1f;
            if (t <= 0f) return 0f;
            return t * t * (3f - 2f * t);
        }

        // ------------------------------------------------------------------------------------
        // Reset helpers.
        // ------------------------------------------------------------------------------------

        private void EnsureBuffers()
        {
            if (Field.Length != _nSquared) Field = new float4[_nSquared];
            if (_specReA.Length != _nSquared)
            {
                _specReA = new float[_nSquared];
                _specImA = new float[_nSquared];
                _specReB = new float[_nSquared];
                _specImB = new float[_nSquared];
            }
            Array.Clear(_specReA, 0, _nSquared);
            Array.Clear(_specImA, 0, _nSquared);
            Array.Clear(_specReB, 0, _nSquared);
            Array.Clear(_specImB, 0, _nSquared);
        }

        private void BuildFftTables()
        {
            int n = _n;
            _fftCos = new float[n / 2];
            _fftSin = new float[n / 2];
            for (int j = 0; j < n / 2; j++)
            {
                double a = TwoPi * j / n;
                _fftCos[j] = (float)Math.Cos(a);
                _fftSin[j] = (float)Math.Sin(a);
            }
            _bitRev = new int[n];
            int bits = 0;
            while ((1 << bits) < n) bits++;
            for (int i = 0; i < n; i++)
            {
                int r = 0;
                for (int b = 0; b < bits; b++)
                {
                    if (((i >> b) & 1) != 0) r |= 1 << (bits - 1 - b);
                }
                _bitRev[i] = r;
            }
        }

        private void BuildModes()
        {
            ModeCount = 0;
            WavelengthMinM = 0f;
            WavelengthMaxM = 0f;
            _modePlus = Array.Empty<int>();
            _modeMinus = Array.Empty<int>();
            _modeKx = Array.Empty<float>();
            _modeKz = Array.Empty<float>();
            _modeK2 = Array.Empty<float>();
            _modeAmp = Array.Empty<float>();
            _modePhase = Array.Empty<double>();
            _modeOmega = Array.Empty<double>();

            if (_requestedAmplitude <= 0f) return;

            // Band: nominal 6..48 m, never beyond Nyquist/2 (|n| <= N/4), and never shorter
            // than 4 cells. lambdaMax also cannot exceed half the tile (at least 2 cells per).
            double lambdaMin = Math.Max(NominalMinWavelengthM, 4.0 * _dx);
            double lambdaMax = Math.Min(NominalMaxWavelengthM, 0.5 * DomainM);
            if (lambdaMax < lambdaMin) lambdaMax = lambdaMin;

            int quarter = Math.Max(1, _n / 4);
            int nMin = (int)Math.Ceiling(DomainM / lambdaMax - 1e-9);
            int nMax = (int)Math.Floor(DomainM / lambdaMin + 1e-9);
            nMin = Math.Clamp(nMin, 1, quarter);
            nMax = Math.Clamp(nMax, nMin, quarter);

            double windRad = WindDirDeg * (Math.PI / 180.0);
            double wx = Math.Cos(windRad);
            double wz = Math.Sin(windRad);

            var candidates = new List<ModeCandidate>(64);
            double maxWeight = 0.0;
            int minR2 = nMin * nMin;
            int maxR2 = nMax * nMax;

            for (int nz = -nMax; nz <= nMax; nz++)
            {
                for (int nx = -nMax; nx <= nMax; nx++)
                {
                    int r2 = nx * nx + nz * nz;
                    if (r2 < minR2 || r2 > maxR2) continue;
                    double r = Math.Sqrt(r2);
                    double dot = (nx * wx + nz * wz) / r;
                    if (dot <= 0.0) continue; // windward half-plane: one mode per +/- pair
                    if (dot > 1.0) dot = 1.0;
                    double delta = Math.Acos(dot);
                    double dir = Math.Exp(-0.5 * (delta / DirectionSigmaRad) * (delta / DirectionSigmaRad));
                    double lambda = DomainM / r;
                    double lr = Math.Log(lambda / PeakWavelengthM);
                    double radial = Math.Exp(-0.5 * (lr / LogWavelengthSigma) * (lr / LogWavelengthSigma));
                    double weight = dir * radial;
                    if (weight <= 0.0) continue;
                    candidates.Add(new ModeCandidate(nx, nz, weight));
                    if (weight > maxWeight) maxWeight = weight;
                }
            }

            if (candidates.Count == 0) return;
            double cutoff = maxWeight * ModeWeightCutoff;
            int count = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].Weight >= cutoff) count++;
            }
            if (count == 0) return;

            _modePlus = new int[count];
            _modeMinus = new int[count];
            _modeKx = new float[count];
            _modeKz = new float[count];
            _modeK2 = new float[count];
            _modeAmp = new float[count];
            _modePhase = new double[count];
            _modeOmega = new double[count];

            int m = 0;
            for (int i = 0; i < candidates.Count && m < count; i++)
            {
                ModeCandidate c = candidates[i];
                if (c.Weight < cutoff) continue;
                int nx = c.Nx;
                int nz = c.Nz;
                int px = nx < 0 ? nx + _n : nx;
                int pz = nz < 0 ? nz + _n : nz;
                _modePlus[m] = pz * _n + px;
                _modeMinus[m] = ((_n - pz) % _n) * _n + ((_n - px) % _n);

                double kx = TwoPi * nx / DomainM;
                double kz = TwoPi * nz / DomainM;
                double k2 = kx * kx + kz * kz;
                double k = Math.Sqrt(k2);
                _modeKx[m] = (float)kx;
                _modeKz[m] = (float)kz;
                _modeK2[m] = (float)k2;
                _modeOmega[m] = Math.Sqrt(Gravity * k * Math.Tanh(k * DepthM));

                // Random phase (integer hash, no global RNG), plus the fixed half-cell shift
                // that places node (x,z) at world ((x+0.5)*dx, (z+0.5)*dx).
                double phase = TwoPi * Hash01(Seed, nx, nz) + 0.5 * _dx * (kx + kz);
                _modePhase[m] = phase;
                _modeAmp[m] = (float)(2.0 * c.Weight); // cosine amplitude in arbitrary units
                m++;
            }

            ModeCount = m;

            // Normalise exactly to the requested RMS: RMS^2 = sum(A^2)/2 for distinct modes.
            double sumA2 = 0.0;
            for (int i = 0; i < m; i++)
            {
                double a = _modeAmp[i];
                sumA2 += a * a;
            }
            if (sumA2 <= 0.0) return;
            float scale = (float)(_requestedAmplitude / Math.Sqrt(0.5 * sumA2));
            for (int i = 0; i < m; i++) _modeAmp[i] *= scale;

            WavelengthMinM = DomainM / MaxIncludedHarmonic();
            WavelengthMaxM = DomainM / MinIncludedHarmonic();
        }

        /// <summary>Recomputes the analytic RMS moments (equal to the discrete field moments for this orthogonal basis) and the foam references.</summary>
        private void RecomputeMomentRefs()
        {
            double sumA2 = 0.0;
            double sumA2k2 = 0.0;
            double sumA2k4 = 0.0;
            for (int i = 0; i < ModeCount; i++)
            {
                double a = _modeAmp[i];
                double k2 = _modeK2[i];
                double a2 = a * a;
                sumA2 += a2;
                sumA2k2 += a2 * k2;
                sumA2k4 += a2 * k2 * k2;
            }

            double slopeRms = Math.Sqrt(0.5 * sumA2k2);
            double curvRms = Math.Sqrt(0.5 * sumA2k4);
            double etaRms = Math.Sqrt(0.5 * sumA2);
            double kRef2 = sumA2 > 0.0 ? sumA2k2 / sumA2 : 1.0;

            _kRefSquared = (float)Math.Max(kRef2, 1e-6);
            _foamSlopeInv = (float)(1.0 / Math.Max(slopeRms, 1e-6));
            _foamCurvatureInv = (float)(1.0 / Math.Max(curvRms, 1e-6));
            _foamEnergyInv = (float)(1.0 / Math.Max(0.5 * Gravity * (etaRms * etaRms + etaRms * etaRms), 1e-9));
        }

        private void ScaleAmplitudes(float scale)
        {
            for (int i = 0; i < ModeCount; i++) _modeAmp[i] *= scale;
        }

        private void MakeZeroField()
        {
            Array.Clear(Field, 0, Field.Length);
            CurrentMaxAbsEtaM = 0f;
            CurrentRmsEtaM = 0f;
            HeightBound = 0f;
        }

        private int MaxIncludedHarmonic()
        {
            int best = 1;
            for (int i = 0; i < ModeCount; i++)
            {
                int nx = (int)MathF.Round(_modeKx[i] * DomainM / (float)TwoPi);
                int nz = (int)MathF.Round(_modeKz[i] * DomainM / (float)TwoPi);
                int r2 = nx * nx + nz * nz;
                if (r2 > best) best = r2;
            }
            return (int)Math.Round(Math.Sqrt(best));
        }

        private int MinIncludedHarmonic()
        {
            int best = int.MaxValue;
            for (int i = 0; i < ModeCount; i++)
            {
                int nx = (int)MathF.Round(_modeKx[i] * DomainM / (float)TwoPi);
                int nz = (int)MathF.Round(_modeKz[i] * DomainM / (float)TwoPi);
                int r2 = nx * nx + nz * nz;
                if (r2 < best) best = r2;
            }
            return best == int.MaxValue ? 1 : (int)Math.Round(Math.Sqrt(best));
        }

        // ------------------------------------------------------------------------------------
        // Reconstruction: spectral fill -> two packed inverse 2-D FFTs -> Field + stats.
        // ------------------------------------------------------------------------------------

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void ReconstructField(double timeSeconds)
        {
            int n = _n;
            float[] reA = _specReA;
            float[] imA = _specImA;
            float[] reB = _specReB;
            float[] imB = _specImB;
            // The previous FFT left arbitrary values in every bin; the sparse spectral fill
            // must start from zero so only the active +/- mode pairs remain.
            Array.Clear(reA, 0, _nSquared);
            Array.Clear(imA, 0, _nSquared);
            Array.Clear(reB, 0, _nSquared);
            Array.Clear(imB, 0, _nSquared);
            int[] plus = _modePlus;
            int[] minus = _modeMinus;
            float[] kx = _modeKx;
            float[] kz = _modeKz;
            float[] k2 = _modeK2;
            float[] amp = _modeAmp;
            double[] phase = _modePhase;
            double[] omega = _modeOmega;

            for (int m = 0; m < ModeCount; m++)
            {
                double theta = phase[m] - omega[m] * timeSeconds;
                double cd = Math.Cos(theta);
                double sd = Math.Sin(theta);
                float c = (float)cd;
                float s = (float)sd;
                float h = 0.5f * amp[m];
                float hr = h * c;
                float hi = h * s;
                float kxm = kx[m];
                float kzm = kz[m];
                float k2m = k2[m];

                int p = plus[m];
                int q = minus[m];

                // Packed field A: eta + i * deta/dx.  For +k, Hx = i kx H, so
                // H + i Hx = (1 - kx) H; for -k the factor is (1 + kx) conj(H).
                float a = 1f - kxm;
                reA[p] = a * hr;
                imA[p] = a * hi;
                reA[q] = (1f + kxm) * hr;
                imA[q] = -(1f + kxm) * hi;

                // Packed field B: deta/dz + i * Laplacian.  Hz = i kz H and
                // Lap = -k^2 H, so W = i (kz - k^2) H for +k and i (-kz - k^2) H* for -k.
                float f = kzm - k2m;
                reB[p] = -f * hi;
                imB[p] = f * hr;
                float fm = -kzm - k2m;
                reB[q] = fm * hi;
                imB[q] = fm * hr;
            }

            InverseFft2D(reA, imA);
            InverseFft2D(reB, imB);

            float g = Gravity;
            float invK2 = 1f / _kRefSquared;
            float slopeInv = _foamSlopeInv;
            float curvatureInv = _foamCurvatureInv;
            float energyInv = _foamEnergyInv;

            double sumEta2 = 0.0;
            float maxAbs = 0f;
            for (int z = 0; z < n; z++)
            {
                int row = z * n;
                for (int x = 0; x < n; x++)
                {
                    int i = row + x;
                    float eta = reA[i];
                    float sx = imA[i];
                    float sz = reB[i];
                    float lap = imB[i];
                    float slope2 = sx * sx + sz * sz;

                    // Foam proxy: smooth, cheap, from slope + crest curvature + energy-like proxy.
                    float slopeN = MathF.Sqrt(slope2) * slopeInv;
                    float crest = lap < 0f ? -lap : 0f;
                    float curvN = crest * curvatureInv;
                    float energy = 0.5f * g * (eta * eta + slope2 * invK2);
                    float energyN = energy * energyInv;
                    float foam =
                        FoamWeightSlope * SmoothStep01(FoamSlopeOnset, FoamSlopeFull, slopeN) +
                        FoamWeightCurvature * SmoothStep01(FoamCurvatureOnset, FoamCurvatureFull, curvN) +
                        FoamWeightEnergy * SmoothStep01(FoamEnergyOnset, FoamEnergyFull, energyN);
                    if (foam > 1f) foam = 1f;
                    if (foam < 0f) foam = 0f;

                    Field[i] = new float4(eta, sx, sz, foam);

                    double e2 = eta;
                    sumEta2 += e2 * e2;
                    float ae = eta < 0f ? -eta : eta;
                    if (ae > maxAbs) maxAbs = ae;
                }
            }

            CurrentMaxAbsEtaM = maxAbs;
            CurrentRmsEtaM = (float)Math.Sqrt(sumEta2 / _nSquared);
            HeightBound = maxAbs > 0f ? maxAbs + MathF.Max(HeightMarginM, 0.05f * maxAbs) : 0f;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void InverseFft2D(float[] re, float[] im)
        {
            int n = _n;
            for (int z = 0; z < n; z++) Fft1DRow(re, im, z * n);
            for (int x = 0; x < n; x++) Fft1DColumn(re, im, x);
        }

        // Sign +1 (inverse) unnormalised radix-2 COOLEY-TUKEY, row-major contiguous row.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void Fft1DRow(float[] re, float[] im, int start)
        {
            int n = _n;
            int[] rev = _bitRev;
            for (int i = 0; i < n; i++)
            {
                int j = rev[i];
                if (j > i)
                {
                    int a = start + i;
                    int b = start + j;
                    float tr = re[a]; re[a] = re[b]; re[b] = tr;
                    float ti = im[a]; im[a] = im[b]; im[b] = ti;
                }
            }
            float[] cos = _fftCos;
            float[] sin = _fftSin;
            for (int len = 2; len <= n; len <<= 1)
            {
                int half = len >> 1;
                int step = n / len;
                for (int i = 0; i < n; i += len)
                {
                    int p = start + i;
                    for (int j = 0; j < half; j++)
                    {
                        int ti = j * step;
                        float wr = cos[ti];
                        float wi = sin[ti];
                        int a = p + j;
                        int b = a + half;
                        float xr = re[b];
                        float xi = im[b];
                        float tr = xr * wr - xi * wi;
                        float tim = xr * wi + xi * wr;
                        float ur = re[a];
                        float ui = im[a];
                        re[a] = ur + tr;
                        im[a] = ui + tim;
                        re[b] = ur - tr;
                        im[b] = ui - tim;
                    }
                }
            }
        }

        // Same transform along z (stride n). At 128^2 both arrays fit in L2; this avoids a
        // transpose copy and measured ~0.9 ms per packed 2-D inverse in Release.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void Fft1DColumn(float[] re, float[] im, int start)
        {
            int n = _n;
            int[] rev = _bitRev;
            for (int i = 0; i < n; i++)
            {
                int j = rev[i];
                if (j > i)
                {
                    int a = start + i * n;
                    int b = start + j * n;
                    float tr = re[a]; re[a] = re[b]; re[b] = tr;
                    float ti = im[a]; im[a] = im[b]; im[b] = ti;
                }
            }
            float[] cos = _fftCos;
            float[] sin = _fftSin;
            for (int len = 2; len <= n; len <<= 1)
            {
                int half = len >> 1;
                int step = n / len;
                for (int i = 0; i < n; i += len)
                {
                    int p = start + i * n;
                    for (int j = 0; j < half; j++)
                    {
                        int ti = j * step;
                        float wr = cos[ti];
                        float wi = sin[ti];
                        int a = p + j * n;
                        int b = a + half * n;
                        float xr = re[b];
                        float xi = im[b];
                        float tr = xr * wr - xi * wi;
                        float tim = xr * wi + xi * wr;
                        float ur = re[a];
                        float ui = im[a];
                        re[a] = ur + tr;
                        im[a] = ui + tim;
                        re[b] = ur - tr;
                        im[b] = ui - tim;
                    }
                }
            }
        }

        // ------------------------------------------------------------------------------------
        // Small deterministic helpers.
        // ------------------------------------------------------------------------------------

        private static float SmoothStep01(float edge0, float edge1, float x)
        {
            float t = (x - edge0) / (edge1 - edge0);
            if (t <= 0f) return 0f;
            if (t >= 1f) return 1f;
            return t * t * (3f - 2f * t);
        }

        private static double WrapUnit(double u)
        {
            u -= Math.Floor(u);
            if (u >= 1.0 || u < 0.0) u = 0.0; // guard tiny negative from rounding
            return u;
        }

        // Deterministic integer-hash -> [0,1) phase source (SplitMix64 finalizer). No global RNG.
        private static double Hash01(int seed, int nx, int nz)
        {
            ulong h = (ulong)(uint)seed * 0x9E3779B97F4A7C15UL;
            h ^= (ulong)(uint)nx * 0xBF58476D1CE4E5B9UL;
            h ^= (ulong)(uint)nz * 0x94D049BB133111EBUL;
            h ^= 0xD6E8FEB86659FD93UL;
            h ^= h >> 30;
            h *= 0xBF58476D1CE4E5B9UL;
            h ^= h >> 27;
            h *= 0x94D049BB133111EBUL;
            h ^= h >> 31;
            return (h >> 11) * (1.0 / 9007199254740992.0);
        }

        private static int SanitizeResolution(int resolution)
        {
            if (resolution <= 0) return DefaultResolution;
            double log2 = Math.Log2(resolution);
            int exponent = (int)Math.Round(log2);
            exponent = Math.Clamp(exponent, 4, 9); // 16..512
            return 1 << exponent;
        }

        private static float SanitizeDomain(float domainM)
        {
            if (!float.IsFinite(domainM)) return DefaultDomainM;
            return Math.Clamp(domainM, 4f, 4096f);
        }

        private static float SanitizeDepth(float depthM)
        {
            if (!float.IsFinite(depthM) || depthM <= 0f) return DefaultDepthM;
            return Math.Clamp(depthM, 0.05f, 1024f);
        }

        private static float SanitizeAmplitude(float amplitudeM)
        {
            if (!float.IsFinite(amplitudeM)) return 0f;
            if (amplitudeM <= 0f) return 0f;
            return Math.Clamp(amplitudeM, 0f, 1e4f);
        }

        private static float SanitizeWindDirection(float windDirDeg)
        {
            if (!float.IsFinite(windDirDeg)) return 0f;
            double w = windDirDeg % 360.0;
            if (w < 0.0) w += 360.0;
            float result = (float)w;
            if (result >= 360f || result < 0f) result = 0f;
            return result;
        }

        private readonly struct ModeCandidate
        {
            public readonly int Nx;
            public readonly int Nz;
            public readonly double Weight;

            public ModeCandidate(int nx, int nz, double weight)
            {
                Nx = nx;
                Nz = nz;
                Weight = weight;
            }
        }
    }
}
