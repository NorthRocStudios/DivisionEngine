//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// CPU query provider for the spectrum field: six FFT cascades, evaluated through the
// displacement mapping x0 = worldXZ - D(x0).
//
// ============================================================================
// Mapping (per query at world XZ and ocean clock time t)
// ============================================================================
// 1. Two fixed-point steps: sample the geometric cascades c0..c2 at x0;
//    D = sum fade_c * (Dx_c, Dz_c); Jprod = product_c (1 + fade_c*(J_c-1));
//    fadeD = smoothstep(-0.15, 0.20, Jprod); D *= fadeD; clamp |D| <= TotalDispBound;
//    x0 = worldXZ - D. (At folds Jprod <= 0 the fade drops D to 0, keeping the field
//    traceable; TotalDispBound = spectrum c0..c2 bound.)
// 2. At the solved x0: h = sum fade_c*h_c; nsx = sum fade_c*nsx_c
//    + sum_{c3..c5} fade_c*nsx_c (c3..c5 are normal-only: no height, no displacement, no J, no fold);
//    nsz likewise. World normal = normalize(nsx, 1, nsz). Fold = max(fade_c*fold_c).
//    Jacobian = Jprod at the final
//    x0. Foam = Fold. DisplacementXZ = worldXZ - x0. Height = OceanLevel + h.
// 3. SampleHeight returns the mapped world height; SampleSlope returns (-nsx, 0, -nsz);
//    Sample returns the normal, height, foam, Eulerian vertical velocity (0, dH/dt, 0),
//    Fold, Jacobian and DisplacementXZ.
//
// ============================================================================
// LOD and cost
// ============================================================================
// FootprintM (default 0) applies 1 - smoothstep(0.25*LambdaMin, 0.50*LambdaMin, footprintM)
// per cascade; at 0 every fade is 1 and the formulas reduce to the brief exactly. For
// non-zero footprint a fully faded band also contributes J = 1 and fold = 0, so faded
// bands neither fold nor foam; c3/c4/c5 fade with LambdaMin = 0.15/0.05/0.02 m and only
// touch normals.
//
// Cascades are generated lazily by oceanTime and cached (up to 4 time keys). Sample's
// velocity is a central finite difference of the mapped height at t +/- 1/60 s, so a
// Sample at a new time may generate up to 3 time sets (t-1/60, t, t+1/60); sequential
// 60 Hz calls reuse the cached neighbours and generate one new set per frame. This is a
// CPU reference/query provider: Medium is tens of milliseconds per new time set and High
// is a few hundred (measured numbers in artifacts/ocean-fft/recon/core-notes.md). There is
// no GPU readback and the provider is single-threaded; do not call it concurrently.
//
using DivisionEngine.Components;
using EngineEnvironment = DivisionEngine.Components.Environment;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// <see cref="IOceanSurfaceProvider"/> for the spectrum field: six FFT cascades
    /// (c0..c2 geometric, c3..c5 normal-only detail), sampled
    /// through the displacement-mapped solve described in the file header.
    /// </summary>
    public sealed class SpectrumOceanSurfaceProvider : IOceanSurfaceProvider
    {
        /// <summary>Central-difference step for the Eulerian vertical velocity, seconds.</summary>
        public const float VelocityTimeStep = 1f / 60f;

        private const int MaxCachedTimes = 4;

        private OceanSpectrumSetup _setup;
        private readonly int _resolutionOverride;
        private readonly float[] _fades = new float[OceanSpectrumCascades.Count];
        private readonly Dictionary<float, OceanSpectrumCascadeData[]> _cache = new();
        private readonly List<float> _cacheOrder = new();
        private float _footprintM;
        private float _effectiveDispBound;

        /// <summary>
        /// Creates a provider from a static/level setup. The optional
        /// resolution overrides the synthesis grid for c0..c2 (default setup.Resolution; clamped
        /// to >= 256, keeps the setup's quality/tile/c3..c5 tier). footprintM is the LOD footprint
        /// in metres (default 0 = full detail).
        /// </summary>
        public SpectrumOceanSurfaceProvider(
            OceanSpectrumSetup setup,
            int resolution = 0,
            float footprintM = 0f)
        {
            if (setup is null) throw new ArgumentNullException(nameof(setup));
            _resolutionOverride = resolution > 0 && resolution != setup.Resolution ? resolution : 0;
            _setup = _resolutionOverride > 0 ? setup.WithResolution(_resolutionOverride) : setup;
            _footprintM = float.IsFinite(footprintM) ? MathF.Max(footprintM, 0f) : 0f;
            UpdateDerivedState();
        }

        /// <summary>Current setup (the provider's synthesis-resolution view of the setup it was built with).</summary>
        public OceanSpectrumSetup Setup => _setup;

        /// <summary>Geometric synthesis resolution actually used (setup.Resolution or the constructor override).</summary>
        public int Resolution => _setup.Resolution;

        /// <summary>Number of cached ocean times (0..4).</summary>
        public int CachedTimeCount => _cache.Count;

        /// <summary>Spectrum c0..c2 height bound; trace bracket for the sampled height.</summary>
        public float TotalHeightBound => _setup.TotalHeightBound;

        /// <summary>Spectrum c0..c2 displacement bound; the provider clamps |D| to this.</summary>
        public float TotalDispBound => _setup.TotalDispBound;

        /// <summary>
        /// LOD footprint in metres applied to every cascade (default 0 = all fades 1).
        /// Set e.g. to tHit * pixelAngle / max(0.15, |rayDir.y|) to mirror the shader's fade.
        /// </summary>
        public float FootprintM
        {
            get => _footprintM;
            set
            {
                float v = float.IsFinite(value) ? MathF.Max(value, 0f) : 0f;
                if (v == _footprintM) return;
                _footprintM = v;
                UpdateFades();
            }
        }

        /// <summary>Current LOD fade of one cascade (0..1; 0 for a cascade disabled at this tier).</summary>
        public float CascadeFade(int cascade)
        {
            if (cascade < 0 || cascade >= OceanSpectrumCascades.Count) throw new ArgumentOutOfRangeException(nameof(cascade));
            return _fades[cascade];
        }

        /// <summary>
        /// Swaps in a refreshed setup (e.g. from <see cref="OceanSpectrumSetup.WithLevels"/> or a
        /// new <see cref="OceanSpectrumSetup.Build"/>), invalidating the cached cascades.
        /// Keeps the constructor's resolution override.
        /// </summary>
        public void UpdateSetup(OceanSpectrumSetup setup)
        {
            if (setup is null) throw new ArgumentNullException(nameof(setup));
            _setup = _resolutionOverride > 0 && _resolutionOverride != setup.Resolution ? setup.WithResolution(_resolutionOverride) : setup;
            ClearCache();
            UpdateDerivedState();
        }

        // ------------------------------------------------------------------------
        // Factories.
        // ------------------------------------------------------------------------

        /// <summary>
        /// Provider from OceanSettings, the active Environment and ocean clock: evaluates the
        /// sea state (Auto gust/amplitude scale and effective wind heading) and builds the
        /// setup at resolution (0 = the settings quality tier).
        /// </summary>
        public static SpectrumOceanSurfaceProvider FromSettings(
            OceanSettings settings, EngineEnvironment environment, float oceanTime, int resolution = 0)
        {
            if (settings is null) throw new ArgumentNullException(nameof(settings));
            if (environment is null) throw new ArgumentNullException(nameof(environment));
            int res = resolution > 0 ? resolution : OceanSpectrumCascades.ResolutionFor(settings.oceanQuality);
            OceanSeaState seaState = OceanSeaState.Evaluate(settings, environment, oceanTime);
            OceanSpectrumSetup setup = OceanSpectrumSetup.Build(settings, seaState, environment, res);
            return new SpectrumOceanSurfaceProvider(setup);
        }

        /// <summary>
        /// Provider from OceanSettings and an already evaluated sea state. Without an
        /// Environment the Auto wind-speed shape falls back to seaState.U10 / seaState.Gust;
        /// Off mode and an explicit oceanWindSpeed are exact. oceanTime is accepted for factory
        /// symmetry; cascades are generated lazily per queried time.
        /// </summary>
        public static SpectrumOceanSurfaceProvider FromSeaState(
            OceanSettings settings, OceanSeaState seaState, float oceanTime, int resolution = 0)
        {
            if (settings is null) throw new ArgumentNullException(nameof(settings));
            int res = resolution > 0 ? resolution : OceanSpectrumCascades.ResolutionFor(settings.oceanQuality);
            OceanSpectrumSetup setup = OceanSpectrumSetup.Build(settings, seaState, null, res);
            return new SpectrumOceanSurfaceProvider(setup);
        }

        // ------------------------------------------------------------------------
        // IOceanSurfaceProvider.
        // ------------------------------------------------------------------------

        /// <summary>Mapped world surface Y in metres at world XZ and ocean clock time (includes oceanLevel).</summary>
        public float SampleHeight(float worldX, float worldZ, float oceanTime)
        {
            Evaluate(worldX, worldZ, oceanTime, out float h, out _, out _, out _, out _, out _);
            return _setup.OceanLevel + h;
        }

        /// <summary>
        /// World-space height gradient <c>(dH/dx, 0, dH/dz)</c> = <c>(-nsx, 0, -nsz)</c> in metres
        /// per metre, so <c>normalize(-x, 1, -z)</c> reproduces <see cref="Sample"/>'s normal.
        /// Includes the normal-only detail cascades c3..c5.
        /// </summary>
        public float3 SampleSlope(float worldX, float worldZ, float oceanTime)
        {
            Evaluate(worldX, worldZ, oceanTime, out _, out float nsx, out float nsz, out _, out _, out _);
            return new float3(-nsx, 0f, -nsz);
        }

        /// <summary>
        /// Full query at world XZ and ocean clock time: unit normal, world height, foam (= fold),
        /// Eulerian vertical velocity (0, dH/dt, 0) from a central difference of the mapped
        /// height at oceanTime +/- 1/60 s (not an orbital velocity), Fold, Jacobian and
        /// DisplacementXZ (world XZ minus the solved base XZ).
        /// </summary>
        public OceanSurfaceSample Sample(float worldX, float worldZ, float oceanTime)
        {
            float t = SanitizeTime(oceanTime);
            Evaluate(worldX, worldZ, t, out float h, out float nsx, out float nsz, out float fold, out float jacobian, out float2 displacement);
            float dt = VelocityTimeStep;
            Evaluate(worldX, worldZ, t - dt, out float hBefore, out _, out _, out _, out _, out _);
            Evaluate(worldX, worldZ, t + dt, out float hAfter, out _, out _, out _, out _, out _);
            float verticalVelocity = (hAfter - hBefore) / (2f * dt);
            return new OceanSurfaceSample(
                NormalFromSlopes(nsx, nsz),
                _setup.OceanLevel + h,
                fold,
                new float3(0f, verticalVelocity, 0f),
                fold,
                jacobian,
                displacement);
        }

        // ------------------------------------------------------------------------
        // Internals.
        // ------------------------------------------------------------------------

        private void UpdateDerivedState()
        {
            UpdateFades();
            _effectiveDispBound = _setup.TotalDispBound;
        }

        private void UpdateFades()
        {
            for (int c = 0; c < OceanSpectrumCascades.Count; c++)
            {
                bool enabled = c < OceanSpectrumCascades.GeometricCount
                    || OceanSpectrumCascades.ResolutionForCascade(_setup.Quality, c) > 0;
                _fades[c] = enabled
                    ? OceanSpectrumCpuReference.FootprintFade(c, _footprintM, _setup.EffectiveLambdaMinM(c))
                    : 0f;
            }
        }

        private void ClearCache()
        {
            _cache.Clear();
            _cacheOrder.Clear();
        }

        private OceanSpectrumCascadeData[] CascadesAt(float oceanTime)
        {
            float key = SanitizeTime(oceanTime);
            if (_cache.TryGetValue(key, out OceanSpectrumCascadeData[]? cached) && cached is not null) return cached;
            OceanSpectrumCascadeData[] data = OceanSpectrumCpuReference.GenerateAll(_setup, key);
            _cache[key] = data;
            _cacheOrder.Add(key);
            while (_cacheOrder.Count > MaxCachedTimes)
            {
                float oldest = _cacheOrder[0];
                _cacheOrder.RemoveAt(0);
                _cache.Remove(oldest);
            }
            return data;
        }

        private void Evaluate(
            float worldX, float worldZ, float oceanTime,
            out float heightAboveDatum, out float normalSlopeX, out float normalSlopeZ,
            out float fold, out float jacobian, out float2 displacement)
        {
            float t = SanitizeTime(oceanTime);
            OceanSpectrumCascadeData[] cascades = CascadesAt(t);
            float2 x0 = new float2(worldX, worldZ);
            float dispBound = _effectiveDispBound;

            for (int iter = 0; iter < 2; iter++)
            {
                float dx = 0f;
                float dz = 0f;
                float jprod = 1f;
                for (int c = 0; c < OceanSpectrumCascades.GeometricCount; c++)
                {
                    OceanSpectrumCascadeData cd = cascades[c];
                    float fade = _fades[c];
                    if (cd.Resolution <= 0 || fade <= 0f) continue;
                    OceanSpectrumCascadeSample s = cd.Sample(x0.x, x0.y);
                    dx += fade * s.DispX;
                    dz += fade * s.DispZ;
                    jprod *= 1f + fade * (s.Jacobian - 1f);
                }
                float fadeD = OceanSpectrumCascades.Smoothstep(-0.15f, 0.20f, jprod);
                dx *= fadeD;
                dz *= fadeD;
                float mag = MathF.Sqrt(dx * dx + dz * dz);
                if (dispBound <= 0f)
                {
                    dx = 0f;
                    dz = 0f;
                }
                else if (mag > dispBound)
                {
                    float scale = dispBound / mag;
                    dx *= scale;
                    dz *= scale;
                }
                x0 = new float2(worldX - dx, worldZ - dz);
            }

            float h = 0f;
            float sx = 0f;
            float sz = 0f;
            float jac = 1f;
            float foldMax = 0f;
            for (int c = 0; c < OceanSpectrumCascades.GeometricCount; c++)
            {
                OceanSpectrumCascadeData cd = cascades[c];
                float fade = _fades[c];
                if (cd.Resolution <= 0 || fade <= 0f) continue;
                OceanSpectrumCascadeSample s = cd.Sample(x0.x, x0.y);
                h += fade * s.Height;
                sx += fade * s.NormalSlopeX;
                sz += fade * s.NormalSlopeZ;
                jac *= 1f + fade * (s.Jacobian - 1f);
                float fc = fade * s.Fold;
                if (fc > foldMax) foldMax = fc;
            }

            // c3..c5 are normal-only micro-detail: no height, displacement, J or fold.
            for (int c = OceanSpectrumCascades.GeometricCount; c < OceanSpectrumCascades.Count; c++)
            {
                OceanSpectrumCascadeData detail = cascades[c];
                float fade = _fades[c];
                if (detail.Resolution <= 0 || fade <= 0f) continue;
                OceanSpectrumCascadeSample s = detail.Sample(x0.x, x0.y);
                sx += fade * s.NormalSlopeX;
                sz += fade * s.NormalSlopeZ;
            }

            heightAboveDatum = h;
            normalSlopeX = sx;
            normalSlopeZ = sz;
            fold = foldMax;
            jacobian = jac;
            displacement = new float2(worldX - x0.x, worldZ - x0.y);
        }

        private static float3 NormalFromSlopes(float nsx, float nsz)
        {
            float inv = 1f / MathF.Sqrt(nsx * nsx + 1f + nsz * nsz);
            return new float3(nsx * inv, inv, nsz * inv);
        }

        private static float SanitizeTime(float oceanTime) => float.IsFinite(oceanTime) ? oceanTime : 0f;
    }
}
