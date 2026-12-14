//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Media.Imaging;
using DivisionEngine.Dsdf;
using DivisionEngine.Editor.ViewModels;
using DivisionEngine.Nodes.Sdf;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace DivisionEngine.Editor;

/// <summary>
/// Renders DSDF model files into the small preview thumbnails used by the Assets window
/// and the Demo Library.
/// </summary>
/// <remarks>
/// This is the DSDF counterpart of the texture thumbnail path: callers ask for a bitmap
/// and never see the document, the camera fit or which renderer produced the image. The
/// GPU preview program is used when DivisionCompute is available; the hash-consed CPU
/// evaluator and its fast shape closure are the fallback. Rendered pixels are cached by
/// file content identity and size, and concurrent requests for the same thumbnail share
/// one render. The cache stores BGRA bytes rather than bitmaps so each card owns the
/// native image it displays and the existing thumbnail-lifetime rules still apply.
/// </remarks>
public static class DsdfThumbnailRenderer
{
    private const float FieldOfView = 0.9f;
    private const int MaxCachedThumbnails = 64;

    private static readonly Lock Gate = new();
    private static readonly SemaphoreSlim RenderGate = new(1, 1);
    private static readonly Dictionary<string, byte[]> PixelCache = [];
    private static readonly Dictionary<string, Task<byte[]?>> InFlight = [];

    /// <summary>Number of thumbnails currently cached, for diagnostics and tests.</summary>
    public static int CachedThumbnailCount
    {
        get { lock (Gate) return PixelCache.Count; }
    }

    /// <summary>
    /// Renders a <c>.dsdf</c> file to an Avalonia bitmap.
    /// </summary>
    /// <param name="path">Path to the model file.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <param name="token">Cancellation token.</param>
    /// <returns>The thumbnail, or null when the file could not be read or rendered.</returns>
    public static async Task<Bitmap?> RenderAsync(string path, int width = 160, int height = 160,
        CancellationToken token = default)
    {
        byte[]? pixels = await RenderPixelsAsync(path, width, height, token).ConfigureAwait(false);
        if (pixels is null) return null;
        token.ThrowIfCancellationRequested();
        return GeometryPreviewRenderer.CreateBitmap(pixels, width, height);
    }

    /// <summary>
    /// Renders a <c>.dsdf</c> file to BGRA pixels. Exposed for CLI tests and tooling.
    /// </summary>
    /// <param name="path">Path to the model file.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <param name="token">Cancellation token.</param>
    /// <returns>BGRA8888 pixels, top row first, or null on failure.</returns>
    public static Task<byte[]?> RenderPixelsAsync(string path, int width, int height,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(path)) return Task.FromResult<byte[]?>(null);
        width = Math.Max(16, width);
        height = Math.Max(16, height);

        string key;
        try
        {
            string fullPath = Path.GetFullPath(path);
            FileInfo info = new(fullPath);
            if (!info.Exists) return Task.FromResult<byte[]?>(null);
            key = $"{fullPath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{width}x{height}";
            path = fullPath;
        }
        catch (Exception ex)
        {
            Debug.Warning($"DSDF thumbnail: could not stat '{path}': {ex.Message}");
            return Task.FromResult<byte[]?>(null);
        }

        lock (Gate)
        {
            if (PixelCache.TryGetValue(key, out byte[]? cached)) return Task.FromResult<byte[]?>(cached);
            if (InFlight.TryGetValue(key, out Task<byte[]?>? running)) return running;
        }

        Task<byte[]?> render = RenderPixelsCoreAsync(path, width, height, key, token);
        lock (Gate) InFlight[key] = render;
        return CompleteAsync(render, key);
    }

    private static async Task<byte[]?> CompleteAsync(Task<byte[]?> render, string key)
    {
        byte[]? pixels = null;
        try
        {
            pixels = await render.ConfigureAwait(false);
            return pixels;
        }
        finally
        {
            lock (Gate)
            {
                InFlight.Remove(key);
                if (pixels is not null)
                {
                    if (PixelCache.Count >= MaxCachedThumbnails) PixelCache.Clear();
                    PixelCache[key] = pixels;
                }
            }
        }
    }

    private static async Task<byte[]?> RenderPixelsCoreAsync(string path, int width, int height,
        string key, CancellationToken token)
    {
        await RenderGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            DsdfReadResult read = DsdfReader.ReadFile(path);
            // Match the Geometry Editor and scene renderer: a control's default is the
            // value the host uses unless it overrides it.
            DsdfDocument document = DsdfControls.ApplyDefaults(read.Document);
            GeometryPreviewCamera camera = CameraFor(document);
            Stopwatch timer = Stopwatch.StartNew();

            if (await DsdfComputePreview.WarmUpAsync().ConfigureAwait(false) &&
                DsdfPreviewProgram.TryBuild(document, out DsdfPreviewProgram? program, out _) &&
                program is not null)
            {
                byte[]? gpuPixels = await Task.Run(() =>
                {
                    return DsdfComputePreview.TryRender(program, camera, width, height,
                        out byte[]? pixels, out _) ? pixels : null;
                }, token).ConfigureAwait(false);
                if (gpuPixels is not null)
                {
                    Debug.Info($"DSDF thumbnail: {Path.GetFileName(path)} {width}x{height} " +
                               $"on GPU in {timer.Elapsed.TotalMilliseconds:0} ms");
                    return gpuPixels;
                }
            }

            token.ThrowIfCancellationRequested();
            byte[]? cpuPixels = await Task.Run(() =>
            {
                DsdfEvaluator evaluator = new(document);
                evaluator.TryCreateFastShape(out SdfShape? fastShape);
                return GeometryPreviewRenderer.RenderDocument(document, evaluator, camera,
                    width, height, token, fastShape);
            }, token).ConfigureAwait(false);
            Debug.Info($"DSDF thumbnail: {Path.GetFileName(path)} {width}x{height} " +
                       $"on CPU in {timer.Elapsed.TotalMilliseconds:0} ms");
            return cpuPixels;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (DsdfFormatException ex)
        {
            Debug.Warning($"DSDF thumbnail: invalid document '{Path.GetFileName(path)}': {ex.Message}");
            return null;
        }
        catch (Exception ex)
        {
            Debug.Error($"DSDF thumbnail: failed to render '{Path.GetFileName(path)}'", ex);
            return null;
        }
        finally
        {
            RenderGate.Release();
        }
    }

    /// <summary>
    /// Builds the fixed three-quarter orbit camera used for every thumbnail. The declared
    /// bounds frame the model consistently; models without bounds fall back to a centred
    /// unit-volume view.
    /// </summary>
    private static GeometryPreviewCamera CameraFor(DsdfDocument document)
    {
        float3 minimum = new(-1.5f, 0f, -1.5f);
        float3 maximum = new(1.5f, 2.5f, 1.5f);
        if (document.Bounds is { } bounds && bounds.IsFinite && bounds.IsOrdered)
        {
            minimum = bounds.Min;
            maximum = bounds.Max;
        }

        float dx = maximum.x - minimum.x;
        float dy = maximum.y - minimum.y;
        float dz = maximum.z - minimum.z;
        float radius = 0.5f * MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        radius = Math.Clamp(radius, 0.05f, 500f);
        float distance = MathF.Max(radius * 1.85f, 0.5f);

        return new GeometryPreviewCamera
        {
            Target = new float3(
                (minimum.x + maximum.x) * 0.5f,
                (minimum.y + maximum.y) * 0.5f,
                (minimum.z + maximum.z) * 0.5f),
            Yaw = 0.72f,
            Pitch = 0.34f,
            Distance = distance,
        };
    }
}
