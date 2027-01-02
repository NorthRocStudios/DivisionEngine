//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Graphics;
using DivisionEngine.Components;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Dsdf;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering.AntiAliasing;
using DivisionEngine.Rendering.Denoising;
using DivisionEngine.Settings;
using DivisionEngine.Systems;
using Silk.NET.Input;
using Silk.NET.OpenGL;
using Silk.NET.Windowing;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Window = Silk.NET.Windowing.Window;

namespace DivisionEngine.Rendering
{

    /// <summary>
    /// SDF Render pipeline for Division Engine.
    /// </summary>
    public partial class RenderPipeline : IDisposable
    {
        /// <summary>
        /// Represents the debug mode of the render pipeline, if any.
        /// </summary>
        public enum DebugMode
        {
            None = 0, Depth = 1, WorldNormals = 2, ObjectID = 3, RaySteps = 4,
            Shadows = 5, LightContribution = 6, MipLevels = 9,
            // 7 and 8 were the separate Specular and Diffuse views, now folded into
            // LightContribution. 10 was the old terrain LOD-level tint. Shader debug
            // mode numbers are persistent, so leave both gaps retired.
            Roughness = 11, MaterialFlags = 12, ReflectionCutoff = 13,
            TerrainLayerWeights = 14, TerrainMasks = 15, RefractionPath = 16,
            GrassMask = 17, GrassPlacement = 18,
            TerrainLod = 19, AmbientOcclusionBreakdown = 20,
            SecondaryRayDiagnostics = 21, TriplanarWeights = 22,
            NormalMapInfluence = 23,
            // DSDF bounds diagnostics. Modes 24..32 were the retired counter modes; keep
            // the gap so persisted mode numbers stay stable.
            DsdfCertification = 33,
            DsdfLeafMask = 34,
            BoundCandidates = 35,
            DsdfSubBounds = 36,
            TerrainTraversal = 37,
        }

        /// <summary>One named entry in a debug-view selector.</summary>
        /// <param name="Mode">Value passed to the SDF shader's debugMode uniform.</param>
        /// <param name="Category">Group heading shown in the selector.</param>
        /// <param name="Label">Human-readable name shown by the editor.</param>
        public readonly record struct DebugModeOption(DebugMode Mode, string Category, string Label);

        /// <summary>
        /// Every implemented shader debug view in numeric order. UI selectors and CLI help
        /// consume this table so a mode added to the enum cannot silently go missing from
        /// the Environment window's Debug Mode dropdown again.
        /// </summary>
        public static IReadOnlyList<DebugModeOption> DebugModeOptions { get; } =
        [
            new(DebugMode.None, "General", "None"),
            new(DebugMode.Depth, "General", "Depth"),
            new(DebugMode.WorldNormals, "General", "World Normals"),
            new(DebugMode.ObjectID, "General", "Object ID"),
            new(DebugMode.RaySteps, "General", "Ray Steps"),
            new(DebugMode.SecondaryRayDiagnostics, "General", "Secondary-ray Diagnostics"),
            new(DebugMode.Shadows, "Shading", "Shadows"),
            new(DebugMode.LightContribution, "Shading", "Light Contribution"),
            new(DebugMode.AmbientOcclusionBreakdown, "Shading", "AO Breakdown"),
            new(DebugMode.Roughness, "Shading", "Per-pixel Roughness"),
            new(DebugMode.MaterialFlags, "Shading", "Material Flags"),
            new(DebugMode.ReflectionCutoff, "Shading", "Reflection Cutoff Mask"),
            new(DebugMode.RefractionPath, "Shading", "Refraction Diagnostics"),
            new(DebugMode.MipLevels, "Surface", "Mip Cascades"),
            new(DebugMode.TriplanarWeights, "Surface", "Triplanar UV Weights"),
            new(DebugMode.NormalMapInfluence, "Surface", "Normal Map Influence"),
            new(DebugMode.TerrainLod, "Terrain", "Terrain LOD"),
            new(DebugMode.TerrainTraversal, "Terrain", "Terrain Traversal Grid"),
            new(DebugMode.TerrainLayerWeights, "Terrain", "Terrain Layer Weights"),
            new(DebugMode.TerrainMasks, "Terrain", "Terrain Masks"),
            new(DebugMode.GrassMask, "Terrain", "Grass Mask"),
            new(DebugMode.GrassPlacement, "Terrain", "Grass Placement"),
            new(DebugMode.DsdfCertification, "DSDF Bounds", "DSDF Certification"),
            new(DebugMode.DsdfLeafMask, "DSDF Bounds", "DSDF Leaf Mask"),
            new(DebugMode.BoundCandidates, "DSDF Bounds", "Bound Candidate Mask"),
            new(DebugMode.DsdfSubBounds, "DSDF Bounds", "DSDF Sub-bounds"),
        ];

        // Special variables

        /// <summary>
        /// The current render pipeline instance running.
        /// </summary>
        public static RenderPipeline? Instance { get; private set; }

        /// <summary>
        /// Synchronization lock for thread safety
        /// </summary>
        public readonly Lock SyncLock = new Lock();
        private bool closeWindowWithCloseEvent = true;

        // OpenGL variables
        private GL? gl;
        private uint glTexture, glShaderProgram;
        // Set by the DeviceLost event (or the simulated-loss development hook) and acted
        // on at the start of the next frame, where the render thread can tear down and
        // rebuild in a safe order.
        private static volatile bool deviceLost;
        // Set when a setting that changes the D3D12 context options (currently the shader
        // model) changes. The render thread rebuilds the device through the same ordered
        // recovery path as a device loss so no resource is dropped under a live frame.
        private volatile bool contextRebuildRequested;
        private bool presentLogged;
        private bool announcedShaderCompile;

        // Diagnostic for "black/white window" reports: set DIVISION_LOG_PRESENT=1 to log one
        // read-back of the presented frame (what GL actually holds vs. the CPU colour buffer).
        private static readonly bool presentLogEnabled =
            System.Environment.GetEnvironmentVariable("DIVISION_LOG_PRESENT") is "1" or "true";
        private static readonly bool frameProfileEnabled =
            System.Environment.GetEnvironmentVariable("DIVISION_PROFILE_FRAME") is "1" or "true";

        // Development hook: DIVISION_SIMULATE_DEVICE_LOSS=<frames> flags the device as lost
        // after that many rendered frames, exercising the teardown/recovery path without
        // removing the real device. 0 (the default) disables it.
        private static readonly int simulateDeviceLossAfterFrames = ResolveSimulatedDeviceLossFrame();
        private float currentDpiScale = 1f;

        // Per-invocation sync/async colour readback switch for the embedded
        // editor live loop and Benchmark(). Null resolves from DIVISION_READBACK or the
        // compiled default. shot, --fixed-frame/RenderFixedFrames, frameRendered,
        // RenderSingleFrame, offscreen tests and PresentToGL always use the synchronous
        // GetData readback regardless of this switch.
        private const bool DefaultAsyncColorReadback = true;
        private static bool s_readbackEnvWarned;

        /// <summary>
        /// Per-invocation colour readback mode override for the live/bench path:
        /// <c>true</c> = persistent-staging async readback (the embedded editor consumes
        /// frame N-1 while frame N renders), <c>false</c> = the blocking synchronous
        /// readback, <c>null</c> = resolve from <c>DIVISION_READBACK</c> or the compiled
        /// default. Set by <c>--readback</c> in <c>ApplyTestRenderOptions</c>.
        /// </summary>
        public static bool? AsyncReadbackOverride { get; set; }

        /// <summary>
        /// Resolves whether the embedded editor live loop and <see cref="Benchmark"/> use
        /// the non-blocking colour readback. Precedence: <see cref="AsyncReadbackOverride"/>
        /// (CLI <c>--readback</c>), then <c>DIVISION_READBACK</c>, then the compiled default.
        /// Deterministic/offscreen/PresentToGL paths ignore this and stay synchronous.
        /// </summary>
        public static bool ResolveAsyncReadbackMode()
        {
            if (AsyncReadbackOverride is bool overridden) return overridden;
            string? env = System.Environment.GetEnvironmentVariable("DIVISION_READBACK")?.Trim();
            if (!string.IsNullOrEmpty(env))
            {
                if (env.Equals("async", StringComparison.OrdinalIgnoreCase) ||
                    env.Equals("on", StringComparison.OrdinalIgnoreCase) || env == "1") return true;
                if (env.Equals("sync", StringComparison.OrdinalIgnoreCase) ||
                    env.Equals("off", StringComparison.OrdinalIgnoreCase) || env == "0") return false;
                if (!s_readbackEnvWarned)
                {
                    s_readbackEnvWarned = true;
                    Debug.Warning($"Renderer: ignoring DIVISION_READBACK='{env}' (expected sync or async); using the default readback mode");
                }
            }
            return DefaultAsyncColorReadback;
        }

        /// <summary>Effective default colour readback mode name: "async" or "sync".</summary>
        public static string ReadbackModeName => ResolveAsyncReadbackMode() ? "async" : "sync";

        // Rendering variables

        /// <summary>
        /// Reference to the bound world that the renderer is using.
        /// </summary>
        public World? boundWorld;

        /// <summary>
        /// Reference to the renderer window handle.
        /// </summary>
        public IWindow? RendererWindow { get; private set; }

        /// <summary>
        /// Reference to the renderer's DivisionCompute device and context. Every
        /// compute pass, copy and readback in the frame goes through it.
        /// </summary>
        public DivisionComputeContext? Context { get; private set; }

        /// <summary>
        /// Whether the renderer is ready to process input or not.
        /// </summary>
        public bool InputReady { get; private set; } = false;

        /// <summary>
        /// Event to handle window close actions.
        /// </summary>
        public event Action? Close;

        /// <summary>
        /// Event called when input context is created, for handler setup on other threads, ex. Avalonia UI Thread.
        /// </summary>
        public event Action<IInputContext>? InputContextCreated;

        /// <summary>
        /// The current debug mode of the render pipeline.
        /// </summary>
        public DebugMode CurrentDebugMode { get; set; } = DebugMode.None;

        /// <summary>
        /// Optional debug-only per-kernel GPU timestamp capture for the SDF dispatch
        /// sequence. Null (the default) leaves the normal per-dispatch path unchanged.
        /// </summary>
        public GpuTimingCapture? GpuTiming { get; set; }

        /// <summary>
        /// Buffer of all of the object IDs per pixel on screen. A requested readback
        /// publishes a complete snapshot atomically (see <see cref="TryPickPixel"/>), so the
        /// property never exposes an array that the render thread is still writing.
        /// </summary>
        private volatile uint2[]? objectIds;
        public uint2[]? ObjectIDs { get => objectIds; private set => objectIds = value; }

        /// <summary>
        /// World/entity behind every entry of the combined SDF object buffer for the frame
        /// currently in <see cref="ObjectIDs"/>. Entity IDs collide across worlds, so
        /// picking must resolve the world through this table instead of using the raw ID.
        /// </summary>
        public IReadOnlyList<SDFRenderSystem.RenderObjectRef> ObjectRefs =>
            objectRefs ?? Array.Empty<SDFRenderSystem.RenderObjectRef>();

        /// <summary>
        /// World whose camera/environment supplied the frame that is currently displayed.
        /// Picking, DOF and gizmos target this world.
        /// </summary>
        public World? RenderActiveWorld { get; private set; }

        private SDFRenderSystem.RenderObjectRef[]? objectRefs;

        /// <summary>
        /// Resolves a GPU object index (the x component of <see cref="ObjectIDs"/>) to the
        /// world and entity that produced it. Returns false for background pixels or when
        /// no frame has been captured.
        /// </summary>
        public bool TryGetObjectRef(uint objectIndex, out World? world, out uint entityId)
        {
            SDFRenderSystem.RenderObjectRef[]? refs = objectRefs;
            if (refs == null || objectIndex >= refs.Length)
            {
                world = null;
                entityId = uint.MaxValue;
                return false;
            }

            world = refs[objectIndex].World;
            entityId = refs[objectIndex].EntityId;
            return true;
        }

        /// <summary>
        /// Buffer of all the editor handle IDs overlayed per pixel on screen.
        /// </summary>
        private volatile uint[]? handleIds;
        public uint[]? HandleIds { get => handleIds; private set => handleIds = value; }

        /// <summary>
        /// Buffer of packed icon IDs overlayed per pixel on screen. Each entry is
        /// <c>entityId + 1</c>; 0 means no icon.
        /// </summary>
        private volatile uint[]? iconIds;
        public uint[]? IconIds { get => iconIds; private set => iconIds = value; }

        /// <summary>
        /// True while the editor ID buffers (<see cref="ObjectIDs"/>, <see cref="HandleIds"/>,
        /// <see cref="IconIds"/>) hold a readback for the most recently completed render frame
        /// at the current render size. This is frame-scoped: a later frame rendered without a
        /// readback makes the buffers stale, so picking requests a fresh readback
        /// (<see cref="RequestIdReadback"/> / <see cref="TryPickPixel"/>) instead of reading
        /// IDs from an arbitrary earlier frame.
        /// </summary>
        public bool HasIdReadback
        {
            get
            {
                lock (idReadbackGate)
                    return hasIdReadback && idReadbackFrame == renderedFrame;
            }
        }

        /// <summary>Sequence number of the most recently completed render frame.</summary>
        public int RenderedFrame
        {
            get { lock (idReadbackGate) return renderedFrame; }
        }

        /// <summary>
        /// Sequence number of the render frame the published ID buffers were read back for,
        /// or -1 when no readback is available for the current render size.
        /// </summary>
        public int IdReadbackFrame
        {
            get { lock (idReadbackGate) return idReadbackFrame; }
        }

        // Picking buffers are copied back to the CPU only for frames that need them. All
        // freshness state is guarded by idReadbackGate so the render thread and the UI
        // thread never observe a half-updated readback.
        private readonly object idReadbackGate = new();
        private bool idReadbackRequested;
        private volatile bool hasIdReadback;
        private int idReadbackVersion;
        private int idReadbackFrame = -1;
        private int renderedFrame;
        private int renderFrameSequence;
        private uint2[]? objectIdReadbackAux;
        private uint[]? handleIdReadbackAux;
        private uint[]? iconIdReadbackAux;
        private SDFRenderSystem.RenderObjectRef[]? idReadbackObjectRefs;
        private IconRecord[]? idReadbackIconRecords;
        // Icon slot table captured while the icon pass draws, so the icon IDs read back for
        // this frame resolve against the same slots even if the UI rebuilds icons meanwhile.
        private IconRecord[]? frameIconRecords;
        private volatile bool depthReadbackRequested;

        /// <summary>
        /// Whether an offscreen render copies the editor ID buffers back eagerly. Tests
        /// that inspect <see cref="ObjectIDs"/> (and the other ID arrays) rely on this;
        /// benchmarks and golden captures do not read them and turn it off.
        /// </summary>
        public bool ReadIdsOnOffscreen { get; set; } = true;

        /// <summary>
        /// Requests that the next rendered frame copies the editor ID buffers back to the
        /// CPU and returns a token for <see cref="IsIdReadbackFresh"/> /
        /// <see cref="TryPickPixel"/>. Picking only needs the buffers around a click or a
        /// pointer move over the render view, so the render thread skips the readback (and
        /// its GPU stall) otherwise. The returned token is what pending clicks wait for: a
        /// readback is published at the end of a frame, and a later frame without another
        /// readback must not make a pending click lose the data it waited for.
        /// </summary>
        public int RequestIdReadback()
        {
            lock (idReadbackGate)
            {
                idReadbackRequested = true;
                return idReadbackVersion;
            }
        }

        /// <summary>
        /// True when a readback requested with <paramref name="requestToken"/> has completed
        /// and still belongs to the most recently completed frame. Pending clicks re-request
        /// when this turns false because a newer frame superseded the readback before the UI
        /// thread observed it.
        /// </summary>
        public bool IsIdReadbackFresh(int requestToken)
        {
            lock (idReadbackGate)
            {
                return hasIdReadback && idReadbackVersion > requestToken &&
                    idReadbackFrame == renderedFrame;
            }
        }

        /// <summary>
        /// Reads the object, handle and icon IDs at a screen pixel from a readback that
        /// satisfied <paramref name="requestToken"/> and still belongs to the most recently
        /// completed frame. All three values are captured under one lock so the UI thread can
        /// never mix pixels from two frames or observe a half-written buffer. Returns false
        /// when the requested readback has not landed yet (or was superseded), when the point
        /// is outside the render target, or when no ID buffers exist.
        /// </summary>
        public bool TryPickPixel(int screenX, int screenY, int requestToken,
            out uint2 objectId, out uint handleId, out uint iconId)
        {
            if (!TryPickPixel(screenX, screenY, requestToken, out IdPick pick))
            {
                objectId = default;
                handleId = 0;
                iconId = 0;
                return false;
            }
            objectId = pick.ObjectId;
            handleId = pick.HandleId;
            iconId = pick.IconId;
            return true;
        }

        /// <summary>
        /// Captures one consistent picking sample at a screen pixel from a readback that
        /// satisfied <paramref name="requestToken"/> and still belongs to the most recently
        /// completed frame: the raw object/handle/icon IDs plus the object and icon lookup
        /// tables of the frame that produced them. Everything is read under the ID readback
        /// lock, so a pending click can never mix pixels or lookup tables from different
        /// frames, and a world/icon-list change in a newer frame cannot remap an older pixel.
        /// </summary>
        public bool TryPickPixel(int screenX, int screenY, int requestToken, out IdPick pick)
        {
            pick = default;
            lock (idReadbackGate)
            {
                if (!hasIdReadback || idReadbackVersion <= requestToken ||
                    idReadbackFrame != renderedFrame)
                    return false;
                if (!TryGetIdBufferIndex(screenX, screenY, out int index)) return false;
                uint2[]? objects = objectIds;
                if (objects == null || index < 0 || index >= objects.Length) return false;
                uint2 objectId = objects[index];

                SDFRenderSystem.RenderObjectRef? objectRef = null;
                if (idReadbackObjectRefs is { } refs && objectId.x < refs.Length)
                    objectRef = refs[objectId.x];

                uint handleId = 0;
                if (handleIds is { } handles && index < handles.Length) handleId = handles[index];
                uint iconId = 0;
                if (iconIds is { } icons && index < icons.Length) iconId = icons[index];

                World? iconWorld = null;
                uint iconEntity = 0;
                bool iconHit = false;
                if (iconId != 0 && idReadbackIconRecords is { } iconMap)
                {
                    int slot = (int)(iconId - 1);
                    if (slot >= 0 && slot < iconMap.Length)
                    {
                        IconRecord record = iconMap[slot];
                        iconWorld = record.World;
                        iconEntity = record.EntityId;
                        iconHit = true;
                    }
                }

                pick = new IdPick(objectId, objectRef, handleId, iconId, iconWorld, iconEntity, iconHit);
                return true;
            }
        }

        /// <summary>
        /// Resolves the packed icon ID captured by <see cref="TryPickPixel"/> to its world and
        /// entity. Returns false for 0 (no icon) or a slot the current icon list no longer has.
        /// </summary>
        public bool TryResolveIcon(uint packedIconId, out World? world, out uint entityId)
        {
            world = null;
            entityId = 0;
            if (packedIconId == 0) return false;

            lock (SyncLock)
            {
                int slot = (int)(packedIconId - 1);
                if (slot < 0 || slot >= iconRecords.Count) return false;

                IconRecord record = iconRecords[slot];
                world = record.World;
                entityId = record.EntityId;
                return true;
            }
        }

        /// <summary>Maps a screen pixel to the render-target row-major index (Y flipped).</summary>
        private bool TryGetIdBufferIndex(int screenX, int screenY, out int index)
        {
            index = -1;
            int width, height;
            if (Mode == RunMode.Embedded)
            {
                width = EmbeddedWidth;
                height = EmbeddedHeight;
            }
            else if (RendererWindow != null)
            {
                width = RendererWindow.Size.X;
                height = RendererWindow.Size.Y;
            }
            else return false;

            if (screenX < 0 || screenY < 0 || screenX >= width || screenY >= height) return false;
            index = screenX + (height - 1 - screenY) * width;
            return index >= 0;
        }

        /// <summary>
        /// Requests that the next rendered frame copies the depth/normal buffer back for the
        /// DOF autofocus system. Without a request the renderer skips this multi-megabyte
        /// readback; the system only needs it when depth of field + autofocus are enabled.
        /// </summary>
        public void RequestDepthReadback() => depthReadbackRequested = true;

        /// <summary>
        /// Copies the GPU ID buffers into the already-published CPU arrays. Used for eager
        /// offscreen readbacks on the frame-driving thread, where callers capture the array
        /// references once and expect them to be updated in place across frames (the CLI
        /// scene tests rely on that). UI-driven readbacks use
        /// <see cref="ReadIdBuffersSnapshot"/> instead.
        /// </summary>
        private void ReadIdBuffersInPlace(int frameSequence)
        {
            objectIdBuffer?.GetData(ObjectIDs!);
            handleIdBuffer?.GetData(HandleIds!);
            iconIdBuffer?.GetData(IconIds!);
            lock (idReadbackGate)
            {
                if (ObjectIDs is null || HandleIds is null || IconIds is null) return;
                idReadbackObjectRefs = objectRefs;
                idReadbackIconRecords = frameIconRecords;
                hasIdReadback = true;
                idReadbackFrame = frameSequence;
                idReadbackVersion++;
            }
        }

        /// <summary>
        /// Copies the GPU ID buffers into the spare CPU set and publishes it atomically. The
        /// previously published arrays become the next spare, so the published snapshot is
        /// never written while a UI reader holds a reference to it; a reader that captures a
        /// pixel through <see cref="TryPickPixel"/> always sees one complete frame.
        /// </summary>
        private void ReadIdBuffersSnapshot(int frameSequence)
        {
            uint2[]? publishedObjects = ObjectIDs;
            uint[]? publishedHandles = HandleIds;
            uint[]? publishedIcons = IconIds;
            int length = publishedObjects?.Length ?? 0;
            if (publishedObjects is null || publishedHandles is null || publishedIcons is null ||
                length == 0 || publishedHandles.Length != length || publishedIcons.Length != length)
                return;

            uint2[] targetObjects = objectIdReadbackAux is { } spareObjects && spareObjects.Length == length
                ? spareObjects : new uint2[length];
            uint[] targetHandles = handleIdReadbackAux is { } spareHandles && spareHandles.Length == length
                ? spareHandles : new uint[length];
            uint[] targetIcons = iconIdReadbackAux is { } spareIcons && spareIcons.Length == length
                ? spareIcons : new uint[length];
            SDFRenderSystem.RenderObjectRef[]? frameObjectRefs = objectRefs;
            IconRecord[]? frameIcons = frameIconRecords;

            objectIdBuffer?.GetData(targetObjects);
            handleIdBuffer?.GetData(targetHandles);
            iconIdBuffer?.GetData(targetIcons);

            lock (idReadbackGate)
            {
                // Publish the new snapshot and keep the previous one as the spare. Swapping
                // the published arrays under the same gate as the freshness stamp keeps the
                // pair consistent for readers.
                objectIdReadbackAux = publishedObjects;
                handleIdReadbackAux = publishedHandles;
                iconIdReadbackAux = publishedIcons;
                ObjectIDs = targetObjects;
                HandleIds = targetHandles;
                IconIds = targetIcons;
                idReadbackObjectRefs = frameObjectRefs;
                idReadbackIconRecords = frameIcons;
                hasIdReadback = true;
                idReadbackFrame = frameSequence;
                idReadbackVersion++;
            }
        }

        /// <summary>
        /// Drops the readback state when the CPU arrays are reallocated or the device is torn
        /// down. The completion version is deliberately not reset: a pending click's token
        /// stays valid across the next successful readback.
        /// </summary>
        private void InvalidateIdReadback()
        {
            lock (idReadbackGate)
            {
                hasIdReadback = false;
                idReadbackFrame = -1;
            }
            objectIdReadbackAux = null;
            handleIdReadbackAux = null;
            iconIdReadbackAux = null;
            idReadbackObjectRefs = null;
            idReadbackIconRecords = null;
        }

        public enum RunMode { Windowed, Embedded }
        public RunMode Mode { get; private set; } = RunMode.Windowed;

        // Embedded-mode state
        private byte[]? embeddedBgraBuffer;
        private readonly Lock embeddedBufferLock = new();
        public int EmbeddedWidth { get; private set; } = 1;
        public int EmbeddedHeight { get; private set; } = 1;
        public event Action? FrameAvailable;

        private Thread? embeddedThread;
        private volatile bool embeddedRunning;
        private int embeddedBufferWidth = 0;
        private int embeddedBufferHeight = 0;

        // Rendering storage
        private RWTexture2D<float>? lowResDepthTex;
        private RWTexture2D<float4>? lowResRenderTex; // Optional, for debugging
        private RWTexture2D<float4>? renderTex;
        private RWTexture2D<float4>? ctssEdgeTex;
        private RWTexture2D<float4>? depthNormalsTex;

        /// <summary>Primary hit position per pixel; the secondary SDF passes trace from it.</summary>
        private RWTexture2D<float4>? primaryPositionTex;
        private RWBuffer<uint2>? objectIdBuffer;
        private RWBuffer<uint>? handleIdBuffer;

        // Buffer storage
        private StructuredBuffer<SDFObjectDTO>? sdfObjBuffer;
        private StructuredBuffer<float4>? sdfBoundsBuffer;
        private StructuredBuffer<DsdfLeafBound>? sdfLeafBoundsBuffer;
        private StructuredBuffer<int4>? sdfLeafMetaBuffer;
        private StructuredBuffer<int4>? sdfSubMetaBuffer;
        private StructuredBuffer<SDFGroupBound>? sdfGroupsBuffer;
        private StructuredBuffer<SDFLightDTO>? lightsBuffer;
        private Buffer<uint>? textureBuffer;
        private StructuredBuffer<TextureMetadata>? textureMetaBuffer;

        /// <summary>
        /// DivisionCompute cannot bind a zero-length structured buffer, so a world with no
        /// SDF objects is drawn with this sentinel. Its terrain data index is -1, which
        /// makes the shader return a far distance for it: the environment sky renders
        /// instead of the viewport freezing on the previous world's last frame.
        /// </summary>
        private static readonly SDFObjectDTO EmptyWorldObject = new()
        {
            entityID = uint.MaxValue,
            type = 9, // Terrain: index -1 is rejected before any terrain data is read.
            rotation = new float4(0f, 0f, 0f, 1f),
            scaling = new float3(1f, 1f, 1f),
            terrainDataIndex = -1,
            stepBias = 1f,
        };

        // Terrain storage
        private Buffer<float4>? terrainHeightBuffer;
        private Buffer<int4>? terrainChunkInfoBuffer;
        private StructuredBuffer<TerrainDTO>? terrainMetadataBuffer;
        private Buffer<float>? terrainTraversalGridBuffer;
        private long terrainTraversalGridVersion = -1;

        // Prototype fixed-terrain hierarchical traversal (DIVISION_TERRAIN_TRAVERSAL=0
        // disables it for A/B captures). Only terrain 0 with a ready max grid is affected.
        private static readonly bool TerrainTraversalEnabled =
            System.Environment.GetEnvironmentVariable("DIVISION_TERRAIN_TRAVERSAL") is not ("0" or "false");
        private bool rebuildTerrainBuffer = true;
        private readonly List<(int Offset, int Count)> terrainUploadScratch = [];

        // DSDF scene programs. The tables are shared by every instance and only rebuilt
        // when a new asset program is registered.
        private StructuredBuffer<DsdfPreviewNode>? dsdfNodeBuffer;
        private StructuredBuffer<DsdfPreviewChainOp>? dsdfChainBuffer;
        private StructuredBuffer<DSDFMaterialDTO>? dsdfMaterialBuffer;
        private StructuredBuffer<DsdfPreviewNode>? dsdfUnionNodeBuffer;
        private int dsdfProgramVersion = -1;
        private DsdfLeafBound[] dsdfLeafBoundTemplate = [];
        private DsdfLeafBound[] dsdfSubBoundTemplate = [];

        // Post-processing storage
        private RWTexture2D<float4>? fxaaInputTex;

        // Compiled kernels, cached per shader type: compilation is expensive and the
        // shader objects are stateless between dispatches.
        private readonly Dictionary<Type, DivisionShader> shaders = [];

        /// <summary>
        /// One in-flight shader build: the DXC compile plus D3D12 shader creation (and, for
        /// eager shaders, pipeline-state creation), all on a worker thread. Creating the
        /// pipeline states for the large SDF shader can take minutes in the driver, so it
        /// runs off the render thread (and off <see cref="SyncLock"/>); for the lazy SDF
        /// shader the pipeline states are prepared afterwards by
        /// <see cref="EnsurePipelineStatesReady"/> on its own worker. Only installing the
        /// finished shader in <see cref="shaders"/> happens on the render thread. Meanwhile
        /// the renderer skips frames instead of stalling the pipeline (and any UI thread
        /// waiting on <see cref="SyncLock"/>).
        /// </summary>
        private sealed class ShaderBuild
        {
            public required Type ShaderType { get; init; }
            public required DivisionComputeContext Context { get; init; }
            public required long StartedTicks { get; init; }
            public required ShaderFlags Flags { get; init; }

            /// <summary>The worker task; assigned immediately after construction.</summary>
            public Task<DivisionShader?> Task { get; set; } = null!;

            /// <summary>
            /// Set under <see cref="SyncLock"/> when the pipeline stops waiting for this
            /// build (reload, device recovery or shutdown). A detached build's shader is
            /// never installed; it is disposed as soon as the worker finishes.
            /// </summary>
            public volatile bool Detached;

            /// <summary>
            /// Set under <see cref="SyncLock"/> just before the worker calls
            /// <c>Context.CreateShader</c>. Teardown keeps the context alive until that
            /// call (and the pipeline-state creation an eager shader performs) has returned.
            /// </summary>
            public bool PipelineStateStarted { get; set; }

            /// <summary>Guards exactly-once disposal of a shader produced by a detached build.</summary>
            public int ResultDisposed;
        }

        private readonly Dictionary<Type, ShaderBuild> pendingShaderCompiles = [];
        private readonly HashSet<Type> failedShaderCompiles = [];

#if !DIVISIONCOMPUTE_PACKAGED
        /// <summary>
        /// One in-flight lazy pipeline-state preparation batch (see
        /// <see cref="EnsurePipelineStatesReady"/>). The SDF shader creates its per-kernel
        /// pipeline states only after the frame's dispatch gates are known, so the driver's
        /// multi-minute JIT still runs off the render thread while the editor skips frames.
        /// Detach/dispose handling mirrors <see cref="ShaderBuild"/>: reload and device
        /// teardown never dispose a shader while a worker is inside
        /// <c>CreateComputePipelineState</c>.
        /// </summary>
        private sealed class PipelineStatePrepare
        {
            public required Type ShaderType { get; init; }
            public required DivisionShader Shader { get; init; }
            public required int[] KernelIndices { get; init; }
            public required string Flags { get; init; }
            public required long StartedTicks { get; init; }
            public required int ColdBefore { get; init; }

            /// <summary>The worker task; assigned immediately after construction.</summary>
            public Task Task { get; set; } = null!;

            /// <summary>
            /// Set under <see cref="SyncLock"/> when the cache drops the shader (reload,
            /// device recovery or shutdown). The worker is allowed to finish; the shader is
            /// disposed once it returns.
            /// </summary>
            public volatile bool Detached;

            /// <summary>Guards exactly-once disposal of a detached preparation's shader.</summary>
            public int ShaderDisposed;
        }

        private readonly Dictionary<Type, PipelineStatePrepare> pendingPipelineStatePrepares = [];

        /// <summary>
        /// Cleanup tasks of preparations detached by a shader reload. They are kept until the
        /// next device teardown so the context is not disposed while an old batch is still
        /// inside the driver (the cleanup disposes the retired shader once its worker returns).
        /// </summary>
        private readonly List<Task> retiredPipelineStatePrepares = [];
#endif

        /// <summary>
        /// True while a CLI/offscreen render (which needs a complete frame and has no
        /// UI to keep responsive) is driving the pipeline.
        /// </summary>
        private bool offscreenRendering;
        private bool skipColorReadbackForBenchmark;

        // Non-blocking colour readback state. asyncColorReadback is only set
        // by EmbeddedLoop and Benchmark; every offscreen/deterministic/PresentToGL caller
        // leaves it false and therefore runs the synchronous path. colorReadback is the
        // persistent staging object (one allocation per context+size, reused every frame).
        private bool asyncColorReadback;
        private TextureReadback<float4>? colorReadback;
        private bool colorReadbackFresh;
        private double readbackWaitMs = -1;
        private double readbackCopyOutMs = -1;
        private double readbackRecordMs = -1;
        private double readbackConsumeMs = -1;

        /// <summary>
        /// Rendered pixels buffer.
        /// </summary>
        public float4[]? Pixels { get; private set; }

        /// <summary>
        /// Depth and world normals (r - depth, gba - normalized world normal vector).
        /// </summary>
        public float4[]? DepthNormalPixels { get; private set; }

        /// <summary>
        /// When set, renders are reproducible: the checkerboard (temporal) path is
        /// disabled and the caller drives a fixed number of frames at a fixed time
        /// step. Set by <c>--cli shot --fixed-frame</c> before rendering.
        /// </summary>
        public static bool DeterministicCapture { get; set; }

