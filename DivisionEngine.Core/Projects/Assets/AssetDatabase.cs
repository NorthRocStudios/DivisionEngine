//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System.Reflection;
using System.Text.Json;

namespace DivisionEngine.Projects.Assets
{
    /// <summary>
    /// Result of an asset move request.
    /// </summary>
    /// <param name="Success">Whether the request is valid. A move to the current folder succeeds without doing anything.</param>
    /// <param name="Moved">Whether a file was actually moved.</param>
    /// <param name="Error">Human-readable reason when <paramref name="Success"/> is false.</param>
    public readonly record struct AssetMoveResult(bool Success, bool Moved, string? Error)
    {
        /// <summary>A successful request. <paramref name="moved"/> is false for a same-folder no-op.</summary>
        public static AssetMoveResult Ok(bool moved) => new(true, moved, null);

        /// <summary>A rejected request.</summary>
        public static AssetMoveResult Fail(string error) => new(false, false, error);
    }

    /// <summary>
    /// Result of an asset rename request.
    /// </summary>
    /// <param name="Success">Whether the rename was applied</param>
    /// <param name="Error">Human-readable reason when <paramref name="Success"/> is false</param>
    public readonly record struct AssetRenameResult(bool Success, string? Error)
    {
        /// <summary>A successful rename (including a same-name no-op).</summary>
        public static AssetRenameResult Ok() => new(true, null);

        /// <summary>A rejected rename.</summary>
        public static AssetRenameResult Fail(string error) => new(false, error);
    }

    /// <summary>
    /// What happened to one asset, as reported by <see cref="AssetDatabase.AssetChanged"/>.
    /// </summary>
    public enum AssetChangeKind
    {
        Added,
        Updated,
        Removed,
        Moved,
        Renamed,
    }

    /// <summary>
    /// Manages the asset database for the currently loaded project.
    /// </summary>
    public static class AssetDatabase
    {
        // Database variables
        private static readonly JsonSerializerOptions jsonSerializerOptions =
            new JsonSerializerOptions { WriteIndented = true };

        // Metadata of assets whose file disappeared, keyed by (size, last-write ticks). If a
        // file with the same signature shows up under a new name (rename or move within this
        // refresh) its metadata is adopted again, keeping the GUID - and therefore every
        // AssetRef that points at the asset - valid.
        private static readonly Dictionary<(long Size, long Ticks), AssetMetadata> orphanPool = [];

        // File watching
        private static FileSystemWatcher? watcher;
        private static Timer? debounceTimer;
        private static readonly HashSet<string> pendingFoldersToRefresh = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Lock pendingFoldersLock = new();
        private static DateTime watcherStartedUtc;
        private static DateTime watcherSuppressUntilUtc;
        // Thread that started the watcher (the UI thread): refreshes are marshalled back to it
        // so Folders/AllAssetsByID are never mutated from a thread-pool callback.
        private static SynchronizationContext? refreshContext;

        /// <summary>
        /// Contains all the folder metadatas.
        /// </summary>
        public  static Dictionary<string, FolderMetadata> Folders { get; private set; } = []; // Key = relative folder path

        /// <summary>
        /// Contains all the asset metadatas.
        /// </summary>
        public static Dictionary<string, AssetMetadata> AllAssetsByID { get; private set; } = []; // Master GUID

        /// <summary>
        /// Called when an assets folder is changed.
        /// </summary>
        /// <remarks>Path of folder that changed, not currently used</remarks>
        public static event Action<string>? FolderChanged;

        /// <summary>
        /// Called when the asset database is modified.
        /// </summary>
        public static event Action? AssetsUpdated;

        /// <summary>
        /// Called once for each individual asset that is added, changed, removed, moved or
        /// renamed. Subscribers that care about particular asset types (the script pipeline
        /// only recompiles for scripts) should use this instead of the coarser
        /// <see cref="AssetsUpdated"/> and <see cref="FolderChanged"/> pair.
        /// </summary>
        public static event Action<AssetMetadata, AssetChangeKind>? AssetChanged;

        /// <summary>
        /// Called after an asset file has been moved to another folder, with its GUID.
        /// </summary>
        public static event Action<string>? AssetMoved;

        /// <summary>
        /// Called after an asset file has been renamed in place, with its GUID.
        /// </summary>
        public static event Action<string>? AssetRenamed;

        /// <summary>
        /// Current project path, if loaded.
        /// </summary>
        public static string ProjectPath => ProjectManager.CurrentProjectPath
            ?? throw new InvalidOperationException("Asset Database: No project loaded");

        /// <summary>
        /// Current assets path for project.
        /// </summary>
        public static string AssetsPath => Path.Combine(ProjectPath, "Assets");

        /// <summary>
        /// Gets a path relative to the project folder.
        /// </summary>
        /// <param name="folderPath">Folder path</param>
        /// <returns>Sub path of folder</returns>
        public static string GetProjectRelativePath(string folderPath) =>
            Path.GetRelativePath(ProjectPath, folderPath);

        /// <summary>
        /// Scans all folders and loads/creates metadata.
        /// </summary>
        public static void Initialize()
        {
            AllAssetsByID.Clear();
            Folders.Clear();
            orphanPool.Clear();
            Directory.CreateDirectory(AssetsPath); // Ensures assets folder exists

            // Get all directories including root
            List<string> directories = [AssetsPath, .. Directory.GetDirectories(AssetsPath, "*", SearchOption.AllDirectories)];
            foreach (string dir in directories) ProcessFolder(dir);
            Debug.Info($"Asset Database: Loaded {AllAssetsByID.Count} assets from {Folders.Count} folders");
        }

        #region fileWatcher

