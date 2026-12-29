//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// `--ocean-fluid-scene` CLI scene presets.
//
using System;
using System.Collections.Generic;
using DivisionEngine.Components;
using DivisionEngine.Components.Lights;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Components.SDFs.Primitives;
using DivisionEngine.MathUtilities;
using DivisionEngine.Rendering.Atmosphere;
using DivisionEngine.Rendering.Ocean;
using Environment = DivisionEngine.Components.Environment;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// CLI-only Ocean Fluid hero scenes for <c>--ocean-fluid-scene wake</c>. The wake scene
    /// strips the project-less demo stage down to an open ocean (camera, environment, sun,
    /// post), builds a small procedural SDF boat (ellipsoid hull + rounded-box cabin, both
    /// <see cref="OceanFluidTarget"/> auto-sail targets), enables the ocean and Ocean Fluid
    /// on the environment's <see cref="OceanSettings"/> and frames the boat's 10 s +X run.
    /// Explicit <c>--pos/--look</c>, sky/cloud and <c>--ocean*/--ocean-fluid*</c> flags still
    /// win because the CLI applies them after the scene. With <c>--ocean-scene</c> or
    /// <c>--fluid-scene</c> combined, this scene runs last and owns the stage and camera.
    /// </summary>
    public static class OceanFluidScenes
    {
        /// <summary>Scene names accepted by <c>--ocean-fluid-scene</c>, in table order.</summary>
        public static readonly string[] Names = ["wake"];

        private const string Flag = "--ocean-fluid-scene";

        /// <summary>Entity name of the wake hull; it is the Ocean Fluid cage anchor and collider.</summary>
        public const string HullName = "Ocean Fluid Hull";

        /// <summary>Entity name of the wake cabin; it only follows the hull's auto-sail motion.</summary>
        public const string CabinName = "Ocean Fluid Cabin";

        /// <summary>World-space start of the hull transform. Auto-sail carries it +X from here. The low transform (with the +0.15 collider offset) gives ~0.75 m draft so the hull pushes real FLIP water instead of skimming the SDF surface layer.</summary>
        public static readonly float3 WakeHullStart = new float3(-6f, -0.35f, -1f);

        /// <summary>Auto-sail speed in metres per second (about 10 s to cross x = -6 .. +16); fast enough for a readable bow wave and wake.</summary>
        public const float WakeHullSpeed = 2.2f;

        /// <summary>Auto-sail travel direction; local +X is the hull's long axis.</summary>
        public static readonly float3 WakeHullDirection = new float3(1f, 0f, 0f);

        /// <summary>Hull ellipsoid half extents, shared by the SDF shape and the analytic collider.</summary>
        public static readonly float3 WakeHullRadii = new float3(2.3f, 0.55f, 0.85f);

        /// <summary>Cabin half extents (SDFRoundedBox size is half extents) and centre offset from the hull (x, y, z). 1.7 x 0.8 x 1.0 m full extents, sitting on the hull top at y = 0.70 m.</summary>
        public static readonly float3 WakeCabinSize = new float3(0.85f, 0.4f, 0.5f);
        public static readonly float3 WakeCabinOffset = new float3(-0.5f, 0.95f, 0f);

        /// <summary>
        /// Static hero camera. From (5, 3.5, 11.5) looking at (5, 0.35, -3) the default 75 degree
        /// vertical FOV gives a 107 degree horizontal field at 16:9. The boat runs from
        /// x = -6 to x = +16 at 2.2 m/s; at the boat plane (~12.5 m from the eye) the visible
        /// half-width is about 16.8 m, so the whole run and its trailing wake stay in shot.
        /// <c>--pos/--look</c> override the framing.
        /// </summary>
        public static readonly float3 WakeCameraPosition = new float3(5f, 3.5f, 11.5f);
        public static readonly float3 WakeCameraLook = new float3(5f, 0.35f, -3f);

        // Hull: pale off-white/teal so the boat reads against the dark water. Cabin: deep navy
        // so the silhouette and the waterline stay legible under the clear-midday sun.
        private static readonly float4 HullColor = new float4(0.78f, 0.86f, 0.82f, 1f);
        private static readonly float4 CabinColor = new float4(0.065f, 0.095f, 0.15f, 1f);

        /// <summary>
        /// Returns the requested scene name in lower case, or <c>"none"</c> when
        /// <c>--ocean-fluid-scene</c> is absent. Accepts <c>--ocean-fluid-scene value</c> and
        /// <c>--ocean-fluid-scene=value</c>. Throws <see cref="ArgumentException"/> when the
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

                return ParseName(value);
            }

            return "none";
        }

        /// <summary>
        /// Validates one scene token and returns its canonical lowercase name. Shared with
        /// <see cref="OceanFluidCli"/> so the echo and the scene agree on valid values.
        /// </summary>
        public static string ParseName(string? value)
        {
            if (string.IsNullOrEmpty(value))
                throw new ArgumentException($"{Flag} requires a value ({string.Join(", ", Names)}).");

            string name = value.ToLowerInvariant();
            if (Array.IndexOf(Names, name) < 0)
                throw new ArgumentException($"Unknown ocean fluid scene '{value}'. Valid: {string.Join(", ", Names)}");

            return name;
        }

        /// <summary>
        /// Applies the scene named by <c>--ocean-fluid-scene</c> to <paramref name="world"/>;
        /// does nothing when the flag is absent. Call after <c>OceanScenes.Apply</c> and
        /// <c>FluidScenes.Apply</c> (so this scene owns the stage and camera) and before the
        /// pipeline binds, in shot, bench and gputimings.
        /// </summary>
        public static void Apply(World world, string[] args)
        {
            string name = ActiveName(args);
            if (name == "none") return;

            BuildWake(world, args);
        }

        private static void BuildWake(World world, string[] args)
        {
            // Open-water stage: keep only what frames and lights the scene. Mirrors the
            // OceanScenes "seascape" removal pattern, which drops the demo primitives, the
            // terrain and any previously staged gas/smoke props.
            List<uint> remove = [];
            foreach (uint id in new List<uint>(world.entities))
            {
                if (world.HasComponent<Camera>(id) ||
                    world.HasComponent<Environment>(id) ||
                    world.HasComponent<DirectionalLight>(id) ||
                    world.HasComponent<PostProcessing>(id))
                    continue;
                remove.Add(id);
            }
            foreach (uint id in remove) world.DestroyEntity(id);

            OceanSettings? ocean = FindOrCreateOceanSettings(world);
            if (ocean is not null)
            {
                // The Seascape ocean pass is required for Ocean Fluid to allocate or dispatch
                // anything; the wake scene is an open-ocean look at the sea datum. Wave, foam
                // and reflection defaults are left alone: the ocean defaults plus explicit
                // --ocean* flags own the look.
                ocean.oceanEnabled = true;
                ocean.oceanLevel = 0f;
                ocean.oceanFluidEnabled = true;
                ocean.oceanFluidQuality = OceanFluidQuality.Medium;
                ocean.oceanFluidCoupling = true;
                ocean.oceanFluidFoam = true;
                ocean.oceanFluidDebug = OceanFluidDebugView.None;
                ocean.oceanFluidPaused = false;
                ocean.oceanFluidSeed = 1;
                // A calmer sea state lets the local FLIP wake/splash read against the
                // Seascape swell; explicit --ocean-wave-* flags still override these.
                ocean.oceanWaveHeight = 0.75f;
                ocean.oceanWaveScale = 0.75f;
                // Deterministic first-frame clear/restart, mirroring FluidScenes. Explicit
                // --ocean-fluid-reset still bumps this token after the scene has run.
                ocean.oceanFluidResetToken = 1;
            }

            // Hero boat. The hull is the single cage anchor/collider; the cabin only follows
            // the same auto-sail motion, so the two stay rigidly together as the boat sails +X.
            float3 hullPosition = WakeHullStart;
            AddHull(world, hullPosition);
            AddCabin(world, new float3(
                hullPosition.x + WakeCabinOffset.x,
                WakeHullStart.y + WakeCabinOffset.y,
                hullPosition.z + WakeCabinOffset.z));

            // Explicit --pos/--look wins; only frame the scene when neither is present.
            if (!HasOption(args, "--pos") && !HasOption(args, "--look"))
                FrameCamera(world, WakeCameraPosition, WakeCameraLook);

            // Clear-midday lighting sets the procedural sky, exposure and sun direction. The
            // wake scene defaults to the cloud deck off (like the ocean baseline captures):
            // a clean blue sky lets the white wake read and keeps repeated fixed-frame
            // captures deterministic. Explicit sky/cloud switches still win; --clouds on
            // keeps the preset's light deck.
            if (!HasOption(args, "--sky-preset") && !HasOption(args, "--sky"))
            {
                SkyPresets.Apply(world, "clear-midday");
                if (!HasOption(args, "--clouds") && !HasOption(args, "--no-clouds"))
                {
                    foreach ((uint _, CloudSettings clouds) in world.QueryData<CloudSettings>())
                        clouds.cloudsEnabled = false;
                }
            }
        }

        private static uint AddHull(World world, float3 position)
        {
            uint entity = world.CreateEntity(HullName);
            world.AddComponent(entity, new Transform { position = position });
            world.AddComponent(entity, new SDFEllipsoid { radii = WakeHullRadii });
            world.AddComponent(entity, Material(HullColor, 0.38f));
            world.AddComponent(entity, new Shadows { maxDistance = 120f, penumbraDistance = 20f });
            world.AddComponent(entity, new OceanFluidTarget
            {
                autoSail = true,
                autoSailSpeed = WakeHullSpeed,
                autoSailDirection = WakeHullDirection,
                cageAnchor = true,
                colliderRadii = WakeHullRadii,
                colliderOffset = new float3(0f, 0.15f, 0f),
            });
            return entity;
        }

        private static uint AddCabin(World world, float3 position)
        {
            uint entity = world.CreateEntity(CabinName);
            world.AddComponent(entity, new Transform { position = position });
            world.AddComponent(entity, new SDFRoundedBox { size = WakeCabinSize, bevel = 0.12f });
            world.AddComponent(entity, Material(CabinColor, 0.5f));
            world.AddComponent(entity, new Shadows { maxDistance = 120f, penumbraDistance = 20f });
            world.AddComponent(entity, new OceanFluidTarget
            {
                // Follow-only target: same auto-sail speed/direction as the hull, but not the
                // cage anchor and with no collider so the hull alone drives the FLIP cage.
                autoSail = true,
                autoSailSpeed = WakeHullSpeed,
                autoSailDirection = WakeHullDirection,
                cageAnchor = false,
                colliderRadii = new float3(0f, 0f, 0f),
                colliderOffset = new float3(0f, 0f, 0f),
            });
            return entity;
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
