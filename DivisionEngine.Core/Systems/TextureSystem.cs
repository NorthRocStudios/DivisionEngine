//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.MathLib;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Assets;
using DivisionEngine.Rendering;
using System.Diagnostics;

namespace DivisionEngine.Systems
{
    /// <summary>
    /// Used for manipulating all project textures.
    /// </summary>
    public class TextureSystem : SystemBase
    {
        public override SystemScope Scope => SystemScope.App;

        // A project open and an asset scan raise several AssetsUpdated events in a
        // burst. Starting the reload for every one of them rebuilt the buffer while
        // the asset database was still being populated, and let several reloads run
        // at once. Wait for the burst to go quiet first.
        private const long ReloadStartDelayMs = 120;

        private static uint[]? _allTextureData = [];
        private static TextureMetadata[]? _allTextureMetadata = [];

        /// <summary>
        /// All texture data flattened into a single array (for GPU buffer).
        /// Freed by <see cref="FreeCPUTextureData"/> after upload.
        /// </summary>
        public static uint[]? AllTextureData { get => _allTextureData; private set => _allTextureData = value; }

        /// <summary>
        /// Metadata for each texture (resolution, offset in buffer).
        /// Freed alongside <see cref="AllTextureData"/>.
        /// </summary>
        public static TextureMetadata[]? AllTextureMetadata { get => _allTextureMetadata; private set => _allTextureMetadata = value; }

        /// <summary>
        /// How many textures were loaded on latest texture buffer rebuild.
        /// </summary>
        public static int LastLoadedTextureCount { get; private set; } = 0;

        /// <summary>
        /// The texture buffer size on the latest texture buffer rebuild.
        /// </summary>
        public static int LastLoadedTextureBufferSize { get; private set; } = 0;

        /// <summary>
        /// Raised when texture data has fully loaded or been modified.
        /// </summary>
        public static event Action? UpdatedTextureData;

        /// <summary>
        /// Raised when a texture load begins.
        /// </summary>
        public static event Action? StartedLoadingTextureData;

        /// <summary>
        /// 0.0 - 1.0, the progress of the texture loader when active. Kept for callers
        /// that only need a number; the editor reads <see cref="ActiveLoad"/> instead.
        /// </summary>
        public static float TextureLoadProgress => Volatile.Read(ref textureLoadProgress);

        /// <summary>
        /// The texture reload currently in progress, or <c>null</c> when no reload is
        /// running. This is the source of truth the editor's task list polls, so a
        /// world reload can never orphan a loading task the way a one-shot "started"
        /// event could.
        /// </summary>
        public static TextureLoadStatus? ActiveLoad => Volatile.Read(ref activeLoad);

        /// <summary>
        /// The last reload that finished, whether it succeeded or failed. Used by the
        /// editor to describe the task while it fades out.
        /// </summary>
        public static TextureLoadStatus? LastLoad => Volatile.Read(ref lastLoad);

        private static readonly Dictionary<string, int> textureIdToIndex = [];
        private static List<string> textureOrder = [];
        private static readonly Lock textureLock = new();

        // Guards the reload request/queue state. Pixel buffers are guarded by
        // textureLock; when both are needed loadSync is always taken first.
        private static readonly Lock loadSync = new();
        private static bool reloadRequested;
        private static long reloadVersion;
        private static long dirtyTimestamp = Stopwatch.GetTimestamp();
        private static bool loadingTextures;
        private static long nextLoadSessionId;
        private static TextureLoadStatus? activeLoad;
        private static TextureLoadStatus? lastLoad;
        private static float textureLoadProgress;

        // Snapshot of texture asset IDs the system last knew about. Additions or
        // removals of textures trigger a reload; unrelated asset changes do not
        private static HashSet<string> knownTextureIds = [];
        private static readonly Lock knownTextureLock = new();
        private bool subscribed;