        /// <summary>
        /// Runs the CTSS sub-pixel edge reconstruction pass (internal edges). On by
        /// default; the pass is skipped when it is false, which is how its contribution is
        /// measured and how the editor can turn it off while it is being tuned.
        /// </summary>
        public static bool CtssSerEnabled { get; set; } = true;

        /// <summary>
        /// Test-only override for the self-AO estimator. Null uses the persisted
        /// <see cref="EngineSettings.SelfAmbientOcclusionMode"/> setting.
        /// </summary>
        public static SelfAoMode? SelfAoModeOverride { get; set; }

        /// <summary>
        /// Draws an axis-aligned wireframe box around every finite SDF object. The Environment
        /// window's tools expose this as "Bounding Boxes"; it is an editor overlay, so it is
        /// drawn after post-processing and is not part of the rendered image.
        /// </summary>
        public static bool ShowBoundingBoxes { get; set; }

        /// <summary>
        /// Test-only override for the number of primary samples per pixel when CTSS is
        /// off. The engine normally samples twice; metrics measure denoised frames
        /// against a converged reference rendered with a much higher count.
        /// </summary>
        public static int? SampleCountOverride { get; set; }

        /// <summary>
        /// Test-only override for the frame counter the shaders use to decorrelate their
        /// stochastic samples. Quality tests render several configurations that must see
        /// exactly the same sample sequence so denoised and noisy frames are comparable.
        /// </summary>
        public static int? FrameCountOverride { get; set; }

        /// <summary>
        /// Test/debug hook: 0 shows the resolved frame, 1 the filtered reflection channel,
        /// 2 the filtered refraction channel and 3 the base shading.
        /// </summary>
        public static int DenoiseChannelDebug { get; set; }

        /// <summary>
        /// Drops the temporal denoiser and temporal anti-aliasing history. Call after a
        /// camera teleport, a render size change or between headless test configurations
        /// so pixels from an unrelated frame are never accumulated into the current one.
        /// </summary>
        public void ResetDenoiseHistory()
        {
            denoiseHistoryReady = false;
            hasPreviousCameraFrame = false;
            divisionPostProcess?.ResetTaaHistory();
        }

        /// <summary>
        /// Effective checkerboard state of the most recently rendered frame:
        /// <see cref="CheckerboardRenderingEnabled"/> captured once the frame's parity was
        /// resolved. gputimings reports this after Benchmark() instead of sampling the
        /// pre-frame setting.
        /// </summary>
        public bool LastFrameCheckerboard { get; private set; }

        /// <summary>
        /// Is checkerboard rendering enabled (renders half the pixels each frame). The SDF
        /// and ocean passes share this state and the same parity mapping; a deterministic
        /// capture stays full width unless a positive --checkerboard on override is given.
        /// </summary>
        public static bool CheckerboardRenderingEnabled => CheckerboardOverride
            ?? (!DeterministicCapture && (EngineSettings.Instance?.CheckerboardRendering ?? false));

        /// <summary>
        /// Optional runtime override for checkerboard rendering. CLI tests use it to
        /// exercise the editor's default half-resolution path without touching settings.
        /// </summary>
        public static bool? CheckerboardOverride { get; set; }

        /// <summary>
        /// Number of frames that finished rendering. Used by the editor to defer
        /// background shader preloading until the renderer has compiled what it needs
        /// for the first frame, so the two never duplicate expensive compiles.
        /// </summary>
        public static long FramesRendered { get; private set; }

        // Time measurement

        /// <summary>
        /// Time the renderer has elapsed.
        /// </summary>
        public static double Time { get; private set; }

        /// <summary>
        /// Time between frames.
        /// </summary>
        public static double DeltaTime { get; private set; }

        // Handles
        private float3? editorHandlePosition = null;
        private float editorHandleScale = 1.0f;
        private uint currentHoveredHandle = 0;

        // Editor grid (drawn by the handles overlay; only the editor enables it).
        private GridPlane? editorGridPlane = null;
        private float editorGridCellSize = 1.0f;

        // Icons. The GPU icon ID buffer stores the slot index + 1, not an entity ID:
        // entity IDs are world-local, so every icon also carries its world here.
        private readonly record struct IconRecord(
            World? World, uint EntityId, float3 Position, IconType IconType, float3 Direction);

        /// <summary>
        /// One consistent picking sample captured from a fresh ID readback: the raw IDs at a
        /// pixel plus the object and icon lookup tables of the frame that produced them. The
        /// object/icon tables are snapshotted with the ID buffers, so a world or icon-list
        /// change in a newer frame cannot remap an older pixel to the wrong entity.
        /// </summary>
        public readonly record struct IdPick(
            uint2 ObjectId,
            SDFRenderSystem.RenderObjectRef? ObjectRef,
            uint HandleId,
            uint IconId,
            World? IconWorld,
            uint IconEntityId,
            bool IconHit);

        private readonly List<IconRecord> iconRecords = [];
        private readonly Dictionary<(World? World, uint EntityId), int> iconSlots = [];
        private RWBuffer<uint>? iconIdBuffer;
        private bool iconIdsDirty;

        // Denoising
        private Buffer<float>? kernelBuffer; // Reconstruction kernel
        private RWTexture2D<float4>? postProcessTex;
        // Original reflection/refraction radiance written by the SDF pass, plus one
        // ping-pong pair per channel so a filter dispatch writes exactly one texture.
        private RWTexture2D<float4>? reflectionTex;
        private RWTexture2D<float4>? refractionTex;
        private RWTexture2D<float4>? reflectionA;
        private RWTexture2D<float4>? reflectionB;
        private RWTexture2D<float4>? refractionA;
        private RWTexture2D<float4>? refractionB;
        // Output the selected denoise channel does not write. D3D12 rejects a dispatch that
        // binds one resource as both SRV and UAV, so the unused output must not alias any
        // input; pointing it at the other channel's ping-pong texture did exactly that.
        private RWTexture2D<float4>? denoiseScratch;
        // Per-pixel roughness/metallic/flags/reflection-weight.
        private RWTexture2D<float4>? materialTex;

        // Temporal accumulation for the denoised secondary channels. The ping-pong pairs
        // are the accumulation targets; the spatial filter outputs feed them each frame.
        private RWTexture2D<float4>? historyReflectionA;
        private RWTexture2D<float4>? historyReflectionB;
        private RWTexture2D<float4>? historyRefractionA;
        private RWTexture2D<float4>? historyRefractionB;
        private RWTexture2D<float4>? prevDepthNormalsTex;
        private bool denoiseHistoryReady;
        private bool denoiseHistoryFlip;
        private CameraFrame previousCameraFrame;
        private bool hasPreviousCameraFrame;
        private bool temporalDenoiseReported;
        private bool lastFrameCheckerboard;
        private Camera? lastRenderCamera;
        // Camera identity resolved once for the current frame (see
        // SDFRenderSystem.SelectFrameCamera). Set before the frame targets are created and
        // read by the CTSS/ocean gates, the post chain, DOF, terrain streaming and picking.
        private SDFRenderSystem.FrameCamera? frameCamera;
        private bool frameCameraResolved;

        // DivisionCompute post-processing. It shares the pipeline device, so the
        // effect chain runs GPU-to-GPU with no upload or readback.
        private DivisionPostProcess? divisionPostProcess;
        private bool divisionPostUnavailable;
        // Set by ReloadShaders; consumed on the render thread before the next post-process
        // invocation, so clearing the stage's own shader cache never races a dispatch.
        private volatile bool divisionPostShadersStale;

        // Reused every frame so collecting custom effects does not allocate. The post
        // stage consumes it synchronously before the next render step.
        private readonly List<CustomPostProcessComponent> customEffectBuffer = [];

        // Input context
        private IInputContext? inputContext;

        // Textures
        private bool rebuildTextureBuffer = true;

        // Uploads that did not fit in the DivisionCompute upload ring; each one is
        // reported once so an oversized project skips frames with one clear message
        // instead of spamming the log every frame.
        private readonly HashSet<string> uploadRingGuardLogged = [];

        /// <summary>
        /// Create a new render pipeline.
        /// </summary>
        public RenderPipeline()
        {
            Instance = this;
            TextureSystem.UpdatedTextureData += () => rebuildTextureBuffer = true;
            TerrainSystem.UpdatedTerrainData += () => rebuildTerrainBuffer = true;
        }

        /// <summary>
        /// Binds the WorldManager.CurrentWorld to this render pipeline.
        /// </summary>
        /// <returns>If the world was successfully bound</returns>
        public bool BindCurrentWorld()
        {
            World? world = WorldManager.CurrentWorld;
            if (world == null)
            {
                boundWorld = null;
                return false;
            }

            bool changed = !ReferenceEquals(boundWorld, world);
            boundWorld = world;
            if (changed)
                Debug.Info($"Renderer: bound world '{world.Name}' ({world.GetEntityIds().Length} entities)");
            ResetDenoiseHistory();
            return true;
        }

        /// <summary>
        /// Clears the bound world reference. Called during project teardown so the
        /// render thread doesn't keep operating on a world whose systems have been
        /// unloaded. Safe to call from any thread.
        /// </summary>
        public void UnbindWorld()
        {
            lock (SyncLock)
            {
                boundWorld = null;
                editorGridPlane = null;
                ResetDenoiseHistory();
            }
        }

        /// <summary>
        /// Releases the compute device and every GPU resource owned by this pipeline:
        /// render targets, buffers, shaders, fluid/ocean/atmosphere targets and the D3D12
        /// context itself. Headless callers that create several pipelines in one process
        /// (CLI regression tests and tools) call this when they are done with a pipeline
        /// instead of waiting for process exit. After disposal the pipeline can still
        /// render again; the next frame simply recreates the device from scratch.
        /// </summary>
        public void Dispose()
        {
            lock (SyncLock)
            {
                TearDownDevice(disposeInputContext: true);
                boundWorld = null;
                editorGridPlane = null;
            }
            if (ReferenceEquals(Instance, this))
                Instance = null;
        }

        /// <summary>
        /// Creates the compute device if it does not exist yet and reports whether one is
        /// available.
        /// </summary>
        /// <remarks>
        /// A pipeline only creates its <see cref="Context"/> when it renders a frame, which
        /// systems that render independently (GPU terrain chunk streaming) then use. Tools
        /// and tests that drive those systems headlessly call this first so they exercise the
        /// GPU path instead of the CPU fallback, without paying for a full frame (and the
        /// large raymarch shader) just to create the device.
        /// </remarks>
        /// <returns><c>true</c> when a compute device is available.</returns>
        public bool EnsureDevice()
        {
            EnsureContext();
            return Context != null;
        }

        /// <summary>
        /// Updates the DPI scaling factor for input coordinate conversion.
        /// </summary>
        public void UpdateDpiScale(float scale) => currentDpiScale = scale;

        #region editorDrawing

        /// <summary>
        /// Sets the position where editor handles should be rendered.
        /// </summary>
        public void ShowHandles(float3 position, float scale = 1.0f)
        {
            editorHandlePosition = position;
            editorHandleScale = scale;
        }

        /// <summary>
        /// Hides the editor handles.
        /// </summary>
        public void HideHandles() => editorHandlePosition = null;

        /// <summary>
        /// Shows the editor grid on a plane. The grid belongs to the handles overlay:
        /// it is dispatched in the same pass, under the transform gizmo, and is only
        /// enabled by the editor (or an explicit test capture), never by player builds.
        /// </summary>
        /// <param name="plane">Plane the gridlines lie on.</param>
        /// <param name="cellSize">World-space size of one minor grid cell.</param>
        public void ShowGrid(GridPlane plane, float cellSize = 1.0f)
        {
            editorGridPlane = plane;
            editorGridCellSize = math.max(cellSize, 1e-4f);
        }

        /// <summary>
        /// Hides the editor grid.
        /// </summary>
        public void HideGrid() => editorGridPlane = null;

        /// <summary>
        /// Gets a handle index at a screen coordinate.
        /// </summary>
        /// <param name="screenX">X position on the render target</param>
        /// <param name="screenY">Y position on the render target</param>
        /// <returns>Handle uint index</returns>
        public uint GetHandleAtPosition(int screenX, int screenY)
        {
            uint[]? handles = HandleIds;
            // Check if we're in embedded mode
            int flippedY, index;
            if (Mode == RunMode.Embedded)
            {
                if (handles == null || screenX < 0 || screenY < 0 ||
                    screenX >= EmbeddedWidth || screenY >= EmbeddedHeight) return 0;

                flippedY = EmbeddedHeight - 1 - screenY;
                index = screenX + flippedY * EmbeddedWidth;

                // Validate index bounds
                if (index < 0 || index >= handles.Length) return 0;
                return handles[index];
            }

            // Original windowed mode
            if (RendererWindow == null || handles == null || screenX < 0 || screenY < 0 ||
                screenX >= RendererWindow?.Size.X || screenY >= RendererWindow?.Size.Y) return 0;

            int width = RendererWindow!.Size.X;
            flippedY = RendererWindow.Size.Y - 1 - screenY;
            index = screenX + flippedY * width;

            if (index < 0 || index >= handles.Length) return 0;
            return handles[index];
        }

        /// <summary>
        /// Returns the entity ID of an editor icon at a specified screen point.
        /// </summary>
        /// <remarks>
        /// Entity 0 is valid, so callers that need to distinguish it from an empty pixel
        /// should use <see cref="TryGetIconAtPosition"/>.
        /// </remarks>
        /// <param name="screenX">Rendered pixel X coord</param>
        /// <param name="screenY">Rendered pixel Y coord</param>
        /// <returns>Entity ID, or 0 when there is no icon</returns>
        public uint GetIconAtPosition(int screenX, int screenY)
            => TryGetIconAtPosition(screenX, screenY, out uint entityId) ? entityId : 0;

        /// <summary>
        /// Tries to get the world and entity of an editor icon at a specified screen point.
        /// </summary>
        /// <param name="screenX">Rendered pixel X coord</param>
        /// <param name="screenY">Rendered pixel Y coord</param>
        /// <param name="world">World the icon belongs to.</param>
        /// <param name="entityId">Entity the icon belongs to.</param>
        /// <returns>True when an icon covers the point.</returns>
        public bool TryGetIconAtPosition(int screenX, int screenY, out World? world, out uint entityId)
        {
            world = null;
            entityId = 0;
            uint[]? icons = IconIds;
            if (icons == null) return false;
            int flippedY, index;

            if (Mode == RunMode.Embedded)
            {
                if (screenX < 0 || screenY < 0 ||
                    screenX >= EmbeddedWidth || screenY >= EmbeddedHeight) return false;

                flippedY = EmbeddedHeight - 1 - screenY;
                index = screenX + flippedY * EmbeddedWidth;

                if (index < 0 || index >= icons.Length) return false;
            }
            else
            {
                if (RendererWindow == null ||
                    screenX < 0 || screenY < 0 ||
                    screenX >= RendererWindow.Size.X || screenY >= RendererWindow.Size.Y) return false;

                int width = RendererWindow.Size.X;
                int height = RendererWindow.Size.Y;
                flippedY = height - 1 - screenY;
                index = screenX + flippedY * width;

                if (index < 0 || index >= icons.Length) return false;
            }

            // Icons are stored as icon slot + 1 so 0 (the zero-initialised buffer) means
            // "no icon" while slot 0 remains selectable.
            return TryResolveIcon(icons[index], out world, out entityId);
        }

        /// <summary>
        /// Tries to get the entity ID of an editor icon at a specified screen point. Prefer
        /// the overload that also returns the owning world: entity IDs collide across worlds.
        /// </summary>
        public bool TryGetIconAtPosition(int screenX, int screenY, out uint entityId)
            => TryGetIconAtPosition(screenX, screenY, out _, out entityId);

        /// <summary>
        /// Notifies the render pipeline of the current mouse position to update focused handles.
        /// </summary>
        /// <param name="mouseX">Mouse X position</param>
        /// <param name="mouseY">Mouse Y position</param>
        public void UpdateHoveredHandle(int mouseX, int mouseY)
        {
            lock (SyncLock)
            {
                // Hover is display-only, but it must not read IDs from a frame that is no
                // longer current. Keep the previous highlight while no fresh readback is
                // available; the next completed readback updates it on the following tick.
                if (!HasIdReadback) return;
                uint[]? handles = HandleIds;
                if (handles == null) return;

                int width, height;
                if (Mode == RunMode.Embedded)
                {
                    width = EmbeddedWidth;
                    height = EmbeddedHeight;
                }
                else if (RendererWindow != null)
                {
                    width = RendererWindow.Size.X;
                    height = RendererWindow.Size.Y;
                }
                else return;

                // Validate coordinates first
                if (mouseX < 0 || mouseX >= width || mouseY < 0 || mouseY >= height)
                {
                    currentHoveredHandle = 0;
                    return;
                }

                int flippedY = height - 1 - mouseY;
                int index = mouseX + flippedY * width;

                // Validate the index is within the array bounds
                if (index < 0 || index >= handles.Length)
                {
                    currentHoveredHandle = 0;
                    return;
                }
                currentHoveredHandle = handles[index];
            }
        }

        /// <summary>
        /// Shows an icon at a position in the world.
        /// </summary>
        /// <remarks>(editor only)</remarks>
        /// <param name="position">3D icon world position</param>
        /// <param name="icon">Icon type to display</param>
        /// <param name="direction">Diretion the icon points in</param>
        /// <param name="entityId">Entity ID icon is attached to</param>
        /// <param name="world">World that owns the entity; defaults to the bound world</param>
        public void ShowIcon(float3 position, IconType icon, float3 direction, uint entityId,
            World? world = null)
        {
            lock (SyncLock)
            {
                World? owner = world ?? boundWorld;
                (World?, uint) key = (owner, entityId);
                IconRecord record = new(owner, entityId, position, icon, direction);
                if (iconSlots.TryGetValue(key, out int slot))
                {
                    iconRecords[slot] = record;
                }
                else
                {
                    iconSlots[key] = iconRecords.Count;
                    iconRecords.Add(record);
                }
            }
        }

        /// <summary>
        /// Clears the icon list before the editor rebuilds it for this frame. Without this
        /// the slot <see cref="IconIds"/> points at could refer to a stale icon.
        /// </summary>
        public void BeginIconFrame()
        {
            lock (SyncLock)
            {
                iconRecords.Clear();
                iconSlots.Clear();
            }
        }

        /// <summary>
        /// Hides an icon from view in the editor.
        /// </summary>
        /// <param name="entityId">Entity ID to hide icon for</param>
        /// <param name="world">World that owns the entity; null removes it in every world</param>
        public void HideIcon(uint entityId, World? world = null)
        {
            lock (SyncLock)
            {
                if (world != null)
                {
                    iconSlots.Remove((world, entityId));
                }
                else
                {
                    foreach ((World?, uint) key in iconSlots.Keys
                                 .Where(key => key.Item2 == entityId).ToList())
                        iconSlots.Remove(key);
                }
            }
        }

        /// <summary>
        /// Clears all rendered icons in the editor.
        /// </summary>
        public void ClearIcons()
        {
            lock (SyncLock)
            {
                iconRecords.Clear();
                iconSlots.Clear();
            }
        }

        #endregion editorDrawing
        #region embeddedRendering

        /// <summary>
        /// Starts the render pipeline in embedded mode.
        /// </summary>
        /// <param name="targetFps">Target frames per second to run at</param>
        public void RunEmbedded(double targetFps)
        {
            Mode = RunMode.Embedded;
            deviceLost = false;
            WarnIfShaderCacheCold();

            embeddedRunning = true;
            embeddedThread = new Thread(() => EmbeddedLoop(targetFps))
            {
                IsBackground = true,
                Name = "DivisionEmbeddedRenderer"
            };
            embeddedThread.Start();
        }

        /// <summary>
        /// Stops the embedded renderer.
        /// </summary>
        public void StopEmbedded()
        {
            embeddedRunning = false;
            embeddedThread?.Join(500);
        }

        /// <summary>
        /// Called by the hosting control whenever its size changes.
        /// </summary>
        public void SetEmbeddedViewportSize(int width, int height)
        {
            lock (SyncLock)
            {
                EmbeddedWidth = math.max(1, width);
                EmbeddedHeight = math.max(1, height);
            }
        }

        private void EmbeddedLoop(double targetFps)
        {
            // Create the device on the thread that will submit every frame. The queue and
            // fence are then created and waited on by the same thread that renders.
            EnsureContext();
            bool useAsyncReadback = ResolveAsyncReadbackMode();
            asyncColorReadback = useAsyncReadback;
            Debug.Info(useAsyncReadback
                ? "Renderer: colour readback mode=async (persistent staging; consumes frame N-1 while frame N renders - the editor displays one frame behind; shot/fixed-frame/offscreen/PresentToGL stay synchronous)"
                : "Renderer: colour readback mode=sync (blocking colour readback each frame)");
            Stopwatch sw = Stopwatch.StartNew();
            double last = sw.Elapsed.TotalSeconds;
            int frameCount = 0;
            double fpsUpdateTimer = 0;

            try
            {
                while (embeddedRunning)
                {
                    double fps = EngineSettings.Instance?.MaxFPS > 0 ? EngineSettings.Instance.MaxFPS : targetFps;
                    double frameBudget = 1.0 / fps;
                    double now = sw.Elapsed.TotalSeconds;
                    double delta = now - last;

                    if (delta < frameBudget)
                    {
                        Thread.Sleep(1);
                        continue;
                    }

                    last = now;
                    frameCount++;
                    fpsUpdateTimer += delta;

                    // Update FPS counter every second
                    if (fpsUpdateTimer >= 1.0)
                    {
                        // This will be picked up by TimeSystem's Render() method
                        frameCount = 0;
                        fpsUpdateTimer = 0;
                    }

                    // Snapshot ONCE per frame
                    int frameWidth, frameHeight;
                    lock (SyncLock)
                    {
                        frameWidth = EmbeddedWidth;
                        frameHeight = EmbeddedHeight;
                    }

                    // IMPORTANT: This will set DeltaTime and Time for the TimeSystem
                    RenderFrame(delta, frameWidth, frameHeight, presentToGL: false);
                    // Only convert/raise when this call produced a frame at the
                    // current size. Async mode has no N-1 yet on the first frame after start,
                    // a resize or device recovery (Pixels may be zeroed/reallocated); sync mode
                    // writes Pixels every completed frame. Avoids converting a stale/zero buffer.
                    if (!colorReadbackFresh) continue;
                    ConvertPixelsToBgra(frameWidth, frameHeight);
                    FrameAvailable?.Invoke();
                }
            }
            finally
            {
                // The embedded renderer owns the compute context: release it (resources,
                // shaders, static GPU caches, then the context) when the loop stops so a
                // long-lived process does not keep a D3D12 device alive after StopEmbedded.
                lock (SyncLock)
                {
                    TearDownDevice(disposeInputContext: true);
                }
            }
        }

        #endregion embeddedRendering

        /// <summary>
        /// Default upload-ring size for the renderer's compute context: 512 MiB.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The ring is the persistently mapped staging memory that
        /// <c>CreateBuffer</c>/<c>CreateTexture</c> and <c>SetData</c> uploads copy through.
        /// A single upload larger than the ring is staged in chunks: each chunk is copied
        /// by its own submitted command list and the ring drains the queues when it wraps,
        /// so an upload is not limited by the ring size. The 512 MiB default lets the
        /// engine's largest single uploads - a 4096 fixed terrain heightmap
        /// (4098² × 16 B ≈ 256.2 MiB), a 4K RGBA8 texture with mips (≈ 89 MB) and the
        /// 4096×2160 read-write ID buffers (70.8 MB for <c>uint2</c>, 35.4 MB for each
        /// <c>uint</c> buffer) - go through the ring in one pass.
        /// </para>
        /// <para>
        /// Because the ring is persistently mapped host memory reserved per context, large
        /// packs (several 4K textures, large infinite terrains) no longer need a bigger
        /// ring, but raising it with <c>DIVISION_COMPUTE_UPLOAD_RING_MB</c> (1-1024) can
        /// still reduce ring wraps. A single non-chunked allocation (for example shader
        /// uniform data) that does not fit is reported by the renderer instead of crashing
        /// the render thread.
        /// </para>
        /// </remarks>
        public const int DefaultUploadRingSizeInBytes = 512 * 1024 * 1024;

        /// <summary>
        /// Creates the DivisionCompute context options the engine uses. Defaults are
        /// shader model 6.0, no debug layer, a hardware adapter and a
        /// <see cref="DefaultUploadRingSizeInBytes"/> upload ring. Environment variables
        /// override them:
        /// <list type="bullet">
        /// <item><c>DIVISION_COMPUTE_DEBUG=1</c> - enable the Direct3D 12 debug layer
        /// (requires the Graphics Tools optional feature).</item>
        /// <item><c>DIVISION_COMPUTE_GPU_VALIDATION=1</c> - enable GPU-based validation
        /// (also enables the debug layer; very slow).</item>
        /// <item><c>DIVISION_COMPUTE_WARP=1</c> - use the WARP software adapter.</item>
        /// <item><c>DIVISION_COMPUTE_ALLOW_SOFTWARE_ADAPTER=1</c> - fall back to WARP
        /// when no hardware device can be created.</item>
        /// <item><c>DIVISION_COMPUTE_UPLOAD_RING_MB=&lt;1-1024&gt;</c> - upload-ring size
        /// in MiB; overrides <paramref name="defaultUploadRingSizeInBytes"/>.</item>
        /// <item><c>DIVISION_COMPUTE_SHADER_MODEL=6.0|6.5|6.8|...</c> - shader model used
        /// for every engine shader compile (default 6.0; see
        /// <see cref="ResolveShaderModel"/>).</item>
        /// </list>
        /// </summary>
        /// <param name="defaultUploadRingSizeInBytes">
        /// Ring size used when <c>DIVISION_COMPUTE_UPLOAD_RING_MB</c> is not set. The
        /// editor's DSDF preview passes a small ring because it only uploads a few small
        /// buffers; the override still applies to it.
        /// </param>
        public static DivisionComputeContextOptions CreateComputeContextOptions(
            int defaultUploadRingSizeInBytes = DefaultUploadRingSizeInBytes)
        {
            bool gpuValidation = IsEnvironmentFlagSet("DIVISION_COMPUTE_GPU_VALIDATION");
            return new DivisionComputeContextOptions
            {
                // GPU-based validation only works with the debug layer, so the validation
                // flag turns the debug layer on as well.
                EnableDebugLayer = gpuValidation || IsEnvironmentFlagSet("DIVISION_COMPUTE_DEBUG"),
                EnableGpuBasedValidation = gpuValidation,
                UseWarp = IsEnvironmentFlagSet("DIVISION_COMPUTE_WARP"),
                AllowSoftwareAdapter = IsEnvironmentFlagSet("DIVISION_COMPUTE_ALLOW_SOFTWARE_ADAPTER"),
                ShaderModel = ResolveShaderModel(),
                UploadRingSizeInBytes = ResolveUploadRingSize(defaultUploadRingSizeInBytes),
                // A frame records several upload lists plus the SDF/post dispatches. The
                // backend default pool of 8 is too small to keep two frames in flight, so
                // CreateCommandList waits for the oldest GPU submission and frame time
                // becomes a CPU/GPU ping-pong. 64 lets the renderer stay ahead; each
                // command list only needs ~20 descriptors, so 2048 is plenty per list.
                CommandListPoolSize = 64,
                DescriptorsPerCommandList = 2048,
            };
        }

        /// <summary>
        /// Shader model configured for engine shader compiles. Reads
        /// <see cref="EngineSettings.ShaderModel"/> (default 6.0, the baseline every
        /// Direct3D 12 device supports); <c>DIVISION_COMPUTE_SHADER_MODEL</c> overrides it
        /// for a single run. The renderer, shader preload/reload and the DSDF preview all
        /// resolve the model here so they compile the same cache entries.
        /// </summary>
        public static DivisionShaderModel ResolveShaderModel()
        {
            string? raw = System.Environment.GetEnvironmentVariable("DIVISION_COMPUTE_SHADER_MODEL")?.Trim();
            DivisionShaderModel? environmentModel = null;
            if (!string.IsNullOrEmpty(raw))
            {
                if (TryParseShaderModel(raw, out DivisionShaderModel parsed))
                    environmentModel = parsed;
                else
                    Debug.Warning($"Renderer: ignoring DIVISION_COMPUTE_SHADER_MODEL='{raw}' (expected 6.0-6.9); " +
                                  "using the saved setting");
            }

            DivisionShaderModel configured;
            if (environmentModel is { } requested)
            {
                configured = requested;
            }
            else
            {
                try
                {
                    configured = EngineSettings.Instance.ShaderModel;
                }
                catch
                {
                    configured = DivisionShaderModel.Model6_0;
                }
            }

            if (!Enum.IsDefined(configured)) configured = DivisionShaderModel.Model6_0;

            // A saved selection from a machine with a newer GPU must not fail every shader
            // compile on a device that reports a lower ceiling.
            if (Instance?.Context is { } context)
            {
                DivisionShaderModel highest = FromDeviceShaderModel(context.Features.HighestShaderModel);
                if (configured > highest) return highest;
            }

            return configured;
        }

        /// <summary>
        /// Parses <c>6.5</c>, <c>65</c>, <c>cs_6_5</c> and <c>6_5</c> into a shader model.
        /// </summary>
        public static bool TryParseShaderModel(string? raw, out DivisionShaderModel model)
        {
            model = DivisionShaderModel.Model6_0;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            string value = raw.Trim();
            if (value.StartsWith("cs_", StringComparison.OrdinalIgnoreCase)) value = value[3..];
            value = value.Replace(".", string.Empty, StringComparison.Ordinal)
                         .Replace("_", string.Empty, StringComparison.Ordinal);

            if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) &&
                parsed is >= 60 and <= 69 &&
                Enum.IsDefined(typeof(DivisionShaderModel), parsed))
            {
                model = (DivisionShaderModel)parsed;
                return true;
            }

