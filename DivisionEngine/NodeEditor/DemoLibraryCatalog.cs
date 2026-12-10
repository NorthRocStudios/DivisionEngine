//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Dsdf;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DivisionEngine.Editor;

/// <summary>
/// One model in the built-in DSDF Demo Library.
/// </summary>
/// <remarks>
/// The entry is a lightweight snapshot of the document metadata and node counts so the
/// library can render its cards without keeping parsed documents alive. The file itself
/// stays the source of truth: opening a card reparses it through the normal importer.
/// </remarks>
public sealed class DemoLibraryEntry
{
    /// <summary>Absolute path of the model file.</summary>
    public required string FilePath { get; init; }

    /// <summary>Stable file stem, for example <c>01-aurora-jelly</c>.</summary>
    public required string Slug { get; init; }

    /// <summary>Display name from the document metadata.</summary>
    public required string Name { get; init; }

    /// <summary>Long description from the document metadata.</summary>
    public required string Description { get; init; }

    /// <summary>Free-form tags from the document metadata.</summary>
    public required IReadOnlyList<string> Tags { get; init; }

    /// <summary>Number of nodes in the model graph.</summary>
    public required int NodeCount { get; init; }

    /// <summary>Number of materials declared by the model.</summary>
    public required int MaterialCount { get; init; }

    /// <summary>Number of controls declared by the model.</summary>
    public required int ControlCount { get; init; }

    /// <summary>File size in bytes.</summary>
    public required long FileSize { get; init; }

    /// <summary>Short category line shown under the model name.</summary>
    public string CategoryLabel => Tags.Count == 0 ? "DSDF model" : string.Join(" · ", Tags.Take(2));

    /// <summary>Node count shown in the card footer.</summary>
    public string NodeCountLabel => $"{NodeCount} node{(NodeCount == 1 ? string.Empty : "s")}";
}

/// <summary>
/// Discovers and loads the built-in DSDF Demo Library.
/// </summary>
/// <remarks>
/// The library ships next to the editor (a <c>DemoLibrary</c> folder beside the
/// executable) rather than inside a project, so the tab is useful before a project is
/// opened. <c>DIVISION_DEMO_LIBRARY_PATH</c> overrides the location for development and
/// UI tests. Every file is parsed and validated before it appears; a broken model is
/// reported once and skipped instead of taking the whole tab down.
/// </remarks>
public static class DemoLibraryCatalog
{
    /// <summary>Folder name shipped beside the editor executable.</summary>
    public const string FolderName = "DemoLibrary";

    /// <summary>Environment variable that overrides the library folder.</summary>
    public const string PathOverrideVariable = "DIVISION_DEMO_LIBRARY_PATH";

    /// <summary>Resolved library folder for this process.</summary>
    public static string RootPath
    {
        get
        {
            string? overridePath = Environment.GetEnvironmentVariable(PathOverrideVariable);
            if (!string.IsNullOrWhiteSpace(overridePath)) return Path.GetFullPath(overridePath);
            return Path.Combine(AppContext.BaseDirectory, FolderName);
        }
    }

    /// <summary>
    /// Loads every valid model in the library, ordered by file name.
    /// </summary>
    /// <returns>Entries for the models that parsed successfully.</returns>
    public static IReadOnlyList<DemoLibraryEntry> Load()
    {
        List<DemoLibraryEntry> entries = [];
        if (!Directory.Exists(RootPath))
        {
            Debug.Warning($"Demo Library: folder not found at '{RootPath}'");
            return entries;
        }

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(RootPath, "*.dsdf", SearchOption.TopDirectoryOnly)
                .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Debug.Error($"Demo Library: could not enumerate '{RootPath}'", ex);
            return entries;
        }

        foreach (string path in files)
        {
            try
            {
                DsdfReadResult result = DsdfReader.ReadFile(path);
                DsdfDocument document = result.Document;
                FileInfo info = new(path);
                entries.Add(new DemoLibraryEntry
                {
                    FilePath = path,
                    Slug = Path.GetFileNameWithoutExtension(path),
                    Name = string.IsNullOrWhiteSpace(document.Metadata.Name)
                        ? Path.GetFileNameWithoutExtension(path)
                        : document.Metadata.Name,
                    Description = string.IsNullOrWhiteSpace(document.Metadata.Description)
                        ? "A built-in DSDF demo model."
                        : document.Metadata.Description,
                    Tags = [.. document.Metadata.Tags],
                    NodeCount = document.Nodes.Count,
                    MaterialCount = document.Materials.Count,
                    ControlCount = document.Controls.Count,
                    FileSize = info.Exists ? info.Length : 0,
                });
            }
            catch (Exception ex)
            {
                Debug.Warning($"Demo Library: skipping '{Path.GetFileName(path)}': {ex.Message}");
            }
        }

        Debug.Info($"Demo Library: loaded {entries.Count} model(s) from '{RootPath}'");
        entries.Sort((left, right) => string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase));
        return entries;
    }
}
