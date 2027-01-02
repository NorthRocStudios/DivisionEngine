//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System.Collections.Concurrent;
using System.Diagnostics;
using DivisionEngine.Graphics;
using DivisionEngine.Components;
using DivisionEngine.Components.SDFs;
using DivisionEngine.MathLib;
using DivisionEngine.MathUtilities;
using DivisionEngine.Rendering;
using DivisionEngine.Rendering.Terrain;

namespace DivisionEngine.Systems
{
    /// <summary>
    /// Manages terrain heightmaps: fixed heightmaps are baked on demand, while
    /// infinite terrains stream a quadtree of heightmap chunks in the background.
    /// </summary>
    public class TerrainSystem : SystemBase
    {
        /// <summary>
        /// Terrain buffers must be ready before the SDF object list is prepared, so
        /// the render systems see this frame's metadata index.
        /// </summary>
        public override int Priority => -100;

        private static float4[]? _allTerrainData = [];
        private static TerrainDTO[]? _allTerrainMetadata = [];
        private static int4[]? _allTerrainChunkInfo = [];

        /// <summary>
        /// Packed heightmap data for every terrain, concatenated. Each texel is
        /// (height, dHdX, dHdZ, ridge01) in world units relative to the terrain.
        /// </summary>
        public static float4[]? AllTerrainData { get => _allTerrainData; private set => _allTerrainData = value; }

        /// <summary>
        /// Metadata for every terrain.
        /// </summary>
        public static TerrainDTO[]? AllTerrainMetadata { get => _allTerrainMetadata; private set => _allTerrainMetadata = value; }

        /// <summary>
        /// Toroidal chunk identity records: (chunkX, chunkZ, ready, generation).
        /// </summary>
        public static int4[]? AllTerrainChunkInfo { get => _allTerrainChunkInfo; private set => _allTerrainChunkInfo = value; }

        /// <summary>
        /// Raised when the terrain buffer layout changes and the whole GPU copy
        /// must be rebuilt.
        /// </summary>
        public static event Action? UpdatedTerrainData;

        private static readonly List<(int Offset, int Count)> pendingUploads = [];

        /// <summary>
        /// Moves the texel ranges that changed since the last call into
        /// <paramref name="destination"/>. The render pipeline uses this to upload
        /// streamed chunks without rebuilding the whole heightmap buffer.
        /// </summary>
        public static void ConsumeTerrainUploads(List<(int Offset, int Count)> destination)
        {
            lock (stateLock)
            {
                destination.AddRange(pendingUploads);
                pendingUploads.Clear();
            }
        }

        /// <summary>
        /// Incremented whenever <see cref="AllTerrainData"/> contents change.
        /// </summary>
        public static int DataVersion { get; private set; }

        /// <summary>Incremented whenever <see cref="AllTerrainChunkInfo"/> changes.</summary>
        public static int ChunkInfoVersion { get; private set; }

        /// <summary>Total texels currently allocated across all terrains.</summary>
        public static int TexelCount => _allTerrainData?.Length ?? 0;

        private sealed class TerrainState
        {
            public World World = null!;
            public uint EntityId;
            public SDFTerrain Settings = null!;
            public SDFTerrainMaterial? Material;
            public SDFMaterial? LegacyMaterial;
            public TerrainDTO Meta;
            public int ParamHash = -1;
            public float4[] Data = [];
            public int4[] ChunkInfo = [];
            public int SlotCount;
            public int Levels = 1;
            public int GridSize = 1;
            public int Resolution;
            public int Stride;
            public float ChunkSize;
            public float2 Anchor;
            public int Epoch;
            public int InFlight;
            public bool FixedBaked;
            public bool Rebuild;
            public readonly HashSet<TerrainChunkKey> Pending = [];
            public readonly ConcurrentQueue<ChunkResult> Completed = new();
            public readonly List<TerrainChunkKey> Desired = [];
            public PendingGpuStream? PendingGpu;
            /// <summary>Highest local surface height seen in any resident chunk (monotonic).</summary>
            public float MaxSurfaceLocalY = float.NegativeInfinity;
            public bool HasSurface;
            /// <summary>World-aligned max-height grid for terrain traversal (published for terrain 0 only).</summary>
            public float[]? TraversalGrid;
            public int TraversalFilled;
            public bool TraversalReady;
            public bool TraversalDirty;
            /// <summary>Local XZ minimum corner of the traversal grid footprint.</summary>
            public float2 TraversalOriginLocal;
            /// <summary>Local XZ width and depth of the square traversal grid.</summary>
            public float TraversalExtentLocal = 1f;
            /// <summary>False until an infinite grid has been placed around a camera.</summary>
            public bool TraversalLayoutInitialized;
            /// <summary>Transform X scale used to place camera-following infinite coverage.</summary>
            public float TraversalScale = 1f;
        }

        private sealed class ChunkResult
        {
            public uint EntityId;
            public int Epoch;
            public TerrainChunkKey Key;
            public int Slot;
            public float4[] Data = [];
        }

        /// <summary>One in-flight GPU stream batch whose asynchronous readback is pending.</summary>
        private sealed class PendingGpuStream
        {
            public TerrainChunkKey[] Keys = [];
            public int[] Slots = [];
            public int Count;
            public int Epoch;
            public ReadbackToken Token;
        }

        private static readonly Dictionary<(World World, uint EntityId), TerrainState> terrainStates = [];
        private static readonly List<TerrainState> stateOrder = [];
        private static DivisionShader? bakeShader;
        private static DivisionShader? chunkStreamShader;
        private static DivisionComputeContext? bakeShaderContext;
        private static DivisionComputeContext? chunkStreamShaderContext;

        // Asynchronous stream readback resources. One batch may be in flight at a time:
        // the shader writes a chunk-major RGBA32F texture, TextureReadback copies it to a
        // staging buffer without waiting, and a later frame consumes it and uploads the
        // smoothed chunks. This removes the render-queue wait a synchronous GetData did.
        private static TextureReadback<float4>? streamReadback;
        private static RWTexture2D<float4>? streamTexture;
        private static DivisionComputeContext? streamReadbackContext;
        private static int streamReadbackStride;
        private static int streamReadbackChunks;
        private static float4[] streamReadbackBuffer = [];
        private static TerrainState? streamPendingState;

        /// <summary>Resolution of the terrain traversal max grid.</summary>
        public const int TraversalGridResolution = 64;
        /// <summary>Default local width of the camera-following infinite traversal window.</summary>
        public const float DefaultTraversalWindowExtent = 4096f;
        /// <summary>Concatenated max-height grid for the first terrain (terrain traversal).</summary>
        public static float[]? AllTerrainTraversalGrid { get; private set; }
        /// <summary>Bumped whenever <see cref="AllTerrainTraversalGrid"/> changes.</summary>
        public static long TraversalGridVersion { get; private set; }

        // The terrain state is static, so the world's render thread and a project teardown
        // on the UI thread can touch it at the same time. Every access goes through this
        // lock; render frames hold it for the whole update because the streamer mutates the
        // same per-terrain arrays it publishes.
        private static readonly Lock stateLock = new();

        /// <summary>
        /// Infinite-terrain grid layout. The default covers the loaded 3x3 top-level chunk
        /// footprint, which measured fastest in the default/shoreline benchmarks. Set
        /// DIVISION_TERRAIN_TRAVERSAL_INFINITE=window for the finer camera-following local
        /// window; DIVISION_TERRAIN_TRAVERSAL_WINDOW sets that window's local extent.
        /// </summary>
        private static bool UseInfiniteClipmapTraversal()
        {
            string? mode = System.Environment.GetEnvironmentVariable("DIVISION_TERRAIN_TRAVERSAL_INFINITE");
            return mode is not "window";
        }

        private static float InfiniteTraversalWindowExtent()
        {
            string? text = System.Environment.GetEnvironmentVariable("DIVISION_TERRAIN_TRAVERSAL_WINDOW");
            if (!string.IsNullOrWhiteSpace(text)
                && float.TryParse(text, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float extent)
                && extent >= 512f && extent <= 32768f)
                return extent;
            return DefaultTraversalWindowExtent;
        }

        /// <summary>Extra height padding on every traversal cell; the environment override is diagnostic only.</summary>
        private static float TraversalHeightMargin(TerrainState state)
        {
            string? text = System.Environment.GetEnvironmentVariable("DIVISION_TERRAIN_TRAVERSAL_MARGIN");
            if (!string.IsNullOrWhiteSpace(text)
                && float.TryParse(text, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float margin)
                && margin >= 0f && margin <= 100000f)
                return margin;
            return state.Meta.heightScale * 0.05f + 1f;
        }

        /// <summary>Debug counters for tools and tests.</summary>
        public static int LoadedChunkCount { get; private set; }

        /// <summary>Chunks the current camera cut wants loaded (after fixed-terrain filtering).</summary>
        public static int DesiredChunkCount { get; private set; }
        /// <summary>Number of chunk bake jobs currently in flight.</summary>
        public static int PendingChunkCount { get; private set; }
        /// <summary>Streamed chunks baked by the GPU since the process started.</summary>
        public static long GpuStreamedChunkCount { get; private set; }
        /// <summary>Streamed chunks baked by the CPU worker fallback since the process started.</summary>
        public static long CpuStreamedChunkCount { get; private set; }

