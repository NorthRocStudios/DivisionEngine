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
using System.Linq;

namespace DivisionEngine.Editor.Systems
{
    /// <summary>
    /// Manages system notifications for the Division Engine editor.
    /// <para>
    /// Bridges engine events (texture loading, script compilation) into the
    /// editor task manager, and forwards script compiler diagnostics into the
    /// console log stream so errors and warnings appear alongside runtime output.
    /// </para>
    /// </summary>
    internal class NotificationsSystem : SystemBase
    {
        private EditorTask? textureLoadingTask;
        private static EditorTask? compilationTask;
        private static DispatcherTimer? compilationCompletionTimer;
        private static long compilationPassId;
        private bool subscribed;

        public override void Awake()
        {
            if (subscribed) return;
            subscribed = true;

            TextureSystem.StartedLoadingTextureData += TextureSystem_StartedLoadingTextureData;
            TextureSystem.UpdatedTextureData += TextureSystem_UpdatedTextureData;
            ScriptCompilationPipeline.CompilationStarted += OnCompilationStarted;
            ScriptCompilationPipeline.CompilationProgress += OnCompilationProgress;
            ScriptCompilationPipeline.CompilationCompleted += OnCompilationCompleted;
        }

        public override void EditorUpdate()
        {
            if (textureLoadingTask != null)
                EditorTaskManager.Update(textureLoadingTask.Id, TextureSystem.TextureLoadProgress);
        }

        public override void Unload()
        {
            if (!subscribed) return;
            subscribed = false;

            TextureSystem.StartedLoadingTextureData -= TextureSystem_StartedLoadingTextureData;
            TextureSystem.UpdatedTextureData -= TextureSystem_UpdatedTextureData;
            ScriptCompilationPipeline.CompilationStarted -= OnCompilationStarted;
            ScriptCompilationPipeline.CompilationProgress -= OnCompilationProgress;
            ScriptCompilationPipeline.CompilationCompleted -= OnCompilationCompleted;

            // The compile task is editor-global and may still be running while a world
            // reload swaps this system instance. Keep it alive so the new instance can
            // finish it when CompilationCompleted arrives.
            if (textureLoadingTask != null)
            {
                EditorTaskManager.Remove(textureLoadingTask.Id);
                textureLoadingTask = null;
            }
        }

        public override void AppExit()
        {
            StopCompletionTimer();

            if (textureLoadingTask != null)
            {
                EditorTaskManager.Remove(textureLoadingTask.Id);
                textureLoadingTask = null;
            }

            if (compilationTask != null)
            {
                EditorTaskManager.Remove(compilationTask.Id);
                compilationTask = null;
            }
        }

        private void TextureSystem_UpdatedTextureData() => RunOnUi(() =>
        {
            if (textureLoadingTask != null) EditorTaskManager.Remove(textureLoadingTask.Id);
            textureLoadingTask = null;
        });

        private void TextureSystem_StartedLoadingTextureData() => RunOnUi(() =>
        {
            if (textureLoadingTask != null) EditorTaskManager.Remove(textureLoadingTask.Id);
            textureLoadingTask = EditorTaskManager.Create(
                "Texture System", "Loading project textures", 0f, MaterialIconKind.Texture);
        });

        #region scriptCompilation

        private void OnCompilationStarted() => RunOnUi(() =>
        {
            StopCompletionTimer();
            compilationPassId = ScriptCompilationPipeline.CurrentPassId;

            // A manual recompile can be requested while a previous pass is still
            // finishing; keep one task per active compile.
            if (compilationTask != null)
            {
                EditorTaskManager.Remove(compilationTask.Id);
                compilationTask = null;
            }

            compilationTask = EditorTaskManager.Create(
                "Script Compilation",
                "Preparing script compilation",
                0f,
                MaterialIconKind.CodeBraces);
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
                EditorTaskManager.Remove(task.Id);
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
