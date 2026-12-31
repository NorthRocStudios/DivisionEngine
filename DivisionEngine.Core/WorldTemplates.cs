//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.Components.Lights;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.MathUtilities;
using DivisionEngine.Serialization;
using Environment = DivisionEngine.Components.Environment;

namespace DivisionEngine
{
    /// <summary>
    /// Starting content shared by the editor's project-less world and new world assets.
    /// </summary>
    public static class WorldTemplates
    {
        /// <summary>
        /// Adds the three entities every world needs to be renderable and editable: a
        /// camera, an environment and a sun. New worlds stop here; the project-less demo
        /// world adds showcase objects on top.
        /// </summary>
        /// <param name="world">World to add the starter entities to</param>
        public static void AddStarterScene(World world)
        {
            // (Player) Camera
            uint cameraEntity = world.CreateEntity("Camera");
            world.AddComponent(cameraEntity, new Transform
            {
                position = new float3(0, 2, 7),
            });
            world.AddComponent(cameraEntity, new Camera());
            world.AddComponent(cameraEntity, new PostProcessing());
            world.AddComponent(cameraEntity, new Player());

            // Environment
            uint environmentEntity = world.CreateEntity("Environment");
            world.AddComponent(environmentEntity, new Environment
            {
                // New worlds start on the physical atmosphere. Clouds are their own optional
                // component; the starter world attaches it with the master switch off.
                skyType = Environment.SkyType.Procedural,
            });
            world.AddComponent(environmentEntity, new CloudSettings { cloudsEnabled = false });
            world.AddComponent(environmentEntity, new OceanSettings());
            // Fire/smoke is its own opt-in subsystem, off by default; the component lives
            // on the Environment so the auto-inspector exposes its presets and settings.
            world.AddComponent(environmentEntity, new FluidSettings());

            // Sun
            uint sunEntity = world.CreateEntity("Sun");
            world.AddComponent(sunEntity, new Transform
            {
                // EulerToQuaternion takes radians - these are authored in degrees.
                rotation = new float3(
                    140f * MathUtilities.Math.Deg2Rad,
                    -70f * MathUtilities.Math.Deg2Rad,
                    0f).EulerToQuaternion(),
            });
            world.AddComponent(sunEntity, new DirectionalLight());
        }

    /// <summary>
    /// Gives a world loaded from an older file the opt-in fire/smoke settings card on its
    /// active Environment. New worlds already carry one; older saved worlds predate the
    /// component and would otherwise hide the feature behind the Add Component menu.
    /// Only call this for old-format worlds; current saves skip it so a component the user
    /// removed is not re-added. The added component is explicitly default-off.
    /// </summary>
    /// <param name="world">World whose Environment should offer the fire/smoke settings</param>
    /// <returns>True when a FluidSettings component was added</returns>
    public static bool EnsureFluidSettings(World world)
    {
        foreach ((uint _, FluidSettings _) in world.QueryData<FluidSettings>()) return false;
        foreach ((uint id, Environment _) in world.QueryData<Environment>())
        {
            if (!world.IsEntityEnabled(id)) continue;
            world.AddComponent(id, new FluidSettings { fluidEnabled = false });
            return true;
        }
        return false;
    }

    /// <summary>
    /// Gives a world loaded from an older file the opt-in Ocean settings card on its
    /// active Environment. New worlds already carry one; worlds saved before the ocean
    /// feature existed predate the component and would otherwise show neither the ocean
    /// controls nor the Ocean Fluid foldout. Only call this for old-format worlds; current
    /// saves skip it so a component the user removed is not re-added. The added component
    /// is explicitly default-off, even though a newly created OceanSettings defaults on.
    /// </summary>
    /// <param name="world">World whose Environment should offer the ocean settings</param>
    /// <returns>True when an OceanSettings component was added</returns>
    public static bool EnsureOceanSettings(World world)
    {
        foreach ((uint _, OceanSettings _) in world.QueryData<OceanSettings>()) return false;
        foreach ((uint id, Environment _) in world.QueryData<Environment>())
        {
            if (!world.IsEntityEnabled(id)) continue;
            world.AddComponent(id, new OceanSettings { oceanEnabled = false, oceanFluidEnabled = false });
            return true;
        }
        return false;
    }

        /// <summary>
        /// Builds the serialized starter scene for a new world asset.
        /// </summary>
        /// <param name="name">Name to store in the world data</param>
        public static WorldData CreateStarterSceneData(string name)
        {
            // The world is never made current or started; it only provides the objects to
            // serialize. Its systems are registered by the constructor and discarded with it.
            World world = new(name);
            AddStarterScene(world);
            return new WorldData(world);
        }
    }
}