        /// <summary>Lightweight, non-logging stream-cost diagnostics for gputimings A/Bs.</summary>
        public static double StreamGatherTotalMs { get; private set; }
        public static double StreamGatherMaxMs { get; private set; }
        public static double StreamBakeTotalMs { get; private set; }
        public static double StreamBakeMaxMs { get; private set; }
        public static double StreamApplyTotalMs { get; private set; }
        public static double StreamApplyMaxMs { get; private set; }
        public static int StreamBakeOperations { get; private set; }

        /// <summary>Infinite traversal-window rebuilds and their CPU cost (diagnostics).</summary>
        public static int TraversalRebuildCount { get; private set; }
        public static double TraversalRebuildTotalMs { get; private set; }
        public static double TraversalRebuildMaxMs { get; private set; }

        /// <summary>Clears the accumulated streaming diagnostics (one gputimings run).</summary>
        public static void ResetStreamDiagnostics()
        {
            StreamGatherTotalMs = StreamGatherMaxMs = 0;
            StreamBakeTotalMs = StreamBakeMaxMs = 0;
            StreamApplyTotalMs = StreamApplyMaxMs = 0;
            StreamBakeOperations = 0;
            TraversalRebuildCount = 0;
            TraversalRebuildTotalMs = TraversalRebuildMaxMs = 0;
        }

        /// <summary>
        /// Releases the baked heightmaps, terrain metadata and GPU bake shaders. Called when
        /// the world is torn down or the project closes. The state is static so it survives
        /// a play-mode cycle, which is exactly why it has to be released explicitly here.
        /// </summary>
        public override void Unload()
        {
            World? owner = World ?? WorldContext.Current ?? WorldManager.CurrentWorld;
            if (owner == null) return;

            lock (stateLock)
            {
                ReleaseWorldTerrainState(owner);
            }
        }

        /// <summary>
        /// Removes one world's terrain states and rebuilds the shared GPU-facing arrays from
        /// the states that remain. Other worlds keep streaming and rendering untouched.
        /// </summary>
        private static void ReleaseWorldTerrainState(World world)
        {
            int removed = 0;
            for (int i = stateOrder.Count - 1; i >= 0; i--)
            {
                TerrainState state = stateOrder[i];
                if (!ReferenceEquals(state.World, world)) continue;

                // Drop any in-flight GPU stream batch owned by this terrain before removing
                // it, otherwise the single readback owner would keep pointing at a state that
                // no longer exists and every other terrain would wait for it forever.
                CancelPendingGpuStream(state);
                state.Pending.Clear();
                state.Desired.Clear();
                while (state.Completed.TryDequeue(out _)) { }
                stateOrder.RemoveAt(i);
                terrainStates.Remove((world, state.EntityId));
                removed++;
            }

            if (removed == 0) return;
            if (stateOrder.Count == 0)
            {
                ReleaseAllTerrainState();
                return;
            }

            pendingUploads.Clear();
            AssignBufferOffsets();
            RebuildGlobalBuffers();
            DataVersion++;
            ChunkInfoVersion++;
            RecalculateCounters();

            // The shared buffer layout changed, so the pipeline must rebuild its GPU copies.
            UpdatedTerrainData?.Invoke();
        }

        private static void RecalculateCounters()
        {
            LoadedChunkCount = 0;
            PendingChunkCount = 0;
            DesiredChunkCount = 0;
            foreach (TerrainState state in stateOrder)
            {
                PendingChunkCount += state.InFlight + (state.PendingGpu?.Count ?? 0);
                DesiredChunkCount += state.Desired.Count;
                for (int i = 0; i < state.ChunkInfo.Length; i++)
                    if (state.ChunkInfo[i].z != 0) LoadedChunkCount++;
            }
        }

        /// <summary>
        /// Drops every cached terrain heightmap and the GPU-facing buffers. The render
        /// pipeline is told to rebuild its terrain buffers so the old GPU copies go too.
        /// Idempotent. Must be called with <see cref="stateLock"/> held.
        /// </summary>
        private static void ReleaseAllTerrainState()
        {
            if (stateOrder.Count == 0 && terrainStates.Count == 0 &&
                streamPendingState is null &&
                (AllTerrainData?.Length ?? 0) == 0 &&
                (AllTerrainMetadata?.Length ?? 0) == 0 &&
                (AllTerrainChunkInfo?.Length ?? 0) == 0)
                return;

            foreach (TerrainState state in stateOrder)
            {
                CancelPendingGpuStream(state);
                state.Pending.Clear();
                state.Desired.Clear();
                while (state.Completed.TryDequeue(out _)) { }
            }
            // The single readback owner may already have been removed from stateOrder (its
            // world was unloaded earlier this frame), so clear it explicitly as well.
            if (streamPendingState is not null)
                CancelPendingGpuStream(streamPendingState);
            foreach (TerrainState state in terrainStates.Values) state.PendingGpu = null;
            stateOrder.Clear();
            terrainStates.Clear();
            pendingUploads.Clear();

            AllTerrainData = [];
            AllTerrainMetadata = [];
            AllTerrainChunkInfo = [];
            AllTerrainTraversalGrid = null;
            TraversalGridVersion++;
            DataVersion++;
            ChunkInfoVersion++;
            LoadedChunkCount = 0;
            PendingChunkCount = 0;

            // The static bake/stream shaders belong to the compute context and are released
            // by RenderPipeline's device teardown (TerrainSystem.ReleaseGpuShaders()). They
            // are deliberately not disposed here: world unload runs on the UI thread, and
            // disposing a shader waits for the queue idle while the render thread may be
            // holding the context lock inside a readback. Keeping them alive lets the next
            // terrain reuse them and avoids stalling project-open.

            // The pipeline rebuilds its terrain buffers from these empty arrays, which
            // releases the GPU copies that were sized but now hold nothing.
            UpdatedTerrainData?.Invoke();
        }

        /// <summary>
        /// Releases the static terrain GPU shaders and their context references without
        /// dropping the heightmap state. Called by the render pipeline while the compute
        /// context is still alive (before it is disposed for device loss or shutdown, and on
        /// Reload Shaders so edited terrain shaders are recompiled): the shaders belong to
        /// the old bytecode/context, and the next GPU bake recreates them. Any in-flight
        /// stream readback is drained and its ownership cleared so the next update relaunches
        /// the batch. Defensive against a removed device.
        /// </summary>
        public static void ReleaseGpuShaders()
        {
            lock (stateLock)
            {
                ReleaseGpuShadersLocked();
            }
        }

        /// <summary>
        /// Drops the cached bake/stream shaders and their context references. Caller holds
        /// <see cref="stateLock"/>.
        /// </summary>
        private static void ReleaseGpuShadersLocked()
        {
            DivisionShader? bake = bakeShader;
            DivisionShader? stream = chunkStreamShader;
            bakeShader = null;
            chunkStreamShader = null;
            bakeShaderContext = null;
            chunkStreamShaderContext = null;

            foreach (TerrainState state in stateOrder) state.PendingGpu = null;
            foreach (TerrainState state in terrainStates.Values) state.PendingGpu = null;
            streamPendingState = null;
            DisposeStreamReadbackLocked();

            DisposeShaderSafely(bake, "bake");
            DisposeShaderSafely(stream, "chunk stream");
        }

        /// <summary>Disposes the persistent async-readback staging/texture pair.</summary>
        private static void DisposeStreamReadbackLocked()
        {
            TextureReadback<float4>? readback = streamReadback;
            RWTexture2D<float4>? texture = streamTexture;
            streamReadback = null;
            streamTexture = null;
            streamReadbackContext = null;
            streamReadbackStride = 0;
            streamReadbackChunks = 0;
            streamReadbackBuffer = [];
            try { readback?.Dispose(); }
            catch (Exception ex) { Debug.Warning("Terrain: failed to dispose the stream readback", ex); }
            try { texture?.Dispose(); }
            catch (Exception ex) { Debug.Warning("Terrain: failed to dispose the stream texture", ex); }
        }

        /// <summary>Drops one terrain's pending GPU stream batch, draining its readback if owned.</summary>
        private static void CancelPendingGpuStream(TerrainState state)
        {
            state.PendingGpu = null;
            if (!ReferenceEquals(streamPendingState, state)) return;
            streamPendingState = null;
            try { streamReadback?.Drain(); }
            catch (Exception ex) { Debug.Warning("Terrain: failed to drain a pending stream readback", ex); }
        }

        private static void DisposeShaderSafely(DivisionShader? shader, string name)
        {
            if (shader is null) return;

            try
            {
                shader.Dispose();
            }
            catch (Exception ex)
            {
                Debug.Warning($"Terrain: failed to dispose the static {name} shader", ex);
            }
        }

        /// <summary>
        /// Per-frame terrain update: rebuild changed heightmaps, drive the
        /// asynchronous quadtree streamer and publish GPU-ready buffers.
        /// </summary>
        public override void Render()
        {
            lock (stateLock)
            {
                RenderLocked();
            }
        }

