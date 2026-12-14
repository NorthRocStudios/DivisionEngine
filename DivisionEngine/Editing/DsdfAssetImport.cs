//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Platform.Storage;
using DivisionEngine.Dsdf;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Assets;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace DivisionEngine.Editor;

/// <summary>
/// Result of importing one <c>.dsdf</c> model into a project.
/// </summary>
/// <param name="Success">Whether the model is now in the project.</param>
/// <param name="Copied">Whether a new file was written (false when it was already present).</param>
/// <param name="Path">Project path of the imported model when successful.</param>
/// <param name="Error">Human-readable failure reason.</param>
public readonly record struct DsdfAssetImportResult(bool Success, bool Copied, string? Path, string? Error)
{
    /// <summary>A successful import.</summary>
    public static DsdfAssetImportResult Ok(string path, bool copied) => new(true, copied, path, null);

    /// <summary>A rejected import.</summary>
    public static DsdfAssetImportResult Fail(string error) => new(false, false, null, error);
}

/// <summary>
/// Imports DSDF model files into the current project's Assets folder.
/// </summary>
/// <remarks>
/// The asset database already classifies <c>.dsdf</c> as <see cref="AssetType.DSDF"/>,
/// and <see cref="DSDFAsset"/> parses the document on load. This importer adds the part
/// users actually need: validate before copying, never overwrite an asset, refresh the
/// database so the new file gets GUID metadata immediately, and report a useful error
/// instead of leaving a broken asset in the project. It is the single entry point for
/// the Assets window's file picker and the Demo Library's "add to project" action.
/// </remarks>
public static class DsdfAssetImport
{
    /// <summary>File picker filter for DSDF models.</summary>
    public static readonly FilePickerFileType DsdfFileType = new("DSDF model")
    {
        Patterns = ["*.dsdf"],
        MimeTypes = ["model/vnd.dsdf+json"],
    };

    /// <summary>Project-relative folder used by "add demo to project".</summary>
    public const string DemoLibraryFolderName = "Demo Library";

    /// <summary>
    /// Returns the project Assets folder that receives demo models, creating it when a
    /// project is loaded.
    /// </summary>
    public static string? DemoLibraryFolder
    {
        get
        {
            if (!ProjectManager.IsCurrentLoaded) return null;
            return Path.Combine(AssetDatabase.AssetsPath, DemoLibraryFolderName);
        }
    }

    /// <summary>
    /// Imports a DSDF model into <paramref name="destinationFolder"/>.
    /// </summary>
    /// <param name="sourcePath">Model to import.</param>
    /// <param name="destinationFolder">Destination inside the project's Assets folder.</param>
    /// <param name="token">Cancellation token.</param>
    /// <returns>Where the model ended up, or why it was rejected.</returns>
    public static async Task<DsdfAssetImportResult> ImportFileAsync(string sourcePath,
        string destinationFolder, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(destinationFolder))
            return DsdfAssetImportResult.Fail("A destination folder is required.");
        if (!AssetDatabase.IsAssetFolderPath(destinationFolder))
            return DsdfAssetImportResult.Fail("DSDF models can only be imported into the project's Assets folder.");

        return await ImportToFolderAsync(sourcePath, destinationFolder, refreshDatabase: true, token)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Validation and copy core, shared with headless tests that import into a temporary
    /// folder without a loaded project. Production callers go through
    /// <see cref="ImportFileAsync"/> so the destination is still constrained to Assets.
    /// </summary>
    internal static async Task<DsdfAssetImportResult> ImportToFolderAsync(string sourcePath,
        string destinationFolder, bool refreshDatabase, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath)) return DsdfAssetImportResult.Fail("A source path is required.");
        if (!File.Exists(sourcePath)) return DsdfAssetImportResult.Fail($"The file '{sourcePath}' does not exist.");
        if (!sourcePath.EndsWith(".dsdf", StringComparison.OrdinalIgnoreCase))
            return DsdfAssetImportResult.Fail($"'{Path.GetFileName(sourcePath)}' is not a .dsdf file.");
        if (string.IsNullOrWhiteSpace(destinationFolder))
            return DsdfAssetImportResult.Fail("A destination folder is required.");

        try
        {
            byte[] data = await File.ReadAllBytesAsync(sourcePath, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            // Validate before touching the destination so a broken file never becomes
            // project content (and never leaves a .divmeta entry behind).
            DsdfReader.Read(data);

            string fileName = SanitizeFileName(Path.GetFileName(sourcePath));
            if (string.IsNullOrEmpty(fileName)) return DsdfAssetImportResult.Fail("The file name is not usable.");

            string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationFolder));
            Directory.CreateDirectory(folder);
            string target = Path.Combine(folder, fileName);

            if (File.Exists(target))
            {
                if (string.Equals(Path.GetFullPath(sourcePath), target, StringComparison.OrdinalIgnoreCase))
                    return DsdfAssetImportResult.Ok(target, copied: false);

                byte[] existing = await File.ReadAllBytesAsync(target, token).ConfigureAwait(false);
                if (existing.AsSpan().SequenceEqual(data))
                    return DsdfAssetImportResult.Ok(target, copied: false);

                target = UniquePath(folder, fileName);
            }

            await File.WriteAllBytesAsync(target, data, token).ConfigureAwait(false);
            if (refreshDatabase) AssetDatabase.RefreshFolderTree(folder);
            Debug.Info($"Imported DSDF model '{fileName}' into '{folder}'");
            return DsdfAssetImportResult.Ok(target, copied: true);
        }
        catch (DsdfFormatException ex)
        {
            return DsdfAssetImportResult.Fail($"Invalid DSDF document: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
            return DsdfAssetImportResult.Fail("The import was cancelled.");
        }
        catch (Exception ex)
        {
            Debug.Error($"Failed to import DSDF model '{sourcePath}'", ex);
            return DsdfAssetImportResult.Fail(ex.Message);
        }
    }

    /// <summary>
    /// Imports a built-in demo model into the project's <c>Assets/Demo Library</c> folder.
    /// </summary>
    public static async Task<DsdfAssetImportResult> ImportDemoAsync(DemoLibraryEntry entry,
        CancellationToken token = default)
    {
        string? folder = DemoLibraryFolder;
        if (folder is null) return DsdfAssetImportResult.Fail("Open a project before adding a demo model.");
        try { Directory.CreateDirectory(folder); }
        catch (Exception ex) { return DsdfAssetImportResult.Fail($"Could not create '{folder}': {ex.Message}"); }
        return await ImportFileAsync(entry.FilePath, folder, token).ConfigureAwait(false);
    }

    private static string UniquePath(string folder, string fileName)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName);
        for (int index = 1; index < 10000; index++)
        {
            string candidate = Path.Combine(folder, $"{stem} ({index}).dsdf");
            if (!File.Exists(candidate)) return candidate;
        }
        throw new IOException($"Could not find a free name for '{fileName}'.");
    }

    private static string SanitizeFileName(string name)
    {
        string leaf = Path.GetFileName(name.Trim());
        foreach (char invalid in Path.GetInvalidFileNameChars()) leaf = leaf.Replace(invalid.ToString(), string.Empty);
        return leaf.Trim();
    }
}
