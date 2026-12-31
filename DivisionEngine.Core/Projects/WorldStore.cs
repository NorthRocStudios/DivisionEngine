//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.Projects.Assets;
using DivisionEngine.Serialization;
using System.Security.Cryptography;
using System.Text;

namespace DivisionEngine.Projects
{
    /// <summary>
    /// Stores worlds as project assets: reads and writes the <c>.wld</c> files under
    /// <c>Assets\Worlds</c>, migrates worlds saved next to the project file by older
    /// builds, and answers whether a live world still matches its file.
    /// </summary>
    public static class WorldStore
    {
        /// <summary>Asset folder, relative to the project, that holds world files.</summary>
        public const string FolderName = "Worlds";

        /// <summary>File extension of a world asset.</summary>
        public const string Extension = ".wld";

        /// <summary>Name of the world the editor starts with when no project is loaded.</summary>
        public const string DefaultWorldName = "default";

        private static bool listeningForAssets;

        /// <summary>
        /// Absolute path of the project's world folder.
        /// </summary>
        /// <exception cref="InvalidOperationException">No project is loaded.</exception>
        public static string WorldsFolder => Path.Combine(
            ProjectManager.CurrentProjectPath
                ?? throw new InvalidOperationException("World Store: No project loaded"),
            "Assets", FolderName);

        /// <summary>
        /// Path of a new world file, relative to the project folder.
        /// </summary>
        /// <param name="worldName">World name to derive the file name from</param>
        public static string GetRelativePath(string worldName) =>
            Path.Combine("Assets", FolderName, FileNameFor(worldName) + Extension);

        /// <summary>
        /// Reads and deserializes a world file.
        /// </summary>
        /// <param name="relativePath">Path relative to the project folder</param>
        /// <returns>The stored world data, or null when the file is missing or unreadable</returns>
        public static WorldData? Read(string relativePath)
        {
            if (!ProjectManager.IsCurrentLoaded) return null;

            try
            {
                string fullPath = Path.Combine(ProjectManager.CurrentProjectPath!, relativePath);
                if (!File.Exists(fullPath)) return null;

                WorldData? data = Deserialize.Default<WorldData>(File.ReadAllText(fullPath));
                if (data == null) return null;

                data.Entities ??= [];
                return data;
            }
            catch (Exception ex)
            {
                Debug.Error($"World Store: could not read world '{relativePath}'", ex);
                return null;
            }
        }