        public override void Render()
        {
            // Only the current world's TextureSystem drives reloads
            //if (!ReferenceEquals(WorldManager.CurrentWorld?.GetSystem<TextureSystem>(), this)) return;

            TryStartPendingLoad();

            // Default texture so the pipeline never reads a zero-length buffer
            if (AllTextureMetadata == null || AllTextureData == null) return;
            if (AllTextureMetadata.Length < 1 || AllTextureData.Length < 1)
            {
                AllTextureMetadata = [new TextureMetadata { bufferOffset = 0, resolution = 1, mipCount = 1 }];
                AllTextureData = [0];
            }
        }

        public override void Awake()
        {
            if (subscribed) return;
            subscribed = true;

            // World start: (re)attach the asset/project listeners. AppStart is app-lifetime only,
            // and world-start is where per-world wiring belongs - Unload removes these again.
            //
            // Deliberately do not reset the loader here. Loading state is static and a
            // world reload can happen while the previous world's reload is in flight;
            // resetting the flag used to let two loads run concurrently and then race
            // to overwrite the texture buffer.
            AssetDatabase.AssetsUpdated += OnAssetsUpdated;
            AssetDatabase.AssetChanged += OnAssetChanged;
            ProjectManager.ProjectLoaded += OnProjectLoaded;
            ProjectManager.ProjectClosing += OnProjectClosing;
            ProjectManager.ProjectClosed += OnProjectClosed;
        }

        public override void Unload()
        {
            if (!subscribed) return;
            subscribed = false;

            AssetDatabase.AssetsUpdated -= OnAssetsUpdated;
            AssetDatabase.AssetChanged -= OnAssetChanged;
            ProjectManager.ProjectLoaded -= OnProjectLoaded;
            ProjectManager.ProjectClosing -= OnProjectClosing;
            ProjectManager.ProjectClosed -= OnProjectClosed;
        }

        private static void OnAssetsUpdated()
        {
            HashSet<string> currentIds = [];
            foreach (AssetMetadata meta in AssetDatabase.GetAssetsByType(AssetType.Texture))
                currentIds.Add(meta.ID);

            // Remember the snapshot that was just compared. Without storing it the
            // comparison was true for every update once the project had a texture, so any
            // unrelated asset event (import, move, rename, script add) re-decoded the whole
            // project's textures. Only an actual change to the texture set should reload.
            bool changed;
            lock (knownTextureLock)
            {
                changed = !currentIds.SetEquals(knownTextureIds);
                if (changed) knownTextureIds = currentIds;
            }

            // MarkDirty takes loadSync and the documented lock order is loadSync first,
            // so it is called after knownTextureLock is released.
            if (changed) MarkDirty();
        }

        /// <summary>
        /// Reacts to per-asset change events. Overwriting a texture in place changes its
        /// bytes but not the set of texture ids, so <see cref="OnAssetsUpdated"/>'s id-set
        /// comparison deliberately ignores it; this is the path that makes overwritten PNGs
        /// reload. Removals/additions are handled by the id-set comparison, and a
        /// move/rename keeps the same bytes, so only Updated marks the buffer dirty here.
        /// </summary>
        private static void OnAssetChanged(AssetMetadata asset, AssetChangeKind kind)
        {
            if (asset.Type != AssetType.Texture) return;
            if (kind == AssetChangeKind.Updated) MarkDirty();
        }

        private static void OnProjectLoaded()
        {
            lock (knownTextureLock) knownTextureIds.Clear();
            MarkDirty();
        }

        private static void OnProjectClosing()
        {
            // Invalidate an in-flight reload at the very start of project teardown.
            // ProjectClosed fires after the asset database and asset manager are
            // already gone; waiting for that would let a reload race through its
            // commit in between and briefly upload the outgoing project's textures
            // into the incoming project.
            MarkDirty();
        }

        private static void OnProjectClosed()
        {
            lock (knownTextureLock) knownTextureIds.Clear();
            MarkDirty();
        }

