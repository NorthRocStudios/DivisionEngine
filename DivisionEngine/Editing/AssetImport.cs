//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using DivisionEngine.Projects.Assets;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace DivisionEngine.Editor;

/// <summary>
/// Result of importing items dragged into the assets window from outside the editor.
/// </summary>
/// <param name="Imported">Number of top-level files/folders copied into the project</param>
/// <param name="Skipped">Number of items intentionally ignored (for example <c>.divmeta</c> files)</param>
/// <param name="Errors">Per-item failure messages</param>
internal readonly record struct AssetImportResult(int Imported, int Skipped, IReadOnlyList<string> Errors)
{
    /// <summary>Whether every item was imported without an error.</summary>
    public bool Success => Errors.Count == 0;
}

/// <summary>
/// Copies files and folder trees dragged in from Explorer, a browser or any other
/// application into a project Assets folder. The asset database is refreshed
/// afterwards so the new files get fresh GUIDs and metadata.
/// </summary>
internal static class AssetImport
{
    private const string MetadataExtension = ".divmeta";

    /// <summary>
    /// Imports external storage items into <paramref name="destinationFolderPath"/>.
    /// Existing files are never overwritten: a Windows-style " (1)" suffix is added.
    /// </summary>
    public static async Task<AssetImportResult> ImportAsync(IReadOnlyList<IStorageItem> items,
        string destinationFolderPath)
    {
        List<string> errors = [];
        int imported = 0;
        int skipped = 0;

        if (items.Count == 0)
        {
            errors.Add("The drop did not contain any files or folders.");
            return new AssetImportResult(imported, skipped, errors);
        }

        if (!AssetDatabase.IsAssetFolderPath(destinationFolderPath))
        {
            errors.Add("Files can only be imported into the project's Assets folder.");
            return new AssetImportResult(imported, skipped, errors);
        }

        string destinationFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationFolderPath));

        foreach (IStorageItem item in items)
        {
            try
            {
                bool copied = item switch
                {
                    IStorageFolder folder => await ImportFolderAsync(folder, destinationFolder),
                    IStorageFile file => await ImportFileAsync(file, destinationFolder),
                    _ => false,
                };

                if (copied) imported++;
                else skipped++;
            }
            catch (Exception ex)
            {
                errors.Add($"{item.Name}: {ex.Message}");
                Debug.Error($"Asset import: failed to import '{item.Name}'", ex);
            }
        }

        if (imported > 0)
        {
            // The watcher debounces to one folder at a time, and a copied tree can add
            // files in many nested folders at once. Scan the whole tree explicitly so
            // every new file gets metadata before the drop handler returns.
            AssetDatabase.RefreshFolderTree(destinationFolder);
        }

        Debug.Info($"Asset import: {imported} item(s) into '{destinationFolder}', {skipped} skipped, " +
                   $"{errors.Count} error(s)");

        return new AssetImportResult(imported, skipped, errors);
    }

    /// <summary>
    /// Saves an image dragged from a browser (or another app that exposes a bitmap
    /// rather than a file) as an imported PNG texture.
    /// </summary>
    public static AssetImportResult ImportBitmap(Bitmap bitmap, string destinationFolderPath)
    {
        if (!AssetDatabase.IsAssetFolderPath(destinationFolderPath))
        {
            return new AssetImportResult(0, 0,
                ["Images can only be imported into the project's Assets folder."]);
        }

        string destinationFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationFolderPath));
        try
        {
            string targetPath = GetUniquePath(destinationFolder, "imported-image.png", isDirectory: false);
            bitmap.Save(targetPath, (int?)null);
            AssetDatabase.RefreshFolderTree(destinationFolder);
            Debug.Info($"Asset import: saved dragged image as '{targetPath}'");
            return new AssetImportResult(1, 0, []);
        }
        catch (Exception ex)
        {
            Debug.Error("Asset import: failed to save dragged image", ex);
            return new AssetImportResult(0, 0, [ex.Message]);
        }
    }

    private static async Task<bool> ImportFileAsync(IStorageFile file, string destinationFolder)
    {
        string fileName = SanitizeFileName(file.Name);
        if (string.IsNullOrEmpty(fileName) || fileName.EndsWith(MetadataExtension, StringComparison.OrdinalIgnoreCase))
            return false;

        string targetPath = GetUniquePath(destinationFolder, fileName, isDirectory: false);
        string? localPath = TryGetLocalPath(file);
        if (localPath != null && File.Exists(localPath))
        {
            // DSDF models go through the validating importer so a malformed file never
            // becomes project content; it also reuses an identical existing copy.
            if (fileName.EndsWith(".dsdf", StringComparison.OrdinalIgnoreCase))
            {
                DsdfAssetImportResult result = await DsdfAssetImport.ImportToFolderAsync(
                    localPath, destinationFolder, refreshDatabase: false);
                if (!result.Success)
                    throw new IOException(result.Error ?? "The DSDF model could not be imported.");
                return result.Copied;
            }

            await Task.Run(() => File.Copy(localPath, targetPath, overwrite: false));
        }
        else
        {
            await using Stream input = await file.OpenReadAsync();
            await using FileStream output = new(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await input.CopyToAsync(output);
        }
        return true;
    }

    private static async Task<bool> ImportFolderAsync(IStorageFolder folder, string destinationFolder)
    {
        string folderName = SanitizeFileName(folder.Name);
        if (string.IsNullOrEmpty(folderName) || folderName.EndsWith(MetadataExtension, StringComparison.OrdinalIgnoreCase))
            return false;

        string? localPath = TryGetLocalPath(folder);
        if (localPath != null && Directory.Exists(localPath))
        {
            string sourcePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localPath));
            if (IsSameOrChildPath(sourcePath, destinationFolder))
            {
                Debug.Warning($"Asset import: refusing to copy '{sourcePath}' into itself.");
                return false;
            }

            string targetPath = GetUniquePath(destinationFolder, folderName, isDirectory: true);
            await Task.Run(() => CopyDirectory(sourcePath, targetPath));
            return true;
        }

        string virtualTargetPath = GetUniquePath(destinationFolder, folderName, isDirectory: true);
        await CopyStorageFolderAsync(folder, virtualTargetPath);
        return true;
    }

    /// <summary>
    /// Recursively copies a local folder, skipping metadata so imported files always
    /// receive new GUIDs from this project rather than reusing another project's.
    /// </summary>
    private static void CopyDirectory(string sourceDirectory, string destinationDirectory)
    {
        Directory.CreateDirectory(destinationDirectory);

        foreach (string sourceFile in Directory.EnumerateFiles(sourceDirectory))
        {
            string fileName = Path.GetFileName(sourceFile);
            if (fileName.EndsWith(MetadataExtension, StringComparison.OrdinalIgnoreCase)) continue;

            File.Copy(sourceFile, Path.Combine(destinationDirectory, fileName), overwrite: false);
        }

        foreach (string sourceSubdirectory in Directory.EnumerateDirectories(sourceDirectory))
        {
            try
            {
                FileAttributes attributes = File.GetAttributes(sourceSubdirectory);
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
            }
            catch (Exception ex)
            {
                Debug.Warning($"Asset import: skipping unreadable folder '{sourceSubdirectory}'", ex);
                continue;
            }

            string directoryName = Path.GetFileName(sourceSubdirectory);
            CopyDirectory(sourceSubdirectory, Path.Combine(destinationDirectory, directoryName));
        }
    }

    /// <summary>
    /// Copies a storage-provider folder that has no local path (for example a folder
    /// exposed by a browser) by streaming its items.
    /// </summary>
    private static async Task CopyStorageFolderAsync(IStorageFolder sourceFolder, string destinationDirectory)
    {
        Directory.CreateDirectory(destinationDirectory);

        await foreach (IStorageItem child in sourceFolder.GetItemsAsync())
        {
            string childName = SanitizeFileName(child.Name);
            if (string.IsNullOrEmpty(childName) ||
                childName.EndsWith(MetadataExtension, StringComparison.OrdinalIgnoreCase))
                continue;

            if (child is IStorageFolder childFolder)
            {
                string target = GetUniquePath(destinationDirectory, childName, isDirectory: true);
                await CopyStorageFolderAsync(childFolder, target);
            }
            else if (child is IStorageFile childFile)
            {
                string target = GetUniquePath(destinationDirectory, childName, isDirectory: false);
                await using Stream input = await childFile.OpenReadAsync();
                await using FileStream output = new(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await input.CopyToAsync(output);
            }
        }
    }

    /// <summary>
    /// Returns a destination path that does not collide with an existing file or folder,
    /// appending " (1)", " (2)", ... before the extension.
    /// </summary>
    internal static string GetUniquePath(string destinationFolder, string fileName, bool isDirectory)
    {
        string candidate = Path.Combine(destinationFolder, fileName);
        if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;

        string stem = isDirectory ? fileName : Path.GetFileNameWithoutExtension(fileName);
        string extension = isDirectory ? string.Empty : Path.GetExtension(fileName);

        for (int index = 1; index < 10000; index++)
        {
            candidate = Path.Combine(destinationFolder, $"{stem} ({index}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }

        throw new IOException($"Could not find a free name for '{fileName}'.");
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;

        // Browser-provided names can contain separators or other characters that are
        // invalid on Windows. Keep only a leaf name without invalid filename chars.
        string leaf = Path.GetFileName(name.Trim());
        foreach (char invalid in Path.GetInvalidFileNameChars())
            leaf = leaf.Replace(invalid.ToString(), string.Empty);

        return leaf.Trim();
    }

    private static string? TryGetLocalPath(IStorageItem item)
    {
        try
        {
            Uri path = item.Path;
            return path.IsFile ? path.LocalPath : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsSameOrChildPath(string root, string path)
    {
        string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (string.Equals(normalizedRoot, normalizedPath, StringComparison.OrdinalIgnoreCase)) return true;
        return normalizedPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    }
}
