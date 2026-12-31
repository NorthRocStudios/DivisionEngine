//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Projects.Assets
{
    /// <summary>
    /// Load state for an asset. Purely informational - callers should not make
    /// behavioral decisions based on this. Kept so the assets window can tint
    /// tiles by state and the properties panel can show a status row.
    /// </summary>
    public enum AssetLoadState
    {
        Unloaded = 0,
        Loading = 1,
        Loaded = 2
    }

    /// <summary>
    /// Caches loaded assets for the current project. Loading is idempotent -
    /// repeated calls return the same instance while it stays cached. Because
    /// textures hold no pixel data (see <see cref="TextureAsset"/>), a
    /// "texture load" is just a metadata read.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One manager is created per loaded project and disposed when the project closes. It
    /// subscribes to <see cref="AssetDatabase.AssetChanged"/> for that lifetime: an asset
    /// edited or deleted on disk is dropped from the cache (and unloaded) so the next load
    /// reads the new file instead of returning stale decoded data. Moves and renames are
    /// metadata-only; the cached instance is kept and follows its file because
    /// <see cref="Asset.RelativePath"/> reads through the shared metadata object.
    /// </para>
    /// <para>
    /// All cache/state access is guarded by <see cref="gate"/>; events are always raised
    /// outside the lock. A per-asset generation counter stops a load that was already in
    /// flight when the file changed from caching its now-stale result.
    /// </para>
    /// </remarks>
    public class AssetManager : IDisposable
    {
        private readonly Dictionary<string, Asset> cache = [];
        private readonly Dictionary<string, AssetLoadState> states = [];
        // Bumped whenever an id is invalidated/unloaded. A load that started before the bump
        // must not publish its (now stale) instance into the cache.
        private readonly Dictionary<string, long> generations = [];
        private readonly Lock gate = new();
        // Bumped by UnloadAll so in-flight loads from before a project close cannot cache
        // into the cleared manager.
        private long epoch;
        private bool subscribed;
        private bool disposed;

        /// <summary>
        /// Raised whenever an asset's cache entry changes. Fires at most twice
        /// per asset load (Loading, Loaded) and once on unload or invalidation.
        /// </summary>
        public event Action<string, AssetLoadState>? AssetLoadStateChanged;

        /// <summary>
        /// Raised after an on-disk change invalidated a cached asset entry: the file was
        /// updated (the cached instance was unloaded and reloads fresh on the next load) or
        /// removed (the cached instance is gone). Moved and renamed assets keep their cached
        /// instance, so they do not raise this; the database raises <see cref="AssetDatabase.AssetChanged"/>
        /// for every individual change.
        /// </summary>
        public event Action<string, AssetChangeKind>? AssetInvalidated;

        public AssetManager()
        {
            // AssetDatabase is static and outlives projects; this manager is created per
            // project in ProjectManager.InitializeAssetSystem and disposed in CloseProject.
            AssetDatabase.AssetChanged += OnAssetChanged;
            subscribed = true;
        }

        /// <summary>Returns the cached asset, or null if not currently loaded.</summary>
        public Asset? Get(string id)
        {
            lock (gate) return cache.GetValueOrDefault(id);
        }

        /// <summary>Typed variant of <see cref="Get"/>.</summary>
        public T? Get<T>(string id) where T : Asset
        {
            lock (gate) return cache.GetValueOrDefault(id) as T;
        }

        /// <summary>Current load state of an asset.</summary>
        public AssetLoadState GetLoadState(string id)
        {
            lock (gate) return states.GetValueOrDefault(id, AssetLoadState.Unloaded);
        }

        /// <summary>
        /// Loads an asset and caches it. Idempotent: if the asset is already
        /// cached, the cached instance is returned immediately. Returns null
        /// if the asset metadata is missing, has the wrong type, or fails to
        /// load.
        /// </summary>
        public async Task<T?> LoadAssetAsync<T>(string id) where T : Asset
        {
            // If the file changes while a load is in flight the stale instance is dropped and
            // the load retried against the new metadata. Three attempts covers a burst of
            // rapid saves without letting a constantly changing file livelock the caller.
            const int maxAttempts = 3;
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                long generation;
                long startEpoch;
                lock (gate)
                {
                    if (cache.TryGetValue(id, out Asset? existing)) return existing as T;
                    generation = generations.GetValueOrDefault(id);
                    startEpoch = epoch;
                }

                AssetMetadata? metadata = AssetDatabase.GetAssetMetadataByID(id);
                if (metadata == null) return null;
                if (metadata.Type != AssetDatabase.GetAssetType<T>()) return null;

                Asset? asset = CreateAssetFromMetadata(metadata);
                if (asset == null) return null;

                SetState(id, AssetLoadState.Loading);

                bool ok;
                try { ok = await asset.LoadAsync(); }
                catch (Exception ex)
                {
                    Debug.Error($"Asset Manager: load threw for {metadata.FileName}", ex);
                    if (IsCurrentLoad(id, generation, startEpoch)) SetState(id, AssetLoadState.Unloaded);
                    return null;
                }

                if (!ok)
                {
                    if (IsCurrentLoad(id, generation, startEpoch)) SetState(id, AssetLoadState.Unloaded);
                    return null;
                }

                bool cacheIt;
                bool epochChanged;
                lock (gate)
                {
                    epochChanged = epoch != startEpoch;
                    cacheIt = !epochChanged && generations.GetValueOrDefault(id) == generation;
                    if (cacheIt)
                    {
                        cache[id] = asset;
                        states[id] = AssetLoadState.Loaded;
                    }
                }

                if (!cacheIt)
                {
                    // The file changed (or the project closed) while we were loading. Never
                    // publish stale bytes: drop this instance and retry when the project is
                    // still open.
                    asset.Unload();
                    if (epochChanged) return null;
                    continue;
                }

                AssetLoadStateChanged?.Invoke(id, AssetLoadState.Loaded);
                return asset as T;
            }

            return null;
        }

        /// <summary>
        /// Removes an asset from the cache and calls its <see cref="Asset.Unload"/>.
        /// No-op if the asset isn't cached.
        /// </summary>
        public void UnloadAsset(string id)
        {
            Asset? removed;
            lock (gate)
            {
                generations[id] = generations.GetValueOrDefault(id) + 1;
                if (!cache.Remove(id, out removed)) return;
            }
            try { removed.Unload(); }
            catch (Exception ex) { Debug.Warning($"Asset Manager: unload threw for {removed.Metadata.FileName}", ex); }
            SetState(id, AssetLoadState.Unloaded);
        }

        /// <summary>
        /// Drops the cached instance without calling <c>Unload</c>. The next
        /// <see cref="LoadAssetAsync{T}"/> call reloads it fresh - useful when
        /// asset metadata (import settings) changed and the cached instance
        /// holds stale configuration.
        /// </summary>
        public void InvalidateAsset(string id)
        {
            bool removed;
            lock (gate)
            {
                generations[id] = generations.GetValueOrDefault(id) + 1;
                removed = cache.Remove(id);
            }
            if (!removed) return;
            SetState(id, AssetLoadState.Unloaded);
        }

        /// <summary>Unloads every cached asset.</summary>
        public void UnloadAll()
        {
            List<Asset> snapshot;
            lock (gate)
            {
                // In-flight loads capture the old epoch and will discard themselves on
                // completion instead of repopulating the cleared cache.
                epoch++;
                generations.Clear();
                snapshot = [.. cache.Values];
                cache.Clear();
                states.Clear();
            }
            foreach (Asset asset in snapshot)
            {
                try { asset.Unload(); }
                catch (Exception ex) { Debug.Warning($"Asset Manager: unload threw for {asset.Metadata.FileName}", ex); }
            }
            Debug.Info("Asset Manager: unloaded all assets");
        }

        /// <summary>
        /// Stops listening for asset changes and unloads every cached asset. Called when the
        /// project closes; the manager must not be reused afterwards.
        /// </summary>
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (subscribed)
            {
                AssetDatabase.AssetChanged -= OnAssetChanged;
                subscribed = false;
            }
            UnloadAll();
            GC.SuppressFinalize(this);
        }

        private void OnAssetChanged(AssetMetadata asset, AssetChangeKind kind)
        {
            if (disposed || asset == null) return;

            switch (kind)
            {
                case AssetChangeKind.Updated:
                    // Contents changed: decoded data (audio clip, DSDF document, material
                    // JSON) and parsed import settings are stale. Drop and unload; the next
                    // load reads the new bytes and metadata.
                    InvalidateFromChange(asset, unload: true, kind);
                    break;

                case AssetChangeKind.Removed:
                    InvalidateFromChange(asset, unload: true, kind);
                    break;

                case AssetChangeKind.Moved:
                case AssetChangeKind.Renamed:
                    HandleRelocated(asset, kind);
                    break;
            }
        }

        /// <summary>
        /// A move/rename is metadata-only: the bytes are unchanged, so keep the cached
        /// instance when it still shares the metadata object the database mutated in place
        /// (<see cref="Asset.RelativePath"/> then follows the file automatically). If the
        /// database published a different metadata object, drop the entry so a later load
        /// cannot keep resolving the old path.
        /// </summary>
        private void HandleRelocated(AssetMetadata asset, AssetChangeKind kind)
        {
            bool followsMetadata;
            lock (gate)
            {
                if (!cache.TryGetValue(asset.ID, out Asset? cached)) return;
                followsMetadata = ReferenceEquals(cached.Metadata, asset);
            }
            if (followsMetadata) return;
            InvalidateFromChange(asset, unload: true, kind);
        }

        /// <summary>
        /// Removes the cached entry for an asset whose file changed or disappeared, unloads
        /// its decoded data and notifies state/watchers. The id's generation is bumped so an
        /// in-flight load of the old contents cannot be cached afterwards.
        /// </summary>
        private void InvalidateFromChange(AssetMetadata asset, bool unload, AssetChangeKind kind)
        {
            Asset? removed = null;
            bool hadActiveState = false;

            lock (gate)
            {
                generations[asset.ID] = generations.GetValueOrDefault(asset.ID) + 1;
                if (cache.Remove(asset.ID, out Asset? cached)) removed = cached;
                if (states.TryGetValue(asset.ID, out AssetLoadState previous))
                {
                    hadActiveState = previous != AssetLoadState.Unloaded;
                    states.Remove(asset.ID);
                }
            }

            if (removed != null && unload)
            {
                try { removed.Unload(); }
                catch (Exception ex) { Debug.Warning($"Asset Manager: unload threw for {asset.FileName}", ex); }
            }

            if (removed != null || hadActiveState)
            {
                lock (gate) states[asset.ID] = AssetLoadState.Unloaded;
                AssetLoadStateChanged?.Invoke(asset.ID, AssetLoadState.Unloaded);
            }

            AssetInvalidated?.Invoke(asset.ID, kind);
        }

        private bool IsCurrentLoad(string id, long generation, long startEpoch)
        {
            lock (gate)
                return epoch == startEpoch && generations.GetValueOrDefault(id) == generation;
        }

        private void SetState(string id, AssetLoadState state)
        {
            lock (gate) states[id] = state;
            AssetLoadStateChanged?.Invoke(id, state);
        }

        private static Asset? CreateAssetFromMetadata(AssetMetadata metadata) => metadata.Type switch
        {
            AssetType.Texture => new TextureAsset(metadata),
            AssetType.Material => new MaterialAsset(metadata),
            AssetType.Script => new ScriptAsset(metadata),
            AssetType.DSDF => new DSDFAsset(metadata),
            AssetType.Audio => new AudioAsset(metadata),
            _ => null
        };
    }
}