        /// <summary>
        /// Flags the texture buffer for a full rebuild. Because this system does
        /// not cache per-texture pixel data, any change - add, remove, edit
        /// import settings - results in a full reload. Requests are coalesced and
        /// started from the render thread after a short quiet period.
        /// </summary>
        public static void MarkDirty()
        {
            lock (loadSync)
            {
                reloadRequested = true;
                reloadVersion++;
                dirtyTimestamp = Stopwatch.GetTimestamp();
            }
        }

        /// <summary>
        /// Loads every texture in the asset database and rebuilds the flat GPU
        /// buffer. Decode and mip generation run in parallel across thread-pool
        /// tasks; the resulting mip chains are consumed by the flat buffer build
        /// and then discarded.
        /// </summary>
        /// <remarks>
        /// At most one reload session runs at a time. Requests that arrive while a
        /// session is running are folded into the same session: the old attempt is
        /// discarded before it publishes anything and the session retries against
        /// the newest asset state.
        /// </remarks>
        public static Task LoadAllTexturesAsync()
        {
            long loadId, version;
            bool clearWithoutProject = false;

            lock (loadSync)
            {
                if (loadingTextures)
                {
                    reloadRequested = true;
                    reloadVersion++;
                    dirtyTimestamp = Stopwatch.GetTimestamp();
                    return Task.CompletedTask;
                }

                if (!ProjectManager.IsCurrentLoaded)
                {
                    clearWithoutProject = true;
                    loadId = 0;
                    version = 0;
                }
                else
                {
                    reloadRequested = false;
                    loadingTextures = true;
                    loadId = ++nextLoadSessionId;
                    version = reloadVersion;
                }
            }

            if (clearWithoutProject)
            {
                ClearAll();
                NotifyTextureDataUpdated();
                return Task.CompletedTask;
            }

            return RunLoadSessionAsync(loadId, version);
        }

        /// <summary>
        /// Starts a queued reload once its dirty burst has settled. Called from the
        /// render thread every frame.
        /// </summary>
        private static void TryStartPendingLoad()
        {
            long loadId = 0, version = 0;
            bool clearWithoutProject = false;

            lock (loadSync)
            {
                if (loadingTextures || !reloadRequested) return;

                double elapsedMs = Stopwatch.GetElapsedTime(dirtyTimestamp).TotalMilliseconds;
                if (elapsedMs < ReloadStartDelayMs) return;

                if (!ProjectManager.IsCurrentLoaded)
                {
                    reloadRequested = false;
                    clearWithoutProject = true;
                }
                else
                {
                    reloadRequested = false;
                    loadingTextures = true;
                    loadId = ++nextLoadSessionId;
                    version = reloadVersion;
                }
            }

            if (clearWithoutProject)
            {
                ClearAll();
                NotifyTextureDataUpdated();
                return;
            }

            _ = RunLoadSessionAsync(loadId, version);
        }

        private static bool IsReloadStale(long version) =>
            Volatile.Read(ref reloadVersion) != version;

        /// <summary>
        /// True when this attempt belongs to a project that is no longer current. A
        /// session can survive a project switch long enough for its already-running
        /// decode tasks to resolve relative paths against the new project, so workers
        /// check this before touching files and suppress the resulting "missing file"
        /// warnings instead of logging one per texture.
        /// </summary>
        private static bool IsLoadContextChanged(long version, string projectPath) =>
            IsReloadStale(version) ||
            !string.Equals(ProjectManager.CurrentProjectPath, projectPath, StringComparison.OrdinalIgnoreCase);

