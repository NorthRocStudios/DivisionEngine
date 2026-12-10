//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Dsdf;
using DivisionEngine.Editor.ViewModels;
using DivisionEngine.Nodes;
using DivisionEngine.Nodes.Geometry;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace DivisionEngine.Editor;

/// <summary>
/// Headless checks for the built-in DSDF Demo Library: every model must parse, validate,
/// survive a node-graph round-trip and render to a readable preview thumbnail.
/// </summary>
/// <remarks>
/// Invoked as <c>DivisionEngine.Editor.exe --cli demotest</c>. The same thumbnail code
/// path used by the Assets window is exercised, so a regression in the DSDF renderer,
/// camera fit or cache shows up without opening the editor. Preview PNGs are written to
/// <c>artifacts/dsdf-demo</c> for visual review.
/// </remarks>
internal static class DemoLibraryTest
{
    private const int DefaultSize = 256;

    public static bool Run(string[] args)
    {
        string outputDirectory = Path.GetFullPath(GetOption(args, "--out",
            Path.Combine(Environment.CurrentDirectory, "artifacts", "dsdf-demo")));
        int size = Math.Clamp(GetIntOption(args, "--size", DefaultSize), 64, 1024);
        Directory.CreateDirectory(outputDirectory);

        Console.WriteLine("divisioncli demotest: built-in DSDF Demo Library checks");
        Console.WriteLine($"  library: {DemoLibraryCatalog.RootPath}");
        Console.WriteLine($"  output:  {outputDirectory}");

        int failures = 0;
        int index = 0;
        Check("hex prism is a bounded solid", HexPrismIsBounded(), "distance field is unbounded or hollow",
            ref failures);
        IReadOnlyList<DemoLibraryEntry> entries = DemoLibraryCatalog.Load();
        Check("the library contains ten models", entries.Count == 10, $"{entries.Count} found", ref failures);
        if (entries.Count == 0) return Finish(failures);

        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (DemoLibraryEntry entry in entries)
        {
            index++;
            Console.WriteLine($"  [{index:00}] {entry.Name} ({entry.Slug})");
            DsdfDocument document;
            try
            {
                document = DsdfReader.ReadFile(entry.FilePath).Document;
            }
            catch (Exception ex)
            {
                Check("document reads", false, ex.Message, ref failures);
                continue;
            }

            Check("metadata name is present", !string.IsNullOrWhiteSpace(entry.Name), "empty", ref failures);
            Check("metadata name is unique", names.Add(entry.Name), "duplicate name", ref failures);
            Check("description is present", entry.Description.Length > 20, "too short", ref failures);
            Check("tags are present", entry.Tags.Count > 0, "no tags", ref failures);
            Check("declares bounds", document.Bounds is not null, "no bounds", ref failures);
            Check("has materials", document.Materials.Count >= 3, $"{document.Materials.Count}", ref failures);
            Check("has enough geometry", document.Nodes.Count >= 20, $"{document.Nodes.Count} nodes", ref failures);

            Check("imports into a node graph", RoundTrips(document, out string? roundTripError), roundTripError,
                ref failures);

            byte[]? pixels = Render(entry, size, out string? renderError);
            Check("renders a thumbnail", pixels is not null, renderError, ref failures);
            if (pixels is null) continue;

            int lit = CountLitPixels(pixels);
            double coverage = lit / (double)(size * size);
            Check("thumbnail contains a visible model", coverage > 0.02 && coverage < 0.92,
                $"{coverage:P1} lit", ref failures);
            string pngPath = Path.Combine(outputDirectory, entry.Slug + ".png");
            Check("thumbnail PNG is written", SavePng(pixels, size, size, pngPath),
                pngPath, ref failures);
            Console.WriteLine($"       {size}x{size}, {coverage:P1} lit, {new FileInfo(pngPath).Length / 1024} KiB PNG");
        }

        // The importer is the step that turns a model file into project content. Tests
        // use the validation/copy core directly because the CLI has no loaded project.
        string importDirectory = Path.Combine(outputDirectory, "import-check");
        if (Directory.Exists(importDirectory)) Directory.Delete(importDirectory, recursive: true);
        Directory.CreateDirectory(importDirectory);
        DsdfAssetImportResult importedOnce = DsdfAssetImport
            .ImportToFolderAsync(entries[0].FilePath, importDirectory, refreshDatabase: false)
            .GetAwaiter().GetResult();
        Check("importer copies a model", importedOnce.Success && importedOnce.Copied &&
            importedOnce.Path is not null && File.Exists(importedOnce.Path),
            importedOnce.Error ?? "file missing", ref failures);
        DsdfAssetImportResult importedAgain = DsdfAssetImport
            .ImportToFolderAsync(entries[0].FilePath, importDirectory, refreshDatabase: false)
            .GetAwaiter().GetResult();
        Check("importer does not duplicate an identical model",
            importedAgain.Success && !importedAgain.Copied, importedAgain.Error ?? "copied again", ref failures);

        string brokenPath = Path.Combine(importDirectory, "broken.dsdf");
        File.WriteAllText(brokenPath, "{ \"format\": \"dsdf\", \"version\": \"0.1\" }");
        DsdfAssetImportResult broken = DsdfAssetImport
            .ImportToFolderAsync(brokenPath, importDirectory, refreshDatabase: false)
            .GetAwaiter().GetResult();
        Check("importer rejects an invalid document", !broken.Success,
            broken.Success ? "invalid file was accepted" : null, ref failures);

        // The second pass must come from the pixel cache and stay byte-identical.
        DemoLibraryEntry first = entries[0];
        byte[]? cachedA = Render(first, size, out _);
        byte[]? cachedB = Render(first, size, out _);
        Check("thumbnail cache returns identical pixels",
            cachedA is not null && cachedB is not null && cachedA.AsSpan().SequenceEqual(cachedB),
            "cache miss or mismatch", ref failures);
        Check("thumbnail cache is populated", DsdfThumbnailRenderer.CachedThumbnailCount > 0,
            "empty cache", ref failures);

        return Finish(failures);
    }

