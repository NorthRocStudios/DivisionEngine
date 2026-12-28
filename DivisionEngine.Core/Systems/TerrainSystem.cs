//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System.Collections.Concurrent;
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
        }

        private sealed class ChunkResult
        {
            public uint EntityId;
            public int Epoch;
            public TerrainChunkKey Key;
            public int Slot;
            public float4[] Data = [];
        }

        private static readonly Dictionary<(World World, uint EntityId), TerrainState> terrainStates = [];
        private static readonly List<TerrainState> stateOrder = [];
        private static DivisionShader? bakeShader;
        private static DivisionShader? chunkStreamShader;
        private static DivisionComputeContext? bakeShaderContext;
        private static DivisionComputeContext? chunkStreamShaderContext;

        // The terrain state is static, so the world's render thread and a project teardown
        // on the UI thread can touch it at the same time. Every access goes through this
        // lock; render frames hold it for the whole update because the streamer mutates the
        // same per-terrain arrays it publishes.
        private static readonly Lock stateLock = new();

        /// <summary>Debug counters for tools and tests.</summary>
        public static int LoadedChunkCount { get; private set; }
        /// <summary>Number of chunk bake jobs currently in flight.</summary>
        public static int PendingChunkCount { get; private set; }
        /// <summary>Streamed chunks baked by the GPU since the process started.</summary>
        public static long GpuStreamedChunkCount { get; private set; }
        /// <summary>Streamed chunks baked by the CPU worker fallback since the process started.</summary>
        public static long CpuStreamedChunkCount { get; private set; }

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
            foreach (TerrainState state in stateOrder)
            {
                PendingChunkCount += state.InFlight;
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
                (AllTerrainData?.Length ?? 0) == 0 &&
                (AllTerrainMetadata?.Length ?? 0) == 0 &&
                (AllTerrainChunkInfo?.Length ?? 0) == 0)
                return;

            foreach (TerrainState state in stateOrder)
            {
                state.Pending.Clear();
                state.Desired.Clear();
                while (state.Completed.TryDequeue(out _)) { }
            }
            stateOrder.Clear();
            terrainStates.Clear();
            pendingUploads.Clear();

            AllTerrainData = [];
            AllTerrainMetadata = [];
            AllTerrainChunkInfo = [];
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
        /// context is still alive (before it is disposed for device loss or shutdown): the
        /// shaders belong to the old context, and the next GPU bake recreates them on the
        /// replacement context. Defensive against a removed device.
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

            DisposeShaderSafely(bake, "bake");
            DisposeShaderSafely(stream, "chunk stream");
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

                    UpdateInfiniteTerrain(state, localCamera, dirtyRanges);
                }
                else if (!state.FixedBaked)
                {
                    TryBakeFixedTerrain(state, dirtyRanges);
                }

                state.Rebuild = false;
            }

            // The GPU reads AllTerrainMetadata every frame for the LOD anchor and the
            // outer-ring fade. Copy the refreshed per-state structs into it even when no
            // chunk was added: otherwise moving the camera leaves the GPU LOD/fade circle
            // at its old position until a structural change happens to rebuild the array.
            SyncGlobalMetadata();

            LoadedChunkCount = 0;
            PendingChunkCount = 0;
            foreach (TerrainState state in stateOrder)
            {
                PendingChunkCount += state.InFlight;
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
            hash.Add(t.interpolation);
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
            hash.Add(t.ridgeBlend);
            hash.Add(t.ridgeWeight);
            hash.Add(t.edgeFalloff);
            return hash.ToHashCode();
        }

        private static void InitializeTerrain(TerrainState state, SDFTerrain terrain, float3 position)
        {
            state.Epoch++;
            state.Pending.Clear();
            state.InFlight = 0;
            while (state.Completed.TryDequeue(out _)) { }
            state.Desired.Clear();
            state.FixedBaked = false;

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
                interpolation = (int)terrain.interpolation,
                hasErosion = terrain.erosion ? 1 : 0,
                normalStrength = 1f,

                frequency = math.max(terrain.frequency, 1e-6f) / terrainScale,
                heightFrequency = 3f,
                heightAmp = 0.125f,
                heightOctaves = System.Math.Clamp(terrain.heightOctaves, 1, 12),
                heightLacunarity = math.clamp(terrain.heightLacunarity, 1.01f, 8f),
                heightGain = math.clamp(terrain.heightGain, 0.01f, 1f),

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
            if (context != null && UpdateInfiniteTerrainGpu(state, context, dirtyRanges)) return;

            UpdateInfiniteTerrainCpu(state, dirtyRanges);
        }

        /// <summary>
        /// Bakes this frame's missing streamed chunks on the GPU, in one batch.
        /// </summary>
        /// <returns><c>false</c> when the GPU bake failed and the CPU path should run
        /// instead; <c>true</c> when the frame is complete (including "nothing to do").</returns>
        private static bool UpdateInfiniteTerrainGpu(TerrainState state, DivisionComputeContext context,
            List<(int Offset, int Count)> dirtyRanges)
        {
            int budget = System.Math.Max(1, state.Settings.chunksPerFrame);
            int stride = state.Stride;
            int chunkTexels = stride * stride;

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

            float4[] baked;
            try
            {
                baked = BakeChunksOnGpu(context, state.Meta, requests, state.Resolution, stride);
            }
            catch (Exception ex)
            {
                Debug.Warning($"TerrainSystem: GPU chunk stream bake failed, falling back to CPU ({ex.Message})");
                return false;
            }

            for (int i = 0; i < requests.Count; i++)
            {
                float4[] chunk = new float4[chunkTexels];
                Array.Copy(baked, requests[i].outputOffset, chunk, 0, chunkTexels);
                TerrainChunkBaker.SmoothSlopes(chunk, stride);
                ApplyChunk(state, requestKeys[i], requestSlots[i], chunk, dirtyRanges);
            }

            GpuStreamedChunkCount += requests.Count;
            return true;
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
                    TerrainChunkBaker.SmoothSlopes(data, stride);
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
            int applied = 0;
            while (applied < System.Math.Max(1, state.Settings.chunksPerFrame)
                && state.Completed.TryDequeue(out ChunkResult? result))
            {
                state.InFlight = System.Math.Max(0, state.InFlight - 1);
                state.Pending.Remove(result.Key);
                if (result.Epoch != state.Epoch) continue;
                if (!IsDesired(state, result.Key)) continue;

                ApplyChunk(state, result.Key, result.Slot, result.Data, dirtyRanges);
                CpuStreamedChunkCount++;
                applied++;
            }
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
            using RWBuffer<float4> output = context.CreateRWBuffer<float4>(count * stride * stride);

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
            chunkStreamShader.SetRWBuffer("output", output);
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

            TerrainChunkBaker.SmoothSlopes(data, state.Stride);

            if (state.Data.Length != data.Length) state.Data = new float4[data.Length];
            Array.Copy(data, state.Data, data.Length);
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
            // All enabled worlds stream around the same rendered view. Enter the active
            // (camera-owning) world explicitly: this method runs inside each world's Render
            // scope, so W would otherwise resolve to the world being streamed.
            World? viewWorld = RenderPipeline.Instance?.RenderActiveWorld ?? WorldManager.CurrentWorld;
            WorldContext.Scope viewScope = default;
            if (viewWorld != null) viewScope = WorldContext.Enter(viewWorld);

            try
            {
            float3 result = new float3(0f, 0f, 0f);
            bool hasFallback = false;

            // The quadtree must follow the camera the render window is actually showing.
            // In the editor that is the free-flying editor camera while editing (and while
            // a play session is paused, because EditorCameraSystem re-activates it then).
            // During play mode and in a player build the rendering camera is the gameplay
            // ("main") camera, so the editor camera must not drag the terrain away from it.
            bool editorView = !EngineCore.IsInPlayMode || EngineCore.IsPaused;
            if (editorView)
            {
                foreach ((uint id, Transform transform, Camera camera) in W.QueryData<Transform, Camera>())
                {
                    if (id == EditorCamera.EditorCameraId || W.HasComponent<EditorCamera>(id))
                        return transform.position;
                }
            }

            // Gameplay camera selection. Prefer the camera with Player controls when
            // there are several, exactly like the audio listener.
            foreach ((uint id, Transform transform, Camera camera) in W.QueryData<Transform, Camera>())
            {
                if (id == EditorCamera.EditorCameraId || W.HasComponent<EditorCamera>(id)) continue;
                if (W.HasComponent<Player>(id)) return transform.position;
                if (!hasFallback)
                {
                    result = transform.position;
                    hasFallback = true;
                }
            }
            if (hasFallback) return result;

            // No gameplay camera at all: keep the old active-camera fallback so a
            // camera-less editor scene still streams around something sensible.
            foreach ((uint id, Transform transform, Camera camera) in W.QueryData<Transform, Camera>())
                if (camera.isActive) return transform.position;

            return result;
            }
            finally
            {
                if (viewWorld != null) viewScope.Dispose();
            }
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