        private static async Task RunLoadSessionAsync(long loadId, long version)
        {
            try
            {
                PublishLoadStatus(loadId, "Preparing textures", 0, 0, 0f);

                try
                {
                    StartedLoadingTextureData?.Invoke();
                }
                catch (Exception ex)
                {
                    // A listener must not be able to abort the load or leave the
                    // progress state stuck.
                    Debug.Warning("Texture System: a StartedLoadingTextureData subscriber threw", ex);
                }

                while (true)
                {
                    LoadAttempt attempt;
                    try
                    {
                        attempt = await LoadTexturesOnceAsync(loadId, version);
                    }
                    catch (Exception ex)
                    {
                        Debug.Error("Texture System: unexpected failure while loading textures", ex);
                        attempt = LoadAttempt.Failure(ex.Message, 0, 0, ex.Message);
                    }

                    if (attempt.Outcome == LoadAttemptOutcome.Stale)
                    {
                        if (!ProjectManager.IsCurrentLoaded)
                        {
                            attempt = LoadAttempt.Failure("No project is currently loaded", 0, 0);
                        }
                        else
                        {
                            // Asset updates can arrive in a burst (opening a project,
                            // dropping in several files). Give them a moment to settle,
                            // then rebuild against the newest state instead of
                            // publishing results we already know are outdated.
                            await Task.Delay((int)ReloadStartDelayMs);

                            // This session is already servicing the request; consume
                            // it so the render loop does not start a duplicate reload
                            // once this attempt succeeds.
                            lock (loadSync)
                            {
                                reloadRequested = false;
                                version = reloadVersion;
                            }
                            continue;
                        }
                    }

                    FinishLoadSession(loadId, attempt);
                    return;
                }
            }
            finally
            {
                bool abandoned;
                lock (loadSync)
                {
                    loadingTextures = false;
                    abandoned = activeLoad != null && activeLoad.Id == loadId;
                }

                // A subscriber or an unexpected exception can abort the session before
                // FinishLoadSession runs. Never leave an active load behind: the editor
                // task list would otherwise show a task that can never progress again.
                if (abandoned)
                {
                    const string message = "Texture loading stopped unexpectedly";
                    TextureLoadStatus final = new(
                        loadId, message, 0, 0, 1f,
                        IsComplete: true, Succeeded: false, Error: message);

                    Volatile.Write(ref lastLoad, final);
                    Volatile.Write(ref textureLoadProgress, 1f);
                    Volatile.Write(ref activeLoad, null);
                    Debug.Warning($"Texture System: {message}");
                }
            }
        }

