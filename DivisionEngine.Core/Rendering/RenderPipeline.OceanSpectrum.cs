//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// World-space spectral ocean FFT generation: six cascades (c0 long swell, c1 wind
// sea, c2 ripple, c3..c5 normal-only micro-detail) written by OceanSpectrumFftShader
// into two RGBA32F textures per cascade:
//   disp = (Dx, Dz, J, 0)        surf = (h, nsx, nsz, fold)
// The live path records all cascades' four kernels into one command list and never
// reads back; RunOceanSpectrumStandalone is the offline parity/dump path that waits
// for idle and reads both textures for every active cascade.
//
// Resolutions (from OceanSpectrumCascades): Low [256,256,256,0,0,0], Medium
// [512,512,512,256,256,256], High [1024,1024,1024,512,512,512]. The shared scratch
// pair is allocated at the geometric resolution (c0..c2 grid); c3..c5 use 256/512.
//
using System.Diagnostics;
using DivisionEngine.Components;
using DivisionEngine.Graphics;
using DivisionEngine.Rendering.Ocean;

namespace DivisionEngine.Rendering
{
    /// <summary>
    /// Offline readback of the six FFT cascades. <see cref="Disp"/> and
    /// <see cref="Surf"/> are indexed by cascade; a disabled cascade (c3..c5 at Low)
    /// has resolution 0 and an empty array. Every array is row-major N x N
    /// (index = x + y * N, y = world Z).
    /// </summary>
    public sealed class OceanSpectrumGpuResult
    {
        /// <summary>Number of cascade slots (6; c3..c5 are empty at Low quality).</summary>
        public int Cascades { get; init; }
        /// <summary>Per-cascade texture resolution; 0 when the cascade is disabled.</summary>
        public int[] Resolutions { get; init; } = new int[6];
        /// <summary>Per-cascade displacement textures: (Dx, Dz, J, 0), row-major.</summary>
        public float4[][] Disp { get; init; } = new float4[6][];
        /// <summary>Per-cascade surface textures: (h, nsx, nsz, fold), row-major.</summary>
        public float4[][] Surf { get; init; } = new float4[6][];
        /// <summary>Mean wall time per generation (all active cascades, including the queue wait).</summary>
        public double MeanMs { get; init; }
        /// <summary>Amortised mean time per generation when repeats are submitted back to back.</summary>
        public double BatchMeanMs { get; init; }
        /// <summary>Number of timed repetitions used for <see cref="MeanMs"/> and <see cref="BatchMeanMs"/>.</summary>
        public int TimingRepeats { get; init; }
    }

    /// <summary>
    /// Spectral ocean FFT generation: owns the per-cascade targets, shared scratch
    /// textures and the batched generator dispatch. Bounds/sampling live in the
    /// surface shader integration; this partial only produces the cascade textures.
    /// </summary>
    public partial class RenderPipeline
    {
        private const int OceanSpectrumCascadeCount = 6;
        private const int OceanSpectrumWarmupRepeats = 2;

        private readonly RWTexture2D<float4>?[] oceanSpectrumDisp = new RWTexture2D<float4>?[6];
        private readonly RWTexture2D<float4>?[] oceanSpectrumSurf = new RWTexture2D<float4>?[6];
        private int[] oceanSpectrumResolutions = new int[6];
        private RWTexture2D<float4>? oceanSpectrumScratchA;
        private RWTexture2D<float4>? oceanSpectrumScratchB;
        private int oceanSpectrumScratchResolution;
        private bool oceanSpectrumGenerationLogged;
        private bool oceanSpectrumFailureLogged;

        /// <summary>
        /// Releases every FFT cascade target and scratch texture. Called by the
        /// pipeline's ocean dispose path and before reallocating on a resolution change.
        /// </summary>
        private void DisposeOceanSpectrumResources()
        {
            for (int i = 0; i < OceanSpectrumCascadeCount; i++)
            {
                SafeDispose(oceanSpectrumDisp[i], nameof(oceanSpectrumDisp));
                oceanSpectrumDisp[i] = null;
                SafeDispose(oceanSpectrumSurf[i], nameof(oceanSpectrumSurf));
                oceanSpectrumSurf[i] = null;
                oceanSpectrumResolutions[i] = 0;
            }
            SafeDispose(oceanSpectrumScratchA, nameof(oceanSpectrumScratchA));
            oceanSpectrumScratchA = null;
            SafeDispose(oceanSpectrumScratchB, nameof(oceanSpectrumScratchB));
            oceanSpectrumScratchB = null;
            oceanSpectrumScratchResolution = 0;
            oceanSpectrumGenerationLogged = false;
            oceanSpectrumFailureLogged = false;
        }