        /// <summary>
        /// Called when a new project is loaded, also can be started manually.
        /// </summary>
        public static void StartFileWatcher()
        {
            if (!Directory.Exists(AssetsPath)) return;

            watcher = new FileSystemWatcher(AssetsPath)
            {
                IncludeSubdirectories = true,
                EnableRaisingEvents = true
            };
            watcherStartedUtc = DateTime.UtcNow;
            // Creating the watcher can flush queued events for files written during the
            // initial scan. Those files are already in the database; ignoring this short
            // burst avoids a redundant project-wide recompile (and world reload) on open.
            watcherSuppressUntilUtc = watcherStartedUtc.AddMilliseconds(500);

            // Simple file changed event handler
            watcher.Changed += OnWatcherEvent;
            watcher.Created += OnWatcherEvent;
            watcher.Deleted += OnWatcherEvent;
            watcher.Renamed += OnWatcherEvent;

            debounceTimer = new Timer(RefreshScheduledFolders, null, Timeout.Infinite, Timeout.Infinite);
            refreshContext = SynchronizationContext.Current;
            Debug.Info($"Asset Database: file watcher started on: {AssetsPath}");
        }

        private static void OnWatcherEvent(object sender, FileSystemEventArgs e)
        {
            if (e.FullPath.EndsWith(".divmeta", StringComparison.OrdinalIgnoreCase)) return;
            if (DateTime.UtcNow < watcherSuppressUntilUtc) return;

            // The OS can deliver queued events for files that were already on disk when
            // the watcher started (opening a project looks like every asset just changed,
            // causing an unnecessary second world reload). Those files are already part
            // of the initial database scan, so only react to genuinely newer writes.
            try
            {
                if (e.ChangeType != WatcherChangeTypes.Deleted && File.Exists(e.FullPath) &&
                    File.GetLastWriteTimeUtc(e.FullPath) < watcherStartedUtc.AddMilliseconds(-250))
                    return;
            }
            catch
            {
                // The file can disappear between the event and this check; fall through.
            }

            string? folder = Path.GetDirectoryName(e.FullPath);
            if (!string.IsNullOrEmpty(folder)) ScheduleFolderRefresh(folder);
        }

        private static void ScheduleFolderRefresh(string folderPath)
        {
            if (string.IsNullOrEmpty(folderPath)) return;
            if (folderPath.EndsWith(".divmeta", StringComparison.OrdinalIgnoreCase)) return;

            // Several files can change inside the debounce window. Keep every folder:
            // keeping only the last one silently dropped scripts created in another folder.
            lock (pendingFoldersLock) pendingFoldersToRefresh.Add(folderPath);
            debounceTimer?.Change(50, Timeout.Infinite); // Debounce timer set at 50ms
        }

        private static void RefreshScheduledFolders(object? state)
        {
            string[] folders;
            lock (pendingFoldersLock)
            {
                if (pendingFoldersToRefresh.Count == 0) return;
                folders = [.. pendingFoldersToRefresh];
                pendingFoldersToRefresh.Clear();
            }

            // This runs on a thread-pool thread while the UI thread reads the same dictionaries.
            // Marshal back to the thread that started the watcher so refreshes are serialized
            // with the UI (and with SaveAll).
            SynchronizationContext? context = refreshContext;
            foreach (string folderPath in folders)
            {
                if (context != null) context.Post(_ => RefreshFolder(folderPath), null);
                else RefreshFolder(folderPath);
            }
        }

        /// <summary>
        /// Refresh a specific folder in the project.
        /// </summary>
        /// <param name="folderPath">Folder path to refresh (global folder path)</param>
        public static void RefreshFolder(string folderPath)
        {
            if (!folderPath.StartsWith(AssetsPath)) return;
            Debug.Info($"Asset Database: Refreshing folder: {folderPath}");

            ProcessFolder(folderPath); // Only reprocess this specific folder
            FolderChanged?.Invoke(folderPath); // Notify UI to update
        }

        /// <summary>
        /// Stop the file watcher system (assets will need to be manually imported).
        /// </summary>
        public static void StopFileWatcher()
        {
            watcher?.Dispose();
            watcher = null;
            debounceTimer?.Dispose();
            debounceTimer = null;
            refreshContext = null;
            lock (pendingFoldersLock) pendingFoldersToRefresh.Clear();
        }

        #endregion fileWatcher