        private static async Task<LoadAttempt> LoadTexturesOnceAsync(long loadId, long version)
        {
            if (!ProjectManager.IsCurrentLoaded)
            {
                ClearAll();
                return LoadAttempt.Failure("No project is currently loaded");
            }

            string projectPath = ProjectManager.CurrentProjectPath ?? string.Empty;

            List<AssetMetadata> textureMetadatas = [.. AssetDatabase.GetAssetsByType(AssetType.Texture)];
            int metadataCount = textureMetadatas.Count;

            if (metadataCount == 0)
            {
                ClearAll();
                NotifyTextureDataUpdated();
                return LoadAttempt.Success("No textures in project", 0, 0);
            }

            PublishLoadStatus(loadId, $"Preparing textures ({metadataCount})", 0, metadataCount, 0.01f);

            AssetManager? assetManager = ProjectManager.AssetManager;
            if (assetManager == null)
            {
                ClearAll();
                return LoadAttempt.Failure("Asset manager is not available", 0, metadataCount);
            }

            // Prepare TextureAssets (metadata only - cheap, sequential is fine)
            List<TextureAsset> textures = [];
            for (int i = 0; i < metadataCount; i++)
            {
                if (IsLoadContextChanged(version, projectPath)) return LoadAttempt.Stale();

                TextureAsset? texture = await assetManager.LoadAssetAsync<TextureAsset>(textureMetadatas[i].ID);
                if (texture != null) textures.Add(texture);

                int done = i + 1;
                if (done == 1 || done == metadataCount || (done & 7) == 0)
                {
                    float fraction = 0.01f + 0.09f * done / metadataCount;
                    PublishLoadStatus(loadId, $"Preparing textures ({done}/{metadataCount})", done, metadataCount, fraction);
                }
            }

            if (IsLoadContextChanged(version, projectPath)) return LoadAttempt.Stale();

            if (textures.Count == 0)
            {
                Debug.Warning("Texture System: No textures could be prepared");
                ClearAll();
                NotifyTextureDataUpdated();
                return LoadAttempt.Failure("No textures could be prepared", 0, metadataCount);
            }

            int textureCount = textures.Count;

            // Decode + build mip chains in parallel. Indexed results preserve the
            // asset order regardless of completion order.
            var results = new (TextureAsset Asset, List<uint[]>? MipChain, int Width, int Height)[textureCount];
            int processed = 0;
            int failed = 0;
            object progressLock = new();

            Task[] tasks = new Task[textureCount];
            for (int i = 0; i < textureCount; i++)
            {
                int index = i;
                tasks[index] = Task.Run(() =>
                {
                    TextureAsset asset = textures[index];
                    bool failedThisTexture = false;

                    try
                    {
                        if (IsLoadContextChanged(version, projectPath)) return;

                        var (pixels, w, h) = asset.GetPixelData();
                        if (IsLoadContextChanged(version, projectPath)) return;

                        int naturalMax = (int)math.floor(math.log2(math.max(w, h))) + 1;
                        int maxLevels = math.clamp(
                            asset.MaxMipmap <= 0 ? naturalMax : asset.MaxMipmap,
                            1, naturalMax);

                        List<uint[]> mips = BuildMipChain(pixels, w, h, maxLevels);
                        results[index] = (asset, mips, w, h);
                    }
                    catch (Exception ex)
                    {
                        failedThisTexture = true;

                        // A project switch makes the old relative paths invalid. That
                        // is expected cancellation, not a texture failure, so do not
                        // spam one warning per texture in the outgoing project.
                        if (!IsLoadContextChanged(version, projectPath))
                            Debug.Warning($"Texture System: Failed to load {asset.Metadata.FileName}: {ex.Message}");
                    }
                    finally
                    {
                        lock (progressLock)
                        {
                            processed++;
                            if (failedThisTexture) failed++;

                            if (processed == 1 || processed == textureCount || (processed & 3) == 0)
                            {
                                float fraction = 0.10f + 0.85f * processed / textureCount;
                                PublishLoadStatus(loadId,
                                    $"Loading textures ({processed}/{textureCount})",
                                    processed, textureCount, fraction);
                            }
                        }
                    }
                });
            }

            await Task.WhenAll(tasks);

            if (IsLoadContextChanged(version, projectPath)) return LoadAttempt.Stale();

            // Build the flat buffer. Mip chains are consumed here and then become
            // eligible for collection - nothing keeps them alive.
            int totalPixels = 0;
            for (int i = 0; i < results.Length; i++)
            {
                List<uint[]>? mips = results[i].MipChain;
                if (mips == null) continue;
                foreach (uint[] level in mips) totalPixels += level.Length;
            }

            if (totalPixels == 0)
            {
                Debug.Warning("Texture System: No textures loaded successfully");
                ClearAll();
                NotifyTextureDataUpdated();
                return LoadAttempt.Failure("No textures loaded successfully", 0, textureCount);
            }

            PublishLoadStatus(loadId, "Building texture buffer", processed, textureCount, 0.96f);

            uint[] flat = new uint[totalPixels];
            List<TextureMetadata> metas = new(results.Length);
            List<string> order = new(results.Length);
            int offset = 0;

            for (int i = 0; i < results.Length; i++)
            {
                var (asset, mips, w, h) = results[i];
                if (mips == null) continue;

                metas.Add(new TextureMetadata
                {
                    bufferOffset = offset,
                    resolution = new int2(w, h),
                    mipCount = mips.Count,
                    cubemapLayout = (int)asset.CubemapLayout,
                });
                order.Add(asset.ID);

                foreach (uint[] level in mips)
                {
                    Array.Copy(level, 0, flat, offset, level.Length);
                    offset += level.Length;
                }
            }

            int loaded = metas.Count;

            // Commit only if no newer request arrived and the same project is still
            // loaded. The version bump covers project teardown; the path check is a
            // defensive second gate for the tiny window before that bump lands.
            lock (loadSync)
            {
                if (version != reloadVersion ||
                    !string.Equals(ProjectManager.CurrentProjectPath, projectPath, StringComparison.OrdinalIgnoreCase))
                    return LoadAttempt.Stale();

                lock (textureLock)
                {
                    textureOrder = order;
                    textureIdToIndex.Clear();
                    for (int i = 0; i < order.Count; i++) textureIdToIndex[order[i]] = i;
                }

                AllTextureData = flat;
                AllTextureMetadata = [.. metas];
                LastLoadedTextureCount = loaded;
                LastLoadedTextureBufferSize = flat.Length;
            }

            NotifyTextureDataUpdated();

            string message = failed > 0
                ? $"Loaded {loaded} of {textureCount} textures ({failed} failed)"
                : loaded == 1 ? "Loaded 1 texture" : $"Loaded {loaded} textures";

            return LoadAttempt.Success(message, loaded, textureCount, failed);
        }

