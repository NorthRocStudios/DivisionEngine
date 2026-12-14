//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Graphics;
using DivisionEngine.Components;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Dsdf;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering.AntiAliasing;
using DivisionEngine.Rendering.Denoising;
using DivisionEngine.Rendering.VoxelSDF;
using DivisionEngine.Settings;
using DivisionEngine.Systems;
using Silk.NET.Input;
using Silk.NET.OpenGL;
using Silk.NET.Windowing;
using System.Diagnostics;
using Vortice.D3DCompiler;
using Vortice.Direct3D11;
using Vortice.Mathematics;
using System.Runtime.InteropServices;
using Window = Silk.NET.Windowing.Window;

namespace DivisionEngine.Rendering
{

    /// <summary>
    /// SDF Render pipeline for Division Engine.
    /// </summary>
    public class RenderPipeline
    {
        /// <summary>
        /// Represents the debug mode of the render pipeline, if any.
        /// </summary>
        public enum DebugMode
        {
            None = 0, Depth = 1, WorldNormals = 2, ObjectID = 3, RaySteps = 4,
            Shadows = 5, BRDF = 6, Specular = 7, Diffuse = 8, MipLevels = 9,
        }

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
        private static bool deviceLost;
        private bool presentLogged;
        private bool announcedShaderCompile;

        // Diagnostic for "black/white window" reports: set DIVISION_LOG_PRESENT=1 to log one
        // read-back of the presented frame (what GL actually holds vs. the CPU colour buffer).
        private static readonly bool presentLogEnabled =
            System.Environment.GetEnvironmentVariable("DIVISION_LOG_PRESENT") is "1" or "true";
        private float currentDpiScale = 1f;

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
        /// Buffer of all of the object IDs per pixel on screen.
        /// </summary>
        public uint2[]? ObjectIDs { get; private set; }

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
        public uint[]? HandleIds { get; private set; }

        /// <summary>
        /// Buffer of packed icon IDs overlayed per pixel on screen. Each entry is
        /// <c>entityId + 1</c>; 0 means no icon.
        /// </summary>
        public uint[]? IconIds { get; private set; }

        /// <summary>
        /// Buffer of all the custom shape IDs overlayed per pixel on screen.
        /// </summary>
        public uint[]? CustomShapeIds { get; private set; }

        /// <summary>
        /// True once the editor ID buffers (<see cref="ObjectIDs"/>, <see cref="HandleIds"/>,
        /// <see cref="IconIds"/> and <see cref="CustomShapeIds"/>) have been copied back for
        /// the current render size. Picking code checks this before reading them: the
        /// readback only happens on request, so before the first request the arrays are
        /// still the zero-initialised ones and would resolve to entity/gizmo 0.
        /// </summary>
        public bool HasIdReadback { get; private set; }

        // Picking buffers are copied back to the CPU only for frames that need them.
        private volatile bool idReadbackRequested;

        /// <summary>
        /// Requests that the next rendered frame copies the editor ID buffers back to the
        /// CPU. Picking only needs them around a click or a pointer move over the render
        /// view, so the render thread skips the readback (and its GPU stall) otherwise.
        /// </summary>
        public void RequestIdReadback() => idReadbackRequested = true;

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
        private RWTexture2D<float4>? ctssEdgeReadTex;
        private RWTexture2D<float4>? depthNormalsTex;

        /// <summary>Primary hit position per pixel; the secondary SDF passes trace from it.</summary>
        private RWTexture2D<float4>? primaryPositionTex;
        private RWBuffer<uint2>? objectIdBuffer;
        private RWBuffer<uint>? handleIdBuffer;

        // Buffer storage
        private StructuredBuffer<SDFObjectDTO>? sdfObjBuffer;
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
        private bool rebuildTerrainBuffer = true;
        private readonly List<(int Offset, int Count)> terrainUploadScratch = [];

        // DSDF scene programs. The tables are shared by every instance and only rebuilt
        // when a new asset program is registered.
        private StructuredBuffer<DsdfPreviewNode>? dsdfNodeBuffer;
        private StructuredBuffer<DsdfPreviewChainOp>? dsdfChainBuffer;
        private StructuredBuffer<DSDFMaterialDTO>? dsdfMaterialBuffer;
        private int dsdfProgramVersion = -1;

        // Voxelized SDF path
        private VoxelClipmapRenderer? voxelClipmap;

        // Post-processing storage
        private RWTexture2D<float4>? fxaaInputTex;

        // Compiled kernels, cached per shader type: compilation is expensive and the
        // shader objects are stateless between dispatches.
        private readonly Dictionary<Type, DivisionShader> shaders = [];

        /// <summary>
        /// A shader whose CPU/D3DCompile work is running on a worker thread. The D3D
        /// shader object itself is created on the render thread once the result is
        /// ready; meanwhile the renderer skips frames instead of stalling the whole
        /// pipeline (and any UI thread waiting on <see cref="SyncLock"/>).
        /// </summary>
        private sealed class PendingShaderCompile
        {
            public Task<HLSLCompilationResult?>? Task { get; set; }
            public long StartedTicks { get; set; }
        }

        private readonly Dictionary<Type, PendingShaderCompile> pendingShaderCompiles = [];
        private readonly HashSet<Type> failedShaderCompiles = [];
        private Task<HLSLCompilationResult?>? optimizedSdfCompileTask;
        private bool optimizedSdfCompileStarted;

        /// <summary>
        /// The optimized SDF compile currently running in this process, if any. One compile
        /// is shared by every pipeline: opening another project while the first one is still
        /// building used to start a second identical build, which doubled the CPU cost and
        /// showed every kernel twice in the editor's task list.
        /// </summary>
        private static Task<HLSLCompilationResult?>? sharedOptimizedSdfCompile;

        private static readonly object sharedOptimizedSdfCompileLock = new();
        private bool usingOptimizedSdfShader;

        /// <summary>
        /// True while a CLI/offscreen render (which needs a complete frame and has no
        /// UI to keep responsive) is driving the pipeline.
        /// </summary>
        private bool offscreenRendering;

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
        /// Test-only switch that samples every primary ray through the pixel centre
        /// instead of the usual corner. CTSS always centres its own cone; this flag
        /// lets comparison renders use the same pixel phase.
        /// </summary>
        /// <remarks>
        /// Every mode samples pixel centres now, so this is kept only so existing call
        /// sites keep compiling; it no longer changes the render.
        /// </remarks>
        public static bool ForceCenteredSampling { get; set; }

        /// <summary>
        /// Runs the CTSS sub-pixel edge reconstruction pass (internal edges). On by
        /// default; the pass is skipped when it is false, which is how its contribution is
        /// measured and how the editor can turn it off while it is being tuned.
        /// </summary>
        public static bool CtssSerEnabled { get; set; } = true;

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
        /// Is checkerboard rendering enabled (renders half the pixels each frame).
        /// </summary>
        public static bool CheckerboardRenderingEnabled => CheckerboardOverride
            ?? (!DeterministicCapture && (EngineSettings.Instance?.CheckerboardRendering ?? false));

        /// <summary>
        /// Optional runtime override for checkerboard rendering. CLI tests use it to
        /// exercise the editor's default half-resolution path without touching settings.
        /// </summary>
        public static bool? CheckerboardOverride { get; set; }

        /// <summary>
        /// Optional runtime override for the voxel rendering toggle. CLI test hooks use
        /// this so a headless run never rewrites the user's persisted settings.
        /// </summary>
        public static bool? VoxelModeOverride { get; set; }

        /// <summary>Optional runtime override for the voxel grid resolution.</summary>
        public static int? VoxelResolutionOverride { get; set; }

        /// <summary>True when the voxelized SDF path should render this frame.</summary>
        public static bool VoxelRenderingEnabled =>
            VoxelModeOverride ?? (EngineSettings.Instance?.VoxelSdfRendering ?? false);

        /// <summary>Grid points along each axis of a voxel clipmap level.</summary>
        public static int VoxelGridResolution =>
            VoxelResolutionOverride ?? (EngineSettings.Instance?.VoxelGridResolution ?? 96);

