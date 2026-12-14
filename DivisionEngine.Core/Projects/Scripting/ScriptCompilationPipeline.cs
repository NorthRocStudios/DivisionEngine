//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Projects.Assets;
using DivisionEngine.Settings;

namespace DivisionEngine.Projects.Scripting
{
    /// <summary>
    /// Orchestrates the script compilation lifecycle: discovers scripts through
    /// the <see cref="AssetManager"/>, builds a <see cref="ScriptManifest"/>,
    /// invokes the registered <see cref="IScriptCompiler"/>, and loads the
    /// resulting assemblies into a collectible <see cref="ScriptLoadContext"/>.
    /// </summary>
    public static class ScriptCompilationPipeline
    {
        private const int RecompileDebounceMs = 500;

        private static IScriptCompiler? compiler;
        private static ScriptManifest? currentManifest;
        private static ScriptCompileResult? lastResult;
        private static ScriptLoadContext? currentLoadContext;
        private static Timer? debounceTimer;
        private static SynchronizationContext? pipelineContext;
        private static bool isDirty;
        private static bool isInitialized;
        private static bool isCompiling;
        private static int compileGeneration;
        private static long nextPassId;
        private static long activePassId;
        private static TaskCompletionSource<ScriptCompileResult>? compileCompletion;
        private static ScriptCompilationProgress lastProgress = new(0f, "Idle");
        private static readonly Lock gate = new();
        private static readonly Lock progressLock = new();
        private static readonly SemaphoreSlim refreshGate = new(1, 1);

        /// <summary>
        /// Raised when a new manifest has been built.
        /// </summary>
        public static event Action<ScriptManifest>? ManifestBuilt;

        /// <summary>
        /// Raised at the start of a compile pass, before the manifest is built.
        /// </summary>
        public static event Action? CompilationStarted;

        /// <summary>
        /// Raised repeatedly while a compile pass runs. May be raised from a worker
        /// thread, so UI subscribers must marshal to their dispatcher.
        /// </summary>
        public static event Action<ScriptCompilationProgress>? CompilationProgress;

        /// <summary>
        /// Raised when a compilation pass completes (success or failure).
        /// </summary>
        public static event Action<ScriptCompileResult>? CompilationCompleted;

        /// <summary>
        /// Raised after a successful compile when new assemblies have been
        /// loaded into <see cref="CurrentLoadContext"/>. Subscribers can use
        /// this to react to new script types (rebuild menus, re-register
        /// systems, etc.).
        /// </summary>
        public static event Action<ScriptLoadContext>? ScriptsLoaded;

        public static ScriptManifest? CurrentManifest => currentManifest;
        public static ScriptCompileResult? LastResult => lastResult;
        public static ScriptLoadContext? CurrentLoadContext => currentLoadContext;
        public static IScriptCompiler Compiler => compiler ??= new NullScriptCompiler();

        /// <summary>
        /// Identifier of the compile pass currently reporting progress, or 0 between
        /// passes. Subscribers use it to ignore progress from an older pass.
        /// </summary>
        public static long CurrentPassId => Interlocked.Read(ref activePassId);

        /// <summary>Most recent progress value reported by the active compile pass.</summary>
        public static ScriptCompilationProgress LastProgress
        {
            get
            {
                lock (progressLock) return lastProgress;
            }
        }

        /// <summary>
        /// Installs a compiler backend. Call before <see cref="Initialize"/> if
        /// you want it used on the initial compile.
        /// </summary>
        public static void SetCompiler(IScriptCompiler newCompiler)
        {
            compiler = newCompiler;
            Debug.Info($"Script Pipeline: compiler set to '{newCompiler.Name}'");
        }

        public static void Initialize()
        {
            if (isInitialized) return;
            AssetDatabase.AssetChanged += OnAssetChanged;
            debounceTimer = new Timer(OnDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);

            // Remember which thread owns editor state. FileSystemWatcher and the debounce
            // timer fire on pool threads; compiling and swapping the world there races the
            // editor UI, so auto-recompiles are posted back to this context.
            pipelineContext = SynchronizationContext.Current;
            Interlocked.Increment(ref compileGeneration);
            isInitialized = true;
        }