        private static void NotifyTextureDataUpdated()
        {
            try
            {
                UpdatedTextureData?.Invoke();
            }
            catch (Exception ex)
            {
                Debug.Warning("Texture System: an UpdatedTextureData subscriber threw", ex);
            }
        }

        private static void PublishLoadStatus(long loadId, string stage, int loaded, int total, float fraction)
        {
            float clamped = float.IsNaN(fraction) ? 0f : math.clamp(fraction, 0f, 1f);

            Volatile.Write(ref activeLoad, new TextureLoadStatus(
                loadId, stage, loaded, total, clamped, IsComplete: false, Succeeded: true));
            Volatile.Write(ref textureLoadProgress, clamped);
        }

        private static void FinishLoadSession(long loadId, LoadAttempt attempt)
        {
            bool succeeded = attempt.Outcome == LoadAttemptOutcome.Success;

            TextureLoadStatus final = new(
                loadId,
                attempt.Message,
                attempt.Loaded,
                attempt.Total,
                1f,
                IsComplete: true,
                Succeeded: succeeded,
                Error: attempt.Error);

            // Publish the completion before clearing the active load: a UI that sees
            // ActiveLoad go null reads LastLoad to describe what just finished.
            Volatile.Write(ref lastLoad, final);
            Volatile.Write(ref textureLoadProgress, 1f);
            Volatile.Write(ref activeLoad, null);

            if (succeeded) Debug.Info($"Texture System: {attempt.Message}");
            else Debug.Warning($"Texture System: {attempt.Message}");
        }

        private enum LoadAttemptOutcome
        {
            Success,
            Failed,
            Stale,
        }

        private readonly record struct LoadAttempt(
            LoadAttemptOutcome Outcome,
            string Message,
            int Loaded,
            int Total,
            int Failed,
            string? Error)
        {
            public static LoadAttempt Success(string message, int loaded, int total, int failed = 0) =>
                new(LoadAttemptOutcome.Success, message, loaded, total, failed, null);

            public static LoadAttempt Failure(string message, int loaded = 0, int total = 0, string? error = null) =>
                new(LoadAttemptOutcome.Failed, message, loaded, total, 0, error ?? message);

            public static LoadAttempt Stale() =>
                new(LoadAttemptOutcome.Stale, string.Empty, 0, 0, 0, null);
        }