        private static void ProcessFolder(string folderPath)
        {
            string relativeFolder = GetProjectRelativePath(folderPath);
            string folderName = Path.GetFileName(folderPath);
            string metadataPath = Path.Combine(folderPath, folderName + ".divmeta");

            Dictionary<string, string> assetFiles = Directory.GetFiles(folderPath)
                .Where(f => !f.EndsWith(".divmeta", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase);

            string[] allMetaFiles = Directory.GetFiles(folderPath, "*.divmeta", SearchOption.TopDirectoryOnly);

            bool haveInMemory = Folders.TryGetValue(relativeFolder, out FolderMetadata? existing);
            FolderMetadata folderMeta;
            bool isNewMeta = false;

            if (haveInMemory)
            {
                // In-memory copy is the source of truth once a project is open - never
                // clobber it with a possibly-stale read from disk.
                folderMeta = existing!;
            }
            else if (File.Exists(metadataPath))
            {
                string json = File.ReadAllText(metadataPath);
                folderMeta = JsonSerializer.Deserialize<FolderMetadata>(json, jsonSerializerOptions)
                    ?? new FolderMetadata { FolderPath = relativeFolder };

                if (folderMeta.FolderPath != relativeFolder)
                    folderMeta.FolderPath = relativeFolder;

                foreach (AssetMetadata asset in folderMeta.Assets.Values)
                {
                    if (!AllAssetsByID.ContainsKey(asset.ID))
                    {
                        AllAssetsByID[asset.ID] = asset;
                        AssetsUpdated?.Invoke();
                    }
                }
            }
            else
            {
                folderMeta = new FolderMetadata { FolderPath = relativeFolder };
                isNewMeta = true;
            }

            foreach (string oldMetaFile in allMetaFiles)
            {
                if (!oldMetaFile.Equals(metadataPath, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(oldMetaFile); Debug.Info($"Deleted old metadata file: {oldMetaFile}"); }
                    catch (Exception ex) { Debug.Error($"Failed to delete old metadata file {oldMetaFile}", ex); }
                }
            }

            bool changed = isNewMeta;

            foreach (string filename in folderMeta.Assets.Keys.ToList())
            {
                if (!assetFiles.ContainsKey(filename))
                {
                    AssetMetadata asset = folderMeta.Assets[filename];
                    folderMeta.Assets.Remove(filename);
                    AllAssetsByID.Remove(asset.ID);

                    // Keep it around for rename/move detection this refresh.
                    orphanPool[(asset.FileSize, asset.LastModified.Ticks)] = asset;

                    changed = true;
                    AssetsUpdated?.Invoke();
                    AssetChanged?.Invoke(asset, AssetChangeKind.Removed);
                    Debug.Info($"Asset removed: {asset.FileName}");
                }
            }

            foreach (var kvp in assetFiles)
            {
                string filename = kvp.Key;
                DateTime lastModified = File.GetLastWriteTime(kvp.Value);

                if (folderMeta.Assets.TryGetValue(filename, out AssetMetadata? existingAsset))
                {
                    if (lastModified > existingAsset.LastModified)
                    {
                        UpdateAssetMetadata(existingAsset, kvp.Value);
                        changed = true;
                        // The script pipeline listens for this: editing an open script is a
                        // change to an existing asset, so it fires no AssetsUpdated event.
                        AssetChanged?.Invoke(existingAsset, AssetChangeKind.Updated);
                        Debug.Info($"Asset updated: {existingAsset.FileName}");
                    }
                }
                else
                {
                    // A file we have never seen may be a rename/move of one we just lost.
                    AssetMetadata? adopted = TryAdoptOrphan(kvp.Value, lastModified);
                    AssetMetadata newAsset = adopted ?? CreateAssetMetadata(kvp.Value);
                    folderMeta.Assets[filename] = newAsset;
                    AllAssetsByID[newAsset.ID] = newAsset;
                    changed = true;
                    AssetsUpdated?.Invoke();
                    AssetChanged?.Invoke(newAsset, AssetChangeKind.Added);
                    Debug.Info(adopted != null
                        ? $"Asset renamed/moved: {newAsset.FileName} (GUID preserved: {newAsset.ID})"
                        : $"Asset added: {newAsset.FileName} (GUID: {newAsset.ID})");
                }
            }

            Folders[relativeFolder] = folderMeta;

            // Persist right away so a subsequent refresh never reads stale data again.
            if (changed) SaveFolderMetadata(folderPath, folderMeta);
        }

        /// <summary>
        /// Saves all folder metadata files (called on project exit as well).
        /// </summary>
        public static void SaveAll()
        {
            // Prune folders whose directory no longer exists. Writing into them throws
            // DirectoryNotFoundException (e.g. after deleting a folder in the Assets panel),
            // which used to abort CloseProject half-way.
            List<string> missingFolders = [];

            foreach (var kvp in Folders)
            {
                string folderPath = Path.Combine(ProjectPath, kvp.Key);
                if (!Directory.Exists(folderPath))
                {
                    missingFolders.Add(kvp.Key);
                    continue;
                }
                SaveFolderMetadata(folderPath, kvp.Value);
            }

            foreach (string relativeFolder in missingFolders)
            {
                Folders.Remove(relativeFolder);
                Debug.Info($"Asset Database: dropped missing folder '{relativeFolder}'");
            }

            Debug.Info("Asset Database: All metadata saved");
        }

        private static void SaveFolderMetadata(string folderPath, FolderMetadata metadata)
        {
            string folderName = Path.GetFileName(folderPath);
            string metadataPath = Path.Combine(folderPath, folderName + ".divmeta");
            string json = JsonSerializer.Serialize(metadata, jsonSerializerOptions);
            File.WriteAllText(metadataPath, json);
        }

        /// <summary>
        /// Reuses the metadata of a recently removed asset when a file with the same size and
        /// modification time appears under a new name (a rename or a move). Keeping the GUID
        /// means every AssetRef that points at the asset stays valid.
        /// </summary>
        private static AssetMetadata? TryAdoptOrphan(string filePath, DateTime lastModified)
        {
            if (orphanPool.Count == 0) return null;

            FileInfo info = new FileInfo(filePath);

            if (!orphanPool.TryGetValue((info.Length, lastModified.Ticks), out AssetMetadata? orphan))
            {
                // Mtime can move by a tick or two across some filesystems: fall back to a
                // size match, but only when it identifies exactly one orphan.
                AssetMetadata? candidate = null;
                int matches = 0;
                foreach (AssetMetadata item in orphanPool.Values)
                {
                    if (item.FileSize != info.Length) continue;
                    candidate = item;
                    matches++;
                }

                if (matches != 1) return null;
                orphan = candidate;
            }

            if (orphan == null) return null;

            orphanPool.Remove((orphan.FileSize, orphan.LastModified.Ticks));
            orphan.FileName = Path.GetFileName(filePath);
            orphan.RelativePath = GetProjectRelativePath(filePath);
            orphan.Type = DetermineAssetType(filePath);
            orphan.LastModified = lastModified;
            orphan.FileSize = info.Length;
            return orphan;
        }

        private static AssetMetadata CreateAssetMetadata(string filePath)
        {
            FileInfo fileInfo = new FileInfo(filePath);
            return new AssetMetadata
            {
                // ID is auto-generated by constructor, but we can set it explicitly if needed.
                // Here we rely on the default constructor generating a new GUID.
                FileName = Path.GetFileName(filePath),
                RelativePath = GetProjectRelativePath(filePath),
                Type = DetermineAssetType(filePath),
                LastModified = fileInfo.LastWriteTime,
                FileSize = fileInfo.Length,
            };
        }

        private static void UpdateAssetMetadata(AssetMetadata metadata, string filePath)
        {
            FileInfo fileInfo = new FileInfo(filePath);
            metadata.LastModified = fileInfo.LastWriteTime;
            metadata.FileSize = fileInfo.Length;
            // GUID remains unchanged
        }

        /// <summary>
        /// Finds the in-memory folder metadata that owns an asset, first by file name and then
        /// by GUID. Used before a move rewrites the asset's relative path.
        /// </summary>
        private static KeyValuePair<string, FolderMetadata>? FindFolderContainingAsset(AssetMetadata asset)
        {
            foreach (KeyValuePair<string, FolderMetadata> entry in Folders)
            {
                if (entry.Value.Assets.TryGetValue(asset.FileName, out AssetMetadata? candidate) &&
                    ReferenceEquals(candidate, asset))
                    return entry;
            }

            foreach (KeyValuePair<string, FolderMetadata> entry in Folders)
            {
                foreach (AssetMetadata candidate in entry.Value.Assets.Values)
                {
                    if (ReferenceEquals(candidate, asset) || candidate.ID == asset.ID) return entry;
                }
            }

            return null;
        }

        /// <summary>
        /// Finds the in-memory folder key whose path matches <paramref name="folderPath"/>.
        /// </summary>
        private static string? FindFolderKey(string folderPath)
        {
            foreach (string key in Folders.Keys)
            {
                if (PathsEqual(Path.Combine(ProjectPath, key), folderPath)) return key;
            }
            return null;
        }

        /// <summary>
        /// Removes an asset entry from a folder by file name, falling back to its GUID when the
        /// stored key differs (for example after an out-of-band rename).
        /// </summary>
        private static void RemoveAssetEntry(FolderMetadata folder, string fileName, AssetMetadata asset)
        {
            if (folder.Assets.Remove(fileName)) return;

            foreach (KeyValuePair<string, AssetMetadata> entry in folder.Assets.ToList())
            {
                if (ReferenceEquals(entry.Value, asset) || entry.Value.ID == asset.ID)
                    folder.Assets.Remove(entry.Key);
            }
        }

        /// <summary>
        /// Drops orphan-pool entries for an asset that has just been moved, so a watcher
        /// refresh cannot adopt the same metadata object a second time.
        /// </summary>
        private static void RemoveOrphanEntries(AssetMetadata asset)
        {
            if (orphanPool.Count == 0) return;

            foreach ((long Size, long Ticks) key in orphanPool
                .Where(pair => ReferenceEquals(pair.Value, asset) || pair.Value.ID == asset.ID)
                .Select(pair => pair.Key)
                .ToList())
            {
                orphanPool.Remove(key);
            }
        }

        /// <summary>
        /// Whether <paramref name="path"/> equals <paramref name="root"/> or lives underneath it.
        /// </summary>
        private static bool IsSameOrChildPath(string root, string path)
        {
            string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            string normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (PathsEqual(normalizedRoot, normalizedPath)) return true;
            return normalizedPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
        }

        private static bool PathsEqual(string a, string b) =>
            string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                          Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
                          StringComparison.OrdinalIgnoreCase);