        private void RenderLocked()
        {
            World? owner = World ?? WorldContext.Current;
            if (owner == null) return;

            // A switched-off terrain is treated as absent: its heightmap is released instead of
            // streamed, and re-enabling it bakes it again like a freshly added terrain.
            List<(uint Id, SDFTerrain Terrain, Transform? Transform)> terrains = [];
            foreach ((uint id, SDFTerrain terrain) in owner.QueryData<SDFTerrain>())
            {
                if (!owner.IsEntityEnabled(id)) continue;

                terrains.Add((id, terrain, owner.GetComponent<Transform>(id)));
            }

            float3 cameraPosition = GetCameraPosition();
            float2 cameraXZ = new float2(cameraPosition.x, cameraPosition.z);

            bool structureChanged = false;
            List<(int Offset, int Count)> dirtyRanges = [];

            // Legacy/tool code can replace the current world without unloading it (CLI
            // scenes do this repeatedly). Those worlds can never become visible again, so
            // their terrain states must not keep accumulating in the shared buffers.
            for (int i = stateOrder.Count - 1; i >= 0; i--)
            {
                TerrainState orphan = stateOrder[i];
                if (ReferenceEquals(orphan.World, owner)) continue;
                if (WorldManager.IsWorldLoaded(orphan.World) ||
                    ReferenceEquals(orphan.World, WorldManager.CurrentWorld)) continue;

                orphan.Pending.Clear();
                CancelPendingGpuStream(orphan);
                orphan.Desired.Clear();
                while (orphan.Completed.TryDequeue(out _)) { }
                stateOrder.RemoveAt(i);
                terrainStates.Remove((orphan.World, orphan.EntityId));
                structureChanged = true;
            }

            // Remove states for destroyed terrains.
            for (int i = stateOrder.Count - 1; i >= 0; i--)
            {
                TerrainState state = stateOrder[i];
                if (!ReferenceEquals(state.World, owner)) continue;

                bool present = false;
                for (int t = 0; t < terrains.Count; t++)
                {
                    if (terrains[t].Id == state.EntityId) { present = true; break; }
                }
                if (!present)
                {
                    CancelPendingGpuStream(state);
                    stateOrder.RemoveAt(i);
                    terrainStates.Remove((owner, state.EntityId));
                    structureChanged = true;
                }
            }

            // Create or refresh a state per terrain.
            foreach ((uint id, SDFTerrain terrain, Transform? transform) in terrains)
            {
                float3 position = transform?.position ?? new float3(0f, 0f, 0f);
                bool added = false;
                if (!terrainStates.TryGetValue((owner, id), out TerrainState? state))
                {
                    state = new TerrainState { World = owner, EntityId = id };
                    terrainStates[(owner, id)] = state;
                    stateOrder.Add(state);
                    added = true;
                }

                state.Settings = terrain;

                // Resolve the terrain's material every frame: an inspector edit (or a
                // texture finishing loading) must reach the GPU without baking the
                // heightmap again.
                state.Material = owner.GetComponent<SDFTerrainMaterial>(id);
                state.LegacyMaterial = state.Material == null ? owner.GetComponent<SDFMaterial>(id) : null;
                state.TraversalScale = transform != null ? transform.scaling.x : 1f;
                ApplyTerrainMaterial(state);

                int paramHash = ComputeParamHash(terrain);
                bool moved = state.Meta.position.x != position.x
                    || state.Meta.position.y != position.y
                    || state.Meta.position.z != position.z;

                if (added || state.Rebuild || state.ParamHash != paramHash || state.Data.Length == 0
                    || moved)
                {
                    InitializeTerrain(state, terrain, position);
                    structureChanged = true;
                }
            }

            // Stable buffer offsets before anything bakes into them.
            AssignBufferOffsets();

            foreach (TerrainState state in stateOrder)
            {
                if (!ReferenceEquals(state.World, owner)) continue;

                if (state.Levels > 1)
                {
                    // Both the infinite clipmap and the bounded fixed-terrain quadtree are
                    // streamed around the camera; Level == 1 is the legacy single fixed bake.
                    float2 localCamera = new float2(
                        cameraXZ.x - state.Meta.position.x,
                        cameraXZ.y - state.Meta.position.z);
                    if (state.Meta.lodCenter.x != localCamera.x || state.Meta.lodCenter.y != localCamera.y)
                        state.Meta.lodCenter = localCamera;

                    // Legacy field reused for the camera height above the terrain.
                    // An aerial camera needs a coarser LOD ring than its XZ distance
                    // suggests, or grazing-angle detail aliases into moire bands.
                    state.Meta.worldMin = new float3(
                        math.max(cameraPosition.y - state.Meta.position.y, 0f), 0f, 0f);

                    EnsureInfiniteTraversalLayout(state, cameraPosition);
                    UpdateInfiniteTerrain(state, localCamera, dirtyRanges);
                }
                else if (!state.FixedBaked)
                {
                    TryBakeFixedTerrain(state, dirtyRanges);
                }

                state.Rebuild = false;
            }

            // Publish conservative terrain bounds for the shader. Fixed terrains get a local
            // AABB plus ceiling; infinite terrains get the ceiling only (the flat fallback at
            // local Y = 0 is included in MaxSurfaceLocalY). Grass-enabled terrains stay on the
            // legacy unbounded path.
            foreach (TerrainState state in stateOrder)
            {
                bool ceilingValid = state.HasSurface;
                bool fixedValid = ceilingValid && state.Meta.worldSpace == 0;
                float top = state.HasSurface ? state.MaxSurfaceLocalY : state.Meta.heightFloor;
                state.Meta.boundsParams = new float4(top, fixedValid ? 1f : 0f,
                    ceilingValid ? 1f : 0f, state.Meta.grassEnabled == 1 ? 1f : 0f);
                state.Meta.traversalParams = new float4(0f, 0f, 0f, 0f);
                state.Meta.traversalGridOrigin = new float4(0f, 0f, 0f, 0f);
            }
            if (stateOrder.Count > 0)
            {
                TerrainState first = stateOrder[0];
                if (first.TraversalGrid != null)
                {
                    int gridLength = TraversalGridResolution * TraversalGridResolution;
                    if (AllTerrainTraversalGrid is null || AllTerrainTraversalGrid.Length != gridLength)
                        AllTerrainTraversalGrid = new float[gridLength];
                    if (first.TraversalDirty)
                    {
                        Array.Copy(first.TraversalGrid, AllTerrainTraversalGrid, gridLength);
                        first.TraversalDirty = false;
                        TraversalGridVersion++;
                    }
                    bool infinite = first.Meta.worldSpace == 1;
                    bool ready = first.Meta.levels > 1 && first.Meta.grassEnabled == 0
                        && (infinite
                            ? first.TraversalLayoutInitialized && first.Meta.boundsParams.z > 0.5f
                            : first.TraversalReady && first.Meta.worldSpace == 0
                                && first.Meta.boundsParams.y > 0.5f);
                    float size = math.max(first.Meta.size, 1f);
                    float cell = infinite
                        ? first.TraversalExtentLocal / TraversalGridResolution
                        : 2f * size / TraversalGridResolution;
                    first.Meta.traversalGridOrigin = new float4(
                        first.TraversalOriginLocal.x, first.TraversalOriginLocal.y, 0f, 0f);
                    first.Meta.traversalParams = new float4(0f, ready ? TraversalGridResolution : 0f,
                        cell, TraversalHeightMargin(first));
                }
                else AllTerrainTraversalGrid = null;
            }

            // The GPU reads AllTerrainMetadata every frame for the LOD anchor and the
            // outer-ring fade. Copy the refreshed per-state structs into it even when no
            // chunk was added: otherwise moving the camera leaves the GPU LOD/fade circle
            // at its old position until a structural change happens to rebuild the array.
            SyncGlobalMetadata();

            LoadedChunkCount = 0;
            PendingChunkCount = 0;
            DesiredChunkCount = 0;
            foreach (TerrainState state in stateOrder)
            {
                PendingChunkCount += state.InFlight + (state.PendingGpu?.Count ?? 0);
                DesiredChunkCount += state.Desired.Count;
                for (int i = 0; i < state.ChunkInfo.Length; i++)
                    if (state.ChunkInfo[i].z != 0) LoadedChunkCount++;
            }

            if (structureChanged)
            {
                RebuildGlobalBuffers();
                pendingUploads.Clear();
                DataVersion++;
                ChunkInfoVersion++;
                UpdatedTerrainData?.Invoke();
            }
            else
            {
                if (dirtyRanges.Count > 0)
                {
                    pendingUploads.AddRange(dirtyRanges);
                    DataVersion++;
                }
                ChunkInfoVersion++;
            }
        }

        private static int ComputeParamHash(SDFTerrain t)
        {
            var hash = new HashCode();
            hash.Add(t.infinite);
            hash.Add(t.size);
            hash.Add(t.height);
            hash.Add(t.terrainScale);
            hash.Add(t.seed);
            hash.Add(t.frequency);
            hash.Add(t.heightOctaves);
            hash.Add(t.heightLacunarity);
            hash.Add(t.heightGain);
            hash.Add(t.microRelief);
            hash.Add(t.microReliefStrength);
            hash.Add(t.microReliefScale);
            hash.Add(t.microReliefOctaves);
            hash.Add(t.fixedQuadtree);
            hash.Add(t.heightmapSize);
            hash.Add(t.levels);
            hash.Add(t.chunksPerLevel);
            hash.Add(t.chunkResolution);
            hash.Add(t.chunkSize);
            hash.Add(t.smoothStartDistance);
            hash.Add(TerrainCurves.Signature(t.heightCurve));
            hash.Add(t.erosion);
            hash.Add(t.erosionStrength);
            hash.Add(t.erosionGullyWeight);
            hash.Add(t.erosionDetail);
            hash.Add(t.erosionScale);
            hash.Add(t.erosionOctaves);
            hash.Add(t.erosionLacunarity);
            hash.Add(t.erosionGain);
            hash.Add(t.erosionCellScale);
            hash.Add(t.erosionNormalization);
            return hash.ToHashCode();
        }