        /// <summary>
        /// Creates or reallocates the cascade targets for a geometric resolution
        /// (Low 256, Medium 512, High 1024): c0..c2 at that grid, c3..c5 at the core's
        /// detail resolution (Low 0, Medium 256, High 512), and the shared scratch pair at
        /// the geometric resolution. Reuses the existing allocation when the layout matches.
        /// </summary>
        private void EnsureOceanSpectrumTargets(int geometricResolution)
        {
            if (Context is null)
                throw new InvalidOperationException("Cannot allocate ocean spectrum targets without a compute context.");
            if (geometricResolution is not (256 or 512 or 1024))
                throw new ArgumentOutOfRangeException(nameof(geometricResolution),
                    $"Ocean spectrum geometric resolution must be 256, 512 or 1024 (was {geometricResolution}).");

            OceanSettings.OceanQuality quality = OceanSpectrumCascades.QualityForResolution(geometricResolution);
            int[] desired = new int[OceanSpectrumCascadeCount];
            for (int c = 0; c < OceanSpectrumCascadeCount; c++)
                desired[c] = OceanSpectrumCascades.ResolutionForCascade(quality, c);
            int detailResolution = desired[3];

            bool matches = oceanSpectrumScratchA is not null && oceanSpectrumScratchB is not null &&
                oceanSpectrumScratchResolution == geometricResolution;
            if (matches)
            {
                for (int i = 0; i < OceanSpectrumCascadeCount; i++)
                {
                    if (oceanSpectrumResolutions[i] != desired[i]) { matches = false; break; }
                    if (desired[i] > 0 && (oceanSpectrumDisp[i] is null || oceanSpectrumSurf[i] is null)) { matches = false; break; }
                    if (desired[i] == 0 && (oceanSpectrumDisp[i] is not null || oceanSpectrumSurf[i] is not null)) { matches = false; break; }
                }
            }
            if (matches) return;

            DisposeOceanSpectrumResources();
            oceanSpectrumScratchA = Context.CreateRWTexture2D<float4>(geometricResolution, geometricResolution);
            oceanSpectrumScratchB = Context.CreateRWTexture2D<float4>(geometricResolution, geometricResolution);
            oceanSpectrumScratchResolution = geometricResolution;
            for (int i = 0; i < OceanSpectrumCascadeCount; i++)
            {
                oceanSpectrumResolutions[i] = desired[i];
                if (desired[i] > 0)
                {
                    oceanSpectrumDisp[i] = Context.CreateRWTexture2D<float4>(desired[i], desired[i]);
                    oceanSpectrumSurf[i] = Context.CreateRWTexture2D<float4>(desired[i], desired[i]);
                }
            }
        }

