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

        // Additive: the previous worlds stay loaded, so their selection and undo history
        // are still valid. No global reset here.
        return true;
    }

    /// <summary>
    /// Makes a loaded world the active one. A disabled world is re-enabled first; the eye
    /// is the only way to keep a world out of the render/simulation set, not a way to make
    /// an invisible active world.
    /// </summary>
    public static void ActivateWorld(World world)
    {
        if (!WorldManager.IsWorldLoaded(world)) return;
        if (!world.Enabled) WorldManager.SetWorldEnabled(world, true);
        WorldManager.SetActiveWorld(world);

        if (ProjectManager.IsCurrentLoaded) ProjectManager.SaveCurrentProject();
    }

    /// <summary>
    /// Enables or disables a loaded world. Disabling the active world activates the next
    /// enabled world; a disabled world stays loaded and editable.
    /// </summary>
    public static void SetWorldEnabled(World world, bool enabled)
    {
        if (!WorldManager.IsWorldLoaded(world)) return;
        WorldManager.SetWorldEnabled(world, enabled);

        if (ProjectManager.IsCurrentLoaded) ProjectManager.SaveCurrentProject();
    }

    /// <summary>
    /// Saves and closes one loaded world, discarding editor state that pointed at it.
    /// </summary>
    /// <param name="world">World to close</param>
    /// <param name="error">Reason it was not closed</param>
    /// <returns>Whether the world is no longer loaded</returns>
    public static bool CloseWorld(World world, out string? error)
    {
        if (!ProjectManager.CloseWorld(world, out error)) return false;

        UndoManager.DiscardWorld(world);
        if (ReferenceEquals(Selection.EntityWorld, world)) Selection.Clear();

        // Keep an asset selection intact; the Properties window's WorldsChanged handler
        // refreshes its world Load/Unload action. Otherwise show the still-selected entity
        // or the newly active world.
        if (Selection.SelectedType == SelectionType.Entity)
        {
            if (Selection.EntityWorld is { } selectedWorld &&
                WorldManager.IsWorldLoaded(selectedWorld))
            {
                PropertiesWindow.LoadEntityComponents(Selection.Entity);
            }
            else
            {
                PropertiesWindow.LoadWorldData(WorldManager.CurrentWorld);
            }
        }
        else if (Selection.SelectedType != SelectionType.Asset)
        {
            PropertiesWindow.LoadWorldData(WorldManager.CurrentWorld);
        }
        // A locked inspector pinned to the closed world must revalidate to its missing-target
        // placeholder instead of continuing to show cards from a world that is no longer live.
        PropertiesWindow.RefreshLockedWindows();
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