        private static void InitializeTerrain(TerrainState state, SDFTerrain terrain, float3 position)
        {
            CancelPendingGpuStream(state);
            state.Epoch++;
            state.Pending.Clear();
            state.InFlight = 0;
            while (state.Completed.TryDequeue(out _)) { }
            state.Desired.Clear();
            state.FixedBaked = false;
            state.MaxSurfaceLocalY = float.NegativeInfinity;
            state.HasSurface = false;
            state.TraversalGrid = null;
            state.TraversalFilled = 0;
            state.TraversalReady = false;
            state.TraversalDirty = false;
            state.TraversalOriginLocal = default;
            state.TraversalExtentLocal = 1f;
            state.TraversalLayoutInitialized = false;

            TerrainDTO meta = CreateMetadata(terrain, position, state.Material, state.LegacyMaterial);

            if (meta.levels > 1)
            {
                // Quadtree terrain: infinite uses a world-anchored clipmap, fixed uses the
                // same grid structure anchored at the square's (-size,-size) corner so the
                // height field and boundary stay in one frame of reference.
                state.Levels = meta.levels;
                state.GridSize = meta.gridSize;
                state.Resolution = meta.resolution.x;
                state.ChunkSize = meta.chunkSize;
                state.Stride = meta.chunkStride;
                state.SlotCount = state.Levels * state.GridSize * state.GridSize;
                state.Anchor = terrain.infinite
                    ? new float2(0f, 0f)
                    : new float2(-math.max(terrain.size, 1f), -math.max(terrain.size, 1f));
            }
            else
            {
                state.Levels = 1;
                state.GridSize = 1;
                state.Resolution = meta.resolution.x;
                state.ChunkSize = meta.chunkSize;
                state.Stride = meta.chunkStride;
                state.SlotCount = 1;
                state.Anchor = new float2(-math.max(terrain.size, 1f), -math.max(terrain.size, 1f));
            }

            state.Meta = meta;
            state.ParamHash = ComputeParamHash(terrain);
            if (meta.levels > 1 && meta.grassEnabled == 0
                && (meta.worldSpace == 0 || meta.worldSpace == 1))
            {
                state.TraversalGrid = new float[TraversalGridResolution * TraversalGridResolution];
                if (meta.worldSpace == 1)
                {
                    // Outside loaded chunks an infinite terrain is a flat sea-level plane at
                    // local Y = 0, so zero is the conservative starting cell maximum. New
                    // windows can use the grid immediately and tighten it as chunks splat in.
                    Array.Fill(state.TraversalGrid, 0f);
                    state.TraversalFilled = TraversalGridResolution * TraversalGridResolution;
                    state.TraversalReady = true;
                }
                else
                {
                    Array.Fill(state.TraversalGrid, float.NegativeInfinity);
                    float size = math.max(meta.size, 1f);
                    state.TraversalOriginLocal = new float2(-size, -size);
                    state.TraversalExtentLocal = 2f * size;
                    state.TraversalLayoutInitialized = true;
                }
                state.TraversalDirty = true;
            }
            if (meta.worldSpace == 1)
            {
                // Infinite terrain falls back to a flat sea-level plane outside loaded
                // chunks, so its conservative ceiling is at least local Y = 0.
                state.MaxSurfaceLocalY = 0f;
                state.HasSurface = true;
            }

            int texelCount = state.SlotCount * state.Stride * state.Stride;
            if (state.Data.Length != texelCount) state.Data = new float4[texelCount];
            else Array.Clear(state.Data);
            if (state.ChunkInfo.Length != state.SlotCount) state.ChunkInfo = new int4[state.SlotCount];
            else Array.Clear(state.ChunkInfo);

            for (int i = 0; i < state.ChunkInfo.Length; i++)
                state.ChunkInfo[i] = new int4(int.MinValue, int.MinValue, 0, 0);
        }

        /// <summary>
        /// Refreshes the material fields of a terrain's GPU-facing metadata from its
        /// components. Only the material block is touched, so this never disturbs the
        /// baked heightmap layout.
        /// </summary>
        private static void ApplyTerrainMaterial(TerrainState state)
        {
            SDFTerrainMaterial? material = state.Material;
            SDFMaterial? legacy = state.LegacyMaterial;
            if (material != null) material.ApplyTo(ref state.Meta);
            else if (legacy != null) SDFTerrainMaterial.ApplyLegacy(ref state.Meta, legacy.albedoColor, legacy.roughness);
            else SDFTerrainMaterial.ApplyLegacy(ref state.Meta, ColorPalette.ForestGreen, 1f);
        }

        /// <summary>
        /// Builds the GPU-facing metadata for a terrain component. Also used by the
        /// CLI terrain tests so they exercise the exact production parameters.
        /// </summary>
        /// <param name="terrain">Terrain settings</param>
        /// <param name="position">Terrain world position</param>
        /// <param name="material">Terrain material, or null to use the classic palette</param>
        /// <param name="legacyMaterial">Material used when no terrain material exists
        /// (only its color and roughness are relevant)</param>
        public static TerrainDTO CreateMetadata(SDFTerrain terrain, float3 position,
            SDFTerrainMaterial? material = null, SDFMaterial? legacyMaterial = null)
        {
            // Terrain Scale is a horizontal world-space size multiplier: it divides the base
            // frequency, so every feature is stretched across that many times the ground while
            // Height Scale stays the vertical amplitude of the noise.
            float terrainScale = math.clamp(terrain.terrainScale, 0.01f, 1000f);

            TerrainCurves.Bake(terrain.heightCurve,
                out float4 curve0, out float4 curve1, out float4 curve2, out float4 curve3,
                out int curveEnabled);

            TerrainDTO meta = new TerrainDTO
            {
                heightScale = math.max(terrain.height, 1f),
                heightOffset = 0f,
                worldSpace = terrain.infinite ? 1 : 0,
                size = terrain.size,
                position = position,
                hasErosion = terrain.erosion ? 1 : 0,
                normalStrength = 1f,

                frequency = math.max(terrain.frequency, 1e-6f) / terrainScale,
                heightFrequency = 3f,
                heightAmp = 0.125f,
                heightOctaves = System.Math.Clamp(terrain.heightOctaves, 1, 12),
                heightLacunarity = math.clamp(terrain.heightLacunarity, 1.01f, 8f),
                heightGain = math.clamp(terrain.heightGain, 0.01f, 1f),

                microReliefEnabled = terrain.microRelief ? 1 : 0,
                microReliefOctaves = System.Math.Clamp(terrain.microReliefOctaves, 1, 6),
                microReliefStrength = math.clamp(terrain.microReliefStrength, 0f, 12f),
                microReliefScale = math.max(terrain.microReliefScale, 0.5f),

                seedOffset = SeedOffset(terrain.seed, 0),
                erosionOffset = SeedOffset(terrain.seed, 1),
                terrainCurveEnabled = curveEnabled,
                terrainCurve0 = curve0,
                terrainCurve1 = curve1,
                terrainCurve2 = curve2,
                terrainCurve3 = curve3,

                erosionStrength = terrain.erosionStrength,
                erosionGullyWeight = terrain.erosionGullyWeight,
                erosionDetail = terrain.erosionDetail,
                erosionScale = math.max(terrain.erosionScale, 1e-4f),
                erosionOctaves = terrain.erosionOctaves,
                erosionLacunarity = terrain.erosionLacunarity,
                erosionGain = terrain.erosionGain,
                erosionCellScale = terrain.erosionCellScale,
                erosionNormalization = terrain.erosionNormalization,
                erosionRounding = new float4(0.1f, 0.0f, 0.1f, 2.0f),
                erosionOnset = new float4(1.25f, 1.25f, 2.8f, 1.5f),
                erosionAssumedSlope = new float2(0.7f, 1.0f),
                terrainHeightOffset = new float2(-0.65f, 0.0f),
            };

            if (terrain.infinite || terrain.fixedQuadtree)
            {
                int levels = System.Math.Clamp(terrain.levels, 2, 10);
                int gridSize = System.Math.Max(3, terrain.chunksPerLevel | 1);
                // Fixed terrains have no infinite-distance fallback quality budget, so give
                // their bounded quadtree at least 128 texels per chunk: at the saved 40 m
                // chunk that is 0.32 m/texel at L0, 0.63 m at L1 and 1.26 m at L2, keeping the
                // near/mid slopes sharper than the legacy single heightmap's 1.36 m/texel while
                // holding the streamed buffer to ~175 MB (vs 272 MB at 160 texels). Infinite
                // terrain keeps its authored chunk resolution.
                int resolution = terrain.infinite
                    ? System.Math.Clamp(terrain.chunkResolution, 16, 256)
                    : System.Math.Clamp(System.Math.Max(terrain.chunkResolution, 128), 16, 256);
                float chunkSize = math.max(terrain.chunkSize, 1f);
                int stride = resolution + 2;

                // A bounded quadtree centred on an arbitrary camera position must still reach
                // the far corner of its square. Add levels if the authored quadtree would stop
                // short of the extent; this only affects fixed terrain and never shrinks a
                // user's LOD range.
                if (!terrain.infinite)
                {
                    float requiredRadius = math.max(terrain.size, 1f) * 4f;
                    float coveredRadius = chunkSize * gridSize * 0.5f * (1 << (levels - 1));
                    while (levels < 10 && coveredRadius < requiredRadius)
                    {
                        coveredRadius *= 2f;
                        levels++;
                    }
                }

                meta.resolution = new int2(resolution, resolution);
                meta.levels = levels;
                meta.gridSize = gridSize;
                meta.chunkSize = chunkSize;
                meta.chunkStride = stride;
                meta.lodBaseRadius = chunkSize * gridSize * 0.5f;
                meta.lodCenter = new float2(0f, 0f);
                meta.smoothStartDistance = terrain.infinite
                    ? math.max(terrain.smoothStartDistance, 0f)
                    : 0f;
            }
            else
            {
                // Legacy single fixed heightmap: one resident chunk covering [-size, size].
                int resolution = System.Math.Clamp(terrain.heightmapSize, 32, 4096);
                float chunkSize = math.max(terrain.size, 1f) * 2f;
                int stride = resolution + 2;

                meta.resolution = new int2(resolution, resolution);
                meta.levels = 1;
                meta.gridSize = 1;
                meta.chunkSize = chunkSize;
                meta.chunkStride = stride;
                meta.lodBaseRadius = chunkSize * 0.5f;
                meta.lodCenter = new float2(0f, 0f);
            }

            if (material != null) material.ApplyTo(ref meta);
            else if (legacyMaterial != null) SDFTerrainMaterial.ApplyLegacy(ref meta, legacyMaterial.albedoColor, legacyMaterial.roughness);
            else SDFTerrainMaterial.ApplyLegacy(ref meta, ColorPalette.ForestGreen, 1f);

            // Lowest world height: a bounded terrain uses it as the bottom of its solid block.
            // Without a height curve the historical -3 * height slab is kept (the noise range
            // never reaches it), with a curve the surface can be pushed anywhere in 0..1 of the
            // unit range, so the block follows the curve's own minimum.
            float heightFloor = -meta.heightScale * 3.0f;
            if (curveEnabled == 1)
            {
                float minSample = 1f;
                minSample = math.min(minSample, math.min(math.min(curve0.x, curve0.y), math.min(curve0.z, curve0.w)));
                minSample = math.min(minSample, math.min(math.min(curve1.x, curve1.y), math.min(curve1.z, curve1.w)));
                minSample = math.min(minSample, math.min(math.min(curve2.x, curve2.y), math.min(curve2.z, curve2.w)));
                minSample = math.min(minSample, math.min(math.min(curve3.x, curve3.y), math.min(curve3.z, curve3.w)));
                float unitToWorld = meta.heightScale / (meta.heightAmp * TerrainRendering.BASE_UNIT_AMPLITUDE);
                heightFloor = (minSample - 0.5f) * unitToWorld + meta.heightOffset
                    + TerrainRendering.ErosionCenterOffset(meta) - meta.heightScale * 0.25f;
            }
            meta.heightFloor = heightFloor;

            return meta;
        }

