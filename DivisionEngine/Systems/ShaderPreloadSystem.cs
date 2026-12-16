//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Editor.Settings;
using DivisionEngine.Editor.Tasks;
using DivisionEngine.Rendering;
using Material.Icons;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace DivisionEngine.Editor.Systems
{
    /// <summary>
    /// Precompiles every <c>[Shader]</c> struct into the DivisionCompute shader cache
    /// on a background thread, so later launches start without compiling anything.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The preload starts once the renderer has produced its first frame. The renderer
    /// compiles the shaders it needs on that frame (the large SDF shader on a worker, the
    /// rest synchronously); preloading them again would duplicate that work, while a cache
    /// hit afterwards costs nothing.
    /// </para>
    /// <para>
    /// Progress is surfaced through <see cref="EditorTaskManager"/> (the editor's
    /// background task list). All task mutations happen on the editor update thread;
    /// the worker only touches counters guarded by <see cref="sync"/>.
    /// </para>
    /// </remarks>
    internal class ShaderPreloadSystem : SystemBase
    {
        public override SystemScope Scope => SystemScope.App;

        private static readonly object sync = new();

        private static EditorTask? preloadTask;
        private static bool started;
        private static bool workerStarted;
        private static int total;
        private static int completed;
        private static int lastReported = -1;
        private static string currentShader = string.Empty;
        private static bool finished;
        private static volatile bool cancelled;

        public override void EditorUpdate()
        {
            if (!started)
            {
                started = true;
                if (!EditorSettings.Instance.PrecompileShadersInBackground ||
                    !EditorSettings.Instance.ShaderCacheEnabled)
                    return;

                preloadTask = EditorTaskManager.Create(
                    "Shader Preload",
                    "Waiting for the first frame",
                    0f,
                    MaterialIconKind.Texture);
                return;
            }

            if (preloadTask is null) return;

            // Start the worker only once a frame has finished: the renderer compiles the
            // shaders it needs synchronously on the first frame, and preloading the same
            // list beforehand would duplicate that work instead of reusing the cache.
            if (!workerStarted)
            {
                if (RenderPipeline.FramesRendered < 1) return;
                if (RenderPipeline.ContextRebuildPending) return;
                if (RenderPipeline.Instance?.Context is null) return;
                if (RenderPipeline.EngineShaderModel != RenderPipeline.ResolveShaderModel()) return;
                workerStarted = true;
                preloadTask.Description = "Precompiling shaders into the shader cache";
                Task.Run(PreloadShaders);
                return;
            }

            int done, count;
            string shaderName;
            bool doneAll;
            lock (sync)
            {
                done = completed;
                count = total;
                shaderName = currentShader;
                doneAll = finished;
            }

            if (doneAll || count == 0)
            {
                EditorTaskManager.Complete(preloadTask.Id);
                EditorTaskManager.Remove(preloadTask.Id);
                LogCompletion();
                preloadTask = null;
                return;
            }

            // Only touch the task list when something actually changed; the update
            // fires TasksChanged, which rebuilds the UI's task list.
            if (done != lastReported)
            {
                lastReported = done;
                if (!string.IsNullOrEmpty(shaderName))
                    preloadTask.Description = $"Precompiling {shaderName}";
                EditorTaskManager.Update(preloadTask.Id, (float)done / count);
            }
        }

        private static void LogCompletion()
        {
            int count;
            lock (sync) count = total;
            Debug.Info($"Shader preload: {count} shader(s) ready");
        }

        /// <summary>
        /// Stops the worker on world unload. A compile already running finishes, but the
        /// remaining shaders are skipped.
        /// </summary>
        public override void Unload() => cancelled = true;

        /// <summary>
        /// Re-runs the background preload from the beginning. Used after the shader cache is
        /// cleared so every shader is compiled from source again (the cold-start path).
        /// </summary>
        /// <remarks>
        /// Does nothing while a preload is still running: that worker keeps compiling the
        /// shaders it has not reached yet, which already covers the cleared cache.
        /// </remarks>
        internal static void Restart()
        {
            lock (sync)
            {
                if (workerStarted && !finished) return;

                if (preloadTask is not null)
                {
                    EditorTaskManager.Remove(preloadTask.Id);
                    preloadTask = null;
                }

                started = false;
                workerStarted = false;
                total = 0;
                completed = 0;
                lastReported = -1;
                currentShader = string.Empty;
                finished = false;
                cancelled = false;
            }
        }

        /// <summary>
        /// True when a shader should be compiled eagerly by the preload (and by
        /// "Reload All Shaders").
        /// </summary>
        /// <remarks>
        /// The DSDF preview shader is hand-written HLSL (<c>GenerateDescriptor = false</c>)
        /// compiled by its own renderer; translating the layout-only C# struct here would
        /// compile the wrong HLSL and log noise.
        /// </remarks>
        internal static bool ShouldCompileEagerly(Type type) =>
            type != typeof(DsdfPreviewShader);

        /// <summary>
        /// True when the background preload should compile this shader. The exact SDF
        /// raymarcher is excluded: the renderer owns its compile (at the selected
        /// optimization level) and warms the cache itself, so preloading it here would
        /// duplicate minutes of work.
        /// </summary>
        internal static bool ShouldPreload(Type type) =>
            ShouldCompileEagerly(type) && type != typeof(SDFShader3D);

        private static void PreloadShaders()
        {
            try
            {
                ShaderCompileMonitor.EnsureSubscribed();
                // Do not skip shaders that were compiled earlier in this process: the
                // in-memory "compiled" flag is not keyed by optimization level, shader model
                // or cache state, so skipping them would leave a setting change or a cleared
                // cache with nothing to preload. Cache hits cost almost nothing; only the
                // shaders that actually need work end up in the task list.
                List<Type> shaders = [.. ShaderDiscovery.Discover().Where(ShouldPreload)];
                lock (sync) total = shaders.Count;

                // Match the shader model the renderer compiles with, so the cache entries
                // this preload warms are hits when the renderer needs them (including when
                // DIVISION_COMPUTE_SHADER_MODEL opts into a newer model).
                DivisionShaderModel shaderModel = RenderPipeline.EngineShaderModel;
                ShaderFlags flags = RenderPipeline.ResolveDefaultShaderFlags();

                // Shaders are independent; a few workers keep the editor responsive while
                // the remaining ones are translated and compiled. DXC already compiles the
                // kernels of one shader in parallel, so keep the outer worker count modest
                // to avoid oversubscribing the machine (the SDF shader is excluded here).
                int workers = Math.Min(4, Math.Max(1, Environment.ProcessorCount - 2));
                Parallel.ForEach(shaders, new ParallelOptions { MaxDegreeOfParallelism = workers }, shader =>
                {
                    if (cancelled) return;

                    lock (sync) currentShader = shader.Name;
                    try
                    {
                        DivisionShaderCompiler compiler = new();
                        HLSLTranslationResult translation = compiler.TranslateShader(shader);
                        if (translation.IsSuccess)
                            DivisionShaderCompiler.CompileHLSL(translation, flags, shaderModel);
                        else
                            Debug.Warning($"Shader preload: '{shader.Name}' failed to translate: {translation.ErrorMessage}");
                    }
                    catch (Exception ex)
                    {
                        Debug.Warning($"Shader preload: '{shader.Name}' failed", ex);
                    }

                    lock (sync) completed++;
                    if (cancelled) return;
                });
            }
            catch (Exception ex)
            {
                Debug.Warning("Shader preload: failed to enumerate shaders", ex);
            }
            finally
            {
                lock (sync) finished = true;
            }
        }   }
}