        private static AssetType DetermineAssetType(string filePath)
        {
            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            return ext switch 
            {
                ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tga" => AssetType.Texture,
                ".obj" or ".fbx" or ".gltf" => AssetType.SDF,
                ".mat" => AssetType.Material,
                // Roslyn only ever compiles .cs files: HLSL sources are their own asset type so
                // dropping one into the project can never break the script compilation.
                ".cs" => AssetType.Script,
                ".shader" or ".hlsl" => AssetType.Shader,
                // The extension is lower-cased above, so this case must be lower-case too.
                ".sdf" or ".sdflib" or ".dsdf" => AssetType.SDF,
                ".wav" or ".mp3" or ".ogg" => AssetType.Audio,
                ".ttf" or ".otf" => AssetType.Font,
                ".wld" => AssetType.World,
                _ => AssetType.None,
            };
        }

        // ----------
        // Public API
        // ----------

        /// <summary>
        /// Gets an asset type from <typeparamref name="T"/>.
        /// </summary>
        /// <typeparam name="T">Type of asset</typeparam>
        /// <returns>AssetType identifier</returns>
        public static AssetType GetAssetType<T>() where T : Asset => GetAssetType(typeof(T));

        /// <summary>
        /// Gets an asset type from Type.
        /// </summary>
        /// <param name="type">Type of asset</param>
        /// <returns>AssetType identifier</returns>
        public static AssetType GetAssetType(Type type) => 
            type.GetCustomAttribute<AssetTypeAttribute>()?.Type ?? AssetType.None;

        /// <summary>
        /// Gets an asset metadata by its GUID.
        /// </summary>
        public static AssetMetadata? GetAssetMetadataByID(string? id) =>
            AllAssetsByID.TryGetValue(id ?? string.Empty, out var asset) ? asset : null;

        /// <summary>
        /// Gets an asset metadata by its path relative to the project folder.
        /// </summary>
        /// <param name="relativePath">Path such as <c>Assets\Worlds\default.wld</c></param>
        /// <returns>The metadata, or null when no tracked asset has that path</returns>
        public static AssetMetadata? GetAssetMetadataByPath(string? relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath)) return null;