        /// <summary>Largest seed offset applied to the base height noise, in height-function
        /// domain units.</summary>
        /// <remarks>
        /// The offsets are deliberately small. The noise hash is a float32 function of
        /// <c>x*x*y*(x+y)</c>, so its fractional part loses precision as the cell coordinate
        /// grows (a few hundred units already quantize it into visible blocks). Two domain units
        /// are still six cells of the largest noise octave - far enough to land in a completely
        /// different part of the field, so every seed gets an unrelated landscape - while keeping
        /// the hash well inside its precise range. The erosion map uses a sub-cell offset, because
        /// the erosion filter multiplies the domain by about ten.
        /// </remarks>
        private const float BaseSeedOffsetRange = 2f;

        /// <summary>Largest seed offset applied to the erosion noise, in height-function
        /// domain units.</summary>
        /// <remarks>
        /// Sub-cell: the Phacelle noise repeats its random cell values on integer cells, so a
        /// fractional offset re-hashes every cell (a whole-number one would just translate the
        /// same pattern), while keeping the erosion filter's already-scaled domain well inside
        /// the hash's precise range.
        /// </remarks>
        private const float ErosionSeedOffsetRange = 0.05f;

        /// <summary>
        /// Offset that a terrain seed applies to one of its noise maps. The offset shifts the
        /// noise domain instead of changing the noise function, so every seed samples a
        /// different part of the same infinite field and the result is still chunk-continuous
        /// (neighbouring chunks share the same constant offset). Seed 0 is the identity, so
        /// scenes authored before seeds existed keep their exact terrain.
        /// </summary>
        /// <param name="seed">Terrain seed</param>
        /// <param name="channel">Which map the offset is for: 0 = base height, 1 = erosion</param>
        private static float2 SeedOffset(int seed, int channel)
        {
            if (seed == 0) return new float2(0f, 0f);

            uint state = (uint)seed * 0x9E3779B1u + (uint)(channel + 1) * 0x85EBCA77u + 0xC2B2AE3Du;
            float range = channel == 0 ? BaseSeedOffsetRange : ErosionSeedOffsetRange;
            float x = (SeedUnit(ref state) * 2f - 1f) * range;
            float y = (SeedUnit(ref state) * 2f - 1f) * range;
            return new float2(x, y);
        }

        /// <summary>Next pseudo-random value in [0,1] of a seed stream.</summary>
        private static float SeedUnit(ref uint state)
        {
            state = Mix(state + 0x9E3779B9u);
            return (state & 0xFFFFFFu) / 16777215f;
        }

        /// <summary>32-bit integer avalanche (a variant of MurmurHash3's finalizer).</summary>
        private static uint Mix(uint value)
        {
            value ^= value >> 16;
            value *= 0x7FEB352Du;
            value ^= value >> 15;
            value *= 0x846CA68Bu;
            value ^= value >> 16;
            return value;
        }

        private static void AssignBufferOffsets()
        {
            int offset = 0;
            int infoOffset = 0;
            int index = 0;
            foreach (TerrainState state in stateOrder)
            {
                state.Meta.bufferOffset = offset;
                state.Meta.chunkInfoOffset = infoOffset;
                state.Meta.terrainIndex = index;
                offset += state.Data.Length;
                infoOffset += state.ChunkInfo.Length;
                index++;
            }
        }

        private static void UpdateInfiniteTerrain(TerrainState state, float2 cameraXZ,
            List<(int Offset, int Count)> dirtyRanges)
        {
            TerrainClipmap.CollectDesiredChunks(cameraXZ, state.Anchor, state.ChunkSize,
                state.Levels, state.GridSize, state.Desired);

            // A bounded fixed terrain only needs the quadtree nodes that intersect its square.
            // The shader clamps XZ to ±size and never samples outside, so baking the outer
            // camera-centred ring nodes would only waste time and memory.
            if (state.Meta.worldSpace == 0)
            {
                float half = math.max(state.Meta.size, 1f);
                for (int i = state.Desired.Count - 1; i >= 0; i--)
                {
                    TerrainChunkKey key = state.Desired[i];
                    float levelSize = TerrainClipmap.LevelSize(state.ChunkSize, key.Level);
                    float x0 = state.Anchor.x + key.ChunkX * levelSize;
                    float z0 = state.Anchor.y + key.ChunkZ * levelSize;
                    if (x0 + levelSize <= -half || x0 >= half || z0 + levelSize <= -half || z0 >= half)
                        state.Desired.RemoveAt(i);
                }
            }

            // Stream on the GPU when the render context is available: one batch dispatch
            // and one readback per frame instead of a bake job per chunk. The CPU worker
            // path stays as the fallback (headless tools, device loss, shader failure).
            DivisionComputeContext? context = RenderPipeline.Instance?.Context;
            // Diagnostic/AB switch: the GPU path's synchronous readback can stall the
            // render thread on the previous frame's work; forcing the CPU worker path is
            // an A/B for streaming hitches (see artifacts/sdf-terrain-perf).
            bool forceCpuStream = System.Environment.GetEnvironmentVariable("DIVISION_TERRAIN_CPU_STREAM") is "1" or "true";
            if (!forceCpuStream && context != null && UpdateInfiniteTerrainGpu(state, context, dirtyRanges)) return;

            UpdateInfiniteTerrainCpu(state, dirtyRanges);
        }

