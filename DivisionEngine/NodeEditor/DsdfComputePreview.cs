//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Dsdf;
using DivisionEngine.Graphics;
using DivisionEngine.Rendering;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace DivisionEngine.Editor.ViewModels
{
    /// <summary>
    /// GPU renderer for the Geometry Editor preview pane. It compiles the lightweight
    /// DSDF compute shader once through DivisionCompute, uploads the flattened preview
    /// program, dispatches one thread per pixel and reads the result back into an
    /// Avalonia bitmap. The CPU raymarcher remains the fallback when no D3D12 device or
    /// shader compilation is available.
    /// <para>
    /// The preview owns its own DivisionCompute context (a second D3D12 device next to the
    /// renderer's), because it runs independently of the render pipeline and keeps its
    /// program buffers alive between camera moves. It follows the same context options and
    /// shader-model configuration as the renderer; <see cref="Shutdown"/> releases it.
    /// </para>
    /// </summary>
    public static class DsdfComputePreview
    {
        private const float FieldOfView = 0.9f;
        private static readonly Lock Gate = new();
        private static readonly float3 SunDirection = Normalize(new float3(0.35f, 0.8f, 0.55f));
        private static readonly float3 SunRadiance = new(3.1f, 2.9f, 2.6f);

        private static DivisionComputeContext? context;
        private static DivisionShader? shader;
        private static RWTexture2D<float4>? outputTexture;
        private static int outputWidth;
        private static int outputHeight;
        private static Task<bool>? warmupTask;
        private static bool ready;
        private static string? error;

        // Device resources for the current preview program. The ViewModel reuses one
        // flattened program across camera moves, so the buffers can survive between
        // frames and only the uniforms change. That keeps orbit/zoom at interactive
        // rates instead of re-uploading the program every dispatch.
        private static DsdfPreviewProgram? resourceProgram;
        private static StructuredBuffer<DsdfPreviewNode>? resourceNodes;
        private static StructuredBuffer<DsdfPreviewChainOp>? resourceChains;
        private static StructuredBuffer<DsdfPreviewMaterial>? resourceMaterials;
        private static int resourceChainCount;
        private static int resourceMaterialCount;
        private static double lastRenderMilliseconds;

        /// <summary>True when the compute shader is compiled and ready to dispatch.</summary>
        public static bool IsReady
        {
            get { lock (Gate) return ready; }
        }

        /// <summary>Wall-clock time of the most recent dispatch and readback, in milliseconds.</summary>
        public static double LastRenderMilliseconds
        {
            get { lock (Gate) return lastRenderMilliseconds; }
        }

        /// <summary>Human-readable reason the GPU path is unavailable, if any.</summary>
        public static string? Error
        {
            get { lock (Gate) return error; }
        }

        /// <summary>
        /// Starts (or joins) the one-time shader compilation. Safe to call from the UI
        /// thread; compilation runs on a worker thread.
        /// </summary>
        public static Task<bool> WarmUpAsync()
        {
            lock (Gate)
            {
                if (ready) return Task.FromResult(true);
                warmupTask ??= Task.Run(Initialize);
                return warmupTask;
            }
        }

        private static bool Initialize()
        {
            DivisionComputeContext? newContext = null;
            try
            {
                // Use the engine's options factory so the preview follows the same
                // DIVISION_COMPUTE_* hooks (debug layer, GPU validation, WARP, shader model)
                // as the renderer and compiles matching cache entries. Its upload ring is
                // deliberately small: the preview only uploads a few small structured buffers.
                newContext = new DivisionComputeContext(
                    RenderPipeline.CreateComputeContextOptions(defaultUploadRingSizeInBytes: 16 * 1024 * 1024));
                HLSLTranslationResult translation = HLSLTranslationResult.Success(
                    DsdfPreviewShaderSource.HlslSource, ["Execute"], nameof(DsdfPreviewShader));
                HLSLCompilationResult compilation = DivisionShaderCompiler.CompileHLSL(
                    translation, RenderPipeline.ResolveDefaultShaderFlags(), newContext.Options.ShaderModel);
                if (!compilation.IsSuccess)
                {
                    error = "DSDF preview shader failed to compile: " + compilation.DebugMessage;
                    newContext.Dispose();
                    Debug.Warning(error);
                    return false;
                }

                DivisionShader newShader = newContext.CreateShader(compilation, typeof(DsdfPreviewShader));
                lock (Gate)
                {
                    context = newContext;
                    shader = newShader;
                    ready = true;
                    error = null;
                }
                // Ownership moved into the static fields; the finally must not dispose it.
                newContext = null;
                return true;
            }
            catch (Exception ex)
            {
                error = "GPU preview unavailable: " + ex.Message;
                Debug.Warning(error);
                return false;
            }
            finally
            {
                // Dispose the preview's second D3D12 device on any failure path (failed
                // compile, CreateShader throwing, ...) instead of leaking it for the
                // lifetime of the editor process.
                newContext?.Dispose();
            }
        }

        /// <summary>
        /// Releases the preview's D3D12 device and cached resources. Intended for app exit;
        /// a later <see cref="WarmUpAsync"/> recreates them. The preview owns a second
        /// context/device separate from the renderer's, so this is the only place it is
        /// released on the normal shutdown path.
        /// </summary>
        public static void Shutdown()
        {
            lock (Gate)
            {
                // GPU resources first, then the shader, then the context that owns them:
                // DivisionCompute resources must not be disposed after their context.
                resourceNodes?.Dispose();
                resourceChains?.Dispose();
                resourceMaterials?.Dispose();
                resourceNodes = null;
                resourceChains = null;
                resourceMaterials = null;
                resourceProgram = null;
                resourceChainCount = 0;
                resourceMaterialCount = 0;
                outputTexture?.Dispose();
                outputTexture = null;
                outputWidth = 0;
                outputHeight = 0;
                shader?.Dispose();
                shader = null;
                context?.Dispose();
                context = null;
                ready = false;
                warmupTask = null;
                error = null;
            }
        }

        /// <summary>
        /// Renders one preview program on the GPU.
        /// </summary>
        /// <param name="program">Flattened program from <see cref="DsdfPreviewProgram.TryBuild"/>.</param>
        /// <param name="camera">Preview orbit camera.</param>
        /// <param name="width">Image width.</param>
        /// <param name="height">Image height.</param>
        /// <param name="pixels">BGRA pixels on success.</param>
        /// <param name="failure">Reason the GPU path could not render.</param>
        /// <returns>True when pixels were produced.</returns>
        public static bool TryRender(DsdfPreviewProgram program, GeometryPreviewCamera camera,
            int width, int height, out byte[]? pixels, out string? failure)
        {
            pixels = null;
            failure = null;
            ArgumentNullException.ThrowIfNull(program);
            ArgumentNullException.ThrowIfNull(camera);
            if (width < 8 || height < 8)
            {
                failure = "Preview image is too small.";
                return false;
            }

            lock (Gate)
            {
                if (!ready || context is null || shader is null)
                {
                    failure = error ?? "GPU preview is still warming up.";
                    return false;
                }

                try
                {
                    Stopwatch frameTimer = Stopwatch.StartNew();
                    if (outputTexture is null || outputWidth != width || outputHeight != height)
                    {
                        outputTexture?.Dispose();
                        outputTexture = context.CreateRWTexture2D<float4>(width, height);
                        outputWidth = width;
                        outputHeight = height;
                    }

                    if (!ReferenceEquals(resourceProgram, program) || resourceNodes is null ||
                        resourceChains is null || resourceMaterials is null)
                    {
                        resourceNodes?.Dispose();
                        resourceChains?.Dispose();
                        resourceMaterials?.Dispose();

                        resourceNodes = context.CreateStructuredBuffer(program.Nodes);
                        // Structured buffers need at least one element; a graph without
                        // transforms or materials still gets a benign placeholder.
                        DsdfPreviewChainOp[] chainData = program.ChainOps.Length > 0
                            ? program.ChainOps
                            : [default];
                        DsdfPreviewMaterial[] materialData = program.Materials.Length > 0
                            ? program.Materials
                            : [new DsdfPreviewMaterial
                            {
                                BaseColor = new float4(0.7f, 0.72f, 0.76f, 1f),
                                Emission = new float4(0f, 0f, 0f, 1f),
                                Metallic = 0f,
                                Roughness = 0.5f,
                            }];
                        resourceChains = context.CreateStructuredBuffer(chainData);
                        resourceMaterials = context.CreateStructuredBuffer(materialData);
                        resourceChainCount = program.ChainOps.Length;
                        resourceMaterialCount = program.Materials.Length;
                        resourceProgram = program;
                    }

                    float3 eye = CameraPosition(camera);
                    float3 forward = Normalize(camera.Target - eye);
                    float3 right = Normalize(Cross(forward, new float3(0f, 1f, 0f)));
                    float3 up = Cross(right, forward);
                    float tanHalfFov = MathF.Tan(FieldOfView * 0.5f);
                    float maxDistance = MathF.Max(camera.Distance * 3.5f, 8f);

                    shader.SetVector("params0", new float4(width, height, tanHalfFov, maxDistance));
                    shader.SetVector("params1", new float4(program.Nodes.Length,
                        resourceChainCount, resourceMaterialCount, 128));
                    shader.SetVector("cameraOrigin", new float4(eye.x, eye.y, eye.z, 1f));
                    shader.SetVector("cameraForward", new float4(forward.x, forward.y, forward.z, 0f));
                    shader.SetVector("cameraRight", new float4(right.x, right.y, right.z, 0f));
                    shader.SetVector("cameraUp", new float4(up.x, up.y, up.z, 0f));
                    shader.SetVector("sunDirection", new float4(SunDirection.x, SunDirection.y,
                        SunDirection.z, 0f));
                    shader.SetVector("sunRadiance", new float4(SunRadiance.x, SunRadiance.y,
                        SunRadiance.z, 0f));

                    shader.SetStructuredBuffer("nodes", resourceNodes);
                    shader.SetStructuredBuffer("chainOps", resourceChains);
                    shader.SetStructuredBuffer("materials", resourceMaterials);
                    shader.SetRWTexture2D("outputTexture", outputTexture);
                    shader.Dispatch2D(shader.FindKernel("Execute"), width, height);
                    float4[] rendered = outputTexture.GetData();
                    pixels = ToBgra(rendered);
                    lastRenderMilliseconds = frameTimer.Elapsed.TotalMilliseconds;
                    return true;
                }
                catch (Exception ex)
                {
                    failure = "GPU preview failed: " + ex.Message;
                    Debug.Warning(failure);
                    return false;
                }
            }
        }

        private static byte[] ToBgra(float4[] pixels)
        {
            byte[] bgra = new byte[pixels.Length * 4];
            for (int i = 0; i < pixels.Length; i++)
            {
                float4 color = pixels[i];
                bgra[i * 4 + 0] = ToByte(color.z);
                bgra[i * 4 + 1] = ToByte(color.y);
                bgra[i * 4 + 2] = ToByte(color.x);
                bgra[i * 4 + 3] = 255;
            }
            return bgra;
        }

        private static byte ToByte(float value) => (byte)Math.Clamp((int)(value * 255f), 0, 255);

        private static float3 CameraPosition(GeometryPreviewCamera camera)
        {
            float cosPitch = MathF.Cos(camera.Pitch);
            return new float3(
                camera.Target.x + camera.Distance * cosPitch * MathF.Sin(camera.Yaw),
                camera.Target.y + camera.Distance * MathF.Sin(camera.Pitch),
                camera.Target.z + camera.Distance * cosPitch * MathF.Cos(camera.Yaw));
        }

        private static float3 Normalize(float3 value)
        {
            float length = MathF.Sqrt(value.x * value.x + value.y * value.y + value.z * value.z);
            return length > 1e-8f
                ? new float3(value.x / length, value.y / length, value.z / length)
                : new float3(0f, 1f, 0f);
        }

        private static float3 Cross(float3 a, float3 b) => new(
            a.y * b.z - a.z * b.y,
            a.z * b.x - a.x * b.z,
            a.x * b.y - a.y * b.x);
    }
}
