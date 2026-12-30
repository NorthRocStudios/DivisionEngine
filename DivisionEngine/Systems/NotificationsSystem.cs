//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Threading;
using DivisionEngine.Editor.Tasks;
using DivisionEngine.Projects.Scripting;
using DivisionEngine.Systems;
using Material.Icons;
using System;
using System.Diagnostics;
using System.Linq;

namespace DivisionEngine.Editor.Systems
{
    /// <summary>
    /// Manages system notifications for the Division Engine editor.
    /// <para>
    /// Bridges engine state (texture loading, script compilation) into the
    /// editor task manager, and forwards script compiler diagnostics into the
    /// console log stream so errors and warnings appear alongside runtime output.
    /// </para>
    /// </summary>
    internal class NotificationsSystem : SystemBase
    {
        public override SystemScope Scope => SystemScope.App;

        // How long a finished texture task stays visible before it is cleared. The
        // task list polls every editor frame; keeping the completed state briefly makes
        // the result noticeable without ever leaving a task behind.
        private const double TextureTaskSuccessVisibleMs = 900;
        private const double TextureTaskFailureVisibleMs = 4000;

        private EditorTask? textureLoadingTask;
        private long textureTaskLoadId;
        private string lastTextureTaskDescription = string.Empty;
        private float lastTextureTaskProgress = -1f;
        private Guid? completedTextureTaskId;
        private long completedTextureTaskTimestamp;
        private bool completedTextureTaskSucceeded = true;

        private static EditorTask? compilationTask;
        private static DispatcherTimer? compilationCompletionTimer;
        private static long compilationPassId;
        private bool subscribed;

        public override void Awake()
        {
            if (subscribed) return;
            subscribed = true;

            // Texture progress is polled from TextureSystem.ActiveLoad in EditorUpdate.
            // Do not create the task from an event: those can fire on the render thread
            // just as a project load replaces the world, leaving the created task owned
            // by a NotificationsSystem instance that is about to be discarded.
            ScriptCompilationPipeline.CompilationStarted += OnCompilationStarted;
            ScriptCompilationPipeline.CompilationProgress += OnCompilationProgress;
            ScriptCompilationPipeline.CompilationCompleted += OnCompilationCompleted;
        }

        public override void EditorUpdate()
        {
            UpdateTextureTask();
        }

        public override void Unload()
        {
            if (!subscribed) return;
            subscribed = false;

            ScriptCompilationPipeline.CompilationStarted -= OnCompilationStarted;
            ScriptCompilationPipeline.CompilationProgress -= OnCompilationProgress;
            ScriptCompilationPipeline.CompilationCompleted -= OnCompilationCompleted;

            // The compile task is editor-global and may still be running while a world
            // reload swaps this system instance. Keep it alive so the new instance can
            // finish it when CompilationCompleted arrives.
            RemoveTextureTasks();
        }

        public override void AppExit()
        {
            StopCompletionTimer();
            RemoveTextureTasks();

            if (compilationTask != null)
            {
                EditorTaskManager.Remove(compilationTask.Id, force: true);
                compilationTask = null;
            }
        }

        #region textureLoading

        /// <summary>
        /// Keeps the editor task list in sync with the texture loader. The loader
        /// exposes its live state through <see cref="TextureSystem.ActiveLoad"/>, so a
        /// new world's NotificationsSystem can adopt a reload that started before it
        /// existed, and a reload that finishes can never leave its task behind.
        /// </summary>
        private void UpdateTextureTask()
        {
            TextureLoadStatus? load = TextureSystem.ActiveLoad;

            if (load != null)
            {
                // If a previous reload finished while its completed task was still
                // fading out, drop it now that newer work has started.
                RemoveCompletedTextureTask();

                if (textureLoadingTask == null || textureTaskLoadId != load.Id)
                {
                    if (textureLoadingTask != null) EditorTaskManager.Remove(textureLoadingTask.Id, force: true);

                    textureLoadingTask = EditorTaskManager.Create(
                        "Loading Textures",
                        load.Stage,
                        load.ClampedFraction,
                        MaterialIconKind.Texture,
                        automatic: true);
                    textureTaskLoadId = load.Id;
                    lastTextureTaskDescription = load.Stage;
                    lastTextureTaskProgress = load.ClampedFraction;
                    return;
                }

                if (!string.Equals(load.Stage, lastTextureTaskDescription, StringComparison.Ordinal))
                {
                    textureLoadingTask.Description = load.Stage;
                    lastTextureTaskDescription = load.Stage;
                }

                // Only touch the task list when the value actually moved; every update
                // raises TasksChanged, which rebuilds the flyout.
                if (Math.Abs(load.ClampedFraction - lastTextureTaskProgress) >= 0.002f)
                {
                    lastTextureTaskProgress = load.ClampedFraction;
                    EditorTaskManager.Update(textureLoadingTask.Id, load.ClampedFraction);
                }

                return;
            }

            if (textureLoadingTask != null)
            {
                CompleteTextureTask();
                return;
            }

            if (completedTextureTaskId is Guid completedId)
            {
                double visibleMs = Stopwatch.GetElapsedTime(completedTextureTaskTimestamp).TotalMilliseconds;
                double requiredMs = completedTextureTaskSucceeded
                    ? TextureTaskSuccessVisibleMs
                    : TextureTaskFailureVisibleMs;

                if (visibleMs >= requiredMs)
                {
                    EditorTaskManager.Remove(completedId, force: true);
                    completedTextureTaskId = null;
                }
            }
        }