        /// <summary>
        /// Bakes this frame's missing streamed chunks on the GPU, in one batch, with an
        /// asynchronous readback. A completed batch is smoothed and applied on the next
        /// update; no render-queue wait happens inside the frame.
        /// </summary>
        /// <returns><c>false</c> when the GPU bake/readback failed and the CPU path should
        /// run instead; <c>true</c> when the frame is complete (including "nothing to do").</returns>
        private static bool UpdateInfiniteTerrainGpu(TerrainState state, DivisionComputeContext context,
            List<(int Offset, int Count)> dirtyRanges)
        {
            int budget = System.Math.Max(1, state.Settings.chunksPerFrame);
            int stride = state.Stride;
            int chunkTexels = stride * stride;

            // Apply any CPU-fallback chunks that finished since the last fallback frame. The
            // GPU path skips keys still in state.Pending, so without this drain a single
            // fallback frame would strand its baked chunks forever once the GPU path resumed.
            DrainCompletedCpuChunks(state, dirtyRanges, budget);

            // Finish a previous asynchronous batch first. TryConsume is non-blocking: if the
            // copy is still in flight, keep the current chunks and check again next frame.
            if (state.PendingGpu is { } pending)
            {
                if (!ReferenceEquals(streamPendingState, state) || streamReadback is null
                    || pending.Epoch != state.Epoch)
                {
                    CancelPendingGpuStream(state);
                }
                else
                {
                    bool complete;
                    try
                    {
                        complete = streamReadback.IsComplete(pending.Token);
                    }
                    catch (Exception ex)
                    {
                        Debug.Warning($"TerrainSystem: GPU stream readback check failed, falling back to CPU ({ex.Message})");
                        DrainStreamReadbackLocked();
                        state.PendingGpu = null;
                        streamPendingState = null;
                        return false;
                    }
                    if (!complete) return true;

                    long applyT0 = Stopwatch.GetTimestamp();
                    int total = streamReadbackStride * streamReadbackStride * streamReadbackChunks;
                    try
                    {
                        if (streamReadbackBuffer.Length < total || !streamReadback.TryConsume(
                                pending.Token, streamReadbackBuffer.AsSpan(0, total)))
                            return true;
                    }
                    catch (Exception ex)
                    {
                        Debug.Warning($"TerrainSystem: GPU stream readback consume failed, falling back to CPU ({ex.Message})");
                        DrainStreamReadbackLocked();
                        state.PendingGpu = null;
                        streamPendingState = null;
                        return false;
                    }

                    state.PendingGpu = null;
                    streamPendingState = null;
                    int applied = 0;
                    for (int i = 0; i < pending.Count; i++)
                    {
                        if (i * chunkTexels + chunkTexels > total) break;
                        float4[] chunk = new float4[chunkTexels];
                        Array.Copy(streamReadbackBuffer, i * chunkTexels, chunk, 0, chunkTexels);
                        ApplyChunk(state, pending.Keys[i], pending.Slots[i], chunk, dirtyRanges);
                        applied++;
                    }
                    GpuStreamedChunkCount += applied;
                    double applyMs = Stopwatch.GetElapsedTime(applyT0).TotalMilliseconds;
                    StreamApplyTotalMs += applyMs;
                    StreamApplyMaxMs = System.Math.Max(StreamApplyMaxMs, applyMs);
                }
            }

            long streamT0 = Stopwatch.GetTimestamp();
            // Another terrain's batch owns the single readback pair; wait for it instead
            // of enqueueing a second copy. A dangling owner (unloaded/destroyed terrain) is
            // dropped here so it cannot stall GPU streaming for the rest of the session.
            if (streamPendingState is not null && !ReferenceEquals(streamPendingState, state))
            {
                if (!terrainStates.ContainsValue(streamPendingState) ||
                    !stateOrder.Contains(streamPendingState) ||
                    streamPendingState.PendingGpu is null)
                {
                    CancelPendingGpuStream(streamPendingState);
                }
                else
                {
                    return true;
                }
            }
            List<TerrainChunkRequest> requests = [];
            List<TerrainChunkKey> requestKeys = [];
            List<int> requestSlots = [];

            foreach (TerrainChunkKey key in state.Desired)
            {
                if (requests.Count >= budget) break;

                int slot = TerrainClipmap.SlotIndex(key.Level, key.ChunkX, key.ChunkZ, state.GridSize);
                int4 info = state.ChunkInfo[slot];
                if (info.z != 0 && info.x == key.ChunkX && info.y == key.ChunkZ) continue;
                // A CPU job can still be in flight from an earlier fallback frame.
                if (state.Pending.Contains(key)) continue;

                float levelSize = TerrainClipmap.LevelSize(state.ChunkSize, key.Level);
                requests.Add(new TerrainChunkRequest
                {
                    chunkOrigin = new float2(
                        state.Anchor.x + key.ChunkX * levelSize,
                        state.Anchor.y + key.ChunkZ * levelSize),
                    levelSize = levelSize,
                    outputOffset = requests.Count * chunkTexels,
                    terrainIndex = 0,
                });
                requestKeys.Add(key);
                requestSlots.Add(slot);
            }

            if (requests.Count == 0) return true;
            long streamT1 = Stopwatch.GetTimestamp();

            try
            {
                LaunchGpuStream(state, context, requests, requestKeys, requestSlots, budget, stride);
            }
            catch (Exception ex)
            {
                Debug.Warning($"TerrainSystem: GPU chunk stream bake failed, falling back to CPU ({ex.Message})");
                return false;
            }
            long streamT2 = Stopwatch.GetTimestamp();
            double gatherMs = Stopwatch.GetElapsedTime(streamT0, streamT1).TotalMilliseconds;
            double bakeMs = Stopwatch.GetElapsedTime(streamT1, streamT2).TotalMilliseconds;
            StreamGatherTotalMs += gatherMs;
            StreamGatherMaxMs = System.Math.Max(StreamGatherMaxMs, gatherMs);
            StreamBakeTotalMs += bakeMs;
            StreamBakeMaxMs = System.Math.Max(StreamBakeMaxMs, bakeMs);
            StreamBakeOperations++;
            return true;
        }

        /// <summary>Launches one GPU bake batch and records its asynchronous readback token.</summary>
        private static void LaunchGpuStream(TerrainState state, DivisionComputeContext context,
            List<TerrainChunkRequest> requests, List<TerrainChunkKey> keys, List<int> slots,
            int budget, int stride)
        {
            EnsureStreamReadbackLocked(context, stride, budget);
            int count = requests.Count;
            TerrainChunkRequest[] requestData = new TerrainChunkRequest[count];
            for (int i = 0; i < count; i++) requestData[i] = requests[i];

            using StructuredBuffer<TerrainChunkRequest> requestBuffer = context.CreateStructuredBuffer(requestData);
            using StructuredBuffer<TerrainDTO> metaBuffer = context.CreateStructuredBuffer([state.Meta]);

            if (chunkStreamShader == null || !ReferenceEquals(chunkStreamShaderContext, context))
            {
                chunkStreamShader?.Dispose();
                chunkStreamShader = context.CompileShader(typeof(TerrainChunkStreamShader));
                chunkStreamShaderContext = context;
            }
            chunkStreamShader.SetInt("chunkCount", count);
            chunkStreamShader.SetInt("resolution", state.Resolution);
            chunkStreamShader.SetInt("stride", stride);
            chunkStreamShader.SetStructuredBuffer("chunks", requestBuffer);
            chunkStreamShader.SetStructuredBuffer("terrainMetadata", metaBuffer);
            chunkStreamShader.SetRWTexture2D("output", streamTexture!);
            chunkStreamShader.Dispatch2D(chunkStreamShader.FindKernel("Execute"), stride, count * stride);

            ReadbackToken token = streamReadback!.Enqueue(streamTexture!);
            state.PendingGpu = new PendingGpuStream
            {
                Keys = [.. keys],
                Slots = [.. slots],
                Count = count,
                Epoch = state.Epoch,
                Token = token,
            };
            streamPendingState = state;
        }

        /// <summary>Creates or resizes the persistent stream texture/readback pair.</summary>
        private static void DrainStreamReadbackLocked()
        {
            try { streamReadback?.Drain(); }
            catch (Exception ex) { Debug.Warning("Terrain: failed to drain the stream readback", ex); }
        }

        /// <summary>Creates or resizes the persistent stream texture/readback pair.</summary>
        private static void EnsureStreamReadbackLocked(DivisionComputeContext context, int stride, int budget)
        {
            if (streamReadback != null && ReferenceEquals(streamReadbackContext, context)
                && streamReadbackStride == stride && streamReadbackChunks == budget
                && streamTexture != null && streamReadbackBuffer.Length >= stride * budget * stride)
                return;

            DisposeStreamReadbackLocked();
            try
            {
                streamTexture = context.CreateRWTexture2D<float4>(stride, budget * stride);
                // Copy on the dedicated copy queue: the bake still runs on the direct
                // queue, but the staging copy no longer competes with the render frame's
                // direct-queue submissions (a GPU-side wait orders it behind the bake).
                streamReadback = new TextureReadback<float4>(context, stride, budget * stride, context.CopyQueue);
                streamReadbackContext = context;
                streamReadbackStride = stride;
                streamReadbackChunks = budget;
                streamReadbackBuffer = new float4[stride * budget * stride];
            }
            catch
            {
                DisposeStreamReadbackLocked();
                throw;
            }
        }

        /// <summary>
        /// Streams chunks on background worker threads. Used when there is no GPU context
        /// (headless tools/tests) or after a failed GPU bake.
        /// </summary>
        private static void UpdateInfiniteTerrainCpu(TerrainState state,
            List<(int Offset, int Count)> dirtyRanges)
        {
            // Enqueue missing chunks while leaving room for queued work.
            int maxInFlight = System.Math.Max(1, state.Settings.bakeThreads) * 2;
            foreach (TerrainChunkKey key in state.Desired)
            {
                if (state.InFlight >= maxInFlight) break;

                int slot = TerrainClipmap.SlotIndex(key.Level, key.ChunkX, key.ChunkZ, state.GridSize);
                int4 info = state.ChunkInfo[slot];
                if (info.z != 0 && info.x == key.ChunkX && info.y == key.ChunkZ) continue;
                if (state.Pending.Contains(key)) continue;

                state.Pending.Add(key);
                state.InFlight++;

                TerrainDTO meta = state.Meta;
                float levelSize = TerrainClipmap.LevelSize(state.ChunkSize, key.Level);
                float2 chunkOrigin = new float2(
                    state.Anchor.x + key.ChunkX * levelSize,
                    state.Anchor.y + key.ChunkZ * levelSize);
                int resolution = state.Resolution;
                int stride = state.Stride;
                int epoch = state.Epoch;
                uint entityId = state.EntityId;

                _ = Task.Run(() =>
                {
                    float4[] data = TerrainChunkBaker.BakeChunk(meta, chunkOrigin, levelSize, resolution, stride);
                    state.Completed.Enqueue(new ChunkResult
                    {
                        EntityId = entityId,
                        Epoch = epoch,
                        Key = key,
                        Slot = slot,
                        Data = data,
                    });
                });
            }

            // Apply a bounded number of finished chunks per frame.
            DrainCompletedCpuChunks(state, dirtyRanges,
                System.Math.Max(1, state.Settings.chunksPerFrame));
        }

