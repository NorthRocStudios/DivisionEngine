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
using System.Threading;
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
    /// compiles the shaders it needs for that frame itself (the SDF shader and the heavy
    /// atmosphere/ocean/sky shaders on workers, the small post shaders synchronously);
    /// preloading them again would duplicate that work, while a cache hit afterwards costs
    /// nothing. The discoverable target set includes every engine
    /// shader - the ocean, cloud, atmosphere and sun-shaft families included - except the
    /// exact SDF raymarcher (the renderer owns that compile) and the hand-written DSDF
    /// preview shader.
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

        /// <summary>
        /// The frame count that must advance before the current preload may start. At startup
        /// this is 0 (wait for the first rendered frame); a restart records the current count
        /// so the preload waits for one complete frame after the settings change / cache clear,
        /// letting the renderer compile the shaders that frame needs before the background
        /// preload duplicates their work.
        /// </summary>
        private static long frameGate;

        /// <summary>
        /// Preload generation. Bumped whenever the current preload is superseded (shader
        /// model/optimization change, cache clear, shutdown). A worker captures the
        /// generation it was started for and only publishes progress, completion or a new
        /// task while that generation is still current, so a compile that is already inside
        /// DXC when the model changes cannot overwrite the restarted preload's state.
        /// </summary>
        private static int generation;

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
                    frameGate < 1
                        ? "Waiting for the first frame"
                        : "Waiting for the next frame",
                    0f,
                    MaterialIconKind.Texture,
                    automatic: true);
                return;
            }

            if (preloadTask is null) return;

            // Start the worker only once a frame has finished: the renderer requests the
            // shaders it needs for the first frame itself (the heavy ones on background
            // workers, the small post shaders synchronously), and preloading the same list
            // beforehand would duplicate that work instead of reusing the cache. After a
            // restart the gate is one frame beyond the frame count at the change, so the
            // same rule holds for the first frame rendered with the new settings.
            if (!workerStarted)
            {
                if (RenderPipeline.FramesRendered <= frameGate) return;
                if (RenderPipeline.ContextRebuildPending) return;
                if (RenderPipeline.Instance?.Context is null) return;
                if (RenderPipeline.EngineShaderModel != RenderPipeline.ResolveShaderModel()) return;

                // Capture the model/flags at launch. A settings change while this worker
                // runs increments the generation in Restart(); the worker then stops starting
                // new shaders and the next worker is launched for the new settings.
                DivisionShaderModel model = RenderPipeline.EngineShaderModel;
                ShaderFlags flags = RenderPipeline.ResolveDefaultShaderFlags();
                int myGeneration;
                lock (sync)
                {
                    myGeneration = generation;
                    workerStarted = true;
                    finished = false;
                    total = 0;
                    completed = 0;
                    lastReported = -1;
                    currentShader = string.Empty;
                }
                preloadTask.Description = "Precompiling shaders into the shader cache";
                Task.Run(() => PreloadShaders(myGeneration, model, flags));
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

            if (doneAll)
            {
                EditorTask task = preloadTask;
                preloadTask = null;
                EditorTaskManager.Complete(task.Id);
                EditorTaskManager.Remove(task.Id, force: true);
                LogCompletion();
                return;
            }

            // Only touch the task list when something actually changed; the update
            // fires TasksChanged, which rebuilds the UI's task list. Wait for the worker to
            // publish its target count before reporting, otherwise the first poll after
            // Task.Run would look like a finished 0-shader preload.
            if (count > 0 && done != lastReported)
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
        /// Stops the worker on world unload / application shutdown. A compile already running
        /// finishes in the background, but the remaining shaders are skipped and its results
        /// are ignored.
        /// </summary>
        public override void Unload()
        {
            EditorTask? task;
            lock (sync)
            {
                Interlocked.Increment(ref generation);
                task = preloadTask;
                preloadTask = null;
                started = false;
                workerStarted = false;
                total = 0;
                completed = 0;
                lastReported = -1;
                currentShader = string.Empty;
                finished = false;
                frameGate = 0;
            }

            if (task is not null)
            {
                EditorTaskManager.Complete(task.Id);
                EditorTaskManager.Remove(task.Id, force: true);
            }
        }

        /// <summary>
        /// Cancels the current background preload and starts it again for the current shader
        /// settings. Used after the shader model or optimization level changed, and after the
        /// shader cache is cleared, so every shader is compiled with the new settings (the
        /// cold-start path).
        /// </summary>
        /// <remarks>
        /// A preload worker already inside DXC cannot be aborted; the generation bump makes it
        /// stop before starting its next shader and hides its remaining progress. The restarted
        /// worker waits for <see cref="RenderPipeline.ContextRebuildPending"/>, the new
        /// <see cref="RenderPipeline.EngineShaderModel"/> and one complete frame after the
        /// change before launching, so it never compiles against the old device/model and does
        /// not race the renderer's first post-change frame.
        /// </remarks>
        internal static void Restart()
        {
            EditorTask? oldTask;
            lock (sync)
            {
                Interlocked.Increment(ref generation);
                oldTask = preloadTask;
                preloadTask = null;
                started = false;
                workerStarted = false;
                total = 0;
                completed = 0;
                lastReported = -1;
                currentShader = string.Empty;
                finished = false;
                frameGate = RenderPipeline.FramesRendered;
            }

            if (oldTask is not null)
                EditorTaskManager.Remove(oldTask.Id, force: true);

            Debug.Info("Shader preload: restarting background preload");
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
        /// duplicate minutes of work. Every other discovered engine shader - including the
        /// ocean, cloud, atmosphere and sun-shaft shaders - is included.
        /// </summary>
        internal static bool ShouldPreload(Type type) =>
            ShouldCompileEagerly(type) && type != typeof(SDFShader3D);

        /// <summary>
        /// The shaders the background preload will compile, ordered by name. Exposed for
        /// diagnostics/tests so the ocean/cloud coverage can be verified without a GPU run.
        /// </summary>
        internal static List<Type> GetPreloadPlan() =>
            [.. ShaderDiscovery.Discover().Where(ShouldPreload)];

        private static bool IsCurrent(int myGeneration) =>
            Volatile.Read(ref generation) == myGeneration;

        private static void PreloadShaders(int myGeneration, DivisionShaderModel shaderModel, ShaderFlags flags)
        {
            try
            {
                ShaderCompileMonitor.EnsureSubscribed();
                // Do not skip shaders that were compiled earlier in this process: the
                // in-memory "compiled" flag is not keyed by optimization level, shader model
                // or cache state, so skipping them would leave a setting change or a cleared
                // cache with nothing to preload. Cache hits cost almost nothing; only the
                // shaders that actually need work end up in the task list.
                List<Type> shaders = GetPreloadPlan();
                lock (sync)
                {
                    if (generation != myGeneration) return;
                    total = shaders.Count;
                }

                Debug.Info($"Shader preload: starting {shaders.Count} shader(s) at " +
                           $"{RenderPipeline.FormatShaderModel(shaderModel)} ({flags})");

                // Shaders are independent; a few workers keep the editor responsive while
                // the remaining ones are translated and compiled. DXC already compiles the
                // kernels of one shader in parallel, so keep the outer worker count modest
                // to avoid oversubscribing the machine (the SDF shader is excluded here).
                int workers = Math.Min(4, Math.Max(1, Environment.ProcessorCount - 2));
                Parallel.ForEach(shaders, new ParallelOptions { MaxDegreeOfParallelism = workers }, shader =>
                {
                    if (!IsCurrent(myGeneration)) return;

                    lock (sync)
                    {
                        if (generation != myGeneration) return;
                        currentShader = shader.Name;
                    }
                    try
                    {
                        DivisionShaderCompiler compiler = new();
                        HLSLTranslationResult translation = compiler.TranslateShader(shader);
                        if (!IsCurrent(myGeneration)) return; // superseded while translating
                        if (translation.IsSuccess)
                            DivisionShaderCompiler.CompileHLSL(translation, flags, shaderModel);
                        else
                            Debug.Warning($"Shader preload: '{shader.Name}' failed to translate: {translation.ErrorMessage}");
                    }
                    catch (Exception ex)
                    {
                        Debug.Warning($"Shader preload: '{shader.Name}' failed", ex);
                    }

                    lock (sync)
                    {
                        // A superseded worker (shader model changed mid-compile) must not move
                        // the restarted preload's progress or completion counters.
                        if (generation == myGeneration) completed++;
                    }
                });
            }
            catch (Exception ex)
            {
                Debug.Warning("Shader preload: failed to enumerate shaders", ex);
            }
            finally
            {
                lock (sync)
                {
                    if (generation == myGeneration) finished = true;
                }
            }
        }
    }
}