        /// <summary>Maximum newly baked cells processed per frame while streaming.</summary>
        public static int VoxelUpdateCellBudget =>
            EngineSettings.Instance?.VoxelUpdateCellBudget ?? VoxelClipmapRenderer.DefaultCellBudget;

        /// <summary>The voxel clipmap renderer owned by this pipeline, if it has run.</summary>
        public VoxelClipmapRenderer? VoxelClipmap => voxelClipmap;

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

        private readonly List<IconRecord> iconRecords = [];
        private readonly Dictionary<(World? World, uint EntityId), int> iconSlots = [];
        private RWBuffer<uint>? iconIdBuffer;
        private bool iconIdsDirty;

        // Custom Shapes
        private readonly Dictionary<uint, HandleShape> customShapes = [];
        private RWBuffer<uint>? customShapeIdBuffer;
        // One-element structured buffer used to hand a single HandleShape to the
        // shape shader (struct uniforms are not supported by the packed cbuffer).
        private StructuredBuffer<HandleShape>? customShapeBuffer;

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
        // Output the selected denoise channel does not write. D3D11 rejects a dispatch that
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
        private bool lastFrameWasVoxel;
        private bool lastFrameCheckerboard;
        private Camera? lastRenderCamera;

        // DivisionCompute post-processing. It shares the pipeline device, so the
        // effect chain runs GPU-to-GPU with no upload or readback.
        private DivisionPostProcess? divisionPostProcess;
        private bool divisionPostUnavailable;

        // Reused every frame so collecting custom effects does not allocate. The post
        // stage consumes it synchronously before the next render step.
        private readonly List<CustomPostProcessComponent> customEffectBuffer = [];

        // Input context
        private IInputContext? inputContext;

        // Textures
        private bool rebuildTextureBuffer = true;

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
            Context ??= EnsureContext();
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
            // Check if we're in embedded mode
            int flippedY, index;
            if (Mode == RunMode.Embedded)
            {
                if (HandleIds == null || screenX < 0 || screenY < 0 ||
                    screenX >= EmbeddedWidth || screenY >= EmbeddedHeight) return 0;

                flippedY = EmbeddedHeight - 1 - screenY;
                index = screenX + flippedY * EmbeddedWidth;

                // Validate index bounds
                if (index < 0 || index >= HandleIds.Length) return 0;
                return HandleIds[index];
            }

            // Original windowed mode
            if (RendererWindow == null || HandleIds == null || screenX < 0 || screenY < 0 ||
                screenX >= RendererWindow?.Size.X || screenY >= RendererWindow?.Size.Y) return 0;

            int width = RendererWindow!.Size.X;
            flippedY = RendererWindow.Size.Y - 1 - screenY;
            index = screenX + flippedY * width;

            if (index < 0 || index >= HandleIds.Length) return 0;
            return HandleIds[index];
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
            int flippedY, index;

            if (Mode == RunMode.Embedded)
            {
                if (iconIdBuffer == null || IconIds == null || screenX < 0 || screenY < 0 ||
                    screenX >= EmbeddedWidth || screenY >= EmbeddedHeight) return false;

                flippedY = EmbeddedHeight - 1 - screenY;
                index = screenX + flippedY * EmbeddedWidth;

                if (index < 0 || index >= IconIds.Length) return false;
            }
            else
            {
                if (RendererWindow == null || iconIdBuffer == null || IconIds == null ||
                    screenX < 0 || screenY < 0 ||
                    screenX >= RendererWindow.Size.X || screenY >= RendererWindow.Size.Y) return false;

                int width = RendererWindow.Size.X;
                int height = RendererWindow.Size.Y;
                flippedY = height - 1 - screenY;
                index = screenX + flippedY * width;

                if (index < 0 || index >= IconIds.Length) return false;
            }

            // Icons are stored as icon slot + 1 so 0 (the zero-initialised buffer) means
            // "no icon" while slot 0 remains selectable.
            uint packed = IconIds[index];
            if (packed == 0) return false;

            lock (SyncLock)
            {
                int slot = (int)(packed - 1);
                if (slot < 0 || slot >= iconRecords.Count) return false;

                IconRecord record = iconRecords[slot];
                world = record.World;
                entityId = record.EntityId;
                return true;
            }
        }

        /// <summary>
        /// Tries to get the entity ID of an editor icon at a specified screen point. Prefer
        /// the overload that also returns the owning world: entity IDs collide across worlds.
        /// </summary>
        public bool TryGetIconAtPosition(int screenX, int screenY, out uint entityId)
            => TryGetIconAtPosition(screenX, screenY, out _, out entityId);

        /// <summary>
        /// Returns a custom shape index if there is one at a specified screen point.
        /// </summary>
        /// <param name="screenX">Rendered pixel X coord</param>
        /// <param name="screenY">Rendered pixel Y coord</param>
        /// <returns>Custom shape index</returns>
        public uint GetCustomShapeAtPosition(int screenX, int screenY)
        {
            int flippedY, index;
            if (Mode == RunMode.Embedded)
            {
                if (customShapeIdBuffer == null || CustomShapeIds == null || screenX < 0 || screenY < 0 ||
                    screenX >= EmbeddedWidth || screenY >= EmbeddedHeight) return 0;

                flippedY = EmbeddedHeight - 1 - screenY;
                index = screenX + flippedY * EmbeddedWidth;

                if (index < 0 || index >= CustomShapeIds.Length) return 0;
                return CustomShapeIds[index];
            }

            if (RendererWindow == null || customShapeIdBuffer == null || CustomShapeIds == null || screenX < 0 || screenY < 0 ||
                screenX >= RendererWindow.Size.X || screenY >= RendererWindow.Size.Y) return 0;

            int width = RendererWindow.Size.X;
            int height = RendererWindow.Size.Y;
            flippedY = height - 1 - screenY;
            index = screenX + flippedY * width;

            if (index < 0 || index >= CustomShapeIds.Length) return 0;
            return CustomShapeIds[index];
        }

        /// <summary>
        /// Notifies the render pipeline of the current mouse position to update focused handles.
        /// </summary>
        /// <param name="mouseX">Mouse X position</param>
        /// <param name="mouseY">Mouse Y position</param>
        public void UpdateHoveredHandle(int mouseX, int mouseY)
        {
            lock (SyncLock)
            {
                if (HandleIds == null) return;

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
                if (index < 0 || index >= HandleIds.Length)
                {
                    currentHoveredHandle = 0;
                    return;
                }
                currentHoveredHandle = HandleIds[index];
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
            Context = EnsureContext();
            Debug.Info("Renderer: Using DivisionCompute D3D11 device");
            Context.DeviceLost += Device_DeviceLost;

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
            Stopwatch sw = Stopwatch.StartNew();
            double last = sw.Elapsed.TotalSeconds;
            int frameCount = 0;
            double fpsUpdateTimer = 0;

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
                ConvertPixelsToBgra(frameWidth, frameHeight);
                FrameAvailable?.Invoke();
            }
        }

        #endregion embeddedRendering

        /// <summary>
        /// Creates the DivisionCompute device on first use.
        /// </summary>
        private DivisionComputeContext EnsureContext() => Context ??= new DivisionComputeContext();

        /// <summary>
        /// Warns once at startup when the on-disk shader cache is empty: the first frame then
        /// has to compile the raymarch shader, which takes minutes and looks like a hang.
        /// </summary>
        private static void WarnIfShaderCacheCold()
        {
            try
            {
                if (System.Environment.GetEnvironmentVariable("DIVISION_DISABLE_SHADER_CACHE") is "1" or "true")
                {
                    Debug.Warning("Renderer: shader cache disabled - the first frame compiles every shader " +
                                  "and can take several minutes");
                    return;
                }

                string cacheDirectory = Path.Combine(
                    System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                    "DivisionEngine", "ShaderCache");

                if (!Directory.Exists(cacheDirectory) ||
                    Directory.GetFiles(cacheDirectory).Length == 0)
                {
                    Debug.Warning("Renderer: shader cache is empty - the raymarch shader compiles in the " +
                                  "background on first use; the editor stays responsive. The optimized " +
                                  "variant is compiled in the background afterwards.");
                }
            }
            catch
            {
                // Diagnostics must never prevent startup.
            }
        }