        /// <summary>
        /// Applies finished CPU-fallback chunk bakes. Shared by the CPU path and the GPU path
        /// so completed fallback work is never stranded when the GPU path takes over again.
        /// Results from an older terrain epoch are ignored entirely: their Pending/InFlight
        /// bookkeeping was already reset by InitializeTerrain, so touching the counters would
        /// corrupt a newer batch's state.
        /// </summary>
        private static int DrainCompletedCpuChunks(TerrainState state,
            List<(int Offset, int Count)> dirtyRanges, int limit)
        {
            int applied = 0;
            while (applied < limit && state.Completed.TryDequeue(out ChunkResult? result))
            {
                if (result.Epoch != state.Epoch) continue;

                state.InFlight = System.Math.Max(0, state.InFlight - 1);
                state.Pending.Remove(result.Key);
                if (!IsDesired(state, result.Key)) continue;

                ApplyChunk(state, result.Key, result.Slot, result.Data, dirtyRanges);
                CpuStreamedChunkCount++;
                applied++;
            }
            return applied;
        }

        /// <summary>
        /// Splats one chunk's heights into the traversal max grid. Each texel covers its
        /// footprint conservatively (a texel also reaches the neighbouring cells), so a
        /// grid cell maximum over-estimates rather than under-estimates the bilinear
        /// surface inside it; the shader adds a further height margin. Fixed terrain
        /// clamps chunks to its square. Infinite terrain ignores chunks outside the
        /// current window/clipmap footprint and never stores a negative maximum: the
        /// flat sea-level fallback and the outer-ring fade both need a ceiling of at
        /// least local Y = 0.
        /// </summary>
        private static void UpdateTraversalGrid(TerrainState state, float2 chunkOrigin, float levelSize,
            float4[] data, int dataOffset)
        {
            if (state.TraversalGrid == null || !state.TraversalLayoutInitialized) return;
            int R = TraversalGridResolution;
            int res = state.Resolution;
            int stride = state.Stride;
            float inv = 1f / math.max(res - 1, 1);
            float texel = levelSize * inv;
            float extent = math.max(state.TraversalExtentLocal, 1e-3f);
            float invCell = R / extent;
            float2 gridMin = state.TraversalOriginLocal;
            bool infinite = state.Meta.worldSpace == 1;
            bool clampEdges = !infinite;
            int filled = state.TraversalFilled;
            for (int y = 0; y < stride; y++)
            {
                float lz = chunkOrigin.y + (y - 1) * texel;
                int z0 = (int)math.floor((lz - texel - gridMin.y) * invCell);
                int z1 = (int)math.floor((lz + texel - gridMin.y) * invCell);
                if (z1 < 0 || z0 >= R) continue;
                if (clampEdges)
                {
                    z0 = System.Math.Clamp(z0, 0, R - 1);
                    z1 = System.Math.Clamp(z1, 0, R - 1);
                }
                else
                {
                    z0 = System.Math.Max(z0, 0);
                    z1 = System.Math.Min(z1, R - 1);
                }
                for (int x = 0; x < stride; x++)
                {
                    float h = data[dataOffset + y * stride + x].x;
                    if (infinite && h < 0f) h = 0f;
                    float lx = chunkOrigin.x + (x - 1) * texel;
                    int x0 = (int)math.floor((lx - texel - gridMin.x) * invCell);
                    int x1 = (int)math.floor((lx + texel - gridMin.x) * invCell);
                    if (x1 < 0 || x0 >= R) continue;
                    if (clampEdges)
                    {
                        x0 = System.Math.Clamp(x0, 0, R - 1);
                        x1 = System.Math.Clamp(x1, 0, R - 1);
                    }
                    else
                    {
                        x0 = System.Math.Max(x0, 0);
                        x1 = System.Math.Min(x1, R - 1);
                    }
                    for (int gz = z0; gz <= z1; gz++)
                    {
                        int row = gz * R;
                        for (int gx = x0; gx <= x1; gx++)
                        {
                            int index = row + gx;
                            if (h > state.TraversalGrid[index])
                            {
                                if (float.IsNegativeInfinity(state.TraversalGrid[index])) filled++;
                                state.TraversalGrid[index] = h;
                            }
                        }
                    }
                }
            }
            state.TraversalFilled = filled;
            state.TraversalReady = infinite || filled >= R * R;
            state.TraversalDirty = true;
        }

        /// <summary>
        /// Places the infinite-terrain traversal grid around the camera. The window mode
        /// follows the camera in half-extent steps and always keeps it at least a quarter
        /// window from the edge; the clipmap mode covers the loaded 3x3 top-level chunk
        /// footprint. When the footprint moves, the grid is reset to the sea-level
        /// fallback and replayed from resident chunks in the same frame, so traversal
        /// never has to be disabled while a new window settles.
        /// </summary>
        private static void EnsureInfiniteTraversalLayout(TerrainState state, float3 cameraPosition)
        {
            if (state.TraversalGrid == null || state.Meta.worldSpace != 1 || state.Levels <= 1) return;
            float scale = state.TraversalScale > 0f ? state.TraversalScale : 1f;
            float2 localCamera = new float2(
                (cameraPosition.x - state.Meta.position.x) / scale,
                (cameraPosition.z - state.Meta.position.z) / scale);
            float2 origin;
            float extent;
            if (UseInfiniteClipmapTraversal())
            {
                float topSize = state.ChunkSize * (1 << (state.Levels - 1));
                int half = state.GridSize / 2;
                int centerX = (int)math.floor(localCamera.x / topSize);
                int centerZ = (int)math.floor(localCamera.y / topSize);
                origin = new float2((centerX - half) * topSize, (centerZ - half) * topSize);
                extent = state.GridSize * topSize;
            }
            else
            {
                extent = InfiniteTraversalWindowExtent();
                float snap = extent * 0.5f;
                float quarter = extent * 0.25f;
                origin = new float2(
                    math.floor((localCamera.x - quarter) / snap) * snap,
                    math.floor((localCamera.y - quarter) / snap) * snap);
            }
            if (state.TraversalLayoutInitialized
                && math.abs(origin.x - state.TraversalOriginLocal.x) < 0.001f
                && math.abs(origin.y - state.TraversalOriginLocal.y) < 0.001f
                && math.abs(extent - state.TraversalExtentLocal) < 0.001f)
                return;

            state.TraversalOriginLocal = origin;
            state.TraversalExtentLocal = extent;
            state.TraversalLayoutInitialized = true;
            long rebuildT0 = Stopwatch.GetTimestamp();
            Array.Fill(state.TraversalGrid, 0f);
            state.TraversalFilled = TraversalGridResolution * TraversalGridResolution;
            state.TraversalReady = true;
            int levelArea = state.GridSize * state.GridSize;
            int chunkTexels = state.Stride * state.Stride;
            for (int slot = 0; slot < state.SlotCount; slot++)
            {
                int4 info = state.ChunkInfo[slot];
                if (info.z == 0) continue;
                int level = slot / levelArea;
                float levelSize = TerrainClipmap.LevelSize(state.ChunkSize, level);
                float2 chunkOrigin = state.Anchor + new float2(info.x * levelSize, info.y * levelSize);
                UpdateTraversalGrid(state, chunkOrigin, levelSize, state.Data, slot * chunkTexels);
            }
            state.TraversalDirty = true;
            double rebuildMs = Stopwatch.GetElapsedTime(rebuildT0).TotalMilliseconds;
            TraversalRebuildCount++;
            TraversalRebuildTotalMs += rebuildMs;
            TraversalRebuildMaxMs = System.Math.Max(TraversalRebuildMaxMs, rebuildMs);
        }

        /// <summary>
        /// Copies one baked chunk into its toroidal slot and publishes the GPU-visible
        /// identity record and upload range.
        /// </summary>
        private static void ApplyChunk(TerrainState state, TerrainChunkKey key, int slot,
            float4[] chunk, List<(int Offset, int Count)> dirtyRanges)
        {
            int chunkTexels = state.Stride * state.Stride;
            int slotOffset = slot * chunkTexels;
            Array.Copy(chunk, 0, state.Data, slotOffset, chunkTexels);

            float chunkMax = float.NegativeInfinity;
            for (int i = 0; i < chunkTexels; i++)
            {
                float h = chunk[i].x;
                if (h > chunkMax) chunkMax = h;
            }
            if (chunkMax > state.MaxSurfaceLocalY) state.MaxSurfaceLocalY = chunkMax;
            state.HasSurface = true;
            float levelSize = TerrainClipmap.LevelSize(state.ChunkSize, key.Level);
            UpdateTraversalGrid(state, state.Anchor + new float2(key.ChunkX * levelSize, key.ChunkZ * levelSize),
                levelSize, chunk, 0);

            // Patch the GPU-facing concatenated buffers in place. The pipeline
            // uploads exactly these ranges, so updating only the per-terrain
            // array would leave the GPU reading the zeros from initialization.
            int globalTexel = state.Meta.bufferOffset + slotOffset;
            if (AllTerrainData != null && globalTexel >= 0
                && globalTexel + chunkTexels <= AllTerrainData.Length)
                Array.Copy(chunk, 0, AllTerrainData, globalTexel, chunkTexels);

            state.ChunkInfo[slot] = new int4(key.ChunkX, key.ChunkZ, 1, state.Epoch);
            int globalInfo = state.Meta.chunkInfoOffset + slot;
            if (AllTerrainChunkInfo != null && globalInfo >= 0
                && globalInfo < AllTerrainChunkInfo.Length)
                AllTerrainChunkInfo[globalInfo] = state.ChunkInfo[slot];

            dirtyRanges.Add((globalTexel, chunkTexels));
        }

