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

        // Where an orphaned asset used to live, so adoption can tell an in-place rename from a
        // move to another folder and report the right AssetChangeKind.
        private sealed record OrphanedAsset(
            AssetMetadata Metadata, string RelativePath, string FileName, string FolderKey);

        // Metadata of assets whose file disappeared, keyed by (size, last-write ticks). If a
        // file with the same signature shows up under a new name (rename or move within this
        // refresh) its metadata is adopted again, keeping the GUID - and therefore every
        // AssetRef that points at the asset - valid. A list per signature keeps several
        // identical files distinguishable when a whole batch is moved at once.
        private static readonly Dictionary<(long Size, long Ticks), List<OrphanedAsset>> orphanPool = [];

        // File watching
        private static FileSystemWatcher? watcher;
        private static Timer? debounceTimer;
        private static readonly HashSet<string> pendingFoldersToRefresh = new(StringComparer.OrdinalIgnoreCase);
        // Directory renames reported by the watcher, applied before folder rescans so folder
        // keys, asset relative paths and metadata file names are remapped in one step.
        private static readonly List<(string OldPath, string NewPath)> pendingDirectoryRenames = [];
        private static readonly Lock pendingFoldersLock = new();
        private static DateTime watcherStartedUtc;
        private static DateTime watcherSuppressUntilUtc;
        // Bumped when the watcher starts or stops, so a refresh already posted to the UI thread
        // cannot run against a different project or watcher generation.
        private static int watcherGeneration;
        // Thread that started the watcher (the UI thread): refreshes are marshalled back to it
        // so Folders/AllAssetsByID are never mutated from a thread-pool callback.
        private static SynchronizationContext? refreshContext;

        /// <summary>
        /// State collected while one refresh runs. Removals from every queued folder happen
        /// first (filling the orphan pool), then additions/adoptions from every queued folder,
        /// and only then are events raised. A destination folder therefore cannot mint a new
        /// GUID for a moved file before the source folder has been scanned for removals, no
        /// matter which order the file watcher queued the folders in.
        /// </summary>
        private sealed class RefreshBatch
        {
            public List<(AssetMetadata Asset, AssetChangeKind Kind)> Changes { get; } = [];
            public List<AssetMetadata> PendingRemovals { get; } = [];
            public HashSet<string> FoldersToSave { get; } = new(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> FolderChangePaths { get; } = new(StringComparer.OrdinalIgnoreCase);
            public bool StructuralChange { get; set; }
        }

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
            lock (pendingFoldersLock)
            {
                pendingFoldersToRefresh.Clear();
                pendingDirectoryRenames.Clear();
            }
            Directory.CreateDirectory(AssetsPath); // Ensures assets folder exists

            // Get all directories including root
            List<string> directories = [AssetsPath, .. Directory.GetDirectories(AssetsPath, "*", SearchOption.AllDirectories)];
            RunRefreshBatch(directories, [], notifyRequestedFolders: false);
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
            Interlocked.Increment(ref watcherGeneration);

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
            if (IsMetadataFilePath(e.FullPath)) return;
            RenamedEventArgs? renamed = e as RenamedEventArgs;
            if (renamed != null && IsMetadataFilePath(renamed.OldFullPath)) return;
            if (DateTime.UtcNow < watcherSuppressUntilUtc) return;

            // The OS can deliver queued events for files that were already on disk when
            // the watcher started (opening a project looks like every asset just changed,
            // causing an unnecessary second world reload). Those files are already part
            // of the initial database scan, so only react to genuinely newer writes.
            //
            // Renames and creations deliberately bypass this filter: a file moved or copied
            // into the project keeps its old write time, and those are exactly the events
            // that must preserve the asset's GUID. Re-scanning an already known file is a
            // no-op in the batch because its timestamp matches the stored metadata.
            bool isRename = renamed != null;
            bool isCreated = e.ChangeType == WatcherChangeTypes.Created;
            try
            {
                if (!isRename && !isCreated && e.ChangeType != WatcherChangeTypes.Deleted &&
                    File.Exists(e.FullPath) &&
                    File.GetLastWriteTimeUtc(e.FullPath) < watcherStartedUtc.AddMilliseconds(-250))
                    return;
            }
            catch
            {
                // The file can disappear between the event and this check; fall through.
            }

            bool newIsDirectory = IsExistingDirectory(e.FullPath);
            if (newIsDirectory)
            {
                if (renamed != null)
                {
                    // A folder was renamed or moved. Remember the mapping so the refresh can
                    // remap folder keys and asset relative paths in one step; queue the old
                    // path (removal sweep if it left the project) and the whole new tree.
                    lock (pendingFoldersLock) pendingDirectoryRenames.Add((renamed.OldFullPath, e.FullPath));
                    ScheduleFolderRefresh(renamed.OldFullPath);
                    ScheduleFolderTreeRefresh(e.FullPath);
                    Debug.Info($"Asset Database: directory rename detected: '{renamed.OldFullPath}' -> '{e.FullPath}'");
                    return;
                }

                if (isCreated)
                {
                    // A whole folder was copied or moved in. Scan every folder below it so
                    // empty folders and old-mtime files are imported too.
                    ScheduleFolderTreeRefresh(e.FullPath);
                    return;
                }
            }

            // Schedule both ends of a rename. Without the old folder the source metadata is
            // never removed, so the destination file would be minted a brand new GUID and the
            // old entry would linger. The old full path itself is also queued when it was a
            // directory (now gone) so its removal is never missed.
            string? newDirectory = SafeGetDirectoryName(e.FullPath);
            if (!string.IsNullOrEmpty(newDirectory)) ScheduleFolderRefresh(newDirectory);
            if (renamed != null)
            {
                string? oldDirectory = SafeGetDirectoryName(renamed.OldFullPath);
                if (!string.IsNullOrEmpty(oldDirectory)) ScheduleFolderRefresh(oldDirectory);
                ScheduleFolderRefresh(renamed.OldFullPath);
            }
            else if (e.ChangeType == WatcherChangeTypes.Deleted)
            {
                // A deleted directory is reported at its own path; queue it so the removal
                // sweep sees the vanished folder instead of only its (still existing) parent.
                ScheduleFolderRefresh(e.FullPath);
            }
        }

        private static void ScheduleFolderRefresh(string? folderPath)
        {
            if (string.IsNullOrEmpty(folderPath)) return;
            if (IsMetadataFilePath(folderPath)) return;
            if (!ProjectManager.IsCurrentLoaded) return;

            string fullPath;
            try { fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath)); }
            catch { return; }

            // Only folders inside the project's Assets tree are tracked. A rename that moves a
            // folder out of the project reports a path outside it; that event still queues the
            // old inside-Assets path above, and the sweep in the batch drops its entries.
            if (!IsSameOrChildPath(AssetsPath, fullPath)) return;

            // Several files can change inside the debounce window. Keep every folder:
            // keeping only the last one silently dropped scripts created in another folder.
            lock (pendingFoldersLock) pendingFoldersToRefresh.Add(fullPath);
            debounceTimer?.Change(50, Timeout.Infinite); // Debounce timer set at 50ms
        }

        /// <summary>
        /// Queues every existing folder in a directory tree (the root included). Used when a
        /// directory is created, copied in or renamed so files with old timestamps and empty
        /// subfolders are still scanned.
        /// </summary>
        private static void ScheduleFolderTreeRefresh(string rootPath)
        {
            if (!ProjectManager.IsCurrentLoaded) return;

            string root;
            try { root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath)); }
            catch { return; }
            if (!IsSameOrChildPath(AssetsPath, root) || !Directory.Exists(root)) return;

            ScheduleFolderRefresh(root);
            try
            {
                foreach (string child in Directory.GetDirectories(root, "*", SearchOption.AllDirectories))
                    ScheduleFolderRefresh(child);
            }
            catch (Exception ex)
            {
                Debug.Warning($"Asset Database: could not enumerate watched folder tree '{root}'", ex);
            }
        }

        private static void RefreshScheduledFolders(object? state)
        {
            string[] folders;
            (string OldPath, string NewPath)[] renames;
            int generation = Volatile.Read(ref watcherGeneration);
            lock (pendingFoldersLock)
            {
                if (pendingFoldersToRefresh.Count == 0 && pendingDirectoryRenames.Count == 0) return;
                folders = [.. pendingFoldersToRefresh];
                pendingFoldersToRefresh.Clear();
                renames = [.. pendingDirectoryRenames];
                pendingDirectoryRenames.Clear();
            }

            // This runs on a thread-pool thread while the UI thread reads the same dictionaries.
            // Marshal the whole batch back to the thread that started the watcher so removals,
            // additions and directory renames are serialized with the UI (and with SaveAll).
            SynchronizationContext? context = refreshContext;
            if (context != null)
                context.Post(_ => RunScheduledRefresh(generation, folders, renames), null);
            else
                RunScheduledRefresh(generation, folders, renames);
        }

        private static void RunScheduledRefresh(
            int generation, string[] folders, (string OldPath, string NewPath)[] renames)
        {
            // Drop a posted batch if the watcher was stopped/restarted (project closed or
            // reopened) after the batch was captured.
            if (generation != Volatile.Read(ref watcherGeneration)) return;
            RunRefreshBatch(folders, renames, notifyRequestedFolders: true);
        }

        /// <summary>
        /// Refresh a specific folder in the project.
        /// </summary>
        /// <param name="folderPath">Folder path to refresh (global folder path)</param>
        public static void RefreshFolder(string folderPath)
        {
            if (!ProjectManager.IsCurrentLoaded || string.IsNullOrWhiteSpace(folderPath)) return;

            string fullPath;
            try { fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath)); }
            catch { return; }
            if (!IsSameOrChildPath(AssetsPath, fullPath)) return;

            Debug.Info($"Asset Database: Refreshing folder: {fullPath}");

            // A single-folder batch still runs its removal pass before its addition pass, so
            // an in-place delete+recreate cannot lose the GUID either. FolderChanged is raised
            // from the batch for every queued folder, including this one.
            RunRefreshBatch([fullPath], [], notifyRequestedFolders: true);
        }

        /// <summary>
        /// Stop the file watcher system (assets will need to be manually imported).
        /// </summary>
        public static void StopFileWatcher()
        {
            // Invalidate any refresh already posted to the UI thread before tearing down.
            Interlocked.Increment(ref watcherGeneration);
            watcher?.Dispose();
            watcher = null;
            debounceTimer?.Dispose();
            debounceTimer = null;
            refreshContext = null;
            lock (pendingFoldersLock)
            {
                pendingFoldersToRefresh.Clear();
                pendingDirectoryRenames.Clear();
            }
        }

        #endregion fileWatcher

        /// <summary>
        /// Runs one refresh as a two-pass batch over every queued folder. The first pass
        /// collects removals from every folder into the orphan pool; the second pass handles
        /// updates, additions and orphan adoption. That ordering lets an externally moved or
        /// renamed file keep its GUID (and every AssetRef) even when the destination folder
        /// was queued before the source folder. Events are raised only after all folders have
        /// been reconciled and their metadata persisted.
        /// </summary>
        private static void RunRefreshBatch(
            IReadOnlyList<string> requestedFolderPaths,
            IReadOnlyList<(string OldPath, string NewPath)> directoryRenames,
            bool notifyRequestedFolders)
        {
            if (!ProjectManager.IsCurrentLoaded) return;

            string assetsRoot = TrimFullPath(AssetsPath);
            if (assetsRoot.Length == 0) return;

            RefreshBatch batch = new();
            List<string> queuedFolders = [];
            HashSet<string> queuedSet = new(StringComparer.OrdinalIgnoreCase);

            void Enqueue(string path)
            {
                string normalized = TrimFullPath(path);
                if (normalized.Length == 0) return;
                if (!IsSameOrChildPath(assetsRoot, normalized)) return;
                if (queuedSet.Add(normalized)) queuedFolders.Add(normalized);
            }

            foreach (string folder in requestedFolderPaths) Enqueue(folder);

            // Directory renames must be remapped before any scan: the old folder path no longer
            // exists, and its in-memory keys hold the metadata (GUID, tags, import settings) we
            // want to keep under the new path.
            foreach ((string oldPath, string newPath) in directoryRenames)
                ApplyDirectoryRename(oldPath, newPath, assetsRoot, batch, Enqueue);

            if (notifyRequestedFolders)
            {
                foreach (string folder in queuedFolders) batch.FolderChangePaths.Add(folder);
            }

            // Prepare: every queued folder that exists on disk must have in-memory metadata
            // before the removal pass runs, so a folder being scanned for the first time is
            // reconciled (including removals of stale entries) in the same pass as the rest.
            List<(string FullPath, string Key)> queuedExisting = [];
            foreach (string folderPath in queuedFolders)
            {
                if (!Directory.Exists(folderPath)) continue;
                if (!IsSameOrChildPath(assetsRoot, folderPath)) continue;

                string relativeFolder = GetProjectRelativePath(folderPath);
                string? key = FindFolderKey(folderPath);
                if (key == null)
                {
                    FolderMetadata metadata = LoadFolderMetadataFromDisk(folderPath, relativeFolder, batch);
                    key = FindFolderKey(folderPath) ?? relativeFolder;
                    Folders[key] = metadata;
                }
                queuedExisting.Add((folderPath, key));
            }

            // Pass 1: removals from every folder in this batch. Fill the orphan pool before any
            // folder is allowed to adopt, so queue order (destination before source) can never
            // mint a second GUID for a moved file. A directory that vanished is swept even if
            // its path was not queued: a parent folder event covers deleted/renamed trees.
            bool IsQueued(string folderPath)
            {
                foreach (string queued in queuedFolders)
                    if (PathsEqual(queued, folderPath)) return true;
                return false;
            }

            foreach (KeyValuePair<string, FolderMetadata> entry in Folders.ToList())
            {
                string key = entry.Key;
                string folderPath = Path.Combine(ProjectPath, key);
                bool directoryExists = Directory.Exists(folderPath);
                if (directoryExists && !IsQueued(folderPath)) continue;

                HashSet<string> assetFiles = new(StringComparer.OrdinalIgnoreCase);
                if (directoryExists)
                {
                    try
                    {
                        foreach (string file in Directory.GetFiles(folderPath))
                            if (!IsMetadataFilePath(file)) assetFiles.Add(Path.GetFileName(file));
                    }
                    catch (Exception ex)
                    {
                        Debug.Warning($"Asset Database: could not enumerate '{folderPath}' while scanning for removals", ex);
                        continue;
                    }
                }

                bool removedAny = false;
                foreach (string filename in entry.Value.Assets.Keys.ToList())
                {
                    if (assetFiles.Contains(filename)) continue;

                    AssetMetadata asset = entry.Value.Assets[filename];
                    entry.Value.Assets.Remove(filename);
                    string oldRelativePath = Path.Combine(key, filename);

                    if (AllAssetsByID.TryGetValue(asset.ID, out AssetMetadata? tracked))
                    {
                        if (ReferenceEquals(tracked, asset))
                        {
                            // The same instance may already be registered under another folder
                            // whose metadata was loaded from disk in this batch (a directory
                            // moved across parents with an unchanged leaf name, so its .divmeta
                            // is still canonical). It is still live: keep it tracked and report
                            // the path change instead of orphaning it as removed.
                            if (IsAssetStillInAnyFolder(asset))
                            {
                                RecordRelocationForLiveAsset(asset, key, oldRelativePath, batch);
                                removedAny = true;
                                continue;
                            }
                            AllAssetsByID.Remove(asset.ID);
                        }
                        else
                        {
                            // The same GUID is already live from metadata loaded for another
                            // folder in this batch. Report the path change against the live
                            // instance so caches, open worlds and scripts follow it, and drop
                            // this stale copy instead of orphaning it or raising Removed for a
                            // live asset.
                            RecordRelocationForLiveAsset(tracked, key, oldRelativePath, batch);
                            removedAny = true;
                            continue;
                        }
                    }

                    // Keep it around for rename/move detection within this batch (and later
                    // batches, so a move split across two debounce windows still keeps its GUID).
                    AddOrphan(asset, asset.RelativePath, asset.FileName, key);
                    batch.PendingRemovals.Add(asset);
                    batch.StructuralChange = true;
                    removedAny = true;
                    Debug.Info($"Asset removed: {asset.FileName}");
                }

                if (!directoryExists)
                {
                    // The directory was deleted or moved out of the project: forget its folder
                    // entry. Nothing to save because the folder is gone.
                    Folders.Remove(key);
                    Debug.Info($"Asset Database: dropped missing folder '{key}'");
                }
                else if (removedAny)
                {
                    batch.FoldersToSave.Add(key);
                    batch.FolderChangePaths.Add(folderPath);
                }
            }

            // Pass 2: updates, additions and orphan adoption across every existing queued
            // folder. Orphans from pass 1 (and earlier batches) are matched by size/mtime, so
            // an externally moved or renamed file keeps its GUID, tags and import settings.
            foreach ((string folderPath, string key) in queuedExisting)
            {
                if (!Folders.TryGetValue(key, out FolderMetadata? folderMeta)) continue;

                Dictionary<string, string> assetFiles;
                try
                {
                    assetFiles = Directory.GetFiles(folderPath)
                        .Where(file => !IsMetadataFilePath(file))
                        .ToDictionary(file => Path.GetFileName(file), StringComparer.OrdinalIgnoreCase);
                }
                catch (Exception ex)
                {
                    Debug.Warning($"Asset Database: could not enumerate '{folderPath}' while scanning for additions", ex);
                    continue;
                }

                bool folderChanged = false;
                string newFolderKey = GetProjectRelativePath(folderPath);

                foreach ((string filename, string filePath) in assetFiles)
                {
                    DateTime lastModified = File.GetLastWriteTime(filePath);

                    if (folderMeta.Assets.TryGetValue(filename, out AssetMetadata? existingAsset))
                    {
                        if (lastModified > existingAsset.LastModified)
                        {
                            UpdateAssetMetadata(existingAsset, filePath);
                            folderChanged = true;
                            // Editing an open script is a change to an existing asset, so it
                            // fires no AssetsUpdated event; the script pipeline listens here.
                            batch.Changes.Add((existingAsset, AssetChangeKind.Updated));
                            Debug.Info($"Asset updated: {existingAsset.FileName}");
                        }
                        continue;
                    }

                    // A file we have never seen may be a rename/move of one we just lost, or a
                    // replacement of a file that was deleted and recreated in this same batch.
                    AssetMetadata? adopted = TryAdoptOrphan(filePath, lastModified, out OrphanedAsset? origin);
                    AssetMetadata newAsset = adopted ?? CreateAssetMetadata(filePath);
                    folderMeta.Assets[filename] = newAsset;
                    AllAssetsByID[newAsset.ID] = newAsset;
                    folderChanged = true;
                    batch.StructuralChange = true;

                    if (adopted != null && origin != null)
                    {
                        bool samePath = string.Equals(origin.RelativePath, newAsset.RelativePath,
                            StringComparison.OrdinalIgnoreCase);
                        bool sameFolder = string.Equals(origin.FolderKey, newFolderKey,
                            StringComparison.OrdinalIgnoreCase);

                        if (samePath)
                        {
                            // Same file name and folder came back within one batch: the bytes
                            // were replaced, so treat it as an update, not a rename.
                            batch.Changes.Add((newAsset, AssetChangeKind.Updated));
                            Debug.Info($"Asset updated: {newAsset.FileName} (GUID preserved: {newAsset.ID})");
                        }
                        else if (sameFolder)
                        {
                            batch.Changes.Add((newAsset, AssetChangeKind.Renamed));
                            Debug.Info($"Asset renamed: {newAsset.FileName} (GUID preserved: {newAsset.ID})");
                        }
                        else
                        {
                            batch.Changes.Add((newAsset, AssetChangeKind.Moved));
                            Debug.Info($"Asset moved: {newAsset.FileName} (GUID preserved: {newAsset.ID})");
                        }
                    }
                    else
                    {
                        batch.Changes.Add((newAsset, AssetChangeKind.Added));
                        Debug.Info($"Asset added: {newAsset.FileName} (GUID: {newAsset.ID})");
                    }
                }

                if (folderChanged)
                {
                    batch.FoldersToSave.Add(key);
                    batch.FolderChangePaths.Add(folderPath);
                }
            }

            // Persist metadata for every folder whose contents changed before raising events,
            // so subscribers that read the database (or a watcher that restarts) see a
            // consistent state. SaveFolderMetadata also removes stale .divmeta names left by a
            // directory rename.
            foreach (string key in batch.FoldersToSave)
            {
                if (!Folders.TryGetValue(key, out FolderMetadata? metadata)) continue;
                string folderPath = Path.Combine(ProjectPath, key);
                if (!Directory.Exists(folderPath)) continue;
                try { SaveFolderMetadata(folderPath, metadata); }
                catch (Exception ex) { Debug.Error($"Asset Database: failed to save metadata for '{folderPath}'", ex); }
            }

            // A removal becomes a Removed event only when the asset was not adopted by a file
            // somewhere else in this same batch. An external move therefore surfaces as one
            // Moved/Renamed event (keeping the GUID, the cached AssetManager instance and any
            // open world attached) rather than Removed + Added.
            foreach (AssetMetadata removedAsset in batch.PendingRemovals)
            {
                if (!IsStillOrphaned(removedAsset)) continue;
                AssetChanged?.Invoke(removedAsset, AssetChangeKind.Removed);
            }

            foreach ((AssetMetadata asset, AssetChangeKind kind) in batch.Changes)
            {
                // A directory rename records Moved for its assets before the removal pass runs;
                // if one of those files vanished too, it is no longer tracked and was already
                // reported as Removed above. Do not report it as moved as well.
                if (!AllAssetsByID.TryGetValue(asset.ID, out AssetMetadata? tracked) ||
                    !ReferenceEquals(tracked, asset))
                {
                    continue;
                }
                AssetChanged?.Invoke(asset, kind);
                if (kind == AssetChangeKind.Moved) AssetMoved?.Invoke(asset.ID);
                else if (kind == AssetChangeKind.Renamed) AssetRenamed?.Invoke(asset.ID);
            }

            if (batch.StructuralChange) AssetsUpdated?.Invoke();

            foreach (string path in batch.FolderChangePaths)
                FolderChanged?.Invoke(path); // Notify UI to update
        }

        /// <summary>
        /// Remaps the in-memory folder keys and asset relative paths for a directory that was
        /// renamed or moved outside the editor. When the old path has no tracked folders or the
        /// destination is already tracked, the new tree is queued so the normal scan and orphan
        /// adoption path handles it instead. A rename that left the project's Assets tree falls
        /// through to the removal sweep, which emits Removed for its assets.
        /// </summary>
        private static void ApplyDirectoryRename(
            string oldPath,
            string newPath,
            string assetsRoot,
            RefreshBatch batch,
            Action<string> enqueueFolder)
        {
            string oldFull = TrimFullPath(oldPath);
            string newFull = TrimFullPath(newPath);
            if (oldFull.Length == 0 || newFull.Length == 0) return;
            if (!IsSameOrChildPath(assetsRoot, oldFull) || PathsEqual(oldFull, assetsRoot)) return;

            string oldRelative = GetProjectRelativePath(oldFull);
            string newRelative = GetProjectRelativePath(newFull);
            bool newInsideAssets = IsSameOrChildPath(assetsRoot, newFull) && Directory.Exists(newFull);

            if (!newInsideAssets)
            {
                // Moved out of the project or deleted: the sweep drops the folder keys and
                // orphans the assets so the next batch emits Removed.
                batch.FolderChangePaths.Add(oldFull);
                return;
            }

            List<KeyValuePair<string, FolderMetadata>> affected = [.. Folders.Where(entry =>
                IsSameOrChildRelativePath(oldRelative, entry.Key))];

            if (affected.Count == 0)
            {
                // Nothing tracked under the old key (for example an untracked folder was
                // renamed): scan the new tree through the normal path.
                enqueueFolder(newFull);
                batch.FolderChangePaths.Add(newFull);
                return;
            }

            List<(string OldKey, string NewKey, FolderMetadata Metadata)> mappings = [];
            foreach ((string oldKey, FolderMetadata metadata) in affected)
            {
                string suffix = oldKey.Length == oldRelative.Length
                    ? string.Empty
                    : oldKey[(oldRelative.Length + 1)..];
                string newKey = suffix.Length == 0 ? newRelative : Path.Combine(newRelative, suffix);

                if (Folders.TryGetValue(newKey, out FolderMetadata? existing) && !ReferenceEquals(existing, metadata))
                {
                    // Destination key is already tracked (partially completed rename or a
                    // leftover empty entry). Do not clobber its metadata; let the scan/adopt
                    // path reconcile both trees.
                    enqueueFolder(newFull);
                    batch.FolderChangePaths.Add(newFull);
                    return;
                }
                mappings.Add((oldKey, newKey, metadata));
            }

            // Remove old keys first so a case-only rename cannot collide with itself.
            foreach ((string oldKey, _, _) in mappings) Folders.Remove(oldKey);

            foreach ((_, string newKey, FolderMetadata metadata) in mappings)
            {
                metadata.FolderPath = newKey;
                metadata.LastScanTime = DateTime.Now;
                Folders[newKey] = metadata;

                string newFolderPath = Path.Combine(ProjectPath, newKey);
                foreach (AssetMetadata asset in metadata.Assets.Values)
                {
                    string newRelativePath = Path.Combine(newKey, asset.FileName);
                    asset.RelativePath = newRelativePath;
                    RemoveOrphanEntries(asset);

                    // Only assets whose file actually arrived at the new location are moved;
                    // a file deleted during the rename is handled by the removal sweep.
                    if (!File.Exists(Path.Combine(ProjectPath, newRelativePath))) continue;
                    batch.Changes.Add((asset, AssetChangeKind.Moved));
                    batch.StructuralChange = true;
                }

                batch.FoldersToSave.Add(newKey);
                batch.FolderChangePaths.Add(newFolderPath);
            }

            batch.FolderChangePaths.Add(oldFull);
            batch.FolderChangePaths.Add(newFull);
        }

        /// <summary>
        /// Loads the metadata of a folder that is not yet in memory, preferring its on-disk
        /// .divmeta when present. Entries are normalised to their actual file location (so a
        /// folder moved outside the editor cannot keep stale relative paths). A GUID that is
        /// still live in memory (a directory moved across parents before the old folder was
        /// swept) reuses that live instance so cached assets and pass-1 relocation detection
        /// keep working; otherwise any orphan tracked under the same GUID is preferred because
        /// it is the in-memory copy from the folder that was just moved or removed.
        /// </summary>
        private static FolderMetadata LoadFolderMetadataFromDisk(
            string folderPath, string relativeFolder, RefreshBatch batch)
        {
            string folderName = Path.GetFileName(folderPath);
            string metadataPath = Path.Combine(folderPath, folderName + ".divmeta");
            FolderMetadata folderMeta;
            bool loadedFromDisk = false;

            if (File.Exists(metadataPath))
            {
                string json = File.ReadAllText(metadataPath);
                folderMeta = JsonSerializer.Deserialize<FolderMetadata>(json, jsonSerializerOptions)
                    ?? new FolderMetadata { FolderPath = relativeFolder };
                loadedFromDisk = true;
            }
            else
            {
                folderMeta = new FolderMetadata { FolderPath = relativeFolder };
            }

            folderMeta.FolderPath = relativeFolder;

            Dictionary<string, AssetMetadata> normalized = new(StringComparer.OrdinalIgnoreCase);
            foreach ((string fileName, AssetMetadata loaded) in folderMeta.Assets)
            {
                string fullPath = Path.Combine(folderPath, fileName);
                string relativePath = GetProjectRelativePath(fullPath);
                AssetMetadata asset = loaded;
                asset.FileName = fileName;
                asset.RelativePath = relativePath;

                if (AllAssetsByID.TryGetValue(asset.ID, out AssetMetadata? live))
                {
                    // The GUID is still tracked from a folder that has not been swept yet (for
                    // example a directory moved across parents with an unchanged leaf name, so
                    // this folder's .divmeta is still canonical). Reuse the live instance so a
                    // cached Asset.RelativePath follows the move in place and the removal pass
                    // can see the asset is still present under its new folder.
                    live.FileName = fileName;
                    live.RelativePath = relativePath;
                    live.Type = DetermineAssetType(fullPath);
                    if (File.Exists(fullPath))
                    {
                        FileInfo liveInfo = new(fullPath);
                        live.LastModified = liveInfo.LastWriteTime;
                        live.FileSize = liveInfo.Length;
                    }
                    asset = live;
                }
                else
                {
                    AssetMetadata? orphan = TakeOrphanByID(asset.ID);
                    if (orphan != null)
                    {
                        orphan.FileName = fileName;
                        orphan.RelativePath = relativePath;
                        orphan.Type = DetermineAssetType(fullPath);
                        if (File.Exists(fullPath))
                        {
                            FileInfo info = new(fullPath);
                            orphan.LastModified = info.LastWriteTime;
                            orphan.FileSize = info.Length;
                        }
                        asset = orphan;
                    }
                    else if (File.Exists(fullPath))
                    {
                        asset.Type = DetermineAssetType(fullPath);
                    }
                }

                normalized[fileName] = asset;
            }
            folderMeta.Assets = normalized;

            if (loadedFromDisk)
            {
                foreach (AssetMetadata asset in folderMeta.Assets.Values)
                {
                    if (AllAssetsByID.ContainsKey(asset.ID)) continue;
                    AllAssetsByID[asset.ID] = asset;
                    batch.StructuralChange = true;
                }
            }
            else
            {
                // New metadata is persisted at the end of the batch even if the folder is empty.
                batch.FoldersToSave.Add(relativeFolder);
            }

            return folderMeta;
        }

        /// <summary>
        /// Removes and returns an orphan entry for an asset GUID, if one is waiting to be
        /// adopted. Used when a folder is reloaded from disk after its in-memory metadata was
        /// cleared by a move/rename so the fresher in-memory copy wins over the old .divmeta.
        /// </summary>
        private static AssetMetadata? TakeOrphanByID(string id)
        {
            if (orphanPool.Count == 0) return null;

            foreach (((long Size, long Ticks) key, List<OrphanedAsset> entries) in orphanPool.ToList())
            {
                OrphanedAsset? match = entries.FirstOrDefault(entry => entry.Metadata.ID == id);
                if (match == null) continue;
                entries.Remove(match);
                if (entries.Count == 0) orphanPool.Remove(key);
                return match.Metadata;
            }
            return null;
        }

        private static bool IsExistingDirectory(string path)
        {
            try { return Directory.Exists(path); }
            catch { return false; }
        }

        private static bool IsMetadataFilePath(string path) =>
            path.EndsWith(".divmeta", StringComparison.OrdinalIgnoreCase);

        private static string? SafeGetDirectoryName(string path)
        {
            try { return Path.GetDirectoryName(path); }
            catch { return null; }
        }

        private static string TrimFullPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
            catch { return string.Empty; }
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

            // A folder only ever owns <folder name>.divmeta. Anything else is left over from a
            // folder rename (in-app or external) and would be read again as stale metadata if
            // the folder is ever reloaded from disk.
            try
            {
                foreach (string oldMetaFile in Directory.GetFiles(folderPath, "*.divmeta", SearchOption.TopDirectoryOnly))
                {
                    if (oldMetaFile.Equals(metadataPath, StringComparison.OrdinalIgnoreCase)) continue;
                    try { File.Delete(oldMetaFile); Debug.Info($"Deleted old metadata file: {oldMetaFile}"); }
                    catch (Exception ex) { Debug.Error($"Failed to delete old metadata file {oldMetaFile}", ex); }
                }
            }
            catch (Exception ex)
            {
                Debug.Warning($"Asset Database: could not clean up old metadata files in '{folderPath}'", ex);
            }
        }

        /// <summary>
        /// Reuses the metadata of a recently removed asset when a file with the same size and
        /// modification time appears under a new name (a rename or a move). Keeping the GUID
        /// means every AssetRef that points at the asset stays valid. The returned origin tells
        /// the caller whether this was a same-path replacement, an in-place rename or a move.
        /// </summary>
        private static AssetMetadata? TryAdoptOrphan(
            string filePath, DateTime lastModified, out OrphanedAsset? origin)
        {
            origin = null;
            if (orphanPool.Count == 0) return null;

            FileInfo info = new FileInfo(filePath);
            string newFileName = Path.GetFileName(filePath);
            OrphanedAsset? chosen = null;

            if (orphanPool.TryGetValue((info.Length, lastModified.Ticks), out List<OrphanedAsset>? exact) &&
                exact.Count > 0)
            {
                // Several files can share a size and timestamp (for example a bulk move of
                // identical assets). Prefer the orphan with the same file name; otherwise take
                // the oldest entry so a deterministic mapping is kept for a whole batch.
                chosen = exact.FirstOrDefault(entry =>
                             string.Equals(entry.FileName, newFileName, StringComparison.OrdinalIgnoreCase))
                         ?? exact[0];
                exact.Remove(chosen);
                if (exact.Count == 0) orphanPool.Remove((info.Length, lastModified.Ticks));
            }
            else
            {
                // Mtime can move by a tick or two across some filesystems: fall back to a size
                // match, but only when it identifies exactly one orphan.
                OrphanedAsset? candidate = null;
                (long Size, long Ticks) candidateKey = default;
                int matches = 0;
                foreach (((long Size, long Ticks) key, List<OrphanedAsset> entries) in orphanPool)
                {
                    foreach (OrphanedAsset entry in entries)
                    {
                        if (entry.Metadata.FileSize != info.Length) continue;
                        candidate = entry;
                        candidateKey = key;
                        matches++;
                    }
                }

                if (matches != 1 || candidate == null) return null;
                chosen = candidate;
                List<OrphanedAsset> list = orphanPool[candidateKey];
                list.Remove(chosen);
                if (list.Count == 0) orphanPool.Remove(candidateKey);
            }

            if (chosen == null) return null;

            origin = chosen;
            AssetMetadata orphan = chosen.Metadata;
            orphan.FileName = newFileName;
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

            foreach ((long Size, long Ticks) key in orphanPool.Keys.ToList())
            {
                List<OrphanedAsset> entries = orphanPool[key];
                entries.RemoveAll(entry => ReferenceEquals(entry.Metadata, asset) || entry.Metadata.ID == asset.ID);
                if (entries.Count == 0) orphanPool.Remove(key);
            }
        }

        /// <summary>Parks a removed asset's metadata in the orphan pool so a file appearing
        /// elsewhere in the same batch can adopt it and keep its GUID.</summary>
        private static void AddOrphan(AssetMetadata asset, string relativePath, string fileName, string folderKey)
        {
            (long Size, long Ticks) key = (asset.FileSize, asset.LastModified.Ticks);
            if (!orphanPool.TryGetValue(key, out List<OrphanedAsset>? entries))
            {
                entries = [];
                orphanPool[key] = entries;
            }
            entries.RemoveAll(entry => entry.Metadata.ID == asset.ID);
            entries.Add(new OrphanedAsset(asset, relativePath, fileName, folderKey));
        }

        /// <summary>
        /// Whether an asset removed in this batch is still waiting in the orphan pool (and was
        /// therefore not adopted by a file elsewhere in the same batch).
        /// </summary>
        private static bool IsStillOrphaned(AssetMetadata asset)
        {
            foreach (List<OrphanedAsset> entries in orphanPool.Values)
                foreach (OrphanedAsset entry in entries)
                    if (ReferenceEquals(entry.Metadata, asset) || entry.Metadata.ID == asset.ID) return true;
            return false;
        }

        /// <summary>Whether a metadata object is still referenced by any in-memory folder.</summary>
        private static bool IsAssetStillInAnyFolder(AssetMetadata asset)
        {
            foreach (FolderMetadata folder in Folders.Values)
                foreach (AssetMetadata candidate in folder.Assets.Values)
                    if (ReferenceEquals(candidate, asset)) return true;
            return false;
        }

        /// <summary>
        /// Records Moved/Renamed/Updated for an asset that is already live under a folder
        /// re-registered in this batch (its metadata was loaded from disk before this stale
        /// folder entry was swept). Keeps caches, open worlds and scripts following the file.
        /// </summary>
        private static void RecordRelocationForLiveAsset(
            AssetMetadata asset, string oldFolderKey, string oldRelativePath, RefreshBatch batch)
        {
            string newRelativePath = asset.RelativePath;
            string newFolderKey = Path.GetDirectoryName(newRelativePath) ?? string.Empty;
            bool samePath = string.Equals(oldRelativePath, newRelativePath, StringComparison.OrdinalIgnoreCase);
            bool sameFolder = string.Equals(oldFolderKey, newFolderKey, StringComparison.OrdinalIgnoreCase);
            AssetChangeKind kind = samePath ? AssetChangeKind.Updated
                : sameFolder ? AssetChangeKind.Renamed
                : AssetChangeKind.Moved;

            // Several stale entries can point at the same live instance; report it once.
            if (!batch.Changes.Contains((asset, kind))) batch.Changes.Add((asset, kind));
            batch.StructuralChange = true;
            Debug.Info($"Asset moved: {asset.FileName} (GUID preserved: {asset.ID})");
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
                ".mat" => AssetType.Material,
                // Roslyn only ever compiles .cs files: HLSL sources are their own asset type so
                // dropping one into the project can never break the script compilation.
                ".cs" => AssetType.Script,
                ".shader" or ".hlsl" => AssetType.Shader,
                // The extension is lower-cased above, so this case must be lower-case too.
                ".dsdf" => AssetType.DSDF,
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

            // One batch: removals across the whole tree run before additions, so a file moved
            // inside the imported tree cannot mint a second GUID in between. FolderChanged is
            // raised for every scanned folder (including the root) at the end of the batch.
            RunRefreshBatch(folders, [], notifyRequestedFolders: true);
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
                // Single-folder refresh with no FolderChanged yet: MoveAsset raises that below
                // once the asset's metadata actually moves.
                RunRefreshBatch([destinationPath], [], notifyRequestedFolders: false);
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
