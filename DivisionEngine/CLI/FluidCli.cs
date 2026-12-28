//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;
using System.Globalization;
using DivisionEngine.Components;
using DivisionEngine.Rendering.Fluid;
using Environment = DivisionEngine.Components.Environment;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Shared <c>--fluid*</c> option handling for shot, bench and gputimings. Strictly
    /// validates the fluid flag namespace, configures the active world's FluidSettings,
    /// applies explicit overrides after any preset/scene choice, and echoes the effective
    /// state on its own <c>fluid:</c> line. Off means no component mutation and no GPU work.
    /// </summary>
    internal static class FluidCli
    {
        private static readonly string[] AllowedFlags =
        [
            "--fluid", "--fluid-scene", "--fluid-quality", "--fluid-at", "--fluid-size",
            "--fluid-debug", "--fluid-paused", "--fluid-seed", "--fluid-reset",
            "--fluid-no-terrain", "--fluid-no-ground", "--fluid-no-colliders",
            "--fluid-iterations", "--fluid-substeps", "--fluid-trace-scale", "--fluid-view-steps", "--fluid-resolution",
        ];

        private static string? GetValue(string[] args, string flag, out bool present)
        {
            present = false;
            string prefix = flag + "=";
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Equals(flag, StringComparison.Ordinal))
                {
                    present = true;
                    if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        throw new ArgumentException($"{flag} expects a value.");
                    return args[i + 1];
                }
                if (args[i].StartsWith(prefix, StringComparison.Ordinal))
                {
                    present = true;
                    return args[i].Substring(prefix.Length);
                }
            }
            return null;
        }

        private static bool HasFlag(string[] args, string flag) => Array.IndexOf(args, flag) >= 0;

        private static FluidSettings? FindExistingFluidSettings(World world)
        {
            foreach ((uint id, FluidSettings candidate) in world.QueryData<FluidSettings>())
            {
                if (world.IsEntityEnabled(id)) return candidate;
            }
            return null;
        }

        private static FluidSettings? FindOrCreateFluidSettings(World world)
        {
            FluidSettings? existing = FindExistingFluidSettings(world);
            if (existing != null) return existing;
            foreach ((uint id, Environment _) in world.QueryData<Environment>())
            {
                if (!world.IsEntityEnabled(id)) continue;
                FluidSettings created = new();
                world.AddComponent(id, created);
                return created;
            }
            return null;
        }

        private static float3 ParseVector3(string flag, string text)
        {
            string[] parts = text.Split(',');
            if (parts.Length != 3 ||
                !float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) ||
                !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y) ||
                !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z) ||
                !float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                throw new ArgumentException($"{flag} expects x,y,z (three finite numbers).");
            return new float3(x, y, z);
        }

        /// <summary>Applies all fluid CLI options to the current world and prints the fluid echo.</summary>
        public static void Apply(World? world, string[] args)
        {
            bool anyFluidFlag = false;
            foreach (string arg in args)
            {
                if (!arg.StartsWith("--fluid", StringComparison.Ordinal)) continue;
                anyFluidFlag = true;
                string name = arg;
                int equals = name.IndexOf('=');
                if (equals >= 0) name = name.Substring(0, equals);
                if (Array.IndexOf(AllowedFlags, name) < 0)
                    throw new ArgumentException($"Unknown fluid option '{name}'. Valid: {string.Join(", ", AllowedFlags)}");
            }
            if (!anyFluidFlag || world == null) return;

            string? fluidValue = GetValue(args, "--fluid", out bool fluidPresent);
            string? qualityValue = GetValue(args, "--fluid-quality", out bool qualityPresent);
            string? atValue = GetValue(args, "--fluid-at", out bool atPresent);
            string? sizeValue = GetValue(args, "--fluid-size", out bool sizePresent);
            string? debugValue = GetValue(args, "--fluid-debug", out bool debugPresent);
            string? pausedValue = GetValue(args, "--fluid-paused", out bool pausedPresent);
            string? seedValue = GetValue(args, "--fluid-seed", out bool seedPresent);
            string? iterationsValue = GetValue(args, "--fluid-iterations", out bool iterationsPresent);
            string? substepsValue = GetValue(args, "--fluid-substeps", out bool substepsPresent);
            string? traceScaleValue = GetValue(args, "--fluid-trace-scale", out bool traceScalePresent);
            string? viewStepsValue = GetValue(args, "--fluid-view-steps", out bool viewStepsPresent);
            string? resolutionValue = GetValue(args, "--fluid-resolution", out bool resolutionPresent);
            bool resetRequested = HasFlag(args, "--fluid-reset");
            bool noTerrain = HasFlag(args, "--fluid-no-terrain");
            bool noGround = HasFlag(args, "--fluid-no-ground");
            bool noColliders = HasFlag(args, "--fluid-no-colliders");
            string? sceneValue = GetValue(args, "--fluid-scene", out _);

            FluidSettings? settings = FindExistingFluidSettings(world);
            if (settings == null)
            {
                bool enabling = false;
                if (fluidPresent && fluidValue is not null && !fluidValue.Equals("off", StringComparison.OrdinalIgnoreCase))
                    enabling = true;
                if (sceneValue is not null) enabling = true;
                if (enabling) settings = FindOrCreateFluidSettings(world);
            }

            if (settings != null)
            {
                if (fluidPresent)
                {
                    string value = (fluidValue ?? string.Empty).Trim().ToLowerInvariant();
                    if (value is "off" or "none" or "0" or "false")
                    {
                        settings.fluidEnabled = false;
                    }
                    else if (value is "on" or "1" or "true")
                    {
                        settings.fluidEnabled = true;
                        if (settings.fluidPresetApplied != (int)settings.fluidPreset)
                            FluidPresets.Apply(settings, settings.fluidPreset);
                    }
                    else if (FluidPresets.TryParse(value, out FluidSettings.FluidPreset preset) &&
                             preset != FluidSettings.FluidPreset.Custom)
                    {
                        FluidPresets.Apply(settings, preset);
                        settings.fluidPreset = preset;
                        settings.fluidEnabled = true;
                    }
                    else if (value == "custom")
                    {
                        settings.fluidPreset = FluidSettings.FluidPreset.Custom;
                        settings.fluidPresetApplied = (int)FluidSettings.FluidPreset.Custom;
                        settings.fluidEnabled = true;
                    }
                    else
                    {
                        throw new ArgumentException(
                            $"--fluid expects off, on, custom or a preset ({string.Join(", ", FluidPresets.Names)}).");
                    }
                }

                if (qualityPresent)
                {
                    string q = (qualityValue ?? string.Empty).Trim().ToLowerInvariant();
                    settings.fluidQuality = q switch
                    {
                        "low" => FluidSettings.FluidQuality.Low,
                        "medium" or "med" => FluidSettings.FluidQuality.Medium,
                        "high" => FluidSettings.FluidQuality.High,
                        _ => throw new ArgumentException("--fluid-quality expects low, medium or high."),
                    };
                }
                if (atPresent)
                {
                    settings.fluidAnchor = ParseVector3("--fluid-at", atValue ?? string.Empty);
                }
                if (sizePresent)
                {
                    float3 size = ParseVector3("--fluid-size", sizeValue ?? string.Empty);
                    if (size.x <= 0f || size.y <= 0f || size.z <= 0f)
                        throw new ArgumentException("--fluid-size requires positive X, Y and Z extents.");
                    settings.fluidDomainSizeM = size;
                }
                if (debugPresent)
                {
                    string d = (debugValue ?? string.Empty).Trim().ToLowerInvariant();
                    settings.fluidDebugView = d switch
                    {
                        "none" or "0" => FluidSettings.FluidDebugView.None,
                        "smoke" or "density" => FluidSettings.FluidDebugView.SmokeDensity,
                        "temp" or "temperature" => FluidSettings.FluidDebugView.Temperature,
                        "fuel" => FluidSettings.FluidDebugView.Fuel,
                        "velocity" or "vel" => FluidSettings.FluidDebugView.Velocity,
                        "emission" or "flame" => FluidSettings.FluidDebugView.Emission,
                        "transmittance" or "transmission" => FluidSettings.FluidDebugView.Transmittance,
                        "steps" or "raysteps" => FluidSettings.FluidDebugView.RaySteps,
                        "divergence" or "div" => FluidSettings.FluidDebugView.Divergence,
                        _ => throw new ArgumentException("--fluid-debug expects none, density, temperature, fuel, velocity, emission, transmittance, steps or divergence."),
                    };
                }
                if (pausedPresent)
                {
                    string p = (pausedValue ?? string.Empty).Trim().ToLowerInvariant();
                    settings.fluidPaused = p switch
                    {
                        "on" or "1" or "true" or "yes" => true,
                        "off" or "0" or "false" or "no" => false,
                        _ => throw new ArgumentException("--fluid-paused expects on or off."),
                    };
                }
                if (seedPresent)
                {
                    if (!int.TryParse(seedValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seed) || seed < 0)
                        throw new ArgumentException("--fluid-seed expects a non-negative integer.");
                    settings.fluidSeed = Math.Min(seed, 1_000_000);
                }
                if (resolutionPresent)
                {
                    if (!int.TryParse(resolutionValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int grid) ||
                        grid < 32 || grid > 192)
                        throw new ArgumentException("--fluid-resolution expects an integer from 32 to 192.");
                    settings.fluidSimResolution = grid;
                }
                if (iterationsPresent)
                {
                    if (!int.TryParse(iterationsValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iterations) ||
                        iterations < 2 || iterations > 64)
                        throw new ArgumentException("--fluid-iterations expects an integer from 2 to 64.");
                    settings.fluidPressureIterations = iterations;
                }
                if (substepsPresent)
                {
                    if (!int.TryParse(substepsValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int substeps) ||
                        substeps < 1 || substeps > 4)
                        throw new ArgumentException("--fluid-substeps expects an integer from 1 to 4.");
                    settings.fluidSubsteps = substeps;
                }
                if (traceScalePresent)
                {
                    if (!float.TryParse(traceScaleValue, NumberStyles.Float, CultureInfo.InvariantCulture, out float traceScale) ||
                        traceScale < 0.25f || traceScale > 1f)
                        throw new ArgumentException("--fluid-trace-scale expects a number from 0.25 to 1.");
                    settings.fluidTraceScale = traceScale;
                }
                if (viewStepsPresent)
                {
                    if (!int.TryParse(viewStepsValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int steps) ||
                        steps < 4 || steps > 64)
                        throw new ArgumentException("--fluid-view-steps expects an integer from 4 to 64.");
                    settings.fluidViewSteps = steps;
                }
                if (resetRequested) settings.fluidResetToken = Math.Min(settings.fluidResetToken + 1, 1_000_000);
                if (noTerrain) settings.fluidTerrainCollision = false;
                if (noGround) settings.fluidGroundCollision = false;
                if (noColliders) settings.fluidCollidersEnabled = false;
            }

            bool enabled = settings?.fluidEnabled ?? false;
            FluidSettings.FluidPreset activePreset = settings?.fluidPreset ?? FluidSettings.FluidPreset.Campfire;
            FluidSettings.FluidQuality activeQuality = settings?.fluidQuality ?? FluidSettings.FluidQuality.Medium;
            int resolution = settings == null ? 0 : FluidConstants.ResolveSimulationResolution(settings);
            float3 anchor = settings?.fluidAnchor ?? new float3(0f, 0f, 0f);
            float3 domain = settings?.fluidDomainSizeM ?? new float3(6f, 9f, 6f);
            FluidSettings.FluidDebugView activeDebug = settings?.fluidDebugView ?? FluidSettings.FluidDebugView.None;
            bool paused = settings?.fluidPaused ?? false;
            int activeSeed = settings?.fluidSeed ?? 1;
            int pressureResolution = resolution > 0 ? Math.Max(24, resolution / 2) : 0;
            double fieldMemoryMiB = resolution > 0
                ? (4.0 * resolution * resolution * resolution + 3.0 * pressureResolution * pressureResolution * pressureResolution)
                    * 16.0 / (1024.0 * 1024.0)
                : 0.0;
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "fluid: enabled={0} preset={1} quality={2} resolution={3} fieldsMiB={4:F1} anchor={5:F2},{6:F2},{7:F2} domain={8:F2}x{9:F2}x{10:F2} debug={11} paused={12} seed={13} ground={14} terrain={15} colliders={16}{17}",
                enabled ? "on" : "off", FluidPresets.DisplayName(activePreset), activeQuality.ToString().ToLowerInvariant(),
                resolution, fieldMemoryMiB, anchor.x, anchor.y, anchor.z, domain.x, domain.y, domain.z,
                activeDebug.ToString(), paused ? "on" : "off", activeSeed,
                settings?.fluidGroundCollision ?? true ? "on" : "off",
                settings?.fluidTerrainCollision ?? true ? "on" : "off",
                settings?.fluidCollidersEnabled ?? true ? "on" : "off",
                sceneValue is null ? string.Empty : $" scene={sceneValue.ToLowerInvariant()}"));
        }
    }
}