        public static void Shutdown()
        {
            if (!isInitialized) return;
            AssetDatabase.AssetChanged -= OnAssetChanged;
            debounceTimer?.Dispose();
            debounceTimer = null;
            pipelineContext = null;

            if (currentLoadContext != null)
            {
                try { currentLoadContext.Unload(); }
                catch (Exception ex)
                {
                    Debug.Warning("Script Pipeline: unload on shutdown failed", ex);
                }
                currentLoadContext = null;
            }

            currentManifest = null;
            lastResult = null;
            isDirty = false;
            isInitialized = false;
            Interlocked.Increment(ref compileGeneration);
        }

        public static async Task<ScriptManifest?> BuildManifestAsync()
        {
            if (!ProjectManager.IsCurrentLoaded)
            {
                Debug.Warning("Script Pipeline: cannot build manifest - no project loaded.");
                return null;
            }

            ReportProgress(0.03f, "Scanning project script assets");

            currentManifest = await ScriptManifest.BuildFromProjectAsync(
                ProjectManager.CurrentProjectName!,
                ProjectManager.CurrentProjectPath!);
            if (currentManifest == null) return null;

            ReportProgress(0.10f,
                $"Found {currentManifest.PlayerScripts.Count} player and " +
                $"{currentManifest.EditorScripts.Count} editor script(s)");

            Debug.Info($"Script Pipeline: manifest built - {currentManifest.PlayerScripts.Count} player, " +
                       $"{currentManifest.EditorScripts.Count} editor script(s)");
            try
            {
                ManifestBuilt?.Invoke(currentManifest);
            }
            catch (Exception ex)
            {
                Debug.Error("Script Pipeline: a ManifestBuilt subscriber threw", ex);
            }
            return currentManifest;
        }

        /// <summary>
        /// Compiles the current manifest. If a compile is already running, waits for
        /// that pass instead of starting a second one.
        /// </summary>
        public static async Task<ScriptCompileResult> CompileAsync()
        {
            TaskCompletionSource<ScriptCompileResult>? pending = null;
            TaskCompletionSource<ScriptCompileResult> owner = null!;

            lock (gate)
            {
                if (isCompiling)
                {
                    pending = compileCompletion;
                }
                else
                {
                    isCompiling = true;
                    owner = new TaskCompletionSource<ScriptCompileResult>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    compileCompletion = owner;
                }
            }

            if (pending != null)
            {
                Debug.Info("Script Pipeline: compile already in progress; waiting for it.");
                return await pending.Task;
            }

            ScriptCompileResult result = ScriptCompileResult.Empty("compilation did not run");
            int generation = Volatile.Read(ref compileGeneration);
            bool completionSuppressed = false;

            try
            {
                if (currentManifest == null) await BuildManifestAsync();

                if (currentManifest == null)
                {
                    result = ScriptCompileResult.Empty("no manifest");
                    Debug.Warning("Script Pipeline: no manifest, nothing to compile.");
                    return result;
                }

                ScriptManifest manifest = currentManifest;

                ReportProgress(0.12f, "Compiling scripts");
                Debug.Info($"Script Pipeline: compiling with '{Compiler.Name}'");

                try
                {
                    result = await Task.Run(() => Compiler.Compile(
                        manifest,
                        progress =>
                        {
                            // A closed project's compiler keeps running in the background;
                            // its progress must not drive the new project's task bar.
                            if (generation != Volatile.Read(ref compileGeneration)) return;
                            ReportProgress(
                                0.12f + progress.ClampedFraction * 0.84f,
                                progress.Stage);
                        }));
                }
                catch (Exception ex)
                {
                    Debug.Error("Script Pipeline: compiler threw unexpectedly", ex);
                    result = new ScriptCompileResult(
                        false,
                        [new ScriptDiagnostic(ScriptDiagnosticSeverity.Error,
                            $"Compiler threw: {ex.Message}")],
                        TimeSpan.Zero);
                }

                if (generation != Volatile.Read(ref compileGeneration) || !isInitialized)
                {
                    result = new ScriptCompileResult(
                        false,
                        [new ScriptDiagnostic(ScriptDiagnosticSeverity.Info,
                            "Compilation cancelled because the project changed while it was running.")],
                        result.Duration);
                    Debug.Warning("Script Pipeline: discarded a compile that finished after its project closed.");
                    completionSuppressed = true;
                    return result;
                }

                lastResult = result;

                if (result.Success && result.PlayerAssembly != null)
                {
                    ReportProgress(0.97f, "Loading compiled assemblies");
                    Debug.Info($"Script Pipeline: compilation succeeded in {result.Duration.TotalMilliseconds:F0}ms");
                    LoadCompiledAssemblies(result);
                    ReportProgress(1f, "Script compilation complete");
                }
                else if (result.Success)
                {
                    ReportProgress(1f, "Script compilation produced no player assembly");
                    Debug.Warning("Script Pipeline: compiler reported success but produced no player assembly.");
                }
                else
                {
                    int errors = result.Diagnostics.Count(d => d.Severity == ScriptDiagnosticSeverity.Error);
                    ReportProgress(1f, $"Script compilation failed with {errors} error(s)");
                    Debug.Error($"Script Pipeline: compilation failed with {result.Diagnostics.Count} diagnostic(s)");
                }

                return result;
            }
            finally
            {
                // Clear the in-flight state before raising the event: a subscriber that
                // starts another compile must see an idle pipeline rather than waiting on
                // a completion that cannot be signalled until it returns.
                lock (gate)
                {
                    isCompiling = false;
                    if (ReferenceEquals(compileCompletion, owner)) compileCompletion = null;
                }
                owner.TrySetResult(result);

                // Raised for every owned pass, including early "no manifest" exits, so
                // progress UI never gets stuck on a task that will not complete. A pass
                // whose project closed mid-flight is suppressed: its events belong to the
                // previous project and must not complete the new project's task.
                if (!completionSuppressed)
                {
                    try
                    {
                        CompilationCompleted?.Invoke(result);
                    }
                    catch (Exception ex)
                    {
                        Debug.Error("Script Pipeline: a CompilationCompleted subscriber threw", ex);
                    }
                }

                // A change that arrived during this pass must not be lost. If the debounce
                // timer is not already due, schedule one more pass.
                SchedulePendingRecompileIfDirty();
            }
        }