        /// <summary>
        /// Finds the world a project should open: the world it had open last, otherwise
        /// <c>default.wld</c>, otherwise the first world asset.
        /// </summary>
        /// <param name="relativePath">Path of the world that was read, relative to the project</param>
        /// <returns>The world data, or null when the project has no world files</returns>
        public static WorldData? ReadProjectWorld(out string? relativePath)
        {
            relativePath = null;
            if (!ProjectManager.IsCurrentLoaded) return null;

            string? active = ProjectManager.CurrentProjectData?.ActiveWorld;
            if (!string.IsNullOrWhiteSpace(active))
            {
                WorldData? activeData = Read(active);
                if (activeData != null)
                {
                    relativePath = active;
                    return activeData;
                }

                Debug.Warning($"World Store: the project's active world '{active}' could not be read; " +
                              "opening another world instead.");
            }

            AssetMetadata? chosen = AssetDatabase.GetAssetMetadataByPath(GetRelativePath(DefaultWorldName));
            chosen ??= AssetDatabase.GetAssetsByType(AssetType.World)
                .OrderBy(asset => asset.FileName, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (chosen == null) return null;

            WorldData? data = Read(chosen.RelativePath);
            if (data != null) relativePath = chosen.RelativePath;
            return data;
        }

        /// <summary>
        /// Reads the project's saved world set. Falls back to the single active/default
        /// world for projects written before additive worlds existed.
        /// </summary>
        /// <param name="activeRelativePath">Path of the world that should be active</param>
        /// <returns>Entries in load order; empty when the project has no readable worlds</returns>
        public static List<ProjectWorldEntry> ReadProjectWorldEntries(out string? activeRelativePath)
        {
            activeRelativePath = null;
            if (!ProjectManager.IsCurrentLoaded) return [];

            List<ProjectWorldEntry> entries = [];
            foreach (ProjectWorldEntry saved in ProjectManager.CurrentProjectData?.LoadedWorlds ?? [])
            {
                if (string.IsNullOrWhiteSpace(saved.RelativePath)) continue;

                string fullPath = Path.Combine(ProjectManager.CurrentProjectPath!, saved.RelativePath);
                if (!File.Exists(fullPath))
                {
                    Debug.Warning($"World Store: loaded world '{saved.RelativePath}' is missing; skipping it.");
                    continue;
                }

                entries.Add(new ProjectWorldEntry
                {
                    RelativePath = saved.RelativePath,
                    Enabled = saved.Enabled,
                });
            }

            if (entries.Count == 0)
            {
                WorldData? fallback = ReadProjectWorld(out string? fallbackPath);
                if (fallback != null && fallbackPath != null)
                {
                    entries.Add(new ProjectWorldEntry
                    {
                        RelativePath = fallbackPath,
                        Enabled = true,
                    });
                }

                activeRelativePath = fallbackPath;
                return entries;
            }

            string? savedActive = ProjectManager.CurrentProjectData?.ActiveWorld;
            if (!string.IsNullOrWhiteSpace(savedActive) &&
                entries.Any(entry => string.Equals(entry.RelativePath, savedActive,
                    StringComparison.OrdinalIgnoreCase)))
            {
                activeRelativePath = savedActive;
            }
            else
            {
                activeRelativePath = entries.FirstOrDefault(entry => entry.Enabled)?.RelativePath;
                activeRelativePath ??= entries[0].RelativePath;
            }

            return entries;
        }

        /// <summary>
        /// Records the file a freshly loaded world came from and marks it as saved.
        /// </summary>
        /// <param name="world">World that was loaded</param>
        /// <param name="relativePath">Path of the file, relative to the project</param>
        public static void Bind(World world, string relativePath)
        {
            world.File = new WorldFile
            {
                RelativePath = relativePath,
                AssetId = AssetDatabase.GetAssetMetadataByPath(relativePath)?.ID,
                SavedVersion = ComputeVersion(world),
            };
        }

        /// <summary>
        /// Writes a new world file from serialized data, without making it current.
        /// </summary>
        /// <param name="relativePath">Path of the new file, relative to the project folder</param>
        /// <param name="worldData">Content of the new world</param>
        /// <returns>Whether the file was written</returns>
        public static bool Create(string relativePath, WorldData worldData)
        {
            if (!ProjectManager.IsCurrentLoaded)
            {
                Debug.Warning("World Store: cannot create a world without a loaded project.");
                return false;
            }

            if (string.IsNullOrWhiteSpace(relativePath) || !IsAssetPath(relativePath))
            {
                Debug.Warning($"World Store: world path '{relativePath}' must be inside the project Assets folder.");
                return false;
            }

            try
            {
                string fullPath = Path.Combine(ProjectManager.CurrentProjectPath!, relativePath);
                if (File.Exists(fullPath))
                {
                    Debug.Warning($"World Store: '{relativePath}' already exists; it was not replaced.");
                    return false;
                }

                worldData.FormatVersion = WorldData.CurrentFormatVersion;
                WriteAtomic(fullPath, Serialize.Default(worldData));
                RegisterAsset(relativePath);

                Debug.Info($"World Store: created '{relativePath}'");
                return true;
            }
            catch (Exception ex)
            {
                Debug.Error($"World Store: failed to create world '{relativePath}'", ex);
                return false;
            }
        }

        /// <summary>
        /// Writes a world to its asset file, creating the default location when the world
        /// has never been saved.
        /// </summary>
        /// <param name="world">World to save</param>
        /// <returns>Whether the world was written</returns>
        public static bool Save(World world)
        {
            if (!ProjectManager.IsCurrentLoaded)
            {
                Debug.Warning($"World Store: cannot save '{world.Name}' without a loaded project.");
                return false;
            }

            try
            {
                string relativePath = ResolvePath(world);
                string fullPath = Path.Combine(ProjectManager.CurrentProjectPath!, relativePath);
                WorldData worldData = new(world)
                {
                    FormatVersion = WorldData.CurrentFormatVersion,
                };
                string serialized = Serialize.Default(worldData);

                WriteAtomic(fullPath, serialized);

                world.File = new WorldFile
                {
                    RelativePath = relativePath,
                    SavedVersion = ComputeVersion(world),
                };

                RegisterAsset(relativePath);
                world.File.AssetId = AssetDatabase.GetAssetMetadataByPath(relativePath)?.ID;

                Debug.Info($"World Store: saved '{relativePath}'");
                return true;
            }
            catch (Exception ex)
            {
                Debug.Error($"World Store: failed to save world '{world.Name}'", ex);
                return false;
            }
        }

        /// <summary>
        /// Whether a live world differs from the version that was last loaded or saved.
        /// A world that has never been saved (including the editor's default world with no
        /// project) always counts as unsaved.
        /// </summary>
        /// <param name="world">World to check</param>
        public static bool HasUnsavedChanges(World world)
        {
            WorldFile? file = world.File;
            if (file == null ||
                string.IsNullOrEmpty(file.RelativePath) ||
                string.IsNullOrEmpty(file.SavedVersion) ||
                !ProjectManager.IsCurrentLoaded) return true;

            string fullPath = Path.Combine(ProjectManager.CurrentProjectPath!, file.RelativePath);
            if (!File.Exists(fullPath)) return true;

            return !MatchesSavedVersion(world);
        }

        /// <summary>
        /// Whether the live world still serializes to the version that was loaded or saved.
        /// Unlike <see cref="HasUnsavedChanges"/> this ignores whether the file itself is
        /// present, which matters while an asset move or rename is being applied.
        /// </summary>
        private static bool MatchesSavedVersion(World world)
        {
            WorldFile? file = world.File;
            if (file == null || string.IsNullOrEmpty(file.SavedVersion)) return false;

            return string.Equals(file.SavedVersion, ComputeVersion(world), StringComparison.Ordinal);
        }

        /// <summary>
        /// Moves world files written next to the project file by older builds into
        /// <c>Assets\Worlds</c>. Each file is copied, verified, and only then removed from
        /// the project root.
        /// </summary>
        /// <returns>Number of world files moved</returns>
        public static int MigrateLegacyWorlds()
        {
            if (!ProjectManager.IsCurrentLoaded) return 0;

            string projectPath = ProjectManager.CurrentProjectPath!;
            string[] legacyFiles;
            try
            {
                legacyFiles = Directory.GetFiles(projectPath, "*" + Extension, SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex)
            {
                Debug.Warning("World Store: could not look for legacy world files", ex);
                return 0;
            }

            if (legacyFiles.Length == 0) return 0;

            string folder = WorldsFolder;
            Directory.CreateDirectory(folder);
            int migrated = 0;

            foreach (string source in legacyFiles)
            {
                string fileName = Path.GetFileName(source);
                string destination = Path.Combine(folder, fileName);

                if (File.Exists(destination))
                {
                    Debug.Warning($"World Store: '{fileName}' stays next to the project file because " +
                                  $"a world with that name already exists in Assets\\{FolderName}.");
                    continue;
                }

                try
                {
                    File.Copy(source, destination, overwrite: false);
                    if (!SameContents(source, destination))
                    {
                        File.Delete(destination);
                        Debug.Warning($"World Store: the copy of '{fileName}' could not be verified; " +
                                      "the original was kept.");
                        continue;
                    }

                    File.Delete(source);
                    migrated++;
                    Debug.Info($"World Store: moved '{fileName}' into Assets\\{FolderName}");
                }
                catch (Exception ex)
                {
                    Debug.Warning($"World Store: could not move '{fileName}' into Assets\\{FolderName}", ex);
                }
            }

            if (migrated > 0) AssetDatabase.RefreshFolderTree(folder);
            return migrated;
        }

        /// <summary>
        /// Starts listening for asset moves and renames so an open world follows its file
        /// when the file is moved or renamed in the Assets window.
        /// </summary>
        public static void AttachAssetNotifications()
        {
            if (listeningForAssets) return;
            AssetDatabase.AssetChanged += OnAssetChanged;
            listeningForAssets = true;
        }

        /// <summary>Stops listening for asset moves and renames.</summary>
        public static void DetachAssetNotifications()
        {
            if (!listeningForAssets) return;
            AssetDatabase.AssetChanged -= OnAssetChanged;
            listeningForAssets = false;
        }

        private static void OnAssetChanged(AssetMetadata asset, AssetChangeKind kind)
        {
            if (asset.Type != AssetType.World) return;
            if (kind is not (AssetChangeKind.Moved or AssetChangeKind.Renamed)) return;

            List<World> worlds = [.. WorldManager.LoadedWorlds];
            if (WorldManager.CurrentWorld != null && !worlds.Contains(WorldManager.CurrentWorld))
                worlds.Add(WorldManager.CurrentWorld);

            foreach (World world in worlds)
            {
                if (world.File == null) continue;
                if (!string.Equals(world.File.AssetId, asset.ID, StringComparison.Ordinal)) continue;

                // A move or rename is metadata, not an edit: when the world matched its file
                // before the change, it must still match afterwards. The stored Name field in
                // the file follows the file name, so the fingerprint is refreshed after the
                // world takes its new name.
                bool matchedSavedVersion = MatchesSavedVersion(world);
                string oldRelativePath = world.File.RelativePath;

                world.File.RelativePath = asset.RelativePath;

                string newName = Path.GetFileNameWithoutExtension(asset.FileName);
                if (!string.Equals(world.Name, newName, StringComparison.Ordinal))
                    WorldManager.RenameWorld(world, newName);

                if (matchedSavedVersion) world.File.SavedVersion = ComputeVersion(world);

                FollowProjectEntry(oldRelativePath, asset.RelativePath);
                Debug.Info($"World Store: world '{world.Name}' follows its asset to '{asset.RelativePath}'");
            }
        }

        private static void FollowProjectEntry(string oldRelativePath, string newRelativePath)
        {
            DivisionProject? project = ProjectManager.CurrentProjectData;
            if (project == null) return;

            foreach (ProjectWorldEntry entry in project.LoadedWorlds)
            {
                if (string.Equals(entry.RelativePath, oldRelativePath, StringComparison.OrdinalIgnoreCase))
                    entry.RelativePath = newRelativePath;
            }

            if (string.Equals(project.ActiveWorld, oldRelativePath, StringComparison.OrdinalIgnoreCase))
                project.ActiveWorld = newRelativePath;
        }

        private static string ResolvePath(World world)
        {
            string? relativePath = world.File?.RelativePath;
            if (!string.IsNullOrWhiteSpace(relativePath) && IsAssetPath(relativePath))
                return relativePath;

            return GetRelativePath(world.Name);
        }

        private static bool IsAssetPath(string relativePath) =>
            relativePath.Replace('/', '\\').StartsWith("Assets\\", StringComparison.OrdinalIgnoreCase);

        private static string FileNameFor(string worldName)
        {
            string name = worldName.Trim();
            foreach (char invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
            return name.Length == 0 ? DefaultWorldName : name;
        }

        /// <summary>
        /// Writes through a sibling temp file outside Assets, then moves it over the target,
        /// so an interrupted save cannot truncate the previous world. The temp file lives in
        /// the project root because the asset database watches everything under Assets.
        /// </summary>
        private static void WriteAtomic(string fullPath, string contents)
        {
            string directory = Path.GetDirectoryName(fullPath)
                ?? throw new InvalidOperationException($"World Store: '{fullPath}' has no folder.");
            Directory.CreateDirectory(directory);

            string tempPath = Path.Combine(ProjectManager.CurrentProjectPath!, $".{Guid.NewGuid():N}.world.tmp");
            try
            {
                File.WriteAllText(tempPath, contents);
                File.Move(tempPath, fullPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); }
                    catch (Exception ex) { Debug.Warning($"World Store: could not delete temp file '{tempPath}'", ex); }
                }
            }
        }

        private static void RegisterAsset(string relativePath)
        {
            try
            {
                string fullPath = Path.Combine(ProjectManager.CurrentProjectPath!, relativePath);
                string? folder = Path.GetDirectoryName(fullPath);
                if (folder != null && Directory.Exists(folder)) AssetDatabase.RefreshFolder(folder);
            }
            catch (Exception ex)
            {
                Debug.Warning($"World Store: could not register '{relativePath}' with the asset database", ex);
            }
        }

        private static bool SameContents(string first, string second)
        {
            FileInfo firstInfo = new(first);
            FileInfo secondInfo = new(second);
            if (firstInfo.Length != secondInfo.Length) return false;

            using FileStream firstStream = File.OpenRead(first);
            using FileStream secondStream = File.OpenRead(second);
            return SHA256.HashData(firstStream).AsSpan().SequenceEqual(SHA256.HashData(secondStream));
        }

        private static string ComputeVersion(World world)
        {
            WorldData data = new(world);

            // The editor camera system switches scene cameras on and off as the viewport
            // enters and leaves play mode. That flag belongs to the editor session, so it
            // must not put an otherwise untouched world in the unsaved state.
            foreach (EntityData entity in data.Entities)
            {
                foreach (ComponentData component in entity.Components)
                {
                    if (component.TypeName == typeof(Camera).FullName &&
                        component.Properties.ContainsKey(nameof(Camera.isActive)))
                        component.Properties[nameof(Camera.isActive)] = bool.FalseString;
                }
            }

            return Fingerprint(Serialize.Default(data));
        }

        private static string Fingerprint(string text) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