        /// <summary>
        /// Generates every active FFT cascade for <paramref name="setup"/> at
        /// <paramref name="oceanTime"/> into its disp/surf target. All cascades'
        /// BuildSpectrum/FftRows/FftColumns/Finalize dispatches are recorded into one
        /// command list (the backend inserts a UAV barrier after every dispatch), bracketed
        /// by the single <see cref="GpuTimingCapture.SlotOceanSpectrum"/> timestamp section.
        /// No readback occurs. Returns false and logs once on failure.
        /// </summary>
        private bool RunOceanSpectrumGeneration(OceanSpectrumSetup setup, float oceanTime,
            GpuTimingCapture? timedCapture = null)
        {
            if (setup is null || Context is null) return false;
            int geometricResolution = setup.Resolution;
            if (geometricResolution <= 0) return false;

            try
            {
                EnsureOceanSpectrumTargets(geometricResolution);
                if (oceanSpectrumScratchA is null || oceanSpectrumScratchB is null) return false;
                int detailResolution = oceanSpectrumResolutions[3];
                for (int cascade = 0; cascade < OceanSpectrumCascadeCount; cascade++)
                {
                    int resolution = oceanSpectrumResolutions[cascade];
                    if (resolution <= 0) continue;
                    if (oceanSpectrumDisp[cascade] is null || oceanSpectrumSurf[cascade] is null) return false;
                }

                // Compiled on a background worker by the first-frame preflight; if a reload
                // removed it, skip generation rather than compiling inside the frame.
                DivisionShader? shader = GetCachedShader(typeof(OceanSpectrumFftShader));
                if (shader is null) return false;
                int buildKernel = shader.FindKernel("BuildSpectrum");
                int rowsKernel = shader.FindKernel("FftRows");
                int colsKernel = shader.FindKernel("FftColumns");
                int finalizeKernel = shader.FindKernel("Finalize");

                bool sectionOpen = false;
                try
                {
                    TimedSectionBegin(timedCapture, GpuTimingCapture.SlotOceanSpectrum);
                    sectionOpen = true;
                    using DivisionCommandList list = Context.DirectQueue.CreateCommandList();
                    for (int cascade = 0; cascade < OceanSpectrumCascadeCount; cascade++)
                    {
                        int resolution = oceanSpectrumResolutions[cascade];
                        if (resolution <= 0) continue;
                        RWTexture2D<float4> disp = oceanSpectrumDisp[cascade]!;
                        RWTexture2D<float4> surf = oceanSpectrumSurf[cascade]!;

                        shader.SetInt("resolution", resolution);
                        shader.SetInt("cascade", cascade);
                        shader.SetInt("seed", setup.Seed);
                        shader.SetInt("model", (int)setup.Model);
                        shader.SetFloat("time", oceanTime);
                        // Base tile/band table stays unchanged: the horizontal scale is a
                        // sampling/wave-frame remap, not a tile or resolution reallocation.
                        shader.SetFloat("tile", OceanSpectrumCascades.TileM(cascade, setup.Quality));
                        float axisCos = setup.AxisCos[cascade];
                        float axisSin = setup.AxisSin[cascade];
                        shader.SetFloat("scaleAlong", setup.AlongScale[cascade]);
                        shader.SetFloat("scaleWidth", setup.WidthScale[cascade]);
                        shader.SetFloat("axisCos", axisCos);
                        shader.SetFloat("axisSin", axisSin);
                        shader.SetFloat("windU10", setup.BaseWindU10);
                        shader.SetFloat("fetchM", setup.FetchM);
                        shader.SetFloat("swellPeriodS", setup.SwellPeriodS);
                        shader.SetFloat("swellSpreadRad", setup.SwellSpreadRad);
                        shader.SetFloat("alignment", setup.Alignment);
                        shader.SetFloat("turbulence", setup.Turbulence);
                        shader.SetFloat("chop", setup.CascadeChop[cascade]);
                        shader.SetFloat("foldStart", setup.FoldStart);
                        shader.SetFloat("foldSoftness", setup.FoldSoftness);
                        shader.SetFloat("windNorm", setup.WindNorm[cascade]);
                        shader.SetFloat("swellNorm", setup.SwellNorm[cascade]);
                        // The FFT grid is the cascade wave frame, so directional lobes are
                        // evaluated in local coordinates for that frame.
                        shader.SetVector("windDir", OceanSpectrumCascades.ToLocal(setup.WindDir, axisCos, axisSin));
                        shader.SetVector("swellDir", OceanSpectrumCascades.ToLocal(setup.SwellDir, axisCos, axisSin));
                        shader.SetRWTexture2D("scratchA", oceanSpectrumScratchA);
                        shader.SetRWTexture2D("scratchB", oceanSpectrumScratchB);
                        shader.SetRWTexture2D("dispTarget", disp);
                        shader.SetRWTexture2D("surfTarget", surf);

                        shader.Dispatch2D(list, buildKernel, resolution, resolution);
                        // N groups along X: one 64-thread group per line (row or column).
                        shader.Dispatch(list, rowsKernel, (uint)resolution, 1u, 1u);
                        shader.Dispatch(list, colsKernel, (uint)resolution, 1u, 1u);
                        shader.Dispatch2D(list, finalizeKernel, resolution, resolution);
                    }
                    list.Submit();
                }
                finally
                {
                    if (sectionOpen) TimedSectionEnd(timedCapture, GpuTimingCapture.SlotOceanSpectrum);
                }

                if (!oceanSpectrumGenerationLogged)
                {
                    oceanSpectrumGenerationLogged = true;
                    Debug.Info($"Renderer: ocean spectrum FFT cascades generated (c0..c2={geometricResolution}, " +
                        $"c3..c5={(detailResolution > 0 ? detailResolution : 0)}, " +
                        $"seed={setup.Seed}, model={setup.Model}, time={oceanTime:F3})");
                }
                return true;
            }
            catch (Exception ex)
            {
                if (!oceanSpectrumFailureLogged)
                {
                    oceanSpectrumFailureLogged = true;
                    Debug.Error("Renderer: ocean spectrum FFT generation failed", ex);
                }
                return false;
            }
        }