    private static bool Finish(int failures)
    {
        if (failures == 0)
        {
            Console.WriteLine("demotest: all checks passed");
            DivisionCLI.SetExitCode(0);
            return true;
        }

        Console.WriteLine($"demotest: {failures} check(s) failed");
        DivisionCLI.SetExitCode(1);
        return true;
    }

    private static void Check(string name, bool success, string? detail, ref int failures)
    {
        if (success)
        {
            Console.WriteLine($"       PASS {name}");
            return;
        }

        failures++;
        Console.WriteLine($"       FAIL {name}{(string.IsNullOrEmpty(detail) ? string.Empty : ": " + detail)}");
    }

    private static bool HexPrismIsBounded()
    {
        // Regression for the doubled-radius bug: the prototype's hex-prism formula
        // returned -radius across the entire centre plane, turning a thin prism into a
        // scene-filling blob. Values here pin a solid prism of radius 1, half height 0.2.
        DsdfDocument document = new();
        int hex = document.Emit(DsdfOpcode.HexPrism, [1f, 0.2f]);
        document.Root = hex;
        DsdfEvaluator evaluator = new(document);
        return evaluator.Evaluate(new float3(0f, 0f, 0f)) is > -0.3f and < 0f &&
               evaluator.Evaluate(new float3(2f, 0f, 0f)) > 0.5f &&
               evaluator.Evaluate(new float3(0f, 2f, 0f)) > 0.5f &&
               evaluator.Evaluate(new float3(0f, 0f, 0.5f)) > 0.2f;
    }

