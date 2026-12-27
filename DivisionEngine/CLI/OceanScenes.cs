//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// `--ocean-scene` CLI scene presets (doc 08 section 4.3).
//
using System;
using System.Collections.Generic;
using DivisionEngine.Components;
using DivisionEngine.Components.Lights;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.MathUtilities;
using Environment = DivisionEngine.Components.Environment;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// CLI-only ocean look scenes for <c>--ocean-scene open|horizon|shoreline|island|seascape</c>.
    /// A scene strips the project-less default world down to the entities its look needs,
    /// sets the scene's sea datum on the environment's <see cref="OceanSettings"/> and
    /// frames the default camera. It works whether <c>--ocean</c> is on or off, so the
    /// same scene is a same-world off control.
    /// </summary>
    public static class OceanScenes
    {
        /// <summary>Scene names accepted by <c>--ocean-scene</c>, in table order.</summary>
        public static readonly string[] Names = ["open", "horizon", "shoreline", "island", "seascape"];

        private const string Flag = "--ocean-scene";

        private sealed class ScenePreset
        {
            public ScenePreset(string name, float oceanLevel, float3 position, float3 lookDirection, bool keepsTerrain)
            {
                Name = name;
                OceanLevel = oceanLevel;
                Position = position;
                LookDirection = lookDirection;
                KeepsTerrain = keepsTerrain;
            }

            public string Name { get; }
            public float OceanLevel { get; }
            public float3 Position { get; }
            public float3 LookDirection { get; }
            public bool KeepsTerrain { get; }
        }

        // Starting values from doc 08 section 4.3; tune only with a recorded calibration.
        // shoreline calibrated 2026-12-26 (Phase 1A): level -88, camera 2.5 m above sea
        // (0.7 m above ground), pitch -0.05 rad; see
        // artifacts/ocean-simulation/after/phase1a/calibration/calibration.json.
        private static readonly ScenePreset[] Presets =
        [
            new("open", 0f, new float3(0f, 30f, 0f), new float3(0f, -0.25f, -1f), keepsTerrain: false),
            new("horizon", 0f, new float3(0f, 2f, 7f), new float3(0f, 0f, -1f), keepsTerrain: false),
            new("shoreline", -88f, new float3(-110f, -85.5f, -70f), new float3(-0.4994f, -0.04998f, 0.8649f), keepsTerrain: true),
            // Recalibrated for the rebuilt 8 km heightfield trace: -46 (the old short-trace
            // preset) put the sea above every island summit, so the whole preset flooded.
            new("island", -65f, new float3(0f, 20f, 7f), new float3(0f, -0.18f, -1f), keepsTerrain: true),
            // Hero framing of the Ms2SD1 reference: eye ~3 m above mean sea level, pitch -14
            // deg (the original's 17-28 deg downward gaze), 3/4 across the wind.
            new("seascape", 0f, new float3(0f, 3.0f, 6.5f), new float3(0f, -0.25f, -1f), keepsTerrain: false),
        ];

        /// <summary>
        /// Returns the requested scene name in lower case, or <c>"none"</c> when
        /// <c>--ocean-scene</c> is absent. Accepts <c>--ocean-scene value</c> and
        /// <c>--ocean-scene=value</c>. Throws <see cref="ArgumentException"/> when the
        /// flag has no value or names a scene outside <see cref="Names"/>.
        /// </summary>
        public static string ActiveName(string[] args)
        {
            if (args is null) return "none";

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                string? value = null;

                if (arg == Flag)
                {
                    if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        throw new ArgumentException($"{Flag} requires a value ({string.Join(", ", Names)}).");
                    value = args[i + 1];
                }
                else if (arg.StartsWith(Flag + "=", StringComparison.Ordinal))
                {
                    value = arg.Substring(Flag.Length + 1);
                }
                else
                {
                    continue;
                }

                if (string.IsNullOrEmpty(value))
                    throw new ArgumentException($"{Flag} requires a value ({string.Join(", ", Names)}).");

                string name = value.ToLowerInvariant();
                if (Array.IndexOf(Names, name) < 0)
                    throw new ArgumentException($"Unknown ocean scene '{value}'. Valid: {string.Join(", ", Names)}");

                return name;
            }

            return "none";
        }

        /// <summary>
        /// Applies the scene named by <c>--ocean-scene</c> to <paramref name="world"/>; does
        /// nothing when the flag is absent. Call right after <c>WorldManager.CreateDefaultWorld</c>
        /// and before the render pipeline binds.
        /// </summary>
        public static void Apply(World world, string[] args)
        {
            string name = ActiveName(args);
            if (name == "none") return;

            ScenePreset scene = Presets[Array.IndexOf(Names, name)];

            // Keep only what frames and lights the scene, plus the default terrain for
            // shoreline/island. Mirrors the TerrainTest.CreateTerrainScene removal pattern.
            List<uint> remove = [];
            foreach (uint id in new List<uint>(world.entities))
            {
                if (world.HasComponent<Camera>(id) ||
                    world.HasComponent<Environment>(id) ||
                    world.HasComponent<DirectionalLight>(id) ||
                    world.HasComponent<PostProcessing>(id) ||
                    (scene.KeepsTerrain && world.HasComponent<SDFTerrain>(id)))
                    continue;
                remove.Add(id);
            }
            foreach (uint id in remove) world.DestroyEntity(id);

            OceanSettings? ocean = FindOrCreateOceanSettings(world);
            if (ocean is not null) ocean.oceanLevel = scene.OceanLevel;

            // Explicit --pos/--look wins; only frame the scene when neither is present.
            if (!HasOption(args, "--pos") && !HasOption(args, "--look"))
            {
                foreach ((uint id, Transform transform) in world.QueryData<Transform>())
                {
                    if (!world.HasComponent<Camera>(id)) continue;

                    // Same pitch/yaw convention as RunShot's --look handling.
                    float3 direction = scene.LookDirection.Normalize();
                    float pitch = MathF.Asin(System.Math.Clamp(direction.y, -1f, 1f));
                    float yaw = MathF.Atan2(-direction.x, -direction.z);

                    transform.position = scene.Position;
                    transform.rotation = new float3(pitch, yaw, 0f).EulerToQuaternion().Normalize();
                    break;
                }
            }
        }

        private static OceanSettings? FindOrCreateOceanSettings(World world)
        {
            foreach ((uint id, OceanSettings candidate) in world.QueryData<OceanSettings>())
            {
                if (!world.IsEntityEnabled(id)) continue;
                return candidate;
            }

            uint environmentEntity = uint.MaxValue;
            foreach ((uint id, Environment _) in world.QueryData<Environment>())
            {
                if (!world.IsEntityEnabled(id)) continue;
                environmentEntity = id;
                break;
            }
            if (environmentEntity == uint.MaxValue) return null;

            // A CLI world can predate the ocean component; give the scene datum a home.
            OceanSettings ocean = new();
            world.AddComponent(environmentEntity, ocean);
            return ocean;
        }

        private static bool HasOption(string[] args, string flag)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == flag || args[i].StartsWith(flag + "=", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
    }
}
