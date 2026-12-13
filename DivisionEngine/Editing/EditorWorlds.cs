//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Controls;
using DivisionEngine.Editor.Undo;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Assets;
using DivisionEngine.Serialization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace DivisionEngine.Editor;

/// <summary>
/// Editor-side world actions shared by the Assets window, the File menu and asset
/// double-clicks: create a new world asset, and open one as the live world.
/// </summary>
internal static class EditorWorlds
{
    /// <summary>
    /// Asks for a name and creates a new world in <paramref name="folderPath"/>, then opens
    /// it as the live world.
    /// </summary>
    /// <param name="owner">Window the name dialog belongs to</param>
    /// <param name="folderPath">Folder to create the world in; falls back to Assets/Worlds</param>
    /// <returns>Whether a world was created and opened</returns>
    public static async Task<bool> CreateWorldInteractiveAsync(Window owner, string? folderPath)
    {
        if (!ProjectManager.IsCurrentLoaded)
        {
            Debug.Warning("Cannot create a world: no project is loaded");
            return false;
        }

        string targetFolder = ResolveFolder(folderPath);
        string relativeFolder = ProjectManager.CurrentProjectPath == null
            ? WorldStore.FolderName
            : Path.GetRelativePath(ProjectManager.CurrentProjectPath, targetFolder);

        WorldNameDialog dialog = new(relativeFolder, GetExistingWorldNames(targetFolder));
        string? name = await dialog.ShowDialog<string?>(owner);
        if (string.IsNullOrWhiteSpace(name)) return false;

        if (!CreateWorld(targetFolder, name, out string? error))
        {
            Debug.Error($"Could not create world '{name}': {error}");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Creates a world asset from the starter scene and opens it.
    /// </summary>
    /// <param name="folderPath">Folder to create the world in; falls back to Assets/Worlds</param>
    /// <param name="worldName">File name of the new world, without the extension</param>
    /// <param name="error">Reason the world was not created or opened</param>
    /// <returns>Whether the world was created and opened</returns>
    public static bool CreateWorld(string? folderPath, string worldName, out string? error)
    {
        error = null;
        if (!ProjectManager.IsCurrentLoaded || ProjectManager.CurrentProjectPath == null)
        {
            error = "No project is loaded.";
            return false;
        }

        string targetFolder = ResolveFolder(folderPath);
        string name = WorldNameDialog.NormalizeName(worldName);
        string? invalid = WorldNameDialog.ValidateName(name, GetExistingWorldNames(targetFolder));
        if (invalid != null)
        {
            error = invalid;
            return false;
        }

        string fullPath = Path.Combine(targetFolder, name + WorldStore.Extension);
        string relativePath = Path.GetRelativePath(ProjectManager.CurrentProjectPath, fullPath);

        WorldData template = WorldTemplates.CreateStarterSceneData(name);
        if (!WorldStore.Create(relativePath, template))
        {
            error = $"The world file '{relativePath}' could not be created.";
            return false;
        }

        return OpenWorld(relativePath, out error);
    }

    /// <summary>
    /// Opens a world asset and resets the editor state that refers to the previous world.
    /// </summary>
    /// <param name="asset">World asset to open</param>
    /// <param name="error">Reason the world was not opened</param>
    /// <returns>Whether the world is now live</returns>
    public static bool OpenWorld(AssetMetadata asset, out string? error) =>
        OpenWorld(asset.RelativePath, out error);

    /// <summary>
    /// Opens a world file and resets the editor state that refers to the previous world.
    /// </summary>
    /// <param name="relativePath">Path of the world file, relative to the project folder</param>
    /// <param name="error">Reason the world was not opened</param>
    /// <returns>Whether the world is now live</returns>
    public static bool OpenWorld(string relativePath, out string? error)
    {
        error = null;

        // Re-opening the current world would reload it for no reason and throw away the
        // selection and undo history, so treat it as a no-op.
        World? current = WorldManager.CurrentWorld;
        if (current?.File != null &&
            string.Equals(current.File.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase))
            return true;

        if (!ProjectManager.OpenWorld(relativePath, out error)) return false;

        // Entity IDs are world-local; carrying them over would point the inspector and undo
        // stack at unrelated entities in the new world.
        UndoManager.Clear();
        Selection.Clear();
        return true;
    }

    private static string ResolveFolder(string? folderPath)
    {
        if (!string.IsNullOrWhiteSpace(folderPath) && AssetDatabase.IsAssetFolderPath(folderPath))
            return folderPath;

        string worldsFolder = WorldStore.WorldsFolder;
        Directory.CreateDirectory(worldsFolder);
        return worldsFolder;
    }

    private static List<string> GetExistingWorldNames(string folderPath)
    {
        if (!Directory.Exists(folderPath)) return [];

        return [.. Directory
            .EnumerateFiles(folderPath, "*" + WorldStore.Extension, SearchOption.TopDirectoryOnly)
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .OfType<string>()];
    }
}
