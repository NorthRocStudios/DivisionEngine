//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Threading;
using DivisionEngine.Editor.Tasks;
using Material.Icons;
using System;
using System.IO;
using System.Threading.Tasks;

namespace DivisionEngine.Editor.Systems
{
    /// <summary>
    /// Shader cache maintenance for the editor. Backs Edit &gt; Clear Shader Cache.
    /// </summary>
    /// <remarks>
    /// Deleting the on-disk bytecode cache is the only way to measure a real cold shader
    /// compile after the cache has warmed up. Both D3D12 <c>.dxil</c> entries and legacy
    /// D3D11 <c>.dxbc</c> entries left over from before the backend switch are removed, so
    /// the old files do not keep occupying the cache directory. The renderer's compiled
    /// shaders are dropped in the same step, so the next frame takes the normal cold path:
    /// the shaders the renderer needs are compiled on demand (shown in the task list) and
    /// the background preload refills the rest of the cache. That is exactly what a fresh
    /// checkout does.
    /// </remarks>
    internal static class ShaderCacheTools
    {
        /// <summary>
        /// Deletes every cached D3D12 <c>.dxil</c> and legacy D3D11 <c>.dxbc</c> bytecode
        /// file, drops the compiled shaders and recompiles them from source in the background.
        /// </summary>
        public static void ClearAndRecompile()
        {
            EditorTask task = EditorTaskManager.Create(
                "Shader Cache",
                "Clearing the compiled shader cache (DXIL and legacy DXBC)",
                0f,
                MaterialIconKind.Delete,
                automatic: true);

            Task.Run(() =>
            {
                int removed = 0;
                long bytes = 0;
                string directory = DivisionShaderCompiler.CacheDirectory ?? string.Empty;

                try
                {
                    if (directory.Length > 0 && Directory.Exists(directory))
                    {
                        // The D3D12 backend caches *.dxil; *.dxbc files are leftovers from
                        // the D3D11/FXC builds, ignored by DXC but still occupying space.
                        foreach (string pattern in new[] { "*.dxil", "*.dxbc" })
                        {
                            foreach (string file in Directory.EnumerateFiles(directory, pattern))
                            {
                                try
                                {
                                    bytes += new FileInfo(file).Length;
                                    File.Delete(file);
                                    removed++;
                                }
                                catch (IOException)
                                {
                                    // A compile is writing it right now; leave it.
                                }
                                catch (UnauthorizedAccessException)
                                {
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.Warning("Shader cache: failed to clear the bytecode cache", ex);
                }

                Dispatcher.UIThread.Post(() =>
                {
                    // Drop the in-memory shaders so the next frame recompiles from source.
                    // Any compile still running against the old bytecode is stale as well.
                    ShaderCompileTaskSystem.Reset();
                    App.Renderer?.ReloadShaders();
                    ShaderPreloadSystem.Restart();

                    EditorTaskManager.Complete(task.Id);
                    EditorTaskManager.Remove(task.Id, force: true);
                    Debug.Info($"Shader cache: removed {removed} file(s), {bytes / (1024 * 1024)} MB - recompiling from source");
                });
            });
        }
    }
}