            return false;
        }

        /// <summary>Display form used by the settings window, e.g. <c>cs_6_2</c>.</summary>
        public static string FormatShaderModel(DivisionShaderModel model)
        {
            int value = (int)model;
            return $"cs_{value / 10}_{value % 10}";
        }

        /// <summary>
        /// Maps the Vortice/D3D12 device feature enum (reported by
        /// <c>Features.HighestShaderModel</c>) to the compiler-side enum.
        /// </summary>
        public static DivisionShaderModel FromDeviceShaderModel(Vortice.Direct3D12.ShaderModel model) => model switch
        {
            Vortice.Direct3D12.ShaderModel.Model6_0 => DivisionShaderModel.Model6_0,
            Vortice.Direct3D12.ShaderModel.Model6_1 => DivisionShaderModel.Model6_1,
            Vortice.Direct3D12.ShaderModel.Model6_2 => DivisionShaderModel.Model6_2,
            Vortice.Direct3D12.ShaderModel.Model6_3 => DivisionShaderModel.Model6_3,
            Vortice.Direct3D12.ShaderModel.Model6_4 => DivisionShaderModel.Model6_4,
            Vortice.Direct3D12.ShaderModel.Model6_5 => DivisionShaderModel.Model6_5,
            Vortice.Direct3D12.ShaderModel.Model6_6 => DivisionShaderModel.Model6_6,
            Vortice.Direct3D12.ShaderModel.Model6_7 => DivisionShaderModel.Model6_7,
            Vortice.Direct3D12.ShaderModel.Model6_8 => DivisionShaderModel.Model6_8,
            Vortice.Direct3D12.ShaderModel.Model6_9 => DivisionShaderModel.Model6_9,
            _ => DivisionShaderModel.Model6_0,
        };

        /// <summary>
        /// Shader models the current device can compile for, ascending from 6.0. The
        /// settings window builds its dropdown from this list so an unsupported model
        /// cannot be selected. Falls back to 6.0-6.8 when no device has been created yet.
        /// </summary>
        public static IReadOnlyList<DivisionShaderModel> GetSupportedShaderModels()
        {
            DivisionShaderModel highest = Instance?.Context is { } context
                ? FromDeviceShaderModel(context.Features.HighestShaderModel)
                : DivisionShaderModel.Model6_8;
            if (highest < DivisionShaderModel.Model6_0) highest = DivisionShaderModel.Model6_0;

            List<DivisionShaderModel> models = [];
            foreach (DivisionShaderModel model in Enum.GetValues<DivisionShaderModel>())
                if (model >= DivisionShaderModel.Model6_0 && model <= highest)
                    models.Add(model);
            if (models.Count == 0) models.Add(DivisionShaderModel.Model6_0);
            return models;
        }

        /// <summary>
        /// DXC optimization level for engine compiles. Reads
        /// <see cref="EngineSettings.ShaderOptimizationLevel"/> (default O2);
        /// <c>DIVISION_SHADER_OPT_LEVEL=od|o1|o2|o3</c> overrides it for a single run.
        /// </summary>
        public static DxcOptimizationLevel ResolveOptimizationLevel()
        {
            string? raw = System.Environment.GetEnvironmentVariable("DIVISION_SHADER_OPT_LEVEL")?.Trim();
            if (!string.IsNullOrEmpty(raw))
            {
                if (TryParseOptimizationLevel(raw, out DxcOptimizationLevel parsed)) return parsed;
                Debug.Warning($"Renderer: ignoring DIVISION_SHADER_OPT_LEVEL='{raw}' " +
                              "(expected od, o1, o2 or o3); using the saved setting");
            }

            try
            {
                DxcOptimizationLevel configured = EngineSettings.Instance.ShaderOptimizationLevel;
                return Enum.IsDefined(configured) ? configured : DxcOptimizationLevel.O2;
            }
            catch
            {
                return DxcOptimizationLevel.O2;
            }
        }

        /// <summary>Parses <c>od</c>/<c>o0</c>/<c>0</c>, <c>o1</c>/<c>1</c>, <c>o2</c>/<c>2</c>, <c>o3</c>/<c>3</c>.</summary>
        public static bool TryParseOptimizationLevel(string? raw, out DxcOptimizationLevel level)
        {
            level = DxcOptimizationLevel.O2;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            switch (raw.Trim().ToLowerInvariant())
            {
                case "0":
                case "od":
                case "o0":
                case "skip":
                case "skipoptimization":
                    level = DxcOptimizationLevel.Od;
                    return true;
                case "1":
                case "o1":
                    level = DxcOptimizationLevel.O1;
                    return true;
                case "2":
                case "o2":
                    level = DxcOptimizationLevel.O2;
                    return true;
                case "3":
                case "o3":
                    level = DxcOptimizationLevel.O3;
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Maps a UI/engine optimization level to the DivisionCompute shader flags.</summary>
        public static ShaderFlags ToShaderFlags(DxcOptimizationLevel level) => level switch
        {
            DxcOptimizationLevel.Od => ShaderFlags.SkipOptimization,
            DxcOptimizationLevel.O1 => ShaderFlags.OptimizationLevel1,
            DxcOptimizationLevel.O2 => ShaderFlags.OptimizationLevel2,
            DxcOptimizationLevel.O3 => ShaderFlags.OptimizationLevel3,
            _ => ShaderFlags.OptimizationLevel2,
        };

        /// <summary>
        /// Flags for shader compiles that use the engine's selected optimization level,
        /// ignoring SDF-specific development overrides.
        /// </summary>
        public static ShaderFlags ResolveDefaultShaderFlags() => ToShaderFlags(ResolveOptimizationLevel());

        /// <summary>
        /// Flags for one shader type. SDFShader3D keeps the two development hooks:
        /// <c>DIVISION_SDF_SHADER_OD=1</c> forces <c>-Od</c> and
        /// <c>DIVISION_SDF_SHADER_OPT=1</c> forces <c>-O3</c>.
        /// </summary>
        public static ShaderFlags ResolveShaderFlags(Type shaderType)
        {
            if (shaderType == typeof(SDFShader3D))
            {
                if (IsEnvironmentFlagSet("DIVISION_SDF_SHADER_OD")) return ShaderFlags.SkipOptimization;
                if (IsEnvironmentFlagSet("DIVISION_SDF_SHADER_OPT")) return ShaderFlags.OptimizationLevel3;
            }

            return ResolveDefaultShaderFlags();
        }

        /// <summary>
        /// True for shaders whose kernel pipeline states are created lazily, only for the
        /// kernels a frame's feature gates will actually dispatch. Only the multi-kernel SDF
        /// raymarch shader opts in: its six kernels dominate cold PSO time and most scenes
        /// skip some of them, while every other shader is small and keeps the eager
        /// construction path (as do the CLI/preview callers that rely on it).
        /// </summary>
        /// <remarks>
        /// Packaged builds (CI) pin NorthRoc.DivisionCompute 1.0.0, which does not expose the
        /// lazy ensure API, so they stay on the eager path until the package is bumped.
        /// </remarks>
        private static bool UsesLazyPipelineStates(Type shaderType)
        {
#if !DIVISIONCOMPUTE_PACKAGED
            return shaderType == typeof(SDFShader3D);
#else
            _ = shaderType;
            return false;
#endif
        }

        /// <summary>Formats shader flags as the short optimization label used in the UI.</summary>
        public static string FormatOptimization(ShaderFlags flags)
        {
            if ((flags & ShaderFlags.OptimizationLevel1) != 0) return "O1";
            if ((flags & ShaderFlags.OptimizationLevel2) != 0) return "O2";
            if ((flags & ShaderFlags.OptimizationLevel3) != 0) return "O3";
            if ((flags & ShaderFlags.SkipOptimization) != 0) return "Od";
            return "O3";
        }

        /// <summary>
        /// Shader model the live renderer compiles with: the current context's model when
        /// one exists, otherwise the configured default. Background preload and reload use
        /// this so the cache entries they warm match what the renderer compiles.
        /// </summary>
        public static DivisionShaderModel EngineShaderModel =>
            Instance?.Context?.Options.ShaderModel ?? ResolveShaderModel();

        private static bool IsEnvironmentFlagSet(string name)
        {
            string? value = System.Environment.GetEnvironmentVariable(name)?.Trim();
            return string.Equals(value, "1", StringComparison.Ordinal) ||
                   string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        }

        private static int ResolveSimulatedDeviceLossFrame()
        {
            string? raw = System.Environment.GetEnvironmentVariable("DIVISION_SIMULATE_DEVICE_LOSS")?.Trim();
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int frames) && frames > 0
                ? frames
                : 0;
        }

        private static int ResolveUploadRingSize(int defaultSizeInBytes)
        {
            string? raw = System.Environment.GetEnvironmentVariable("DIVISION_COMPUTE_UPLOAD_RING_MB")?.Trim();
            if (string.IsNullOrEmpty(raw)) return defaultSizeInBytes;

            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int megabytes) &&
                megabytes is >= 1 and <= 1024)
                return megabytes * 1024 * 1024;

            Debug.Warning($"Renderer: ignoring DIVISION_COMPUTE_UPLOAD_RING_MB='{raw}' (expected a whole number " +
                          $"from 1 to 1024); using {defaultSizeInBytes / (1024 * 1024)} MiB");
            return defaultSizeInBytes;
        }

        /// <summary>
        /// True when the on-disk D3D12 shader cache contains no <c>.dxil</c> entry, so the
        /// first frame has to compile shaders. The CLI uses the same check so both
        /// cold-cache warnings agree.
        /// </summary>
        public static bool IsShaderCacheCold()
        {
            string directory = DivisionShaderCompiler.CacheDirectory ?? DivisionShaderCompiler.DefaultCacheDirectory;
            try
            {
                if (!Directory.Exists(directory)) return true;

                return !Directory.EnumerateFiles(directory, "*.dxil").Any();
            }
            catch
            {
                // A cache directory that cannot be read is reported as cold; the compile
                // itself will surface the real error.
                return true;
            }
        }

        /// <summary>
        /// Creates the DivisionCompute device on first use and subscribes
        /// <see cref="DivisionComputeContext.DeviceLost"/> exactly once per context.
        /// Recovery recreates the context through here, so a second device loss after
        /// recovery is observed as well.
        /// </summary>
        private DivisionComputeContext EnsureContext()
        {
            if (Context is null)
            {
                DivisionComputeContextOptions options = CreateComputeContextOptions();
                DivisionComputeContext context = new(options);

                // A saved shader model can be higher than what this machine supports. The
                // context itself can be created, but every shader compile would target an
                // unsupported profile; fall back to the device's ceiling once, with a log.
                DivisionShaderModel highest = FromDeviceShaderModel(context.Features.HighestShaderModel);
                if (options.ShaderModel > highest)
                {
                    if (highest < DivisionShaderModel.Model6_0) highest = DivisionShaderModel.Model6_0;
                    Debug.Warning($"Renderer: configured shader model {options.ShaderModel} exceeds the device " +
                                  $"maximum {highest}; using {highest}");
                    context.Dispose();
                    options.ShaderModel = highest;
                    context = new DivisionComputeContext(options);
                }

                context.DeviceLost += Device_DeviceLost;
                Context = context;
                Debug.Info($"Renderer: Using DivisionCompute D3D12 device ({context.Features.AdapterName}, " +
                           $"shader model {options.ShaderModel}, upload ring {options.UploadRingSizeInBytes / (1024 * 1024)} MiB" +
                           $"{(options.EnableDebugLayer ? ", debug layer on" : string.Empty)})");
            }

            return Context;
        }

        /// <summary>
        /// Warns once at startup when the on-disk D3D12 shader cache has no <c>.dxil</c>
        /// bytecode: the first frame then has to compile the raymarch shader, which takes
        /// minutes and looks like a hang.
        /// </summary>
        private static void WarnIfShaderCacheCold()
        {
            try
            {
                if (System.Environment.GetEnvironmentVariable("DIVISION_DISABLE_SHADER_CACHE") is "1" or "true" ||
                    DivisionShaderCompiler.CacheDirectory is null)
                {
                    Debug.Warning("Renderer: shader cache disabled - the first frame compiles every shader " +
                                  "and can take several minutes");
                    return;
                }

                if (IsShaderCacheCold())
                {
                    Debug.Warning("Renderer: shader cache is empty - the raymarch shader compiles in the " +
                                  "background on first use; the editor stays responsive. The selected " +
                                  "DXC optimization level is used and cached afterwards.");
                }
            }
            catch
            {
                // Diagnostics must never prevent startup.
            }
        }

        /// <summary>
        /// Makes sure the large SDF raymarch shader is available before a frame takes
        /// <see cref="SyncLock"/>. The translation, DXC work and D3D12 shader creation run on
        /// a worker thread; eager shaders also create their pipeline states there, while the
        /// lazy SDF shader prepares only the kernels a frame will dispatch later (see
        /// <see cref="EnsurePipelineStatesReady"/>). In the editor (and the windowed player)
        /// the frame is skipped while they run so the UI thread never waits minutes on a
        /// compile or on the driver's pipeline-state creation. Headless/offscreen callers wait
        /// for the result because they need a complete frame.
        /// </summary>
        /// <returns>True when the shader object is compiled and installed.</returns>
        private bool EnsureShaderReady(Type shaderType, ShaderFlags flags)
        {
            ShaderBuild build;
            lock (SyncLock)
            {
                if (shaders.ContainsKey(shaderType))
                {
                    return true;
                }

                if (failedShaderCompiles.Contains(shaderType)) return false;

                if (!pendingShaderCompiles.TryGetValue(shaderType, out ShaderBuild? existing))
                {
                    DivisionComputeContext context = Context
                        ?? throw new InvalidOperationException("No compute context is available to build shaders.");
                    existing = new ShaderBuild
                    {
                        ShaderType = shaderType,
                        Context = context,
                        StartedTicks = Stopwatch.GetTimestamp(),
                        Flags = flags,
                    };
                    existing.Task = Task.Run(() => BuildShaderOnWorker(existing));
                    pendingShaderCompiles[shaderType] = existing;
                    Debug.Info($"Renderer: compiling '{shaderType.Name}' in the background " +
                               $"({FormatOptimization(flags)})");
                }
                build = existing;
            }

            Task<DivisionShader?> task = build.Task;
            if (!task.IsCompleted)
            {
                // Keep the editor's UI thread responsive: skip this frame and present the
                // previous one. Only headless/offscreen renders can afford to wait.
                if (!offscreenRendering) return false;
                task.Wait();
            }

            bool ready = false;
            bool failed = false;
            lock (SyncLock)
            {
                // A reload or device recovery may have detached this build while the worker
                // was compiling or creating pipeline states. Its shader is disposed by the
                // detach path and must never be installed into another context.
                bool tracked = pendingShaderCompiles.TryGetValue(shaderType, out ShaderBuild? current) &&
                               ReferenceEquals(current, build) &&
                               !build.Detached &&
                               ReferenceEquals(build.Context, Context);
                if (tracked)
                    pendingShaderCompiles.Remove(shaderType);

                DivisionShader? shader = task.Status == TaskStatus.RanToCompletion ? task.Result : null;
                if (tracked)
                {
                    if (shader is null)
                    {
                        failed = true;
                        failedShaderCompiles.Add(shaderType);
                    }
                    else if (shaders.ContainsKey(shaderType))
                    {
                        // A reload installed a fresh shader while the worker ran; keep it
                        // and drop the build's copy.
                        DisposeBuildResult(build, shader);
                        ready = true;
                    }
                    else
                    {
                        shaders[shaderType] = shader;
                        ready = true;
                    }
                }
            }

            if (!ready)
            {
                if (failed)
                    Debug.Error($"Renderer: '{shaderType.Name}' failed to compile; frames that need it are skipped");
                return false;
            }

            // Elapsed includes the DXC work and D3D12 shader creation. Eager shaders also
            // create their pipeline states on the worker before install; the lazy SDF shader
            // prepares those later, per frame, in EnsurePipelineStatesReady.
            double elapsedMs = (Stopwatch.GetTimestamp() - build.StartedTicks) * 1000.0 / Stopwatch.Frequency;
            string lazyNote = UsesLazyPipelineStates(shaderType)
                ? "; pipeline states deferred until first dispatch"
                : string.Empty;
            Debug.Info($"Renderer: '{shaderType.Name}' ready in {elapsedMs:F0} ms " +
                       $"(background compile, {FormatOptimization(build.Flags)}{lazyNote})");

            return true;
        }

        /// <summary>
        /// Translates, compiles and creates a shader on a worker thread. D3D12 pipeline-state
        /// creation for eager shaders is thread-safe and for the large SDF shader can take
        /// minutes in the driver, so it runs here too instead of on the render thread (or
        /// while holding <see cref="SyncLock"/>). The lazy SDF shader instead creates only
        /// its shader object here; its pipeline states are prepared later by
        /// <see cref="EnsurePipelineStatesReady"/> once a frame's gates are known. Returns
        /// null on any failure.
        /// </summary>
        private DivisionShader? BuildShaderOnWorker(ShaderBuild build)
        {
            try
            {
                // Subscribe before the first compile: the editor task list is fed from the
                // compiler log, and the first-frame compile is the multi-minute one.
                ShaderCompileMonitor.EnsureSubscribed();

                // A shader-model/cache change, reload or device rebuild detaches in-flight builds.
                // A build that has not entered DXC yet must not start now (the replacement worker
                // compiles the new model/flags); one already inside DXC finishes and is discarded
                // by the detach path.
                if (build.Detached) return null;

                long compileStart = Stopwatch.GetTimestamp();
                HLSLCompilationResult? compilation = CompileHlslOnWorker(
                    build.Context, build.ShaderType, build.Flags);
                if (compilation is null) return null;
                if (build.Detached) return null;
                long compileMs = (long)((Stopwatch.GetTimestamp() - compileStart) * 1000.0 / Stopwatch.Frequency);
                string nextPhase = UsesLazyPipelineStates(build.ShaderType)
                    ? "creating shader object (lazy pipeline states)"
                    : "creating pipeline states";
                Debug.Info($"Renderer: '{build.ShaderType.Name}' compile phase finished in {compileMs:N0} ms " +
                           $"({compilation.KernelNames.Count} kernel(s), {FormatOptimization(build.Flags)}, " +
                           $"{FormatShaderModel(build.Context.Options.ShaderModel)}); {nextPhase}");
                return CreateShaderOnWorker(build, compilation);
            }
            catch (Exception ex)
            {
                Debug.Error($"Renderer: failed to create '{build.ShaderType.Name}' on the worker", ex);
                return null;
            }
        }

        /// <summary>
        /// Translates and runs DXC for a shader on a worker thread. Only CPU work happens
        /// here; <see cref="CreateShaderOnWorker"/> creates the D3D12 shader afterwards.
        /// </summary>
        private HLSLCompilationResult? CompileHlslOnWorker(DivisionComputeContext context, Type shaderType,
            ShaderFlags flags)
        {
            try
            {
                // Development hook: render with a dumped HLSL file instead of the C#
                // translation. This is how a shader refactor is A/B'd against the exact
                // previous HLSL (the CLI's --hlsl dump is the input) without reverting source.
                HLSLCompilationResult? overrideCompilation = TryCompileHlslOverride(context, shaderType, flags);
                if (overrideCompilation is not null) return overrideCompilation;

                DivisionShaderCompiler compiler = new();
                HLSLTranslationResult translation = compiler.TranslateShader(shaderType);
                if (!translation.IsSuccess)
                {
                    Debug.Error($"Renderer: '{shaderType.Name}' translation failed: {translation.ErrorMessage}");
                    return null;
                }

                HLSLCompilationResult compilation = DivisionShaderCompiler.CompileHLSL(
                    translation, flags, context.Options.ShaderModel);
                if (!compilation.IsSuccess)
                    Debug.Error($"Renderer: '{shaderType.Name}' compilation failed: {compilation.DebugMessage}");
                return compilation;
            }
            catch (Exception ex)
            {
                Debug.Error($"Renderer: '{shaderType.Name}' compilation threw", ex);
                return null;
            }
        }

        /// <summary>
        /// Creates the D3D12 shader for a completed compile on a worker thread. Eager shaders
        /// create their pipeline states here; the lazy SDF shader only creates its shader
        /// object (its pipeline states are prepared once a frame's gates are known; see
        /// <see cref="EnsurePipelineStatesReady"/>). Creation is skipped if the build was
        /// detached first, so teardown never starts a shader or pipeline-state build on a
        /// context it is about to dispose.
        /// </summary>
        private DivisionShader? CreateShaderOnWorker(ShaderBuild build, HLSLCompilationResult compilation)
        {
            lock (SyncLock)
            {
                if (build.Detached) return null;
                build.PipelineStateStarted = true;
            }

#if !DIVISIONCOMPUTE_PACKAGED
            if (UsesLazyPipelineStates(build.ShaderType))
                return CreateLazyShaderOnWorker(build, compilation);
#endif

            using (ShaderCompileMonitor.BeginPipelineState(
                       build.ShaderType.Name, build.Flags.ToString(), compilation.KernelNames.Count))
            {
                long psoStart = Stopwatch.GetTimestamp();
                DivisionShader shader = build.Context.CreateShader(compilation, build.ShaderType);
                long psoMs = (long)((Stopwatch.GetTimestamp() - psoStart) * 1000.0 / Stopwatch.Frequency);
                int kernels = compilation.KernelNames.Count;
                int cold = shader.ColdPipelineStateCount;
                string mode = shader.PipelineStatesCreatedInParallel
                    ? $"parallel, budget {shader.PipelineStateMemoryBudgetMb:N0} MB, {shader.PipelineStateWorkers} worker(s)"
                    : "serial";
                Debug.Info($"Renderer: '{build.ShaderType.Name}' pipeline states created in {psoMs:N0} ms " +
                           $"({kernels} kernel(s); {cold} cold/JIT, {kernels - cold} warm/cache hit, " +
                           $"{mode})");
                return shader;
            }
        }

#if !DIVISIONCOMPUTE_PACKAGED
        /// <summary>
        /// Creates the D3D12 shader object for a lazy shader on a worker thread. The
        /// constructor creates no pipeline states; the first frame that knows its gates calls
        /// <see cref="EnsurePipelineStatesReady"/> to create exactly the kernels it dispatches.
        /// </summary>
        private DivisionShader CreateLazyShaderOnWorker(ShaderBuild build, HLSLCompilationResult compilation)
        {
            long createStart = Stopwatch.GetTimestamp();
            DivisionShader shader = build.Context.CreateShader(compilation, build.ShaderType,
                lazyPipelineStates: true);
            long createMs = (long)((Stopwatch.GetTimestamp() - createStart) * 1000.0 / Stopwatch.Frequency);
            Debug.Info($"Renderer: '{build.ShaderType.Name}' shader object created in {createMs:N0} ms " +
                       $"(lazy pipeline states; {shader.PreparedPipelineStateCount}/{shader.KernelCount} prepared, " +
                       $"{shader.RemainingPipelineStateCount} deferred until a frame dispatches them)");
            return shader;
        }

        /// <summary>
        /// Kernel entry points the SDF pass dispatches for the given frame gates. Mirrors the
        /// dispatch block in <see cref="RenderFrame"/> (including its older-HLSL-override
        /// FindKernel &lt; 0 guards) so the frame prepares exactly the pipeline states it will
        /// use.
        /// </summary>
        private static int[] BuildSdfRequiredKernelIndices(DivisionShader shader, bool ctssEnabled,
            bool runReflection, bool runRefraction, bool debugKernelNeeded, bool oceanContact,
            bool oceanCoast)
        {
            List<int> kernels = [];

            void Add(string name)
            {
                int index = shader.FindKernel(name);
                if (index >= 0 && !kernels.Contains(index)) kernels.Add(index);
            }

            if (ctssEnabled) Add("ExecuteEdge");
            Add("Execute");
            if (ctssEnabled && CtssSerEnabled) Add("ExecuteSer");
            if (runReflection) Add("ExecuteReflection");
            if (runRefraction) Add("ExecuteRefraction");
            if (debugKernelNeeded) Add("ExecuteDebug");
            // Contact foam reuses the SDF evaluator inside SDFShader3D; prepare that kernel in
            // the same batch as the primary roots so the first ocean frame does not stall on a
            // lazy compile after the heavy primary kernels have already finished.
            if (oceanContact) Add("ExecuteOceanProximity");
            // The SDF coastline wave field shares the same evaluator and is dispatched before
            // the ocean pass; prepare it with the primary roots so the first ocean frame does
            // not stall on a lazy compile.
            if (oceanCoast) Add("ExecuteOceanCoastProximity");
            return [.. kernels];
        }

        /// <summary>
        /// Makes sure every kernel this frame will dispatch has a pipeline state. Missing
        /// states are created on a worker through the DivisionShader memory-budgeted parallel
        /// scheduler, so the cold driver JIT still overlaps the same kernels while the render
        /// thread stays off it. Returns false when the frame must be skipped: the editor keeps
        /// showing the previous frame until the batch finishes, while offscreen/headless
        /// callers wait. Late-enabled features (debug view, CTSS, a reflection object added
        /// after startup) take this path on the first frame that needs them; a dispatch that
        /// still races the gates falls back to a single-kernel synchronous ensure inside
        /// <see cref="DivisionShader"/>.
        /// </summary>
        private bool EnsurePipelineStatesReady(Type shaderType, DivisionShader shader,
            IReadOnlyList<int> requiredKernelIndices)
        {
            if (requiredKernelIndices.Count == 0) return true;
            if (shader.ArePipelineStatesPrepared(requiredKernelIndices)) return true;

            PipelineStatePrepare prepare;
            lock (SyncLock)
            {
                if (failedShaderCompiles.Contains(shaderType)) return false;

                if (pendingPipelineStatePrepares.TryGetValue(shaderType, out PipelineStatePrepare? existing))
                {
                    if (existing.Detached || !ReferenceEquals(existing.Shader, shader))
                        return false; // A reload/teardown moved on; the next frame rebuilds it.
                    prepare = existing;
                }
                else
                {
                    int[] missing = shader.GetMissingPipelineStateIndices(requiredKernelIndices);
                    if (missing.Length == 0) return true;

                    prepare = new PipelineStatePrepare
                    {
                        ShaderType = shaderType,
                        Shader = shader,
                        KernelIndices = missing,
                        Flags = ResolveShaderFlags(shaderType).ToString(),
                        StartedTicks = Stopwatch.GetTimestamp(),
                        ColdBefore = shader.ColdPipelineStateCount,
                    };
                    PipelineStatePrepare captured = prepare;
                    prepare.Task = Task.Run(() => RunPipelineStatePrepare(captured));
                    pendingPipelineStatePrepares[shaderType] = prepare;
                    Debug.Info($"Renderer: '{shaderType.Name}' preparing {missing.Length} pipeline state(s) in the background " +
                               $"({string.Join(", ", missing.Select(index => shader.KernelNames[index]))}); " +
                               $"{shader.PreparedPipelineStateCount}/{shader.KernelCount} prepared, " +
                               $"{shader.RemainingPipelineStateCount} lazy remaining");
                }
            }

            Task task = prepare.Task;
            if (!task.IsCompleted)
            {
                // The editor skips this frame instead of blocking on the driver's JIT; the
                // next frame re-enters here and consumes the finished batch. Offscreen
                // callers need a complete frame and wait for it.
                if (!offscreenRendering) return false;
                try
                {
                    task.Wait();
                }
                catch
                {
                    // Reported through the failed/completed path below.
                }
            }

            bool current;
            lock (SyncLock)
            {
                current = pendingPipelineStatePrepares.TryGetValue(shaderType, out PipelineStatePrepare? latest) &&
                          ReferenceEquals(latest, prepare) && !prepare.Detached;
                if (current)
                {
                    pendingPipelineStatePrepares.Remove(shaderType);
                    if (task.Status != TaskStatus.RanToCompletion)
                        failedShaderCompiles.Add(shaderType);
                }
            }

            if (!current)
                return false; // Reloaded or torn down while the batch ran; skip this frame.

            if (task.Status != TaskStatus.RanToCompletion)
            {
                Exception error = task.Exception?.GetBaseException()
                    ?? new InvalidOperationException("Pipeline-state preparation failed without an exception.");
                Debug.Error($"Renderer: '{shaderType.Name}' failed to prepare {prepare.KernelIndices.Length} pipeline state(s); " +
                            $"frames that need them are skipped", error);
                return false;
            }

            double elapsedMs = (Stopwatch.GetTimestamp() - prepare.StartedTicks) * 1000.0 / Stopwatch.Frequency;
            int batchCold = shader.ColdPipelineStateCount - prepare.ColdBefore;
            int batchWarm = prepare.KernelIndices.Length - batchCold;
            string mode = shader.LastPipelineStateBatchParallel
                ? $"parallel, budget {shader.PipelineStateMemoryBudgetMb:N0} MB, {shader.PipelineStateWorkers} worker(s)"
                : "serial";
            Debug.Info($"Renderer: '{shaderType.Name}' pipeline states created in {elapsedMs:N0} ms " +
                       $"({prepare.KernelIndices.Length} kernel(s); {batchCold} cold/JIT, {batchWarm} warm/cache hit, " +
                       $"{mode}; {shader.PreparedPipelineStateCount}/{shader.KernelCount} prepared, " +
                       $"{shader.RemainingPipelineStateCount} lazy remaining)");
            return shader.ArePipelineStatesPrepared(requiredKernelIndices);
        }

        /// <summary>Runs one lazy pipeline-state batch on a worker thread.</summary>
        private void RunPipelineStatePrepare(PipelineStatePrepare prepare)
        {
            using (ShaderCompileMonitor.BeginPipelineState(
                       prepare.ShaderType.Name, prepare.Flags, prepare.KernelIndices.Length))
            {
                prepare.Shader.EnsurePipelineStates(prepare.KernelIndices);
            }
        }