        /// <summary>
        /// Offline <c>--cli ocean-spectrum</c> backend: ensures the device and targets,
        /// warms up, times <paramref name="timingRepeats"/> generations (per-iteration with
        /// a queue wait, then back-to-back for the amortised batch mean), waits for idle
        /// and reads back disp/surf for every active cascade. Uses the same generator as
        /// the live path; only the readback is standalone.
        /// </summary>
        public OceanSpectrumGpuResult RunOceanSpectrumStandalone(OceanSpectrumSetup setup, float oceanTime,
            int timingRepeats = 5)
        {
            if (setup is null) throw new ArgumentNullException(nameof(setup));
            EnsureContext();
            if (Context is null) throw new InvalidOperationException("Could not create the compute device.");
            EnsureOceanSpectrumTargets(setup.Resolution);
            _ = GetShader(typeof(OceanSpectrumFftShader));

            // Warm up the shader/queue (not timed).
            for (int i = 0; i < OceanSpectrumWarmupRepeats; i++)
            {
                if (!RunOceanSpectrumGeneration(setup, oceanTime))
                    throw new InvalidOperationException("Ocean spectrum FFT generation failed during warmup.");
            }
            Context.DirectQueue.WaitIdle();

            int repeats = Math.Max(1, timingRepeats);
            double[] samples = new double[repeats];
            Stopwatch watch = new();
            for (int i = 0; i < repeats; i++)
            {
                watch.Restart();
                if (!RunOceanSpectrumGeneration(setup, oceanTime))
                    throw new InvalidOperationException("Ocean spectrum FFT generation failed during timing.");
                Context.DirectQueue.WaitIdle();
                watch.Stop();
                samples[i] = watch.Elapsed.TotalMilliseconds;
            }
            double sum = 0;
            for (int i = 0; i < samples.Length; i++) sum += samples[i];
            double meanMs = sum / samples.Length;

            // Amortised cost of the shape the live frame submits: repeat back-to-back
            // lists with one queue wait at the end.
            watch.Restart();
            for (int i = 0; i < repeats; i++)
            {
                if (!RunOceanSpectrumGeneration(setup, oceanTime))
                    throw new InvalidOperationException("Ocean spectrum FFT generation failed during batch timing.");
            }
            Context.DirectQueue.WaitIdle();
            watch.Stop();
            double batchMeanMs = watch.Elapsed.TotalMilliseconds / repeats;

            int[] resolutions = new int[OceanSpectrumCascadeCount];
            float4[][] disp = new float4[OceanSpectrumCascadeCount][];
            float4[][] surf = new float4[OceanSpectrumCascadeCount][];
            for (int cascade = 0; cascade < OceanSpectrumCascadeCount; cascade++)
            {
                resolutions[cascade] = oceanSpectrumResolutions[cascade];
                if (resolutions[cascade] > 0)
                {
                    disp[cascade] = oceanSpectrumDisp[cascade]!.GetData();
                    surf[cascade] = oceanSpectrumSurf[cascade]!.GetData();
                }
                else
                {
                    disp[cascade] = Array.Empty<float4>();
                    surf[cascade] = Array.Empty<float4>();
                }
            }

            return new OceanSpectrumGpuResult
            {
                Cascades = OceanSpectrumCascadeCount,
                Resolutions = resolutions,
                Disp = disp,
                Surf = surf,
                MeanMs = meanMs,
                BatchMeanMs = batchMeanMs,
                TimingRepeats = repeats,
            };
        }
    }
}