        public static async Task<ScriptCompileResult> RefreshAndCompileAsync()
        {
            // Serialize refresh passes. Two sources can request one at the same time
            // (file watcher and the Recompile button); building a manifest while a
            // previous pass is still emitting used to compile the old manifest.
            await refreshGate.WaitAsync();
            try
            {
                // This pass owns the dirty flag from the moment it starts. A script created
                // while the manifest is being built must set the flag again and earn a
                // follow-up pass; clearing it after the manifest was built used to swallow
                // exactly that change, so the new script did not compile until the project
                // was reopened.
                lock (gate) isDirty = false;

                long passId = Interlocked.Increment(ref nextPassId);
                Interlocked.Exchange(ref activePassId, passId);

                try
                {
                    CompilationStarted?.Invoke();
                }
                catch (Exception ex)
                {
                    Debug.Error("Script Pipeline: a CompilationStarted subscriber threw", ex);
                }

                ReportProgress(0f, "Starting script compilation");
                await BuildManifestAsync();
                return await CompileAsync();
            }
            finally
            {
                Interlocked.Exchange(ref activePassId, 0);
                refreshGate.Release();
            }
        }

        public static void MarkDirty()
        {
            lock (gate)
            {
                isDirty = true;
                debounceTimer?.Change(RecompileDebounceMs, Timeout.Infinite);
            }
        }

        #region assemblyLoading

