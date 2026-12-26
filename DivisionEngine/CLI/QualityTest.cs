//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// `DivisionEngine.Editor.exe --cli qualitytest`
//
// Reusable image-quality and temporal-sequence metric harness for the upscaling
// program. Still mode compares one or more candidates against a native reference
// (optionally area-downsampled from a supersampled capture); sequence mode measures
// frame-to-frame change, a noise floor and camera-cut ghosting. It only reports
// numbers: the per-feature test commands own their pass/fail gates, so this command
// exits 0 whenever the inputs were valid and the outputs were written.
//
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Reusable image-quality and temporal-sequence metrics for upscaling comparisons.
    /// </summary>
    /// <remarks>
    /// Still mode follows the TaaTest definitions: 8-bit PNG samples divided by 255,
    /// luma = 0.299R + 0.587G + 0.114B, a reference edge mask from the raw gradient
    /// threshold 0.06 dilated 3x3, and RGB/luma mean absolute error. Sequence mode
    /// reuses the same luma convention for frame deltas, reference comparisons and cut
    /// ghosting. There is deliberately no single overall score and no automatic gate.
    /// </remarks>
    internal static class QualityTest
    {
        private const string SchemaName = "divisionengine.qualitytest.v1";
        private const int RoundDigits = 6;
        private const double DefaultChangedThreshold = 0.01;
        private const double DefaultRingingMargin = 0.01;
        private const double DefaultEdgeThreshold = 0.06;
        private const int DefaultCropCount = 4;
        private const int DefaultCropSize = 256;
        private const double GhostDenominatorFloor = 1e-6;

        private static readonly JsonSerializerOptions PrettyJsonOptions = new() { WriteIndented = true };
        private static readonly JsonSerializerOptions CompactJsonOptions = new() { WriteIndented = false };

        /// <summary>Runs the <c>--cli qualitytest</c> command.</summary>
        /// <param name="args">Full process arguments, starting with <c>--cli qualitytest</c>.</param>
        /// <returns>Always true: the command handled the invocation and set the process exit code.</returns>
        public static bool Run(string[] args)
        {
            try
            {
                Options options = ParseOptions(args);
                if (options.Help)
                {
                    Console.Write(CliCommandCatalog.BuildHelpText("qualitytest"));
                    DivisionCLI.SetExitCode(0);
                    return true;
                }

                ValidateMode(options);
                if (options.SeqDir is not null)
                    RunSequence(options);
                else
                    RunStill(options);

                DivisionCLI.SetExitCode(0);
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException
                or UnauthorizedAccessException or NotSupportedException)
            {
                // Exit 1 for invalid arguments, unreadable images and IO failures. The full
                // exception would come from the dispatcher; a one-line message is clearer.
                Console.Error.WriteLine($"qualitytest: {ex.Message}");
                DivisionCLI.SetExitCode(1);
                return true;
            }
        }

        // ---------------------------------------------------------------------------------
        // Arguments
        // ---------------------------------------------------------------------------------

        private sealed class CandidateArgument
        {
            /// <summary>Explicit label, or null when the label comes from the file stem.</summary>
            public string? Label { get; init; }

            /// <summary>Image path exactly as the caller passed it.</summary>
            public string Path { get; init; } = string.Empty;
        }

        private sealed class Candidate
        {
            public string Label { get; init; } = string.Empty;
            public string Path { get; init; } = string.Empty;
            public string FileStem { get; init; } = string.Empty;
        }

        private sealed class Options
        {
            public string? RefPath { get; set; }
            public List<CandidateArgument> CandidateArguments { get; } = [];
            public string? OutDir { get; set; }
            public double? RefDownsample { get; set; }
            public int? Crops { get; set; }
            public int? CropSize { get; set; }
            public int? CropStride { get; set; }
            public double ChangedThreshold { get; set; } = DefaultChangedThreshold;
            public double RingingMargin { get; set; } = DefaultRingingMargin;
            public double EdgeThreshold { get; set; } = DefaultEdgeThreshold;
            public string? SeqDir { get; set; }
            public string? RefSeqDir { get; set; }
            public string? NoiseSeqDir { get; set; }
            public int? CutFrame { get; set; }
            public bool Help { get; set; }

            /// <summary>Still-only flags seen, for rejecting a mixed still/sequence invocation.</summary>
            public List<string> StillFlags { get; } = [];

            /// <summary>Sequence-only flags seen, for rejecting a sequence flag without --seq.</summary>
            public List<string> SequenceFlags { get; } = [];
        }

        private static Options ParseOptions(string[] args)
        {
            Options options = new();
            int start = 0;
            if (args.Length >= 2 &&
                args[0].Equals("--cli", StringComparison.OrdinalIgnoreCase) &&
                args[1].Equals("qualitytest", StringComparison.OrdinalIgnoreCase))
            {
                start = 2;
            }

            for (int i = start; i < args.Length; i++)
            {
                string token = args[i];
                if (token is "--help" or "-h" or "-?")
                {
                    options.Help = true;
                    continue;
                }

                string name = token;
                string? inline = null;
                if (token.StartsWith("--", StringComparison.Ordinal))
                {
                    int equals = token.IndexOf('=');
                    if (equals > 2)
                    {
                        name = token[..equals];
                        inline = token[(equals + 1)..];
                    }
                }

                switch (name.ToLowerInvariant())
                {
                    case "--ref":
                        options.RefPath = RequirePath(name, TakeValue(args, ref i, name, inline));
                        options.StillFlags.Add(name);
                        break;
                    case "--cand":
                    case "--candidate":
                        options.CandidateArguments.Add(ParseCandidate(name, TakeValue(args, ref i, name, inline)));
                        options.StillFlags.Add(name);
                        break;
                    case "--out":
                        options.OutDir = RequirePath(name, TakeValue(args, ref i, name, inline));
                        break;
                    case "--ref-downsample":
                        options.RefDownsample = ParseDouble(name, TakeValue(args, ref i, name, inline));
                        options.StillFlags.Add(name);
                        break;
                    case "--crops":
                        options.Crops = ParseInt(name, TakeValue(args, ref i, name, inline));
                        options.StillFlags.Add(name);
                        break;
                    case "--crop-size":
                        options.CropSize = ParseInt(name, TakeValue(args, ref i, name, inline));
                        options.StillFlags.Add(name);
                        break;
                    case "--crop-stride":
                        options.CropStride = ParseInt(name, TakeValue(args, ref i, name, inline));
                        options.StillFlags.Add(name);
                        break;
                    case "--changed-threshold":
                        options.ChangedThreshold = ParseDouble(name, TakeValue(args, ref i, name, inline));
                        options.StillFlags.Add(name);
                        break;
                    case "--ringing-margin":
                        options.RingingMargin = ParseDouble(name, TakeValue(args, ref i, name, inline));
                        options.StillFlags.Add(name);
                        break;
                    case "--edge-threshold":
                        options.EdgeThreshold = ParseDouble(name, TakeValue(args, ref i, name, inline));
                        options.StillFlags.Add(name);
                        break;
                    case "--seq":
                        options.SeqDir = RequirePath(name, TakeValue(args, ref i, name, inline));
                        options.SequenceFlags.Add(name);
                        break;
                    case "--ref-seq":
                        options.RefSeqDir = RequirePath(name, TakeValue(args, ref i, name, inline));
                        options.SequenceFlags.Add(name);
                        break;
                    case "--noise-seq":
                        options.NoiseSeqDir = RequirePath(name, TakeValue(args, ref i, name, inline));
                        options.SequenceFlags.Add(name);
                        break;
                    case "--cut-frame":
                        options.CutFrame = ParseInt(name, TakeValue(args, ref i, name, inline));
                        options.SequenceFlags.Add(name);
                        break;
                    default:
                        throw new ArgumentException(
                            $"Unknown argument '{token}'. Run '--cli help qualitytest' for usage.");
                }
            }
            return options;
        }

        private static string TakeValue(string[] args, ref int index, string name, string? inline)
        {
            if (inline is not null) return inline;
            if (index + 1 >= args.Length)
                throw new ArgumentException($"Missing value for {name}.");
            index++;
            return args[index];
        }

        private static string RequirePath(string flag, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new ArgumentException($"{flag} expects a non-empty path.");
            return value;
        }

        private static CandidateArgument ParseCandidate(string flag, string text)
        {
            if (text.Length == 0)
                throw new ArgumentException($"{flag} expects <label>=<file.png> or <file.png>.");
            int equals = text.IndexOf('=');
            if (equals < 0) return new CandidateArgument { Label = null, Path = text };
            return new CandidateArgument { Label = text[..equals], Path = text[(equals + 1)..] };
        }

        private static double ParseDouble(string flag, string text)
        {
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
                double.IsNaN(value) || double.IsInfinity(value))
            {
                throw new ArgumentException($"{flag} expects a finite number; got '{text}'.");
            }
            return value;
        }

        private static int ParseInt(string flag, string text)
        {
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                throw new ArgumentException($"{flag} expects an integer; got '{text}'.");
            return value;
        }

        private static void ValidateMode(Options options)
        {
            if (options.SeqDir is not null)
            {
                if (options.StillFlags.Count > 0)
                {
                    throw new ArgumentException(
                        $"Cannot mix sequence mode (--seq) with still-image options ({string.Join(", ", options.StillFlags)}).");
                }
                return;
            }

            if (options.SequenceFlags.Count > 0)
            {
                throw new ArgumentException(
                    $"Sequence options require --seq ({string.Join(", ", options.SequenceFlags)}).");
            }

            if (options.RefPath is null)
            {
                throw new ArgumentException(
                    "qualitytest requires either --ref <ref.png> with --cand <label>=<file.png>, or --seq <dir>. " +
                    "Run '--cli help qualitytest' for usage.");
            }
            if (options.CandidateArguments.Count == 0)
                throw new ArgumentException("qualitytest --ref requires at least one --cand <label>=<file.png>.");

            if (options.RefDownsample is double factor && factor < 1.0)
            {
                throw new ArgumentException(
                    $"--ref-downsample must be at least 1: the reference is area-downsampled to the candidate size; got {Num(factor)}.");
            }
            if (options.ChangedThreshold is < 0.0 or > 1.0)
                throw new ArgumentException($"--changed-threshold must be in [0, 1]; got {Num(options.ChangedThreshold)}.");
            if (options.RingingMargin is < 0.0 or > 1.0)
                throw new ArgumentException($"--ringing-margin must be in [0, 1]; got {Num(options.RingingMargin)}.");
            if (options.EdgeThreshold is < 0.0 or > 1.0)
                throw new ArgumentException($"--edge-threshold must be in [0, 1]; got {Num(options.EdgeThreshold)}.");
            if (options.Crops is int crops && crops < 0)
                throw new ArgumentException($"--crops must be zero or positive; got {crops}.");
            if (options.CropSize is int cropSize && cropSize < 1)
                throw new ArgumentException($"--crop-size must be positive; got {cropSize}.");
            if (options.CropStride is int cropStride && cropStride < 1)
                throw new ArgumentException($"--crop-stride must be positive; got {cropStride}.");
        }

        private static List<Candidate> ResolveCandidates(Options options)
        {
            List<Candidate> candidates = [];
            Dictionary<string, string> labels = new(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> stems = new(StringComparer.OrdinalIgnoreCase);

            foreach (CandidateArgument argument in options.CandidateArguments)
            {
                string path = argument.Path;
                string label;
                if (argument.Label is null)
                {
                    label = Path.GetFileNameWithoutExtension(path);
                    if (label.Length == 0)
                    {
                        throw new ArgumentException(
                            $"Cannot derive a candidate label from path '{path}'; use <label>=<file.png>.");
                    }
                }
                else
                {
                    label = argument.Label;
                    if (label.Length == 0)
                        throw new ArgumentException("Candidate label is empty; use <label>=<file.png>.");
                }
                if (path.Length == 0)
                    throw new ArgumentException($"Candidate '{label}' has an empty file path; use <label>=<file.png>.");

                if (labels.ContainsKey(label))
                {
                    throw new ArgumentException(
                        $"Duplicate candidate label '{label}'; labels must be unique (compared case-insensitively).");
                }
                labels.Add(label, label);

                string stem = SanitiseLabel(label);
                if (stems.TryGetValue(stem, out string? previousStemLabel))
                {
                    throw new ArgumentException(
                        $"Candidate labels '{previousStemLabel}' and '{label}' both sanitise to '{stem}' for filenames; " +
                        "labels must be unique after sanitisation.");
                }
                stems.Add(stem, label);

                candidates.Add(new Candidate { Label = label, Path = path, FileStem = stem });
            }
            return candidates;
        }

        private static string SanitiseLabel(string label)
        {
            char[] chars = label.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                char c = chars[i];
                if (!(char.IsLetterOrDigit(c) || c == '-' || c == '_')) chars[i] = '_';
            }
            return new string(chars);
        }

        /// <summary>
        /// Rejects labels whose crop file names would overwrite the reference/sheet crop files or
        /// another candidate's crop files. Only needed when crops are actually being written.
        /// </summary>
        private static void ValidateCropFileNames(List<Candidate> candidates)
        {
            HashSet<string> stems = new(StringComparer.OrdinalIgnoreCase) { "ref", "sheet" };
            foreach (Candidate candidate in candidates)
            {
                if (!stems.Add(candidate.FileStem))
                {
                    throw new ArgumentException(
                        $"Candidate label '{candidate.Label}' collides with the crop filename stem '{candidate.FileStem}' " +
                        "(already used by the reference, the sheet or another candidate); rename the label.");
                }
                if (!stems.Add(candidate.FileStem + "_diff"))
                {
                    throw new ArgumentException(
                        $"Candidate label '{candidate.Label}' collides with the crop filename stem '{candidate.FileStem}_diff' " +
                        "used by another candidate; rename the label.");
                }
            }
        }

        // ---------------------------------------------------------------------------------
        // Still mode
        // ---------------------------------------------------------------------------------

        private sealed class CropTile
        {
            public int Index { get; init; }
            public int X { get; init; }
            public int Y { get; init; }
            public int Size { get; init; }
            public int EdgePixels { get; init; }
        }

        private static void RunStill(Options options)
        {
            List<Candidate> candidates = ResolveCandidates(options);
            string? outputDirectory = options.OutDir;
            bool writeOut = outputDirectory is not null;
            int requestedCrops = writeOut ? options.Crops ?? DefaultCropCount : 0;
            if (requestedCrops > 0) ValidateCropFileNames(candidates);

            string referencePath = options.RefPath!;
            Image referenceSource = LoadImage(referencePath);
            int referenceWidth = referenceSource.Width;
            int referenceHeight = referenceSource.Height;

            Image firstCandidate = LoadImage(candidates[0].Path);
            int width = firstCandidate.Width;
            int height = firstCandidate.Height;

            double? refDownsample = options.RefDownsample;
            Image reference;
            if (refDownsample is double factor)
            {
                int expectedWidth = (int)Math.Round(referenceWidth / factor, MidpointRounding.AwayFromZero);
                int expectedHeight = (int)Math.Round(referenceHeight / factor, MidpointRounding.AwayFromZero);
                if (expectedWidth != width || expectedHeight != height)
                {
                    throw new ArgumentException(
                        $"--ref-downsample {Num(factor)} maps reference {referenceWidth}x{referenceHeight} to " +
                        $"{expectedWidth}x{expectedHeight}, but the candidates are {width}x{height}.");
                }
                if (referenceWidth == width && referenceHeight == height)
                {
                    reference = referenceSource;
                }
                else if (referenceWidth >= width && referenceHeight >= height)
                {
                    reference = AreaDownsample(referenceSource, width, height);
                }
                else
                {
                    throw new ArgumentException(
                        "--ref-downsample area-averages a larger reference to the candidate size; " +
                        $"the reference is {referenceWidth}x{referenceHeight} and the candidates are {width}x{height}.");
                }
            }
            else
            {
                if (referenceWidth != width || referenceHeight != height)
                {
                    throw new ArgumentException(
                        $"Reference '{referencePath}' is {referenceWidth}x{referenceHeight}, but candidate " +
                        $"'{candidates[0].Label}' is {width}x{height}. All candidates must share one size; pass " +
                        "--ref-downsample <factor> to area-downsample a larger reference first.");
                }
                reference = referenceSource;
            }
            // Let the full-size source go once the downsampled reference owns the pixels.
            referenceSource = reference;

            bool[] edgeMask = BuildEdgeMask(reference.Luma, width, height, (float)options.EdgeThreshold);
            int edgePixels = 0;
            for (int i = 0; i < edgeMask.Length; i++)
                if (edgeMask[i]) edgePixels++;

            List<CropTile> tiles = [];
            int cropSize = 0;
            int cropStride = 0;
            string? cropDirectory = null;
            string? outDir = outputDirectory;
            byte[][]? sheets = null;
            int sheetWidth = 0;

            if (writeOut)
            {
                try
                {
                    Directory.CreateDirectory(outDir!);
                    SaveMaskPng(Path.Combine(outDir!, "edges.png"), edgeMask, width, height);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    throw new IOException($"Could not prepare --out directory '{outDir}': {ex.Message}", ex);
                }
            }

            if (writeOut && requestedCrops > 0)
            {
                cropSize = Math.Min(options.CropSize ?? DefaultCropSize, Math.Min(width, height));
                cropStride = options.CropStride ?? Math.Max(1, cropSize / 2);
                if (cropSize < 1) cropSize = 1;
                tiles = SelectCrops(edgeMask, width, height, cropSize, cropStride, requestedCrops);
                if (tiles.Count > 0)
                {
                    cropDirectory = Path.Combine(outDir!, "crops");
                    try
                    {
                        Directory.CreateDirectory(cropDirectory);
                        foreach (CropTile tile in tiles)
                        {
                            SaveRegionPng(
                                Path.Combine(cropDirectory, $"crop_{CropNumber(tile.Index)}_ref.png"),
                                reference, tile.X, tile.Y, tile.Size);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        throw new IOException($"Could not prepare crop output under '{cropDirectory}': {ex.Message}", ex);
                    }
                    sheetWidth = cropSize * (1 + candidates.Count);
                    sheets = new byte[tiles.Count][];
                    for (int t = 0; t < tiles.Count; t++)
                    {
                        sheets[t] = new byte[sheetWidth * cropSize * 4];
                        FillSheetColumn(sheets[t], sheetWidth, reference, tiles[t].X, tiles[t].Y, tiles[t].Size, 0);
                    }
                }
            }

            List<Dictionary<string, object?>> candidateRows = new(candidates.Count);
            for (int index = 0; index < candidates.Count; index++)
            {
                Candidate candidate = candidates[index];
                Image image = index == 0 ? firstCandidate : LoadImage(candidate.Path);
                if (image.Width != width || image.Height != height)
                {
                    throw new ArgumentException(
                        $"Candidate '{candidate.Label}' ('{candidate.Path}') is {image.Width}x{image.Height}, but " +
                        $"'{candidates[0].Label}' is {width}x{height}; all candidates must have the same size.");
                }

                Dictionary<string, object?> metrics = ComputeStillMetrics(
                    reference, edgeMask, edgePixels, image, options.ChangedThreshold, options.RingingMargin);
                Dictionary<string, object?> row = new(metrics.Count + 2)
                {
                    ["label"] = candidate.Label,
                    ["path"] = candidate.Path,
                };
                foreach (KeyValuePair<string, object?> pair in metrics) row[pair.Key] = pair.Value;
                candidateRows.Add(row);

                if (!writeOut) continue;

                SaveDiffPng(Path.Combine(outDir!, $"diff-{candidate.FileStem}.png"), reference, image);
                if (tiles.Count == 0) continue;
                for (int t = 0; t < tiles.Count; t++)
                {
                    CropTile tile = tiles[t];
                    string number = CropNumber(tile.Index);
                    SaveRegionPng(
                        Path.Combine(cropDirectory!, $"crop_{number}_{candidate.FileStem}.png"),
                        image, tile.X, tile.Y, tile.Size);
                    SaveRegionDiffPng(
                        Path.Combine(cropDirectory!, $"crop_{number}_{candidate.FileStem}_diff.png"),
                        reference, image, tile.X, tile.Y, tile.Size);
                    FillSheetColumn(sheets![t], sheetWidth, image, tile.X, tile.Y, tile.Size, index + 1);
                }
            }

            if (writeOut && sheets is not null)
            {
                for (int t = 0; t < tiles.Count; t++)
                {
                    WritePng(
                        Path.Combine(cropDirectory!, $"crop_{CropNumber(tiles[t].Index)}_sheet.png"),
                        sheetWidth, tiles[t].Size, sheets[t]);
                }
            }

            List<string> columnNames = new() { "ref" };
            foreach (Candidate candidate in candidates) columnNames.Add(candidate.Label);

            List<Dictionary<string, object?>> cropRows = [];
            foreach (CropTile tile in tiles)
            {
                cropRows.Add(new Dictionary<string, object?>
                {
                    ["index"] = tile.Index,
                    ["x"] = tile.X,
                    ["y"] = tile.Y,
                    ["size"] = tile.Size,
                    ["edgePixels"] = tile.EdgePixels,
                    ["columns"] = columnNames,
                });
            }

            Dictionary<string, object?> root = new()
            {
                ["schema"] = SchemaName,
                ["command"] = "qualitytest",
                ["generatedUtc"] = GeneratedUtc(),
                ["mode"] = "still",
                ["width"] = width,
                ["height"] = height,
                ["reference"] = referencePath,
                ["referenceWidth"] = referenceWidth,
                ["referenceHeight"] = referenceHeight,
                ["refDownsample"] = RoundOrNull(refDownsample),
                ["thresholds"] = new Dictionary<string, object?>
                {
                    ["edgeThreshold"] = Round(options.EdgeThreshold),
                    ["changedThreshold"] = Round(options.ChangedThreshold),
                    ["ringingMargin"] = Round(options.RingingMargin),
                },
                ["definitions"] = StillDefinitions(),
                ["crops"] = cropRows,
                ["candidates"] = candidateRows,
            };

            if (writeOut)
            {
                File.WriteAllText(
                    Path.Combine(outDir!, "metrics.json"),
                    JsonSerializer.Serialize(root, PrettyJsonOptions));
            }

            Console.WriteLine(
                $"qualitytest: still mode, {width}x{height}, reference={referencePath}" +
                (refDownsample.HasValue ? $" (--ref-downsample {Num(refDownsample.Value)})" : "") +
                $", candidates={candidates.Count}, crops={tiles.Count}" +
                (writeOut ? $", out={outDir}" : ", no files written (no --out)"));
            if (tiles.Count > 0)
            {
                Console.WriteLine(FormattableString.Invariant(
                    $"  crops: {tiles.Count} tile(s), size {cropSize}, stride {cropStride}, sheet columns = {string.Join(", ", columnNames)}"));
            }

            List<string[]> tableRows = [];
            foreach (Dictionary<string, object?> row in candidateRows)
            {
                tableRows.Add(
                [
                    Text(row, "label", ""),
                    Text(row, "overallMae", "F6"),
                    Text(row, "overallLumaMae", "F6"),
                    Text(row, "edgeMae", "F6"),
                    Text(row, "edgeRgbMae", "F6"),
                    Text(row, "changedFraction", "F6"),
                    Text(row, "changedMae", "F6"),
                    Text(row, "signedLumaBias", "F6"),
                    Text(row, "laplacianRatio", "F4"),
                    Text(row, "edgeLaplacianRatio", "F4"),
                    Text(row, "ringingPixels", "0"),
                    Text(row, "ringingMeanOvershoot", "F6"),
                    Text(row, "p95LumaAbsDiff", "F6"),
                    Text(row, "psnr", "F2"),
                ]);
            }
            PrintTable(
                ["label", "overallMae", "lumaMae", "edgeMae", "edgeRgbMae", "changedFrac", "changedMae",
                 "bias", "lapRatio", "edgeLapRatio", "ringPx", "ringMean", "p95Luma", "psnr"],
                tableRows);

            Console.WriteLine("QUALITY_JSON " + JsonSerializer.Serialize(root, CompactJsonOptions));
        }

        private static Dictionary<string, object?> ComputeStillMetrics(
            Image reference, bool[] edgeMask, int edgePixels, Image candidate,
            double changedThreshold, double ringingMargin)
        {
            int width = reference.Width;
            int height = reference.Height;
            int pixels = width * height;
            float[] refRgb = reference.Rgb;
            float[] candRgb = candidate.Rgb;
            float[] refLuma = reference.Luma;
            float[] candLuma = candidate.Luma;

            double rgbAbsSum = 0.0;
            double lumaAbsSum = 0.0;
            double squaredSum = 0.0;
            double signedLumaSum = 0.0;
            double maxChannelDiff = 0.0;
            double edgeLumaAbsSum = 0.0;
            double edgeRgbAbsSum = 0.0;
            double changedLumaAbsSum = 0.0;
            long changedPixels = 0;
            long changedEdgePixels = 0;
            double[] lumaAbsDiffs = new double[pixels];

            for (int i = 0; i < pixels; i++)
            {
                int c = i * 3;
                double dr = (double)candRgb[c] - refRgb[c];
                double dg = (double)candRgb[c + 1] - refRgb[c + 1];
                double db = (double)candRgb[c + 2] - refRgb[c + 2];
                double ar = Math.Abs(dr);
                double ag = Math.Abs(dg);
                double ab = Math.Abs(db);
                double rgbAbs = ar + ag + ab;
                rgbAbsSum += rgbAbs;
                squaredSum += dr * dr + dg * dg + db * db;
                if (ar > maxChannelDiff) maxChannelDiff = ar;
                if (ag > maxChannelDiff) maxChannelDiff = ag;
                if (ab > maxChannelDiff) maxChannelDiff = ab;

                double deltaLuma = (double)candLuma[i] - refLuma[i];
                double absLuma = Math.Abs(deltaLuma);
                lumaAbsSum += absLuma;
                signedLumaSum += deltaLuma;
                lumaAbsDiffs[i] = absLuma;

                if (absLuma > changedThreshold)
                {
                    changedPixels++;
                    changedLumaAbsSum += absLuma;
                    if (edgeMask[i]) changedEdgePixels++;
                }

                if (edgeMask[i])
                {
                    edgeLumaAbsSum += absLuma;
                    edgeRgbAbsSum += rgbAbs;
                }
            }

            double overallMae = rgbAbsSum / (3.0 * pixels);
            double overallLumaMae = lumaAbsSum / pixels;
            double edgeFraction = edgePixels / (double)pixels;
            double edgeMae = edgePixels > 0 ? edgeLumaAbsSum / edgePixels : 0.0;
            double edgeRgbMae = edgePixels > 0 ? edgeRgbAbsSum / (3.0 * edgePixels) : 0.0;
            double changedFraction = changedPixels / (double)pixels;
            double changedMae = changedPixels > 0 ? changedLumaAbsSum / changedPixels : 0.0;
            double signedLumaBias = signedLumaSum / pixels;
            double p95LumaAbsDiff = Percentile95(lumaAbsDiffs);

            (double referenceLaplacian, double referenceEdgeLaplacian) =
                LaplacianRms(refLuma, width, height, edgeMask);
            (double candidateLaplacian, double candidateEdgeLaplacian) =
                LaplacianRms(candLuma, width, height, edgeMask);
            double laplacianRatio = referenceLaplacian > 0.0 ? candidateLaplacian / referenceLaplacian : 0.0;
            double edgeLaplacianRatio = referenceEdgeLaplacian > 0.0 ? candidateEdgeLaplacian / referenceEdgeLaplacian : 0.0;

            (long ringingPixels, double ringingMeanOvershoot, double ringingMaxOvershoot) =
                RingingStats(reference, edgeMask, candidate, ringingMargin);
            double ringingFraction = edgePixels > 0 ? ringingPixels / (double)edgePixels : 0.0;

            double mse = squaredSum / (3.0 * pixels);
            double? psnr = null;
            if (mse > 0.0)
            {
                double value = 10.0 * Math.Log10(1.0 / mse);
                if (double.IsFinite(value)) psnr = Round(value);
            }

            return new Dictionary<string, object?>
            {
                ["overallMae"] = Round(overallMae),
                ["overallLumaMae"] = Round(overallLumaMae),
                ["edgePixels"] = edgePixels,
                ["edgeFraction"] = Round(edgeFraction),
                ["edgeMae"] = Round(edgeMae),
                ["edgeRgbMae"] = Round(edgeRgbMae),
                ["changedPixels"] = changedPixels,
                ["changedFraction"] = Round(changedFraction),
                ["changedMae"] = Round(changedMae),
                ["changedEdgePixels"] = changedEdgePixels,
                ["signedLumaBias"] = Round(signedLumaBias),
                ["maxChannelDiff"] = Round(maxChannelDiff),
                ["p95LumaAbsDiff"] = Round(p95LumaAbsDiff),
                ["reference"] = new Dictionary<string, object?>
                {
                    ["laplacianRms"] = Round(referenceLaplacian),
                    ["edgeLaplacianRms"] = Round(referenceEdgeLaplacian),
                },
                ["candidate"] = new Dictionary<string, object?>
                {
                    ["laplacianRms"] = Round(candidateLaplacian),
                    ["edgeLaplacianRms"] = Round(candidateEdgeLaplacian),
                },
                ["laplacianRatio"] = Round(laplacianRatio),
                ["edgeLaplacianRatio"] = Round(edgeLaplacianRatio),
                ["ringingPixels"] = ringingPixels,
                ["ringingFraction"] = Round(ringingFraction),
                ["ringingMeanOvershoot"] = Round(ringingMeanOvershoot),
                ["ringingMaxOvershoot"] = Round(ringingMaxOvershoot),
                ["psnr"] = psnr,
            };
        }

        /// <summary>Selects up to <paramref name="maxCount"/> non-overlapping crops by edge density.</summary>
        private static List<CropTile> SelectCrops(
            bool[] edgeMask, int width, int height, int size, int stride, int maxCount)
        {
            // Summed-area table of the mask so every candidate window is scored in O(1), even
            // for small --crop-stride values that put thousands of windows on the grid.
            int tableWidth = width + 1;
            int[] integral = new int[tableWidth * (height + 1)];
            for (int y = 0; y < height; y++)
            {
                int rowSum = 0;
                int sourceRow = y * width;
                int currentRow = (y + 1) * tableWidth;
                int previousRow = y * tableWidth;
                for (int x = 0; x < width; x++)
                {
                    if (edgeMask[sourceRow + x]) rowSum++;
                    integral[currentRow + x + 1] = integral[previousRow + x + 1] + rowSum;
                }
            }

            List<int> xs = BuildCropPositions(width, size, stride);
            List<int> ys = BuildCropPositions(height, size, stride);
            List<(int X, int Y, int Score)> windows = new(xs.Count * ys.Count);
            foreach (int y in ys)
            {
                foreach (int x in xs)
                {
                    int score =
                        integral[(y + size) * tableWidth + x + size]
                        - integral[y * tableWidth + x + size]
                        - integral[(y + size) * tableWidth + x]
                        + integral[y * tableWidth + x];
                    windows.Add((x, y, score));
                }
            }

            windows.Sort(static (a, b) =>
            {
                int byScore = b.Score.CompareTo(a.Score);
                if (byScore != 0) return byScore;
                int byY = a.Y.CompareTo(b.Y);
                return byY != 0 ? byY : a.X.CompareTo(b.X);
            });

            List<CropTile> selected = [];
            foreach ((int x, int y, int score) in windows)
            {
                if (selected.Count >= maxCount) break;
                bool overlaps = false;
                foreach (CropTile chosen in selected)
                {
                    if (x < chosen.X + chosen.Size && chosen.X < x + size &&
                        y < chosen.Y + chosen.Size && chosen.Y < y + size)
                    {
                        overlaps = true;
                        break;
                    }
                }
                if (overlaps) continue;
                selected.Add(new CropTile
                {
                    Index = selected.Count + 1,
                    X = x,
                    Y = y,
                    Size = size,
                    EdgePixels = score,
                });
            }
            return selected;
        }

        /// <summary>Stride-grid positions plus the flush-right/bottom position, ascending and unique.</summary>
        private static List<int> BuildCropPositions(int extent, int size, int stride)
        {
            List<int> positions = [];
            int last = extent - size;
            for (int position = 0; position <= last;)
            {
                positions.Add(position);
                long next = (long)position + stride;
                if (next > last) break;
                position = (int)next;
            }
            if (positions.Count == 0 || positions[^1] != last) positions.Add(last);
            return positions;
        }

        private static string CropNumber(int index) => index.ToString("D2", CultureInfo.InvariantCulture);

        // ---------------------------------------------------------------------------------
        // Sequence mode
        // ---------------------------------------------------------------------------------

        private static void RunSequence(Options options)
        {
            string sequenceDirectory = options.SeqDir!;
            List<string> candidateFrames = DiscoverFrames(sequenceDirectory, "--seq");
            int frameCount = candidateFrames.Count;
            if (frameCount < 2)
            {
                throw new ArgumentException(
                    $"--seq '{sequenceDirectory}' must contain at least 2 *.png frames; found {frameCount}.");
            }

            List<string>? referenceFrames = null;
            bool matchReferenceByName = false;
            if (options.RefSeqDir is not null)
            {
                referenceFrames = DiscoverFrames(options.RefSeqDir, "--ref-seq");
                if (referenceFrames.Count != frameCount)
                {
                    throw new ArgumentException(
                        $"--ref-seq '{options.RefSeqDir}' has {referenceFrames.Count} frames but --seq " +
                        $"'{sequenceDirectory}' has {frameCount}; frame counts must match.");
                }

                HashSet<string> candidateNames = new(StringComparer.OrdinalIgnoreCase);
                foreach (string frame in candidateFrames) candidateNames.Add(Path.GetFileName(frame));
                matchReferenceByName = true;
                foreach (string frame in referenceFrames)
                {
                    if (!candidateNames.Contains(Path.GetFileName(frame)))
                    {
                        matchReferenceByName = false;
                        break;
                    }
                }
                if (!matchReferenceByName)
                {
                    Console.WriteLine(
                        "qualitytest: --ref-seq file names differ from --seq; matching reference frames by sorted index.");
                }
            }

            if (options.CutFrame is int cutFrame && (cutFrame < 2 || cutFrame > frameCount))
            {
                throw new ArgumentException(
                    $"--cut-frame must be between 2 and {frameCount} for a {frameCount}-frame sequence (1-based); got {cutFrame}.");
            }

            Image previousCandidate = LoadImage(candidateFrames[0]);
            int width = previousCandidate.Width;
            int height = previousCandidate.Height;

            Dictionary<string, object?>? noiseFloor = null;
            double? noiseFloorMedian = null;
            if (options.NoiseSeqDir is not null)
            {
                (double median, double p95) = ComputeNoiseFloor(options.NoiseSeqDir, width, height);
                noiseFloorMedian = median;
                noiseFloor = new Dictionary<string, object?>
                {
                    ["source"] = options.NoiseSeqDir,
                    ["medianFrameDelta"] = Round(median),
                    ["p95FrameDelta"] = Round(p95),
                };
            }

            Dictionary<string, string> referenceByName = new(StringComparer.OrdinalIgnoreCase);
            if (referenceFrames is not null)
                foreach (string frame in referenceFrames) referenceByName[Path.GetFileName(frame)] = frame;

            List<Dictionary<string, object?>> frameRows = new(frameCount);
            List<double> candidateDeltas = new();
            List<double> referenceDeltas = new();
            List<double> maes = new();
            List<double> edgeMaes = new();
            List<double> ghostFractions = new();
            Image? previousReference = null;
            Dictionary<string, object?>? cutBlock = null;
            double? cutGhostFraction = null;
            bool cutHasReference = false;

            for (int index = 0; index < frameCount; index++)
            {
                int frameNumber = index + 1;
                Image candidate = index == 0 ? previousCandidate : LoadImage(candidateFrames[index]);
                if (candidate.Width != width || candidate.Height != height)
                {
                    throw new ArgumentException(
                        $"--seq frame '{Path.GetFileName(candidateFrames[index])}' is {candidate.Width}x{candidate.Height}, " +
                        $"but '{Path.GetFileName(candidateFrames[0])}' is {width}x{height}; all frames must share one size.");
                }

                Image? reference = null;
                string? referenceFile = null;
                if (referenceFrames is not null)
                {
                    string referenceFrame = matchReferenceByName
                        ? referenceByName[Path.GetFileName(candidateFrames[index])]
                        : referenceFrames[index];
                    reference = LoadImage(referenceFrame);
                    referenceFile = Path.GetFileName(referenceFrame);
                    if (reference.Width != width || reference.Height != height)
                    {
                        throw new ArgumentException(
                            $"--ref-seq frame '{referenceFile}' is {reference.Width}x{reference.Height}, expected " +
                            $"{width}x{height} to match --seq.");
                    }
                }

                double? frameDelta = null;
                if (index > 0)
                {
                    frameDelta = MeanAbsRgb(previousCandidate, candidate);
                    candidateDeltas.Add(frameDelta.Value);
                }
                double? deltaOverNoise = null;
                if (frameDelta.HasValue && noiseFloorMedian is double floor && floor > 0.0)
                    deltaOverNoise = frameDelta.Value / floor;

                Dictionary<string, object?> row = new()
                {
                    ["frame"] = frameNumber,
                    ["file"] = Path.GetFileName(candidateFrames[index]),
                    ["frameDelta"] = RoundOrNull(frameDelta),
                    ["deltaOverNoise"] = RoundOrNull(deltaOverNoise),
                };

                if (reference is not null)
                {
                    double mae = MeanAbsRgb(candidate, reference);
                    double lumaMae = MeanAbsLuma(candidate, reference);
                    bool[] sequenceEdgeMask = BuildEdgeMask(reference.Luma, width, height, (float)DefaultEdgeThreshold);
                    (int sequenceEdgePixels, double edgeLumaAbsSum) =
                        EdgeLumaDiff(candidate.Luma, reference.Luma, sequenceEdgeMask);
                    double edgeMae = sequenceEdgePixels > 0 ? edgeLumaAbsSum / sequenceEdgePixels : 0.0;
                    double changedFraction = ChangedFraction(candidate.Luma, reference.Luma, DefaultChangedThreshold);

                    double? ghostFraction = null;
                    double? staleDifference = null;
                    if (index > 0)
                    {
                        double stale = MeanAbsRgb(previousCandidate, reference);
                        staleDifference = stale;
                        if (stale > GhostDenominatorFloor) ghostFraction = mae / stale;
                        if (previousReference is not null)
                            referenceDeltas.Add(MeanAbsRgb(previousReference, reference));
                    }

                    if (ghostFraction.HasValue) ghostFractions.Add(ghostFraction.Value);
                    maes.Add(mae);
                    edgeMaes.Add(edgeMae);

                    row["refFile"] = referenceFile;
                    row["mae"] = Round(mae);
                    row["lumaMae"] = Round(lumaMae);
                    row["edgeMae"] = Round(edgeMae);
                    row["changedFraction"] = Round(changedFraction);
                    row["ghostFraction"] = RoundOrNull(ghostFraction);

                    if (options.CutFrame == frameNumber)
                    {
                        cutHasReference = true;
                        cutGhostFraction = ghostFraction;
                        cutBlock = new Dictionary<string, object?>
                        {
                            ["frame"] = frameNumber,
                            ["staleDifference"] = Round(staleDifference!.Value),
                            ["ghostError"] = Round(mae),
                            ["ghostFraction"] = RoundOrNull(ghostFraction),
                        };
                    }
                }
                else if (options.CutFrame == frameNumber)
                {
                    cutBlock = new Dictionary<string, object?>
                    {
                        ["frame"] = frameNumber,
                        ["cutFrameDelta"] = Round(frameDelta!.Value),
                    };
                }

                frameRows.Add(row);
                previousCandidate = candidate;
                if (reference is not null) previousReference = reference;
            }

            double[] sortedDeltas = candidateDeltas.ToArray();
            Array.Sort(sortedDeltas);
            double medianFrameDelta = MedianSorted(sortedDeltas);
            double p95FrameDelta = sortedDeltas[P95Index(sortedDeltas.Length)];
            double maxFrameDelta = sortedDeltas[^1];

            Dictionary<string, object?> summary = new()
            {
                ["frameCount"] = frameCount,
                ["width"] = width,
                ["height"] = height,
                ["medianFrameDelta"] = Round(medianFrameDelta),
                ["p95FrameDelta"] = Round(p95FrameDelta),
                ["maxFrameDelta"] = Round(maxFrameDelta),
                ["cutFrame"] = options.CutFrame,
            };

            string? refMatch = null;
            if (referenceFrames is not null)
            {
                refMatch = matchReferenceByName ? "filename" : "index";
                double meanMae = Mean(maes);
                double meanEdgeMae = Mean(edgeMaes);
                double[] sortedEdgeMaes = edgeMaes.ToArray();
                Array.Sort(sortedEdgeMaes);
                double medianEdgeMae = MedianSorted(sortedEdgeMaes);
                double meanFrameDeltaRef = Mean(referenceDeltas);
                double? meanGhostFraction = ghostFractions.Count > 0 ? Mean(ghostFractions) : null;

                summary["meanMae"] = Round(meanMae);
                summary["meanEdgeMae"] = Round(meanEdgeMae);
                summary["medianEdgeMae"] = Round(medianEdgeMae);
                summary["meanFrameDeltaRef"] = Round(meanFrameDeltaRef);
                summary["meanGhostFraction"] = RoundOrNull(meanGhostFraction);
                if (cutHasReference) summary["cutGhostFraction"] = RoundOrNull(cutGhostFraction);
            }

            Dictionary<string, object?> root = new()
            {
                ["schema"] = SchemaName,
                ["command"] = "qualitytest",
                ["generatedUtc"] = GeneratedUtc(),
                ["mode"] = "sequence",
                ["width"] = width,
                ["height"] = height,
                ["frameCount"] = frameCount,
                ["seq"] = sequenceDirectory,
                ["refSeq"] = options.RefSeqDir,
                ["noiseSeq"] = options.NoiseSeqDir,
                ["cutFrame"] = options.CutFrame,
                ["refMatch"] = refMatch,
                ["noiseFloor"] = noiseFloor,
                ["summary"] = summary,
                ["cut"] = cutBlock,
                ["framesDetail"] = frameRows,
                ["thresholds"] = new Dictionary<string, object?>
                {
                    ["edgeThreshold"] = Round(DefaultEdgeThreshold),
                    ["changedThreshold"] = Round(DefaultChangedThreshold),
                },
                ["definitions"] = SequenceDefinitions(),
            };

            string? outDir = options.OutDir;
            if (outDir is not null)
            {
                try
                {
                    Directory.CreateDirectory(outDir);
                    File.WriteAllText(
                        Path.Combine(outDir, "metrics.json"),
                        JsonSerializer.Serialize(root, PrettyJsonOptions));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    throw new IOException($"Could not write --out directory '{outDir}': {ex.Message}", ex);
                }
            }

            string refSeqText = options.RefSeqDir ?? "(none)";
            string noiseSeqText = options.NoiseSeqDir ?? "(none)";
            string cutText = options.CutFrame.HasValue
                ? options.CutFrame.Value.ToString(CultureInfo.InvariantCulture)
                : "none";
            Console.WriteLine(
                $"qualitytest: sequence mode, {frameCount} frames {width}x{height}, seq={sequenceDirectory}, " +
                $"refSeq={refSeqText}, noiseSeq={noiseSeqText}, cutFrame={cutText}" +
                (outDir is not null ? $", out={outDir}" : ", no files written (no --out)"));
            if (refMatch is not null) Console.WriteLine($"  ref frames matched by {refMatch}");
            if (noiseFloor is not null) Console.WriteLine("  noiseFloor: " + Pairs(noiseFloor, "F6"));

            List<string> headers = ["frame", "file", "frameDelta", "overNoise"];
            if (referenceFrames is not null) headers.AddRange(["mae", "lumaMae", "edgeMae", "changedFrac", "ghostFrac"]);
            List<string[]> tableRows = [];
            foreach (Dictionary<string, object?> row in frameRows)
            {
                List<string> cells =
                [
                    Text(row, "frame", "0"),
                    Text(row, "file", ""),
                    Text(row, "frameDelta", "F6"),
                    Text(row, "deltaOverNoise", "F6"),
                ];
                if (referenceFrames is not null)
                {
                    cells.Add(Text(row, "mae", "F6"));
                    cells.Add(Text(row, "lumaMae", "F6"));
                    cells.Add(Text(row, "edgeMae", "F6"));
                    cells.Add(Text(row, "changedFraction", "F6"));
                    cells.Add(Text(row, "ghostFraction", "F6"));
                }
                tableRows.Add(cells.ToArray());
            }
            PrintTable(headers, tableRows);

            Console.WriteLine("summary: " + Pairs(summary, "F6"));
            if (cutBlock is not null) Console.WriteLine("cut: " + Pairs(cutBlock, "F6"));

            Console.WriteLine("QUALITY_JSON " + JsonSerializer.Serialize(root, CompactJsonOptions));
        }

        private static List<string> DiscoverFrames(string directory, string flag)
        {
            if (!Directory.Exists(directory))
                throw new ArgumentException($"{flag} directory '{directory}' does not exist.");

            List<string> frames = [];
            foreach (string file in Directory.GetFiles(directory))
            {
                if (Path.GetExtension(file).Equals(".png", StringComparison.OrdinalIgnoreCase))
                    frames.Add(file);
            }
            frames.Sort(static (a, b) => string.CompareOrdinal(Path.GetFileName(a), Path.GetFileName(b)));
            return frames;
        }

        private static (double Median, double P95) ComputeNoiseFloor(string directory, int width, int height)
        {
            List<string> frames = DiscoverFrames(directory, "--noise-seq");
            if (frames.Count < 2)
            {
                throw new ArgumentException(
                    $"--noise-seq '{directory}' must contain at least 2 *.png frames; found {frames.Count}.");
            }

            Image previous = LoadImage(frames[0]);
            if (previous.Width != width || previous.Height != height)
            {
                throw new ArgumentException(
                    $"--noise-seq frame '{Path.GetFileName(frames[0])}' is {previous.Width}x{previous.Height}, expected " +
                    $"{width}x{height} to match --seq for a comparable noise floor.");
            }

            List<double> deltas = new(frames.Count - 1);
            for (int index = 1; index < frames.Count; index++)
            {
                Image current = LoadImage(frames[index]);
                if (current.Width != width || current.Height != height)
                {
                    throw new ArgumentException(
                        $"--noise-seq frame '{Path.GetFileName(frames[index])}' is {current.Width}x{current.Height}, " +
                        $"expected {width}x{height} to match --seq for a comparable noise floor.");
                }
                deltas.Add(MeanAbsRgb(previous, current));
                previous = current;
            }

            double[] sorted = deltas.ToArray();
            Array.Sort(sorted);
            return (MedianSorted(sorted), sorted[P95Index(sorted.Length)]);
        }

        // ---------------------------------------------------------------------------------
        // Shared metric helpers
        // ---------------------------------------------------------------------------------

        private static double MeanAbsRgb(Image a, Image b)
        {
            if (a.Width != b.Width || a.Height != b.Height)
                throw new InvalidOperationException($"Image sizes differ: {a.Width}x{a.Height} vs {b.Width}x{b.Height}.");
            float[] left = a.Rgb;
            float[] right = b.Rgb;
            double sum = 0.0;
            for (int i = 0; i < left.Length; i++) sum += Math.Abs((double)left[i] - right[i]);
            return sum / left.Length;
        }

        private static double MeanAbsLuma(Image a, Image b)
        {
            if (a.Width != b.Width || a.Height != b.Height)
                throw new InvalidOperationException($"Image sizes differ: {a.Width}x{a.Height} vs {b.Width}x{b.Height}.");
            float[] left = a.Luma;
            float[] right = b.Luma;
            double sum = 0.0;
            for (int i = 0; i < left.Length; i++) sum += Math.Abs((double)left[i] - right[i]);
            return sum / left.Length;
        }

        private static (int Pixels, double Sum) EdgeLumaDiff(
            float[] candidateLuma, float[] referenceLuma, bool[] edgeMask)
        {
            int count = 0;
            double sum = 0.0;
            for (int i = 0; i < edgeMask.Length; i++)
            {
                if (!edgeMask[i]) continue;
                count++;
                sum += Math.Abs((double)candidateLuma[i] - referenceLuma[i]);
            }
            return (count, sum);
        }

        private static double ChangedFraction(float[] candidateLuma, float[] referenceLuma, double threshold)
        {
            int changed = 0;
            for (int i = 0; i < candidateLuma.Length; i++)
            {
                if (Math.Abs((double)candidateLuma[i] - referenceLuma[i]) > threshold) changed++;
            }
            return changed / (double)candidateLuma.Length;
        }

        /// <summary>
        /// Reference edge mask: interior pixels whose raw luma gradient exceeds the threshold,
        /// dilated 3x3. Matches TaaTest's default (raw |dx|+|dy| &gt; 0.06 in float).
        /// </summary>
        private static bool[] BuildEdgeMask(float[] luma, int width, int height, float threshold)
        {
            bool[] raw = new bool[width * height];
            for (int y = 1; y < height - 1; y++)
            {
                for (int x = 1; x < width - 1; x++)
                {
                    int i = y * width + x;
                    float dx = Math.Abs(luma[i + 1] - luma[i - 1]);
                    float dy = Math.Abs(luma[i + width] - luma[i - width]);
                    raw[i] = dx + dy > threshold;
                }
            }

            bool[] dilated = new bool[width * height];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    bool edge = false;
                    for (int oy = -1; oy <= 1 && !edge; oy++)
                    {
                        int ny = y + oy;
                        if (ny < 0 || ny >= height) continue;
                        for (int ox = -1; ox <= 1; ox++)
                        {
                            int nx = x + ox;
                            if (nx < 0 || nx >= width) continue;
                            if (raw[ny * width + nx])
                            {
                                edge = true;
                                break;
                            }
                        }
                    }
                    dilated[y * width + x] = edge;
                }
            }
            return dilated;
        }

        /// <summary>
        /// RMS of the 3x3 Laplace response over all interior pixels and over interior edge-mask
        /// pixels. The edge mask can touch the border, where the stencil is undefined, so those
        /// pixels are excluded from the edge statistic.
        /// </summary>
        private static (double WholeFrame, double Edge) LaplacianRms(
            float[] luma, int width, int height, bool[] edgeMask)
        {
            double allSum = 0.0;
            double edgeSum = 0.0;
            long allCount = 0;
            long edgeCount = 0;
            for (int y = 1; y < height - 1; y++)
            {
                for (int x = 1; x < width - 1; x++)
                {
                    int i = y * width + x;
                    double laplacian = 4.0 * luma[i] - luma[i - 1] - luma[i + 1]
                                     - luma[i - width] - luma[i + width];
                    double squared = laplacian * laplacian;
                    allSum += squared;
                    allCount++;
                    if (edgeMask[i])
                    {
                        edgeSum += squared;
                        edgeCount++;
                    }
                }
            }
            return (allCount > 0 ? Math.Sqrt(allSum / allCount) : 0.0,
                    edgeCount > 0 ? Math.Sqrt(edgeSum / edgeCount) : 0.0);
        }

        /// <summary>
        /// Counts edge-mask pixels whose candidate luma leaves the local reference 3x3 range by
        /// more than the margin, and the mean/max overshoot beyond the margin.
        /// </summary>
        private static (long Pixels, double MeanOvershoot, double MaxOvershoot) RingingStats(
            Image reference, bool[] edgeMask, Image candidate, double margin)
        {
            float[] refLuma = reference.Luma;
            float[] candLuma = candidate.Luma;
            int width = reference.Width;
            int height = reference.Height;
            long count = 0;
            double overshootSum = 0.0;
            double maxOvershoot = 0.0;

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int i = y * width + x;
                    if (!edgeMask[i]) continue;

                    float low = float.MaxValue;
                    float high = float.MinValue;
                    for (int oy = -1; oy <= 1; oy++)
                    {
                        int ny = y + oy;
                        if (ny < 0 || ny >= height) continue;
                        int row = ny * width;
                        for (int ox = -1; ox <= 1; ox++)
                        {
                            int nx = x + ox;
                            if (nx < 0 || nx >= width) continue;
                            float value = refLuma[row + nx];
                            if (value < low) low = value;
                            if (value > high) high = value;
                        }
                    }

                    double value2 = candLuma[i];
                    double upper = high + margin;
                    double lower = low - margin;
                    double overshoot = value2 > upper ? value2 - upper : (value2 < lower ? lower - value2 : 0.0);
                    if (overshoot > 0.0)
                    {
                        count++;
                        overshootSum += overshoot;
                        if (overshoot > maxOvershoot) maxOvershoot = overshoot;
                    }
                }
            }

            return (count, count > 0 ? overshootSum / count : 0.0, count > 0 ? maxOvershoot : 0.0);
        }

        /// <summary>95th percentile (nearest-rank, sorted[min(n-1, floor(0.95*n))]); sorts in place.</summary>
        private static double Percentile95(double[] values)
        {
            if (values.Length == 0) return 0.0;
            Array.Sort(values);
            return values[P95Index(values.Length)];
        }

        private static int P95Index(int count) => Math.Min(count - 1, (int)(count * 0.95));

        private static double MedianSorted(double[] sorted)
        {
            if (sorted.Length == 0) return 0.0;
            int middle = sorted.Length / 2;
            return (sorted.Length & 1) == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) * 0.5;
        }

        private static double Mean(List<double> values)
        {
            if (values.Count == 0) return 0.0;
            double sum = 0.0;
            for (int i = 0; i < values.Count; i++) sum += values[i];
            return sum / values.Count;
        }

        // ---------------------------------------------------------------------------------
        // Images, resampling and PNG output
        // ---------------------------------------------------------------------------------

        private sealed class Image
        {
            public int Width { get; init; }
            public int Height { get; init; }

            /// <summary>Interleaved RGB in [0,1], 3 floats per pixel.</summary>
            public float[] Rgb { get; init; } = [];

            /// <summary>0.299R + 0.587G + 0.114B per pixel, TaaTest-compatible.</summary>
            public float[] Luma { get; init; } = [];
        }

        private static Image LoadImage(string path)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException($"Image file not found: '{path}'.", path);
            try
            {
                using SKImage decoded = SKImage.FromEncodedData(path)
                    ?? throw new InvalidOperationException($"Could not decode image '{path}' (unsupported or corrupt file).");
                int width = decoded.Width;
                int height = decoded.Height;
                if (width <= 0 || height <= 0)
                    throw new InvalidOperationException($"Image '{path}' has invalid dimensions {width}x{height}.");
                using SKBitmap bitmap = new(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
                if (!decoded.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0))
                    throw new InvalidOperationException($"Could not read pixels from image '{path}'.");

                byte[] bytes = new byte[width * height * 4];
                Marshal.Copy(bitmap.GetPixels(), bytes, 0, bytes.Length);
                float[] rgb = new float[width * height * 3];
                float[] luma = new float[width * height];
                for (int pixel = 0; pixel < width * height; pixel++)
                {
                    int b = pixel * 4;
                    float r = bytes[b] / 255f;
                    float g = bytes[b + 1] / 255f;
                    float blue = bytes[b + 2] / 255f;
                    int c = pixel * 3;
                    rgb[c] = r;
                    rgb[c + 1] = g;
                    rgb[c + 2] = blue;
                    luma[pixel] = r * 0.299f + g * 0.587f + blue * 0.114f;
                }
                return new Image { Width = width, Height = height, Rgb = rgb, Luma = luma };
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                throw new InvalidOperationException($"Could not decode image '{path}': {ex.Message}", ex);
            }
        }

        /// <summary>Exact-overlap area weights mapping source pixels to each target pixel.</summary>
        private static (int[] Indices, double[] Weights)[] AxisWeights(int sourceLength, int targetLength)
        {
            (int[] Indices, double[] Weights)[] result = new (int[], double[])[targetLength];
            double scale = sourceLength / (double)targetLength;
            for (int target = 0; target < targetLength; target++)
            {
                double start = target * scale;
                double end = (target + 1) * scale;
                int first = (int)Math.Floor(start);
                int last = Math.Min(sourceLength - 1, (int)Math.Ceiling(end) - 1);
                List<int> indices = [];
                List<double> weights = [];
                for (int source = first; source <= last; source++)
                {
                    double overlap = Math.Min(source + 1.0, end) - Math.Max(source, start);
                    if (overlap > 0.0)
                    {
                        indices.Add(source);
                        weights.Add(overlap);
                    }
                }
                if (indices.Count == 0)
                    throw new InvalidOperationException("Area downsample produced an empty source footprint.");
                result[target] = (indices.ToArray(), weights.ToArray());
            }
            return result;
        }

        /// <summary>
        /// Area (box) downsamples the reference to the target size. Every destination pixel is
        /// the average of the source pixels it covers, weighted by the exact overlap area, so
        /// the result is independent of any integer scale ratio (e.g. 3840x2160 at 1.5x).
        /// </summary>
        private static Image AreaDownsample(Image source, int width, int height)
        {
            int sourceWidth = source.Width;
            (int[] Indices, double[] Weights)[] xWeights = AxisWeights(sourceWidth, width);
            (int[] Indices, double[] Weights)[] yWeights = AxisWeights(source.Height, height);
            float[] sourceRgb = source.Rgb;
            float[] rgb = new float[width * height * 3];
            float[] luma = new float[width * height];

            for (int y = 0; y < height; y++)
            {
                (int[] ys, double[] yw) = yWeights[y];
                for (int x = 0; x < width; x++)
                {
                    (int[] xs, double[] xw) = xWeights[x];
                    double r = 0.0;
                    double g = 0.0;
                    double b = 0.0;
                    double weightSum = 0.0;
                    for (int yi = 0; yi < ys.Length; yi++)
                    {
                        int row = ys[yi] * sourceWidth;
                        double wy = yw[yi];
                        for (int xi = 0; xi < xs.Length; xi++)
                        {
                            double weight = wy * xw[xi];
                            int s = (row + xs[xi]) * 3;
                            r += sourceRgb[s] * weight;
                            g += sourceRgb[s + 1] * weight;
                            b += sourceRgb[s + 2] * weight;
                            weightSum += weight;
                        }
                    }
                    int d = y * width + x;
                    float fr = (float)(r / weightSum);
                    float fg = (float)(g / weightSum);
                    float fb = (float)(b / weightSum);
                    rgb[d * 3] = fr;
                    rgb[d * 3 + 1] = fg;
                    rgb[d * 3 + 2] = fb;
                    luma[d] = fr * 0.299f + fg * 0.587f + fb * 0.114f;
                }
            }
            return new Image { Width = width, Height = height, Rgb = rgb, Luma = luma };
        }

        private static byte ToByte(double value)
        {
            int rounded = (int)Math.Round(value * 255.0, MidpointRounding.AwayFromZero);
            return (byte)Math.Clamp(rounded, 0, 255);
        }

        /// <summary>Copies a 1:1 crop into one column of a crop sheet, without gaps or scaling.</summary>
        private static void FillSheetColumn(
            byte[] sheet, int sheetWidth, Image image, int x0, int y0, int size, int column)
        {
            int rowStride = sheetWidth * 4;
            for (int y = 0; y < size; y++)
            {
                int sourceRow = (y0 + y) * image.Width;
                int destinationRow = y * rowStride + column * size * 4;
                for (int x = 0; x < size; x++)
                {
                    int s = (sourceRow + x0 + x) * 3;
                    int d = destinationRow + x * 4;
                    sheet[d] = ToByte(image.Rgb[s]);
                    sheet[d + 1] = ToByte(image.Rgb[s + 1]);
                    sheet[d + 2] = ToByte(image.Rgb[s + 2]);
                    sheet[d + 3] = 255;
                }
            }
        }

        private static void SaveRegionPng(string path, Image image, int x0, int y0, int size)
        {
            byte[] bytes = new byte[size * size * 4];
            for (int y = 0; y < size; y++)
            {
                int sourceRow = (y0 + y) * image.Width;
                for (int x = 0; x < size; x++)
                {
                    int s = (sourceRow + x0 + x) * 3;
                    int d = (y * size + x) * 4;
                    bytes[d] = ToByte(image.Rgb[s]);
                    bytes[d + 1] = ToByte(image.Rgb[s + 1]);
                    bytes[d + 2] = ToByte(image.Rgb[s + 2]);
                    bytes[d + 3] = 255;
                }
            }
            WritePng(path, size, size, bytes);
        }

        private static void SaveRegionDiffPng(
            string path, Image reference, Image candidate, int x0, int y0, int size)
        {
            WritePng(path, size, size, BuildDiffRgba(reference, candidate, x0, y0, size, size));
        }

        private static void SaveDiffPng(string path, Image reference, Image candidate)
        {
            WritePng(
                path, reference.Width, reference.Height,
                BuildDiffRgba(reference, candidate, 0, 0, reference.Width, reference.Height));
        }

        /// <summary>Per-channel absolute difference, amplified x8 and clamped to [0,1].</summary>
        private static byte[] BuildDiffRgba(
            Image reference, Image candidate, int x0, int y0, int width, int height)
        {
            byte[] bytes = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                int sourceRow = (y0 + y) * reference.Width;
                for (int x = 0; x < width; x++)
                {
                    int s = (sourceRow + x0 + x) * 3;
                    int d = (y * width + x) * 4;
                    for (int channel = 0; channel < 3; channel++)
                    {
                        double difference = Math.Abs((double)candidate.Rgb[s + channel] - reference.Rgb[s + channel]);
                        bytes[d + channel] = ToByte(difference * 8.0);
                    }
                    bytes[d + 3] = 255;
                }
            }
            return bytes;
        }

        private static void SaveMaskPng(string path, bool[] mask, int width, int height)
        {
            byte[] bytes = new byte[width * height * 4];
            for (int i = 0; i < mask.Length; i++)
            {
                if (mask[i])
                {
                    bytes[i * 4] = 255;
                    bytes[i * 4 + 1] = 255;
                    bytes[i * 4 + 2] = 255;
                }
                bytes[i * 4 + 3] = 255;
            }
            WritePng(path, width, height, bytes);
        }

        private static void WritePng(string path, int width, int height, byte[] rgba)
        {
            if (rgba.Length != width * height * 4)
            {
                throw new InvalidOperationException(
                    $"PNG buffer for '{path}' is {rgba.Length} bytes, expected {width * height * 4}.");
            }
            using SKBitmap bitmap = new(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
            Marshal.Copy(rgba, 0, bitmap.GetPixels(), rgba.Length);
            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData? data = image.Encode(SKEncodedImageFormat.Png, 100);
            if (data is null) throw new InvalidOperationException($"Could not encode PNG '{path}'.");
            using FileStream stream = File.Create(path);
            data.SaveTo(stream);
        }

        // ---------------------------------------------------------------------------------
        // Formatting, rounding and definitions
        // ---------------------------------------------------------------------------------

        private static double Round(double value)
        {
            double rounded = Math.Round(value, RoundDigits, MidpointRounding.AwayFromZero);
            return rounded == 0.0 ? 0.0 : rounded;
        }

        private static object? RoundOrNull(double? value) => value.HasValue ? Round(value.Value) : null;

        private static string Num(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

        private static string GeneratedUtc() =>
            DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        private static string Text(Dictionary<string, object?> row, string key, string format)
        {
            object? value = row[key];
            return value switch
            {
                null => "-",
                double number => number.ToString(format, CultureInfo.InvariantCulture),
                float number => ((double)number).ToString(format, CultureInfo.InvariantCulture),
                long number => number.ToString(CultureInfo.InvariantCulture),
                int number => number.ToString(CultureInfo.InvariantCulture),
                string text => text,
                _ => value.ToString() ?? "-",
            };
        }

        private static string Pairs(Dictionary<string, object?> values, string format)
        {
            StringBuilder builder = new();
            foreach (KeyValuePair<string, object?> pair in values)
            {
                if (builder.Length > 0) builder.Append(' ');
                builder.Append(pair.Key).Append('=').Append(Text(values, pair.Key, format));
            }
            return builder.ToString();
        }

        private static void PrintTable(IReadOnlyList<string> headers, IReadOnlyList<string[]> rows)
        {
            int columns = headers.Count;
            int[] widths = new int[columns];
            for (int c = 0; c < columns; c++) widths[c] = headers[c].Length;
            foreach (string[] row in rows)
            {
                for (int c = 0; c < columns && c < row.Length; c++)
                    if (row[c].Length > widths[c]) widths[c] = row[c].Length;
            }

            StringBuilder line = new();
            for (int c = 0; c < columns; c++)
            {
                if (c > 0) line.Append("  ");
                line.Append(headers[c].PadRight(widths[c]));
            }
            Console.WriteLine(line.ToString().TrimEnd());

            foreach (string[] row in rows)
            {
                line.Clear();
                for (int c = 0; c < columns; c++)
                {
                    if (c > 0) line.Append("  ");
                    line.Append((c < row.Length ? row[c] : string.Empty).PadRight(widths[c]));
                }
                Console.WriteLine(line.ToString().TrimEnd());
            }
        }

        private static Dictionary<string, string> StillDefinitions() => new()
        {
            ["units"] = "8-bit PNG samples divided by 255 to [0,1]; luma = 0.299R + 0.587G + 0.114B (TaaTest-compatible). Values are compared as stored in the file: no linearisation and no alpha handling.",
            ["overallMae"] = "Mean absolute RGB error over every pixel and channel: sum |cand-ref| / (3*width*height).",
            ["overallLumaMae"] = "Mean |candLuma - refLuma| over every pixel.",
            ["edgeMask"] = "Reference interior pixels where |luma(x+1,y)-luma(x-1,y)| + |luma(x,y+1)-luma(x,y-1)| > edgeThreshold, dilated 3x3. edgePixels counts the dilated mask; edgeFraction = edgePixels/(width*height).",
            ["edgeMae"] = "Luma MAE over edge-mask pixels; 0 when edgePixels is 0.",
            ["edgeRgbMae"] = "RGB MAE over edge-mask pixels; 0 when edgePixels is 0.",
            ["changedPixels"] = "Pixels with |candLuma-refLuma| > changedThreshold. changedFraction = changedPixels/(width*height); changedMae = luma MAE over changed pixels (0 when none); changedEdgePixels = changed pixels that are also edge-mask pixels.",
            ["signedLumaBias"] = "Mean(candLuma - refLuma) over every pixel; positive means the candidate is brighter.",
            ["maxChannelDiff"] = "Maximum |cand-ref| over all pixels and RGB channels.",
            ["p95LumaAbsDiff"] = "95th percentile of |candLuma-refLuma| over all pixels; nearest-rank index min(n-1, floor(0.95*n)) on the sorted values (same convention as gputimings p95).",
            ["laplacian"] = "3x3 Laplace L = 4*l - left - right - up - down on luma, interior pixels only. reference/candidate.laplacianRms is the RMS over all interior pixels; .edgeLaplacianRms is the RMS over interior edge-mask pixels (0 when that set is empty).",
            ["laplacianRatio"] = "candidate.laplacianRms / reference.laplacianRms; 0 when the reference RMS is 0.",
            ["edgeLaplacianRatio"] = "candidate.edgeLaplacianRms / reference.edgeLaplacianRms; 0 when the reference RMS is 0.",
            ["ringing"] = "For each edge-mask pixel, the local reference 3x3 min/max. ringPx: candLuma > localMax + ringingMargin or candLuma < localMin - ringingMargin. ringingFraction = ringingPixels/edgePixels (0 when empty); overshoot is the amount beyond the margin; ringingMeanOvershoot is the mean over signalled pixels (0 when none), ringingMaxOvershoot the largest (0 when none).",
            ["psnr"] = "10*log10(1/RGB_MSE) with RGB_MSE = sum((cand-ref)^2)/(3*width*height); null when RGB_MSE == 0 (identical images). Not clamped; valid JSON is preserved.",
            ["refDownsample"] = "The --ref-downsample factor applied to the reference (null when none). When set, the reference is area (box) averaged to the candidate size with exact overlap weights before any metric or crop; referenceWidth/referenceHeight record the source size.",
            ["crops"] = "1:1 crops scored by reference edge-mask pixel count over top-left positions on the crop-stride grid plus flush-right/bottom positions, then taken greedily by score while non-overlapping. Fields: index (1-based, matches crop_<NN>), x, y (top-left in reference/candidate coordinates), size, edgePixels, columns (crop_<NN>_sheet.png order: ref then candidates in --cand order).",
            ["files"] = "With --out: metrics.json, edges.png, diff-<label>.png (per-channel abs diff x8, clamped) and crops/crop_<NN>_{ref,<label>,<label>_diff,sheet}.png. Labels are sanitised for filenames: every char other than letter/digit/-/_ becomes _.",
        };

        private static Dictionary<string, string> SequenceDefinitions() => new()
        {
            ["units"] = "8-bit PNG samples divided by 255 to [0,1]; luma = 0.299R + 0.587G + 0.114B (TaaTest-compatible); no linearisation or alpha handling. Sequence mode uses the default thresholds edgeThreshold=0.06 and changedThreshold=0.01.",
            ["frameDelta"] = "Mean absolute RGB difference between candidate frames t-1 and t: sum |cand[t]-cand[t-1]| / (3*width*height), the same convention as TaaTest MeanAbsDifference. null for frame 1.",
            ["mae"] = "Per-frame RGB MAE between candidate frame t and reference frame t.",
            ["lumaMae"] = "Per-frame mean |candLuma - refLuma|.",
            ["edgeMae"] = "Per-frame luma MAE over the edge mask built from reference frame t (threshold 0.06, dilated 3x3); 0 when the mask is empty.",
            ["changedFraction"] = "Fraction of pixels with |candLuma - refLuma| > 0.01 against reference frame t.",
            ["ghostFraction"] = "MAE(cand_t, ref_t) / MAE(cand_{t-1}, ref_t): the share of the old frame's difference from the new reference still present at t. null on frame 1 or when the denominator <= 1e-6.",
            ["deltaOverNoise"] = "frameDelta / noiseFloor.medianFrameDelta; null for frame 1, without --noise-seq, or when the noise-floor median is 0.",
            ["noiseFloor"] = "From --noise-seq's own consecutive-frame RGB MAE: medianFrameDelta and p95FrameDelta (nearest-rank index min(n-1, floor(0.95*n))). Its dimensions must match --seq; its frame count need not.",
            ["cut"] = "At --cut-frame N (1-based): staleDifference = MAE(cand[N-1], ref[N]); ghostError = MAE(cand[N], ref[N]); ghostFraction = ghostError/staleDifference (null when staleDifference <= 1e-6). Without --ref-seq the block is {frame, cutFrameDelta = candidate frameDelta at N}. null when no cut frame was requested.",
            ["summary"] = "medianFrameDelta, p95FrameDelta and maxFrameDelta over candidate frameDeltas t=2..N. With --ref-seq: meanMae/meanEdgeMae over all frames, medianEdgeMae, meanFrameDeltaRef = mean of the reference sequence's own consecutive-frame RGB MAE (t=2..N), meanGhostFraction over frames where ghostFraction is defined, and cutGhostFraction on the cut frame.",
            ["matching"] = "With --ref-seq, frames are paired by identical file name when the two sets have the same names, otherwise by sorted ordinal index; refMatch reports filename or index. Frame counts and dimensions must match.",
            ["noOut"] = "With --out only metrics.json is written in sequence mode. stdout always ends with QUALITY_JSON <single-line json>, the same object as metrics.json. Exit 0 on success, 1 on invalid input/IO/unreadable image; there are no pass/fail gates.",
        };
    }
}
