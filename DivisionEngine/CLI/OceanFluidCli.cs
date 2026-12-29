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
using DivisionEngine.Rendering;
using DivisionEngine.Rendering.Ocean;
using Environment = DivisionEngine.Components.Environment;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Shared <c>--ocean-fluid*</c> option handling for shot, bench and gputimings. Strictly
    /// validates the ocean-fluid flag namespace, configures the active world's
    /// <see cref="OceanSettings"/> Ocean Fluid fields after any scene preset, posts the
    /// per-invocation diagnostics static and echoes the effective state on its own
    /// <c>ocean-fluid:</c> line. Off is the default: with no ocean-fluid flag nothing is
    /// mutated, no line is printed and the baseline stdout of every render command is
    /// unchanged. The ocean pass must be enabled separately (<c>--ocean on</c>, or the
    /// <c>--ocean-fluid-scene wake</c> hero scene); <c>--ocean-fluid on</c> does not silently
    /// turn the ocean on, and the echo reports <c>active = enabled &amp;&amp; ocean</c>.
    /// </summary>
    internal static class OceanFluidCli
    {
        private static readonly string[] AllowedFlags =
        [
            "--ocean-fluid", "--no-ocean-fluid",
            "--ocean-fluid-quality",
            "--ocean-fluid-coupling", "--no-ocean-fluid-coupling",
            "--ocean-fluid-foam", "--no-ocean-fluid-foam",
            "--ocean-fluid-anchor",
            "--ocean-fluid-debug",
            "--ocean-fluid-paused",
            "--ocean-fluid-seed",
            "--ocean-fluid-reset",
            "--ocean-fluid-scene",
            "--ocean-fluid-diagnostics",
        ];

        // The fallback cage anchor is a world-space position; clamp each axis like
        // --ocean-level does so a typo cannot send the 12 m cage to infinity.
        private const float AnchorLimit = 10000f;

        // Matches OceanSettings' [Range(0, 1000000)] on the seed and reset token.
        private const int SeedMax = 1_000_000;

        private sealed class ParsedOptions
        {
            public bool Any;
            public bool? Enabled;
            public OceanFluidQuality? Quality;
            public bool? Coupling;
            public bool? Foam;
            public float3? Anchor;
            public OceanFluidDebugView? Debug;
            public bool? Paused;
            public int? Seed;
            public bool Reset;
            public string? Scene;
            public bool? Diagnostics;
            public bool NoEnabled;
            public bool NoCoupling;
            public bool NoFoam;
        }

        /// <summary>
        /// Parses and strictly validates every ocean-fluid option, applies it to the active
        /// world's <see cref="OceanSettings"/> and prints one <c>ocean-fluid:</c> echo line.
        /// Accepts both <c>--flag value</c> and <c>--flag=value</c>. Unknown
        /// <c>--ocean-fluid*</c>/<c>--no-ocean-fluid*</c> flags and missing or malformed values
        /// throw <see cref="ArgumentException"/>; negative aliases win over positive forms.
        /// Safe without a world (values are still validated); a world without an Environment
        /// or OceanSettings does not crash and reports the effective off defaults.
        /// </summary>
        public static void Apply(World? world, string[] args)
        {
            ParsedOptions options = Parse(args);
            bool diagnostics = options.Diagnostics ?? false;

            // Per-invocation state: a prior --ocean-fluid-diagnostics must not leak into the
            // next capture/gputimings run in the same process. Apply always runs after the
            // reset in ApplyTestRenderOptions; setting it here covers direct callers too.
            RenderPipeline.OceanFluidDiagnostics = world is not null && options.Any && diagnostics;

            if (!options.Any || world is null) return;

            OceanSettings? settings = FindOrCreateOceanSettings(world);
            if (settings is not null)
            {
                if (options.Enabled.HasValue) settings.oceanFluidEnabled = options.Enabled.Value;
                if (options.Quality.HasValue) settings.oceanFluidQuality = options.Quality.Value;
                if (options.Coupling.HasValue) settings.oceanFluidCoupling = options.Coupling.Value;
                if (options.Foam.HasValue) settings.oceanFluidFoam = options.Foam.Value;
                if (options.Anchor.HasValue) settings.oceanFluidAnchor = options.Anchor.Value;
                if (options.Debug.HasValue) settings.oceanFluidDebug = options.Debug.Value;
                if (options.Paused.HasValue) settings.oceanFluidPaused = options.Paused.Value;
                if (options.Seed.HasValue) settings.oceanFluidSeed = options.Seed.Value;
                if (options.Reset)
                    settings.oceanFluidResetToken = Math.Min(settings.oceanFluidResetToken + 1, SeedMax);
            }

            // Echo the effective component state, or the documented defaults when the world
            // has no Environment/OceanSettings home to hold the flags.
            bool enabled = settings?.oceanFluidEnabled ?? false;
            bool oceanEnabled = settings?.oceanEnabled ?? false;
            OceanFluidQuality quality = settings?.oceanFluidQuality ?? OceanFluidQuality.Medium;
            bool coupling = settings?.oceanFluidCoupling ?? true;
            bool foam = settings?.oceanFluidFoam ?? true;
            float3 anchor = settings?.oceanFluidAnchor ?? new float3(0f, 0f, 0f);
            OceanFluidDebugView debug = settings?.oceanFluidDebug ?? OceanFluidDebugView.None;
            bool paused = settings?.oceanFluidPaused ?? false;
            int seed = settings?.oceanFluidSeed ?? 1;
            int resetToken = settings?.oceanFluidResetToken ?? 0;
            string scene = options.Scene ?? "none";

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "ocean-fluid: enabled={0} ocean={1} active={2} quality={3} grid={4} particles={5} coupling={6} foam={7} anchor={8:F2},{9:F2},{10:F2} debug={11} paused={12} seed={13} resetToken={14} scene={15} diagnostics={16}",
                OnOff(enabled), OnOff(oceanEnabled), OnOff(enabled && oceanEnabled),
                QualityToken(quality), OceanFluidConstants.GridResolution(quality),
                OceanFluidConstants.ParticleCapacity(quality), OnOff(coupling), OnOff(foam),
                anchor.x, anchor.y, anchor.z, DebugToken(debug), OnOff(paused), seed, resetToken,
                scene, OnOff(diagnostics)));
        }

        private static ParsedOptions Parse(string[] args)
        {
            ParsedOptions options = new();

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (!arg.StartsWith("--ocean-fluid", StringComparison.Ordinal) &&
                    !arg.StartsWith("--no-ocean-fluid", StringComparison.Ordinal))
                    continue;

                options.Any = true;
                int equals = arg.IndexOf('=');
                string name = equals >= 0 ? arg.Substring(0, equals) : arg;
                string? inline = equals >= 0 ? arg.Substring(equals + 1) : null;

                if (Array.IndexOf(AllowedFlags, name) < 0)
                    throw new ArgumentException(
                        $"Unknown ocean-fluid option '{name}'. Valid: {string.Join(", ", AllowedFlags)}");

                // Bare switches: the negative aliases and reset never take a value.
                if (name is "--no-ocean-fluid" or "--no-ocean-fluid-coupling" or
                    "--no-ocean-fluid-foam" or "--ocean-fluid-reset")
                {
                    if (inline is not null)
                        throw new ArgumentException($"{name} does not take a value.");
                    switch (name)
                    {
                        case "--no-ocean-fluid": options.NoEnabled = true; break;
                        case "--no-ocean-fluid-coupling": options.NoCoupling = true; break;
                        case "--no-ocean-fluid-foam": options.NoFoam = true; break;
                        default: options.Reset = true; break;
                    }
                    continue;
                }

                // --ocean-fluid-diagnostics: bare enables, an explicit on|off (space or = form)
                // disables/enables it. A non-flag token after the bare switch is its value.
                if (name == "--ocean-fluid-diagnostics")
                {
                    bool value;
                    if (inline is not null)
                    {
                        value = ParseToggle(name, inline);
                    }
                    else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        value = ParseToggle(name, args[++i]);
                    }
                    else
                    {
                        value = true;
                    }
                    options.Diagnostics ??= value;
                    continue;
                }

                // Every other flag takes one value: --flag value or --flag=value.
                string token;
                if (inline is not null)
                {
                    token = inline;
                }
                else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    token = args[++i];
                }
                else if (name == "--ocean-fluid-scene")
                {
                    throw new ArgumentException(
                        $"{name} requires a value ({string.Join(", ", OceanFluidScenes.Names)}).");
                }
                else
                {
                    throw new ArgumentException($"{name} expects a value.");
                }

                switch (name)
                {
                    case "--ocean-fluid":
                        options.Enabled ??= ParseToggle(name, token);
                        break;
                    case "--ocean-fluid-quality":
                        options.Quality ??= ParseQuality(token);
                        break;
                    case "--ocean-fluid-coupling":
                        options.Coupling ??= ParseToggle(name, token);
                        break;
                    case "--ocean-fluid-foam":
                        options.Foam ??= ParseToggle(name, token);
                        break;
                    case "--ocean-fluid-anchor":
                        options.Anchor ??= ParseAnchor(token);
                        break;
                    case "--ocean-fluid-debug":
                        options.Debug ??= ParseDebug(token);
                        break;
                    case "--ocean-fluid-paused":
                        options.Paused ??= ParseToggle(name, token);
                        break;
                    case "--ocean-fluid-seed":
                        options.Seed ??= ParseSeed(token);
                        break;
                    case "--ocean-fluid-scene":
                        options.Scene ??= OceanFluidScenes.ParseName(token);
                        break;
                }
            }

            // Negative aliases always win over positive forms, regardless of order.
            if (options.NoEnabled) options.Enabled = false;
            if (options.NoCoupling) options.Coupling = false;
            if (options.NoFoam) options.Foam = false;
            return options;
        }

        private static OceanSettings? FindOrCreateOceanSettings(World world)
        {
            foreach ((uint id, OceanSettings candidate) in world.QueryData<OceanSettings>())
            {
                if (!world.IsEntityEnabled(id)) continue;
                return candidate;
            }

            foreach ((uint id, Environment _) in world.QueryData<Environment>())
            {
                if (!world.IsEntityEnabled(id)) continue;
                OceanSettings created = new();
                world.AddComponent(id, created);
                return created;
            }
            return null;
        }

        private static bool ParseToggle(string flag, string text)
        {
            return text.Trim().ToLowerInvariant() switch
            {
                "on" or "true" or "1" or "yes" => true,
                "off" or "false" or "0" or "no" => false,
                _ => throw new ArgumentException($"{flag} expects on or off, got '{text}'."),
            };
        }

        private static OceanFluidQuality ParseQuality(string text)
        {
            return text.Trim().ToLowerInvariant() switch
            {
                "low" or "0" => OceanFluidQuality.Low,
                "medium" or "med" or "1" => OceanFluidQuality.Medium,
                "high" or "2" => OceanFluidQuality.High,
                _ => throw new ArgumentException($"--ocean-fluid-quality expects low, medium or high, got '{text}'."),
            };
        }

        private static OceanFluidDebugView ParseDebug(string text)
        {
            return text.Trim().ToLowerInvariant() switch
            {
                "none" or "0" => OceanFluidDebugView.None,
                "ocean-only" or "oceanonly" or "ocean" or "1" => OceanFluidDebugView.OceanOnly,
                "flip-only" or "fliponly" or "flip" or "2" => OceanFluidDebugView.FlipOnly,
                "mask" or "3" => OceanFluidDebugView.Mask,
                "feedback" or "4" => OceanFluidDebugView.Feedback,
                "pressure" or "5" => OceanFluidDebugView.Pressure,
                "particles" or "6" => OceanFluidDebugView.Particles,
                _ => throw new ArgumentException(
                    $"--ocean-fluid-debug expects none, ocean-only, flip-only, mask, feedback, pressure or particles, got '{text}'."),
            };
        }

        private static float3 ParseAnchor(string text)
        {
            string[] parts = text.Split(',');
            if (parts.Length != 3 ||
                !float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) ||
                !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y) ||
                !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z) ||
                !float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                throw new ArgumentException($"--ocean-fluid-anchor expects x,y,z (three finite numbers), got '{text}'.");

            return new float3(
                Math.Clamp(x, -AnchorLimit, AnchorLimit),
                Math.Clamp(y, -AnchorLimit, AnchorLimit),
                Math.Clamp(z, -AnchorLimit, AnchorLimit));
        }

        private static int ParseSeed(string text)
        {
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seed))
                throw new ArgumentException($"--ocean-fluid-seed expects an integer, got '{text}'.");
            return Math.Clamp(seed, 0, SeedMax);
        }

        private static string OnOff(bool value) => value ? "on" : "off";

        private static string QualityToken(OceanFluidQuality quality) => quality switch
        {
            OceanFluidQuality.Low => "low",
            OceanFluidQuality.High => "high",
            _ => "medium",
        };

        private static string DebugToken(OceanFluidDebugView view) => view switch
        {
            OceanFluidDebugView.OceanOnly => "ocean-only",
            OceanFluidDebugView.FlipOnly => "flip-only",
            OceanFluidDebugView.Mask => "mask",
            OceanFluidDebugView.Feedback => "feedback",
            OceanFluidDebugView.Pressure => "pressure",
            OceanFluidDebugView.Particles => "particles",
            _ => "none",
        };
    }
}