        private static void LoadCompiledAssemblies(ScriptCompileResult result)
        {
            // Drop the previous context. Unload() is asynchronous - the runtime
            // finalizes once all references to its assemblies are released.
            if (currentLoadContext != null)
            {
                Debug.Info("Script Pipeline: unloading previous script load context");
                try { currentLoadContext.Unload(); }
                catch (Exception ex)
                {
                    Debug.Warning("Script Pipeline: previous context unload failed", ex);
                }
                currentLoadContext = null;
            }

            ScriptLoadContext newContext = new();
            try
            {
                newContext.LoadCompiled(result.PlayerAssembly!);
                if (result.EditorAssembly != null) newContext.LoadCompiled(result.EditorAssembly);
            }
            catch (Exception ex)
            {
                Debug.Error("Script Pipeline: failed to load compiled assemblies", ex);
                try { newContext.Unload(); } catch { /* best-effort */ }
                return;
            }

            currentLoadContext = newContext;

            // Drop component instances whose script types no longer exist. This has to
            // happen before ScriptsLoaded: subscribers rebuild the inspector from the
            // live world, and a deleted component must already be gone when they do.
            // With ReloadWorldOnRecompile enabled the world is replaced from a snapshot
            // right after this; the stale-type filter in World.ResolveComponentType
            // handles that path. This prune is what removes the component when world
            // reload is disabled (or when no snapshot is replayed).
            try
            {
                List<World> worlds = [.. WorldManager.LoadedWorlds];
                if (WorldManager.CurrentWorld != null && !worlds.Contains(WorldManager.CurrentWorld))
                    worlds.Add(WorldManager.CurrentWorld);

                foreach (World world in worlds)
                    world.RemoveComponentsFromDeletedScripts();
            }
            catch (Exception ex)
            {
                Debug.Warning("Script Pipeline: pruning components from deleted scripts failed", ex);
            }

            // New assemblies are now loaded - anything that wants to reference
            // them next compile needs a fresh reference cache
            RoslynScriptCompiler.InvalidateReferenceCache();

            Debug.Info($"Script Pipeline: loaded {newContext.LoadedAssemblies.Count} " +
                       $"script assembl{(newContext.LoadedAssemblies.Count == 1 ? "y" : "ies")}");

            try
            {
                ScriptsLoaded?.Invoke(newContext);
            }
            catch (Exception ex)
            {
                Debug.Error("Script Pipeline: a ScriptsLoaded subscriber threw", ex);
            }
        }

        #endregion
        #region progressAndScheduling

        private static void ReportProgress(float fraction, string stage)
        {
            ScriptCompilationProgress progress = new(
                fraction, stage, Interlocked.Read(ref activePassId));
            lock (progressLock) lastProgress = progress;
            try
            {
                CompilationProgress?.Invoke(progress);
            }
            catch (Exception ex)
            {
                Debug.Error("Script Pipeline: a CompilationProgress subscriber threw", ex);
            }
        }

        private static void SchedulePendingRecompileIfDirty()
        {
            lock (gate)
            {
                if (!isDirty || !isInitialized || !ProjectManager.IsCurrentLoaded) return;
                debounceTimer?.Change(RecompileDebounceMs, Timeout.Infinite);
            }
        }

        #endregion
        #region eventHandlers

        /// <summary>
        /// Only script changes invalidate a compile. The coarser AssetsUpdated/FolderChanged
        /// events fire for every asset, so reacting to them used to trigger a full recompile
        /// whenever a texture, material, world or project file was saved.
        /// </summary>
        private static void OnAssetChanged(AssetMetadata asset, AssetChangeKind kind)
        {
            if (asset.Type == AssetType.Script) MarkDirty();
        }

        private static async void OnDebounceElapsed(object? state)
        {
            lock (gate)
            {
                if (!isDirty || !isInitialized) return;
                if (!ProjectManager.IsCurrentLoaded) return;
            }

            // Timer callbacks run on a pool thread. In the editor, move the whole pass
            // back to the context that created the pipeline (the UI thread).
            SynchronizationContext? context = pipelineContext;
            if (context != null && !ReferenceEquals(SynchronizationContext.Current, context))
            {
                context.Post(_ => _ = RunDebouncedCompileAsync(), null);
                return;
            }

            await RunDebouncedCompileAsync();
        }

        private static async Task RunDebouncedCompileAsync()
        {
            if (!EngineSettings.Instance.AutoRecompileOnScriptChange)
            {
                Debug.Info("Script Pipeline: auto-recompile is disabled; keeping changes pending.");
                return;
            }

            try
            {
                await RefreshAndCompileAsync();
            }
            catch (Exception ex)
            {
                Debug.Error("Script Pipeline: auto-recompile failed", ex);
            }
        }

        #endregion
    }
}
