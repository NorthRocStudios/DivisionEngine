//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;
using System.Collections.Generic;

namespace DivisionEngine.Editor;

/// <summary>
/// The complete option surface shared by the render commands (<c>shot</c> and <c>bench</c>).
/// Kept next to <see cref="CliArgs"/> so unknown options can be rejected while the actual
/// option appliers remain readable in DivisionCli.cs.
/// </summary>
internal static class CliRenderOptions
{
    // Cloud layer flags are generated as --cloud{0..3}-{suffix}; both the parser loop and
    // this allowlist derive from the same public suffix list.
    internal static readonly string[] CloudLayerSuffixes =
    [
        "kind", "enabled", "coverage", "density", "altitude", "thickness", "scale",
        "detail-scale", "speed", "anisotropy", "erosion", "warp", "lighting", "anvil",
        "seed", "steps",
    ];

    private static readonly string[] CommonFlags =
    [
        // Capture/render switches and shader overrides.
        "--width", "--height", "--extra-objects", "--sky", "--pos", "--look",
        "--readback", "--checkerboard", "--no-checkerboard", "--shader-opt", "--shader-model",
        // Anti-aliasing.
        "--ctss", "--no-ctss", "--ctss-coverage", "--ctss-debug",
        "--fxaa", "--no-fxaa", "--fxaa-debug",
        "--smaa", "--no-smaa", "--smaa-threshold", "--smaa-steps", "--smaa-diag-steps",
        "--smaa-corner", "--smaa-debug", "--smaa-no-predication", "--smaa-pred-threshold",
        "--smaa-pred-scale", "--smaa-pred-strength",
        "--taa", "--no-taa", "--taa-jitter", "--taa-history", "--taa-clamp", "--taa-sharpen",
        "--taa-motion", "--taa-depth", "--taa-debug",
        // Post chain / debug / dispatch gates.
        "--no-ser", "--no-post", "--no-denoise", "--no-reflections", "--no-refractions",
        "--no-temporal", "--spp", "--denoise-channel", "--self-ao", "--effects",
        "--bloom", "--bloom-intensity", "--bloom-threshold", "--bloom-knee", "--bloom-radius",
        "--bloom-passes",
        // Sky, atmosphere, sun and cloud tuning.
        "--sky-preset", "--sky-ambient-gain", "--clouds", "--no-clouds", "--cloud-quality",
        "--cloud-shadows", "--cloud-ms-octaves", "--cloud-light-cone-tap-mult", "--cloud-layer-count",
        "--cloud-coverage", "--cloud-temporal", "--no-cloud-temporal", "--cloud-detail-wisp",
        "--no-cloud-detail-wisp", "--cloud-ao", "--cloud-shape-v2", "--cloud-layer-union",
        "--cloud-aerial", "--cloud-temporal-clip", "--cloud-temporal-depth",
        "--cloud-temporal-depth-tolerance", "--cloud-temporal-depth-weight", "--cloud-temporal-clip-k",
        "--cloud-history-weight-cap", "--cloud-res", "--orbit", "--lut-cadence",
        "--sun-shafts", "--no-sun-shafts", "--sun-dir",
        "--atmosphere-aerial", "--atmosphere-aerial-strength", "--atmosphere-exposure",
        "--atmosphere-aerosol", "--atmosphere-ozone", "--atmosphere-multiscatter",
        "--atmosphere-ground-albedo", "--sun-intensity", "--sun-color", "--sun-disc-size",
        "--sun-falloff",
    ];

    private static readonly string[] BenchOnlyFlags =
    [
        "--frames", "--warmup", "--move",
    ];

    private static readonly string[] ShotOnlyFlags =
    [
        "--out", "--fixed-frame", "--turn-per-frame", "--move-per-frame", "--move-from-frame",
        "--shot-frames", "--shot-stride", "--seed", "--debug-mode", "--terrain-infinite",
        "--no-terrain", "--grass", "--no-grass", "--show-bounds", "--grid", "--grid-plane",
        "--reload-shaders",
    ];

    private static readonly Lazy<HashSet<string>> BenchAllowed = new(() => BuildAllowed(BenchOnlyFlags));
    private static readonly Lazy<HashSet<string>> ShotAllowed = new(() => BuildAllowed(ShotOnlyFlags));

    private static HashSet<string> BuildAllowed(string[] commandFlags)
    {
        HashSet<string> allowed = new(CommonFlags, StringComparer.OrdinalIgnoreCase);
        allowed.UnionWith(DivisionCLI.OceanFlagNames);
        allowed.UnionWith(FluidCli.AllowedFlags);
        allowed.UnionWith(OceanFluidCli.AllowedFlags);
        allowed.UnionWith(commandFlags);
        return allowed;
    }

    /// <summary>Rejects unknown options on <c>--cli bench</c> (2,000+ accepted flags are still a subset of this set).</summary>
    public static void ValidateBench(string[] args) => Validate(args, BenchAllowed.Value);

    /// <summary>Rejects unknown options on <c>--cli shot</c>.</summary>
    public static void ValidateShot(string[] args) => Validate(args, ShotAllowed.Value);

    private static void Validate(string[] args, HashSet<string> allowed) =>
        CliArgs.Validate(args, allowed, startIndex: 2, alsoAllowed: IsCloudLayerFlag);

    /// <summary>True for one of the generated <c>--cloud0..3-&lt;suffix&gt;</c> options.</summary>
    internal static bool IsCloudLayerFlag(string name)
    {
        if (name.Length < 10 || !name.StartsWith("--cloud", StringComparison.OrdinalIgnoreCase)) return false;
        char layer = name[7];
        if (layer is < '0' or > '3' || name[8] != '-') return false;
        string suffix = name[9..];
        foreach (string candidate in CloudLayerSuffixes)
            if (suffix.Equals(candidate, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
