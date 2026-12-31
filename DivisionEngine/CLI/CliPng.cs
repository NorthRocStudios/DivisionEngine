//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;
using System.IO;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace DivisionEngine.Editor;

/// <summary>
/// Shared PNG writers for the headless CLI tests. All render commands write the same
/// bottom-up float4 frame buffer as a top-down RGBA PNG; keeping one implementation
/// removes the per-test SkiaSharp encode copies and guarantees identical byte output
/// (PNG is lossless, so the encoder quality hint does not change the file).
/// </summary>
internal static class CliPng
{
    /// <summary>Writes a top-down RGBA PNG from a bottom-up render buffer, creating the target directory.</summary>
    public static void Save(string path, float4[] pixels, int width, int height, bool flipY = true, int quality = 90)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        using SKBitmap bitmap = new(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        byte[] bytes = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                float4 p = pixels[(flipY ? height - 1 - y : y) * width + x];
                int i = (y * width + x) * 4;
                bytes[i + 0] = (byte)System.Math.Clamp((int)(p.x * 255f), 0, 255);
                bytes[i + 1] = (byte)System.Math.Clamp((int)(p.y * 255f), 0, 255);
                bytes[i + 2] = (byte)System.Math.Clamp((int)(p.z * 255f), 0, 255);
                bytes[i + 3] = 255;
            }
        }
        Marshal.Copy(bytes, 0, bitmap.GetPixels(), bytes.Length);

        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, quality);
        using FileStream stream = File.Create(path);
        data.SaveTo(stream);
    }

    /// <summary>Writes a bottom-up <c>(path, pixels, width, height)</c> PNG.</summary>
    public static void SavePng(string path, float4[] pixels, int width, int height) =>
        Save(path, pixels, width, height);

    /// <summary>Writes a bottom-up <c>(path, width, height, pixels)</c> PNG.</summary>
    public static void SavePng(string path, int width, int height, float4[] pixels) =>
        Save(path, pixels, width, height);

    /// <summary>Writes a bottom-up <c>(pixels, width, height, path, flip)</c> PNG.</summary>
    public static void WritePng(float4[] pixels, int width, int height, string path, bool flipY = true) =>
        Save(path, pixels, width, height, flipY);

    /// <summary>Writes a grayscale float image as RGB PNG (used by AA quality gates).</summary>
    public static void SaveLuma(string path, float[] luma, int width, int height)
    {
        float4[] pixels = new float4[width * height];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = new float4(luma[i], luma[i], luma[i], 1f);
        Save(path, pixels, width, height);
    }

    /// <summary>Writes a boolean mask as a black/white RGB PNG.</summary>
    public static void SaveMask(string path, bool[] mask, int width, int height)
    {
        float4[] pixels = new float4[width * height];
        for (int i = 0; i < pixels.Length; i++)
        {
            float v = mask[i] ? 1f : 0f;
            pixels[i] = new float4(v, v, v, 1f);
        }
        Save(path, pixels, width, height);
    }
}