        /// <summary>
        /// Makes sure one of the very large shaders is available before a frame takes
        /// <see cref="SyncLock"/>. The translation and D3DCompile work runs on a worker
        /// thread; in the editor (and the windowed player) the frame is skipped while it
        /// runs so the UI thread never waits minutes on a compile. Headless/offscreen
        /// callers wait for the result because they need a complete frame.
        /// </summary>
        /// <returns>True when the shader is compiled and ready to dispatch.</returns>
        private bool EnsureShaderReady(Type shaderType, ShaderFlags flags)
        {
            // Development hook: the voxel raymarch shader is the largest one in the engine and
            // O3 costs tens of minutes to compile. Skipping optimization is much faster and is
            // enough to inspect a frame; set DIVISION_VOXEL_SHADER_SKIP_OPT=1. The flag is part
            // of the bytecode cache key, so this never replaces the optimized binary.
            if (shaderType == typeof(VoxelSDFShader3D) &&
                System.Environment.GetEnvironmentVariable("DIVISION_VOXEL_SHADER_SKIP_OPT") is "1" or "true")
                flags = ShaderFlags.SkipOptimization;

            // Development hook: compile the optimized variant directly instead of the fast
            // variant followed by the background optimized pass. This is how the worth of that
            // background pass is measured: bench with and without DIVISION_SDF_SHADER_OPT=1.
            if (shaderType == typeof(SDFShader3D) &&
                System.Environment.GetEnvironmentVariable("DIVISION_SDF_SHADER_OPT") is "1" or "true")
                flags = ShaderFlags.None;

            PendingShaderCompile pending;
            lock (SyncLock)
            {
                if (shaders.ContainsKey(shaderType))
                {
                    if (shaderType == typeof(SDFShader3D)) TrySwapOptimizedSdfShader();
                    return true;
                }

                if (failedShaderCompiles.Contains(shaderType)) return false;

                if (!pendingShaderCompiles.TryGetValue(shaderType, out PendingShaderCompile? existing))
                {
                    existing = new PendingShaderCompile
                    {
                        StartedTicks = Stopwatch.GetTimestamp(),
                        Task = Task.Run(() => CompileShaderOnWorker(shaderType, flags))
                    };
                    pendingShaderCompiles[shaderType] = existing;
                    Debug.Info($"Renderer: compiling '{shaderType.Name}' in the background");
                }
                pending = existing;
            }

            Task<HLSLCompilationResult?> task = pending.Task!;
            if (!task.IsCompleted)
            {
                // Keep the editor's UI thread responsive: skip this frame and present the
                // previous one. Only headless/offscreen renders can afford to wait.
                if (!offscreenRendering) return false;
                task.Wait();
            }

            HLSLCompilationResult? compilation = task.Status == TaskStatus.RanToCompletion ? task.Result : null;
            if (compilation is not { IsSuccess: true })
            {
                lock (SyncLock)
                {
                    pendingShaderCompiles.Remove(shaderType);
                    failedShaderCompiles.Add(shaderType);
                }
                Debug.Error($"Renderer: '{shaderType.Name}' failed to compile; frames that need it are skipped");
                return false;
            }

            try
            {
                lock (SyncLock)
                {
                    pendingShaderCompiles.Remove(shaderType);
                    // A reload may have installed a fresh shader while the worker ran.
                    if (!shaders.ContainsKey(shaderType))
                        shaders[shaderType] = Context!.CreateShader(compilation, shaderType);
                }

                double elapsedMs = (Stopwatch.GetTimestamp() - pending.StartedTicks) * 1000.0 / Stopwatch.Frequency;
                Debug.Info($"Renderer: '{shaderType.Name}' ready in {elapsedMs:F0} ms (background compile)");
            }
            catch (Exception ex)
            {
                lock (SyncLock)
                {
                    pendingShaderCompiles.Remove(shaderType);
                    failedShaderCompiles.Add(shaderType);
                }
                Debug.Error($"Renderer: failed to create the compiled '{shaderType.Name}'", ex);
                return false;
            }

            if (shaderType == typeof(SDFShader3D)) StartOptimizedSdfCompile();
            return true;
        }