        /// <summary>
        /// Builds a mip chain from the given base level. The base level is
        /// included as the first element of the result. Purely CPU-bound and
        /// synchronous - callers running it in parallel are responsible for the
        /// threading (see <see cref="LoadAllTexturesAsync"/>).
        /// </summary>
        private static List<uint[]> BuildMipChain(uint[] baseLevel, int width, int height, int maxLevels)
        {
            List<uint[]> levels = new(maxLevels) { baseLevel };
            int w = width, h = height;
            uint[] prev = baseLevel;

            while ((w > 1 || h > 1) && levels.Count < maxLevels)
            {
                int nw = math.max(1, w / 2);
                int nh = math.max(1, h / 2);
                uint[] next = new uint[nw * nh];

                // Capture for closure clarity - these don't change inside the loops
                int srcW = w, srcH = h;
                uint[] src = prev;

                for (int y = 0; y < nh; y++)
                {
                    int y0 = math.min(y * 2, srcH - 1);
                    int y1 = math.min(y * 2 + 1, srcH - 1);
                    int rowOut = y * nw;
                    int rowIn0 = y0 * srcW;
                    int rowIn1 = y1 * srcW;

                    for (int x = 0; x < nw; x++)
                    {
                        int x0 = math.min(x * 2, srcW - 1);
                        int x1 = math.min(x * 2 + 1, srcW - 1);
                        next[rowOut + x] = AveragePixels(
                            src[rowIn0 + x0], src[rowIn0 + x1],
                            src[rowIn1 + x0], src[rowIn1 + x1]);
                    }
                }

                levels.Add(next);
                prev = next;
                w = nw; h = nh;
            }
            return levels;
        }

        private static uint AveragePixels(uint a, uint b, uint c, uint d)
        {
            int r = (UnpackChannel(a, 0) + UnpackChannel(b, 0) + UnpackChannel(c, 0) + UnpackChannel(d, 0)) / 4;
            int g = (UnpackChannel(a, 1) + UnpackChannel(b, 1) + UnpackChannel(c, 1) + UnpackChannel(d, 1)) / 4;
            int b_ = (UnpackChannel(a, 2) + UnpackChannel(b, 2) + UnpackChannel(c, 2) + UnpackChannel(d, 2)) / 4;
            int al = (UnpackChannel(a, 3) + UnpackChannel(b, 3) + UnpackChannel(c, 3) + UnpackChannel(d, 3)) / 4;
            return (uint)((r << 24) | (g << 16) | (b_ << 8) | al);
        }

        private static int UnpackChannel(uint packed, int channel)
        {
            int shift = channel switch { 0 => 24, 1 => 16, 2 => 8, 3 => 0, _ => 0 };
            return (int)((packed >> shift) & 0xFF);
        }

        /// <summary>
        /// Test/CLI hook: installs a synthetic texture into the GPU texture buffer without
        /// a project or asset database, so headless tests can exercise textured materials.
        /// The caller assigns <paramref name="assetId"/> to a material's texture reference;
        /// <see cref="GetTextureMetadataIndex"/> resolves it like a loaded asset.
        /// </summary>
        /// <param name="assetId">Asset id to register for the synthetic texture.</param>
        /// <param name="pixels">Packed RGBA pixels, row-major, top-left origin.</param>
        /// <param name="width">Texture width in texels.</param>
        /// <param name="height">Texture height in texels.</param>
        /// <param name="cubemapLayout">Cubemap layout flag.</param>
        /// <param name="generateMips">When true a full mip chain is generated, so the
        /// texture behaves like an imported asset at distance.</param>
        /// <returns>The texture metadata index, or -1 for invalid input.</returns>
        public static int InstallTestTexture(string assetId, uint[] pixels, int width, int height,
            int cubemapLayout = 0, bool generateMips = false)
        {
            int[] indices = InstallTestTextures(
                [(assetId, pixels, width, height, cubemapLayout)], generateMips);
            return indices.Length > 0 ? indices[0] : -1;
        }

