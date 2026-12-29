//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// --cli ocean-spectrum: spectral ocean FFT cascade dump, CPU/GPU parity and
// determinism gate for handoff 02. Six cascades: c0 long swell, c1 wind sea, c2 ripple,
// c3..c5 normal-only detail. Three modes:
//   --cpu      CPU reference only (OceanSpectrumCpuReference); never creates D3D12.
//   --gpu      GPU multi-cascade FFT only (RenderPipeline.RunOceanSpectrumStandalone).
//   --parity   CPU vs GPU at --time and --parity-time (default time + 2.5 s).
// --resolution 256|512|1024 maps to Low/Medium/High (Low 256 has no detail cascades;
// Medium 512 runs c0..c2 at 512 and c3..c5 at 256; High 1024 runs them at 1024/512).
// Writes per-cascade raw f32 fields, PNG previews and spectrum-stats.json; exits 1
// on NaN, parity tolerance violations, non-deterministic GPU repeats or bad args.
//
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using DivisionEngine.Components;
using DivisionEngine.Rendering;
using DivisionEngine.Rendering.Ocean;
using Curve = DivisionEngine.MathUtilities.Curve;
using Environment = DivisionEngine.Components.Environment;
using SkiaSharp;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// <c>--cli ocean-spectrum</c>: dumps the six spectral FFT cascades (c0 long swell,
    /// c1 wind sea, c2 ripple, c3..c5 normal-only micro-detail), compares GPU against the
    /// CPU reference at two times, checks repeated GPU generation is bit-identical, and
    /// reports timings. --cpu runs entirely without D3D12. Tolerances (starting): height
    /// maxAbs <= 2e-3 m, displacement <= 5e-3 m, normal slopes <= 2e-2, Jacobian <= 5e-3,
    /// fold <= 5e-3. Detail cascades are compared on all seven fields as well (their
    /// height/displacement/Jacobian/fold are not used by the provider).
    /// </summary>
    internal static class OceanSpectrumCli
    {
        private const string DefaultOutDirectory = "artifacts/ocean-fft/spectrum";
        private const string Schema = "ocean.spectrum.stats.v1";
        private const int CascadeCount = 6;

        // Field order shared by dumps, parity, NaN counts and stats.
        private static readonly string[] FieldNames =
            ["height", "dispX", "dispZ", "slopeX", "slopeZ", "jacobian", "fold"];

        // Starting parity gates (absolute max error per field).
        private static readonly double[] FieldTolerances =
            [2e-3, 5e-3, 5e-3, 2e-2, 2e-2, 5e-3, 5e-3];

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        };

        private sealed class Options
        {
            public string Mode = "parity";
            public string Preset = "swell";
            public int Resolution = 512;
            public bool ResolutionSet;
            public string? Quality;
            public int? Seed;
            public float Time;
            public float? ParityTime;
            public OceanSpectrumModel? Model;
            public float? WindSpeed;
            public float? FetchM;
            public float? SwellHeightM;
            public float? SwellPeriodS;
            public float? SwellDirectionDeg;
            public float? SwellSpreadDeg;
            public float? Chop;
            public float? FoldStart;
            public float? FoldSoftness;
            public float? Alignment;
            public float? Turbulence;
            public float? GainSwell;
            public float? GainWind;
            public float? GainRipple;
            public float? GainDetail;
            public float? HorizontalScale;
            public float?[] WavelengthScale = new float?[6];
            public float?[] WidthScale = new float?[6];
            public Curve? AmplitudeCurve;
            public Curve? WavelengthCurve;
            public string OutDirectory = DefaultOutDirectory;
            public int TimingRepeats = 5;
            public bool Help;
        }

        public static bool Run(string[] args)
        {
            // DivisionCLI dispatches the full command line (--cli ocean-spectrum ...); strip
            // the selector so the strict option parser only sees ocean-spectrum options.
            int start = 0;
            if (args.Length >= 2 &&
                string.Equals(args[0], "--cli", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(args[1], "ocean-spectrum", StringComparison.OrdinalIgnoreCase))
            {
                start = 2;
            }
            string[] cliArgs = start == 0 ? args : args[start..];

            Options options;
            try
            {
                options = Parse(cliArgs);
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine($"ocean-spectrum: {ex.Message}");
                Console.Error.WriteLine("Run '--cli help ocean-spectrum' for usage.");
                DivisionCLI.SetExitCode(1);
                return true;
            }

            if (options.Help)
            {
                PrintHelp();
                DivisionCLI.SetExitCode(0);
                return true;
            }

            try
            {
                return Execute(options);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"ocean-spectrum: {ex.GetType().Name}: {ex.Message}");
                DivisionCLI.SetExitCode(1);
                return true;
            }
        }

        private static void PrintHelp()
        {
            Console.WriteLine("Usage: divisioncli --cli ocean-spectrum [--cpu|--gpu|--parity] [options]");
            Console.WriteLine("Modes: --cpu (CPU only, no D3D12), --gpu (GPU only), --parity (default: CPU vs GPU)");
            Console.WriteLine("Options: --preset calm|breeze|swell|storm|windsea (default swell)");
            Console.WriteLine("         --resolution 256|512|1024 (default 512 Medium)  or  --quality low|medium|high");
            Console.WriteLine("         --seed N  --time S (default 0)  --parity-time S (default time + 2.5)");
            Console.WriteLine("         --model jonswap|pm|phillips  --wind-speed M/S  --fetch-m M  --swell-height M");
            Console.WriteLine("         --swell-period S  --swell-direction-deg DEG  --swell-spread-deg DEG");
            Console.WriteLine("         --chop C  --fold-start J0  --fold-softness S  --alignment A  --turbulence T");
            Console.WriteLine("         --gain-swell G  --gain-wind G  --gain-ripple G  --gain-detail G");
            Console.WriteLine("         --horizontal-scale H (0.25..4)  --wavelength-scale-0..5 S  --width-scale-0..5 W (0.25..4)");
            Console.WriteLine("         --amplitude-curve <Curve text>  --wavelength-curve <Curve text>  (empty = identity 1.0)");
            Console.WriteLine("         --out <dir> (default artifacts/ocean-fft/spectrum)  --timing-repeats N (default 5)");
            Console.WriteLine("Outputs: cascade<0..5>-{height,dispX,dispZ,slopeX,slopeZ,jacobian,fold}.f32,");
            Console.WriteLine("         cascade<0..5>-{height,slope,fold,jacobian}.png and spectrum-stats.json.");
            Console.WriteLine("Cascades: c0 long swell, c1 wind sea, c2 ripple (Low/Medium/High 256/512/1024);");
            Console.WriteLine("          c3..c5 normal-only detail (Low off, Medium 256, High 512).");
            Console.WriteLine("Tolerances: height maxAbs<=2e-3, dispX/dispZ<=5e-3, slopeX/slopeZ<=2e-2, jacobian<=5e-3, fold<=5e-3.");
            Console.WriteLine("Exits 1 on NaN, parity/determinism failure or invalid arguments.");
        }

        // ------------------------------------------------------------------ parsing

        private static Options Parse(string[] args)
        {
            Options o = new();
            HashSet<string> seen = new(StringComparer.Ordinal);
            bool modeSet = false;
            bool helpSet = false;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (arg == "-h") arg = "--help";
                if (!arg.StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"Unexpected argument '{arg}'.");

                string name = arg;
                string? inlineValue = null;
                int eq = arg.IndexOf('=');
                if (eq >= 0)
                {
                    name = arg.Substring(0, eq);
                    inlineValue = arg.Substring(eq + 1);
                }

                if (name is "--cpu" or "--gpu" or "--parity")
                {
                    if (inlineValue is not null)
                        throw new ArgumentException($"{name} does not take a value.");
                    if (!seen.Add(name))
                        throw new ArgumentException($"Duplicate option {name}.");
                    if (modeSet)
                        throw new ArgumentException("Choose exactly one mode of --cpu, --gpu or --parity.");
                    modeSet = true;
                    o.Mode = name.Substring(2);
                    continue;
                }
                if (name == "--help")
                {
                    if (inlineValue is not null)
                        throw new ArgumentException("--help does not take a value.");
                    if (!seen.Add(name))
                        throw new ArgumentException("Duplicate option --help.");
                    helpSet = true;
                    continue;
                }

                if (!IsValueFlag(name))
                    throw new ArgumentException($"Unknown option '{name}'.");
                if (!seen.Add(name))
                    throw new ArgumentException($"Duplicate option {name}.");

                string value;
                if (inlineValue is not null)
                {
                    value = inlineValue;
                }
                else
                {
                    if (i + 1 >= args.Length)
                        throw new ArgumentException($"Missing value for {name}.");
                    value = args[++i];
                    if (value.StartsWith("--", StringComparison.Ordinal))
                        throw new ArgumentException($"Missing value for {name}.");
                }

                ApplyOption(o, name, value);
            }

            if (helpSet) o.Help = true;

            if (o.Quality is not null)
            {
                int qualityResolution = o.Quality switch
                {
                    "low" => 256,
                    "medium" => 512,
                    "high" => 1024,
                    _ => throw new ArgumentException($"--quality expects low, medium or high (got '{o.Quality}')."),
                };
                if (o.ResolutionSet && o.Resolution != qualityResolution)
                    throw new ArgumentException(
                        $"--resolution {o.Resolution} conflicts with --quality {o.Quality} ({qualityResolution}).");
                o.Resolution = qualityResolution;
            }
            return o;
        }

        private static bool IsValueFlag(string name) => name is
            "--preset" or "--resolution" or "--quality" or "--seed" or "--time" or "--parity-time" or
            "--model" or "--wind-speed" or "--fetch-m" or "--swell-height" or
            "--swell-period" or "--swell-direction-deg" or "--swell-spread-deg" or
            "--chop" or "--fold-start" or "--fold-softness" or "--alignment" or
            "--turbulence" or "--gain-swell" or "--gain-wind" or "--gain-ripple" or
            "--gain-detail" or "--horizontal-scale" or
            "--wavelength-scale-0" or "--wavelength-scale-1" or "--wavelength-scale-2" or
            "--wavelength-scale-3" or "--wavelength-scale-4" or "--wavelength-scale-5" or
            "--width-scale-0" or "--width-scale-1" or "--width-scale-2" or
            "--width-scale-3" or "--width-scale-4" or "--width-scale-5" or
            "--amplitude-curve" or "--wavelength-curve" or "--out" or "--timing-repeats";

        private static void ApplyOption(Options o, string name, string value)
        {
            switch (name)
            {
                case "--preset":
                    o.Preset = OceanWavePresets.Normalize(value)
                        ?? throw new ArgumentException(
                            $"--preset expects one of {string.Join(", ", OceanWavePresets.Names)} (got '{value}').");
                    break;
                case "--resolution":
                    o.Resolution = ParseInt(name, value, 0, 1_000_000);
                    if (o.Resolution is not (256 or 512 or 1024))
                        throw new ArgumentException($"--resolution expects 256, 512 or 1024 (got {o.Resolution}).");
                    o.ResolutionSet = true;
                    break;
                case "--quality":
                    o.Quality = value.Trim().ToLowerInvariant();
                    if (o.Quality is not ("low" or "medium" or "high"))
                        throw new ArgumentException($"--quality expects low, medium or high (got '{value}').");
                    break;
                case "--seed":
                    o.Seed = ParseInt(name, value, 0, 1_000_000);
                    break;
                case "--time":
                    o.Time = ParseFloat(name, value, 0f, 1_000_000f);
                    break;
                case "--parity-time":
                    o.ParityTime = ParseFloat(name, value, 0f, 1_000_000f);
                    break;
                case "--model":
                    o.Model = ParseModel(name, value);
                    break;
                case "--wind-speed":
                    // -1 selects the OceanSettings auto/base path; sea state is forced Off here.
                    o.WindSpeed = ParseFloat(name, value, -1f, 40f);
                    break;
                case "--fetch-m":
                    o.FetchM = ParseFloat(name, value, 1000f, 500000f);
                    break;
                case "--swell-height":
                    o.SwellHeightM = ParseFloat(name, value, 0f, 6f);
                    break;
                case "--swell-period":
                    o.SwellPeriodS = ParseFloat(name, value, 2f, 30f);
                    break;
                case "--swell-direction-deg":
                    o.SwellDirectionDeg = ParseFloat(name, value, 0f, 360f);
                    break;
                case "--swell-spread-deg":
                    o.SwellSpreadDeg = ParseFloat(name, value, 5f, 90f);
                    break;
                case "--chop":
                    o.Chop = ParseFloat(name, value, 0f, 2f);
                    break;
                case "--fold-start":
                    o.FoldStart = ParseFloat(name, value, -1f, 1f);
                    break;
                case "--fold-softness":
                    o.FoldSoftness = ParseFloat(name, value, 0.01f, 1f);
                    break;
                case "--alignment":
                    o.Alignment = ParseFloat(name, value, 0f, 1f);
                    break;
                case "--turbulence":
                    o.Turbulence = ParseFloat(name, value, 0f, 1f);
                    break;
                case "--gain-swell":
                    o.GainSwell = ParseFloat(name, value, 0f, 4f);
                    break;
                case "--gain-wind":
                    o.GainWind = ParseFloat(name, value, 0f, 4f);
                    break;
                case "--gain-ripple":
                    o.GainRipple = ParseFloat(name, value, 0f, 4f);
                    break;
                case "--gain-detail":
                    o.GainDetail = ParseFloat(name, value, 0f, 4f);
                    break;
                case "--horizontal-scale":
                    o.HorizontalScale = ParseFloat(name, value, 0.25f, 4f);
                    break;
                case "--wavelength-scale-0": o.WavelengthScale[0] = ParseFloat(name, value, 0.25f, 4f); break;
                case "--wavelength-scale-1": o.WavelengthScale[1] = ParseFloat(name, value, 0.25f, 4f); break;
                case "--wavelength-scale-2": o.WavelengthScale[2] = ParseFloat(name, value, 0.25f, 4f); break;
                case "--wavelength-scale-3": o.WavelengthScale[3] = ParseFloat(name, value, 0.25f, 4f); break;
                case "--wavelength-scale-4": o.WavelengthScale[4] = ParseFloat(name, value, 0.25f, 4f); break;
                case "--wavelength-scale-5": o.WavelengthScale[5] = ParseFloat(name, value, 0.25f, 4f); break;
                case "--width-scale-0": o.WidthScale[0] = ParseFloat(name, value, 0.25f, 4f); break;
                case "--width-scale-1": o.WidthScale[1] = ParseFloat(name, value, 0.25f, 4f); break;
                case "--width-scale-2": o.WidthScale[2] = ParseFloat(name, value, 0.25f, 4f); break;
                case "--width-scale-3": o.WidthScale[3] = ParseFloat(name, value, 0.25f, 4f); break;
                case "--width-scale-4": o.WidthScale[4] = ParseFloat(name, value, 0.25f, 4f); break;
                case "--width-scale-5": o.WidthScale[5] = ParseFloat(name, value, 0.25f, 4f); break;
                case "--amplitude-curve":
                    o.AmplitudeCurve = ParseCurve(name, value);
                    break;
                case "--wavelength-curve":
                    o.WavelengthCurve = ParseCurve(name, value);
                    break;
                case "--out":
                    if (string.IsNullOrWhiteSpace(value))
                        throw new ArgumentException("--out expects a non-empty directory path.");
                    o.OutDirectory = value;
                    break;
                case "--timing-repeats":
                    o.TimingRepeats = ParseInt(name, value, 1, 20);
                    break;
                default:
                    throw new ArgumentException($"Unknown option '{name}'.");
            }
        }

        private static int ParseInt(string flag, string text, int min, int max)
        {
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                throw new ArgumentException($"{flag} expects an integer (got '{text}').");
            if (value < min || value > max)
                throw new ArgumentException($"{flag} must be in [{min}, {max}] (got {value}).");
            return value;
        }

        private static float ParseFloat(string flag, string text, float min, float max)
        {
            if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ||
                !float.IsFinite(value))
                throw new ArgumentException($"{flag} expects a finite number (got '{text}').");
            if (value < min || value > max)
                throw new ArgumentException(string.Format(CultureInfo.InvariantCulture,
                    "{0} must be in [{1}, {2}] (got {3}).", flag, min, max, value));
            return value;
        }

        private static OceanSpectrumModel ParseModel(string flag, string text)
        {
            string key = text.Trim().ToLowerInvariant()
                .Replace("-", string.Empty, StringComparison.Ordinal)
                .Replace("_", string.Empty, StringComparison.Ordinal);
            return key switch
            {
                "jonswap" => OceanSpectrumModel.Jonswap,
                "pm" or "piersonmoskowitz" => OceanSpectrumModel.PiersonMoskowitz,
                "phillips" => OceanSpectrumModel.Phillips,
                _ => throw new ArgumentException($"{flag} expects jonswap, pm or phillips (got '{text}')."),
            };
        }

        private static Curve ParseCurve(string flag, string text)
        {
            if (!Curve.TryParse(text, out Curve? curve) || curve is null)
                throw new ArgumentException($"{flag} expects Curve.Parse text, e.g. (Curve:Clamp:Clamp:0,1,0,0,0.33333334,0.33333334,None;1,2,0,0,0.33333334,0.33333334,None) (got '{text}').");
            return curve;
        }

        // ------------------------------------------------------------------ setup

        private static OceanSettings BuildSettings(Options o)
        {
            OceanSettings s = new();
            OceanWavePresets.Apply(s, o.Preset);
            s.oceanSeaState = OceanSeaStateMode.Off;
            s.oceanQuality = o.Resolution switch
            {
                256 => OceanSettings.OceanQuality.Low,
                512 => OceanSettings.OceanQuality.Medium,
                _ => OceanSettings.OceanQuality.High,
            };
            if (o.Seed.HasValue) s.oceanSeed = o.Seed.Value;
            if (o.Model.HasValue) s.oceanSpectrumModel = o.Model.Value;
            if (o.WindSpeed.HasValue) s.oceanWindSpeed = o.WindSpeed.Value;
            if (o.FetchM.HasValue) s.oceanFetchM = o.FetchM.Value;
            if (o.SwellHeightM.HasValue) s.oceanSwellHeightM = o.SwellHeightM.Value;
            if (o.SwellPeriodS.HasValue) s.oceanSwellPeriodS = o.SwellPeriodS.Value;
            if (o.SwellDirectionDeg.HasValue) s.oceanSwellDirectionDeg = o.SwellDirectionDeg.Value;
            if (o.SwellSpreadDeg.HasValue) s.oceanSwellSpreadDeg = o.SwellSpreadDeg.Value;
            if (o.Chop.HasValue) s.oceanSpectrumChop = o.Chop.Value;
            if (o.FoldStart.HasValue) s.oceanSpectrumFoldStart = o.FoldStart.Value;
            if (o.FoldSoftness.HasValue) s.oceanSpectrumFoldSoftness = o.FoldSoftness.Value;
            if (o.Alignment.HasValue) s.oceanSpectrumAlignment = o.Alignment.Value;
            if (o.Turbulence.HasValue) s.oceanSpectrumTurbulence = o.Turbulence.Value;
            if (o.GainSwell.HasValue) s.oceanSpectrumGainSwell = o.GainSwell.Value;
            if (o.GainWind.HasValue) s.oceanSpectrumGainWind = o.GainWind.Value;
            if (o.GainRipple.HasValue) s.oceanSpectrumGainRipple = o.GainRipple.Value;
            if (o.GainDetail.HasValue) s.oceanSpectrumGainDetail = o.GainDetail.Value;
            if (o.HorizontalScale.HasValue) s.oceanSpectrumHorizontalScale = o.HorizontalScale.Value;
            for (int c = 0; c < 6; c++)
            {
                if (o.WavelengthScale[c].HasValue)
                    SetWavelengthScale(s, c, o.WavelengthScale[c]!.Value);
                if (o.WidthScale[c].HasValue)
                    SetWidthScale(s, c, o.WidthScale[c]!.Value);
            }
            if (o.AmplitudeCurve is not null) s.oceanSpectrumAmplitudeCurve = new Curve(o.AmplitudeCurve);
            if (o.WavelengthCurve is not null) s.oceanSpectrumWavelengthCurve = new Curve(o.WavelengthCurve);
            return s;
        }

        private static void SetWavelengthScale(OceanSettings s, int cascade, float value)
        {
            switch (cascade)
            {
                case 0: s.oceanSpectrumWavelengthScale0 = value; break;
                case 1: s.oceanSpectrumWavelengthScale1 = value; break;
                case 2: s.oceanSpectrumWavelengthScale2 = value; break;
                case 3: s.oceanSpectrumWavelengthScale3 = value; break;
                case 4: s.oceanSpectrumWavelengthScale4 = value; break;
                case 5: s.oceanSpectrumWavelengthScale5 = value; break;
            }
        }

        private static void SetWidthScale(OceanSettings s, int cascade, float value)
        {
            switch (cascade)
            {
                case 0: s.oceanSpectrumWidthScale0 = value; break;
                case 1: s.oceanSpectrumWidthScale1 = value; break;
                case 2: s.oceanSpectrumWidthScale2 = value; break;
                case 3: s.oceanSpectrumWidthScale3 = value; break;
                case 4: s.oceanSpectrumWidthScale4 = value; break;
                case 5: s.oceanSpectrumWidthScale5 = value; break;
            }
        }

        // ------------------------------------------------------------------ execute

        private static bool Execute(Options o)
        {
            string outDir = o.OutDirectory;
            Directory.CreateDirectory(outDir);
            float time = o.Time;
            float parityTime = o.ParityTime ?? time + 2.5f;
            if (!float.IsFinite(parityTime) || parityTime < 0f)
                throw new ArgumentException("--parity-time must be a finite non-negative time.");

            List<string> errors = [];
            Environment environment = new();
            OceanSettings settings = BuildSettings(o);
            OceanSeaState seaState = OceanSeaState.Evaluate(settings, environment, time);
            OceanSpectrumSetup setup = OceanSpectrumSetup.Build(settings, seaState, environment, o.Resolution);

            OceanSpectrumCascadeData[]? cpuAtTime = null;
            OceanSpectrumCascadeData[]? cpuAtParity = null;
            OceanSpectrumGpuResult? gpuAtTime = null;
            OceanSpectrumGpuResult? gpuRepeat = null;
            OceanSpectrumGpuResult? gpuAtParity = null;

            if (o.Mode != "gpu")
            {
                try
                {
                    cpuAtTime = OceanSpectrumCpuReference.GenerateAll(setup, time);
                    if (o.Mode == "parity")
                        cpuAtParity = parityTime == time ? cpuAtTime
                            : OceanSpectrumCpuReference.GenerateAll(setup, parityTime);
                }
                catch (Exception ex)
                {
                    errors.Add("cpu: " + ex.GetType().Name + ": " + ex.Message);
                }
            }

            if (o.Mode != "cpu")
            {
                try
                {
                    using RenderPipeline pipeline = new();
                    gpuAtTime = pipeline.RunOceanSpectrumStandalone(setup, time, o.TimingRepeats);
                    // Same-time repeat for the determinism gate.
                    gpuRepeat = pipeline.RunOceanSpectrumStandalone(setup, time, 1);
                    if (o.Mode == "parity")
                        gpuAtParity = parityTime == time ? gpuAtTime
                            : pipeline.RunOceanSpectrumStandalone(setup, parityTime, 1);
                }
                catch (Exception ex)
                {
                    errors.Add("gpu: " + ex.GetType().Name + ": " + ex.Message);
                }
            }

            float[][][]? gpuFields = gpuAtTime is not null ? ExtractGpuAll(gpuAtTime) : null;
            float[][][]? gpuRepeatFields = gpuRepeat is not null ? ExtractGpuAll(gpuRepeat) : null;
            float[][][]? gpuParityFields = gpuAtParity is not null ? ExtractGpuAll(gpuAtParity) : null;
            float[][][]? cpuFields = cpuAtTime is not null ? ExtractCpuAll(cpuAtTime) : null;
            float[][][]? cpuParityFields = cpuAtParity is not null ? ExtractCpuAll(cpuAtParity) : null;

            // Primary dump/preview source: GPU when requested and available; CPU otherwise.
            string dumpSource;
            float[][][]? primary;
            if (o.Mode == "cpu")
            {
                dumpSource = "cpu";
                primary = cpuFields;
            }
            else if (gpuFields is not null)
            {
                dumpSource = "gpu";
                primary = gpuFields;
            }
            else
            {
                dumpSource = "cpu";
                primary = cpuFields;
            }

            // ---- NaN counts (all generated data used by this run) ----
            Dictionary<string, object?> nanRoot = [];
            int nanTotal = 0;
            nanRoot["gpu"] = BuildNanSection(gpuFields, ref nanTotal);
            nanRoot["gpuParityTime"] = BuildNanSection(gpuParityFields, ref nanTotal);
            nanRoot["cpu"] = BuildNanSection(cpuFields, ref nanTotal);
            nanRoot["cpuParityTime"] = BuildNanSection(cpuParityFields, ref nanTotal);
            nanRoot["total"] = nanTotal;

            // ---- stats ----
            List<Dictionary<string, object?>>? gpuStats = gpuFields is not null ? BuildStatsAll(gpuFields, setup) : null;
            List<Dictionary<string, object?>>? cpuStats = cpuFields is not null ? BuildStatsAll(cpuFields, setup) : null;

            // ---- parity ----
            List<string> violations = [];
            Dictionary<string, object?>? parityAtTime = null;
            Dictionary<string, object?>? parityAtParity = null;
            bool parityRequested = o.Mode == "parity";
            if (parityRequested)
            {
                if (gpuFields is not null && cpuFields is not null)
                    parityAtTime = CompareFields(time, gpuFields, cpuFields, violations);
                else
                    parityAtTime = MissingParity(time, "GPU or CPU data unavailable", violations);
                if (parityTime == time)
                {
                    parityAtParity = parityAtTime;
                }
                else if (gpuParityFields is not null && cpuParityFields is not null)
                {
                    parityAtParity = CompareFields(parityTime, gpuParityFields, cpuParityFields, violations);
                }
                else
                {
                    parityAtParity = MissingParity(parityTime, "GPU or CPU data unavailable at parity time", violations);
                }
            }

            // ---- determinism (GPU repeat at the same time must be bit-identical) ----
            Dictionary<string, object?> determinism = CheckDeterminism(time, gpuFields, gpuRepeatFields);
            bool determinismPassed = determinism.TryGetValue("passed", out object? detPass) && detPass is true;

            // ---- timings ----
            Dictionary<string, object?> timings = [];
            if (gpuAtTime is not null)
            {
                timings["gpu"] = new Dictionary<string, object?>
                {
                    ["meanMs"] = gpuAtTime.MeanMs,
                    ["batchMeanMs"] = gpuAtTime.BatchMeanMs,
                    ["timingRepeats"] = gpuAtTime.TimingRepeats,
                    ["warmupRepeats"] = 2,
                };
                if (gpuAtParity is not null && parityTime != time)
                {
                    timings["gpuParityTime"] = new Dictionary<string, object?>
                    {
                        ["meanMs"] = gpuAtParity.MeanMs,
                        ["batchMeanMs"] = gpuAtParity.BatchMeanMs,
                        ["timingRepeats"] = gpuAtParity.TimingRepeats,
                        ["warmupRepeats"] = 2,
                    };
                }
            }
            else
            {
                timings["gpu"] = null;
            }

            // ---- dump raw f32 + PNG previews from the primary source at --time ----
            List<Dictionary<string, object?>> dumpCascades = [];
            if (primary is not null)
            {
                for (int c = 0; c < CascadeCount; c++)
                {
                    float[][] fields = primary[c];
                    int count = fields[0].Length;
                    int side = TexelSide(count, c);
                    Dictionary<string, object?> meta = new()
                    {
                        ["cascade"] = c,
                        ["resolution"] = side,
                        ["files"] = new List<string>(),
                    };
                    List<string> files = (List<string>)meta["files"]!;
                    if (count > 0)
                    {
                        for (int f = 0; f < FieldNames.Length; f++)
                        {
                            string fileName = $"cascade{c}-{FieldNames[f]}.f32";
                            WriteFloat32(Path.Combine(outDir, fileName), fields[f]);
                            files.Add(fileName);
                        }
                        float maxAbsHeight = 0f;
                        float maxSlope = 0f;
                        float minJ = float.PositiveInfinity;
                        float maxJ = float.NegativeInfinity;
                        for (int i = 0; i < count; i++)
                        {
                            float h = fields[0][i];
                            if (float.IsFinite(h)) maxAbsHeight = MathF.Max(maxAbsHeight, MathF.Abs(h));
                            float sx = fields[3][i], sz = fields[4][i];
                            if (float.IsFinite(sx) && float.IsFinite(sz))
                                maxSlope = MathF.Max(maxSlope, MathF.Sqrt(sx * sx + sz * sz));
                            float j = fields[5][i];
                            if (float.IsFinite(j))
                            {
                                if (j < minJ) minJ = j;
                                if (j > maxJ) maxJ = j;
                            }
                        }
                        float safeHeight = maxAbsHeight > 1e-6f ? maxAbsHeight : 1f;
                        float safeSlope = maxSlope > 1e-6f ? maxSlope : 1f;
                        float jRange = maxJ - minJ;
                        float jMin = float.IsFinite(minJ) ? minJ : 0f;
                        string heightFile = $"cascade{c}-height.png";
                        string slopeFile = $"cascade{c}-slope.png";
                        string foldFile = $"cascade{c}-fold.png";
                        string jacobianFile = $"cascade{c}-jacobian.png";
                        WritePreviewPng(Path.Combine(outDir, heightFile), side,
                            i => 0.5f + 0.5f * fields[0][i] / safeHeight);
                        WritePreviewPng(Path.Combine(outDir, slopeFile), side,
                            i => MathF.Sqrt(fields[3][i] * fields[3][i] + fields[4][i] * fields[4][i]) / safeSlope);
                        WritePreviewPng(Path.Combine(outDir, foldFile), side, i => fields[6][i]);
                        WritePreviewPng(Path.Combine(outDir, jacobianFile), side,
                            i => jRange > 1e-6f ? (fields[5][i] - jMin) / jRange : 0.5f);
                        files.Add(heightFile);
                        files.Add(slopeFile);
                        files.Add(foldFile);
                        files.Add(jacobianFile);
                        meta["maxAbsHeight"] = maxAbsHeight;
                        meta["maxSlopeMag"] = maxSlope;
                        meta["minJacobian"] = float.IsFinite(minJ) ? minJ : null;
                        meta["maxJacobian"] = float.IsFinite(maxJ) ? maxJ : null;
                    }
                    dumpCascades.Add(meta);
                }
            }

            // ---- overall pass ----
            bool parityPassed = true;
            if (parityRequested)
            {
                if (parityAtTime is null || !(parityAtTime.TryGetValue("pass", out object? p1) && p1 is true)) parityPassed = false;
                if (parityTime != time && (parityAtParity is null || !(parityAtParity.TryGetValue("pass", out object? p2) && p2 is true))) parityPassed = false;
                if (gpuFields is null || cpuFields is null) parityPassed = false;
                if (parityTime != time && (gpuParityFields is null || cpuParityFields is null)) parityPassed = false;
            }
            bool pass = errors.Count == 0 && nanTotal == 0 && parityPassed;
            if (o.Mode != "cpu" && (gpuFields is null || !determinismPassed)) pass = false;
            if (o.Mode != "gpu" && cpuFields is null) pass = false;
            if (primary is null) pass = false;

            // ---- root JSON ----
            Dictionary<string, object?> root = [];
            root["schema"] = Schema;
            root["pass"] = pass;
            root["errors"] = errors;
            root["config"] = BuildConfig(o, settings, setup, time, parityTime, outDir);
            root["stats"] = new Dictionary<string, object?>
            {
                ["gpu"] = gpuStats,
                ["cpu"] = cpuStats,
            };
            root["nan"] = nanRoot;
            root["parity"] = parityRequested
                ? new Dictionary<string, object?>
                {
                    ["evaluated"] = true,
                    ["tolerance"] = BuildToleranceTable(),
                    ["atTime"] = parityAtTime,
                    ["atParityTime"] = parityAtParity,
                    ["violations"] = violations,
                    ["pass"] = parityPassed,
                }
                : new Dictionary<string, object?>
                {
                    ["evaluated"] = false,
                    ["skipped"] = "mode=" + o.Mode,
                };
            root["determinism"] = determinism;
            root["timings"] = timings;
            root["dumps"] = new Dictionary<string, object?>
            {
                ["source"] = dumpSource,
                ["time"] = time,
                ["resolution"] = setup.Resolution,
                ["fields"] = FieldNames,
                ["previews"] = new Dictionary<string, object?>
                {
                    ["height"] = "0.5 + 0.5*h/maxAbsHeight (0.5 when flat)",
                    ["slope"] = "sqrt(slopeX^2+slopeZ^2)/maxSlopeMag",
                    ["fold"] = "fold clamped 0..1",
                    ["jacobian"] = "(J-minJ)/(maxJ-minJ) (0.5 when constant)",
                    ["orientation"] = "row-major, row 0 = z 0 at top; no flip",
                },
                ["cascades"] = dumpCascades,
            };
            root["definitions"] = new Dictionary<string, object?>
            {
                ["rms"] = "sqrt(mean((gpu-cpu)^2)) over the cascade",
                ["relRms"] = "rms / max(rms(cpu), 1e-30)",
                ["stdHeight"] = "population standard deviation of height",
                ["foldCoverage"] = "fraction of texels with fold > 0",
                ["foldHalfCoverage"] = "fraction of texels with fold > 0.5",
                ["determinism"] = "GPU repeat at the same time must be bit-identical",
                ["detailCascades"] = "c3..c5 are normal-only (chop 0, J=1, fold=0, disp=0); height/J/fold are ignored by the provider but dumped and parity-checked",
            };

            string statsPath = Path.Combine(outDir, "spectrum-stats.json");
            File.WriteAllText(statsPath, JsonSerializer.Serialize(root, JsonOptions));

            // ---- stderr diagnostics on failure (stdout stays one summary line) ----
            foreach (string error in errors)
                Console.Error.WriteLine("ocean-spectrum: error: " + error);
            int printedViolations = 0;
            foreach (string violation in violations)
            {
                if (printedViolations >= 12)
                {
                    Console.Error.WriteLine($"ocean-spectrum: ... {violations.Count - printedViolations} more violation(s) in {statsPath}");
                    break;
                }
                Console.Error.WriteLine("ocean-spectrum: violation: " + violation);
                printedViolations++;
            }
            if (nanTotal > 0)
                Console.Error.WriteLine($"ocean-spectrum: NaN/Inf count = {nanTotal}");

            // ---- one concise summary line ----
            Console.WriteLine(BuildSummary(o, setup, parityRequested, gpuAtTime, determinism, nanTotal,
                violations, parityAtTime, parityAtParity, pass, statsPath));

            DivisionCLI.SetExitCode(pass ? 0 : 1);
            return true;
        }

        // ------------------------------------------------------------------ config / stats

        private static Dictionary<string, object?> BuildConfig(Options o, OceanSettings settings,
            OceanSpectrumSetup setup, float time, float parityTime, string outDir)
        {
            List<Dictionary<string, object?>> cascades = [];
            for (int c = 0; c < CascadeCount; c++)
            {
                int resolution = OceanSpectrumCascades.ResolutionForCascade(settings.oceanQuality, c);
                bool detail = c >= OceanSpectrumCascades.FirstDetailCascade;
                float baseTile = OceanSpectrumCascades.TileM(c, setup.Quality);
                cascades.Add(new Dictionary<string, object?>
                {
                    ["cascade"] = c,
                    ["enabled"] = resolution > 0,
                    ["resolution"] = resolution,
                    // Base tile/band metadata plus effective physical scale/LOD values from the setup.
                    ["baseTileM"] = baseTile,
                    ["tileM"] = baseTile,
                    ["tileAlongM"] = baseTile * setup.AlongScale[c],
                    ["tileAcrossM"] = baseTile * setup.WidthScale[c],
                    ["baseLambdaMinM"] = OceanSpectrumCascades.LambdaMinM(c),
                    ["baseLambdaMaxM"] = OceanSpectrumCascades.LambdaMaxM(c),
                    ["lambdaMinM"] = setup.EffectiveLambdaMinM(c),
                    ["lambdaMaxM"] = setup.EffectiveLambdaMaxM(c),
                    ["wavelengthScale"] = setup.AlongScale[c],
                    ["widthScale"] = setup.WidthScale[c],
                    ["axisCos"] = setup.AxisCos[c],
                    ["axisSin"] = setup.AxisSin[c],
                    ["chop"] = setup.CascadeChop[c],
                    ["windNorm"] = setup.WindNorm[c],
                    ["swellNorm"] = setup.SwellNorm[c],
                    ["targetVariance"] = setup.TargetVariance[c],
                    ["targetStd"] = Math.Sqrt(Math.Max(setup.TargetVariance[c], 0.0)),
                    ["heightBound"] = setup.HeightBound[c],
                    ["dispBound"] = setup.DispBound[c],
                    ["detailNormalOnly"] = detail,
                });
            }

            Dictionary<string, object?> config = new()
            {
                ["mode"] = o.Mode,
                ["preset"] = o.Preset,
                ["out"] = Path.GetFullPath(outDir),
                ["resolution"] = setup.Resolution,
                ["quality"] = settings.oceanQuality.ToString(),
                ["seed"] = settings.oceanSeed,
                ["time"] = time,
                ["parityTime"] = parityTime,
                ["model"] = settings.oceanSpectrumModel.ToString(),
                ["windSpeed"] = settings.oceanWindSpeed,
                ["baseWindU10"] = setup.BaseWindU10,
                ["fetchM"] = setup.FetchM,
                ["swellHeightM"] = settings.oceanSwellHeightM,
                ["swellPeriodS"] = setup.SwellPeriodS,
                ["swellDirectionDeg"] = settings.oceanSwellDirectionDeg,
                ["swellSpreadDeg"] = settings.oceanSwellSpreadDeg,
                ["swellSpreadRad"] = setup.SwellSpreadRad,
                ["chop"] = setup.Chop,
                ["foldStart"] = setup.FoldStart,
                ["foldSoftness"] = setup.FoldSoftness,
                ["alignment"] = setup.Alignment,
                ["turbulence"] = setup.Turbulence,
                ["gainSwell"] = settings.oceanSpectrumGainSwell,
                ["gainWind"] = settings.oceanSpectrumGainWind,
                ["gainRipple"] = settings.oceanSpectrumGainRipple,
                ["gainDetail"] = settings.oceanSpectrumGainDetail,
                ["horizontalScale"] = settings.oceanSpectrumHorizontalScale,
                ["wavelengthScales"] = setup.AlongScale,
                ["widthScales"] = setup.WidthScale,
                ["axisCos"] = setup.AxisCos,
                ["axisSin"] = setup.AxisSin,
                ["amplitudeCurve"] = settings.oceanSpectrumAmplitudeCurve?.ToString() ?? string.Empty,
                ["wavelengthCurve"] = settings.oceanSpectrumWavelengthCurve?.ToString() ?? string.Empty,
                ["amplitudeCurveScale"] = setup.AmplitudeCurveScale,
                ["effectiveLambdaMinM"] = new[] { setup.EffectiveLambdaMinM(0), setup.EffectiveLambdaMinM(1), setup.EffectiveLambdaMinM(2), setup.EffectiveLambdaMinM(3), setup.EffectiveLambdaMinM(4), setup.EffectiveLambdaMinM(5) },
                ["timingRepeats"] = o.TimingRepeats,
                ["setupSignature"] = setup.Signature,
                ["totalHs"] = setup.TotalHs,
                ["swellTargetHs"] = setup.SwellTargetHs,
                ["windTargetHs"] = setup.WindTargetHs,
                ["totalHeightBound"] = setup.TotalHeightBound,
                ["totalDispBound"] = setup.TotalDispBound,
                ["windDir"] = new[] { setup.WindDir.x, setup.WindDir.y },
                ["swellDir"] = new[] { setup.SwellDir.x, setup.SwellDir.y },
                ["cascadeChop"] = setup.CascadeChop,
                ["windNorm"] = setup.WindNorm,
                ["swellNorm"] = setup.SwellNorm,
                ["targetVariance"] = setup.TargetVariance,
                ["heightBound"] = setup.HeightBound,
                ["dispBound"] = setup.DispBound,
                ["cascades"] = cascades,
                ["note"] = "detail cascades c3..c5 are normal-only: chop=0, J=1, fold=0, disp=0; all fields are still dumped and parity-checked",
            };
            return config;
        }

        private static Dictionary<string, object?> BuildToleranceTable()
        {
            Dictionary<string, object?> table = [];
            for (int f = 0; f < FieldNames.Length; f++)
                table[FieldNames[f]] = FieldTolerances[f];
            table["unit"] = "absolute max error (m for height/displacement, dimensionless for slopes/J/fold)";
            return table;
        }

        private static int TexelSide(int count, int cascade)
        {
            if (count <= 0) return 0;
            int side = (int)Math.Round(Math.Sqrt(count));
            if (side * side != count)
                throw new InvalidOperationException($"Cascade {cascade} has {count} texels, not a square grid.");
            return side;
        }

        private static List<Dictionary<string, object?>> BuildStatsAll(float[][][] fields, OceanSpectrumSetup setup)
        {
            List<Dictionary<string, object?>> list = [];
            for (int c = 0; c < CascadeCount; c++)
            {
                int count = fields[c][0].Length;
                int side = TexelSide(count, c);
                Dictionary<string, object?> entry = new()
                {
                    ["cascade"] = c,
                    ["enabled"] = count > 0,
                    ["resolution"] = side,
                    ["targetStd"] = Math.Sqrt(Math.Max(setup.TargetVariance[c], 0.0)),
                };
                if (count > 0)
                {
                    float[][] f = fields[c];
                    double sum = 0.0;
                    double minH = double.PositiveInfinity;
                    double maxH = double.NegativeInfinity;
                    double maxAbsH = 0.0;
                    double maxAbsDisp = 0.0;
                    double minJ = double.PositiveInfinity;
                    double maxJ = double.NegativeInfinity;
                    double sumJ = 0.0;
                    double sumFold = 0.0;
                    double foldCount = 0.0;
                    double foldHalfCount = 0.0;
                    double maxFold = 0.0;
                    for (int i = 0; i < count; i++)
                    {
                        double h = f[0][i];
                        sum += h;
                        if (h < minH) minH = h;
                        if (h > maxH) maxH = h;
                        double ah = Math.Abs(h);
                        if (ah > maxAbsH) maxAbsH = ah;
                        double ddx = f[1][i];
                        double ddz = f[2][i];
                        double dm = Math.Sqrt(ddx * ddx + ddz * ddz);
                        if (dm > maxAbsDisp) maxAbsDisp = dm;
                        double j = f[5][i];
                        sumJ += j;
                        if (j < minJ) minJ = j;
                        if (j > maxJ) maxJ = j;
                        double fold = f[6][i];
                        sumFold += fold;
                        if (fold > maxFold) maxFold = fold;
                        if (fold > 0.0) foldCount += 1.0;
                        if (fold > 0.5) foldHalfCount += 1.0;
                    }
                    double mean = sum / count;
                    double variance = 0.0;
                    for (int i = 0; i < count; i++)
                    {
                        double d = f[0][i] - mean;
                        variance += d * d;
                    }
                    entry["meanHeight"] = mean;
                    entry["stdHeight"] = Math.Sqrt(variance / count);
                    entry["minHeight"] = minH;
                    entry["maxHeight"] = maxH;
                    entry["maxAbsHeight"] = maxAbsH;
                    entry["maxAbsDisp"] = maxAbsDisp;
                    entry["meanJacobian"] = sumJ / count;
                    entry["minJacobian"] = minJ;
                    entry["maxJacobian"] = maxJ;
                    entry["foldCoverage"] = foldCount / count;
                    entry["foldHalfCoverage"] = foldHalfCount / count;
                    entry["meanFold"] = sumFold / count;
                    entry["maxFold"] = maxFold;
                }
                list.Add(entry);
            }
            return list;
        }

        // ------------------------------------------------------------------ parity / determinism

        private static Dictionary<string, object?> CompareFields(double time, float[][][] gpu,
            float[][][] cpu, List<string> violations)
        {
            List<Dictionary<string, object?>> perCascade = [];
            double[] fieldMax = new double[FieldNames.Length];
            for (int f = 0; f < FieldNames.Length; f++) fieldMax[f] = 0.0;
            int totalNonFinite = 0;

            for (int c = 0; c < CascadeCount; c++)
            {
                int gpuN = gpu[c][0].Length;
                int cpuN = cpu[c][0].Length;
                int gpuSide = TexelSide(gpuN, c);
                if (gpuN != cpuN)
                {
                    violations.Add(string.Format(CultureInfo.InvariantCulture,
                        "t={0:F3} cascade={1} resolution mismatch gpu={2} cpu={3}",
                        time, c, gpuSide, TexelSide(cpuN, c)));
                    perCascade.Add(new Dictionary<string, object?>
                    {
                        ["cascade"] = c,
                        ["enabled"] = false,
                        ["error"] = "resolution mismatch",
                    });
                    continue;
                }
                if (gpuN == 0)
                {
                    perCascade.Add(new Dictionary<string, object?>
                    {
                        ["cascade"] = c,
                        ["enabled"] = false,
                        ["resolution"] = 0,
                    });
                    continue;
                }

                Dictionary<string, object?> fieldTable = [];
                Dictionary<string, object?> cascadeEntry = new()
                {
                    ["cascade"] = c,
                    ["enabled"] = true,
                    ["resolution"] = gpuSide,
                };
                for (int f = 0; f < FieldNames.Length; f++)
                {
                    float[] g = gpu[c][f];
                    float[] r = cpu[c][f];
                    double maxAbs = 0.0;
                    double sumSqDiff = 0.0;
                    double sumSqRef = 0.0;
                    int nonFinite = 0;
                    for (int i = 0; i < gpuN; i++)
                    {
                        double diff = (double)g[i] - (double)r[i];
                        if (!double.IsFinite(diff)) nonFinite++;
                        else
                        {
                            double ad = Math.Abs(diff);
                            if (ad > maxAbs) maxAbs = ad;
                            sumSqDiff += diff * diff;
                        }
                        double refValue = r[i];
                        if (!double.IsFinite(refValue)) nonFinite++;
                        else sumSqRef += refValue * refValue;
                    }
                    double rms = Math.Sqrt(sumSqDiff / gpuN);
                    double refRms = Math.Sqrt(sumSqRef / gpuN);
                    double relRms = rms / Math.Max(refRms, 1e-30);
                    fieldTable[FieldNames[f]] = new Dictionary<string, object?>
                    {
                        ["maxAbs"] = maxAbs,
                        ["rms"] = rms,
                        ["relRms"] = relRms,
                    };
                    if (maxAbs > fieldMax[f]) fieldMax[f] = maxAbs;
                    totalNonFinite += nonFinite;
                    if (nonFinite > 0)
                    {
                        violations.Add(string.Format(CultureInfo.InvariantCulture,
                            "t={0:F3} cascade={1} field={2} has {3} non-finite value(s)", time, c, FieldNames[f], nonFinite));
                    }
                    if (maxAbs > FieldTolerances[f])
                    {
                        violations.Add(string.Format(CultureInfo.InvariantCulture,
                            "t={0:F3} cascade={1} field={2} maxAbs={3:G6} > {4:G6}",
                            time, c, FieldNames[f], maxAbs, FieldTolerances[f]));
                    }
                }
                cascadeEntry["fields"] = fieldTable;
                perCascade.Add(cascadeEntry);
            }

            Dictionary<string, object?> maxTable = [];
            for (int f = 0; f < FieldNames.Length; f++) maxTable[FieldNames[f]] = fieldMax[f];
            return new Dictionary<string, object?>
            {
                ["time"] = time,
                ["perCascade"] = perCascade,
                ["maxAbs"] = maxTable,
                ["nonFinite"] = totalNonFinite,
                ["pass"] = violations.Count == 0,
            };
        }

        private static Dictionary<string, object?> MissingParity(double time, string reason, List<string> violations)
        {
            violations.Add(string.Format(CultureInfo.InvariantCulture, "t={0:F3} parity not evaluated: {1}", time, reason));
            return new Dictionary<string, object?>
            {
                ["time"] = time,
                ["evaluated"] = false,
                ["error"] = reason,
                ["pass"] = false,
            };
        }

        private static Dictionary<string, object?> CheckDeterminism(double time, float[][][]? a, float[][][]? b)
        {
            if (a is null || b is null)
            {
                return new Dictionary<string, object?>
                {
                    ["evaluated"] = false,
                    ["skipped"] = "GPU repeat not available",
                    ["passed"] = false,
                };
            }
            double maxAbsDiff = 0.0;
            long mismatchCount = 0;
            bool shapeMatch = true;
            for (int c = 0; c < CascadeCount; c++)
            {
                if (a[c][0].Length != b[c][0].Length)
                {
                    shapeMatch = false;
                    mismatchCount++;
                    continue;
                }
                for (int f = 0; f < FieldNames.Length; f++)
                {
                    float[] fa = a[c][f];
                    float[] fb = b[c][f];
                    if (fa.Length != fb.Length)
                    {
                        shapeMatch = false;
                        mismatchCount++;
                        continue;
                    }
                    for (int i = 0; i < fa.Length; i++)
                    {
                        if (BitConverter.SingleToInt32Bits(fa[i]) != BitConverter.SingleToInt32Bits(fb[i]))
                        {
                            mismatchCount++;
                            double ad = Math.Abs((double)fa[i] - (double)fb[i]);
                            if (double.IsFinite(ad) && ad > maxAbsDiff) maxAbsDiff = ad;
                        }
                    }
                }
            }
            bool passed = shapeMatch && mismatchCount == 0;
            return new Dictionary<string, object?>
            {
                ["evaluated"] = true,
                ["time"] = time,
                ["bitwiseIdentical"] = passed,
                ["mismatchCount"] = mismatchCount,
                ["maxAbsDiff"] = maxAbsDiff,
                ["passed"] = passed,
            };
        }

        // ------------------------------------------------------------------ extraction / NaN

        private static float[][][] ExtractGpuAll(OceanSpectrumGpuResult gpu)
        {
            float[][][] all = new float[CascadeCount][][];
            for (int c = 0; c < CascadeCount; c++)
            {
                float4[] surf = gpu.Surf[c];
                float4[] disp = gpu.Disp[c];
                if (surf.Length != disp.Length)
                    throw new InvalidOperationException(
                        $"GPU cascade {c} surf/disp length mismatch ({surf.Length} vs {disp.Length}).");
                int n = surf.Length;
                float[][] f = new float[FieldNames.Length][];
                for (int k = 0; k < FieldNames.Length; k++) f[k] = new float[n];
                for (int i = 0; i < n; i++)
                {
                    float4 s = surf[i];
                    float4 d = disp[i];
                    f[0][i] = s.x;
                    f[1][i] = d.x;
                    f[2][i] = d.y;
                    f[3][i] = s.y;
                    f[4][i] = s.z;
                    f[5][i] = d.z;
                    f[6][i] = s.w;
                }
                all[c] = f;
            }
            return all;
        }

        private static float[][][] ExtractCpuAll(OceanSpectrumCascadeData[] data)
        {
            if (data.Length != CascadeCount)
                throw new InvalidOperationException($"Expected {CascadeCount} CPU cascades, got {data.Length}.");
            float[][][] all = new float[CascadeCount][][];
            for (int c = 0; c < CascadeCount; c++)
            {
                OceanSpectrumCascadeData d = data[c];
                int n = d.Resolution > 0 && d.Height is not null ? d.Height.Length : 0;
                float[][] f = new float[FieldNames.Length][];
                if (n == 0)
                {
                    for (int k = 0; k < FieldNames.Length; k++) f[k] = [];
                    all[c] = f;
                    continue;
                }
                f[0] = d.Height;
                f[1] = d.DispX;
                f[2] = d.DispZ;
                f[3] = d.NormalSlopeX;
                f[4] = d.NormalSlopeZ;
                f[5] = d.Jacobian;
                f[6] = d.Fold;
                for (int k = 0; k < FieldNames.Length; k++)
                {
                    if (f[k] is null || f[k].Length != n)
                        throw new InvalidOperationException($"CPU cascade {c} field {FieldNames[k]} length mismatch.");
                }
                all[c] = f;
            }
            return all;
        }

        private static Dictionary<string, object?> BuildNanSection(float[][][]? fields, ref int total)
        {
            if (fields is null)
            {
                return new Dictionary<string, object?>
                {
                    ["evaluated"] = false,
                    ["total"] = 0,
                };
            }
            List<Dictionary<string, object?>> perCascade = [];
            int sectionTotal = 0;
            for (int c = 0; c < CascadeCount; c++)
            {
                Dictionary<string, object?> fieldCounts = [];
                int cascadeTotal = 0;
                for (int f = 0; f < FieldNames.Length; f++)
                {
                    int count = 0;
                    float[] values = fields[c][f];
                    for (int i = 0; i < values.Length; i++)
                        if (!float.IsFinite(values[i])) count++;
                    fieldCounts[FieldNames[f]] = count;
                    cascadeTotal += count;
                }
                sectionTotal += cascadeTotal;
                perCascade.Add(new Dictionary<string, object?>
                {
                    ["cascade"] = c,
                    ["total"] = cascadeTotal,
                    ["fields"] = fieldCounts,
                });
            }
            total += sectionTotal;
            return new Dictionary<string, object?>
            {
                ["evaluated"] = true,
                ["total"] = sectionTotal,
                ["perCascade"] = perCascade,
            };
        }

        // ------------------------------------------------------------------ output writers

        private static string BuildSummary(Options o, OceanSpectrumSetup setup, bool parityRequested,
            OceanSpectrumGpuResult? gpu, Dictionary<string, object?> determinism, int nanTotal,
            List<string> violations, Dictionary<string, object?>? parityAtTime,
            Dictionary<string, object?>? parityAtParity, bool pass, string statsPath)
        {
            string maxErrors = "n/a";
            if (parityRequested)
            {
                double[] max = new double[FieldNames.Length];
                for (int f = 0; f < FieldNames.Length; f++) max[f] = 0.0;
                AccumulateParityMax(parityAtTime, max);
                AccumulateParityMax(parityAtParity, max);
                string[] parts = new string[FieldNames.Length];
                for (int f = 0; f < FieldNames.Length; f++)
                    parts[f] = string.Format(CultureInfo.InvariantCulture, "{0}={1:G3}", FieldNames[f], max[f]);
                maxErrors = string.Join(" ", parts);
            }
            string timing = gpu is not null
                ? string.Format(CultureInfo.InvariantCulture, "{0:F3}ms batch={1:F3}ms", gpu.MeanMs, gpu.BatchMeanMs)
                : "n/a";
            string det = determinism.TryGetValue("passed", out object? detPass) && determinism.ContainsKey("evaluated") &&
                determinism["evaluated"] is true
                ? ((detPass is true) ? "pass" : "FAIL")
                : "n/a";
            string timeText = o.ParityTime.HasValue || o.Mode == "parity"
                ? string.Format(CultureInfo.InvariantCulture, "{0:F3}/{1:F3}",
                    o.Time, o.ParityTime ?? o.Time + 2.5f)
                : string.Format(CultureInfo.InvariantCulture, "{0:F3}", o.Time);
            return string.Format(CultureInfo.InvariantCulture,
                "ocean-spectrum: {0} mode={1} preset={2} res={3} model={4} time={5} gpu={6} det={7} nan={8} parity=[{9}] violations={10} out={11}",
                pass ? "PASS" : "FAIL", o.Mode, o.Preset, setup.Resolution, setup.Model,
                timeText, timing, det, nanTotal, maxErrors, violations.Count, statsPath);
        }

        private static void AccumulateParityMax(Dictionary<string, object?>? parity, double[] max)
        {
            if (parity is null) return;
            if (!parity.TryGetValue("maxAbs", out object? value) || value is not Dictionary<string, object?> table) return;
            for (int f = 0; f < FieldNames.Length; f++)
            {
                if (table.TryGetValue(FieldNames[f], out object? v) && v is double d && d > max[f])
                    max[f] = d;
            }
        }

        private static void WriteFloat32(string path, float[] values)
        {
            using FileStream stream = File.Create(path);
            using BinaryWriter writer = new(stream);
            for (int i = 0; i < values.Length; i++) writer.Write(values[i]);
        }

        private static void WritePreviewPng(string path, int n, Func<int, float> mapValue)
        {
            using SKBitmap bitmap = new(new SKImageInfo(n, n, SKColorType.Rgba8888, SKAlphaType.Opaque));
            int count = n * n;
            byte[] bytes = new byte[count * 4];
            for (int i = 0; i < count; i++)
            {
                float v = mapValue(i);
                if (!float.IsFinite(v)) v = 0f;
                v = Math.Clamp(v, 0f, 1f);
                byte b = (byte)Math.Clamp((int)(v * 255f + 0.5f), 0, 255);
                int j = i * 4;
                bytes[j] = b;
                bytes[j + 1] = b;
                bytes[j + 2] = b;
                bytes[j + 3] = 255;
            }
            Marshal.Copy(bytes, 0, bitmap.GetPixels(), bytes.Length);
            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
            using FileStream stream = File.Create(path);
            data.SaveTo(stream);
        }
    }
}