        /// <summary>
        /// Translates and compiles a shader on a worker thread. Only CPU work happens
        /// here; creating the D3D shader object stays on the render thread.
        /// </summary>
        private static HLSLCompilationResult? CompileShaderOnWorker(Type shaderType, ShaderFlags flags)
        {
            try
            {
                // Subscribe before the first compile: the editor task list is fed from the
                // compiler log, and the first-frame compile is the multi-minute one.
                ShaderCompileMonitor.EnsureSubscribed();

                // Development hook: render with a dumped HLSL file instead of the C#
                // translation. This is how a shader refactor is A/B'd against the exact
                // previous HLSL (the CLI's --hlsl dump is the input) without reverting source.
                HLSLCompilationResult? overrideCompilation = TryCompileHlslOverride(shaderType, flags);
                if (overrideCompilation is not null) return overrideCompilation;

                DivisionShaderCompiler compiler = new();
                HLSLTranslationResult translation = compiler.TranslateShader(shaderType);
                if (!translation.IsSuccess)
                {
                    Debug.Error($"Renderer: '{shaderType.Name}' translation failed: {translation.ErrorMessage}");
                    return null;
                }

                HLSLCompilationResult compilation = DivisionShaderCompiler.CompileHLSL(translation, flags);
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
        /// Compiles a shader from an HLSL file instead of translating its source.
        /// </summary>
        /// <remarks>
        /// Set <c>DIVISION_SHADER_HLSL_OVERRIDE</c> to <c>ShaderTypeName=path</c>
        /// (semicolon-separated for several shaders) to render with a previously dumped
        /// shader. The file must declare the same kernels and resources; the CLI's
        /// <c>compute compile --hlsl &lt;dir&gt;</c> writes compatible files. Used to diff a
        /// shader refactor against the exact HLSL it replaced.
        /// </remarks>
        private static HLSLCompilationResult? TryCompileHlslOverride(Type shaderType, ShaderFlags flags)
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
                    return DivisionShaderCompiler.CompileHLSL(translation, flags);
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
        /// When true, the renderer builds the optimized variant of the exact SDF shader in
        /// the background after the fast variant is ready and swaps it in when it finishes.
        /// That build is minutes of CPU and several GB of D3DCompiler memory every time the
        /// shader changes, so it is off by default; the editor exposes it as a setting and
        /// `DIVISION_SDF_SHADER_OPT=1` builds the optimized variant directly instead.
        /// `DIVISION_SDF_SHADER_OD=1` still disables it for a single run.
        /// </summary>
        public static bool CompileOptimizedSdfShader { get; set; } = false;

        /// <summary>
        /// Starts the one-time optimized compile in the background. The editor renders
        /// with the fast (unoptimized) variant in the meantime; the optimized shader is
        /// swapped in when ready and its bytecode is cached for the next launch.
        /// Set DIVISION_SDF_SHADER_OD=1 to keep the fast variant (dev iteration).
        /// </summary>
        private void StartOptimizedSdfCompile()
        {
            lock (SyncLock)
            {
                if (!CompileOptimizedSdfShader) return;
                if (optimizedSdfCompileStarted || usingOptimizedSdfShader || offscreenRendering) return;
                if (System.Environment.GetEnvironmentVariable("DIVISION_SDF_SHADER_OD") is "1" or "true") return;
                // Already running the optimized variant directly; nothing to build in the background.
                if (System.Environment.GetEnvironmentVariable("DIVISION_SDF_SHADER_OPT") is "1" or "true") return;

                optimizedSdfCompileStarted = true;

                lock (sharedOptimizedSdfCompileLock)
                {
                    if (sharedOptimizedSdfCompile is null || sharedOptimizedSdfCompile.IsCompleted)
                    {
                        Debug.Info("Renderer: compiling the optimized 'SDFShader3D' in the background (one-time; cached afterwards)");
                        sharedOptimizedSdfCompile = Task.Run(
                            () => CompileShaderOnWorker(typeof(SDFShader3D), ShaderFlags.None));
                    }
                    else
                    {
                        // Another pipeline (the previous project) is already building it; wait
                        // for that result instead of compiling the same shader a second time.
                        Debug.Info("Renderer: attaching to the optimized 'SDFShader3D' compile already running");
                    }

                    optimizedSdfCompileTask = sharedOptimizedSdfCompile;
                }
            }
        }

        /// <summary>
        /// Swaps the finished optimized SDF shader in. Runs on the render thread before
        /// the frame's dispatches, so disposing the previous shader is safe.
        /// </summary>
        private void TrySwapOptimizedSdfShader()
        {
            lock (SyncLock)
            {
                if (usingOptimizedSdfShader || optimizedSdfCompileTask is not { IsCompleted: true } task)
                    return;

                optimizedSdfCompileTask = null;
                if (task.Status != TaskStatus.RanToCompletion || task.Result is not { IsSuccess: true } compilation)
                {
                    Debug.Warning("Renderer: optimized SDF shader compile failed; keeping the fast variant");
                    return;
                }

                try
                {
                    DivisionShader optimized = Context!.CreateShader(compilation, typeof(SDFShader3D));
                    if (shaders.TryGetValue(typeof(SDFShader3D), out DivisionShader? previous))
                        previous.Dispose();
                    shaders[typeof(SDFShader3D)] = optimized;
                    usingOptimizedSdfShader = true;
                    Debug.Info("Renderer: switched to the optimized SDF shader");
                }
                catch (Exception ex)
                {
                    Debug.Warning("Renderer: failed to switch to the optimized SDF shader; keeping the fast variant", ex);
                }
            }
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
        /// Compiles a shader through the explicit translation/compile path. The voxel
        /// raymarch shader explicitly requests O3 because D3DCompiler's O1 default for
        /// this shader produced a much slower runtime. The O3 bytecode is cached, so
        /// the long first compile is paid only once.
        /// </summary>
        private DivisionShader CompileShaderWithFlags(Type shaderType)
        {
            // Development hook: the CTSS shader is large and D3DCompile's default
            // optimization can take many minutes. Compiling it unoptimized is much
            // faster and is enough to inspect a frame; set DIVISION_SDF_SHADER_OD=1.
            // The flag participates in the bytecode cache key, so this never silently
            // replaces the optimized binary used for performance measurements.
            if (shaderType == typeof(SDFShader3D) &&
                (System.Environment.GetEnvironmentVariable("DIVISION_SDF_SHADER_OD") is "1" or "true"))
            {
                HLSLTranslationResult odTranslation = Context!.Compiler.TranslateShader(shaderType);
                if (!odTranslation.IsSuccess)
                    throw new InvalidOperationException(odTranslation.ErrorMessage);

                HLSLCompilationResult odCompilation = DivisionShaderCompiler.CompileHLSL(
                    odTranslation, ShaderFlags.SkipOptimization);
                if (!odCompilation.IsSuccess)
                    throw new InvalidOperationException(odCompilation.DebugMessage);

                return Context.CreateShader(odCompilation, shaderType);
            }

            if (shaderType != typeof(VoxelSDFShader3D))
                return Context!.CompileShader(shaderType);

            // Development hook: the voxel raymarch shader is the largest one in the engine
            // and O3 costs tens of minutes to compile. Skipping optimization is much faster
            // and is enough to inspect a frame; set DIVISION_VOXEL_SHADER_SKIP_OPT=1. The
            // flag participates in the bytecode cache key, so this never replaces the
            // optimized binary used for measurements.
            ShaderFlags voxelFlags =
                System.Environment.GetEnvironmentVariable("DIVISION_VOXEL_SHADER_SKIP_OPT") is "1" or "true"
                    ? ShaderFlags.SkipOptimization
                    : ShaderFlags.OptimizationLevel3;

            HLSLTranslationResult translation = Context!.Compiler.TranslateShader(shaderType);
            if (!translation.IsSuccess)
                throw new InvalidOperationException(translation.ErrorMessage);

            HLSLCompilationResult compilation = DivisionShaderCompiler.CompileHLSL(
                translation, voxelFlags);
            if (!compilation.IsSuccess)
                throw new InvalidOperationException(compilation.DebugMessage);

            return Context.CreateShader(compilation, shaderType);
        }

        /// <summary>
        /// Drops every compiled shader so the next frame picks up freshly compiled
        /// bytecode. Call after recompiling shaders (the bytecode cache already holds
        /// the new entries).
        /// </summary>
        public void ReloadShaders()
        {
            int dropped;
            lock (SyncLock)
            {
                dropped = shaders.Count;
                foreach (DivisionShader shader in shaders.Values)
                    shader.Dispose();
                shaders.Clear();

                // The clipmap owns its own bake shader and grid textures; drop them
                // so the next frame rebuilds both against fresh code.
                voxelClipmap?.Dispose();
                voxelClipmap = null;

                // The post-processing shader may have been the one that failed before.
                divisionPostUnavailable = false;

                // Large-shader state: running worker compiles are detached and their
                // results ignored; the next frame restarts the fast/optimized chain.
                pendingShaderCompiles.Clear();
                failedShaderCompiles.Clear();
                optimizedSdfCompileTask = null;
                optimizedSdfCompileStarted = false;
                usingOptimizedSdfShader = false;

                // A running background build is now stale (it compiled the previous source).
                // Detach it so the next frame starts a compile of the current HLSL instead of
                // attaching to the old result.
                lock (sharedOptimizedSdfCompileLock) sharedOptimizedSdfCompile = null;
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
        public float4[]? RenderFixedFrames(int width, int height, int frameCount, double fixedDelta)
        {
            EnsureContext();
            if (boundWorld == null) BindCurrentWorld();
            if (boundWorld == null) throw new InvalidOperationException("No world is bound.");
            if (frameCount < 1) throw new ArgumentOutOfRangeException(nameof(frameCount), "At least one frame must be rendered.");
            if (width < 1 || height < 1) throw new ArgumentOutOfRangeException(nameof(width), "The render resolution must be positive.");

            // Offscreen callers need a complete frame: wait for large shaders instead
            // of skipping frames the way the editor's embedded loop does.
            bool wasOffscreen = offscreenRendering;
            offscreenRendering = true;
            try
            {
                for (int i = 0; i < frameCount; i++)
                    RenderFrame(fixedDelta, width, height, presentToGL: false);
                return Pixels;
            }
            finally
            {
                offscreenRendering = wasOffscreen;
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
            offscreenRendering = true;
            try
            {
                RenderFrame(1.0 / 60.0, width, height, presentToGL: false);
                RenderFrame(1.0 / 60.0, width, height, presentToGL: false);
                return Pixels;
            }
            finally
            {
                offscreenRendering = wasOffscreen;
            }
        }

        #region benchmark

        /// <summary>
        /// Result of an offscreen render benchmark.
        /// </summary>
        public sealed class BenchmarkResult(int width, int height, int frames, double averageMs, double medianMs, double p95Ms)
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
            offscreenRendering = true;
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
                    RenderFrame(1.0 / 60.0, width, height, presentToGL: false);
                    sw.Stop();
                    times[i] = sw.Elapsed.TotalMilliseconds;
                }
            }
            finally
            {
                offscreenRendering = wasOffscreen;
            }

            Array.Sort(times);
            double average = 0;
            foreach (double t in times) average += t;
            average /= frames;

            double median = times[frames / 2];
            double p95 = times[Math.Min(frames - 1, (int)(frames * 0.95))];
            return new BenchmarkResult(width, height, frames, average, median, p95);
        }

        private void MoveActiveCamera(float deltaX)
        {
            if (boundWorld == null) return;
            foreach ((uint id, Transform transform) in boundWorld.QueryData<Transform>())
            {
                if (!boundWorld.HasComponent<Camera>(id)) continue;
                Camera? camera = boundWorld.GetComponent<Camera>(id);
                if (camera is not { isActive: true }) continue;
                transform.position += new float3(deltaX, 0f, 0f);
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
                CleanupResources();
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

                // Load DivisionCompute device
                Context = EnsureContext();
                Debug.Info("Renderer: Using DivisionCompute D3D11 device");
                Context.DeviceLost += Device_DeviceLost;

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
        /// Debug and attempt to rebuild on device lost.
        /// </summary>
        private void Device_DeviceLost(string reason)
        {
            deviceLost = true;
            Debug.Error($"Renderer: Graphics Device Lost!\nCause: {reason}");
            lock (SyncLock)
            {
                try { Context?.Dispose(); }
                catch (Exception ex) { Debug.Warning("Renderer: failed to dispose the lost context", ex); }
                Context = null;

                // The input context belongs to the window, not the device, so keep it alive.
                CleanupResources(disposeInputContext: false);
            }
        }

        /// <summary>
        /// Rebuilds the compute device and every resource that belonged to a lost one.
        /// </summary>
        private void RecoverDevice()
        {
            lock (SyncLock)
            {
                try
                {
                    Context?.Dispose();
                    Context = null;
                    CleanupResources(disposeInputContext: false);
                    Context = EnsureContext();
                    deviceLost = false;
                    Debug.Info("Renderer: recovered from device loss - device and resources recreated");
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

            ID3D11DeviceContext context = Context.Context;

            // The LOD anchor moves with the camera; the metadata is small, so it is
            // refreshed every frame rather than tracked with a dirty flag.
            if (TerrainSystem.AllTerrainMetadata.Length > 0)
                terrainMetadataBuffer.SetData(context, TerrainSystem.AllTerrainMetadata);
            if (TerrainSystem.AllTerrainChunkInfo.Length > 0)
                context.UpdateSubresource(TerrainSystem.AllTerrainChunkInfo, terrainChunkInfoBuffer.Resource, 0, 0, 0, null);

            terrainUploadScratch.Clear();
            TerrainSystem.ConsumeTerrainUploads(terrainUploadScratch);

            foreach ((int offset, int count) in terrainUploadScratch)
            {
                if (offset < 0 || count <= 0 || offset + count > TerrainSystem.AllTerrainData.Length)
                    continue;

                int byteOffset = offset * 16;
                int byteCount = count * 16;
                Box box = new Box(byteOffset, 0, 0, byteOffset + byteCount, 1, 1);
                context.UpdateSubresource(
                    new ReadOnlySpan<float4>(TerrainSystem.AllTerrainData, offset, count),
                    terrainHeightBuffer.Resource, 0, 0, 0, box);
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
                dsdfNodeBuffer != null && dsdfChainBuffer != null && dsdfMaterialBuffer != null)
                return;

            DsdfSceneSnapshot snapshot = DsdfScenePrograms.Snapshot();
            dsdfNodeBuffer?.Dispose();
            dsdfChainBuffer?.Dispose();
            dsdfMaterialBuffer?.Dispose();
            dsdfNodeBuffer = Context.CreateStructuredBuffer(snapshot.Instructions.Length > 0
                ? snapshot.Instructions
                : new DsdfPreviewNode[1]);
            dsdfChainBuffer = Context.CreateStructuredBuffer(snapshot.Chains.Length > 0
                ? snapshot.Chains
                : new DsdfPreviewChainOp[1]);
            dsdfMaterialBuffer = Context.CreateStructuredBuffer(snapshot.Materials.Length > 0
                ? snapshot.Materials
                : new DSDFMaterialDTO[1]);
            dsdfProgramVersion = snapshot.Version;
        }

        private void RenderFrame(double delta, int texWidth, int texHeight, bool presentToGL)
        {
            DeltaTime = delta; // Track frame time
            Time += delta;

            if (deviceLost) RecoverDevice();

            if (Context == null)
            {
                Debug.Warning("Renderer: No graphics device available, skipping rendering");
                return;
            }

            // DivisionCompute exposes device removal as a poll instead of an event.
            Context.CheckDeviceLost();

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
            // wait for it. Voxel mode compiles its own (opt-in) shader the same way.
            // The voxel path does not evaluate DSDF graphs; a scene with a DSDF instance
            // renders through the exact shader, which does.
            bool hasDsdfInstances = false;
            foreach (World world in renderWorlds)
            {
                using IEnumerator<(uint, DSDFInstance)> query =
                    world.QueryData<DSDFInstance>().GetEnumerator();
                if (query.MoveNext())
                {
                    hasDsdfInstances = true;
                    break;
                }
            }
            bool useVoxelPath = VoxelRenderingEnabled && !hasDsdfInstances;

            bool largeShaderReady = useVoxelPath
                ? EnsureShaderReady(typeof(VoxelSDFShader3D), ShaderFlags.OptimizationLevel3)
                : EnsureShaderReady(typeof(SDFShader3D), ShaderFlags.SkipOptimization);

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

            int lowResWidth = math.max(1, texWidth / 4),
                lowResHeight = math.max(1, texHeight / 4);

            SDFWorldDTO worldDTO;
            SDFObjectDTO[] sdfObjDTO;
            SDFLightDTO[] sdfLightsDTO;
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
                SDFRenderSystem.SetFrameView(combined);
            }

            // A world without geometry still has a sky to draw, but the shader reads the
            // object count from the buffer length and the buffer cannot be empty.
            int sceneObjectCount = sdfObjDTO.Length;
            if (sceneObjectCount < 1) sdfObjDTO = [EmptyWorldObject];

            try
            {
                // Resolve the camera before the frame targets are created: whether the
                // denoiser targets are needed decides which of them get allocated. The
                // same camera (and entity) drives the post-process stage below.
                (Camera? renderCamera, PostProcessing? renderPostProcess, uint? renderCameraEntityId) =
                    FindPostProcessCamera();
                // Denoise settings live on the camera (the PostProcessing component carries
                // the rest of the post chain).
                bool denoiseWanted = renderCamera is { enableDenoise: true, denoiseStrength: > 0f };

                // The frame counter drives both the stochastic sample sequences and the
                // temporal anti-aliasing jitter, so it is resolved once and shared by the
                // SDF pass (which applies the offset) and the resolve (which undoes it).
                int frameIndex = FrameCountOverride ?? TimeSystem.FrameCount;
                // The post-process stage, which owns the TAA resolve, is skipped when
                // there is no PostProcessing component or a debug view replaces the final
                // image. Applying jitter in those cases leaves an unresolved, shimmering
                // frame, so only jitter when the resolve will actually run.
                bool taaResolveAvailable = renderPostProcess is not null &&
                    CurrentDebugMode == DebugMode.None;
                float2 cameraJitter = renderCamera is { enableTaa: true } && taaResolveAvailable
                    ? TaaJitter.Compute(frameIndex, renderCamera.taaJitterScale)
                    : float2.zero;

                lock (SyncLock)
                {
                    // Build render texture
                    if (renderTex == null || renderTex.Width != texWidth || renderTex.Height != texHeight || Pixels == null)
                    {
                        renderTex?.Dispose();
                        renderTex = Context!.CreateRWTexture2D<float4>(texWidth, texHeight);
                        Pixels = new float4[texWidth * texHeight];
                    }

                    // Cone-edge mask for CTSS. ExecuteEdge writes the UAV; CopyTo makes
                    // an SRV copy for Execute (D3D11 disallows consuming the same texture
                    // as a UAV and an SRV in one dispatch).
                    if (ctssEdgeTex == null || ctssEdgeTex.Width != texWidth || ctssEdgeTex.Height != texHeight)
                    {
                        ctssEdgeTex?.Dispose();
                        ctssEdgeTex = Context!.CreateRWTexture2D<float4>(texWidth, texHeight);
                    }
                    if (ctssEdgeReadTex == null || ctssEdgeReadTex.Width != texWidth || ctssEdgeReadTex.Height != texHeight)
                    {
                        ctssEdgeReadTex?.Dispose();
                        ctssEdgeReadTex = Context!.CreateRWTexture2D<float4>(texWidth, texHeight);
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
                        HasIdReadback = false;
                    }


                    // Build handle ID buffer
                    if (handleIdBuffer == null || handleIdBuffer.Length != (texWidth * texHeight) || HandleIds == null)
                    {
                        handleIdBuffer?.Dispose();
                        handleIdBuffer = Context!.CreateRWBuffer<uint>(texWidth * texHeight);
                        HandleIds = new uint[texWidth * texHeight];
                        HasIdReadback = false;
                    }

                    // Build custom shape ID buffer
                    if (customShapeIdBuffer == null || customShapeIdBuffer.Length != (texWidth * texHeight))
                    {
                        customShapeIdBuffer?.Dispose();
                        customShapeIdBuffer = Context!.CreateRWBuffer<uint>(texWidth * texHeight);
                        CustomShapeIds = new uint[texWidth * texHeight];
                        HasIdReadback = false;
                    }

                    // Build icon ID buffer
                    if (iconIdBuffer == null || iconIdBuffer.Length != (texWidth * texHeight))
                    {
                        iconIdBuffer?.Dispose();
                        iconIdBuffer = Context!.CreateRWBuffer<uint>(texWidth * texHeight);
                        IconIds = new uint[texWidth * texHeight];
                        iconIdsDirty = false;
                        HasIdReadback = false;
                    }

                    // Build kernel buffer
                    if (kernelBuffer == null || ObjectIDs == null)
                    {
                        kernelBuffer?.Dispose();
                        kernelBuffer = Context!.CreateBuffer([1.0f / 16.0f, 1.0f / 4.0f, 3.0f / 8.0f, 1.0f / 4.0f, 1.0f / 16.0f]);
                    }

                    // Build and copy buffers
                    if (sdfObjBuffer?.Length != sdfObjDTO.Length)
                    {
                        sdfObjBuffer?.Dispose();
                        sdfObjBuffer = Context?.CreateStructuredBuffer(sdfObjDTO);
                    }
                    else sdfObjBuffer.SetData(Context!.Context, sdfObjDTO);
                    if (sdfObjBuffer == null) return;

                    if (lightsBuffer?.Length != sdfLightsDTO.Length)
                    {
                        lightsBuffer?.Dispose();
                        lightsBuffer = Context?.CreateStructuredBuffer(sdfLightsDTO);
                    }
                    else lightsBuffer.SetData(Context!.Context, sdfLightsDTO);
                    if (lightsBuffer == null) return;

                    if (rebuildTextureBuffer && TextureSystem.AllTextureData != null && TextureSystem.AllTextureMetadata != null)
                    {
                        textureBuffer?.Dispose();
                        textureBuffer = Context?.CreateBuffer(TextureSystem.AllTextureData);
                        if (textureBuffer == null) return;

                        textureMetaBuffer?.Dispose();
                        textureMetaBuffer = Context?.CreateStructuredBuffer(TextureSystem.AllTextureMetadata);
                        if (textureMetaBuffer == null) return;

                        TextureSystem.FreeCPUTextureData();
                        rebuildTextureBuffer = false;
                    }

                    if (rebuildTerrainBuffer && TerrainSystem.AllTerrainData != null && TerrainSystem.AllTerrainMetadata != null)
                    {
                        // Scenes without terrain still need non-empty buffers to bind.
                        float4[] heights = TerrainSystem.AllTerrainData is { Length: > 0 } h ? h : new float4[1];
                        int4[] chunkInfo = TerrainSystem.AllTerrainChunkInfo is { Length: > 0 } c ? c : new int4[1];
                        TerrainDTO[] metas = TerrainSystem.AllTerrainMetadata is { Length: > 0 } m ? m : new TerrainDTO[1];

                        terrainHeightBuffer?.Dispose();
                        terrainHeightBuffer = Context?.CreateBuffer(heights);
                        terrainChunkInfoBuffer?.Dispose();
                        terrainChunkInfoBuffer = Context?.CreateBuffer(chunkInfo);
                        terrainMetadataBuffer?.Dispose();
                        terrainMetadataBuffer = Context?.CreateStructuredBuffer(metas);
                        rebuildTerrainBuffer = false;
                    }
                    else if (!rebuildTerrainBuffer)
                    {
                        // Streamed chunks and the per-frame LOD anchor upload
                        // incrementally instead of rebuilding the whole buffer.
                        UpdateTerrainBuffers();
                    }

                    // Checkerboard rendering toggle
                    int checkerboardEnabled = CheckerboardRenderingEnabled ? 1 : 0;
                    int shaderFrameCount = frameIndex;
                    int dispatchWidth, dispatchHeight;
                    if (CheckerboardRenderingEnabled)
                    {
                        dispatchWidth = (texWidth + 1) / 2;
                        dispatchHeight = texHeight;
                    }
                    else
                    {
                        dispatchWidth = texWidth;
                        dispatchHeight = texHeight;
                    }

                    // Quickly update the world data buffer
                    SDFRenderSystem.UploadWorldData(Context!, worldDTO);

                    // The voxel path needs non-empty bindings even for scenes without
                    // textures or terrain. The exact path has always relied on these
                    // dummy buffers being created during the terrain rebuild.
                    textureBuffer ??= Context!.CreateBuffer(new uint[1]);
                    textureMetaBuffer ??= Context!.CreateStructuredBuffer(new TextureMetadata[1]);
                    terrainHeightBuffer ??= Context!.CreateBuffer(new float4[1]);
                    terrainChunkInfoBuffer ??= Context!.CreateBuffer(new int4[1]);
                    terrainMetadataBuffer ??= Context!.CreateStructuredBuffer(new TerrainDTO[1]);
                    EnsureDsdfBuffers();

                    bool voxelFrame = useVoxelPath;
                    if (voxelFrame)
                    {
                        voxelClipmap ??= new VoxelClipmapRenderer();
                        voxelFrame = voxelClipmap.Update(
                            Context!, worldDTO, sdfObjDTO, sdfObjBuffer,
                            terrainHeightBuffer!, terrainChunkInfoBuffer!, terrainMetadataBuffer!,
                            TerrainSystem.DataVersion, VoxelGridResolution,
                            VoxelUpdateCellBudget);
                    }

                    if (voxelFrame)
                    {
                        DivisionShader voxelShader = GetShader(typeof(VoxelSDFShader3D));
                        voxelShader.SetFloat("width", texWidth);
                        voxelShader.SetFloat("height", texHeight);
                        voxelShader.SetFloat("aspect", texWidth / (float)texHeight);
                        voxelShader.SetInt("frameCount", shaderFrameCount);
                        voxelShader.SetInt("debugMode", (int)CurrentDebugMode);
                        voxelShader.SetInt("enableCheckerboard", checkerboardEnabled);
                        voxelClipmap!.Bind(voxelShader);
                        voxelShader.SetStructuredBuffer("worldData", SDFRenderSystem.WorldDataBuffer!);
                        voxelShader.SetRWTexture2D("outputTexture", renderTex!);
                        voxelShader.SetRWTexture2D("depthNormals", depthNormalsTex!);
                        voxelShader.SetRWBuffer("entityIdBuffer", objectIdBuffer!);
                        voxelShader.SetRWTexture2D("materialBuffer", materialTex!);
                        voxelShader.SetRWTexture2D("reflectionTexture", reflectionTex!);
                        voxelShader.SetRWTexture2D("refractionTexture", refractionTex!);
                        voxelShader.SetStructuredBuffer("sdfObjects", sdfObjBuffer);
                        voxelShader.SetStructuredBuffer("lights", lightsBuffer);
                        voxelShader.SetBuffer("textureData", textureBuffer!);
                        voxelShader.SetStructuredBuffer("textureMetadata", textureMetaBuffer!);
                        voxelShader.SetBuffer("terrainHeightData", terrainHeightBuffer!);
                        voxelShader.SetBuffer("terrainChunkInfo", terrainChunkInfoBuffer!);
                        voxelShader.SetStructuredBuffer("terrainMetadata", terrainMetadataBuffer!);
                        voxelShader.Dispatch2D(voxelShader.FindKernel("Execute"), dispatchWidth, dispatchHeight);
                    }
                    else
                    {
                        // CTSS settings live on the camera, like the other AA options. Pick
                        // the same camera the post chain will use.
                        Camera? sdfCamera = null;
                        foreach (var (_, _, camera, _) in (RenderActiveWorld ?? boundWorld)?.QueryData<Transform, Camera, PostProcessing>() ?? [])
                        {
                            sdfCamera = camera;
                            break;
                        }
                        if (sdfCamera is null)
                        {
                            foreach (var (_, camera) in (RenderActiveWorld ?? boundWorld)?.QueryData<Camera>() ?? [])
                            {
                                sdfCamera = camera;
                                break;
                            }
                        }
                        bool ctssEnabled = sdfCamera?.enableCtss == true;

                        DivisionShader sdfShader = GetShader(typeof(SDFShader3D));
                        sdfShader.SetFloat("width", texWidth);
                        sdfShader.SetFloat("height", texHeight);
                        sdfShader.SetFloat("aspect", texWidth / (float)texHeight);
                        sdfShader.SetInt("frameCount", shaderFrameCount);
                        sdfShader.SetInt("debugMode", (int)CurrentDebugMode);
                        sdfShader.SetInt("enableCheckerboard", checkerboardEnabled);
                        sdfShader.SetInt("enableCtss", ctssEnabled ? 1 : 0);
                        sdfShader.SetInt("sampleCenter", ForceCenteredSampling ? 1 : 0);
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
                        sdfShader.SetStructuredBuffer("worldData", SDFRenderSystem.WorldDataBuffer!);
                        sdfShader.SetRWTexture2D("outputTexture", renderTex!);
                        sdfShader.SetRWTexture2D("edgeMaskWrite", ctssEdgeTex!);
                        sdfShader.SetTexture2D("edgeMaskRead", ctssEdgeReadTex!);
                        sdfShader.SetRWTexture2D("depthNormals", depthNormalsTex!);
                        sdfShader.SetRWTexture2D("primaryPosition", primaryPositionTex!);
                        sdfShader.SetRWBuffer("entityIdBuffer", objectIdBuffer!);
                        sdfShader.SetRWTexture2D("materialBuffer", materialTex!);
                        sdfShader.SetRWTexture2D("reflectionTexture", reflectionTex!);
                        sdfShader.SetRWTexture2D("refractionTexture", refractionTex!);
                        sdfShader.SetStructuredBuffer("sdfObjects", sdfObjBuffer);
                        sdfShader.SetStructuredBuffer("lights", lightsBuffer);
                        sdfShader.SetBuffer("textureData", textureBuffer!);
                        sdfShader.SetStructuredBuffer("textureMetadata", textureMetaBuffer!);
                        sdfShader.SetBuffer("terrainHeightData", terrainHeightBuffer!);
                        sdfShader.SetBuffer("terrainChunkInfo", terrainChunkInfoBuffer!);
                        sdfShader.SetStructuredBuffer("terrainMetadata", terrainMetadataBuffer!);
                        sdfShader.SetStructuredBuffer("dsdfNodes", dsdfNodeBuffer!);
                        sdfShader.SetStructuredBuffer("dsdfChains", dsdfChainBuffer!);
                        sdfShader.SetStructuredBuffer("dsdfMaterials", dsdfMaterialBuffer!);
                        if (ctssEnabled)
                        {
                            sdfShader.Dispatch2D(sdfShader.FindKernel("ExecuteEdge"), dispatchWidth, dispatchHeight);
                            ctssEdgeTex!.CopyTo(Context!.Context, ctssEdgeReadTex!);
                        }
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
                        if (ctssEnabled)
                        {
                            int serKernel = sdfShader.FindKernel("ExecuteSer");
                            if (serKernel >= 0)
                                sdfShader.Dispatch2D(serKernel, dispatchWidth, dispatchHeight);
                        }

                        // Gated so a shader compiled from an older HLSL dump (see
                        // DIVISION_SHADER_HLSL_OVERRIDE) can still be dispatched.
                        int reflectionKernel = sdfShader.FindKernel("ExecuteReflection");
                        if (reflectionKernel >= 0)
                            sdfShader.Dispatch2D(reflectionKernel, dispatchWidth, dispatchHeight);
                        int refractionKernel = sdfShader.FindKernel("ExecuteRefraction");
                        if (refractionKernel >= 0)
                            sdfShader.Dispatch2D(refractionKernel, dispatchWidth, dispatchHeight);
                    }
                }

                RWTexture2D<float4>? currentTexture = renderTex;
                #region postProcessing

                // The camera was resolved before the frame targets were created (it also
                // decides whether the denoiser targets are needed).

                // Resolve (and optionally denoise) the frame. The SDF pass wrote three
                // linear radiance terms into separate targets; the filter ping-pongs the
                // two secondary terms and the resolve adds them back to the base and
                // applies the tonemapper. The resolve always runs, so a frame with the
                // denoiser disabled is tonemapped exactly once, as it always was.
                bool ctssDebugView = renderCamera is { enableCtss: true }
                    && renderCamera.debugCTSS is Camera.AntiAliasingDebugMode.CtssSamples
                        or Camera.AntiAliasingDebugMode.CtssCoverage;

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

                        // Switching render paths or cameras invalidates the accumulated
                        // radiance even when the depth buffer happens to line up.
                        bool voxelPath = useVoxelPath;
                        if (voxelPath != lastFrameWasVoxel || !ReferenceEquals(renderCamera, lastRenderCamera))
                            ResetDenoiseHistory();
                        lastFrameWasVoxel = voxelPath;
                        lastRenderCamera = renderCamera;

                        bool checkerboardNow = CheckerboardRenderingEnabled;
                        if (checkerboardNow != lastFrameCheckerboard)
                            ResetDenoiseHistory();
                        lastFrameCheckerboard = checkerboardNow;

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
                            temporal.SetInt("framePass", (FrameCountOverride ?? TimeSystem.FrameCount) & 1);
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
                            temporal.Dispatch2D(temporal.FindKernel("Execute"), texWidth, texHeight);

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
                            depthNormalsTex.CopyTo(Context!.Context, prevDepthNormalsTex);
                        }

                        if (!temporalRan) denoiseHistoryReady = false;

                        previousCameraFrame = frame;
                        hasPreviousCameraFrame = true;

                        DivisionShader resolve = GetShader(typeof(DenoiseResolveShader));
                        resolve.SetFloat("width", texWidth);
                        resolve.SetFloat("height", texHeight);
                        resolve.SetInt("enableAces",
                            (renderPostProcess?.enableAcesTonemapper ?? (worldDTO.enableAces == 1)) ? 1 : 0);
                        resolve.SetInt("channel", DenoiseChannelDebug);
                        resolve.SetTexture2D("inputColor", renderTex);
                        resolve.SetTexture2D("reflection", filteredReflection);
                        resolve.SetTexture2D("refraction", filteredRefraction);
                        resolve.SetRWTexture2D("outputTexture", postProcessTex);
                        resolve.Dispatch2D(resolve.FindKernel("Execute"), texWidth, texHeight);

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
                    currentTexture = RunDivisionPostProcess(renderPostProcess, renderCamera, texWidth, texHeight,
                        currentTexture, depthNormalsTex, customEffects, postView, cameraJitter, frameIndex);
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
                        handleShader.SetRWTexture2D("renderTexture", currentTexture!);
                        handleShader.SetRWBuffer("handleIdBuffer", handleIdBuffer!);
                        handleShader.Dispatch2D(handleShader.FindKernel("Execute"), texWidth, texHeight);
                    }
                }

                // Custom shapes (bounding boxes, etc.)
                if (customShapes.Count > 0)
                {
                    lock (SyncLock)
                    {
                        foreach (var (shapeId, shape) in customShapes)
                        {
                            DivisionShader shapeShader = GetShader(typeof(CustomShapeShader));
                            shapeShader.SetFloat("width", texWidth);
                            shapeShader.SetFloat("height", texHeight);
                            shapeShader.SetFloat("aspect", texWidth / (float)texHeight);
                            shapeShader.SetFloat("camScreenDist", worldDTO.camScreenDist);
                            shapeShader.SetVector("cameraOrigin", worldDTO.cameraOrigin);
                            shapeShader.SetVector("camForward", worldDTO.camForward);
                            shapeShader.SetVector("camRight", worldDTO.camRight);
                            shapeShader.SetVector("camUp", worldDTO.camUp);
                            shapeShader.SetUInt("shapeId", shapeId);

                            // The shape is a struct, which the packed uniform buffer cannot
                            // carry, so it travels in a one-element structured buffer.
                            customShapeBuffer ??= Context!.CreateStructuredBuffer([shape]);
                            customShapeBuffer.SetData(Context!.Context, [shape]);
                            shapeShader.SetStructuredBuffer("shapeData", customShapeBuffer);
                            shapeShader.SetRWTexture2D("renderTexture", currentTexture!);
                            shapeShader.SetRWBuffer("shapeIdBuffer", customShapeIdBuffer!);
                            shapeShader.Dispatch2D(shapeShader.FindKernel("Execute"), texWidth, texHeight);
                        }
                    }
                }

                // Editor Icons. The ID buffer is cleared before drawing because each
                // icon pass only writes the pixels it covers: without the clear, an
                // icon that moved or was hidden would leave pickable IDs behind.
                if (iconIdBuffer != null)
                {
                    lock (SyncLock)
                    {
                        bool hasIcons = iconRecords.Count > 0;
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
                            for (int iconSlot = 0; iconSlot < iconRecords.Count; iconSlot++)
                            {
                                IconRecord iconRecord = iconRecords[iconSlot];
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

                // Copy the final colour (OpenGL display / editor view) and the depth+normal
                // buffer (depth-of-field autofocus) back every frame.
                depthNormalsTex?.GetData(Context!.Context, DepthNormalPixels!);
                currentTexture?.GetData(Context!.Context, Pixels!);

                // The editor ID buffers only drive picking. They are read back when the
                // editor asks for them (a click, or the pointer moving over the render
                // view) instead of every frame; offscreen renders keep the eager readback
                // because the CLI tests inspect the IDs. At 4K the four buffers are
                // 20 B/px, i.e. ~166 MB of copy per frame that on-demand readback avoids.
                if (idReadbackRequested || offscreenRendering)
                {
                    idReadbackRequested = false;
                    objectIdBuffer?.GetData(Context!.Context, ObjectIDs!);
                    handleIdBuffer?.GetData(Context!.Context, HandleIds!);
                    iconIdBuffer?.GetData(Context!.Context, IconIds!);
                    customShapeIdBuffer?.GetData(Context!.Context, CustomShapeIds!);
                    HasIdReadback = true;
                }
            }
            catch (ObjectDisposedException ex)
            {
                Debug.Warning($"Renderer: Object disposed during rendering", ex);
                CleanupResources();
                return;
            }
            catch (InvalidOperationException ex)
            {
                Debug.Error($"Renderer: Invalid operation during DivisionCompute execution", ex);

                // Drop everything that belonged to the failing device before swapping it in:
                // otherwise the next frame re-binds shaders and textures from the dead device
                // and throws again, which used to create one new device per frame.
                lock (SyncLock)
                {
                    try { Context?.Dispose(); }
                    catch (Exception disposeEx) { Debug.Warning("Renderer: failed to dispose the failing context", disposeEx); }
                    Context = null;
                    CleanupResources(disposeInputContext: false);

                    try
                    {
                        Context = EnsureContext();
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

            FramesRendered++;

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
        /// Picks the camera the frame is post-processed with: the first one that carries
        /// <see cref="PostProcessing"/> settings, falling back to any camera. Run before the
        /// frame targets are created because the denoiser targets are only allocated for
        /// frames that will actually denoise.
        /// </summary>
        private (Camera? Camera, PostProcessing? PostProcess, uint? EntityId) FindPostProcessCamera()
        {
            World? world = RenderActiveWorld ?? boundWorld;
            if (world == null) return (null, null, null);

            foreach (var (cameraId, _, camera, postProcess) in world.QueryData<Transform, Camera, PostProcessing>())
                return (camera, postProcess, cameraId);
            foreach (var (cameraId, _, camera) in world.QueryData<Transform, Camera>())
                return (camera, null, cameraId);
            return (null, null, null);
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
            int frameIndex)
        {
            if (currentTexture == null) return currentTexture;

            // A failed post stage stays disabled: retrying it every frame would spam
            // the log and drop the frame anyway.
            if (divisionPostUnavailable) return currentTexture;

            try
            {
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
        /// Disposes of all managed memory and sets to null.
        /// </summary>
        /// <param name="disposeInputContext">
        /// Whether the window's input context should be disposed too. It belongs to the window,
        /// not to the compute device, so device recovery must leave it alone.
        /// </param>
        private void CleanupResources(bool disposeInputContext = true)
        {
            renderTex?.Dispose();
            postProcessTex?.Dispose();
            reflectionTex?.Dispose();
            refractionTex?.Dispose();
            reflectionA?.Dispose();
            reflectionB?.Dispose();
            refractionA?.Dispose();
            refractionB?.Dispose();
            denoiseScratch?.Dispose();
            historyReflectionA?.Dispose();
            historyReflectionB?.Dispose();
            historyRefractionA?.Dispose();
            historyRefractionB?.Dispose();
            prevDepthNormalsTex?.Dispose();
            materialTex?.Dispose();
            depthNormalsTex?.Dispose();
            primaryPositionTex?.Dispose();
            lowResDepthTex?.Dispose();
            lowResRenderTex?.Dispose();
            objectIdBuffer?.Dispose();
            handleIdBuffer?.Dispose();
            iconIdBuffer?.Dispose();
            customShapeIdBuffer?.Dispose();
            sdfObjBuffer?.Dispose();
            lightsBuffer?.Dispose();
            kernelBuffer?.Dispose();
            textureBuffer?.Dispose();
            textureMetaBuffer?.Dispose();
            terrainHeightBuffer?.Dispose();
            terrainChunkInfoBuffer?.Dispose();
            terrainMetadataBuffer?.Dispose();
            dsdfNodeBuffer?.Dispose();
            dsdfChainBuffer?.Dispose();
            dsdfMaterialBuffer?.Dispose();
            voxelClipmap?.Dispose();
            voxelClipmap = null;
            if (disposeInputContext)
            {
                inputContext?.Dispose(); // Rare null reference error here
                inputContext = null;
            }
            fxaaInputTex?.Dispose();
            ctssEdgeTex?.Dispose();
            ctssEdgeReadTex?.Dispose();
            customShapeBuffer?.Dispose();
            divisionPostProcess?.Dispose();

            foreach (DivisionShader shader in shaders.Values)
                shader.Dispose();
            shaders.Clear();

            // Large-shader compile state belongs to the dead device/context. Detach
            // in-flight CPU compiles and let the next frame restart them.
            pendingShaderCompiles.Clear();
            failedShaderCompiles.Clear();
            optimizedSdfCompileTask = null;
            optimizedSdfCompileStarted = false;
            usingOptimizedSdfShader = false;

            renderTex = null;
            ctssEdgeTex = null;
            ctssEdgeReadTex = null;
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
            lastFrameWasVoxel = false;
            lastFrameCheckerboard = false;
            depthNormalsTex = null;
            lowResDepthTex = null;
            lowResRenderTex = null;
            objectIdBuffer = null;
            handleIdBuffer = null;
            iconIdBuffer = null;
            iconIdsDirty = false;
            customShapeIdBuffer = null;
            HasIdReadback = false;
            idReadbackRequested = false;
            sdfObjBuffer = null;
            lightsBuffer = null;
            kernelBuffer = null;
            textureBuffer = null;
            textureMetaBuffer = null;
            terrainHeightBuffer = null;
            terrainChunkInfoBuffer = null;
            terrainMetadataBuffer = null;
            dsdfNodeBuffer = null;
            dsdfChainBuffer = null;
            dsdfMaterialBuffer = null;
            dsdfProgramVersion = -1;
            fxaaInputTex = null;
            customShapeBuffer = null;
            divisionPostProcess = null;

            // Force the CPU-side upload caches to be rebuilt against the new device.
            rebuildTextureBuffer = true;
            rebuildTerrainBuffer = true;
        }
    }
}
