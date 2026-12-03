//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Projects;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace DivisionEngine.Editor;

/// <summary>
/// Temporary copy of a project asset used as the file payload when dragging out of
/// the assets window. Explorer can then copy (or even move) the staged item without
/// touching the project file, and folder exports do not leak engine-side
/// <c>.divmeta</c> files. Files are hard-linked when possible, so staging is cheap.
/// </summary>
internal sealed class AssetExportStage : IDisposable
{
    private const string MetadataExtension = ".divmeta";

    private readonly string? stagingRoot;

    private AssetExportStage(string? stagedPath, string? stagingRoot)
    {
        StagedPath = stagedPath;
        this.stagingRoot = stagingRoot;
    }

    /// <summary>
    /// Path passed to the storage provider / drag payload, or null when staging failed
    /// and the caller should fall back to the original project path.
    /// </summary>
    public string? StagedPath { get; }

    public static async Task<AssetExportStage> CreateAsync(string sourcePath, bool isFolder)
    {
        if (string.IsNullOrWhiteSpace(sourcePath)) return new AssetExportStage(null, null);

        string? root = null;
        try
        {
            string baseDirectory = ProjectManager.IsCurrentLoaded
                ? Path.Combine(ProjectManager.CurrentProjectPath!, ".division-drag")
                : Path.Combine(Path.GetTempPath(), "DivisionEngine", ".division-drag");

            root = Path.Combine(baseDirectory, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);

            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(sourcePath));
            string stagedPath = Path.Combine(root, name);

            await Task.Run(() =>
            {
                if (isFolder) StageDirectory(sourcePath, stagedPath);
                else LinkOrCopy(sourcePath, stagedPath);
            });

            return new AssetExportStage(stagedPath, root);
        }
        catch (Exception ex)
        {
            Debug.Warning($"Assets window: could not stage '{sourcePath}' for external drag", ex);
            if (root != null) TryDeleteDirectory(root);
            return new AssetExportStage(null, null);
        }
    }

    /// <summary>
    /// Recursively mirrors a project folder into the staging area, excluding engine
    /// metadata files and never following directory junctions/symlinks.
    /// </summary>
    private static void StageDirectory(string sourceDirectory, string stagedDirectory)
    {
        Directory.CreateDirectory(stagedDirectory);

        foreach (string sourceFile in Directory.EnumerateFiles(sourceDirectory))
        {
            string fileName = Path.GetFileName(sourceFile);
            if (fileName.EndsWith(MetadataExtension, StringComparison.OrdinalIgnoreCase)) continue;

            LinkOrCopy(sourceFile, Path.Combine(stagedDirectory, fileName));
        }

        foreach (string sourceSubdirectory in Directory.EnumerateDirectories(sourceDirectory))
        {
            FileAttributes attributes = File.GetAttributes(sourceSubdirectory);
            if ((attributes & FileAttributes.ReparsePoint) != 0) continue;

            StageDirectory(sourceSubdirectory,
                Path.Combine(stagedDirectory, Path.GetFileName(sourceSubdirectory)));
        }
    }

    private static void LinkOrCopy(string sourcePath, string stagedPath)
    {
        if (OperatingSystem.IsWindows() && CreateHardLinkW(stagedPath, sourcePath, IntPtr.Zero)) return;

        File.Copy(sourcePath, stagedPath, overwrite: false);
    }

    public void Dispose()
    {
        if (stagingRoot == null) return;

        TryDeleteDirectory(stagingRoot);

        try
        {
            string? parent = Path.GetDirectoryName(stagingRoot);
            if (parent != null && Directory.Exists(parent) &&
                Directory.GetFileSystemEntries(parent).Length == 0)
                Directory.Delete(parent);
        }
        catch (Exception ex)
        {
            Debug.Warning("Assets window: could not remove the drag staging parent folder", ex);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex)
        {
            // Explorer may still hold a staged moved item open briefly; leaving one
            // temporary folder behind is harmless and better than failing the drag.
            Debug.Warning($"Assets window: could not clean up drag staging folder '{path}'", ex);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName,
        IntPtr lpSecurityAttributes);
}