        /// <summary>
        /// Test/CLI hook: installs several synthetic textures in one go. Each call appends
        /// to the textures already installed, so a test can set up a whole material (for
        /// example a terrain's ground, cliff and snow layers) without a project.
        /// </summary>
        /// <param name="textures">Textures to append, as (asset id, RGBA pixels, width, height,
        /// cubemap layout).</param>
        /// <param name="generateMips">When true every texture gets a full mip chain.</param>
        /// <returns>One metadata index per input texture (-1 for invalid entries).</returns>
        public static int[] InstallTestTextures(
            IReadOnlyList<(string AssetId, uint[] Pixels, int Width, int Height, int CubemapLayout)> textures,
            bool generateMips = false)
        {
            if (textures == null || textures.Count == 0) return [];

            List<uint> pixelData = _allTextureData != null ? [.. _allTextureData] : [];
            List<TextureMetadata> metas = _allTextureMetadata != null ? [.. _allTextureMetadata] : [];
            int[] indices = new int[textures.Count];

            lock (textureLock)
            {
                for (int i = 0; i < textures.Count; i++)
                {
                    (string assetId, uint[] pixels, int width, int height, int layout) = textures[i];
                    if (string.IsNullOrEmpty(assetId) || pixels == null || width < 1 || height < 1 ||
                        pixels.Length != width * height)
                    {
                        indices[i] = -1;
                        continue;
                    }

                    int index = metas.Count;

                    // Same chain the asset loader builds, so tests exercise the real mip
                    // selection and trilinear filtering paths.
                    List<uint[]> mips = generateMips
                        ? BuildMipChain(pixels, width, height, math.clamp(
                            (int)math.floor(math.log2(math.max(width, height))) + 1, 1, 16))
                        : [pixels];

                    metas.Add(new TextureMetadata
                    {
                        bufferOffset = pixelData.Count,
                        resolution = new int2(width, height),
                        mipCount = mips.Count,
                        cubemapLayout = layout,
                    });
                    foreach (uint[] level in mips) pixelData.AddRange(level);

                    if (!textureOrder.Contains(assetId)) textureOrder.Add(assetId);
                    textureIdToIndex[assetId] = index;
                    indices[i] = index;
                }
            }

            if (metas.Count == 0) return indices;

            _allTextureData = [.. pixelData];
            _allTextureMetadata = [.. metas];
            LastLoadedTextureCount = metas.Count;
            LastLoadedTextureBufferSize = pixelData.Count;

            Debug.Info($"Texture System: installed {textures.Count} synthetic test texture(s), " +
                $"{metas.Count} total ({pixelData.Count} pixels)");

            // A pipeline that already uploaded its texture buffer has to rebuild it.
            NotifyTextureDataUpdated();
            return indices;
        }

        /// <summary>
        /// Test/CLI hook: removes synthetic textures and returns the system to its empty state.
        /// </summary>
        public static void ClearTestTextures() => ClearAll();

        public static int GetTextureMetadataIndex(string assetId)
        {
            lock (textureLock)
                return textureIdToIndex.TryGetValue(assetId, out int index) ? index : -1;
        }

        public static void UnloadAll()
        {
            ClearAll();
            Debug.Info("Texture System: Unloaded all textures");
        }

        private static void ClearAll()
        {
            AllTextureData = [];
            AllTextureMetadata = [];
            LastLoadedTextureCount = 0;
            LastLoadedTextureBufferSize = 0;
            lock (textureLock)
            {
                textureOrder.Clear();
                textureIdToIndex.Clear();
            }
        }

        /// <summary>
        /// Frees the CPU-side flat buffer. Called by the render pipeline after
        /// the GPU upload completes - once this runs, the textures live only on
        /// the GPU, and CPU texture memory is effectively zero.
        /// </summary>
        public static void FreeCPUTextureData()
        {
            _allTextureData = null;
            _allTextureMetadata = null;
            Debug.Info("Texture System: Freed CPU texture data");
        }
    }
}
