//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;
using System.Collections.Generic;
using System.Globalization;
using DivisionEngine.Components;
using DivisionEngine.Components.Lights;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Components.SDFs.Primitives;
using DivisionEngine.MathUtilities;
using DivisionEngine.Rendering.Atmosphere;
using DivisionEngine.Rendering.Fluid;
using Environment = DivisionEngine.Components.Environment;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// CLI-only staged showcase scenes for <c>--fluid-scene campfire|chimney|candle|explosion|steam</c>.
    /// Each scene builds a small SDF stage (ground, props, optional foreground rock),
    /// frames the camera, anchors the fluid domain at the origin and enables the matching
    /// preset. Explicit --pos/--look and --fluid* overrides still win. Works in shot, bench
    /// and gputimings so the same world is a clean off/on comparison.
    /// </summary>
    internal static class FluidScenes
    {
        public static readonly string[] Names = ["campfire", "chimney", "candle", "explosion", "steam"];

        private static string? GetValue(string[] args, string flag)
        {
            string prefix = flag + "=";
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Equals(flag, StringComparison.Ordinal))
                {
                    if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        throw new ArgumentException($"{flag} expects a scene name ({string.Join(", ", Names)}).");
                    return args[i + 1];
                }
                if (args[i].StartsWith(prefix, StringComparison.Ordinal))
                    return args[i].Substring(prefix.Length);
            }
            return null;
        }

        private static bool HasOption(string[] args, string flag) => Array.IndexOf(args, flag) >= 0;

        public static void Apply(World world, string[] args)
        {
            string? raw = GetValue(args, "--fluid-scene");
            if (raw == null) return;
            string name = raw.Trim().ToLowerInvariant();
            if (name == "steamvent") name = "steam";
            if (Array.IndexOf(Names, name) < 0)
                throw new ArgumentException($"Unknown fluid scene '{raw}'. Valid: {string.Join(", ", Names)}");

            FluidSettings.FluidPreset preset = name switch
            {
                "campfire" => FluidSettings.FluidPreset.Campfire,
                "chimney" => FluidSettings.FluidPreset.Chimney,
                "candle" => FluidSettings.FluidPreset.Candle,
                "explosion" => FluidSettings.FluidPreset.Explosion,
                _ => FluidSettings.FluidPreset.SteamVent,
            };

            // Remove the project-less demo primitive(s) so the staged ground is the only stage;
            // keep terrain, lights, camera, environment and post components.
            List<uint> remove = [];
            foreach (uint id in new List<uint>(world.entities))
            {
                if (world.HasComponent<SDFMaterial>(id) && !world.HasComponent<SDFTerrain>(id))
                    remove.Add(id);
            }
            foreach (uint id in remove) world.DestroyEntity(id);

            AddBox(world, "Fluid Ground", new float3(0f, -0.2f, 0f), new float3(60f, 0.4f, 60f),
                new float4(0.25f, 0.24f, 0.145f, 1f), 0.92f);
            AddSphereScaled(world, "Grass Mound West", new float3(-12f, -2.5f, -13f), new float3(9.0f, 3.2f, 7.0f),
                new float4(0.105f, 0.16f, 0.07f, 1f), 0.94f);
            AddSphereScaled(world, "Grass Mound East", new float3(12f, -2.7f, -15f), new float3(9.5f, 3.4f, 7.5f),
                new float4(0.095f, 0.15f, 0.065f, 1f), 0.94f);
            AddSphereScaled(world, "Grass Mound North", new float3(0f, -3.0f, -22f), new float3(14f, 3.9f, 8.0f),
                new float4(0.085f, 0.135f, 0.06f, 1f), 0.95f);
            float3 cameraPosition;
            float3 lookTarget;
            switch (name)
            {
                case "campfire":
                    BuildCampfire(world);
                    cameraPosition = new float3(1.7f, 1.05f, 3.85f);
                    lookTarget = new float3(0f, 1.2f, 0f);
                    break;
                case "chimney":
                    BuildChimney(world);
                    cameraPosition = new float3(5.4f, 3.4f, 8.4f);
                    lookTarget = new float3(0.4f, 5.0f, 0f);
                    break;
                case "candle":
                    BuildCandle(world);
                    cameraPosition = new float3(0.72f, 0.66f, 2.05f);
                    lookTarget = new float3(0f, 0.52f, 0f);
                    break;
                case "explosion":
                    BuildExplosion(world);
                    cameraPosition = new float3(4.4f, 2.4f, 7.2f);
                    lookTarget = new float3(0f, 2.0f, 0f);
                    break;
                default:
                    BuildSteamVent(world);
                    cameraPosition = new float3(4.0f, 2.8f, 6.6f);
                    lookTarget = new float3(0.3f, 3.0f, 0f);
                    break;
            }

            if (!HasOption(args, "--pos") && !HasOption(args, "--look"))
                FrameCamera(world, cameraPosition, lookTarget);

            // A staged showcase defaults to clear midday with clouds (blue-hour for the night
            // candle). Explicit --sky/--sky-preset/--clouds switches still apply afterwards.
            if (!HasOption(args, "--sky-preset") && !HasOption(args, "--sky") && !HasOption(args, "--clouds") &&
                !HasOption(args, "--no-clouds"))
            {
                SkyPresets.Apply(world, name == "candle" ? "blue-hour" : "clear-midday");
                // The night candle scene reads better without a cloud deck: the dusk sky
                // gradient gives the small flame and its smoke some clean contrast.
                if (name == "candle")
                {
                    foreach ((uint _, CloudSettings clouds) in world.QueryData<CloudSettings>())
                        clouds.cloudsEnabled = false;
                }
            }

            // A manual warm point light stands in for the fire's scene illumination in these
            // staged scenes. It is ordinary authoring, not an automatic fluid-to-world light.
            // Only the burning scenes carry a warm key light; the chimney and steam vent are
            // smoke-only and stay under the scene sky.
            if (name is "campfire" or "candle" or "explosion")
            {
                AddPointLight(world, "Staged Fire Light", new float3(0f, name == "candle" ? 0.85f : 1.0f, 0.15f),
                    new float4(1f, 0.64f, 0.36f, 1f), name == "candle" ? 0.35f : 2.6f, name == "candle" ? 2.2f : 5f);
                if (name == "candle")
                {
                    // Cool moonlit fill so the wax, holder and tabletop read against the dusk sky.
                    AddPointLight(world, "Staged Moon Fill", new float3(1.4f, 1.9f, 1.4f),
                        new float4(0.42f, 0.55f, 0.95f, 1f), 5.5f, 4.5f);
                }
            }

            FluidSettings? settings = null;
            foreach ((uint id, FluidSettings candidate) in world.QueryData<FluidSettings>())
            {
                if (!world.IsEntityEnabled(id)) continue;
                settings = candidate;
                break;
            }
            if (settings == null)
            {
                foreach ((uint id, Environment _) in world.QueryData<Environment>())
                {
                    if (!world.IsEntityEnabled(id)) continue;
                    settings = new FluidSettings();
                    world.AddComponent(id, settings);
                    break;
                }
            }
            if (settings == null) return;
            settings.fluidPreset = preset;
            FluidPresets.Apply(settings, preset);
            settings.fluidEnabled = true;
            settings.fluidAnchor = new float3(0f, 0f, 0f);
            settings.fluidDomainSizeM = FluidPresets.DefaultDomainSize(preset);
            settings.fluidSimResolution = 0;
            settings.fluidPaused = false;
            settings.fluidDebugView = FluidSettings.FluidDebugView.None;
            settings.fluidResetToken = 1;
        }

        private static void BuildCampfire(World world)
        {
            float4 stone = new(0.32f, 0.31f, 0.29f, 1f);
            float4 log = new(0.115f, 0.075f, 0.045f, 1f);
            for (int i = 0; i < 5; i++)
            {
                float angle = i * (MathF.Tau / 5f) + 0.35f;
                AddSphere(world, $"FireStone{i}", new float3(MathF.Cos(angle) * 0.62f, 0.14f, MathF.Sin(angle) * 0.62f),
                    0.17f + (i % 2) * 0.035f, stone, 0.9f);
            }
            AddSphereScaled(world, "Fire Pit Ash", new float3(0f, 0.012f, 0f), new float3(1.18f, 0.025f, 1.18f),
                new float4(0.075f, 0.068f, 0.06f, 1f), 0.96f);
            AddRoundedBoxRotated(world, "FireLog A", new float3(0f, 0.1f, 0f), new float3(0.13f, 0.13f, 0.86f), 0.5f, log, 0.92f);
            AddRoundedBoxRotated(world, "FireLog B", new float3(0f, 0.12f, 0f), new float3(0.13f, 0.13f, 0.86f), -0.65f, log, 0.92f);
            AddRoundedBoxRotated(world, "FireLog C", new float3(0f, 0.08f, 0.05f), new float3(0.11f, 0.11f, 0.7f), 1.25f, log, 0.92f);
            AddPine(world, "Pine West", new float3(-8.2f, 0f, -11.2f), 4.8f);
            AddPine(world, "Pine East", new float3(8.6f, 0f, -12.6f), 5.2f);
            AddPine(world, "Pine Far West", new float3(-12.5f, 0f, -16.5f), 5.8f);
            AddPine(world, "Pine Far East", new float3(13.0f, 0f, -18.5f), 6.2f);
            AddSphereScaled(world, "Seat Rock Left", new float3(-1.85f, 0.12f, 0.95f), new float3(0.72f, 0.36f, 0.6f),
                new float4(0.34f, 0.34f, 0.33f, 1f), 0.9f);
            AddSphereScaled(world, "Seat Rock Right", new float3(2.2f, 0.1f, 0.1f), new float3(0.6f, 0.3f, 0.55f),
                new float4(0.31f, 0.31f, 0.3f, 1f), 0.9f);
            AddSphereScaled(world, "Mossy Stone Left", new float3(-2.1f, 0.1f, 1.6f), new float3(0.55f, 0.35f, 0.5f),
                new float4(0.2f, 0.22f, 0.16f, 1f), 0.93f);
            AddSphereScaled(world, "Backdrop Stone A", new float3(-3.1f, 0.28f, -2.5f), new float3(1.0f, 0.62f, 0.9f),
                new float4(0.31f, 0.31f, 0.31f, 1f), 0.88f);
            AddSphereScaled(world, "Backdrop Stone B", new float3(3.5f, 0.22f, -3.2f), new float3(1.2f, 0.55f, 0.95f),
                new float4(0.28f, 0.27f, 0.26f, 1f), 0.9f);
            AddSphereScaled(world, "Backdrop Stone C", new float3(-5.3f, 0.2f, -5.2f), new float3(1.5f, 0.7f, 1.2f),
                new float4(0.26f, 0.26f, 0.25f, 1f), 0.92f);
            // Foreground boulder: it sits in front of the fire base, so smoke is depth-tested
            // against SDF geometry on both sides of the volume.
            AddSphereScaled(world, "Foreground Boulder", new float3(1.42f, 0.18f, 1.45f), new float3(0.44f, 0.32f, 0.38f),
                new float4(0.38f, 0.39f, 0.41f, 1f), 0.82f);
            AddSphere(world, "Back Boulder", new float3(-1.45f, 0.2f, -0.95f), 0.34f,
                new float4(0.34f, 0.33f, 0.31f, 1f), 0.88f);
            AddSphere(world, "Pebble 1", new float3(0.9f, 0.08f, 0.55f), 0.12f, stone, 0.9f);
            AddSphere(world, "Pebble 2", new float3(-0.78f, 0.07f, 0.95f), 0.11f, stone, 0.9f);
            AddSphere(world, "Pebble 3", new float3(1.35f, 0.06f, -0.7f), 0.1f, stone, 0.9f);
            AddSphere(world, "Pebble 4", new float3(-1.3f, 0.08f, 0.35f), 0.13f, stone, 0.9f);
            AddSphere(world, "Pebble 5", new float3(0.45f, 0.07f, 2.2f), 0.11f, stone, 0.9f);
            AddSphere(world, "Pebble 6", new float3(-1.05f, 0.07f, 1.9f), 0.12f, stone, 0.9f);
            AddSphere(world, "Pebble 7", new float3(2.15f, 0.08f, 0.15f), 0.14f, stone, 0.9f);
            AddSphere(world, "Pebble 8", new float3(-1.9f, 0.07f, -1.25f), 0.11f, stone, 0.9f);
        }

        private static void BuildChimney(World world)
        {
            float4 brick = new(0.32f, 0.19f, 0.14f, 1f);
            float4 cap = new(0.18f, 0.17f, 0.16f, 1f);
            AddBox(world, "Chimney Column", new float3(0f, 2.1f, 0f), new float3(1.35f, 4.2f, 1.35f), brick, 0.86f);
            AddBox(world, "Chimney Cap", new float3(0f, 4.28f, 0f), new float3(1.75f, 0.22f, 1.75f), cap, 0.8f);
            AddBox(world, "Chimney Plinth", new float3(0f, 0.22f, 0f), new float3(1.9f, 0.44f, 1.9f), cap, 0.86f);
            AddSphere(world, "Chimney Rock", new float3(-1.25f, 0.38f, 1.25f), 0.46f,
                new float4(0.21f, 0.21f, 0.22f, 1f), 0.9f);
        }

        private static void BuildCandle(World world)
        {
            AddBox(world, "Candle Table", new float3(0f, -0.11f, 0f), new float3(2.6f, 0.22f, 2.6f),
                new float4(0.19f, 0.13f, 0.08f, 1f), 0.78f);
            AddCylinder(world, "Candle Holder", new float3(0f, 0.06f, 0f), 0.12f, 0.25f,
                new float4(0.42f, 0.32f, 0.14f, 1f), 0.4f);
            AddCylinder(world, "Candle Wax", new float3(0f, 0.36f, 0f), 0.56f, 0.11f,
                new float4(0.64f, 0.55f, 0.40f, 1f), 0.55f);
            AddBox(world, "Candle Wick", new float3(0f, 0.67f, 0f), new float3(0.025f, 0.07f, 0.025f),
                new float4(0.035f, 0.03f, 0.025f, 1f), 0.95f);
            AddSphere(world, "Candle Pebble", new float3(0.62f, 0.08f, 0.8f), 0.18f,
                new float4(0.25f, 0.23f, 0.21f, 1f), 0.9f);
        }

        private static void BuildExplosion(World world)
        {
            float4 rock = new(0.2f, 0.19f, 0.18f, 1f);
            for (int i = 0; i < 7; i++)
            {
                float angle = i * (MathF.Tau / 7f) + 0.2f;
                float radius = 1.8f + (i % 3) * 0.35f;
                AddSphere(world, $"BlastStone{i}", new float3(MathF.Cos(angle) * radius, 0.16f, MathF.Sin(angle) * radius),
                    0.2f + (i % 3) * 0.06f, rock, 0.9f);
            }
            AddSphere(world, "Blast Boulder", new float3(2.4f, 0.38f, 2.6f), 0.55f,
                new float4(0.23f, 0.21f, 0.2f, 1f), 0.88f);
        }

        private static void BuildSteamVent(World world)
        {
            AddCylinder(world, "Vent Pipe", new float3(0f, 0.36f, 0f), 0.72f, 0.3f,
                new float4(0.28f, 0.31f, 0.34f, 1f), 0.42f);
            AddCylinder(world, "Vent Flange", new float3(0f, 0.06f, 0f), 0.12f, 0.44f,
                new float4(0.22f, 0.24f, 0.26f, 1f), 0.5f);
            AddSphere(world, "Vent Rock A", new float3(0.95f, 0.25f, 1.4f), 0.42f,
                new float4(0.2f, 0.2f, 0.21f, 1f), 0.9f);
            AddSphere(world, "Vent Rock B", new float3(-1.2f, 0.2f, -0.8f), 0.34f,
                new float4(0.22f, 0.21f, 0.2f, 1f), 0.9f);
        }

        private static SDFMaterial Material(float4 color, float roughness) => new()
        {
            albedoColor = color,
            metallic = 0f,
            roughness = roughness,
            specular = 0.35f,
            ior = 1f,
            ambientOcclusion = 0.65f,
            ambientRange = 1.6f,
        };

        private static uint AddBox(World world, string name, float3 position, float3 size, float4 color, float roughness)
        {
            uint entity = world.CreateEntity(name);
            world.AddComponent(entity, new Transform { position = position });
            world.AddComponent(entity, new SDFBox { size = size });
            world.AddComponent(entity, Material(color, roughness));
            world.AddComponent(entity, new Shadows { maxDistance = 80f, penumbraDistance = 12f });
            return entity;
        }

        private static uint AddBoxRotated(World world, string name, float3 position, float3 size, float yawRadians,
            float4 color, float roughness)
        {
            uint entity = world.CreateEntity(name);
            world.AddComponent(entity, new Transform
            {
                position = position,
                rotation = new float3(0f, yawRadians, 0f).EulerToQuaternion().Normalize(),
            });
            world.AddComponent(entity, new SDFBox { size = size });
            world.AddComponent(entity, Material(color, roughness));
            world.AddComponent(entity, new Shadows { maxDistance = 80f, penumbraDistance = 12f });
            return entity;
        }

        private static uint AddRoundedBoxRotated(World world, string name, float3 position, float3 size, float yawRadians,
            float4 color, float roughness)
        {
            uint entity = world.CreateEntity(name);
            world.AddComponent(entity, new Transform
            {
                position = position,
                rotation = new float3(0f, yawRadians, 0f).EulerToQuaternion().Normalize(),
            });
            world.AddComponent(entity, new SDFRoundedBox { size = size, bevel = 0.035f });
            world.AddComponent(entity, Material(color, roughness));
            world.AddComponent(entity, new Shadows { maxDistance = 80f, penumbraDistance = 12f });
            return entity;
        }

        private static uint AddSphere(World world, string name, float3 position, float radius, float4 color, float roughness)
        {
            uint entity = world.CreateEntity(name);
            world.AddComponent(entity, new Transform { position = position });
            world.AddComponent(entity, new SDFSphere { radius = radius });
            world.AddComponent(entity, Material(color, roughness));
            world.AddComponent(entity, new Shadows { maxDistance = 80f, penumbraDistance = 12f });
            return entity;
        }

        private static uint AddSphereScaled(World world, string name, float3 position, float3 scale, float4 color, float roughness)
        {
            uint entity = world.CreateEntity(name);
            world.AddComponent(entity, new Transform { position = position, scaling = scale });
            world.AddComponent(entity, new SDFSphere { radius = 1f });
            world.AddComponent(entity, Material(color, roughness));
            world.AddComponent(entity, new Shadows { maxDistance = 120f, penumbraDistance = 20f });
            return entity;
        }

        private static void AddPine(World world, string name, float3 basePosition, float height)
        {
            float4 trunk = new(0.13f, 0.085f, 0.05f, 1f);
            float4 needles = new(0.055f, 0.115f, 0.045f, 1f);
            float trunkHeight = height * 0.55f;
            AddCylinder(world, name + " Trunk", new float3(basePosition.x, basePosition.y + trunkHeight * 0.5f, basePosition.z),
                trunkHeight, 0.12f + height * 0.018f, trunk, 0.92f);
            AddSphereScaled(world, name + " Crown A", new float3(basePosition.x, basePosition.y + height * 0.62f, basePosition.z),
                new float3(height * 0.34f, height * 0.22f, height * 0.34f), needles, 0.94f);
            AddSphereScaled(world, name + " Crown B", new float3(basePosition.x + height * 0.04f, basePosition.y + height * 0.8f, basePosition.z - height * 0.02f),
                new float3(height * 0.27f, height * 0.2f, height * 0.27f), needles, 0.94f);
            AddSphereScaled(world, name + " Crown C", new float3(basePosition.x - height * 0.02f, basePosition.y + height * 0.96f, basePosition.z),
                new float3(height * 0.17f, height * 0.17f, height * 0.17f), needles, 0.94f);
        }

        private static uint AddPointLight(World world, string name, float3 position, float4 color, float intensity, float radius)
        {
            uint entity = world.CreateEntity(name);
            world.AddComponent(entity, new Transform { position = position });
            world.AddComponent(entity, new PointLight { color = color, intensity = intensity, radius = radius });
            return entity;
        }

        private static uint AddCylinder(World world, string name, float3 position, float height, float radius,
            float4 color, float roughness)
        {
            uint entity = world.CreateEntity(name);
            world.AddComponent(entity, new Transform { position = position });
            world.AddComponent(entity, new SDFCylinder { height = height, radius = radius });
            world.AddComponent(entity, Material(color, roughness));
            world.AddComponent(entity, new Shadows { maxDistance = 80f, penumbraDistance = 12f });
            return entity;
        }

        private static void FrameCamera(World world, float3 position, float3 lookTarget)
        {
            float3 direction = new float3(lookTarget.x - position.x, lookTarget.y - position.y, lookTarget.z - position.z);
            float3 d = direction.Normalize();
            float pitch = MathF.Asin(System.Math.Clamp(d.y, -1f, 1f));
            float yaw = MathF.Atan2(-d.x, -d.z);
            foreach ((uint id, Transform transform) in world.QueryData<Transform>())
            {
                if (!world.HasComponent<Camera>(id)) continue;
                transform.position = position;
                transform.rotation = new float3(pitch, yaw, 0f).EulerToQuaternion().Normalize();
                break;
            }
        }
    }
}