        private void CompleteTextureTask()
        {
            EditorTask task = textureLoadingTask!;
            TextureLoadStatus? result = TextureSystem.LastLoad;

            bool succeeded;
            string description;
            if (result != null && result.Id == textureTaskLoadId)
            {
                succeeded = result.Succeeded;
                description = result.Stage;
            }
            else
            {
                succeeded = true;
                description = "Textures loaded";
            }

            textureLoadingTask = null;
            textureTaskLoadId = 0;
            lastTextureTaskDescription = string.Empty;
            lastTextureTaskProgress = -1f;

            task.Description = description;
            task.IsIndeterminate = false;
            EditorTaskManager.Update(task.Id, 1f);

            completedTextureTaskId = task.Id;
            completedTextureTaskTimestamp = Stopwatch.GetTimestamp();
            completedTextureTaskSucceeded = succeeded;
        }

        private void RemoveCompletedTextureTask()
        {
            if (completedTextureTaskId is not Guid completedId) return;
            EditorTaskManager.Remove(completedId, force: true);
            completedTextureTaskId = null;
        }

        private void RemoveTextureTasks()
        {
            if (textureLoadingTask != null)
            {
                EditorTaskManager.Remove(textureLoadingTask.Id, force: true);
                textureLoadingTask = null;
                textureTaskLoadId = 0;
                lastTextureTaskDescription = string.Empty;
                lastTextureTaskProgress = -1f;
            }

            RemoveCompletedTextureTask();
        }

        #endregion

        #region scriptCompilation

        private void OnCompilationStarted() => RunOnUi(() =>
        {
            StopCompletionTimer();
            compilationPassId = ScriptCompilationPipeline.CurrentPassId;

            // A manual recompile can be requested while a previous pass is still
            // finishing; keep one task per active compile.
            if (compilationTask != null)
            {
                EditorTaskManager.Remove(compilationTask.Id, force: true);
                compilationTask = null;
            }

            compilationTask = EditorTaskManager.Create(
                "Script Compilation",
                "Preparing script compilation",
                0f,
                MaterialIconKind.CodeBraces,
                automatic: true);
        });

        private void OnCompilationProgress(ScriptCompilationProgress progress) => RunOnUi(() =>
        {
            if (compilationTask == null || compilationTask.IsComplete) return;

            // A world reload can replace this system while a compile is running. Adopt
            // the active pass instead of ignoring its remaining progress.
            if (compilationPassId == 0)
            {
                long currentPass = ScriptCompilationPipeline.CurrentPassId;
                if (currentPass == 0 || progress.PassId != currentPass) return;
                compilationPassId = currentPass;
            }

            if (progress.PassId != 0 && progress.PassId != compilationPassId) return;
            compilationTask.Description = progress.Stage;
            EditorTaskManager.Update(compilationTask.Id, progress.ClampedFraction);
        });

        private void OnCompilationCompleted(ScriptCompileResult result) => RunOnUi(() =>
        {
            compilationPassId = 0;
            if (compilationTask == null) return;

            EditorTask task = compilationTask;
            int errors = result.Diagnostics.Count(d => d.Severity == ScriptDiagnosticSeverity.Error);
            int warnings = result.Diagnostics.Count(d => d.Severity == ScriptDiagnosticSeverity.Warning);

            task.Description = result.Success
                ? $"Compiled in {result.Duration.TotalMilliseconds:F0} ms" +
                  (warnings > 0 ? $" with {warnings} warning(s)" : string.Empty)
                : $"Compilation failed - {errors} error(s), {warnings} warning(s)";
            task.IsIndeterminate = false;
            EditorTaskManager.Update(task.Id, 1f);

            // Leave the completed bar visible briefly so the result is noticeable, then
            // clear it. Failures stay longer.
            compilationCompletionTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(result.Success ? 1200 : 5000),
            };
            compilationCompletionTimer.Tick += (_, _) =>
            {
                StopCompletionTimer();
                if (ReferenceEquals(compilationTask, task)) compilationTask = null;
                EditorTaskManager.Remove(task.Id, force: true);
            };
            compilationCompletionTimer.Start();
        });

        private void StopCompletionTimer()
        {
            compilationCompletionTimer?.Stop();
            compilationCompletionTimer = null;
        }

        private static void RunOnUi(Action action)
        {
            if (Dispatcher.UIThread.CheckAccess()) action();
            else Dispatcher.UIThread.Post(action);
        }

        #endregion
    }
}