            string normalized = NormalizeRelativePath(relativePath);
            return AllAssetsByID.Values.FirstOrDefault(asset =>
                string.Equals(NormalizeRelativePath(asset.RelativePath), normalized,
                    StringComparison.OrdinalIgnoreCase));
        }

        private static string NormalizeRelativePath(string relativePath) =>
            relativePath.Replace('/', '\\').TrimEnd('\\');

        /// <summary>
        /// Gets all assets in a folder path relative to the asset folder.
        /// </summary>
        public static IEnumerable<AssetMetadata> GetAssetsInFolder(string relativeFolder)
        {
            if (Folders.TryGetValue(relativeFolder, out var folder))
            {
                Debug.Info($"GetAssetsInFolder('{relativeFolder}') found {folder.Assets.Count} assets");
                return folder.Assets.Values;
            }

            Debug.Warning($"GetAssetsInFolder('{relativeFolder}') - folder not found");
            return [];
        }

        /// <summary>
        /// Gets all the assets in the project database.
        /// </summary>
        public static IEnumerable<AssetMetadata> GetAllAssets() => AllAssetsByID.Values;

        /// <summary>
        /// Gets an enumerable of all asset metadatas of a type.
        /// </summary>
        public static IEnumerable<AssetMetadata> GetAssetsByType(AssetType type) =>
            AllAssetsByID.Values.Where(a => a.Type == type);

        /// <summary>
        /// Gets the full filesystem path for an asset.
        /// </summary>
        public static string? GetAssetFullPath(string id)
        {
            AssetMetadata? asset = GetAssetMetadataByID(id);
            return asset != null ? Path.Combine(ProjectPath, asset.RelativePath) : null;
        }

        /// <summary>
        /// Whether a folder is part of the current project's Assets tree and can receive
        /// imported files. External drops use this to reject destinations the asset database
        /// does not track.
        /// </summary>
        public static bool IsAssetFolderPath(string folderPath)
        {
            if (!ProjectManager.IsCurrentLoaded || string.IsNullOrWhiteSpace(folderPath)) return false;

            try
            {
                string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
                if (!Directory.Exists(fullPath)) return false;
                return IsSameOrChildPath(Path.TrimEndingDirectorySeparator(Path.GetFullPath(AssetsPath)), fullPath);
            }
            catch (Exception ex)
            {
                Debug.Warning($"Asset Database: invalid asset folder path '{folderPath}'", ex);
                return false;
            }
        }

        /// <summary>
        /// Scans a folder and all of its subfolders for new, changed or removed files.
        /// Used after importing a directory tree, where the file watcher's per-folder
        /// debounce can miss some of the newly created nested folders.
        /// </summary>
        /// <param name="folderPath">Folder to scan (must be inside the project Assets folder)</param>
        public static void RefreshFolderTree(string folderPath)
        {
            if (!ProjectManager.IsCurrentLoaded || string.IsNullOrWhiteSpace(folderPath)) return;

            string fullPath;
            try { fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath)); }
            catch (Exception ex)
            {
                Debug.Warning($"Asset Database: invalid folder tree path '{folderPath}'", ex);
                return;
            }

            if (!IsSameOrChildPath(Path.TrimEndingDirectorySeparator(Path.GetFullPath(AssetsPath)), fullPath)) return;
            if (!Directory.Exists(fullPath)) return;

            List<string> folders = [fullPath];
            try
            {
                folders.AddRange(Directory.GetDirectories(fullPath, "*", SearchOption.AllDirectories));
            }
            catch (Exception ex)
            {
                Debug.Warning($"Asset Database: could not enumerate imported folder tree '{fullPath}'", ex);
            }

            foreach (string folder in folders)
            {
                try { ProcessFolder(folder); }
                catch (Exception ex) { Debug.Error($"Asset Database: failed to scan imported folder '{folder}'", ex); }
            }

            FolderChanged?.Invoke(fullPath);
        }

        /// <summary>
        /// Checks whether an asset can be moved into a folder without changing anything on disk.
        /// Used by the assets window while a drag hovers a folder.
        /// </summary>
        /// <param name="assetId">GUID of the asset to move</param>
        /// <param name="destinationFolderPath">Absolute path of the destination folder</param>
        /// <returns>
        /// A successful result with <see cref="AssetMoveResult.Moved"/> = false when the asset is
        /// already in that folder, and a failure with a reason otherwise.
        /// </returns>
        public static AssetMoveResult CanMoveAsset(string assetId, string destinationFolderPath)
        {
            if (!ProjectManager.IsCurrentLoaded) return AssetMoveResult.Fail("No project is loaded.");
            if (string.IsNullOrWhiteSpace(assetId)) return AssetMoveResult.Fail("No asset was specified.");

            AssetMetadata? asset = GetAssetMetadataByID(assetId);
            if (asset == null) return AssetMoveResult.Fail("The asset is not in the asset database.");

            if (string.IsNullOrWhiteSpace(destinationFolderPath))
                return AssetMoveResult.Fail("No destination folder was specified.");

            string sourcePath, destinationPath;
            try
            {
                sourcePath = Path.GetFullPath(Path.Combine(ProjectPath, asset.RelativePath));
                destinationPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationFolderPath));
            }
            catch (Exception ex)
            {
                return AssetMoveResult.Fail($"Invalid path: {ex.Message}");
            }

            if (!File.Exists(sourcePath))
                return AssetMoveResult.Fail($"The asset file '{asset.FileName}' does not exist.");

            if (!Directory.Exists(destinationPath))
                return AssetMoveResult.Fail("The destination folder does not exist.");

            // Only asset files that live under the project Assets folder are tracked by the
            // database, so refuse to move anything into a folder outside it.
            if (!IsSameOrChildPath(Path.TrimEndingDirectorySeparator(Path.GetFullPath(AssetsPath)), destinationPath))
                return AssetMoveResult.Fail("Assets can only be moved into the project's Assets folder.");

            string sourceFolder = Path.GetDirectoryName(sourcePath) ?? string.Empty;
            if (PathsEqual(sourceFolder, destinationPath)) return AssetMoveResult.Ok(false);

            string destinationFile = Path.Combine(destinationPath, asset.FileName);
            if (File.Exists(destinationFile))
                return AssetMoveResult.Fail($"'{asset.FileName}' already exists in the destination folder.");

            return AssetMoveResult.Ok(true);
        }

        /// <summary>
        /// Moves an asset file into another folder, preserving its GUID and import settings
        /// (custom metadata properties). The file is moved on disk and both folder metadata
        /// files are updated in the same operation, so no watcher round-trip is needed for
        /// the move to be seen by <see cref="AllAssetsByID"/>, <see cref="GetAssetFullPath"/>
        /// or the asset manager's cached instances.
        /// </summary>
        /// <param name="assetId">GUID of the asset to move</param>
        /// <param name="destinationFolderPath">Absolute path of the destination folder</param>
        public static AssetMoveResult MoveAsset(string assetId, string destinationFolderPath)
        {
            AssetMoveResult check = CanMoveAsset(assetId, destinationFolderPath);
            if (!check.Success || !check.Moved) return check;

            AssetMetadata asset = GetAssetMetadataByID(assetId)!;
            string destinationPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationFolderPath));
            string sourcePath = Path.Combine(ProjectPath, asset.RelativePath);
            string sourceFolder = Path.GetDirectoryName(sourcePath) ?? string.Empty;
            string destinationFile = Path.Combine(destinationPath, asset.FileName);

            // Find (and remember) the metadata folder currently owning the asset before the
            // relative path is rewritten.
            KeyValuePair<string, FolderMetadata>? sourceEntry = FindFolderContainingAsset(asset);

            // A folder created after the project opened has no in-memory metadata yet. Scan it
            // before the file appears so it cannot be mistaken for a brand-new asset later.
            // FindFolderKey is case-insensitive, so a differently-cased path never creates a
            // second in-memory folder entry for the same directory.
            string? destinationKey = FindFolderKey(destinationPath);
            if (destinationKey == null)
            {
                ProcessFolder(destinationPath);
                destinationKey = FindFolderKey(destinationPath);
            }
            destinationKey ??= GetProjectRelativePath(destinationPath);
            if (!Folders.TryGetValue(destinationKey, out FolderMetadata? destinationMetadata))
            {
                destinationMetadata = new FolderMetadata { FolderPath = destinationKey };
                Folders[destinationKey] = destinationMetadata;
            }

            string oldFileName = Path.GetFileName(sourcePath);
            try
            {
                File.Move(sourcePath, destinationFile);
            }
            catch (Exception ex)
            {
                return AssetMoveResult.Fail($"Could not move '{oldFileName}': {ex.Message}");
            }

            // Remove from the old folder, then move the very same metadata object to the new
            // folder. Reusing the object keeps ID (GUID), Tags and CustomProperties intact.
            if (sourceEntry is { } source)
            {
                RemoveAssetEntry(source.Value, oldFileName, asset);
                source.Value.LastScanTime = DateTime.Now;
            }

            // Defensive: an unprocessed destination could still hold a stale entry for this name.
            if (destinationMetadata.Assets.TryGetValue(asset.FileName, out AssetMetadata? replaced) &&
                !ReferenceEquals(replaced, asset))
            {
                destinationMetadata.Assets.Remove(asset.FileName);
                AllAssetsByID.Remove(replaced.ID);
            }

            asset.FileName = Path.GetFileName(destinationFile);
            asset.RelativePath = GetProjectRelativePath(destinationFile);
            asset.Type = DetermineAssetType(destinationFile);

            FileInfo movedInfo = new(destinationFile);
            asset.LastModified = movedInfo.LastWriteTime;
            asset.FileSize = movedInfo.Length;

            destinationMetadata.Assets[asset.FileName] = asset;
            destinationMetadata.LastScanTime = DateTime.Now;
            AllAssetsByID[asset.ID] = asset;

            // A watcher refresh that already ran for the source folder may have parked the
            // metadata in the orphan pool; it must not be adopted a second time now.
            RemoveOrphanEntries(asset);

            string? saveError = null;
            try
            {
                if (sourceEntry is { } sourceToSave)
                    SaveFolderMetadata(Path.Combine(ProjectPath, sourceToSave.Key), sourceToSave.Value);
                SaveFolderMetadata(Path.Combine(ProjectPath, destinationKey), destinationMetadata);
            }
            catch (Exception ex)
            {
                saveError = ex.Message;
                Debug.Error("Asset Database: failed to save metadata after moving an asset", ex);
            }

            AssetsUpdated?.Invoke();
            FolderChanged?.Invoke(Path.Combine(ProjectPath, sourceEntry?.Key ?? GetProjectRelativePath(sourceFolder)));
            FolderChanged?.Invoke(Path.Combine(ProjectPath, destinationKey));
            AssetChanged?.Invoke(asset, AssetChangeKind.Moved);
            AssetMoved?.Invoke(asset.ID);

            Debug.Info($"Asset Database: moved '{oldFileName}' to '{destinationPath}' " +
                       $"(GUID preserved: {asset.ID})");

            return saveError == null
                ? AssetMoveResult.Ok(true)
                : AssetMoveResult.Fail($"The file was moved, but saving its metadata failed: {saveError}");
        }

        /// <summary>
        /// Renames an asset file in place, preserving its GUID, import settings and every
        /// AssetRef that points at it. The folder metadata is updated synchronously instead
        /// of relying on the file watcher's rename heuristic.
        /// </summary>
        /// <param name="assetId">GUID of the asset to rename</param>
        /// <param name="newFileName">New file name including the existing extension</param>
        public static AssetRenameResult RenameAsset(string assetId, string newFileName)
        {
            if (!ProjectManager.IsCurrentLoaded) return AssetRenameResult.Fail("No project is loaded.");
            if (string.IsNullOrWhiteSpace(assetId)) return AssetRenameResult.Fail("No asset was specified.");

            AssetMetadata? asset = GetAssetMetadataByID(assetId);
            if (asset == null) return AssetRenameResult.Fail("The asset is not in the asset database.");

            if (string.IsNullOrWhiteSpace(newFileName))
                return AssetRenameResult.Fail("The new name is empty.");

            newFileName = newFileName.Trim();
            if (newFileName != Path.GetFileName(newFileName) ||
                newFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return AssetRenameResult.Fail("The new name contains invalid file name characters.");

            string sourcePath;
            try { sourcePath = Path.GetFullPath(Path.Combine(ProjectPath, asset.RelativePath)); }
            catch (Exception ex) { return AssetRenameResult.Fail($"Invalid asset path: {ex.Message}"); }

            if (!File.Exists(sourcePath))
                return AssetRenameResult.Fail($"The asset file '{asset.FileName}' does not exist.");

            string folderPath = Path.GetDirectoryName(sourcePath) ?? string.Empty;
            if (folderPath.Length == 0) return AssetRenameResult.Fail("The asset has no parent folder.");

            string oldFileName = Path.GetFileName(sourcePath);
            string destinationPath = Path.Combine(folderPath, newFileName);
            if (string.Equals(oldFileName, newFileName, StringComparison.Ordinal))
                return AssetRenameResult.Ok();

            // The editor's rename box edits the base name and keeps the extension, so
            // changing the extension here would silently change the asset type.
            if (!string.Equals(Path.GetExtension(oldFileName), Path.GetExtension(newFileName),
                    StringComparison.OrdinalIgnoreCase))
                return AssetRenameResult.Fail("Renaming an asset cannot change its file extension.");

            bool caseOnly = PathsEqual(sourcePath, destinationPath);
            if (!caseOnly && (File.Exists(destinationPath) || Directory.Exists(destinationPath)))
                return AssetRenameResult.Fail($"'{newFileName}' already exists in this folder.");

            KeyValuePair<string, FolderMetadata>? folderEntry = FindFolderContainingAsset(asset);

            try
            {
                if (caseOnly)
                {
                    // Windows treats the two paths as the same file, so a direct move
                    // fails when only the casing changes. Round-trip through a temp name.
                    string temporaryPath = Path.Combine(folderPath,
                        $".{oldFileName}.{Guid.NewGuid():N}.rename");
                    File.Move(sourcePath, temporaryPath);
                    try { File.Move(temporaryPath, destinationPath); }
                    catch
                    {
                        try { File.Move(temporaryPath, sourcePath); } catch { /* best effort */ }
                        throw;
                    }
                }
                else
                {
                    File.Move(sourcePath, destinationPath);
                }
            }
            catch (Exception ex)
            {
                return AssetRenameResult.Fail($"Could not rename '{oldFileName}': {ex.Message}");
            }

            if (folderEntry is { } sourceFolder)
            {
                RemoveAssetEntry(sourceFolder.Value, oldFileName, asset);
                sourceFolder.Value.LastScanTime = DateTime.Now;
            }

            asset.FileName = newFileName;
            asset.RelativePath = GetProjectRelativePath(destinationPath);
            asset.Type = DetermineAssetType(destinationPath);

            FileInfo renamedInfo = new(destinationPath);
            asset.LastModified = renamedInfo.LastWriteTime;
            asset.FileSize = renamedInfo.Length;

            string? saveError = null;
            if (folderEntry is { } destinationFolder)
            {
                destinationFolder.Value.Assets[asset.FileName] = asset;
                try { SaveFolderMetadata(Path.Combine(ProjectPath, destinationFolder.Key), destinationFolder.Value); }
                catch (Exception ex)
                {
                    saveError = ex.Message;
                    Debug.Error("Asset Database: failed to save metadata after renaming an asset", ex);
                }
            }

            RemoveOrphanEntries(asset);

            AssetsUpdated?.Invoke();
            FolderChanged?.Invoke(folderPath);
            AssetChanged?.Invoke(asset, AssetChangeKind.Renamed);
            AssetRenamed?.Invoke(asset.ID);

            Debug.Info($"Asset Database: renamed '{oldFileName}' to '{newFileName}' " +
                       $"(GUID preserved: {asset.ID})");

            return saveError == null
                ? AssetRenameResult.Ok()
                : AssetRenameResult.Fail($"The file was renamed, but saving its metadata failed: {saveError}");
        }

        /// <summary>
        /// Renames a folder inside the project Assets tree and remaps every folder key
        /// and asset relative path below it. Asset GUIDs, import settings and tags are
        /// preserved, so AssetRefs and saved worlds do not break.
        /// </summary>
        /// <param name="folderPath">Absolute path of the folder to rename</param>
        /// <param name="newName">New leaf folder name (no path separators)</param>
        public static AssetRenameResult RenameFolder(string folderPath, string newName)
        {
            if (!ProjectManager.IsCurrentLoaded) return AssetRenameResult.Fail("No project is loaded.");
            if (string.IsNullOrWhiteSpace(folderPath)) return AssetRenameResult.Fail("No folder was specified.");

            newName = newName.Trim();
            if (string.IsNullOrWhiteSpace(newName) || newName != Path.GetFileName(newName) ||
                newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return AssetRenameResult.Fail("The new folder name is invalid.");

            string sourcePath;
            try { sourcePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath)); }
            catch (Exception ex) { return AssetRenameResult.Fail($"Invalid folder path: {ex.Message}"); }

            if (!Directory.Exists(sourcePath))
                return AssetRenameResult.Fail("The folder does not exist.");

            string assetsRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AssetsPath));
            if (PathsEqual(sourcePath, assetsRoot))
                return AssetRenameResult.Fail("The project Assets root folder cannot be renamed.");
            if (!IsSameOrChildPath(assetsRoot, sourcePath))
                return AssetRenameResult.Fail("Only folders inside the project's Assets folder can be renamed.");

            string? parentPath = Path.GetDirectoryName(sourcePath);
            if (string.IsNullOrEmpty(parentPath))
                return AssetRenameResult.Fail("The folder has no parent folder.");

            string destinationPath = Path.Combine(parentPath, newName);
            if (string.Equals(sourcePath, destinationPath, StringComparison.Ordinal))
                return AssetRenameResult.Ok();

            bool caseOnly = PathsEqual(sourcePath, destinationPath);
            if (!caseOnly && (Directory.Exists(destinationPath) || File.Exists(destinationPath)))
                return AssetRenameResult.Fail($"'{newName}' already exists in this folder.");

            string oldRelativeFolder = GetProjectRelativePath(sourcePath);
            string newRelativeFolder = GetProjectRelativePath(destinationPath);

            List<(string OldKey, string NewKey, FolderMetadata Metadata)> remappedFolders = [];
            foreach (KeyValuePair<string, FolderMetadata> entry in Folders)
            {
                if (!IsSameOrChildRelativePath(oldRelativeFolder, entry.Key)) continue;

                string suffix = entry.Key.Length == oldRelativeFolder.Length
                    ? string.Empty
                    : entry.Key[(oldRelativeFolder.Length + 1)..];
                string remappedKey = suffix.Length == 0
                    ? newRelativeFolder
                    : Path.Combine(newRelativeFolder, suffix);

                remappedFolders.Add((entry.Key, remappedKey, entry.Value));
            }

            try
            {
                if (caseOnly)
                {
                    string temporaryPath = Path.Combine(parentPath,
                        $".{Path.GetFileName(sourcePath)}.{Guid.NewGuid():N}.rename");
                    Directory.Move(sourcePath, temporaryPath);
                    try { Directory.Move(temporaryPath, destinationPath); }
                    catch
                    {
                        try { Directory.Move(temporaryPath, sourcePath); } catch { /* best effort */ }
                        throw;
                    }
                }
                else
                {
                    Directory.Move(sourcePath, destinationPath);
                }
            }
            catch (Exception ex)
            {
                return AssetRenameResult.Fail($"Could not rename folder: {ex.Message}");
            }

            // Update every asset below the renamed folder, whether or not its folder
            // metadata is currently loaded.
            List<AssetMetadata> movedAssets = [];
            foreach (AssetMetadata asset in AllAssetsByID.Values)
            {
                if (!IsSameOrChildRelativePath(oldRelativeFolder, asset.RelativePath)) continue;
                if (asset.RelativePath.Length <= oldRelativeFolder.Length) continue;

                string suffix = asset.RelativePath[(oldRelativeFolder.Length + 1)..];
                asset.RelativePath = Path.Combine(newRelativeFolder, suffix);
                movedAssets.Add(asset);
            }

            foreach (var remappedFolder in remappedFolders)
                Folders.Remove(remappedFolder.OldKey);

            string? saveError = null;
            foreach ((string OldKey, string NewKey, FolderMetadata metadata) in remappedFolders)
            {
                metadata.FolderPath = NewKey;
                metadata.LastScanTime = DateTime.Now;
                Folders[NewKey] = metadata;

                string newFolderPath = Path.Combine(ProjectPath, NewKey);
                try
                {
                    SaveFolderMetadata(newFolderPath, metadata);

                    // The top-level folder's .divmeta file changes name with the folder.
                    string oldMetadataName = Path.GetFileName(Path.Combine(ProjectPath, OldKey)) + ".divmeta";
                    string newMetadataName = Path.GetFileName(newFolderPath) + ".divmeta";
                    if (!string.Equals(oldMetadataName, newMetadataName, StringComparison.OrdinalIgnoreCase))
                    {
                        string oldMetadataPath = Path.Combine(newFolderPath, oldMetadataName);
                        if (File.Exists(oldMetadataPath)) File.Delete(oldMetadataPath);
                    }
                }
                catch (Exception ex)
                {
                    saveError = ex.Message;
                    Debug.Error($"Asset Database: failed to save renamed folder metadata '{NewKey}'", ex);
                }
            }

            foreach (AssetMetadata asset in movedAssets) RemoveOrphanEntries(asset);

            AssetsUpdated?.Invoke();
            FolderChanged?.Invoke(sourcePath);
            FolderChanged?.Invoke(destinationPath);
            foreach (AssetMetadata asset in movedAssets)
            {
                AssetChanged?.Invoke(asset, AssetChangeKind.Moved);
                AssetMoved?.Invoke(asset.ID);
            }

            Debug.Info($"Asset Database: renamed folder '{oldRelativeFolder}' to '{newRelativeFolder}' " +
                       $"({movedAssets.Count} asset(s) preserved)");

            return saveError == null
                ? AssetRenameResult.Ok()
                : AssetRenameResult.Fail($"The folder was renamed, but saving its metadata failed: {saveError}");
        }

        private static bool IsSameOrChildRelativePath(string rootRelativePath, string relativePath)
        {
            if (string.Equals(rootRelativePath, relativePath, StringComparison.OrdinalIgnoreCase)) return true;
            return relativePath.StartsWith(rootRelativePath + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
        }

        // Future items: Import, Delete, Rename (might be added later)
    }
}
