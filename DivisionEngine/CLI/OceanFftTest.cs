//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// DivisionEngine.Editor.exe --cli ocean-fft  (doc 20 standalone FFT field probe)
//
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using DivisionEngine.Components;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering;
using SkiaSharp;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Doc 20 standalone FFT field probe. Builds an OceanSettings block, calls the same
    /// RenderPipeline.RunOceanFftTestStandalone generator used by the surface path, and
    /// writes float dumps, PNG previews and timing/statistics JSON for the numpy reference.
    /// </summary>
    internal static class OceanFftTest
    {
        private static string? Opt(string[] args, string flag)
        {
            string eq = flag + "=";
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == flag) return i + 1 < args.Length ? args[i + 1] : throw new ArgumentException($"{flag} expects a value.");
                if (args[i].StartsWith(eq, StringComparison.Ordinal)) return args[i].Substring(eq.Length);
            }
            return null;
        }

        private static bool Flag(string[] args, string flag) => Array.IndexOf(args, flag) >= 0;

        private static int IntOpt(string[] args, string flag, int fallback)
        {
            string? s = Opt(args, flag);
            if (s is null) return fallback;
            if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
                throw new ArgumentException($"{flag} expects an integer, got '{s}'.");
            return v;
        }

        private static float FloatOpt(string[] args, string flag, float fallback)
        {
            string? s = Opt(args, flag);
            if (s is null) return fallback;
            if (!float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) || !float.IsFinite(v))
                throw new ArgumentException($"{flag} expects a finite number, got '{s}'.");
            return v;
        }

        private static string Sha256File(string path)
        {
            using FileStream fs = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        }

        private static void SaveFieldPng(string path, float[] field, int n, float min, float max)
        {
            if (!(max > min)) max = min + 1f;
            using SKBitmap bitmap = new(new SKImageInfo(n, n, SKColorType.Rgba8888, SKAlphaType.Opaque));
            byte[] bytes = new byte[n * n * 4];
            for (int y = 0; y < n; y++)
            {
                for (int x = 0; x < n; x++)
                {
                    float v = (field[y * n + x] - min) / (max - min);
                    byte g = (byte)Math.Clamp((int)(v * 255f), 0, 255);
                    int i = (y * n + x) * 4;
                    bytes[i] = g; bytes[i + 1] = g; bytes[i + 2] = g; bytes[i + 3] = 255;
                }
            }
            Marshal.Copy(bytes, 0, bitmap.GetPixels(), bytes.Length);
            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData data = image.Encode(SKEncodedImageFormat.Png, 90);
            using FileStream fs = File.Create(path);
            data.SaveTo(fs);
        }

        private static void WriteFloats(string path, float[] values)
        {
            using FileStream fs = File.Create(path);
            using BinaryWriter bw = new(fs);
            for (int i = 0; i < values.Length; i++) bw.Write(values[i]);
        }

        public static bool Run(string[] args)
        {
            string outDir = Path.GetFullPath(Opt(args, "--out") ?? Path.Combine("artifacts", "ocean-fft"));
            Directory.CreateDirectory(outDir);
            int seed = IntOpt(args, "--seed", IntOpt(args, "--ocean-seed", 1));
            float time = FloatOpt(args, "--time", 0f);
            int resolution = IntOpt(args, "--resolution", 256);
            if (resolution != 128 && resolution != 256 && resolution != 512)
                throw new ArgumentException("--resolution expects 128, 256 or 512.");
            float tile = FloatOpt(args, "--tile-size", 64f);
            float wind = FloatOpt(args, "--wind-speed", 12f);
            float windDir = FloatOpt(args, "--wind-dir", 0f);
            float chop = FloatOpt(args, "--choppiness", 0.8f);
            float amp = FloatOpt(args, "--amplitude", 1f);
            int frames = IntOpt(args, "--frames", 1);
            int timing = IntOpt(args, "--timing-frames", 20);
            bool spike = Flag(args, "--spike");
            string prefix = spike ? "spike" : "fft";

            OceanSettings ocean = new OceanSettings
            {
                oceanFftEnabled = true,
                oceanFftResolution = resolution,
                oceanFftWindSpeed = wind,
                oceanFftChoppiness = chop,
                oceanFftAmplitude = amp,
                oceanFftTileSize = tile,
                oceanSeed = seed,
                oceanWaveScale = 1f,
            };
            RenderPipeline pipeline = new();
            RenderPipeline.OceanFftTestResult result = pipeline.RunOceanFftTestStandalone(
                ocean, time, windDir, Math.Max(1, timing), spike ? 1 : 0);
            int n = result.resolution;
            float[] height = new float[n * n];
            float[] jacobian = new float[n * n];
            float[] fold = new float[n * n];
            float[] slope = new float[n * n * 2];
            float[] disp = new float[n * n * 4];
            double h2 = 0.0;
            double hSum = 0.0;
            float hMin = float.MaxValue, hMax = float.MinValue;
            float jMin = float.MaxValue, jMax = float.MinValue;
            double jSum = 0.0;
            int nanCount = 0;
            int foldCount = 0;
            for (int i = 0; i < n * n; i++)
            {
                float4 d = result.displacement[i];
                float4 m = result.normal[i];
                if (!float.IsFinite(d.x) || !float.IsFinite(d.y) || !float.IsFinite(d.z) || !float.IsFinite(d.w) ||
                    !float.IsFinite(m.x) || !float.IsFinite(m.y) || !float.IsFinite(m.z) || !float.IsFinite(m.w)) nanCount++;
                height[i] = d.y; jacobian[i] = d.w; fold[i] = m.z;
                slope[i * 2] = m.x; slope[i * 2 + 1] = m.y;
                disp[i * 4] = d.x; disp[i * 4 + 1] = d.y; disp[i * 4 + 2] = d.z; disp[i * 4 + 3] = d.w;
                h2 += (double)d.y * d.y; hSum += d.y; jSum += d.w;
                if (d.y < hMin) hMin = d.y; if (d.y > hMax) hMax = d.y;
                if (d.w < jMin) jMin = d.w; if (d.w > jMax) jMax = d.w;
                if (m.z > 0f) foldCount++;
            }
            float rms = (float)Math.Sqrt(h2 / (n * n));
            float jMean = (float)(jSum / (n * n));
            float slopeRmsX = 0f, slopeRmsY = 0f;
            for (int i = 0; i < n * n; i++) { slopeRmsX += slope[i * 2] * slope[i * 2]; slopeRmsY += slope[i * 2 + 1] * slope[i * 2 + 1]; }
            slopeRmsX = (float)Math.Sqrt(slopeRmsX / (n * n)); slopeRmsY = (float)Math.Sqrt(slopeRmsY / (n * n));
            WriteFloats(Path.Combine(outDir, prefix + "-height.f32"), height);
            WriteFloats(Path.Combine(outDir, prefix + "-displacement.f32"), disp);
            WriteFloats(Path.Combine(outDir, prefix + "-slope.f32"), slope);
            WriteFloats(Path.Combine(outDir, prefix + "-jacobian.f32"), jacobian);
            WriteFloats(Path.Combine(outDir, prefix + "-fold.f32"), fold);
            SaveFieldPng(Path.Combine(outDir, prefix + "-height.png"), height, n, hMin, hMax);
            SaveFieldPng(Path.Combine(outDir, prefix + "-jacobian.png"), jacobian, n, jMin, jMax);
            SaveFieldPng(Path.Combine(outDir, prefix + "-fold.png"), fold, n, 0f, 1f);
            float[] slopeMag = new float[n * n];
            float smax = 1e-6f;
            for (int i = 0; i < n * n; i++) { float s = MathF.Sqrt(slope[i * 2] * slope[i * 2] + slope[i * 2 + 1] * slope[i * 2 + 1]); slopeMag[i] = s; if (s > smax) smax = s; }
            SaveFieldPng(Path.Combine(outDir, prefix + "-slope.png"), slopeMag, n, 0f, smax);

            string baseDir = AppContext.BaseDirectory;
            string core = Path.Combine(baseDir, "DivisionEngine.Core.dll");
            string editor = Path.Combine(baseDir, "DivisionEngine.Editor.dll");
            object stats = new
            {
                schema = spike ? "ocean.fft.spike.v1" : "ocean.fft.stats.v1",
                seed, time, resolution = n, tileSize = tile, windSpeed = wind, windDirDeg = windDir,
                choppiness = chop, amplitude = amp, frames, spikeMode = spike,
                targetRms = result.targetRms, normalizationScale = result.normalizationScale,
                rmsHeight = rms, rmsRatio = result.targetRms > 0f ? rms / result.targetRms : 0f,
                heightMin = hMin, heightMax = hMax, mean = hSum / (n * n),
                slopeRmsX, slopeRmsY, jMin, jMax, jMean, foldFraction = foldCount / (float)(n * n),
                nanCount, timingMs = new { mean = result.meanMs, median = result.medianMs, min = result.minMs, max = result.maxMs, batchMean = result.batchMeanMs, repeats = result.timingRepeats },
                coreDllSha256 = File.Exists(core) ? Sha256File(core) : null,
                editorDllSha256 = File.Exists(editor) ? Sha256File(editor) : null,
                commandLine = System.Environment.GetCommandLineArgs(),
            };
            File.WriteAllText(Path.Combine(outDir, prefix + "-stats.json"), JsonSerializer.Serialize(stats, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"ocean-fft: {n}x{n} seed={seed} time={time} rms={rms:F5} target={result.targetRms:F5} jMin={jMin:F4} foldFrac={foldCount / (float)(n * n):F4} meanMs={result.meanMs:F3} medianMs={result.medianMs:F3} out={outDir}");
            return true;
        }
    }
}