#endif

        /// <summary>
        /// Compiles a shader from an HLSL file instead of translating its source.
        /// </summary>
        /// <remarks>
        /// Set <c>DIVISION_SHADER_HLSL_OVERRIDE</c> to <c>ShaderTypeName=path</c>
        /// (semicolon-separated for several shaders) to render with a previously dumped
        /// shader. The file must declare the same kernels and resources; the CLI's
        /// <c>compute compile --hlsl &lt;dir&gt;</c> writes compatible files. Used to diff a
        /// shader refactor against the exact HLSL it replaced.
        /// </remarks>
        private HLSLCompilationResult? TryCompileHlslOverride(DivisionComputeContext context, Type shaderType,
            ShaderFlags flags)
        {
            string? specification = System.Environment.GetEnvironmentVariable("DIVISION_SHADER_HLSL_OVERRIDE");
            if (string.IsNullOrWhiteSpace(specification)) return null;

            foreach (string entry in specification.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                int separator = entry.IndexOf('=');
                if (separator <= 0) continue;

                string name = entry[..separator].Trim();
                if (!string.Equals(name, shaderType.Name, StringComparison.Ordinal)) continue;

                string path = entry[(separator + 1)..].Trim();
                try
                {
                    string hlsl = File.ReadAllText(path);

                    // Kernel names are the entry points the dumped file declares.
                    List<string> kernels = [];
                    foreach (string line in hlsl.Split('\n'))
                    {
                        string trimmed = line.Trim();
                        if (!trimmed.StartsWith("void ", StringComparison.Ordinal)) continue;
                        int end = trimmed.IndexOf("(uint3 id", StringComparison.Ordinal);
                        if (end <= 5) continue;
                        string kernel = trimmed[5..end].Trim();
                        if (kernel.Length > 0) kernels.Add(kernel);
                    }

                    if (kernels.Count == 0)
                    {
                        Debug.Error($"Renderer: '{path}' declares no kernels for the HLSL override of '{shaderType.Name}'");
                        return null;
                    }

                    Debug.Warning($"Renderer: DIVISION_SHADER_HLSL_OVERRIDE active for '{shaderType.Name}' - " +
                                  $"compiling {path} (kernels: {string.Join(", ", kernels)})");
                    HLSLTranslationResult translation = HLSLTranslationResult.Success(hlsl, kernels, shaderType.Name);
                    return DivisionShaderCompiler.CompileHLSL(
                        translation, flags, context.Options.ShaderModel);
                }
                catch (Exception ex)
                {
                    Debug.Error($"Renderer: failed to compile the HLSL override '{path}' for '{shaderType.Name}'", ex);
                    return null;
                }
            }

            return null;
        }

        /// <summary>
        /// Returns the compiled kernel for a shader type, compiling it on first use.
        /// </summary>
        private DivisionShader GetShader(Type shaderType)
        {
            if (shaders.TryGetValue(shaderType, out DivisionShader? shader))
                return shader;

            // Compilation happens inside the first frame, so show something in the window while
            // the (potentially multi-minute) cold-cache compile runs, and log how long it took.
            bool announce = !announcedShaderCompile;
            string previousTitle = string.Empty;
            if (announce)
            {
                announcedShaderCompile = true;
                previousTitle = RendererWindow?.Title ?? string.Empty;
                RendererWindow?.Title = "Division Engine - compiling shaders";
            }

            Debug.Info($"Renderer: compiling '{shaderType.Name}'");
            Stopwatch compileTimer = Stopwatch.StartNew();

            try
            {
                shader = CompileShaderWithFlags(shaderType);
            }
            finally
            {
                compileTimer.Stop();
                if (announce && RendererWindow != null)
                    RendererWindow.Title = previousTitle;
            }

            Debug.Info($"Renderer: '{shaderType.Name}' ready in {compileTimer.ElapsedMilliseconds} ms" +
                       (compileTimer.ElapsedMilliseconds > 5000 ? " (compiled, not a cache hit)" : string.Empty));
            shaders[shaderType] = shader;
            return shader;
        }

        /// <summary>
        /// Returns an already-installed shader without compiling one, or null when a reload or
        /// teardown removed it between the readiness check and the frame's dispatch block.
        /// </summary>
        private DivisionShader? GetCachedShader(Type shaderType)
        {
            lock (SyncLock)
                return shaders.GetValueOrDefault(shaderType);
        }

        /// <summary>
        /// Compiles a shader with the selected DXC optimization level (plus the SDF
        /// development overrides). Used by the synchronous <see cref="GetShader"/> path.
        /// </summary>
        private DivisionShader CompileShaderWithFlags(Type shaderType)
        {
            ShaderFlags flags = ResolveShaderFlags(shaderType);
            HLSLTranslationResult translation = Context!.Compiler.TranslateShader(shaderType);
            if (!translation.IsSuccess)
                throw new InvalidOperationException(translation.ErrorMessage);

            HLSLCompilationResult compilation = DivisionShaderCompiler.CompileHLSL(
                translation, flags, Context.Options.ShaderModel);
            if (!compilation.IsSuccess)
                throw new InvalidOperationException(compilation.DebugMessage);

#if !DIVISIONCOMPUTE_PACKAGED
            if (UsesLazyPipelineStates(shaderType))
                return Context.CreateShader(compilation, shaderType, lazyPipelineStates: true);
#endif

            using (ShaderCompileMonitor.BeginPipelineState(shaderType.Name, flags.ToString(), compilation.KernelNames.Count))
                return Context.CreateShader(compilation, shaderType);
        }

        /// <summary>
        /// Drops every compiled shader so the next frame picks up freshly compiled
        /// bytecode. Call after recompiling shaders (the bytecode cache already holds
        /// the new entries). The pipeline cache, the post-process stage's private shader
        /// cache and the static terrain bake/stream shaders are all invalidated; render
        /// targets and TAA history are kept.
        /// </summary>
        public void ReloadShaders()
        {
            int dropped;
            lock (SyncLock)
            {
                dropped = shaders.Count;

#if !DIVISIONCOMPUTE_PACKAGED
                // A lazy pipeline-state batch may still be running for the SDF shader. Detach
                // it: its shader is removed from the cache and disposed by the cleanup
                // continuation once the worker's driver call returns (the context stays alive
                // across a reload, so the batch can finish safely).
                retiredPipelineStatePrepares.AddRange(DetachPendingPipelineStatePreparesLocked());
#endif

                foreach (DivisionShader shader in shaders.Values)
                    SafeDispose(shader, $"shader {shader.ShaderName}");
                shaders.Clear();

                // The post-processing stage owns a separate shader cache and runs on the
                // render thread (outside SyncLock while it dispatches), so do not dispose
                // its shaders here: mark the cache stale and let the render thread clear it
                // immediately before the next post-process invocation. Targets and TAA
                // history survive the reload.
                divisionPostShadersStale = true;

                // Terrain keeps its bake/chunk-stream shaders in static fields outside this
                // pipeline. Release them (and any in-flight GPU stream readback, which is
                // re-launched next frame) while the compute context is still alive. Take the
                // terrain state lock so an in-progress terrain render cannot race disposal.
                try
                {
                    TerrainSystem.ReleaseGpuShaders();
                }
                catch (Exception ex)
                {
                    Debug.Warning("Render pipeline: failed to release the static terrain shaders for reload", ex);
                }

                // The post-processing shader may have been the one that failed before.
                divisionPostUnavailable = false;

                // Large-shader state: running worker builds are detached and their results
                // ignored (a shader already built is disposed, one still creating pipeline
                // states finishes on its own); the next frame recompiles the SDF shader at
                // the selected optimization level. A detached build that is in CreateShader
                // is allowed to finish because the context stays alive across a reload.
                _ = DetachInFlightBuildsLocked();
                failedShaderCompiles.Clear();
            }

            Debug.Info($"Render pipeline: dropped {dropped} compiled shader(s) for reload");
        }

        /// <summary>
        /// Renders an exact number of frames at a fixed time step and leaves the
        /// colour buffer in <see cref="Pixels"/>.
        /// </summary>
        /// <remarks>
        /// Combined with <see cref="DeterministicCapture"/> and a seeded RNG this
        /// produces identical output on every run, which is what the golden-image
        /// gate compares against. Unlike <see cref="RenderSingleFrame"/> the frame
        /// count is not a warm-up heuristic: frame <c>i</c> always sees the same
        /// accumulated time, so the render is pinned to a known point in the
        /// animation.
        /// </remarks>
        /// <param name="width">Render width in pixels</param>
        /// <param name="height">Render height in pixels</param>
        /// <param name="frameCount">Number of frames to advance the pipeline by</param>
        /// <param name="fixedDelta">Fixed time step, in seconds, used for every frame</param>
        /// <param name="turnPerFrameDegrees">Optional rotation test hook: yaw the active camera about world +Y by this many degrees before every frame (0 = off).</param>
        /// <param name="frameRendered">Optional rotation test hook: called after every frame with its 1-based frame number and the current colour buffer.</param>
        /// <param name="movePerFrame">Optional translation test hook: world-space metres moved before every moving frame (existing x,y,z form; null/zero = off).</param>
        /// <param name="moveForwardPerFrame">Optional walk test hook: metres moved along the active camera's current Forward before every moving frame (0 = off).</param>
        /// <param name="moveFromFrame">1-based frame number of the first move: earlier frames are static; the move is applied before rendering frame N when N >= moveFromFrame (default 1 = move every frame).</param>
        public float4[]? RenderFixedFrames(int width, int height, int frameCount, double fixedDelta,
            float turnPerFrameDegrees = 0f, Action<int, float4[]>? frameRendered = null,
            float3? movePerFrame = null, float moveForwardPerFrame = 0f, int moveFromFrame = 1)
        {
            EnsureContext();
            if (boundWorld == null) BindCurrentWorld();
            if (boundWorld == null) throw new InvalidOperationException("No world is bound.");
            if (frameCount < 1) throw new ArgumentOutOfRangeException(nameof(frameCount), "At least one frame must be rendered.");
            if (width < 1 || height < 1) throw new ArgumentOutOfRangeException(nameof(width), "The render resolution must be positive.");
            if (moveFromFrame < 1) throw new ArgumentOutOfRangeException(nameof(moveFromFrame), "moveFromFrame is a 1-based frame number and must be at least 1.");

            // Offscreen callers need a complete frame: wait for the large shader instead
            // of skipping frames the way the editor's embedded loop does. Deterministic /
            // offscreen captures always use the synchronous colour readback.
            bool wasOffscreen = offscreenRendering;
            bool wasAsyncReadback = asyncColorReadback;
            offscreenRendering = true;
            asyncColorReadback = false;
            try
            {
                for (int i = 0; i < frameCount; i++)
                {
                    int frameNumber = i + 1;
                    if (turnPerFrameDegrees != 0f) TurnActiveCamera(turnPerFrameDegrees);
                    if (frameNumber >= moveFromFrame)
                    {
                        if (movePerFrame is float3 move && (move.x != 0f || move.y != 0f || move.z != 0f))
                            MoveActiveCameraBy(move);
                        if (moveForwardPerFrame != 0f) MoveActiveCameraForward(moveForwardPerFrame);
                    }
                    RenderFrame(fixedDelta, width, height, presentToGL: false);
                    frameRendered?.Invoke(frameNumber, Pixels ?? []);
                }
                return Pixels;
            }
            finally
            {
                offscreenRendering = wasOffscreen;
                asyncColorReadback = wasAsyncReadback;
            }
        }

        /// <summary>
        /// Yaws the active camera about the world +Y up axis by <paramref name="degrees"/>.
        /// The turn is left-multiplied onto the existing rotation (q' = Ry * q), the same
        /// convention as PlayerSystem mouse look: pitch is preserved, the horizon stays level
        /// and positive degrees follow the --look yaw sign (a camera facing -Z turns left).
        /// Test hook for the CLI rotation ghosting capture only.
        /// </summary>
        private void TurnActiveCamera(float degrees)
        {
            if (boundWorld == null) return;
            float4 yaw = DivisionEngine.MathUtilities.Quaternion.CreateFromAxisAngle(
                new float3(0f, 1f, 0f), degrees * DivisionEngine.MathUtilities.Math.Deg2Rad);
            foreach ((uint id, Transform transform) in boundWorld.QueryData<Transform>())
            {
                if (!boundWorld.HasComponent<Camera>(id)) continue;
                Camera? camera = boundWorld.GetComponent<Camera>(id);
                if (camera is not { isActive: true }) continue;
                transform.rotation = DivisionEngine.MathUtilities.Quaternion.Normalize(
                    DivisionEngine.MathUtilities.Quaternion.Multiply(yaw, transform.rotation));
                return;
            }
        }

        /// <summary>
        /// Renders one frame offscreen and leaves the colour buffer in <see cref="Pixels"/>.
        /// Used by the Division CLI screenshot command.
        /// </summary>
        public float4[]? RenderSingleFrame(int width, int height)
        {
            EnsureContext();
            if (boundWorld == null) BindCurrentWorld();
            if (boundWorld == null) throw new InvalidOperationException("No world is bound.");

            // Render a couple of frames so lazily created buffers are warm.
            bool wasOffscreen = offscreenRendering;
            bool wasAsyncReadback = asyncColorReadback;
            offscreenRendering = true;
            asyncColorReadback = false;
            try
            {
                RenderFrame(1.0 / 60.0, width, height, presentToGL: false);
                RenderFrame(1.0 / 60.0, width, height, presentToGL: false);
                return Pixels;
            }
            finally
            {
                offscreenRendering = wasOffscreen;
                asyncColorReadback = wasAsyncReadback;
            }
        }

        #region benchmark

        /// <summary>
        /// CPU readback timing split captured by <see cref="Benchmark"/>.
        /// </summary>
        public sealed class ReadbackTimingStats
        {
            /// <summary>Effective colour readback mode: "async" or "sync".</summary>
            public string Mode { get; init; } = "sync";
            /// <summary>True when DIVISION_BENCH_NO_READBACK skipped the colour readback.</summary>
            public bool NoReadback { get; init; }
            /// <summary>Number of measured frames that contributed a readback consumption sample.</summary>
            public int Frames { get; init; }
            /// <summary>True when the async wait / copy-out / record split is available.</summary>
            public bool SplitAvailable { get; init; }
            /// <summary>CPU ms blocked waiting for the frame N-1 copy fence (async only).</summary>
            public double WaitAvgMs { get; init; }
            /// <summary>P95 of <see cref="WaitAvgMs"/> samples.</summary>
            public double WaitP95Ms { get; init; }
            /// <summary>CPU ms spent mapping + row-copying the staging buffer (async only).</summary>
            public double CopyOutAvgMs { get; init; }
            /// <summary>P95 of <see cref="CopyOutAvgMs"/> samples.</summary>
            public double CopyOutP95Ms { get; init; }
            /// <summary>CPU ms spent recording + submitting the frame N copy (async only).</summary>
            public double RecordAvgMs { get; init; }
            /// <summary>P95 of <see cref="RecordAvgMs"/> samples.</summary>
            public double RecordP95Ms { get; init; }
            /// <summary>CPU ms consuming a readback: wait + map/copy-out (sync: whole GetData).</summary>
            public double ConsumeTotalAvgMs { get; init; }
            /// <summary>P95 of <see cref="ConsumeTotalAvgMs"/> samples.</summary>
            public double ConsumeTotalP95Ms { get; init; }
        }

        /// <summary>
        /// Result of an offscreen render benchmark.
        /// </summary>
        public sealed class BenchmarkResult(int width, int height, int frames, double averageMs, double medianMs, double p95Ms,
            ReadbackTimingStats? readbackTiming = null, double[]? frameTimesMs = null)
        {
            /// <summary>Render width in pixels.</summary>
            public int Width { get; } = width;
            /// <summary>Render height in pixels.</summary>
            public int Height { get; } = height;
            /// <summary>Number of measured frames.</summary>
            public int Frames { get; } = frames;
            /// <summary>Mean frame time in milliseconds.</summary>
            public double AverageMs { get; } = averageMs;
            /// <summary>Median frame time in milliseconds.</summary>
            public double MedianMs { get; } = medianMs;
            /// <summary>95th percentile frame time in milliseconds.</summary>
            public double P95Ms { get; } = p95Ms;
            /// <summary>Frames per second derived from the mean frame time.</summary>
            public double Fps => AverageMs > 0 ? 1000.0 / AverageMs : 0;
            /// <summary>Readback CPU timing split for the measured frames.</summary>
            public ReadbackTimingStats? ReadbackTiming { get; } = readbackTiming;
            /// <summary>Per-frame wall times in measured order (warmup excluded).</summary>
            public double[] FrameTimesMs { get; } = frameTimesMs ?? [];
        }

        /// <summary>
        /// Renders frames offscreen at a fixed resolution and measures frame times.
        /// Used by the Division CLI benchmark command so performance can be measured
        /// without opening the editor or depending on its window layout.
        /// </summary>
        /// <param name="width">Render width in pixels</param>
        /// <param name="height">Render height in pixels</param>
        /// <param name="frames">Number of frames to measure</param>
        /// <param name="warmupFrames">Frames rendered before measuring (shader/JIT warmup)</param>
        /// <param name="cameraMovePerFrame">Optional world-space X movement applied before each frame.</param>
        public BenchmarkResult Benchmark(int width, int height, int frames, int warmupFrames = 10,
            float cameraMovePerFrame = 0f)
        {
            EnsureContext();
            if (boundWorld == null) BindCurrentWorld();
            if (boundWorld == null) throw new InvalidOperationException("No world is loaded to benchmark.");

            double[] times = new double[frames];
            bool wasOffscreen = offscreenRendering;
            bool wasReadIds = ReadIdsOnOffscreen;
            bool wasSkipReadback = skipColorReadbackForBenchmark;
            bool wasAsyncReadback = asyncColorReadback;
            bool useAsyncReadback = ResolveAsyncReadbackMode();
            bool noReadback = System.Environment.GetEnvironmentVariable("DIVISION_BENCH_NO_READBACK") is "1" or "true";
            List<double> waitSamples = [];
            List<double> copyOutSamples = [];
            List<double> recordSamples = [];
            List<double> consumeSamples = [];
            offscreenRendering = true;
            ReadIdsOnOffscreen = false;
            skipColorReadbackForBenchmark = noReadback;
            asyncColorReadback = useAsyncReadback;
            try
            {
                for (int i = 0; i < warmupFrames; i++)
                {
                    if (cameraMovePerFrame != 0f) MoveActiveCamera(cameraMovePerFrame);
                    RenderFrame(1.0 / 60.0, width, height, presentToGL: false);
                }

                for (int i = 0; i < frames; i++)
                {
                    if (cameraMovePerFrame != 0f) MoveActiveCamera(cameraMovePerFrame);
                    Stopwatch sw = Stopwatch.StartNew();
                    // This is the real live-loop readback lifecycle. Async mode
                    // consumes frame N-1 inside RenderFrame (wait only for N-1's copy fence +
                    // map/copy-out into Pixels) and enqueues frame N's copy; the wait is not
                    // dropped and this is not a CPU-submit-only number. Sync mode blocks in
                    // GetData as the baseline did.
                    RenderFrame(1.0 / 60.0, width, height, presentToGL: false);
                    sw.Stop();
                    times[i] = sw.Elapsed.TotalMilliseconds;
                    if (readbackConsumeMs >= 0) consumeSamples.Add(readbackConsumeMs);
                    if (readbackWaitMs >= 0) waitSamples.Add(readbackWaitMs);
                    if (readbackCopyOutMs >= 0) copyOutSamples.Add(readbackCopyOutMs);
                    if (readbackRecordMs >= 0) recordSamples.Add(readbackRecordMs);
                }

                // Consume the final frame's pending copy outside the timed region, exactly as
                // the live loop would on its next iteration. Leaves the pipeline quiescent for
                // teardown and Pixels holding the last measured frame.
                if (useAsyncReadback && !noReadback)
                {
                    try
                    {
                        _ = TryConsumePendingColorReadback(width, height, out _);
                    }
                    catch (Exception ex)
                    {
                        Debug.Warning("Renderer: failed to drain the final benchmark readback copy", ex);
                    }
                }
            }
            finally
            {
                offscreenRendering = wasOffscreen;
                ReadIdsOnOffscreen = wasReadIds;
                skipColorReadbackForBenchmark = wasSkipReadback;
                asyncColorReadback = wasAsyncReadback;
            }

            double[] frameTimesInOrder = (double[])times.Clone();
            Array.Sort(times);
            double average = 0;
            foreach (double t in times) average += t;
            average /= frames;

            double median = times[frames / 2];
            double p95 = times[Math.Min(frames - 1, (int)(frames * 0.95))];
            ReadbackTimingStats readbackTiming = BuildReadbackTimingStats(useAsyncReadback, noReadback,
                waitSamples, copyOutSamples, recordSamples, consumeSamples);
            return new BenchmarkResult(width, height, frames, average, median, p95, readbackTiming, frameTimesInOrder);
        }

        private void MoveActiveCamera(float deltaX)
        {
            MoveActiveCameraBy(new float3(deltaX, 0f, 0f));
        }

        private void MoveActiveCameraBy(float3 delta)
        {
            if (boundWorld == null) return;
            foreach ((uint id, Transform transform) in boundWorld.QueryData<Transform>())
            {
                if (!boundWorld.HasComponent<Camera>(id)) continue;
                Camera? camera = boundWorld.GetComponent<Camera>(id);
                if (camera is not { isActive: true }) continue;
                transform.position += delta;
                return;
            }
        }

        // ---- Persistent-staging colour readback helpers ---------------------

        /// <summary>
        /// Consumes the pending async colour readback token (frame N-1) into <see cref="Pixels"/>
        /// when the staging size matches the current frame; otherwise drains/discards it.
        /// Returns true when Pixels was filled. Blocks only on that token's copy fence.
        /// </summary>
        private bool TryConsumePendingColorReadback(int width, int height, out ReadbackTiming timing)
        {
            timing = default;
            if (colorReadback is null || !colorReadback.IsPending) return false;
            if (Pixels is not { } pixels || colorReadback.Width != width || colorReadback.Height != height ||
                pixels.Length != width * height)
            {
                colorReadback.Drain();
                return false;
            }
            colorReadback.Consume(colorReadback.PendingToken, pixels, out timing);
            return true;
        }

        /// <summary>
        /// Drops the persistent colour readback staging. Waits for a pending copy on a live
        /// device (bounded); never throws on a dead device. Caller holds SyncLock (teardown)
        /// or is the render thread.
        /// </summary>
        private void DisposeColorReadback()
        {
            TextureReadback<float4>? readback = colorReadback;
            colorReadback = null;
            colorReadbackFresh = false;
            readbackWaitMs = readbackCopyOutMs = readbackRecordMs = readbackConsumeMs = -1;
            if (readback is null) return;
            try
            {
                readback.Dispose();
            }
            catch (Exception ex)
            {
                Debug.Warning("Renderer: failed to dispose the colour readback staging", ex);
            }
        }

        /// <summary>Builds the readback CPU split reported by <see cref="Benchmark"/> and gputimings.</summary>
        private static ReadbackTimingStats BuildReadbackTimingStats(bool asyncMode, bool noReadback,
            List<double> waitSamples, List<double> copyOutSamples, List<double> recordSamples, List<double> consumeSamples)
        {
            string mode = asyncMode ? "async" : "sync";
            if (noReadback || consumeSamples.Count == 0)
            {
                return new ReadbackTimingStats
                {
                    Mode = mode,
                    NoReadback = noReadback,
                    Frames = 0,
                    SplitAvailable = false,
                };
            }
            bool split = asyncMode && waitSamples.Count > 0;
            return new ReadbackTimingStats
            {
                Mode = mode,
                NoReadback = false,
                Frames = consumeSamples.Count,
                SplitAvailable = split,
                WaitAvgMs = split ? waitSamples.Average() : 0,
                WaitP95Ms = split ? P95Of(waitSamples) : 0,
                CopyOutAvgMs = split && copyOutSamples.Count > 0 ? copyOutSamples.Average() : 0,
                CopyOutP95Ms = split && copyOutSamples.Count > 0 ? P95Of(copyOutSamples) : 0,
                RecordAvgMs = split ? recordSamples.Average() : 0,
                RecordP95Ms = split ? P95Of(recordSamples) : 0,
                ConsumeTotalAvgMs = consumeSamples.Average(),
                ConsumeTotalP95Ms = P95Of(consumeSamples),
            };
        }

        /// <summary>Nearest-rank 95th percentile over CPU timings (same convention as the bench p95).</summary>
        private static double P95Of(IReadOnlyList<double> values)
        {
            if (values.Count == 0) return 0;
            double[] sorted = [.. values.OrderBy(v => v)];
            return sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.95))];
        }

        /// <summary>Moves the active camera <paramref name="metres"/> along its current Forward (-Z local).</summary>
        private void MoveActiveCameraForward(float metres)
        {
            if (boundWorld == null) return;
            foreach ((uint id, Transform transform) in boundWorld.QueryData<Transform>())
            {
                if (!boundWorld.HasComponent<Camera>(id)) continue;
                Camera? camera = boundWorld.GetComponent<Camera>(id);
                if (camera is not { isActive: true }) continue;
                transform.position += transform.Forward * metres;
                return;
            }
        }

        #endregion benchmark

        /// <summary>
        /// Initializes and runs the render window.
        /// </summary>
        /// <param name="defaultFPS">The default fallback FPS if engine settings cannot be located</param>
        /// <param name="editorMode">If the render pipeline is running in editor mode</param>
        /// <remarks>This method creates a render window with default options, sets up event handlers for
        /// loading and rendering.</remarks>
        public void Run(double defaultFPS, bool editorMode)
        {
            deviceLost = false;
            WarnIfShaderCacheCold();
            try
            {
                WindowOptions options = WindowOptions.Default;
                if (editorMode)
                {
                    options.TopMost = true;
                    options.WindowBorder = WindowBorder.Hidden;
                }
                options.Title = "SDF Scene";
                options.IsVisible = true;
                options.VSync = true;
                options.ShouldSwapAutomatically = true;

                if (EngineSettings.Instance.MaxFPS > 0)
                    options.UpdatesPerSecond = EngineSettings.Instance.MaxFPS;
                else options.UpdatesPerSecond = defaultFPS;

                // Load render window settings
                options.Size = new Silk.NET.Maths.Vector2D<int>(EngineSettings.Instance.ResolutionWidth, EngineSettings.Instance.ResolutionHeight);

                RendererWindow = Window.Create(options);
                Debug.Info($"Renderer: Created Render Window on thread {System.Environment.CurrentManagedThreadId}");

                closeWindowWithCloseEvent = true;
                RendererWindow.Load += OnLoad;
                RendererWindow.Render += OnRender;
                RendererWindow.Closing += OnClosing;

                // Ensure texture buffer rebuild
                rebuildTextureBuffer = true;

                Debug.Info("Renderer: Starting window run loop");
                RendererWindow.Run();
            }
            catch (Exception ex)
            {
                Debug.Error($"Renderer: Failed to run window", ex);
                throw;
            }
        }

        /// <summary>
        /// Called when the renderer window is closing.
        /// </summary>
        private void OnClosing()
        {
            lock (SyncLock)
            {
                // Normal shutdown: release resources, post-process, shaders and static GPU
                // caches while the context is alive, then dispose the context itself.
                TearDownDevice(disposeInputContext: true);
                if (closeWindowWithCloseEvent) Close?.Invoke(); // Invoke the close event if there are any subscribers
            }
        }

        /// <summary>
        /// Stops the renderer window from running.
        /// </summary>
        /// <returns>If the window was successfully closed</returns>
        public bool Stop()
        {
            lock (SyncLock)
            {
                if (RendererWindow != null)
                {
                    closeWindowWithCloseEvent = false;
                    RendererWindow!.Close();
                    RendererWindow = null;
                    closeWindowWithCloseEvent = true;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Called on render window load.
        /// </summary>
        private void OnLoad()
        {
            lock (SyncLock)
            {
                if (RendererWindow == null) return;
                gl = GL.GetApi(RendererWindow);

                // Initialize OpenGL context
                Debug.Info("Renderer: Initialize OpenGL Context");
                gl.GenTextures(1, out glTexture);
                gl.BindTexture(TextureTarget.Texture2D, glTexture);
                gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.Linear);
                gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Linear);

                // Load the DivisionCompute device. EnsureContext subscribes DeviceLost once
                // per context; recovery re-subscribes through the same path.
                EnsureContext();

                Debug.Info("Renderer: Compiling OpenGL Shader Program");
                glShaderProgram = CompileShaders();
                gl!.GenVertexArrays(1, out uint vao);
                gl.BindVertexArray(vao);
                Debug.Info("Renderer: VAO Bound");

                try
                {
                    Debug.Info("Renderer: Creating input context...");
                    inputContext ??= RendererWindow.CreateInput(); // Must create input context on same thread as render window!
                    if (inputContext != null)
                    {
                        Debug.Info("Renderer: Input context created successfully");
                        InputContextCreated?.Invoke(inputContext);
                    }
                    else Debug.Error("Renderer: Failed to create input context");
                }
                catch (Exception ex)
                {
                    Debug.Error($"Renderer: Exception creating input context", ex);
                }
                InputReady = true;
            }
        }

        /// <summary>
        /// Records that the D3D12 device was removed. The event is raised from inside
        /// <see cref="DivisionComputeContext.CheckDeviceLost"/> while a frame is running, so
        /// this handler deliberately performs no teardown: disposing the context here would
        /// null it under the running frame, and disposing resources afterwards throws (the
        /// context's queues and fences are already gone). The render thread rebuilds the
        /// device in <see cref="RecoverDevice"/> at the start of the next frame, where the
        /// resources -> post-process -> shaders -> static caches -> context order holds.
        /// </summary>
        private void Device_DeviceLost(string reason)
        {
            deviceLost = true;
            Debug.Error($"Renderer: Graphics Device Lost!\nCause: {reason}");
        }

        /// <summary>
        /// Requests a device/context rebuild on the render thread, e.g. after the shader
        /// model setting changed. The next frame tears down in the normal safe order and
        /// recreates the context from the current settings.
        /// </summary>
        public void RequestContextRebuild() => contextRebuildRequested = true;

        /// <summary>
        /// True while a settings-driven context rebuild is waiting for the render thread.
        /// Background preload waits for it so it compiles against the new device model.
        /// </summary>
        public static bool ContextRebuildPending => Instance?.contextRebuildRequested ?? false;

        /// <summary>
        /// Rebuilds the compute device and every resource that belonged to a lost one.
        /// </summary>
        private void RecoverDevice()
        {
            bool settingsRebuild = contextRebuildRequested;
            contextRebuildRequested = false;
            lock (SyncLock)
            {
                try
                {
                    // Tear the dead context down in the safe order: resources, post-process,
                    // shaders and static GPU caches first (their disposal talks to the
                    // context and its fences), then the context itself. EnsureContext
                    // subscribes DeviceLost again for the replacement context, so a second
                    // loss after recovery is observed too.
                    TearDownDevice(disposeInputContext: false);
                    EnsureContext();
                    Debug.Info(settingsRebuild
                        ? $"Renderer: rebuilt the graphics device for shader settings (shader model {Context!.Options.ShaderModel})"
                        : "Renderer: recovered from device loss - device and resources recreated");
                }
                catch (Exception ex)
                {
                    Debug.Error("Renderer: device recovery failed, will retry on the next frame", ex);
                    deviceLost = true;
                }
            }
        }

        #region rendering

        private void OnRender(double delta)
        {
            if (RendererWindow == null || RendererWindow.IsClosing) return;
            lock (SyncLock) // Apply render window settings
            {
                RendererWindow!.VSync = EngineSettings.Instance.VSync;
                RendererWindow.FramesPerSecond = EngineSettings.Instance.MaxFPS;
            }

            int texWidth = RendererWindow.Size.X;
            int texHeight = RendererWindow.Size.Y;
            if (texWidth < 1 || texHeight < 1) return;
            RenderFrame(delta, texWidth, texHeight, presentToGL: true);
        }


        /// <summary>
        /// Executes the render pipeline frame.
        /// </summary>
        /// <param name="delta">Travel delta between frames in seconds</param>
        /// <param name="texWidth">Rendered frame width</param>
        /// <param name="texWidth">Rendered frame height</param>
        /// <param name="presentToGL">Whether or not to render to a Silk.NET OpenGL target</param>
        /// <summary>
        /// Uploads streamed heightmap chunks, the chunk identity table and the
        /// per-frame terrain metadata. Called every frame; it is a no-op when
        /// nothing changed.
        /// </summary>
        private void UpdateTerrainBuffers()
        {
            long tt0 = frameProfileEnabled ? Stopwatch.GetTimestamp() : 0;
            if (Context == null || terrainHeightBuffer == null || terrainChunkInfoBuffer == null
                || terrainMetadataBuffer == null || TerrainSystem.AllTerrainData == null
                || TerrainSystem.AllTerrainChunkInfo == null || TerrainSystem.AllTerrainMetadata == null)
                return;

            // Empty scenes bind one dummy element; compare against the dummy-adjusted
            // sizes so they do not trigger a rebuild every frame.
            int heightCount = Math.Max(1, TerrainSystem.AllTerrainData.Length);
            int chunkInfoCount = Math.Max(1, TerrainSystem.AllTerrainChunkInfo.Length);
            int metadataCount = Math.Max(1, TerrainSystem.AllTerrainMetadata.Length);

            if (terrainHeightBuffer.Length != heightCount
                || terrainChunkInfoBuffer.Length != chunkInfoCount
                || terrainMetadataBuffer.Length != metadataCount)
            {
                rebuildTerrainBuffer = true;
                return;
            }

            // The LOD anchor moves with the camera; the metadata is small, so it is
            // refreshed every frame rather than tracked with a dirty flag.
            if (TerrainSystem.AllTerrainMetadata.Length > 0)
                terrainMetadataBuffer.SetData(TerrainSystem.AllTerrainMetadata);
            long tt1 = frameProfileEnabled ? Stopwatch.GetTimestamp() : 0;
            if (TerrainSystem.AllTerrainChunkInfo.Length > 0)
                terrainChunkInfoBuffer.SetData(TerrainSystem.AllTerrainChunkInfo);
            long tt2 = frameProfileEnabled ? Stopwatch.GetTimestamp() : 0;

            if (TerrainSystem.AllTerrainTraversalGrid is { Length: > 0 } traversalGrid)
            {
                if (terrainTraversalGridBuffer is null || terrainTraversalGridBuffer.Length != traversalGrid.Length)
                {
                    terrainTraversalGridBuffer?.Dispose();
                    terrainTraversalGridBuffer = Context.CreateBuffer(traversalGrid);
                    terrainTraversalGridVersion = TerrainSystem.TraversalGridVersion;
                }
                else if (terrainTraversalGridVersion != TerrainSystem.TraversalGridVersion)
                {
                    terrainTraversalGridBuffer.SetData(traversalGrid);
                    terrainTraversalGridVersion = TerrainSystem.TraversalGridVersion;
                }
            }

            terrainUploadScratch.Clear();
            TerrainSystem.ConsumeTerrainUploads(terrainUploadScratch);
            long tt3 = frameProfileEnabled ? Stopwatch.GetTimestamp() : 0;

            foreach ((int offset, int count) in terrainUploadScratch)
            {
                if (offset < 0 || count <= 0 || offset + count > TerrainSystem.AllTerrainData.Length)
                    continue;

                terrainHeightBuffer.SetData(
                    offset,
                    new ReadOnlySpan<float4>(TerrainSystem.AllTerrainData, offset, count));
            }

            if (frameProfileEnabled)
            {
                long tt4 = Stopwatch.GetTimestamp();
                Debug.Info($"Terrain upload profile: meta={Stopwatch.GetElapsedTime(tt0, tt1).TotalMilliseconds:F1} ms, " +
                           $"chunk={Stopwatch.GetElapsedTime(tt1, tt2).TotalMilliseconds:F1} ms, " +
                           $"consume={Stopwatch.GetElapsedTime(tt2, tt3).TotalMilliseconds:F1} ms, " +
                           $"ranges={Stopwatch.GetElapsedTime(tt3, tt4).TotalMilliseconds:F1} ms " +
                           $"({terrainUploadScratch.Count} ranges), total={Stopwatch.GetElapsedTime(tt0, tt4).TotalMilliseconds:F1} ms");
            }

        }

        /// <summary>
        /// Uploads the shared DSDF instruction, chain and material tables when a new model
        /// program was registered. Empty tables get a one-element dummy so every kernel has
        /// a valid binding even in scenes without DSDF instances.
        /// </summary>
        private void EnsureDsdfBuffers()
        {
            if (Context == null) return;
            int programVersion = DsdfScenePrograms.Version;
            if (dsdfProgramVersion == programVersion &&
                dsdfNodeBuffer != null && dsdfChainBuffer != null && dsdfMaterialBuffer != null &&
                dsdfUnionNodeBuffer != null)
                return;

            DsdfSceneSnapshot snapshot = DsdfScenePrograms.Snapshot();
            dsdfLeafBoundTemplate = snapshot.LeafBounds;
            dsdfSubBoundTemplate = snapshot.SubBounds;
            dsdfNodeBuffer?.Dispose();
            dsdfChainBuffer?.Dispose();
            dsdfMaterialBuffer?.Dispose();
            dsdfUnionNodeBuffer?.Dispose();
            dsdfNodeBuffer = Context.CreateStructuredBuffer(snapshot.Instructions.Length > 0
                ? snapshot.Instructions
                : new DsdfPreviewNode[1]);
            dsdfChainBuffer = Context.CreateStructuredBuffer(snapshot.Chains.Length > 0
                ? snapshot.Chains
                : new DsdfPreviewChainOp[1]);
            dsdfMaterialBuffer = Context.CreateStructuredBuffer(snapshot.Materials.Length > 0
                ? snapshot.Materials
                : new DSDFMaterialDTO[1]);
            dsdfUnionNodeBuffer = Context.CreateStructuredBuffer(snapshot.UnionLeafNodes.Length > 0
                ? snapshot.UnionLeafNodes
                : new DsdfPreviewNode[1]);
            dsdfProgramVersion = snapshot.Version;
        }

        /// <summary>
        /// Transforms one program-local DSDF leaf bound lobe into world space. The object
        /// DTO's scaling is the world-to-local multiplier (1 / world scale), so the local
        /// corner is divided by it, rotated by the instance quaternion and translated.
        /// </summary>
        private static DsdfLeafBound ToWorldLeafBound(SDFObjectDTO obj, DsdfLeafBound local)
        {
            float sx = MathF.Abs(obj.scaling.x) < 1e-8f ? 1f : obj.scaling.x;
            float sy = MathF.Abs(obj.scaling.y) < 1e-8f ? 1f : obj.scaling.y;
            float sz = MathF.Abs(obj.scaling.z) < 1e-8f ? 1f : obj.scaling.z;
            float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
            float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;
            for (int corner = 0; corner < 8; corner++)
            {
                float3 p = new(
                    ((corner & 1) == 0 ? local.Min.x : local.Max.x) / sx,
                    ((corner & 2) == 0 ? local.Min.y : local.Max.y) / sy,
                    ((corner & 4) == 0 ? local.Min.z : local.Max.z) / sz);
                p = DivisionEngine.MathUtilities.Quaternion.RotateVector(obj.rotation, p) + obj.position;
                minX = MathF.Min(minX, p.x); minY = MathF.Min(minY, p.y); minZ = MathF.Min(minZ, p.z);
                maxX = MathF.Max(maxX, p.x); maxY = MathF.Max(maxY, p.y); maxZ = MathF.Max(maxZ, p.z);
            }
            return new DsdfLeafBound
            {
                Min = new float4(minX, minY, minZ, 0f),
                Max = new float4(maxX, maxY, maxZ, 0f),
                LeafIndex = local.LeafIndex,
            };
        }

        private void RenderFrame(double delta, int texWidth, int texHeight, bool presentToGL)
        {
            long profileStart = frameProfileEnabled ? Stopwatch.GetTimestamp() : 0;
            long profileAppEnd = 0, profileTargetsEnd = 0, profileBuffersEnd = 0;
            long profileObjEnd = 0, profileLightsEnd = 0, profileTextureEnd = 0;
            bool profileTerrainRebuilt = false;
            long profileSetupEnd = 0, profileSdfEnd = 0, profilePostEnd = 0;
            DeltaTime = delta; // Track frame time
            Time += delta;
            // Frame sequence for the ID readback freshness stamp and the per-frame camera
            // identity. A frame that returns early does not advance renderedFrame, so the
            // last completed frame's readback stays current until a later frame finishes.
            int frameSequence = ++renderFrameSequence;
            frameCamera = null;
            frameCameraResolved = false;
            frameIconRecords = null;
            // Per-frame readback state; a frame that returns early (shader not
            // ready, no world, device lost) leaves the embedded loop nothing fresh to show.
            colorReadbackFresh = false;
            readbackWaitMs = readbackCopyOutMs = readbackRecordMs = readbackConsumeMs = -1;

            if (deviceLost || contextRebuildRequested) RecoverDevice();

            if (Context == null)
            {
                Debug.Warning("Renderer: No graphics device available, skipping rendering");
                return;
            }

            // DivisionCompute exposes device removal as a poll. The DeviceLost event only
            // records the loss, so stop this frame here (before touching the removed device)
            // and let the next frame's RecoverDevice rebuild the device and its resources.
            if (Context.CheckDeviceLost() || deviceLost) return;

            // App systems own project-wide render work (texture uploads, frame timing).
            // They run once per frame, not once per world.
            AppSystems.CallRender();

            // Every enabled loaded world contributes geometry and lights to the frame.
            // The active world supplies the camera, environment and post-process chain.
            List<World> renderWorlds = [];
            WorldManager.CollectWorlds(renderWorlds);
            if (renderWorlds.Count == 0)
            {
                RenderActiveWorld = null;
                objectRefs = [];
                return;
            }

            // Compile the large raymarch shader off the render lock. The editor skips
            // frames until it is ready (keeping the UI responsive); headless renders
            // wait for it.
            bool largeShaderReady = EnsureShaderReady(typeof(SDFShader3D), ResolveShaderFlags(typeof(SDFShader3D)));

            // Ocean Fluid auto-sail moves the hero targets before the world data is
            // gathered, so the SDF pass and the FLIP cage see the same transform this
            // frame. No-op unless an enabled Ocean Fluid checkbox exists on an auto-sail
            // target; the off state leaves every transform untouched.
            if (largeShaderReady) UpdateOceanFluidTargets(renderWorlds, delta);

            foreach (World world in renderWorlds)
            {
                try
                {
                    world.CallRender();
                }
                catch (Exception ex)
                {
                    // A system's Render() can race the editor thread mutating the world; an
                    // unhandled exception here would kill the process. Skip this frame instead.
                    Debug.Error($"Renderer: a system in world '{world.Name}' threw during Render() - skipping this frame", ex);
                    return;
                }
            }

            if (!largeShaderReady) return;
            profileAppEnd = frameProfileEnabled ? Stopwatch.GetTimestamp() : 0;

            int lowResWidth = math.max(1, texWidth / 4),
                lowResHeight = math.max(1, texHeight / 4);

            SDFWorldDTO worldDTO;
            SDFObjectDTO[] sdfObjDTO;
            SDFLightDTO[] sdfLightsDTO;
            SDFRenderSystem.FrameCamera? combinedFrameCamera;
            lock (SyncLock)
            {
                SDFRenderSystem.CombinedRenderData combined = SDFRenderSystem.GetCombinedRenderData();
                if (combined.ActiveWorld == null)
                {
                    // The world set was changed (or a newly loaded world has not rendered
                    // yet) between CallRender and this gather. Skip the transitional frame
                    // instead of feeding empty arrays to the GPU.
                    RenderActiveWorld = null;
                    objectRefs = [];
                    return;
                }

                RenderActiveWorld = combined.ActiveWorld;
                objectRefs = combined.ObjectRefs;
                worldDTO = combined.WorldData;
                sdfObjDTO = combined.Objects;
                sdfLightsDTO = combined.Lights;
                combinedFrameCamera = combined.Camera;
                SDFRenderSystem.SetFrameView(combined);
            }

            // A world without geometry still has a sky to draw, but the shader reads the
            // object count from the buffer length and the buffer cannot be empty.
            int sceneObjectCount = sdfObjDTO.Length;
            if (sceneObjectCount < 1) sdfObjDTO = [EmptyWorldObject];

            // Compact bounding spheres for the shader's per-ray candidate mask: one 16-byte
            // float4 per object, parallel to sdfObjDTO and carrying the same inflated bounds.
            float4[] sdfBoundDTO = new float4[sdfObjDTO.Length];
            for (int i = 0; i < sdfObjDTO.Length; i++) sdfBoundDTO[i] = sdfObjDTO[i].bounds;

            // B1 two-level candidate groups: a small conservative sphere per spatially
            // clustered object set. Below SdfGroupMinObjects (40) this returns no groups and
            // the shader runs its original flat mask scan.
            SDFGroupBound[] sdfGroupDTO = BuildSdfGroups(sdfBoundDTO, out int sdfGroupCount);

            // Per-ray leaf mask: expand each certified DSDF program's local leaf
            // bounding lobes into world-space records and give every masked DSDF instance
            // its own 32-bit leaf-mask word (up to four instances; the rest stay unmasked).
            // `sdfLeafMeta` is the compact per-object record the candidate-mask loop reads
            // without touching the full object DTO: (bound offset, bound count, word, leaves).
            EnsureDsdfBuffers();
            sdfObjDTO = (SDFObjectDTO[])sdfObjDTO.Clone();
            List<DsdfLeafBound> leafBoundDTO = [];
            int4[] sdfLeafMetaDTO = new int4[sdfObjDTO.Length];
            int4[] sdfSubMetaDTO = new int4[sdfObjDTO.Length];
            int sdfSubBoundsActiveCount = 0;
            int nextLeafWord = 0;
            for (int i = 0; i < sdfObjDTO.Length; i++)
            {
                SDFObjectDTO leafObj = sdfObjDTO[i];
                leafObj.dsdfLeafWord = -1;
                if (leafObj.type != 16 || leafObj.dsdfLeafBoundCount <= 0 ||
                    // The per-ray object mask is 128 bits; an object past it is always
                    // evaluated by the tail loop, so it must keep all leaves (no word)
                    // or EvalMaskedCandidate would see an all-zero mask and drop it.
                    i >= 128 ||
                    dsdfLeafBoundTemplate.Length == 0 ||
                    leafObj.dsdfLeafBoundOffset < 0 ||
                    leafObj.dsdfLeafBoundOffset + leafObj.dsdfLeafBoundCount > dsdfLeafBoundTemplate.Length ||
                    nextLeafWord >= DsdfLeafBoundsBuilder.MaxLeafMaskInstances)
                {
                    sdfObjDTO[i] = leafObj;
                    continue;
                }

                int word = nextLeafWord++;
                int worldOffset = leafBoundDTO.Count;
                int leafCount = 0;
                for (int k = 0; k < leafObj.dsdfLeafBoundCount; k++)
                {
                    DsdfLeafBound local = dsdfLeafBoundTemplate[leafObj.dsdfLeafBoundOffset + k];
                    leafBoundDTO.Add(ToWorldLeafBound(leafObj, local));
                    leafCount = Math.Max(leafCount, local.LeafIndex + 1);
                }
                leafObj.dsdfLeafWord = word;
                leafObj.dsdfLeafBoundOffset = worldOffset;
                sdfObjDTO[i] = leafObj;
                sdfLeafMetaDTO[i] = new int4(worldOffset, leafObj.dsdfLeafBoundCount, word, leafCount);
            }

            // Conservative object-level sub-bounds for uncertified DSDF programs. These are
            // deliberately separate from the certified leaf words above: they consume no
            // 32-bit leaf-mask slot, never set dsdfLeafWord, and never contribute leaf bits.
            // The cells are appended to the same world-space AABB table after the leaf lobes.
            for (int i = 0; i < sdfObjDTO.Length; i++)
            {
                SDFObjectDTO subObj = sdfObjDTO[i];
                if (subObj.type != 16 || subObj.dsdfSubBoundCount <= 0 ||
                    dsdfSubBoundTemplate.Length == 0 ||
                    subObj.dsdfSubBoundOffset < 0 ||
                    subObj.dsdfSubBoundOffset + subObj.dsdfSubBoundCount > dsdfSubBoundTemplate.Length)
                    continue;

                int worldOffset = leafBoundDTO.Count;
                for (int k = 0; k < subObj.dsdfSubBoundCount; k++)
                    leafBoundDTO.Add(ToWorldLeafBound(subObj,
                        dsdfSubBoundTemplate[subObj.dsdfSubBoundOffset + k]));
                subObj.dsdfSubBoundOffset = worldOffset;
                sdfObjDTO[i] = subObj;
                sdfSubMetaDTO[i] = new int4(worldOffset, subObj.dsdfSubBoundCount,
                    (int)subObj.parameters.x, 0);
                sdfSubBoundsActiveCount++;
            }
            DsdfLeafBound[] leafBoundArray = leafBoundDTO.Count > 0 ? [.. leafBoundDTO] : new DsdfLeafBound[1];

            // A1 dispatch gates. These DTO flags are a safe superset of the per-hit flags in
            // SDFShader3D: ResolveDsdfMaterial can only clear hasRefraction (never set it), and
            // TracePrimary only sets the reflection bits when hasReflection != 0 and
            // reflectionMaxBounces > 1.
            bool anyReflection = false;
            bool anyRefraction = false;
            for (int i = 0; i < sdfObjDTO.Length; i++)
            {
                SDFObjectDTO dto = sdfObjDTO[i];
                if (dto.hasReflection != 0 && dto.reflectionMaxBounces > 1) anyReflection = true;
                if (dto.hasRefraction != 0) anyRefraction = true;
            }

            try
            {
                // Resolve one camera identity for the whole frame before the frame targets
                // are created: whether the denoiser targets are needed decides which of
                // them get allocated, and the same camera (and entity) drives the CTSS and
                // ocean gates, the post-process stage and DOF below. Prefer the identity
                // the SDF packet was actually gathered with, so view and optics can never
                // come from two different cameras in one frame. Every packet is stamped by
                // SDFRenderSystem.Render(), so this is the frame's single camera identity
                // (null only when that world had no enabled camera at gather time).
                frameCamera = combinedFrameCamera;
                frameCameraResolved = true;
                (Camera? renderCamera, PostProcessing? renderPostProcess, uint? renderCameraEntityId) =
                    FindPostProcessCamera();
                // Denoise settings live on the camera (the PostProcessing component carries
                // the rest of the post chain).
                bool denoiseWanted = renderCamera is { enableDenoise: true, denoiseStrength: > 0f };

                // SDF dispatch gates for this frame. The same values drive both the
                // pipeline-state preparation below and the dispatch/binding block, so the
                // prepared set is exactly what will run. The camera lookup matches the CTSS
                // settings the binding block used inline and is hoisted so the gates are
                // known before the frame allocates targets or records dispatches.
                Camera? sdfCamera = renderCamera;
                bool ctssEnabled = sdfCamera?.enableCtss == true;
                // A1 secondary gates. Debug views 16/21 read the kernels' own outputs; only
                // the normal frame may skip them. The env A/B hook
                // DIVISION_DISABLE_SECONDARY_GATE=1 keeps the old unconditional dispatch.
                bool gateSecondaries = CurrentDebugMode == DebugMode.None && !s_disableSecondaryGate;
                bool runReflection = anyReflection || !gateSecondaries;
                bool runRefraction = anyRefraction || !gateSecondaries;
                bool debugKernelNeeded = CurrentDebugMode != DebugMode.None;

                DivisionShader? sdfShader = GetCachedShader(typeof(SDFShader3D));
                if (sdfShader is null) return;

                // Start (or finish waiting for) the heavy atmosphere, cloud, sun-shaft,
                // sky-detail and ocean shaders on background workers. The SDF pipeline-state
                // batch is requested in the same pass so both run in parallel; the frame is
                // skipped until all of them are ready. Their passes only bind installed
                // shaders (GetCachedShader) and never compile inside the frame.
                bool heavyShadersReady = EnsureAtmosphereAndOceanShadersReady(worldDTO, texWidth, texHeight);

#if !DIVISIONCOMPUTE_PACKAGED
                // Request exactly the kernels this frame dispatches. Lazy pipeline states are
                // created on a worker through the DivisionShader memory-budgeted parallel
                // scheduler: the editor skips frames until the batch finishes, headless
                // renders wait. A feature enabled after startup (debug view, CTSS, a
                // reflection object) starts a follow-up batch on the first frame that needs
                // it; a dispatch that races these gates still auto-ensures its kernel.
                Components.OceanSettings? oceanForKernels = GetActiveOceanSettings();
                bool oceanContactActive = oceanForKernels is { oceanEnabled: true, oceanShoreFoam: > 0f };
                bool oceanCoastActive = oceanForKernels is
                    { oceanEnabled: true, oceanCoastWaveStrength: > 0f, oceanCoastWaveReachM: > 0f }
                    && objectRefs is { Length: > 0 };
                int[] requiredSdfKernels = BuildSdfRequiredKernelIndices(
                    sdfShader, ctssEnabled, runReflection, runRefraction, debugKernelNeeded,
                    oceanContactActive, oceanCoastActive);
                bool sdfStatesReady = EnsurePipelineStatesReady(
                    typeof(SDFShader3D), sdfShader, requiredSdfKernels);
                if (!heavyShadersReady || !sdfStatesReady) return;
#else
                if (!heavyShadersReady) return;
#endif

                // The frame counter drives both the stochastic sample sequences and the
                // temporal anti-aliasing jitter, so it is resolved once and shared by the
                // SDF pass (which applies the offset) and the resolve (which undoes it).
                int frameIndex = FrameCountOverride ?? TimeSystem.FrameCount;
                // One explicit decision for TAA this frame: it only resolves when the camera
                // enables it, the post-process stage will actually run for the normal view
                // (a PostProcessing component exists, no full-frame debug mode, the stage has
                // not failed) and no CTSS/FXAA/SMAA debug view owns the image. TAA's own
                // TaaMotion/TaaHistory views keep it active. The SDF pass and the resolve
                // must agree on the jitter, so jitter is zero whenever this is false.
                bool ctssDebugView = renderCamera is { enableCtss: true } &&
                    renderCamera.debugCTSS is Camera.AntiAliasingDebugMode.CtssSamples
                        or Camera.AntiAliasingDebugMode.CtssCoverage;
                bool taaActive = renderCamera is { enableTaa: true } taaCamera &&
                    renderPostProcess is not null &&
                    CurrentDebugMode == DebugMode.None &&
                    !divisionPostUnavailable &&
                    !DivisionPostProcess.IsTaaSuppressedByAaDebug(taaCamera);
                float2 cameraJitter = taaActive
                    ? TaaJitter.Compute(frameIndex, renderCamera!.taaJitterScale)
                    : float2.zero;
                // TAA history targets are only resident while TAA resolves: release them when
                // a debug view, a post-chain failure or a missing PostProcessing component
                // takes the resolve away. Process() also releases defensively when skipped.
                if (!taaActive) divisionPostProcess?.ReleaseTaaResources();

                bool atmosphereDetailApplied = false;
                bool sunShaftsApplied = false;
                bool fluidCompositeApplied = false;
                // Open the GPU timing frame before the atmosphere LUTs so the
                // timestamp slots cover the whole frame, not just the SDF kernels. Declared
                // outside the lock block so the post-processing stage can use it too.
                GpuTimingCapture? timedCapture = null;

                lock (SyncLock)
                {
                    // Build render texture
                    if (renderTex == null || renderTex.Width != texWidth || renderTex.Height != texHeight || Pixels == null)
                    {
                        renderTex?.Dispose();
                        renderTex = Context!.CreateRWTexture2D<float4>(texWidth, texHeight);
                        Pixels = new float4[texWidth * texHeight];
                    }

                    // Cone-edge coverage for CTSS. ExecuteEdge writes it and Execute /
                    // ExecuteSer read the same UAV back after the dispatch's UAV barrier
                    // (DivisionCompute barriers every used UAV); no SRV copy is needed.
                    if (ctssEdgeTex == null || ctssEdgeTex.Width != texWidth || ctssEdgeTex.Height != texHeight)
                    {
                        ctssEdgeTex?.Dispose();
                        ctssEdgeTex = Context!.CreateRWTexture2D<float4>(texWidth, texHeight);
                    }

                    // Build low res depth prepass buffer
                    if (lowResDepthTex == null || lowResDepthTex.Width != lowResWidth || lowResDepthTex.Height != lowResHeight)
                    {
                        lowResDepthTex?.Dispose();
                        lowResDepthTex = Context!.CreateRWTexture2D<float>(lowResWidth, lowResHeight);
                    }

                    // Optional: For debugging the low-res pass
                    if (lowResRenderTex == null || lowResRenderTex.Width != lowResWidth || lowResRenderTex.Height != lowResHeight)
                    {
                        lowResRenderTex?.Dispose();
                        lowResRenderTex = Context!.CreateRWTexture2D<float4>(lowResWidth, lowResHeight);
                    }

                    // Build denoised texture (for post-process)
                    if (postProcessTex == null || postProcessTex.Width != texWidth || postProcessTex.Height != texHeight)
                    {
                        postProcessTex?.Dispose();
                        postProcessTex = Context!.CreateRWTexture2D<float4>(texWidth, texHeight);
                    }

                    // Unified denoiser targets. The material G-buffer and the raw
                    // reflection/refraction radiance are written by the SDF pass itself, so
                    // they always exist. The filter ping-pong pairs, scratch target and
                    // temporal history are only used while the denoiser is on: allocating
                    // them unconditionally costs 11 extra full-resolution RGBA32F targets
                    // (1.36 GiB at 4K) even on frames that are never denoised.
                    EnsureDenoiseTexture(ref materialTex, texWidth, texHeight);
                    EnsureDenoiseTexture(ref reflectionTex, texWidth, texHeight);
                    EnsureDenoiseTexture(ref refractionTex, texWidth, texHeight);

                    if (denoiseWanted)
                    {
                        bool denoiseHistoryResized =
                            historyReflectionA == null || historyReflectionA.Width != texWidth ||
                            historyReflectionA.Height != texHeight ||
                            historyReflectionB == null || historyReflectionB.Width != texWidth ||
                            historyReflectionB.Height != texHeight ||
                            historyRefractionA == null || historyRefractionA.Width != texWidth ||
                            historyRefractionA.Height != texHeight ||
                            historyRefractionB == null || historyRefractionB.Width != texWidth ||
                            historyRefractionB.Height != texHeight ||
                            prevDepthNormalsTex == null || prevDepthNormalsTex.Width != texWidth ||
                            prevDepthNormalsTex.Height != texHeight;
                        if (denoiseHistoryResized) ResetDenoiseHistory();

                        EnsureDenoiseTexture(ref reflectionA, texWidth, texHeight);
                        EnsureDenoiseTexture(ref reflectionB, texWidth, texHeight);
                        EnsureDenoiseTexture(ref refractionA, texWidth, texHeight);
                        EnsureDenoiseTexture(ref refractionB, texWidth, texHeight);
                        EnsureDenoiseTexture(ref denoiseScratch, texWidth, texHeight);
                        EnsureDenoiseTexture(ref historyReflectionA, texWidth, texHeight);
                        EnsureDenoiseTexture(ref historyReflectionB, texWidth, texHeight);
                        EnsureDenoiseTexture(ref historyRefractionA, texWidth, texHeight);
                        EnsureDenoiseTexture(ref historyRefractionB, texWidth, texHeight);
                        EnsureDenoiseTexture(ref prevDepthNormalsTex, texWidth, texHeight);
                    }
                    else
                    {
                        // Denoising is off for this frame: release the filter targets and
                        // their history instead of keeping them alive for the session.
                        ReleaseDenoiseTargets();
                    }

                    // Build depth and normal texture
                    if (depthNormalsTex == null || depthNormalsTex.Width != texWidth || depthNormalsTex.Height != texHeight || DepthNormalPixels == null)
                    {
                        depthNormalsTex?.Dispose();
                        depthNormalsTex = Context!.CreateRWTexture2D<float4>(texWidth, texHeight);
                        DepthNormalPixels = new float4[texWidth * texHeight];
                    }

                    if (primaryPositionTex == null || primaryPositionTex.Width != texWidth || primaryPositionTex.Height != texHeight)
                    {
                        primaryPositionTex?.Dispose();
                        primaryPositionTex = Context!.CreateRWTexture2D<float4>(texWidth, texHeight);
                    }

                    // Build object ID buffer
                    if (objectIdBuffer == null || objectIdBuffer.Length != (texWidth * texHeight) || ObjectIDs == null)
                    {
                        objectIdBuffer?.Dispose();
                        objectIdBuffer = Context!.CreateRWBuffer<uint2>(texWidth * texHeight);
                        ObjectIDs = new uint2[texWidth * texHeight];
                        // The fresh array is all zeroes until the next on-demand readback.
                        InvalidateIdReadback();
                    }


                    // Build handle ID buffer
                    if (handleIdBuffer == null || handleIdBuffer.Length != (texWidth * texHeight) || HandleIds == null)
                    {
                        handleIdBuffer?.Dispose();
                        handleIdBuffer = Context!.CreateRWBuffer<uint>(texWidth * texHeight);
                        HandleIds = new uint[texWidth * texHeight];
                        InvalidateIdReadback();
                    }

                    // Build icon ID buffer
                    if (iconIdBuffer == null || iconIdBuffer.Length != (texWidth * texHeight))
                    {
                        iconIdBuffer?.Dispose();
                        iconIdBuffer = Context!.CreateRWBuffer<uint>(texWidth * texHeight);
                        IconIds = new uint[texWidth * texHeight];
                        iconIdsDirty = false;
                        InvalidateIdReadback();
                    }

                    // Build kernel buffer
                    if (kernelBuffer == null || ObjectIDs == null)
                    {
                        kernelBuffer?.Dispose();
                        kernelBuffer = Context!.CreateBuffer([1.0f / 16.0f, 1.0f / 4.0f, 3.0f / 8.0f, 1.0f / 4.0f, 1.0f / 16.0f]);
                    }

                    profileTargetsEnd = frameProfileEnabled ? Stopwatch.GetTimestamp() : 0;
                    // Build and copy buffers
                    if (sdfObjBuffer?.Length != sdfObjDTO.Length)
                    {
                        sdfObjBuffer?.Dispose();
                        sdfObjBuffer = Context?.CreateStructuredBuffer(sdfObjDTO);
                    }
                    else sdfObjBuffer.SetData(sdfObjDTO);
                    if (sdfObjBuffer == null) return;
                    if (sdfBoundsBuffer?.Length != sdfBoundDTO.Length)
                    {
                        sdfBoundsBuffer?.Dispose();
                        sdfBoundsBuffer = Context?.CreateStructuredBuffer(sdfBoundDTO);
                    }
                    else sdfBoundsBuffer.SetData(sdfBoundDTO);
                    if (sdfBoundsBuffer == null) return;
                    if (sdfLeafBoundsBuffer?.Length != leafBoundArray.Length)
                    {
                        sdfLeafBoundsBuffer?.Dispose();
                        sdfLeafBoundsBuffer = Context?.CreateStructuredBuffer(leafBoundArray);
                    }
                    else sdfLeafBoundsBuffer.SetData(leafBoundArray);
                    if (sdfLeafBoundsBuffer == null) return;
                    if (sdfLeafMetaBuffer?.Length != sdfLeafMetaDTO.Length)
                    {
                        sdfLeafMetaBuffer?.Dispose();
                        sdfLeafMetaBuffer = Context?.CreateStructuredBuffer(sdfLeafMetaDTO);
                    }
                    else sdfLeafMetaBuffer.SetData(sdfLeafMetaDTO);
                    if (sdfLeafMetaBuffer == null) return;
                    if (sdfSubMetaBuffer?.Length != sdfSubMetaDTO.Length)
                    {
                        sdfSubMetaBuffer?.Dispose();
                        sdfSubMetaBuffer = Context?.CreateStructuredBuffer(sdfSubMetaDTO);
                    }
                    else sdfSubMetaBuffer.SetData(sdfSubMetaDTO);
                    if (sdfSubMetaBuffer == null) return;

                    // B1 groups: a sentinel record keeps the buffer bindable when the flat
                    // path is active (sdfGroupCount == 0 means the shader ignores it).
                    SDFGroupBound[] groupUpload = sdfGroupDTO.Length > 0 ? sdfGroupDTO : [default];
                    if (sdfGroupsBuffer?.Length != groupUpload.Length)
                    {
                        sdfGroupsBuffer?.Dispose();
                        sdfGroupsBuffer = Context?.CreateStructuredBuffer(groupUpload);
                    }
                    else sdfGroupsBuffer.SetData(groupUpload);
                    if (sdfGroupsBuffer == null) return;
                    profileObjEnd = frameProfileEnabled ? Stopwatch.GetTimestamp() : 0;

                    if (lightsBuffer?.Length != sdfLightsDTO.Length)
                    {
                        lightsBuffer?.Dispose();
                        lightsBuffer = Context?.CreateStructuredBuffer(sdfLightsDTO);
                    }
                    else lightsBuffer.SetData(sdfLightsDTO);
                    if (lightsBuffer == null) return;
                    profileLightsEnd = frameProfileEnabled ? Stopwatch.GetTimestamp() : 0;

                    if (rebuildTextureBuffer && TextureSystem.AllTextureData != null && TextureSystem.AllTextureMetadata != null)
                    {
                        // The whole texture pack is one initial upload. DivisionCompute
                        // chunks uploads larger than the ring, so the pack size is not
                        // limited by the ring size.
                        textureBuffer?.Dispose();
                        textureBuffer = Context?.CreateBuffer(TextureSystem.AllTextureData);
                        if (textureBuffer == null) return;

                        textureMetaBuffer?.Dispose();
                        textureMetaBuffer = Context?.CreateStructuredBuffer(TextureSystem.AllTextureMetadata);
                        if (textureMetaBuffer == null) return;

                        TextureSystem.FreeCPUTextureData();
                        rebuildTextureBuffer = false;
                    }
                    profileTextureEnd = frameProfileEnabled ? Stopwatch.GetTimestamp() : 0;

                    if (rebuildTerrainBuffer && TerrainSystem.AllTerrainData != null && TerrainSystem.AllTerrainMetadata != null)
                    {
                        profileTerrainRebuilt = true;
                        // Scenes without terrain still need non-empty buffers to bind.
                        float4[] heights = TerrainSystem.AllTerrainData is { Length: > 0 } h ? h : new float4[1];
                        int4[] chunkInfo = TerrainSystem.AllTerrainChunkInfo is { Length: > 0 } c ? c : new int4[1];
                        TerrainDTO[] metas = TerrainSystem.AllTerrainMetadata is { Length: > 0 } m ? m : new TerrainDTO[1];

                        // Fixed terrains up to 4096² (≈ 256.2 MiB as float4) and infinite
                        // terrains are uploaded as one buffer; DivisionCompute chunks
                        // uploads larger than the ring.
                        terrainHeightBuffer?.Dispose();
                        terrainHeightBuffer = Context?.CreateBuffer(heights);
                        terrainChunkInfoBuffer?.Dispose();
                        terrainChunkInfoBuffer = Context?.CreateBuffer(chunkInfo);
                        terrainMetadataBuffer?.Dispose();
                        terrainMetadataBuffer = Context?.CreateStructuredBuffer(metas);
                        terrainTraversalGridBuffer?.Dispose();
                        terrainTraversalGridBuffer = Context?.CreateBuffer(
                            TerrainSystem.AllTerrainTraversalGrid ?? new float[1]);
                        terrainTraversalGridVersion = TerrainSystem.TraversalGridVersion;
                        rebuildTerrainBuffer = false;
                    }
                    else if (!rebuildTerrainBuffer)
                    {
                        // Streamed chunks and the per-frame LOD anchor upload
                        // incrementally instead of rebuilding the whole buffer.
                        UpdateTerrainBuffers();
                    }

                    // Checkerboard parity is shared by the SDF and ocean passes: both dispatch
                    // (width+1)/2 columns on the same frameIndex parity. The ocean reads only
                    // the active parity's fresh snapshot data and leaves the other parity alone.
                    // A parity change invalidates every temporal history, including TAA:
                    // ResetDenoiseHistory() also calls DivisionPostProcess.ResetTaaHistory().
                    // Resolve the toggle here, before the SDF block, so debug views that skip
                    // the post block still observe it.
                    bool checkerboardNow = CheckerboardRenderingEnabled;
                    if (checkerboardNow != lastFrameCheckerboard)
                    {
                        ResetDenoiseHistory();
                        lastFrameCheckerboard = checkerboardNow;
                    }
                    int checkerboardEnabled = checkerboardNow ? 1 : 0;
                    LastFrameCheckerboard = checkerboardEnabled != 0;
                    int shaderFrameCount = frameIndex;
                    int dispatchWidth, dispatchHeight;
                    if (checkerboardNow)
                    {
                        dispatchWidth = (texWidth + 1) / 2;
                        dispatchHeight = texHeight;
                    }
                    else
                    {
                        dispatchWidth = texWidth;
                        dispatchHeight = texHeight;
                    }

                    profileBuffersEnd = frameProfileEnabled ? Stopwatch.GetTimestamp() : 0;
                    // Quickly update the world data buffer
                    SDFRenderSystem.UploadWorldData(Context!, worldDTO);

                    // Scenes without textures or terrain still need valid bindings for
                    // the exact SDF shader; these dummy buffers cover that case.
                    textureBuffer ??= Context!.CreateBuffer(new uint[1]);
                    textureMetaBuffer ??= Context!.CreateStructuredBuffer(new TextureMetadata[1]);
                    terrainHeightBuffer ??= Context!.CreateBuffer(new float4[1]);
                    terrainChunkInfoBuffer ??= Context!.CreateBuffer(new int4[1]);
                    terrainMetadataBuffer ??= Context!.CreateStructuredBuffer(new TerrainDTO[1]);
                    terrainTraversalGridBuffer ??= Context!.CreateBuffer(new float[1]);
                    EnsureDsdfBuffers();

                    // The SDF camera and dispatch gates (ctssEnabled, runReflection,
                    // runRefraction, debugKernelNeeded) were resolved above, before the frame
                    // allocated targets, so the pipeline-state preparation saw the same values
                    // this block dispatches with.

                    // The pipeline states were prepared for the shader instance fetched above.
                    // If a reload or teardown dropped it while this frame was waiting for
                    // SyncLock, skip the frame (the next frame rebuilds the shader) rather than
                    // binding a retired shader.
                    if (!shaders.TryGetValue(typeof(SDFShader3D), out DivisionShader? currentSdfShader) ||
                        !ReferenceEquals(currentSdfShader, sdfShader))
                        return;

                    profileSetupEnd = frameProfileEnabled ? Stopwatch.GetTimestamp() : 0;
                    if (GpuTiming is { } gpuTimingCapture && gpuTimingCapture.BeginFrame(Context!))
                        timedCapture = gpuTimingCapture;
                    // Fire/smoke simulation runs once per frame on the fixed 60 Hz step before
                    // any rendering pass. It owns its GPU fields and is a no-op while disabled.
                    RunFluidSimulation(worldDTO, timedCapture);
                    // Build the atmosphere look-up tables before binding the exact-SDF shader.
                    BuildAtmosphereLuts(worldDTO, texWidth, texHeight, frameIndex, timedCapture);
                    profileSetupEnd = frameProfileEnabled ? Stopwatch.GetTimestamp() : 0;
                    sdfShader.SetFloat("width", texWidth);
                    sdfShader.SetFloat("height", texHeight);
                    sdfShader.SetFloat("aspect", texWidth / (float)texHeight);
                    sdfShader.SetInt("frameCount", shaderFrameCount);
                    sdfShader.SetInt("debugMode", (int)CurrentDebugMode);
                    sdfShader.SetInt("enableCheckerboard", checkerboardEnabled);
                    sdfShader.SetInt("enableCtss", ctssEnabled ? 1 : 0);
                    sdfShader.SetInt("samplesPerPixel",
                        math.clamp(SampleCountOverride ?? 2, 1, 64));
                    // Temporal anti-aliasing jitter, in pixels. Zero unless the camera has
                    // TAA enabled, and the post-process resolve is given the same value.
                    sdfShader.SetVector("jitter", cameraJitter);
                    sdfShader.SetFloat("ctssConeCoverage", math.max(sdfCamera?.ctssConeCoverage ?? 1f, 0.05f));
                    int ctssDebug = sdfCamera?.debugCTSS switch
                    {
                        Camera.AntiAliasingDebugMode.CtssSamples => 1,
                        Camera.AntiAliasingDebugMode.CtssCoverage => 2,
                        _ => 0,
                    };
                    sdfShader.SetInt("ctssDebug", ctssEnabled ? ctssDebug : 0);
                    sdfShader.SetInt("enableSer", CtssSerEnabled ? 1 : 0);
                    sdfShader.SetInt("anyReflection", anyReflection ? 1 : 0);
                    sdfShader.SetInt("anyRefraction", anyRefraction ? 1 : 0);
                    sdfShader.SetInt("sdfGroupCount", sdfGroupCount);
                    sdfShader.SetInt("sdfSubBoundsCount", sdfSubBoundsActiveCount);
                    sdfShader.SetInt("terrainTraversal", TerrainTraversalEnabled ? 1 : 0);
                    SelfAoMode selfAoMode = SelfAoModeOverride ?? EngineSettings.Instance.SelfAmbientOcclusionMode;
                    sdfShader.SetInt("selfAoMode", (int)selfAoMode);
                    sdfShader.SetStructuredBuffer("worldData", SDFRenderSystem.WorldDataBuffer!);
                    BindAtmosphereLuts(sdfShader);
                    sdfShader.SetRWTexture2D("outputTexture", renderTex!);
                    sdfShader.SetRWTexture2D("edgeMaskWrite", ctssEdgeTex!);
                    sdfShader.SetRWTexture2D("depthNormals", depthNormalsTex!);
                    sdfShader.SetRWTexture2D("primaryPosition", primaryPositionTex!);
                    sdfShader.SetRWBuffer("entityIdBuffer", objectIdBuffer!);
                    sdfShader.SetRWTexture2D("materialBuffer", materialTex!);
                    sdfShader.SetRWTexture2D("reflectionTexture", reflectionTex!);
                    sdfShader.SetRWTexture2D("refractionTexture", refractionTex!);
                    sdfShader.SetStructuredBuffer("sdfObjects", sdfObjBuffer);
                    sdfShader.SetStructuredBuffer("sdfBounds", sdfBoundsBuffer);
                    sdfShader.SetStructuredBuffer("sdfLeafBounds", sdfLeafBoundsBuffer);
                    sdfShader.SetStructuredBuffer("sdfLeafMeta", sdfLeafMetaBuffer);
                    sdfShader.SetStructuredBuffer("sdfSubMeta", sdfSubMetaBuffer);
                    sdfShader.SetStructuredBuffer("sdfGroups", sdfGroupsBuffer);
                    // Ocean contact proximity: bind a full RGBA32F target only when the ocean
                    // pass will actually run this frame (enabled OceanSettings with
                    // oceanEnabled, normal view, procedural sky, active camera); the ocean
                    // pass fills it via ExecuteOceanProximity and ExecuteShore reads it.
                    // Otherwise the 1x1 dummy is bound and no full-frame target is allocated.
                    Components.OceanSettings? oceanForProximity = GetActiveOceanSettings();
                    RWTexture2D<float4> oceanProximityTarget = EnsureOceanProximityTarget(
                        texWidth, texHeight,
                        oceanForProximity is { oceanEnabled: true } && OceanPassEnabled(worldDTO));
                    // The SDF shader also declares the ocean coast field (written by
                    // ExecuteOceanCoastProximity and rebound to the real target inside the
                    // ocean pass). Always prime it with a live stand-in so a previous
                    // ocean frame's target can be released when the ocean goes idle without
                    // leaving a disposed resource bound to this shader for the next dispatch.
                    RWTexture2D<float4> oceanCoastFieldStandIn = EnsureOceanProximityTarget(0, 0, false);
                    sdfShader.SetRWTexture2D("oceanProximity", oceanProximityTarget);
                    sdfShader.SetRWTexture2D("oceanCoastField", oceanCoastFieldStandIn);
                    sdfShader.SetFloat("oceanProximityReach",
                        MathF.Max(oceanForProximity?.oceanFoamShoreDepthM ?? 2f, 0.1f));
                    sdfShader.SetStructuredBuffer("lights", lightsBuffer);
                    sdfShader.SetBuffer("textureData", textureBuffer!);
                    sdfShader.SetStructuredBuffer("textureMetadata", textureMetaBuffer!);
                    sdfShader.SetBuffer("terrainHeightData", terrainHeightBuffer!);
                    sdfShader.SetBuffer("terrainChunkInfo", terrainChunkInfoBuffer!);
                    sdfShader.SetStructuredBuffer("terrainMetadata", terrainMetadataBuffer!);
                    sdfShader.SetBuffer("terrainTraversalGrid", terrainTraversalGridBuffer!);
                    sdfShader.SetStructuredBuffer("dsdfNodes", dsdfNodeBuffer!);
                    sdfShader.SetStructuredBuffer("dsdfChains", dsdfChainBuffer!);
                    sdfShader.SetStructuredBuffer("dsdfMaterials", dsdfMaterialBuffer!);
                    sdfShader.SetStructuredBuffer("dsdfUnionNodes", dsdfUnionNodeBuffer!);
                    if (timedCapture is not null)
                    {
                        // Debug-only timed path: record the SDF dispatch sequence into one
                        // command list with a D3D12 timestamp query before and after every
                        // kernel. GpuTiming is null in normal rendering, so the production
                        // path below is untouched.
                        DivisionCommandList? timedList = Context!.DirectQueue.CreateCommandList();
                        void TimedKernel(string name, int slot)
                        {
                            int kernel = sdfShader.FindKernel(name);
                            if (kernel < 0) return;
                            timedCapture.BeginKernel(timedList!.Native, slot);
                            sdfShader.Dispatch2D(timedList, kernel, dispatchWidth, dispatchHeight);
                            timedCapture.EndKernel(timedList.Native, slot);
                        }

                        try
                        {
                            if (ctssEnabled)
                                TimedKernel("ExecuteEdge", GpuTimingCapture.SlotExecuteEdge);

                            TimedKernel("Execute", GpuTimingCapture.SlotExecute);

                            // CTSS SER has a static enable switch; when it is off the shader
                            // returns immediately, so skip the dispatch (and its timing slot).
                            if (ctssEnabled && CtssSerEnabled)
                                TimedKernel("ExecuteSer", GpuTimingCapture.SlotExecuteSer);

                            if (runReflection)
                                TimedKernel("ExecuteReflection", GpuTimingCapture.SlotExecuteReflection);
                            if (runRefraction)
                                TimedKernel("ExecuteRefraction", GpuTimingCapture.SlotExecuteRefraction);

                            if (debugKernelNeeded)
                                TimedKernel("ExecuteDebug", GpuTimingCapture.SlotExecuteDebug);
                        }
                        finally
                        {
                            if (timedList is not null)
                            {
                                timedCapture.FinishFrameQueries(timedList.Native);
                                DivisionCommandList closing = timedList;
                                timedList = null;
                                closing.Submit();
                                closing.Dispose();
                            }
                        }
                    }
                    else
                    {
                        if (ctssEnabled)
                            sdfShader.Dispatch2D(sdfShader.FindKernel("ExecuteEdge"), dispatchWidth, dispatchHeight);
                        // Three passes over the same bindings, in order: the primary trace
                        // writes the G-buffer (colour, depth/normals, material, ids), the
                        // reflection and refraction kernels read that G-buffer back and trace
                        // their own rays. Each kernel compiles on its own and the smaller
                        // kernels cache and compile in parallel with the primary.
                        sdfShader.Dispatch2D(sdfShader.FindKernel("Execute"), dispatchWidth, dispatchHeight);

                        // CTSS resolves its reconstructed silhouettes in two follow-up kernels:
                        // the background side of a partially covered pixel, then sub-pixel edge
                        // reconstruction for internal edges. They are separate kernels so the
                        // primary kernel keeps a single inlined shading graph.
                        if (ctssEnabled && CtssSerEnabled)
                        {
                            int serKernel = sdfShader.FindKernel("ExecuteSer");
                            if (serKernel >= 0)
                                sdfShader.Dispatch2D(serKernel, dispatchWidth, dispatchHeight);
                        }

                        // Gated so a shader compiled from an older HLSL dump (see
                        // DIVISION_SHADER_HLSL_OVERRIDE) can still be dispatched.
                        if (runReflection)
                        {
                            int reflectionKernel = sdfShader.FindKernel("ExecuteReflection");
                            if (reflectionKernel >= 0)
                                sdfShader.Dispatch2D(reflectionKernel, dispatchWidth, dispatchHeight);
                        }
                        if (runRefraction)
                        {
                            int refractionKernel = sdfShader.FindKernel("ExecuteRefraction");
                            if (refractionKernel >= 0)
                                sdfShader.Dispatch2D(refractionKernel, dispatchWidth, dispatchHeight);
                        }
                        if (debugKernelNeeded)
                        {
                            int debugKernel = sdfShader.FindKernel("ExecuteDebug");
                            if (debugKernel >= 0)
                                sdfShader.Dispatch2D(debugKernel, dispatchWidth, dispatchHeight);
                        }
                    }
                    // Ocean surface pass: the only hook, immediately after the SDF
                    // dispatch block and before sky detail. The rebuilt world-space
                    // spectral ocean pass owns the gate; the legacy ocean pipeline is no longer called.
                    RunOceanSeascapeSurface(worldDTO, texWidth, texHeight, cameraJitter, frameIndex, timedCapture);
                    // Ocean Fluid liquid surface: a bounded sphere-traced particle SDF
                    // written into the same G-buffer after the ocean and before SkyDetail,
                    // so clouds/aerial/sun shafts/denoise/TAA treat it as water geometry.
                    // It snapshots the ocean G-buffer first and depth-tests against it.
                    RunOceanFluidSurface(worldDTO, texWidth, texHeight, cameraJitter, frameIndex, timedCapture);
                    bool orbitalView = IsOrbitalView(worldDTO);
                    if (orbitalView && CurrentDebugMode == DebugMode.None)
                    {
                        atmosphereDetailApplied = RunOrbitalSky(worldDTO, texWidth, texHeight, frameIndex, timedCapture);
                    }
                    else if (worldDTO.skyType == (int)Components.Environment.SkyType.Procedural &&
                        CurrentDebugMode == DebugMode.None && !ctssDebugView &&
                        OceanDebugView == 0 && !OceanFluidAovActive)
                    {
                        atmosphereDetailApplied = RunSkyDetailComposite(worldDTO, texWidth, texHeight, cameraJitter, frameIndex, timedCapture);
                        if (atmosphereDetailApplied)
                            sunShaftsApplied = RunSunShafts(worldDTO, texWidth, texHeight, timedCapture);
                    }
                    // Fire/smoke composites over the finished linear scene after sky/clouds and
                    // sun shafts, before denoise/ACES resolve. The trace and depth-aware resolve
                    // write a separate full-width target; DenoiseResolve reads it as inputColor.
                    if (!orbitalView && CurrentDebugMode == DebugMode.None && !ctssDebugView &&
                        OceanDebugView == 0 && !OceanFluidAovActive)
                    {
                        RWTexture2D<float4>? fluidInput = sunShaftsApplied ? sunShaftTex
                            : atmosphereDetailApplied ? atmosphereCompositeTex : renderTex;
                        fluidCompositeApplied = RunFluidComposite(worldDTO, texWidth, texHeight, cameraJitter,
                            frameIndex, fluidInput, timedCapture);
                    }
                    profileSdfEnd = frameProfileEnabled ? Stopwatch.GetTimestamp() : 0;
                }

                RWTexture2D<float4>? currentTexture = atmosphereDetailApplied ? atmosphereCompositeTex : renderTex;
                if (sunShaftsApplied) currentTexture = sunShaftTex;
                if (fluidCompositeApplied && fluidCompositeTex != null) currentTexture = fluidCompositeTex;
                #region postProcessing

                // The camera was resolved before the frame targets were created (it also
                // decides whether the denoiser targets are needed).

                // Resolve (and optionally denoise) the frame. The SDF pass wrote three
                // linear radiance terms into separate targets; the filter ping-pongs the
                // two secondary terms and the resolve adds them back to the base and
                // applies the tonemapper. The resolve always runs, so a frame with the
                // denoiser disabled is tonemapped exactly once, as it always was.
                if (CurrentDebugMode == DebugMode.None && !ctssDebugView &&
                    renderCamera is { } postCamera &&
                    renderTex != null && postProcessTex != null &&
                    reflectionTex != null && refractionTex != null &&
                    materialTex != null && depthNormalsTex != null &&
                    objectIdBuffer != null && kernelBuffer != null)
                {
                    lock (SyncLock)
                    {
                        // Start at the unfiltered radiance the SDF pass wrote. When the
                        // denoiser is off these stay bound all the way to the resolve,
                        // which then reproduces the tonemapped SDF frame bit for bit.
                        RWTexture2D<float4> filteredReflection = reflectionTex;
                        RWTexture2D<float4> filteredRefraction = refractionTex;

                        // The filter targets are only allocated while denoising is on; the
                        // resolve below must still run when they are absent.
                        bool spatialDenoise = postCamera.enableDenoise && postCamera.denoiseStrength > 0f &&
                            reflectionA != null && reflectionB != null &&
                            refractionA != null && refractionB != null && denoiseScratch != null;
                        if (spatialDenoise) TimedSectionBegin(timedCapture, GpuTimingCapture.SlotDenoiseSpatial);
                        if (spatialDenoise)
                        {
                            DivisionShader denoise = GetShader(typeof(UnifiedDenoiseShader));
                            denoise.SetFloat("width", texWidth);
                            denoise.SetFloat("height", texHeight);
                            denoise.SetFloat("strength", math.clamp(postCamera.denoiseStrength, 0f, 1f));
                            denoise.SetTexture2D("depthNormals", depthNormalsTex);
                            denoise.SetTexture2D("materialBuffer", materialTex);
                            denoise.SetBuffer("objectIdBuffer", objectIdBuffer);
                            denoise.SetBuffer("kernelBuffer", kernelBuffer);
                            int kernel = denoise.FindKernel("Execute");

                            // Each channel owns its own ping-pong pair, so every dispatch
                            // writes exactly one texture. (Binding both outputs to the same
                            // resource made the unselected channel's write race the filtered
                            // one, which zeroed reflections whenever the copy landed last.)
                            int reflectionPasses = math.clamp(postCamera.denoisePasses, 1, 6);
                            // Extra passes reuse the 1/2/4-pixel steps instead of doubling past
                            // them: repeated averaging inside a bounded support removes noise
                            // without smearing the reflected environment across half the object.
                            int[] reflectionSteps = [1, 1, 2, 4, 4, 8];
                            int reflectionStepIndex = 0;
                            RWTexture2D<float4> reflectionSource = reflectionTex;
                            RWTexture2D<float4> reflectionTarget = reflectionA!; // spatialDenoise checked them
                            RWTexture2D<float4> reflectionSpare = reflectionB!;

                            // A-trous wavelet passes for reflections: steps 1, 2, 4, 4, ...
                            // The per-pixel roughness gate inside the shader means a smooth
                            // surface only takes the first scale or two (sharp mirror),
                            // while a semi-rough surface blends in the wider scales.
                            for (int i = 0; i < reflectionPasses; i++)
                            {
                                denoise.SetInt("stepSize",
                                    reflectionSteps[math.min(reflectionStepIndex, reflectionSteps.Length - 1)]);
                                denoise.SetInt("passIndex", i);
                                denoise.SetInt("filterRefraction", 0);
                                denoise.SetTexture2D("inputReflection", reflectionSource);
                                denoise.SetTexture2D("inputRefraction", refractionTex);
                                denoise.SetRWTexture2D("outputReflection", reflectionTarget);
                                denoise.SetRWTexture2D("outputRefraction", denoiseScratch!);
                                denoise.Dispatch2D(kernel, texWidth, texHeight);

                                reflectionSource = reflectionTarget;
                                (reflectionTarget, reflectionSpare) = (reflectionSpare, reflectionTarget);
                                reflectionStepIndex++;
                            }
                            filteredReflection = reflectionSource;

                            // Frost passes for rough refraction. The steps are deliberately
                            // wider than the reflection cascade: frosted glass is a large
                            // screen-space blur, and no refraction ray is traced again.
                            int refractionPasses = math.clamp(postCamera.refractionDenoisePasses, 1, 4);
                            int[] frostSteps = [2, 2, 5, 10];
                            RWTexture2D<float4> refractionSource = refractionTex;
                            RWTexture2D<float4> refractionTarget = refractionA!; // spatialDenoise checked them
                            RWTexture2D<float4> refractionSpare = refractionB!;
                            for (int i = 0; i < refractionPasses; i++)
                            {
                                denoise.SetInt("stepSize", frostSteps[math.min(i, frostSteps.Length - 1)]);
                                denoise.SetInt("passIndex", i);
                                denoise.SetInt("filterRefraction", 1);
                                denoise.SetTexture2D("inputReflection", filteredReflection);
                                denoise.SetTexture2D("inputRefraction", refractionSource);
                                // Neither input is the scratch, so the unselected output can
                                // be bound without aliasing a resource this dispatch reads.
                                denoise.SetRWTexture2D("outputReflection", denoiseScratch!);
                                denoise.SetRWTexture2D("outputRefraction", refractionTarget);
                                denoise.Dispatch2D(kernel, texWidth, texHeight);

                                refractionSource = refractionTarget;
                                (refractionTarget, refractionSpare) = (refractionSpare, refractionTarget);
                            }
                            filteredRefraction = refractionSource;
                        }
                        if (spatialDenoise) TimedSectionEnd(timedCapture, GpuTimingCapture.SlotDenoiseSpatial);

                        // Temporal accumulation. The spatial filter has a small per-frame
                        // residual; reprojecting and blending the previous frame removes it
                        // without the old denoiser's spatial blur, so reflections stay both
                        // detailed and stable.
                        CameraFrame frame = new CameraFrame
                        {
                            position = worldDTO.cameraOrigin,
                            forward = worldDTO.camForward,
                            right = worldDTO.camRight,
                            up = worldDTO.camUp,
                            screenDist = worldDTO.camScreenDist,
                            aspect = texWidth / (float)texHeight,
                            nearPlane = worldDTO.nearPlane,
                            farPlane = worldDTO.farPlane,
                        };

                        // Switching cameras invalidates the accumulated radiance even when
                        // the depth buffer happens to line up.
                        if (!ReferenceEquals(renderCamera, lastRenderCamera))
                            ResetDenoiseHistory();
                        lastRenderCamera = renderCamera;

                        bool cameraJump = hasPreviousCameraFrame &&
                            (math.length(frame.position - previousCameraFrame.position) > 1f ||
                             math.dot(frame.forward, previousCameraFrame.forward) < 0.98f ||
                             math.abs(frame.screenDist - previousCameraFrame.screenDist) > 0.01f ||
                             math.abs(frame.aspect - previousCameraFrame.aspect) > 1e-4f);
                        bool temporalHistoryValid = denoiseHistoryReady && hasPreviousCameraFrame && !cameraJump;
                        bool temporalRan = false;

                        if (postCamera.enableDenoise && postCamera.denoiseStrength > 0f &&
                            postCamera.enableTemporalDenoise &&
                            historyReflectionA != null && historyReflectionB != null &&
                            historyRefractionA != null && historyRefractionB != null &&
                            prevDepthNormalsTex != null && depthNormalsTex != null)
                        {
                            DivisionShader temporal = GetShader(typeof(TemporalDenoiseShader));
                            temporal.SetFloat("width", texWidth);
                            temporal.SetFloat("height", texHeight);
                            temporal.SetInt("checkerboard", CheckerboardRenderingEnabled ? 1 : 0);
                            temporal.SetInt("framePass", frameIndex & 1);
                            temporal.SetInt("historyValid", temporalHistoryValid ? 1 : 0);
                            temporal.SetFloat("temporalAlpha",
                                math.clamp(postCamera.denoiseTemporalWeight, 0.02f, 0.5f));
                            temporal.SetFloat("maxTemporalAlpha", 0.5f);
                            temporal.SetFloat("depthTolerance", 0.03f);
                            temporal.SetFloat("normalTolerance", 0.9f);
                            temporal.SetVector("cameraPosition", frame.position);
                            temporal.SetVector("cameraForward", frame.forward);
                            temporal.SetVector("cameraRight", frame.right);
                            temporal.SetVector("cameraUp", frame.up);
                            temporal.SetFloat("camScreenDist", frame.screenDist);
                            temporal.SetFloat("aspect", frame.aspect);
                            temporal.SetFloat("nearPlane", frame.nearPlane);
                            temporal.SetFloat("farPlane", frame.farPlane);
                            temporal.SetVector("prevCameraPosition", previousCameraFrame.position);
                            temporal.SetVector("prevCameraForward", previousCameraFrame.forward);
                            temporal.SetVector("prevCameraRight", previousCameraFrame.right);
                            temporal.SetVector("prevCameraUp", previousCameraFrame.up);
                            temporal.SetFloat("prevCamScreenDist", previousCameraFrame.screenDist);
                            temporal.SetFloat("prevAspect", previousCameraFrame.aspect);
                            temporal.SetFloat("prevNearPlane", previousCameraFrame.nearPlane);
                            temporal.SetFloat("prevFarPlane", previousCameraFrame.farPlane);
                            temporal.SetTexture2D("currentReflection", filteredReflection);
                            temporal.SetTexture2D("currentRefraction", filteredRefraction);

                            RWTexture2D<float4> historyReadReflection = denoiseHistoryFlip
                                ? historyReflectionB : historyReflectionA;
                            RWTexture2D<float4> historyWriteReflection = denoiseHistoryFlip
                                ? historyReflectionA : historyReflectionB;
                            RWTexture2D<float4> historyReadRefraction = denoiseHistoryFlip
                                ? historyRefractionB : historyRefractionA;
                            RWTexture2D<float4> historyWriteRefraction = denoiseHistoryFlip
                                ? historyRefractionA : historyRefractionB;

                            temporal.SetTexture2D("historyReflection", historyReadReflection);
                            temporal.SetTexture2D("historyRefraction", historyReadRefraction);
                            temporal.SetTexture2D("depthNormals", depthNormalsTex);
                            temporal.SetTexture2D("prevDepthNormals", prevDepthNormalsTex);
                            temporal.SetBuffer("objectIdBuffer", objectIdBuffer);
                            temporal.SetTexture2D("materialBuffer", materialTex);
                            temporal.SetRWTexture2D("outputReflection", historyWriteReflection);
                            temporal.SetRWTexture2D("outputRefraction", historyWriteRefraction);
                            TimedDispatch2D(timedCapture, temporal, temporal.FindKernel("Execute"),
                                texWidth, texHeight, GpuTimingCapture.SlotDenoiseTemporal);

                            if (!temporalDenoiseReported)
                            {
                                temporalDenoiseReported = true;
                                Debug.Info($"Renderer: temporal denoise active (alpha={postCamera.denoiseTemporalWeight:F2}, " +
                                           $"checkerboard={CheckerboardRenderingEnabled}, " +
                                           $"history={(temporalHistoryValid ? "valid" : "first frame")})");
                            }

                            filteredReflection = historyWriteReflection;
                            filteredRefraction = historyWriteRefraction;
                            denoiseHistoryFlip = !denoiseHistoryFlip;
                            denoiseHistoryReady = true;
                            temporalRan = true;

                            // The temporal shader read the old depth; now record this frame's.
                            depthNormalsTex.CopyTo(prevDepthNormalsTex);
                        }

                        if (!temporalRan) denoiseHistoryReady = false;

                        previousCameraFrame = frame;
                        hasPreviousCameraFrame = true;

                        DivisionShader resolve = GetShader(typeof(DenoiseResolveShader));
                        resolve.SetFloat("width", texWidth);
                        resolve.SetFloat("height", texHeight);
                        resolve.SetInt("enableAces",
                            (renderPostProcess?.enableAcesTonemapper ?? (worldDTO.enableAces == 1)) ? 1 : 0);
                        // Fluid diagnostic AOVs are already display-referred and bypass ACES
                        // through the resolve's base-only channel, like the ocean debug maps.
                        resolve.SetInt("channel", fluidCompositeApplied && fluidDebugCompositeActive ? 3 : DenoiseChannelDebug);
                        resolve.SetTexture2D("inputColor", currentTexture!);
                        resolve.SetTexture2D("reflection", filteredReflection);
                        resolve.SetTexture2D("refraction", filteredRefraction);
                        resolve.SetRWTexture2D("outputTexture", postProcessTex);
                        TimedDispatch2D(timedCapture, resolve, resolve.FindKernel("Execute"),
                            texWidth, texHeight, GpuTimingCapture.SlotDenoiseResolve);

                        currentTexture = postProcessTex;
                    }
                }

                // Custom post-process components are ordinary ECS components on the
                // camera entity, but they are deliberately presented and ordered inside
                // the PostProcessing inspector rather than as separate cards.
                List<CustomPostProcessComponent> customEffects =
                    CollectCustomPostEffects(RenderActiveWorld ?? boundWorld, renderCameraEntityId);

                // Post-processing: depth of field, FXAA and the colour effects all run
                // on DivisionCompute, in the same order the ComputeSharp pipeline used.
                // Custom effects run after the built-in chain.
                if (renderCamera is not null && renderPostProcess is not null &&
                    CurrentDebugMode == DebugMode.None &&
                    (DivisionPostProcess.HasAnyEffect(renderPostProcess, renderCamera) || customEffects.Count > 0))
                {
                    // Temporal passes reproject through the camera basis the SDF pass used.
                    CameraFrame postView = new()
                    {
                        position = worldDTO.cameraOrigin,
                        forward = worldDTO.camForward,
                        right = worldDTO.camRight,
                        up = worldDTO.camUp,
                        screenDist = worldDTO.camScreenDist,
                        aspect = texWidth / (float)texHeight,
                        nearPlane = worldDTO.nearPlane,
                        farPlane = worldDTO.farPlane,
                    };
                    TimedSectionBegin(timedCapture, GpuTimingCapture.SlotPostChain);
                    currentTexture = RunDivisionPostProcess(renderPostProcess, renderCamera, texWidth, texHeight,
                        currentTexture, depthNormalsTex, customEffects, postView, cameraJitter, frameIndex,
                        taaActive);
                    TimedSectionEnd(timedCapture, GpuTimingCapture.SlotPostChain);
                }

                #endregion postProcessing
                #region handlesAndIcons

                // Editor grid. It shares the handles overlay: one analytic full-screen
                // pass draws the whole plane (minor/major lines, axis colours, distance
                // fade) and depth-tests it against the SDF pass so geometry occludes it.
                if (editorGridPlane.HasValue && depthNormalsTex != null && currentTexture != null)
                {
                    lock (SyncLock)
                    {
                        DivisionShader gridShader = GetShader(typeof(EditorGridShader));
                        gridShader.SetFloat("width", texWidth);
                        gridShader.SetFloat("height", texHeight);
                        gridShader.SetFloat("aspect", texWidth / (float)texHeight);
                        gridShader.SetFloat("camScreenDist", worldDTO.camScreenDist);
                        gridShader.SetVector("cameraOrigin", worldDTO.cameraOrigin);
                        gridShader.SetVector("camForward", worldDTO.camForward);
                        gridShader.SetVector("camRight", worldDTO.camRight);
                        gridShader.SetVector("camUp", worldDTO.camUp);
                        gridShader.SetFloat("nearPlane", worldDTO.nearPlane);
                        gridShader.SetFloat("farPlane", worldDTO.farPlane);
                        gridShader.SetInt("gridPlane", (int)editorGridPlane.Value);
                        gridShader.SetFloat("cellSize", editorGridCellSize);
                        gridShader.SetFloat("opacity", 1.0f);
                        gridShader.SetTexture2D("depthNormals", depthNormalsTex!);
                        gridShader.SetRWTexture2D("renderTexture", currentTexture!);
                        gridShader.Dispatch2D(gridShader.FindKernel("Execute"), texWidth, texHeight);
                    }
                }

                // Editor handles and the optional SDF bounding-box overlay. Both live in one
                // shader so a frame pays for one full-screen dispatch, not one per box.
                bool drawSelectionHandles = editorHandlePosition.HasValue;
                bool drawBoundingBoxes = ShowBoundingBoxes && sceneObjectCount > 0;
                if ((drawSelectionHandles || drawBoundingBoxes) && sdfObjBuffer != null)
                {
                    lock (SyncLock)
                    {
                        DivisionShader handleShader = GetShader(typeof(EditorHandleShader));
                        handleShader.SetFloat("width", texWidth);
                        handleShader.SetFloat("height", texHeight);
                        handleShader.SetFloat("aspect", texWidth / (float)texHeight);
                        handleShader.SetFloat("camScreenDist", worldDTO.camScreenDist);
                        handleShader.SetVector("cameraOrigin", worldDTO.cameraOrigin);
                        handleShader.SetVector("camForward", worldDTO.camForward);
                        handleShader.SetVector("camRight", worldDTO.camRight);
                        handleShader.SetVector("camUp", worldDTO.camUp);
                        handleShader.SetVector("handlePosition", editorHandlePosition ?? worldDTO.cameraOrigin);
                        handleShader.SetFloat("handleScale", editorHandleScale);
                        handleShader.SetUInt("hoveredHandle", currentHoveredHandle);
                        handleShader.SetInt("drawHandles", drawSelectionHandles ? 1 : 0);
                        handleShader.SetInt("boundingBoxCount", drawBoundingBoxes ? sceneObjectCount : 0);
                        handleShader.SetStructuredBuffer("sdfObjects", sdfObjBuffer!);
                        handleShader.SetStructuredBuffer("dsdfLeafBounds", sdfLeafBoundsBuffer!);
                        handleShader.SetStructuredBuffer("terrainMetadata", terrainMetadataBuffer!);
                        handleShader.SetRWTexture2D("renderTexture", currentTexture!);
                        handleShader.SetRWBuffer("handleIdBuffer", handleIdBuffer!);
                        handleShader.Dispatch2D(handleShader.FindKernel("Execute"), texWidth, texHeight);
                    }
                }

                // Editor Icons. The ID buffer is cleared before drawing because each
                // icon pass only writes the pixels it covers: without the clear, an
                // icon that moved or was hidden would leave pickable IDs behind.
                if (iconIdBuffer != null)
                {
                    lock (SyncLock)
                    {
                        // Snapshot the slot table for this frame: the icon pass and the ID
                        // readback must map icon slots to entities through the same records,
                        // even if the UI thread rebuilds iconRecords before the readback lands.
                        IconRecord[] iconsThisFrame = iconRecords.Count > 0 ? [.. iconRecords] : [];
                        frameIconRecords = iconsThisFrame;
                        bool hasIcons = iconsThisFrame.Length > 0;
                        if (hasIcons || iconIdsDirty)
                        {
                            DivisionShader iconClearShader = GetShader(typeof(IconIdClearShader));
                            iconClearShader.SetFloat("width", texWidth);
                            iconClearShader.SetFloat("height", texHeight);
                            iconClearShader.SetRWBuffer("iconIdBuffer", iconIdBuffer);
                            iconClearShader.Dispatch2D(iconClearShader.FindKernel("Execute"), texWidth, texHeight);
                            iconIdsDirty = false;
                        }

                        if (hasIcons)
                        {
                            for (int iconSlot = 0; iconSlot < iconsThisFrame.Length; iconSlot++)
                            {
                                IconRecord iconRecord = iconsThisFrame[iconSlot];
                                DivisionShader iconShader = GetShader(typeof(IconShader));
                                iconShader.SetFloat("width", texWidth);
                                iconShader.SetFloat("height", texHeight);
                                iconShader.SetFloat("aspect", texWidth / (float)texHeight);
                                iconShader.SetFloat("camScreenDist", worldDTO.camScreenDist);
                                iconShader.SetVector("cameraOrigin", worldDTO.cameraOrigin);
                                iconShader.SetVector("camForward", worldDTO.camForward);
                                iconShader.SetVector("camRight", worldDTO.camRight);
                                iconShader.SetVector("camUp", worldDTO.camUp);
                                iconShader.SetVector("iconPosition", iconRecord.Position);
                                iconShader.SetUInt("iconType", (uint)iconRecord.IconType);
                                iconShader.SetVector("lightDirection", iconRecord.Direction);
                                // The shader adds +1 before writing; passing the slot makes
                                // the readback independent of world-local entity IDs.
                                iconShader.SetUInt("entityId", (uint)iconSlot);
                                iconShader.SetRWTexture2D("renderTexture", currentTexture!);
                                iconShader.SetRWBuffer("iconIdBuffer", iconIdBuffer!);
                                iconShader.Dispatch2D(iconShader.FindKernel("Execute"), texWidth, texHeight);
                            }
                            iconIdsDirty = true;
                        }
                    }
                }

                #endregion handlesAndIcons

                // Resolve any timestamp queries recorded after the SDF batch (sky
                // detail, sun shafts, denoise) before the colour readback synchronises the GPU.
                if (timedCapture is not null) timedCapture.FlushQueries(Context!);

                profilePostEnd = frameProfileEnabled ? Stopwatch.GetTimestamp() : 0;
                // Copy the final colour (OpenGL display / editor view) back every frame. The
                // depth+normal buffer is only needed by DOF autofocus when it is enabled;
                // reading it unconditionally cost an extra full-frame GPU->CPU sync.
                if (timedCapture is not null) TimedSectionBegin(timedCapture, GpuTimingCapture.SlotReadback);
                if (depthReadbackRequested)
                {
                    depthReadbackRequested = false;
                    depthNormalsTex?.GetData(DepthNormalPixels!);
                }
                if (asyncColorReadback)
                {
                    // Consume frame N-1's copy into Pixels, then enqueue frame N's
                    // copy into the same persistent staging buffer. The consume wait is the only
                    // blocking point: it waits for frame N-1's copy fence, which was submitted a
                    // full frame earlier and overlaps frame N's GPU execution. Pixels therefore
                    // holds frame N-1 (one frame of latency).
                    if (!skipColorReadbackForBenchmark && currentTexture is not null)
                    {
                        if (colorReadback is not null && (colorReadback.Width != texWidth || colorReadback.Height != texHeight))
                        {
                            // Resize drains the old-size pending copy and invalidates its token;
                            // this frame has no N-1 at the new size, so it is not displayed.
                            colorReadback.Resize(texWidth, texHeight);
                        }
                        colorReadback ??= new TextureReadback<float4>(Context!, texWidth, texHeight);
                        if (TryConsumePendingColorReadback(texWidth, texHeight, out ReadbackTiming consumeTiming))
                        {
                            readbackWaitMs = consumeTiming.WaitMs;
                            readbackCopyOutMs = consumeTiming.CopyOutMs;
                            readbackConsumeMs = consumeTiming.WaitMs + consumeTiming.CopyOutMs;
                            colorReadbackFresh = true;
                        }
                        _ = colorReadback.Enqueue(currentTexture);
                        readbackRecordMs = colorReadback.LastTiming.CopyRecordMs;
                    }
                    else
                    {
                        colorReadback?.Drain();
                    }
                }
                else
                {
                    // Synchronous path (shot / --fixed-frame / RenderFixedFrames /
                    // frameRendered / RenderSingleFrame / offscreen tests / PresentToGL and
                    // --readback sync): unchanged GetData. Drop any async token from an
                    // earlier mode first.
                    colorReadback?.Drain();
                    if (!skipColorReadbackForBenchmark)
                    {
                        Stopwatch readbackStopwatch = Stopwatch.StartNew();
                        currentTexture?.GetData(Pixels!);
                        readbackStopwatch.Stop();
                        readbackConsumeMs = readbackStopwatch.Elapsed.TotalMilliseconds;
                    }
                    colorReadbackFresh = true;
                }
                if (timedCapture is not null)
                {
                    TimedSectionEnd(timedCapture, GpuTimingCapture.SlotReadback);
                    timedCapture.FlushQueries(Context!);
                }

                // The editor ID buffers only drive picking. They are read back when the
                // editor asks for them (a click, or the pointer moving over the render
                // view) instead of every frame; offscreen renders keep the eager readback
                // because the CLI tests inspect the IDs. At 4K the three buffers are
                // 16 B/px, i.e. ~133 MB of copy per frame that on-demand readback avoids.
                bool requestedIdReadback;
                lock (idReadbackGate)
                {
                    requestedIdReadback = idReadbackRequested;
                    idReadbackRequested = false;
                }
                if (requestedIdReadback)
                {
                    // A UI-requested readback publishes a fresh snapshot array; readers
                    // capture it atomically so the copy can never tear their pixel.
                    ReadIdBuffersSnapshot(frameSequence);
                }
                else if (offscreenRendering && ReadIdsOnOffscreen)
                {
                    // Eager offscreen readback keeps updating the published arrays in place:
                    // the CLI tests capture those references once and read them after each
                    // frame on the same thread.
                    ReadIdBuffersInPlace(frameSequence);
                }
                if (frameProfileEnabled)
                {
                    long profileEnd = Stopwatch.GetTimestamp();
                    Debug.Info($"Renderer frame profile: app={Stopwatch.GetElapsedTime(profileStart, profileAppEnd).TotalMilliseconds:F1} ms, " +
                               $"targets={Stopwatch.GetElapsedTime(profileAppEnd, profileTargetsEnd).TotalMilliseconds:F1} ms, " +
                               $"obj={Stopwatch.GetElapsedTime(profileTargetsEnd, profileObjEnd).TotalMilliseconds:F1} ms, " +
                               $"lights={Stopwatch.GetElapsedTime(profileObjEnd, profileLightsEnd).TotalMilliseconds:F1} ms, " +
                               $"texture={Stopwatch.GetElapsedTime(profileLightsEnd, profileTextureEnd).TotalMilliseconds:F1} ms, " +
                               $"terrain={Stopwatch.GetElapsedTime(profileTextureEnd, profileBuffersEnd).TotalMilliseconds:F1} ms, " +
                               $"rebuildTerrain={rebuildTerrainBuffer}, heights={TerrainSystem.AllTerrainData?.Length ?? -1}, " +
                               $"chunks={TerrainSystem.AllTerrainChunkInfo?.Length ?? -1}, metas={TerrainSystem.AllTerrainMetadata?.Length ?? -1}, " +
                               $"terrainRebuilt={profileTerrainRebuilt}, " +
                               $"scratch={terrainUploadScratch.Count}/{terrainUploadScratch.Sum(range => range.Count)}, " +
                               $"prep={Stopwatch.GetElapsedTime(profileBuffersEnd, profileSetupEnd).TotalMilliseconds:F1} ms, " +
                               $"sdf={Stopwatch.GetElapsedTime(profileSetupEnd, profileSdfEnd).TotalMilliseconds:F1} ms, " +
                               $"post={Stopwatch.GetElapsedTime(profileSdfEnd, profilePostEnd).TotalMilliseconds:F1} ms, " +
                               $"readback={Stopwatch.GetElapsedTime(profilePostEnd, profileEnd).TotalMilliseconds:F1} ms, " +
                               $"total={Stopwatch.GetElapsedTime(profileStart, profileEnd).TotalMilliseconds:F1} ms");
                }

                // Mark the frame complete after its readback, so HasIdReadback is true only
                // when the published ID buffers belong to the most recently completed frame.
                lock (idReadbackGate) renderedFrame = frameSequence;
            }
            catch (ObjectDisposedException ex)
            {
                Debug.Warning($"Renderer: Object disposed during rendering", ex);
                _ = CleanupResources();
                return;
            }
            catch (InvalidOperationException ex)
            {
                Debug.Error($"Renderer: Invalid operation during DivisionCompute execution", ex);

                // Drop everything that belonged to the failing device before swapping it in:
                // otherwise the next frame re-binds shaders and textures from the dead device
                // and throws again, which used to create one new device per frame. Tear down
                // in the safe order (resources and static caches while the context is alive,
                // then the context) and let EnsureContext re-subscribe DeviceLost.
                lock (SyncLock)
                {
                    TearDownDevice(disposeInputContext: false);

                    try
                    {
                        EnsureContext();
                        Debug.Info("Renderer: recreated the DivisionCompute device");
                    }
                    catch (Exception createEx)
                    {
                        Debug.Error("Renderer: could not recreate the DivisionCompute device", createEx);
                        deviceLost = true;
                    }
                }
                return;
            }
            catch (ArgumentOutOfRangeException ex) when (ex.Message.Contains("upload ring", StringComparison.Ordinal))
            {
                // Backstop for a single non-chunked allocation that does not fit in the ring
                // (for example shader uniform or work-graph data). Buffer and texture
                // uploads are chunked by DivisionCompute, so they no longer hit this path.
                // Keep the renderer and context alive and report the setting to raise.
                LogUploadRingOverflow("unexpected",
                    $"Renderer: a GPU upload allocation does not fit in the {Context?.Options.UploadRingSizeInBytes / (1024 * 1024)} MB " +
                    "DivisionCompute upload ring. Raise DIVISION_COMPUTE_UPLOAD_RING_MB (for example 1024) and " +
                    "restart; skipping this frame until the data fits.", ex);
                return;
            }

            FramesRendered++;

            // Development hook: simulate a device loss after a fixed number of frames to
            // exercise teardown ordering, static cache release and DeviceLost re-subscription
            // without removing the real device. Recovery runs at the start of the next frame.
            if (simulateDeviceLossAfterFrames > 0 && FramesRendered == simulateDeviceLossAfterFrames)
            {
                deviceLost = true;
                Debug.Warning($"Renderer: DIVISION_SIMULATE_DEVICE_LOSS active - simulating device loss after " +
                              $"{FramesRendered} frame(s); recovery runs at the start of the next frame");
            }

            // Push final texture to OpenGL
            if (presentToGL) PresentToGL(texWidth, texHeight);
        }

        /// <summary>
        /// Gathers the enabled custom post-process components on the render camera and
        /// sorts them into chain order. Components remain ordinary ECS components; the
        /// PostProcessing custom editor is what presents them as one list.
        /// </summary>
        /// <remarks>
        /// The returned list is owned by the pipeline and reused next frame. The post
        /// stage consumes it synchronously; do not retain it.
        /// </remarks>
        private List<CustomPostProcessComponent> CollectCustomPostEffects(World? world, uint? entityId)
        {
            customEffectBuffer.Clear();
            if (world is null || entityId is not uint id) return customEffectBuffer;

            CustomPostProcessRegistry.EnsureInitialized();
            if (CustomPostProcessRegistry.EffectCount == 0) return customEffectBuffer;

            world.GetComponentsAssignableTo(id, customEffectBuffer);

            for (int i = customEffectBuffer.Count - 1; i >= 0; i--)
            {
                CustomPostProcessComponent effect = customEffectBuffer[i];
                if (!effect.enabled ||
                    !CustomPostProcessRegistry.IsCustomPostProcessComponent(effect.GetType()))
                {
                    customEffectBuffer.RemoveAt(i);
                }
            }

            if (customEffectBuffer.Count > 1)
                customEffectBuffer.Sort(CustomPostProcessRegistry.CompareEffects);

            return customEffectBuffer;
        }

        /// <summary>
        /// Creates a denoiser render target when it does not exist for the current frame
        /// size. The targets are recreated on resize together with the other frame textures.
        /// </summary>
        private void EnsureDenoiseTexture(ref RWTexture2D<float4>? texture, int width, int height)
        {
            if (texture != null && texture.Width == width && texture.Height == height) return;
            texture?.Dispose();
            texture = Context!.CreateRWTexture2D<float4>(width, height);
        }

        /// <summary>
        /// Releases the denoiser-only targets. Called while denoising is disabled so the
        /// ping-pong pairs and their temporal history do not stay resident for a session
        /// that never denoises. Idempotent.
        /// </summary>
        private void ReleaseDenoiseTargets()
        {
            if (reflectionA == null && reflectionB == null && refractionA == null &&
                refractionB == null && denoiseScratch == null && historyReflectionA == null &&
                historyReflectionB == null && historyRefractionA == null &&
                historyRefractionB == null && prevDepthNormalsTex == null)
                return;

            reflectionA?.Dispose();
            reflectionA = null;
            reflectionB?.Dispose();
            reflectionB = null;
            refractionA?.Dispose();
            refractionA = null;
            refractionB?.Dispose();
            refractionB = null;
            denoiseScratch?.Dispose();
            denoiseScratch = null;
            historyReflectionA?.Dispose();
            historyReflectionA = null;
            historyReflectionB?.Dispose();
            historyReflectionB = null;
            historyRefractionA?.Dispose();
            historyRefractionA = null;
            historyRefractionB?.Dispose();
            historyRefractionB = null;
            prevDepthNormalsTex?.Dispose();
            prevDepthNormalsTex = null;

            denoiseHistoryReady = false;
            hasPreviousCameraFrame = false;
        }

        /// <summary>
        /// The camera identity selected for the current frame. RenderFrame resolves it once
        /// before targets are created; anything that runs outside a frame (or before that
        /// point) falls back to the same shared selection.
        /// </summary>
        private SDFRenderSystem.FrameCamera? ResolveFrameCamera()
            => frameCameraResolved
                ? frameCamera
                : SDFRenderSystem.SelectFrameCamera(RenderActiveWorld ?? boundWorld);

        /// <summary>
        /// Returns the settings camera (optics, CTSS/AA and post-processing owner) of the
        /// frame's single camera identity. In the editor's editing view the editor camera is
        /// the view, while the enabled scene camera supplies the settings this returns.
        /// Run before frame targets are created because the denoiser targets are only
        /// allocated for frames that will actually denoise.
        /// </summary>
        private (Camera? Camera, PostProcessing? PostProcess, uint? EntityId) FindPostProcessCamera()
        {
            SDFRenderSystem.FrameCamera? selection = ResolveFrameCamera();
            if (selection is not { } camera) return (null, null, null);
            return (camera.SettingsCamera, camera.PostProcess, camera.SettingsEntityId);
        }

        /// <summary>
        /// Runs the DivisionCompute post-processing stage over the current frame and
        /// returns the GPU texture holding the result, so the editor overlays still
        /// draw on top of the processed image.
        /// </summary>
        /// <remarks>
        /// The stage shares the pipeline's device, so the frame never leaves the GPU:
        /// the SDF output texture goes straight in and the processed texture comes
        /// straight back out.
        /// </remarks>
        /// <returns>
        /// The texture holding the processed frame, or <paramref name="currentTexture"/>
        /// unchanged when the stage fails (the error is logged once).
        /// </returns>
        private RWTexture2D<float4>? RunDivisionPostProcess(
            PostProcessing postProcess,
            Camera camera,
            int texWidth,
            int texHeight,
            RWTexture2D<float4>? currentTexture,
            RWTexture2D<float4>? depthNormals,
            IReadOnlyList<CustomPostProcessComponent> customEffects,
            CameraFrame view,
            float2 frameJitter,
            int frameIndex,
            bool resolveTaa)
        {
            if (currentTexture == null) return currentTexture;

            // A failed post stage stays disabled: retrying it every frame would spam
            // the log and drop the frame anyway.
            if (divisionPostUnavailable) return currentTexture;

            try
            {
                if (divisionPostShadersStale)
                {
                    // ReloadShaders marks the stage's own shader cache stale. The render
                    // thread owns the stage, so the cache is cleared here, immediately
                    // before use, instead of on the reload thread while a post chain could
                    // still be dispatching. Targets and TAA history are deliberately kept.
                    divisionPostShadersStale = false;
                    divisionPostProcess?.ClearShaderCache();
                }
                divisionPostProcess ??= new DivisionPostProcess(Context!);

                // Depth is only required by DOF, but custom shaders may also declare
                // the optional depthNormals texture, so always pass it when it exists.
                bool needDepth = postProcess.enableDepthOfField && depthNormals != null;

                return divisionPostProcess.Process(
                    currentTexture,
                    depthNormals,
                    needDepth,
                    texWidth,
                    texHeight,
                    postProcess,
                    camera,
                    resolveTaa,
                    customEffects,
                    view,
                    frameJitter,
                    frameIndex);
            }
            catch (Exception ex)
            {
                Debug.Error("Renderer: DivisionCompute post-processing failed; effects are disabled", ex);
                divisionPostUnavailable = true;
                divisionPostProcess?.Dispose();
                divisionPostProcess = null;
                return currentTexture;
            }
        }

        private void ConvertPixelsToBgra(int w, int h)
        {
            if (Pixels == null) return;
            lock (embeddedBufferLock)
            {
                // Guard against Pixels having been reallocated at a different size mid-flight
                if (Pixels.Length != w * h) return;

                int needed = w * h * 4;
                if (embeddedBgraBuffer == null || embeddedBgraBuffer.Length != needed)
                    embeddedBgraBuffer = new byte[needed];

                Parallel.For(0, h, y =>
                {
                    int srcRowStart = (h - 1 - y) * w;
                    int dstRowStart = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        float4 p = Pixels[srcRowStart + x];
                        int o = (dstRowStart + x) * 4;
                        embeddedBgraBuffer[o + 0] = (byte)math.clamp(p.z * 255f, 0, 255);
                        embeddedBgraBuffer[o + 1] = (byte)math.clamp(p.y * 255f, 0, 255);
                        embeddedBgraBuffer[o + 2] = (byte)math.clamp(p.x * 255f, 0, 255);
                        embeddedBgraBuffer[o + 3] = 255;
                    }
                });

                // Record the actual dimensions this buffer holds
                embeddedBufferWidth = w;
                embeddedBufferHeight = h;
            }
        }

        /// <summary>
        /// Blits the latest converted frame into an already-locked, correctly-sized
        /// WriteableBitmap buffer. Returns false if sizes don't match (a resize is pending).
        /// </summary>
        public bool TryCopyEmbeddedFrame(IntPtr destAddress, int destWidth, int destHeight)
        {
            lock (embeddedBufferLock)
            {
                if (embeddedBgraBuffer == null) return false;
                if (destWidth != embeddedBufferWidth || destHeight != embeddedBufferHeight) return false;
                if (embeddedBgraBuffer.Length != destWidth * destHeight * 4) return false; // final belt-and-suspenders check

                Marshal.Copy(embeddedBgraBuffer, 0, destAddress, embeddedBgraBuffer.Length);
                return true;
            }
        }

        #endregion rendering
        #region openGlWindowing

        private void PresentToGL(int texWidth, int texHeight)
        {
            unsafe
            {
                fixed (float4* dataPtr = Pixels)
                {
                    gl!.BindTexture(TextureTarget.Texture2D, glTexture);
                    gl.TexImage2D(
                        TextureTarget.Texture2D,
                        0,
                        (int)InternalFormat.Rgba32f,
                        (uint)texWidth,
                        (uint)texHeight,
                        0,
                        PixelFormat.Rgba,
                        PixelType.Float,
                        dataPtr);
                }
            }

            gl.Viewport(0, 0, (uint)texWidth, (uint)texHeight);
            gl.ClearColor(0f, 0f, 0f, 1f);
            gl.Clear((uint)ClearBufferMask.ColorBufferBit);
            gl.UseProgram(glShaderProgram);

            gl.ActiveTexture(TextureUnit.Texture0);
            gl.BindTexture(TextureTarget.Texture2D, glTexture);
            int loc = gl.GetUniformLocation(glShaderProgram, "tex");
            gl.Uniform1(loc, 0);

            gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);

            if (!presentLogged && presentLogEnabled)
            {
                presentLogged = true;
                unsafe
                {
                    float* px = stackalloc float[4];
                    gl.ReadPixels(texWidth / 2, texHeight / 2, 1, 1, PixelFormat.Rgba, PixelType.Float, px);
                    float4 cpu = Pixels![(texHeight / 2) * texWidth + texWidth / 2];
                    Debug.Info($"DBG present: window={RendererWindow?.Size.X}x{RendererWindow?.Size.Y} " +
                               $"render={texWidth}x{texHeight} glCenter=({px[0]:F3},{px[1]:F3},{px[2]:F3}) " +
                               $"cpuCenter=({cpu.x:F3},{cpu.y:F3},{cpu.z:F3}) checkerboard={CheckerboardRenderingEnabled}");
                }
            }

            gl.Finish();
        }

        /// <summary>
        /// Compiles and links vertex and fragment shaders into a shader program.
        /// </summary>
        /// <returns>The handle of the compiled and linked shader program.</returns>
        private uint CompileShaders()
        {
            string vertexSrc = """
            #version 330 core
            out vec2 uv;

            void main() {
                const vec2 positions[4] = vec2[](
                    vec2(-1, -1),
                    vec2( 1, -1),
                    vec2(-1,  1),
                    vec2( 1,  1)
                );
                const vec2 uvs[4] = vec2[](
                    vec2(0, 0),
                    vec2(1, 0),
                    vec2(0, 1),
                    vec2(1, 1)
                );
                gl_Position = vec4(positions[gl_VertexID], 0, 1);
                uv = uvs[gl_VertexID];
            }
            """;

            string fragSrc = """
            #version 330 core
            in vec2 uv;
            out vec4 fragColor;
            uniform sampler2D tex;

            void main() {
                fragColor = texture(tex, uv);
            }
            """;

            uint vs = gl!.CreateShader(ShaderType.VertexShader);
            gl.ShaderSource(vs, vertexSrc);
            gl.CompileShader(vs);
            CheckShaderCompileStatus(vs, "Vertex Shader");

            uint fs = gl.CreateShader(ShaderType.FragmentShader);
            gl.ShaderSource(fs, fragSrc);
            gl.CompileShader(fs);
            CheckShaderCompileStatus(fs, "Fragment Shader");

            uint shader = gl.CreateProgram();
            gl.AttachShader(shader, vs);
            gl.AttachShader(shader, fs);
            gl.LinkProgram(shader);
            CheckProgramLinkStatus(shader);

            gl.DeleteShader(vs);
            gl.DeleteShader(fs);
            return shader;
        }

        /// <summary>
        /// Checks the compile status of a shader and debugs the result.
        /// </summary>
        /// <remarks>If the shader compilation fails, the method retrieves the error log and writes it to
        /// the debug output. If the compilation succeeds, a success message is written to the debug output.</remarks>
        /// <param name="shader">The identifier of the shader to check.</param>
        /// <param name="name">The name of the shader, used for logging purposes.</param>
        private void CheckShaderCompileStatus(uint shader, string name)
        {
            gl!.GetShader(shader, ShaderParameterName.CompileStatus, out int success);
            if (success == 0)
            {
                string info = gl.GetShaderInfoLog(shader);
                Debug.Error($"{name} Compile Error: {info}");
            }
            else Debug.Info($"{name} Compiled Successfully");
        }

        /// <summary>
        /// Checks the link status of the OpenGL shader program and debugs the result.
        /// </summary>
        /// <remarks>If the shader program fails to link, the method retrieves and debugs the program's
        /// error information. If the shader program links successfully, a success message is displayed.</remarks>
        /// <param name="program">The identifier of the shader program to check.</param>
        private void CheckProgramLinkStatus(uint program)
        {
            gl!.GetProgram(program, ProgramPropertyARB.LinkStatus, out int success);
            if (success == 0)
            {
                string info = gl.GetProgramInfoLog(program);
                Debug.Error($"Shader Program Link Error: {info}");
            }
            else Debug.Info("Shader Program Linked Successfully");
        }

        #endregion openGLWindowing

        /// <summary>
        /// Disposes every GPU resource, shader and static cache owned by the current
        /// context and clears the pipeline's references. Teardown order is resources ->
        /// post-process -> shaders -> static GPU caches, all while <see cref="Context"/> is
        /// still alive: DivisionCompute resources release their native objects through the
        /// context and wait on their producer fences, so disposing the context first makes
        /// every later resource disposal throw. The caller disposes the context afterwards
        /// (see <see cref="TearDownDevice"/>). Each disposal is defensive: after device
        /// removal a fence wait can fail, and one bad resource must not abort teardown.
        /// </summary>
        /// <param name="disposeInputContext">
        /// Whether the window's input context should be disposed too. It belongs to the
        /// window, not to the compute device, so device recovery must leave it alone.
        /// </param>
        /// <returns>
        /// One task per detached shader build or lazy pipeline-state preparation whose worker
        /// is still calling <c>CreateShader</c>/<c>CreateComputePipelineState</c> on the
        /// current context. The caller must keep the context alive until these complete.
        /// </returns>
        private List<Task> CleanupResources(bool disposeInputContext = true)
        {
            // Detach in-flight builds and lazy pipeline-state batches first: a build that
            // already produced a shader has it disposed, a build still in DXC will skip
            // pipeline-state creation, and a worker already inside CreateShader or a driver
            // pipeline-state call is allowed to finish before the context is released.
            List<Task> buildsUsingContext;
            lock (SyncLock)
            {
                buildsUsingContext = DetachInFlightBuildsLocked();
#if !DIVISIONCOMPUTE_PACKAGED
                buildsUsingContext.AddRange(DetachPendingPipelineStatePreparesLocked());
                buildsUsingContext.AddRange(retiredPipelineStatePrepares);
                retiredPipelineStatePrepares.RemoveAll(static task => task.IsCompleted);
#endif
            }

            // Drop the persistent colour readback staging before the render
            // targets it copies from are disposed (drains a pending copy on a live device;
            // no-op/never throws on a dead device).
            DisposeColorReadback();

            SafeDispose(renderTex, nameof(renderTex));
            SafeDispose(postProcessTex, nameof(postProcessTex));
            SafeDispose(reflectionTex, nameof(reflectionTex));
            SafeDispose(refractionTex, nameof(refractionTex));
            SafeDispose(reflectionA, nameof(reflectionA));
            SafeDispose(reflectionB, nameof(reflectionB));
            SafeDispose(refractionA, nameof(refractionA));
            SafeDispose(refractionB, nameof(refractionB));
            SafeDispose(denoiseScratch, nameof(denoiseScratch));
            SafeDispose(historyReflectionA, nameof(historyReflectionA));
            SafeDispose(historyReflectionB, nameof(historyReflectionB));
            SafeDispose(historyRefractionA, nameof(historyRefractionA));
            SafeDispose(historyRefractionB, nameof(historyRefractionB));
            SafeDispose(prevDepthNormalsTex, nameof(prevDepthNormalsTex));
            SafeDispose(materialTex, nameof(materialTex));
            SafeDispose(depthNormalsTex, nameof(depthNormalsTex));
            SafeDispose(primaryPositionTex, nameof(primaryPositionTex));
            SafeDispose(lowResDepthTex, nameof(lowResDepthTex));
            SafeDispose(lowResRenderTex, nameof(lowResRenderTex));
            SafeDispose(objectIdBuffer, nameof(objectIdBuffer));
            SafeDispose(handleIdBuffer, nameof(handleIdBuffer));
            SafeDispose(iconIdBuffer, nameof(iconIdBuffer));
            SafeDispose(sdfObjBuffer, nameof(sdfObjBuffer));
            SafeDispose(sdfBoundsBuffer, nameof(sdfBoundsBuffer));
            SafeDispose(sdfLeafBoundsBuffer, nameof(sdfLeafBoundsBuffer));
            SafeDispose(sdfLeafMetaBuffer, nameof(sdfLeafMetaBuffer));
            SafeDispose(sdfSubMetaBuffer, nameof(sdfSubMetaBuffer));
            SafeDispose(sdfGroupsBuffer, nameof(sdfGroupsBuffer));
            SafeDispose(lightsBuffer, nameof(lightsBuffer));
            SafeDispose(kernelBuffer, nameof(kernelBuffer));
            SafeDispose(textureBuffer, nameof(textureBuffer));
            SafeDispose(textureMetaBuffer, nameof(textureMetaBuffer));
            SafeDispose(terrainHeightBuffer, nameof(terrainHeightBuffer));
            SafeDispose(terrainChunkInfoBuffer, nameof(terrainChunkInfoBuffer));
            SafeDispose(terrainMetadataBuffer, nameof(terrainMetadataBuffer));
            SafeDispose(terrainTraversalGridBuffer, nameof(terrainTraversalGridBuffer));
            SafeDispose(dsdfNodeBuffer, nameof(dsdfNodeBuffer));
            SafeDispose(dsdfChainBuffer, nameof(dsdfChainBuffer));
            SafeDispose(dsdfMaterialBuffer, nameof(dsdfMaterialBuffer));
            SafeDispose(dsdfUnionNodeBuffer, nameof(dsdfUnionNodeBuffer));
            SafeDispose(fxaaInputTex, nameof(fxaaInputTex));
            SafeDispose(ctssEdgeTex, nameof(ctssEdgeTex));
            DisposeAtmosphereLutResources();
            DisposeOceanResources();
            DisposeFluidResources();
            DisposeOceanFluidResources();
            // Post-process owns its own shaders and targets; drop it before the cached
            // shaders so nothing it shares is disposed after its owner.
            SafeDispose(divisionPostProcess, nameof(divisionPostProcess));

            foreach (DivisionShader shader in shaders.Values)
                SafeDispose(shader, $"shader {shader.ShaderName}");
            shaders.Clear();

            // Static GPU caches keep references to the context (and its device) and are not
            // owned by the pipeline. Release them while the context is still alive; the
            // next frame recreates them on the replacement context.
            try
            {
                SDFRenderSystem.ReleaseGpuResources();
            }
            catch (Exception ex)
            {
                Debug.Warning("Renderer: failed to release the static SDF world-data buffer", ex);
            }

            try
            {
                TerrainSystem.ReleaseGpuShaders();
            }
            catch (Exception ex)
            {
                Debug.Warning("Renderer: failed to release the static terrain shaders", ex);
            }

            // The input context belongs to the window rather than the device, so it is
            // independent of the GPU teardown above and recovery leaves it alone.
            if (disposeInputContext)
            {
                try
                {
                    inputContext?.Dispose();
                }
                catch (Exception ex)
                {
                    Debug.Warning("Renderer: failed to dispose the input context during cleanup", ex);
                }
                inputContext = null;
            }

            // Large-shader compile state belongs to the dead device/context. The builds
            // were detached above; the next frame recompiles at the selected level.
            failedShaderCompiles.Clear();

            renderTex = null;
            ctssEdgeTex = null;
            postProcessTex = null;
            reflectionTex = null;
            refractionTex = null;
            reflectionA = null;
            reflectionB = null;
            refractionA = null;
            refractionB = null;
            denoiseScratch = null;
            historyReflectionA = null;
            historyReflectionB = null;
            historyRefractionA = null;
            historyRefractionB = null;
            prevDepthNormalsTex = null;
            materialTex = null;
            denoiseHistoryReady = false;
            hasPreviousCameraFrame = false;
            lastRenderCamera = null;
            lastFrameCheckerboard = false;
            depthNormalsTex = null;
            primaryPositionTex = null;
            lowResDepthTex = null;
            lowResRenderTex = null;
            objectIdBuffer = null;
            handleIdBuffer = null;
            iconIdBuffer = null;
            iconIdsDirty = false;
            frameIconRecords = null;
            InvalidateIdReadback();
            lock (idReadbackGate)
            {
                idReadbackRequested = false;
                renderedFrame = 0;
            }
            renderFrameSequence = 0;
            frameCamera = null;
            frameCameraResolved = false;
            sdfObjBuffer = null;
            sdfBoundsBuffer = null;
            sdfLeafBoundsBuffer = null;
            sdfLeafMetaBuffer = null;
            sdfSubMetaBuffer = null;
            sdfGroupsBuffer = null;
            lightsBuffer = null;
            kernelBuffer = null;
            textureBuffer = null;
            textureMetaBuffer = null;
            terrainHeightBuffer = null;
            terrainChunkInfoBuffer = null;
            terrainMetadataBuffer = null;
            terrainTraversalGridBuffer = null;
            terrainTraversalGridVersion = -1;
            dsdfNodeBuffer = null;
            dsdfChainBuffer = null;
            dsdfMaterialBuffer = null;
            dsdfUnionNodeBuffer = null;
            dsdfProgramVersion = -1;
            fxaaInputTex = null;
            divisionPostProcess = null;
            divisionPostUnavailable = false;
            divisionPostShadersStale = false;

            // Force the CPU-side upload caches to be rebuilt against the new device.
            rebuildTextureBuffer = true;
            rebuildTerrainBuffer = true;

            return buildsUsingContext;
        }

        /// <summary>
        /// Disposes the current compute context after everything that belongs to it. Must
        /// be called with <see cref="SyncLock"/> held (or from the single thread that owns
        /// the renderer while it is shutting down). Safe when there is no context or when
        /// the device was already removed.
        /// </summary>
        /// <param name="disposeInputContext">
        /// Whether the window's input context should be disposed too. Device recovery
        /// passes false because the input context belongs to the window.
        /// </param>
        private void TearDownDevice(bool disposeInputContext)
        {
            DivisionComputeContext? context = Context;
            List<Task> buildsUsingContext = CleanupResources(disposeInputContext);
            Context = null;
            deviceLost = false;

            if (context is null) return;

            try
            {
                context.DeviceLost -= Device_DeviceLost;
            }
            catch (Exception ex)
            {
                Debug.Warning("Renderer: failed to unsubscribe from device-loss notifications", ex);
            }

            if (buildsUsingContext.Count == 0)
            {
                DisposeContextSafely(context);
                return;
            }

            // A worker is still inside CreateShader/CreateComputePipelineState (a shader build
            // or a lazy pipeline-state batch) on this device. Disposing the context underneath
            // it would race the D3D12 call, so release the device once those workers stop and
            // their unused shaders have been disposed. Recovery does not wait for this: the new
            // context is created immediately by the caller.
            _ = Task.WhenAll(buildsUsingContext).ContinueWith(
                completed => DisposeContextSafely(context),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private static void DisposeContextSafely(DivisionComputeContext context)
        {
            try
            {
                context.Dispose();
            }
            catch (Exception ex)
            {
                Debug.Warning("Renderer: failed to dispose the DivisionCompute context", ex);
            }
        }

        /// <summary>
        /// Detaches every in-flight shader build so its result can never be installed.
        /// Returns cleanup tasks for builds whose worker is still creating a D3D12 shader
        /// on the current context; the caller must keep that context alive until they
        /// complete. Caller holds <see cref="SyncLock"/>.
        /// </summary>
        private List<Task> DetachInFlightBuildsLocked()
        {
            List<Task> buildsUsingContext = [];

            foreach (ShaderBuild build in pendingShaderCompiles.Values)
            {
                bool creatingPipelineState = !build.Task.IsCompleted && build.PipelineStateStarted;
                Task cleanup = DetachShaderBuild(build);
                if (creatingPipelineState) buildsUsingContext.Add(cleanup);
            }
            pendingShaderCompiles.Clear();

            return buildsUsingContext;
        }

        /// <summary>
        /// Detaches one build and returns a task that completes once its worker has stopped
        /// and any shader it produced has been disposed. Caller holds <see cref="SyncLock"/>.
        /// </summary>
        private static Task DetachShaderBuild(ShaderBuild build)
        {
            build.Detached = true;
            if (build.Task.IsCompleted)
            {
                DisposeBuildResult(build,
                    build.Task.Status == TaskStatus.RanToCompletion ? build.Task.Result : null);
                return Task.CompletedTask;
            }

            return build.Task.ContinueWith(
                completed =>
                {
                    if (completed.Status == TaskStatus.RanToCompletion)
                        DisposeBuildResult(build, completed.Result);
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        /// <summary>
        /// Disposes a shader built by a worker that will not be installed (cancelled
        /// reload, device teardown, or a reload that installed a fresher shader first).
        /// The first caller wins, so a detached build is disposed exactly once.
        /// </summary>
        private static void DisposeBuildResult(ShaderBuild build, DivisionShader? shader)
        {
            if (shader is null) return;
            if (Interlocked.Exchange(ref build.ResultDisposed, 1) != 0) return;

            try
            {
                shader.Dispose();
            }
            catch (Exception ex)
            {
                Debug.Warning($"Renderer: failed to dispose the unused '{build.ShaderType.Name}' shader", ex);
            }
        }

#if !DIVISIONCOMPUTE_PACKAGED
        /// <summary>
        /// Detaches every in-flight lazy pipeline-state preparation so its shader can be
        /// dropped. The shader of a still-running preparation is removed from
        /// <see cref="shaders"/> and disposed by the returned cleanup task once the worker's
        /// driver call returns; the caller must keep the context alive until that task
        /// completes. Caller holds <see cref="SyncLock"/>.
        /// </summary>
        private List<Task> DetachPendingPipelineStatePreparesLocked()
        {
            List<Task> cleanupTasks = [];
            if (pendingPipelineStatePrepares.Count == 0) return cleanupTasks;

            foreach (PipelineStatePrepare prepare in pendingPipelineStatePrepares.Values)
            {
                prepare.Detached = true;
                if (shaders.TryGetValue(prepare.ShaderType, out DivisionShader? cached) &&
                    ReferenceEquals(cached, prepare.Shader))
                {
                    shaders.Remove(prepare.ShaderType);
                }
                cleanupTasks.Add(DetachPipelineStatePrepare(prepare));
            }
            pendingPipelineStatePrepares.Clear();
            return cleanupTasks;
        }

        /// <summary>
        /// Returns a task that disposes a detached preparation's shader once its worker has
        /// stopped. A completed preparation disposes immediately. Caller holds
        /// <see cref="SyncLock"/>.
        /// </summary>
        private static Task DetachPipelineStatePrepare(PipelineStatePrepare prepare)
        {
            return prepare.Task.ContinueWith(
                completed =>
                {
                    _ = completed.Exception;
                    DisposePreparedShader(prepare);
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        /// <summary>
        /// Disposes the shader of a detached lazy pipeline-state preparation exactly once.
        /// </summary>
        private static void DisposePreparedShader(PipelineStatePrepare prepare)
        {
            if (Interlocked.Exchange(ref prepare.ShaderDisposed, 1) != 0) return;

            try
            {
                prepare.Shader.Dispose();
            }
            catch (Exception ex)
            {
                Debug.Warning(
                    $"Renderer: failed to dispose the '{prepare.ShaderType.Name}' shader after a cancelled pipeline-state preparation",
                    ex);
            }
        }
#endif

        private void LogUploadRingOverflow(string key, string message, Exception? exception = null)
        {
            if (!uploadRingGuardLogged.Add(key)) return;
            Debug.Error(message);
            if (exception is not null)
                Debug.Warning("Renderer: upload ring overflow details", exception);
        }

        /// <summary>
        /// Disposes one pipeline resource without letting a failure abort the rest of
        /// teardown. After device removal a fence wait inside a resource's Dispose can fail;
        /// recovery must still release the remaining resources and the context.
        /// </summary>
        private static void SafeDispose(IDisposable? resource, string name)
        {
            if (resource is null) return;

            try
            {
                resource.Dispose();
            }
            catch (Exception ex)
            {
                Debug.Warning($"Renderer: failed to dispose '{name}' during cleanup", ex);
            }
        }

        // ---- B1: two-level candidate groups --------------------------------------------
        // A group is a conservative world sphere around up to SdfGroupLeafCap objects. The
        // shader tests groups before the per-object bound tests; a group miss clears all its
        // members at once. The member test itself still runs after a group hit, so the final
        // candidate mask is bit-identical to the flat scan. Groups are only built from the
        // first 128 objects (the mask width); objects beyond that keep the original tail loop.
        private const int SdfGroupLeafCap = 12;
        // Measured crossover on the benchmark cloud: N=30 (33 objects) grouped is ~0.3 ms
        // slower than the flat scan, while N=50/80/100 grouped is faster (up to ~1 ms at
        // N=100). Enable at 40 objects so the N=30 gate stays flat and N>=50 uses groups.
        private const int SdfGroupMinObjects = 40;
        private const int SdfGroupMaskLimit = 128;

        /// <summary>Test-only A/B hook: set DIVISION_DISABLE_GROUP_CULL=1 to run the flat mask scan.</summary>
        private static readonly bool s_disableGroupCull =
            System.Environment.GetEnvironmentVariable("DIVISION_DISABLE_GROUP_CULL") == "1";

        /// <summary>Test-only A/B hook: keep the old unconditional secondary dispatches.</summary>
        private static readonly bool s_disableSecondaryGate =
            System.Environment.GetEnvironmentVariable("DIVISION_DISABLE_SECONDARY_GATE") == "1";

        private static bool AnyGroupBits(uint4 mask) => (mask.x | mask.y | mask.z | mask.w) != 0u;

        private static uint4 SetGroupObjectBit(uint4 mask, int i)
        {
            if (i < 32) mask.x |= 1u << i;
            else if (i < 64) mask.y |= 1u << (i - 32);
            else if (i < 96) mask.z |= 1u << (i - 64);
            else mask.w |= 1u << (i - 96);
            return mask;
        }

        /// <summary>
        /// Builds the two-level candidate groups for the current frame. Returns no groups
        /// (sdfGroupCount = 0) below <see cref="SdfGroupMinObjects"/> objects so small scenes
        /// keep the original flat mask scan unchanged.
        /// </summary>
        private static SDFGroupBound[] BuildSdfGroups(float4[] bounds, out int groupCount)
        {
            groupCount = 0;
            if (s_disableGroupCull) return [];
            if (bounds.Length < SdfGroupMinObjects) return [];

            int eligible = Math.Min(bounds.Length, SdfGroupMaskLimit);
            List<int> finite = new(eligible);
            uint4 always = new(0u, 0u, 0u, 0u);
            for (int i = 0; i < eligible; i++)
            {
                if (bounds[i].w > 1e7f) always = SetGroupObjectBit(always, i);
                else finite.Add(i);
            }

            List<SDFGroupBound> groups = new();
            PartitionSdfGroups(finite, bounds, groups);
            // Infinite/uncullable bounds stay always-included in one group, so a 1e9 terrain
            // never poisons a finite group's sphere.
            if (AnyGroupBits(always))
                groups.Add(new SDFGroupBound { sphere = new float4(0f, 0f, 0f, 1e9f), objectMask = always });

            groupCount = groups.Count;
            return [.. groups];
        }

        /// <summary>
        /// Deterministic widest-axis median-split kd partition of the finite object indices,
        /// leaving groups of at most <see cref="SdfGroupLeafCap"/> members. Object index order
        /// is never changed; the members are only redistributed across group masks.
        /// </summary>
        private static void PartitionSdfGroups(List<int> members, float4[] bounds, List<SDFGroupBound> groups)
        {
            if (members.Count <= SdfGroupLeafCap)
            {
                groups.Add(MakeSdfGroup(members, bounds));
                return;
            }

            float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
            float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;
            foreach (int i in members)
            {
                float4 b = bounds[i];
                minX = Math.Min(minX, b.x); maxX = Math.Max(maxX, b.x);
                minY = Math.Min(minY, b.y); maxY = Math.Max(maxY, b.y);
                minZ = Math.Min(minZ, b.z); maxZ = Math.Max(maxZ, b.z);
            }
            float spanX = maxX - minX, spanY = maxY - minY, spanZ = maxZ - minZ;
            int axis;
            if (spanX >= spanY && spanX >= spanZ) axis = 0;
            else if (spanY >= spanZ) axis = 1;
            else axis = 2;
            float span = axis == 0 ? spanX : axis == 1 ? spanY : spanZ;
            if (span <= 0f)
            {
                groups.Add(MakeSdfGroup(members, bounds));
                return;
            }

            members.Sort((a, b) =>
            {
                float ca = axis == 0 ? bounds[a].x : axis == 1 ? bounds[a].y : bounds[a].z;
                float cb = axis == 0 ? bounds[b].x : axis == 1 ? bounds[b].y : bounds[b].z;
                int c = ca.CompareTo(cb);
                return c != 0 ? c : a.CompareTo(b);
            });
            int mid = members.Count / 2;
            PartitionSdfGroups(members.GetRange(0, mid), bounds, groups);
            PartitionSdfGroups(members.GetRange(mid, members.Count - mid), bounds, groups);
        }

        /// <summary>
        /// Makes one group: the midpoint of the union AABB and a radius covering every
        /// member's object-test sphere (same 1.001 + 0.01 padding as the object test).
        /// </summary>
        private static SDFGroupBound MakeSdfGroup(List<int> members, float4[] bounds)
        {
            float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
            float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;
            foreach (int i in members)
            {
                float4 b = bounds[i];
                minX = Math.Min(minX, b.x - b.w); maxX = Math.Max(maxX, b.x + b.w);
                minY = Math.Min(minY, b.y - b.w); maxY = Math.Max(maxY, b.y + b.w);
                minZ = Math.Min(minZ, b.z - b.w); maxZ = Math.Max(maxZ, b.z + b.w);
            }
            float cx = (minX + maxX) * 0.5f;
            float cy = (minY + maxY) * 0.5f;
            float cz = (minZ + maxZ) * 0.5f;
            double r0 = 0.0;
            foreach (int i in members)
            {
                double dx = (double)bounds[i].x - cx;
                double dy = (double)bounds[i].y - cy;
                double dz = (double)bounds[i].z - cz;
                double reach = Math.Sqrt(dx * dx + dy * dy + dz * dz) + bounds[i].w;
                if (reach > r0) r0 = reach;
            }
            uint4 mask = new(0u, 0u, 0u, 0u);
            foreach (int i in members) mask = SetGroupObjectBit(mask, i);
            return new SDFGroupBound
            {
                sphere = new float4(cx, cy, cz, (float)(r0 * 1.001 + 0.01)),
                objectMask = mask
            };
        }

        // ---- Timestamped dispatch helpers --------------------------------
        // GpuTiming is null in normal rendering, so every helper below takes the exact
        // existing untimed path; only GpuTimingsCli sets it.

        /// <summary>
        /// Dispatches a 2D kernel and, when <paramref name="capture"/> is set, brackets the
        /// dispatch with its timing slot in one command list (the normal path also records
        /// one list per dispatch, so the timed path adds little beyond the two queries).
        /// </summary>
        private void TimedDispatch2D(GpuTimingCapture? capture, DivisionShader shader, int kernel,
            int width, int height, int slot)
        {
            if (capture is null)
            {
                shader.Dispatch2D(kernel, width, height);
                return;
            }

            using DivisionCommandList list = Context!.DirectQueue.CreateCommandList();
            capture.BeginKernel(list.Native, slot);
            shader.Dispatch2D(list, kernel, width, height);
            capture.EndKernel(list.Native, slot);
            list.Submit();
        }

        /// <summary>Dispatches an explicit 3D thread-group grid with a timing bracket.</summary>
        private void TimedDispatch(GpuTimingCapture? capture, DivisionShader shader, int kernel,
            uint groupX, uint groupY, uint groupZ, int slot)
        {
            if (capture is null)
            {
                shader.Dispatch(kernel, groupX, groupY, groupZ);
                return;
            }

            using DivisionCommandList list = Context!.DirectQueue.CreateCommandList();
            capture.BeginKernel(list.Native, slot);
            shader.Dispatch(list, kernel, groupX, groupY, groupZ);
            capture.EndKernel(list.Native, slot);
            list.Submit();
        }

        /// <summary>
        /// Opens a timestamp section for work that runs several dispatches (for example the
        /// spatial denoise loop). The opening query is recorded on its own tiny command list
        /// submitted before the section; <see cref="TimedSectionEnd"/> records the closing one
        /// after it, so the pair measures the whole GPU span in between.
        /// </summary>
        private void TimedSectionBegin(GpuTimingCapture? capture, int slot)
        {
            if (capture is null) return;
            using DivisionCommandList list = Context!.DirectQueue.CreateCommandList();
            capture.BeginKernel(list.Native, slot);
            list.Submit();
        }

        /// <summary>Closes a timestamp section opened by <see cref="TimedSectionBegin"/>.</summary>
        private void TimedSectionEnd(GpuTimingCapture? capture, int slot)
        {
            if (capture is null) return;
            using DivisionCommandList list = Context!.DirectQueue.CreateCommandList();
            capture.EndKernel(list.Native, slot);
            list.Submit();
        }
    }

    /// <summary>
    /// One per-kernel GPU timestamp sample from a single rendered frame.
    /// </summary>
    public readonly record struct GpuTimingKernelSample(
        string Kernel, int Slot, double Milliseconds, ulong BeginTicks, ulong EndTicks);

    /// <summary>
    /// Per-kernel GPU timing samples captured for one rendered frame.
    /// </summary>
    public sealed class GpuTimingFrame
    {
        internal GpuTimingFrame(int frame, IReadOnlyList<GpuTimingKernelSample> kernels)
        {
            Frame = frame;
            Kernels = kernels;
        }

        /// <summary>Zero-based index of the captured frame in the capture session.</summary>
        public int Frame { get; }

        /// <summary>The kernels recorded in this frame, in SDF dispatch order.</summary>
        public IReadOnlyList<GpuTimingKernelSample> Kernels { get; }
    }

    /// <summary>
    /// Debug-only per-kernel GPU timestamp capture for the SDF dispatch sequence.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Set <see cref="RenderPipeline.GpuTiming"/> to an instance before rendering; the
    /// default <c>null</c> leaves the normal per-dispatch submission path untouched. While
    /// enabled, the SDF kernels of a frame are recorded into one command list with a D3D12
    /// timestamp query before and after each dispatch. The queries are resolved into a
    /// readback buffer at the end of the list; call <see cref="CompleteReadback"/> after the
    /// measured frames to decode them.
    /// </para>
    /// <para>
    /// Slots are fixed in SDF dispatch order: ExecuteEdge, Execute, ExecuteSer,
    /// ExecuteReflection, ExecuteRefraction, ExecuteDebug. The Ocean.* block is appended
    /// at slots 24-34 after the existing post passes. A slot whose kernel did not
    /// run in a frame is simply absent from that frame's samples. The measured span
    /// includes the resource barriers the dispatch records (they are part of the
    /// dispatch's command-list footprint).
    /// </para>
    /// </remarks>
    public sealed class GpuTimingCapture : IDisposable
    {
        /// <summary>Query slot for the CTSS edge-mask kernel.</summary>
        public const int SlotExecuteEdge = 0;
        /// <summary>Query slot for the primary SDF trace.</summary>
        public const int SlotExecute = 1;
        /// <summary>Query slot for the CTSS sub-pixel edge reconstruction kernel.</summary>
        public const int SlotExecuteSer = 2;
        /// <summary>Query slot for the reflection ray kernel.</summary>
        public const int SlotExecuteReflection = 3;
        /// <summary>Query slot for the refraction ray kernel.</summary>
        public const int SlotExecuteRefraction = 4;
        /// <summary>Query slot for the debug-view kernel.</summary>
        public const int SlotExecuteDebug = 5;

        // The passes that complete the frame after the SDF batch. Slots 0-21 are fixed
        // and contiguous after the six SDF kernels, so a report can name every pass.
        // Slots 22-23 (SkyDetail.Trace / SkyDetail.Resolve) are appended outside that dispatch order.
        /// <summary>Query slot for the atmosphere transmittance LUT rebuild.</summary>
        public const int SlotBuildTransmittance = 6;
        /// <summary>Query slot for the atmosphere multiple-scattering LUT rebuild.</summary>
        public const int SlotBuildMultipleScattering = 7;
        /// <summary>Query slot for the atmosphere sky-view LUT rebuild.</summary>
        public const int SlotBuildSkyView = 8;
        /// <summary>Query slot for the atmosphere sky-irradiance LUT rebuild.</summary>
        public const int SlotBuildSkyIrradiance = 9;
        /// <summary>Query slot for the cloud shadow-map rebuild.</summary>
        public const int SlotBuildCloudShadowMap = 10;
        /// <summary>Query slot for the aerial-perspective LUT rebuild.</summary>
        public const int SlotBuildAerialPerspective = 11;
        /// <summary>Query slot for the orbital-space sky dispatch.</summary>
        public const int SlotOrbitalSky = 12;
        /// <summary>Query slot for the sun-shaft luminance mask.</summary>
        public const int SlotSunShaftMask = 14;
        /// <summary>Query slot for the sun-shaft radial blur.</summary>
        public const int SlotSunShaftBlur = 15;
        /// <summary>Query slot for the sun-shaft additive composite.</summary>
        public const int SlotSunShaftComposite = 16;
        /// <summary>Query slot for the whole spatial reflection/refraction denoise block.</summary>
        public const int SlotDenoiseSpatial = 17;
        /// <summary>Query slot for the temporal reflection/refraction denoise pass.</summary>
        public const int SlotDenoiseTemporal = 18;
        /// <summary>Query slot for the always-on denoise resolve / tonemap pass.</summary>
        public const int SlotDenoiseResolve = 19;
        /// <summary>Query slot for the optional DivisionPostProcess chain (TAA/FXAA/effects).</summary>
        public const int SlotPostChain = 20;
        /// <summary>Query slot for the blocking colour readback (GPU copy plus its wait).</summary>
        public const int SlotReadback = 21;
        /// <summary>Query slot for the split TraceClouds kernel.</summary>
        public const int SlotSkyDetailTrace = 22;
        /// <summary>Query slot for the split ResolveClouds kernel.</summary>
        public const int SlotSkyDetailResolve = 23;

        // Ocean block (append only; slots 0-23 above are fixed ids).
        /// <summary>Query slot for the ocean surface dispatch.</summary>
        public const int SlotOceanSurface = 24;
        // Slot 25 is retired (former opt-in ocean pass); ids 26+ stay fixed.
        /// <summary>Reserved slot for an SDF-traced ocean reflection kernel.</summary>
        public const int SlotOceanReflectionTrace = 26;
        /// <summary>Reserved slot for an SDF-traced ocean refraction kernel.</summary>
        public const int SlotOceanRefractionTrace = 27;
        /// <summary>Query slot for the unified persistent foam history update.</summary>
        public const int SlotOceanFoam = 28;
        /// <summary>Query slot for ocean spectrum generation.</summary>
        public const int SlotOceanSpectrum = 29;
        /// <summary>Reserved slot for the dispersive simulation step.</summary>
        public const int SlotOceanSimulation = 30;
        /// <summary>Reserved slot for ocean caustics.</summary>
        public const int SlotOceanCaustics = 31;
        /// <summary>Reserved slot for the underwater volume pass.</summary>
        public const int SlotOceanUnderwater = 32;
        /// <summary>Query slot for the three full-resolution pre-water snapshot copies.</summary>
        public const int SlotOceanSnapshots = 33;
        /// <summary>Reserved slot (Airy residual upload retired; feedback is GPU-injected).</summary>
        public const int SlotOceanSimUpload = 34;
        // Fire/smoke block (append only; slots 0-34 above are fixed ids).
        /// <summary>Query slot for the whole fixed-dt gas simulation step block.</summary>
        public const int SlotFluidSim = 35;
        /// <summary>Query slot for the half/full-res fluid raymarch trace.</summary>
        public const int SlotFluidRender = 36;
        /// <summary>Query slot for the depth-aware full-res fluid composite.</summary>
        public const int SlotFluidResolve = 37;
        // Ocean Fluid block (append only; slots 0-37 above are fixed ids).
        /// <summary>Query slot for the Ocean Fluid outer field, init and FLIP/APIC substeps.</summary>
        public const int SlotOceanFluidSim = 38;
        /// <summary>Query slot for the particle-to-SDF reconstruction.</summary>
        public const int SlotOceanFluidSdf = 39;
        /// <summary>Query slot for the FLIP-driven local feedback wave/foam update.</summary>
        public const int SlotOceanFluidFeedback = 40;
        /// <summary>Query slot for the sphere-traced liquid surface pass.</summary>
        public const int SlotOceanFluidRender = 41;
        // Appended shoreline/SDF-contact block (append only; slots 0-41 above are fixed ids).
        /// <summary>Query slot for the SDF contact proximity query kernel.</summary>
        public const int SlotSdfOceanProximity = 42;
        /// <summary>Query slot for the second ocean kernel (ExecuteShore contact-foam composite).</summary>
        public const int SlotOceanShore = 43;
        /// <summary>Query slot for the pre-water geometry wet band pass.</summary>
        public const int SlotOceanWetBand = 44;
        /// <summary>Query slot for the world-space SDF coastline field kernel (ocean coast wave-height response).</summary>
        public const int SlotSdfOceanCoastField = 45;
        /// <summary>Number of kernel slots reserved per frame.</summary>
        public const int SlotCount = 46;
        /// <summary>Number of timestamp queries reserved per frame (two per slot).</summary>
        public const int QueriesPerFrame = SlotCount * 2;

        private static readonly string[] SlotNames =
        [
            "ExecuteEdge", "Execute", "ExecuteSer",
            "ExecuteReflection", "ExecuteRefraction", "ExecuteDebug",
            "BuildTransmittance", "BuildMultipleScattering", "BuildSkyView",
            "BuildSkyIrradiance", "BuildCloudShadowMap", "BuildAerialPerspective",
            "OrbitalSky", "SkyDetail.Execute",
            "SunShaft.Mask", "SunShaft.Blur", "SunShaft.Composite",
            "Denoise.Spatial", "Denoise.Temporal", "Denoise.Resolve", "Post.Chain",
            "Readback",
            // Appended out-of-order slots (they are pass ids, not dispatch order).
            "SkyDetail.Trace", "SkyDetail.Resolve",
            // Appended ocean block (reserved slots emit no row until their pass runs; slot 25 is retired).
            "Ocean.Surface", "Ocean.Retired",
            "Ocean.ReflectionTrace", "Ocean.RefractionTrace", "Ocean.Foam",
            "Ocean.Spectrum", "Ocean.Simulation", "Ocean.Caustics", "Ocean.Underwater",
            "Ocean.Snapshots", "Ocean.SimUpload",
            // Appended fire/smoke block (one slot per phase; sim covers all solver kernels).
            "Fluid.Sim", "Fluid.Render", "Fluid.Resolve",
            // Appended Ocean Fluid block.
            "OceanFluid.Sim", "OceanFluid.Sdf", "OceanFluid.Feedback", "OceanFluid.Render",
            // Appended SDF ocean contact / wet-band block.
            "SDF.OceanProximity", "Ocean.Shore", "Ocean.WetBand",
            // Appended SDF coastline wave field (before the ocean wet band).
            "SDF.OceanCoastField",
        ];

        /// <summary>Display names for the fixed GPU timing slots, in slot order.</summary>
        public static IReadOnlyList<string> SlotNameList => SlotNames;

        private sealed class FrameState
        {
            public FrameState(int frame, int firstQuery)
            {
                Frame = frame;
                FirstQuery = firstQuery;
                Array.Fill(Begin, -1);
                Array.Fill(End, -1);
            }

            public int Frame { get; }
            public int FirstQuery { get; }
            public int QueryCount { get; set; }
            public int ResolvedQueryCount { get; set; }
            public int[] Begin { get; } = new int[SlotCount];
            public int[] End { get; } = new int[SlotCount];
        }

        private readonly int _frameCapacity;
        private readonly List<FrameState> _frameStates = [];
        private readonly List<GpuTimingFrame> _frames = [];
        private Vortice.Direct3D12.ID3D12QueryHeap? _queryHeap;
        private Vortice.Direct3D12.ID3D12Resource? _readback;
        private DivisionComputeContext? _context;
        private ulong _timestampFrequency;
        private int _nextFrame;
        private FrameState? _current;
        private bool _readbackDone;
        private bool _disposed;

        /// <summary>Creates a capture that can store <paramref name="frameCapacity"/> frames.</summary>
        public GpuTimingCapture(int frameCapacity)
        {
            if (frameCapacity < 1)
                throw new ArgumentOutOfRangeException(nameof(frameCapacity), "At least one frame must fit in the capture.");
            _frameCapacity = frameCapacity;
        }

        /// <summary>The GPU timestamp frequency of the direct queue, in ticks per second.</summary>
        public ulong TimestampFrequency => _timestampFrequency;

        /// <summary>How many frames the pipeline started recording.</summary>
        public int CapturedFrameCount => _frameStates.Count;

        /// <summary>Decoded samples. Empty until <see cref="CompleteReadback"/> has run.</summary>
        public IReadOnlyList<GpuTimingFrame> Frames => _frames;

        /// <summary>True once <see cref="CompleteReadback"/> has decoded the readback buffer.</summary>
        public bool ReadbackComplete => _readbackDone;

        /// <summary>
        /// Starts a captured frame. Returns false when the capture is full or already
        /// read back, in which case the pipeline takes its normal untimed path.
        /// </summary>
        internal bool BeginFrame(DivisionComputeContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_readbackDone || _nextFrame >= _frameCapacity) return false;

            if (_context is null)
                Initialize(context);
            else if (!ReferenceEquals(_context, context))
                throw new InvalidOperationException("A GpuTimingCapture cannot span two DivisionCompute contexts.");

            var state = new FrameState(_frameStates.Count, _nextFrame * QueriesPerFrame);
            _frameStates.Add(state);
            _current = state;
            _nextFrame++;
            return true;
        }

        private void Initialize(DivisionComputeContext context)
        {
            _context = context;
            int totalQueries = checked(_frameCapacity * QueriesPerFrame);
            _queryHeap = context.Device.CreateQueryHeap<Vortice.Direct3D12.ID3D12QueryHeap>(
                new Vortice.Direct3D12.QueryHeapDescription(
                    Vortice.Direct3D12.QueryHeapType.Timestamp, (uint)totalQueries, 0));

            ulong byteSize = (ulong)totalQueries * sizeof(ulong);
            _readback = context.Device.CreateCommittedResource(
                new Vortice.Direct3D12.HeapProperties(Vortice.Direct3D12.HeapType.Readback),
                Vortice.Direct3D12.HeapFlags.None,
                new Vortice.Direct3D12.ResourceDescription
                {
                    Dimension = Vortice.Direct3D12.ResourceDimension.Buffer,
                    Alignment = 0,
                    Width = byteSize,
                    Height = 1,
                    DepthOrArraySize = 1,
                    MipLevels = 1,
                    Format = Vortice.DXGI.Format.Unknown,
                    SampleDescription = new Vortice.DXGI.SampleDescription(1, 0),
                    Layout = Vortice.Direct3D12.TextureLayout.RowMajor,
                    Flags = Vortice.Direct3D12.ResourceFlags.None,
                },
                Vortice.Direct3D12.ResourceStates.CopyDest,
                null);
            _readback.Name = "GpuTimingCapture.Readback";

            _timestampFrequency = QueryTimestampFrequency(context);
            if (_timestampFrequency == 0)
                throw new InvalidOperationException("The direct queue reported a zero GPU timestamp frequency.");
        }

        /// <summary>
        /// Queries the GPU timestamp counter frequency for the direct queue.
        /// </summary>
        /// <remarks>
        /// Direct3D 12 exposes the timestamp frequency on a command queue, not on the
        /// device. Ask a short-lived direct queue created from the same device and dispose
        /// it without submitting work. The timestamp counter is device-wide, so its
        /// frequency is the same one the render queue's timestamps are measured in.
        /// </remarks>
        private static ulong QueryTimestampFrequency(DivisionComputeContext context)
        {
            using Vortice.Direct3D12.ID3D12CommandQueue queue = context.Device.CreateCommandQueue(
                Vortice.Direct3D12.CommandListType.Direct,
                Vortice.Direct3D12.CommandQueuePriority.Normal,
                Vortice.Direct3D12.CommandQueueFlags.None,
                0);
            var result = queue.GetTimestampFrequency(out ulong frequency);
            if (result.Failure)
                throw new InvalidOperationException(
                    $"Could not query the GPU timestamp frequency: {result.Description}");
            return frequency;
        }

        /// <summary>Records the opening timestamp for <paramref name="slot"/>.</summary>
        internal void BeginKernel(Vortice.Direct3D12.ID3D12GraphicsCommandList list, int slot)
        {
            FrameState state = RequireCurrentFrame();
            ValidateSlot(slot);
            if (state.Begin[slot] >= 0)
                throw new InvalidOperationException($"A timestamp for {SlotNames[slot]} is already open this frame.");
            int query = state.QueryCount++;
            state.Begin[slot] = query;
            list.EndQuery(_queryHeap!, Vortice.Direct3D12.QueryType.Timestamp, (uint)(state.FirstQuery + query));
        }

        /// <summary>Records the closing timestamp for <paramref name="slot"/>.</summary>
        internal void EndKernel(Vortice.Direct3D12.ID3D12GraphicsCommandList list, int slot)
        {
            FrameState state = RequireCurrentFrame();
            ValidateSlot(slot);
            if (state.Begin[slot] < 0 || state.End[slot] >= 0)
                throw new InvalidOperationException($"The timestamp for {SlotNames[slot]} was not opened this frame.");
            int query = state.QueryCount++;
            state.End[slot] = query;
            list.EndQuery(_queryHeap!, Vortice.Direct3D12.QueryType.Timestamp, (uint)(state.FirstQuery + query));
        }

        /// <summary>
        /// Records ResolveQueryData for every timestamp written since the previous resolve.
        /// Call on the SDF batch's command list immediately before it is submitted.
        /// </summary>
        internal void FinishFrameQueries(Vortice.Direct3D12.ID3D12GraphicsCommandList list)
            => ResolveCompletedQueries(list);

        /// <summary>
        /// Resolves the timestamp queries written since the last resolve and keeps the frame
        /// open. Slots are added after the SDF batch (sky detail, sun shafts, post), so the
        /// frame is resolved in pieces instead of all at once; <see cref="FlushQueries"/>
        /// handles whatever is still outstanding at the end of the frame.
        /// </summary>
        internal void ResolveCompletedQueries(Vortice.Direct3D12.ID3D12GraphicsCommandList list)
        {
            FrameState state = RequireCurrentFrame();
            int start = state.ResolvedQueryCount;
            int count = state.QueryCount - start;
            if (count <= 0) return;

            list.ResolveQueryData(
                _queryHeap!,
                Vortice.Direct3D12.QueryType.Timestamp,
                (uint)(state.FirstQuery + start),
                (uint)count,
                _readback!,
                (ulong)(state.FirstQuery + start) * sizeof(ulong));
            state.ResolvedQueryCount = state.QueryCount;
        }

        /// <summary>
        /// Resolves any queries recorded after the last list-level resolve by submitting a
        /// tiny command list of its own. Call before the frame's colour readback, whose GPU
        /// synchronisation guarantees the resolved timestamps are visible to
        /// <see cref="CompleteReadback"/>.
        /// </summary>
        public void FlushQueries(DivisionComputeContext context)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_readbackDone) return;
            FrameState? state = _current;
            if (state is null || state.QueryCount <= state.ResolvedQueryCount) return;
            using DivisionCommandList list = context.DirectQueue.CreateCommandList();
            ResolveCompletedQueries(list.Native);
            list.Submit();
        }

        /// <summary>
        /// Waits for the GPU to finish the captured frames and decodes the timestamp
        /// readback into <see cref="Frames"/>. Call after the last captured frame.
        /// </summary>
        public void CompleteReadback()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_readbackDone) return;
            if (_context is null || _readback is null || _queryHeap is null)
            {
                _readbackDone = true;
                return;
            }

            _context.DirectQueue.WaitIdle();

            ulong count = (ulong)_nextFrame * QueriesPerFrame;
            if (count > 0)
            {
                Span<ulong> timestamps = _readback.Map<ulong>(0, checked((int)(count * sizeof(ulong))));
                try
                {
                    foreach (FrameState state in _frameStates)
                    {
                        var samples = new List<GpuTimingKernelSample>(SlotCount);
                        for (int slot = 0; slot < SlotCount; slot++)
                        {
                            int begin = state.Begin[slot];
                            int end = state.End[slot];
                            if (begin < 0 || end < 0) continue;
                            ulong beginTicks = timestamps[state.FirstQuery + begin];
                            ulong endTicks = timestamps[state.FirstQuery + end];
                            double milliseconds = endTicks >= beginTicks
                                ? (double)(endTicks - beginTicks) * 1000.0 / _timestampFrequency
                                : double.NaN;
                            samples.Add(new GpuTimingKernelSample(
                                SlotNames[slot], slot, milliseconds, beginTicks, endTicks));
                        }
                        _frames.Add(new GpuTimingFrame(state.Frame, samples));
                    }
                }
                finally
                {
                    _readback.Unmap(0, null);
                }
            }

            _readbackDone = true;
        }

        private FrameState RequireCurrentFrame() =>
            _current ?? throw new InvalidOperationException("No GPU timing frame is open. Call BeginFrame first.");

        private static void ValidateSlot(int slot)
        {
            if ((uint)slot >= SlotCount)
                throw new ArgumentOutOfRangeException(nameof(slot), slot, "Unknown GPU timing slot.");
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _queryHeap?.Dispose();
            _readback?.Dispose();
            _queryHeap = null;
            _readback = null;
            _context = null;
        }
    }
}
