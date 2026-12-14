//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.Projects;
using DivisionEngine.Rendering;

namespace DivisionEngine.Systems
{
    /// <summary>
    /// Renders screen-space icons for entities with specific components.
    /// </summary>
    public class IconRendererSystem : SystemBase
    {
        public override SystemScope Scope => SystemScope.App;

        public static bool Enabled { get; set; } = true;

        public override void Awake()
        {
            // World start: subscribe for this world's lifetime (removed again in Unload).
            ProjectManager.ProjectLoaded += ProjectManager_ProjectLoaded;
        }

        public override void Unload()
        {
            ProjectManager.ProjectLoaded -= ProjectManager_ProjectLoaded;
        }

        private void ProjectManager_ProjectLoaded()
        {
            RenderPipeline.Instance?.ClearIcons();
        }

        public override void EditorUpdate()
        {
            RenderPipeline? pipeline = RenderPipeline.Instance;
            pipeline?.BeginIconFrame();

            if (!Enabled || pipeline == null || EngineCore.IsInPlayMode || WorldManager.CurrentWorld == null)
            {
                pipeline?.ClearIcons();
                return;
            }

            // Icons are editor overlays for every enabled world, not just the active one:
            // background worlds still render and can be edited.
            List<World> worlds = [];
            WorldManager.CollectWorlds(worlds);

            foreach (World world in worlds)
            {
                foreach (uint entityId in world.Query<Transform>())
                {
                    // Icons are editor overlays for things in the scene, so a switched-off
                    // entity loses its icon with everything else.
                    if (!world.IsEntityEnabled(entityId)) continue;

                    Transform? transform = world.GetComponent<Transform>(entityId);
                    if (transform == null) continue;

                    IconType icon = IconDefinitions.GetIconForEntity(entityId, world);
                    if (icon == IconType.None) continue;

                    float3 direction = float3.zero;

                    // Get direction for directional lights
                    if (world.HasComponent<Components.Lights.DirectionalLight>(entityId))
                        direction = transform.Forward;

                    pipeline.ShowIcon(transform.position, icon, direction, entityId, world);
                }
            }
        }
    }

    /// <summary>
    /// Represents the available editor icon types that can be rendered.
    /// </summary>
    public enum IconType : uint
    {
        None = 0,
        Camera = 100,
        DirectionalLight = 101,
        PointLight = 102,
        SpotLight = 103,
        Environment = 104,
        AreaLight = 105,
    }

    public static class IconDefinitions
    {
        public static IconType GetIconForEntity(uint entityId, World world)
        {
            if (entityId != EditorCamera.EditorCameraId && world.HasComponent<Camera>(entityId)) return IconType.Camera;
            if (world.HasComponent<Components.Lights.DirectionalLight>(entityId)) return IconType.DirectionalLight;
            if (world.HasComponent<Components.Lights.PointLight>(entityId)) return IconType.PointLight;
            if (world.HasComponent<Components.Lights.AreaLight>(entityId)) return IconType.AreaLight;
            if (world.HasComponent<Components.Environment>(entityId)) return IconType.Environment;
            return IconType.None;
        }
    }
}