    private static bool RoundTrips(DsdfDocument document, out string? error)
    {
        error = null;
        try
        {
            var imported = DsdfGraphConverter.Import(document);
            NodeGraph graph = imported.Graph;
            if (graph.Nodes.OfType<GeometryOutputNode>().FirstOrDefault() is null)
            {
                error = "no Geometry Output node";
                return false;
            }
            if (!graph.Nodes.Any(node => node is IDsdfGeometryNode))
            {
                error = "no geometry nodes";
                return false;
            }

            DsdfExportResult exported = DsdfGraphConverter.Export(graph, document.Metadata.Name,
                document.Materials, document.Bounds);
            if (exported.Document.Nodes.Count == 0)
            {
                error = "exported an empty document";
                return false;
            }
            if (imported.Warnings.Count > 0)
                Console.WriteLine("       warnings: " + string.Join(" | ", imported.Warnings));
            if (exported.Warnings.Count > 0)
                Console.WriteLine("       export warnings: " + string.Join(" | ", exported.Warnings));
            if (exported.Document.Materials.Count != document.Materials.Count)
            {
                error = $"material count {exported.Document.Materials.Count} != {document.Materials.Count}";
                return false;
            }
            if (exported.Document.Controls.Count != document.Controls.Count)
            {
                string warnings = imported.Warnings.Count == 0
                    ? string.Empty
                    : " | " + string.Join(" | ", imported.Warnings);
                error = $"control count {exported.Document.Controls.Count} != {document.Controls.Count}{warnings}";
                return false;
            }

            DsdfEvaluator source = new(document);
            DsdfEvaluator restored = new(exported.Document);
            foreach (float3 point in SamplePoints(document))
            {
                float expected = source.Evaluate(point);
                float actual = restored.Evaluate(point);
                float tolerance = MathF.Max(2e-3f, MathF.Abs(expected) * 2e-3f);
                if (!float.IsFinite(actual) || MathF.Abs(expected - actual) > tolerance)
                {
                    error = string.Create(CultureInfo.InvariantCulture,
                        $"distance mismatch at ({point.x:0.###}, {point.y:0.###}, {point.z:0.###}): " +
                        $"{expected:0.######} vs {actual:0.######}");
                    return false;
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static IEnumerable<float3> SamplePoints(DsdfDocument document)
    {
        float3 minimum = document.Bounds?.Min ?? new float3(-1f, -1f, -1f);
        float3 maximum = document.Bounds?.Max ?? new float3(1f, 1f, 1f);
        for (int x = 0; x <= 2; x++)
        {
            for (int y = 0; y <= 2; y++)
            {
                for (int z = 0; z <= 2; z++)
                {
                    yield return new float3(
                        minimum.x + (maximum.x - minimum.x) * (0.1f + 0.8f * x / 2f),
                        minimum.y + (maximum.y - minimum.y) * (0.1f + 0.8f * y / 2f),
                        minimum.z + (maximum.z - minimum.z) * (0.1f + 0.8f * z / 2f));
                }
            }
        }
    }

    private static byte[]? Render(DemoLibraryEntry entry, int size, out string? error)
    {
        error = null;
        try
        {
            return DsdfThumbnailRenderer.RenderPixelsAsync(entry.FilePath, size, size)
                .GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    private static int CountLitPixels(byte[] bgra)
    {
        int lit = 0;
        for (int i = 0; i + 3 < bgra.Length; i += 4)
        {
            if ((bgra[i] + bgra[i + 1] + bgra[i + 2]) / 3 > 24) lit++;
        }
        return lit;
    }

    private static bool SavePng(byte[] bgra, int width, int height, string path)
    {
        using SKBitmap bitmap = new(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        byte[] rgba = new byte[bgra.Length];
        for (int i = 0; i + 3 < bgra.Length; i += 4)
        {
            rgba[i] = bgra[i + 2];
            rgba[i + 1] = bgra[i + 1];
            rgba[i + 2] = bgra[i];
            rgba[i + 3] = 255;
        }
        System.Runtime.InteropServices.Marshal.Copy(rgba, 0, bitmap.GetPixels(), rgba.Length);
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 92);
        using FileStream stream = File.Open(path, FileMode.Create, FileAccess.Write);
        data.SaveTo(stream);
        return new FileInfo(path).Length > 0;
    }

    private static string GetOption(string[] args, string name, string fallback)
    {
        int index = Array.FindIndex(args, value => string.Equals(value, name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
    }

    private static int GetIntOption(string[] args, string name, int fallback)
    {
        string text = GetOption(args, name, string.Empty);
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            ? value : fallback;
    }
}