        /// <summary>
        /// Bakes a batch of streamed chunks with <see cref="TerrainChunkStreamShader"/>.
        /// </summary>
        /// <returns>Chunk-major packed texels: chunk <c>i</c> starts at
        /// <c>i * stride * stride</c>.</returns>
        public static float4[] BakeChunksOnGpu(DivisionComputeContext context, TerrainDTO meta,
            IReadOnlyList<TerrainChunkRequest> requests, int resolution, int stride)
        {
            int count = System.Math.Max(1, requests.Count);
            TerrainChunkRequest[] requestData = new TerrainChunkRequest[count];
            for (int i = 0; i < requests.Count; i++) requestData[i] = requests[i];

            using StructuredBuffer<TerrainChunkRequest> requestBuffer = context.CreateStructuredBuffer(requestData);
            using StructuredBuffer<TerrainDTO> metaBuffer = context.CreateStructuredBuffer([meta]);
            using RWTexture2D<float4> output = context.CreateRWTexture2D<float4>(stride, count * stride);

            // GPU shader objects belong to the context/device that compiled them. Headless
            // tools create a fresh RenderPipeline (and device) per scene, so a cached shader
            // from the previous pipeline must not be dispatched through the new context.
            if (chunkStreamShader == null || !ReferenceEquals(chunkStreamShaderContext, context))
            {
                chunkStreamShader?.Dispose();
                chunkStreamShader = context.CompileShader(typeof(TerrainChunkStreamShader));
                chunkStreamShaderContext = context;
            }
            chunkStreamShader.SetInt("chunkCount", requests.Count);
            chunkStreamShader.SetInt("resolution", resolution);
            chunkStreamShader.SetInt("stride", stride);
            chunkStreamShader.SetStructuredBuffer("chunks", requestBuffer);
            chunkStreamShader.SetStructuredBuffer("terrainMetadata", metaBuffer);
            chunkStreamShader.SetRWTexture2D("output", output);
            chunkStreamShader.Dispatch2D(chunkStreamShader.FindKernel("Execute"), stride, count * stride);

            return output.GetData();
        }

        private static bool IsDesired(TerrainState state, TerrainChunkKey key)
        {
            for (int i = 0; i < state.Desired.Count; i++)
                if (state.Desired[i].Equals(key)) return true;
            return false;
        }

        private static void TryBakeFixedTerrain(TerrainState state, List<(int Offset, int Count)> dirtyRanges)
        {
            DivisionComputeContext? context = RenderPipeline.Instance?.Context;
            float2 chunkOrigin = state.Anchor;
            float levelSize = state.ChunkSize;

            float4[] data;
            if (context != null)
            {
                try { data = BakeChunkOnGpu(context, state.Meta, chunkOrigin, levelSize, state.Resolution, state.Stride); }
                catch (Exception ex)
                {
                    Debug.Warning($"TerrainSystem: GPU bake failed, falling back to CPU ({ex.Message})");
                    data = TerrainChunkBaker.BakeChunk(state.Meta, chunkOrigin, levelSize, state.Resolution, state.Stride);
                }
            }
            else
            {
                data = TerrainChunkBaker.BakeChunk(state.Meta, chunkOrigin, levelSize, state.Resolution, state.Stride);
            }

            if (state.Data.Length != data.Length) state.Data = new float4[data.Length];
            Array.Copy(data, state.Data, data.Length);
            float fixedMax = float.NegativeInfinity;
            for (int i = 0; i < data.Length; i++)
                if (data[i].x > fixedMax) fixedMax = data[i].x;
            if (fixedMax > state.MaxSurfaceLocalY) state.MaxSurfaceLocalY = fixedMax;
            state.HasSurface = true;
            UpdateTraversalGrid(state, state.Anchor, state.ChunkSize, data, 0);
            state.ChunkInfo[0] = new int4(0, 0, 1, state.Epoch);
            state.FixedBaked = true;
            dirtyRanges.Add((state.Meta.bufferOffset, data.Length));
        }

        /// <summary>
        /// Bakes one heightmap chunk on the GPU through <see cref="TerrainBakeShader"/>.
        /// </summary>
        public static float4[] BakeChunkOnGpu(DivisionComputeContext context, TerrainDTO meta,
            float2 chunkOrigin, float levelSize, int resolution, int stride)
        {
            using StructuredBuffer<TerrainDTO> metaBuffer = context.CreateStructuredBuffer([meta]);
            using RWBuffer<float4> output = context.CreateRWBuffer<float4>(stride * stride);

            if (bakeShader == null || !ReferenceEquals(bakeShaderContext, context))
            {
                bakeShader?.Dispose();
                bakeShader = context.CompileShader(typeof(TerrainBakeShader));
                bakeShaderContext = context;
            }
            bakeShader.SetInt("terrainIndex", 0);
            bakeShader.SetVector("chunkOrigin", chunkOrigin);
            bakeShader.SetFloat("levelSize", levelSize);
            bakeShader.SetInt("resolution", resolution);
            bakeShader.SetInt("stride", stride);
            bakeShader.SetStructuredBuffer("terrainMetadata", metaBuffer);
            bakeShader.SetRWBuffer("output", output);
            bakeShader.Dispatch2D(bakeShader.FindKernel("Execute"), stride, stride);

            return output.GetData();
        }

        private static float3 GetCameraPosition()
        {
            // All enabled worlds stream around the same rendered view, using the frame's
            // single camera identity (shared with SDFRenderSystem, the render pipeline, DOF
            // and picking). In the editor's editing view the editor camera is the view; in
            // play mode it is the active gameplay camera (preferring Player controls). Query
            // the active (camera-owning) world explicitly: this method runs inside each
            // world's Render scope, so W would otherwise resolve to the world being streamed.
            World? viewWorld = RenderPipeline.Instance?.RenderActiveWorld ?? WorldManager.CurrentWorld;
            return SDFRenderSystem.SelectFrameCamera(viewWorld)?.ViewTransform.position
                ?? new float3(0f, 0f, 0f);
        }

        private static void RebuildGlobalBuffers()
        {
            List<TerrainDTO> metas = [];
            List<float4> data = [];
            List<int4> chunkInfo = [];

            foreach (TerrainState state in stateOrder)
            {
                metas.Add(state.Meta);
                data.AddRange(state.Data);
                chunkInfo.AddRange(state.ChunkInfo);
            }

            AllTerrainData = [.. data];
            AllTerrainMetadata = [.. metas];
            AllTerrainChunkInfo = [.. chunkInfo];
            AllTerrainTraversalGrid = stateOrder.Count > 0 && stateOrder[0].TraversalGrid != null
                ? [.. stateOrder[0].TraversalGrid]
                : null;
            TraversalGridVersion++;
        }

        /// <summary>
        /// Refreshes the GPU-facing metadata entries in place. The LOD anchor
        /// (<see cref="TerrainDTO.lodCenter"/>) and the camera height used by the outer-ring
        /// fade change every frame while the camera moves, but they must not trigger the full
        /// height-buffer rebuild that <see cref="RebuildGlobalBuffers"/> performs.
        /// </summary>
        private static void SyncGlobalMetadata()
        {
            if (AllTerrainMetadata == null || AllTerrainMetadata.Length != stateOrder.Count)
                return;

            for (int i = 0; i < stateOrder.Count; i++)
                AllTerrainMetadata[i] = stateOrder[i].Meta;
        }

        /// <summary>
        /// Get the terrain metadata index for an entity in a specific world, or -1 when it
        /// has no terrain. Entity IDs are world-local.
        /// </summary>
        public static int GetTerrainMetadataIndex(World? world, uint entityId)
        {
            if (world == null) return -1;
            lock (stateLock)
            {
                return terrainStates.TryGetValue((world, entityId), out TerrainState? state)
                    ? state.Meta.terrainIndex
                    : -1;
            }
        }

        /// <summary>
        /// Compatibility overload: resolves the entity through the ambient/active world.
        /// Systems that render a specific world should use the world overload.
        /// </summary>
        public static int GetTerrainMetadataIndex(uint entityId)
            => GetTerrainMetadataIndex(WorldContext.Current ?? WorldManager.CurrentWorld, entityId);

        /// <summary>
        /// Gets the metadata for a terrain entity in a specific world.
        /// </summary>
        public static bool TryGetTerrainMetadata(World? world, uint entityId, out TerrainDTO meta)
        {
            if (world != null)
            {
                lock (stateLock)
                {
                    if (terrainStates.TryGetValue((world, entityId), out TerrainState? state))
                    {
                        meta = state.Meta;
                        return true;
                    }
                }
            }
            meta = default;
            return false;
        }

        /// <summary>Compatibility overload resolving through the ambient/active world.</summary>
        public static bool TryGetTerrainMetadata(uint entityId, out TerrainDTO meta)
            => TryGetTerrainMetadata(WorldContext.Current ?? WorldManager.CurrentWorld, entityId, out meta);
    }
}
