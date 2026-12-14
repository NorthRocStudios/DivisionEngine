//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;
using System.Collections.Generic;
using DivisionEngine.Projects.Scripting;

namespace DivisionEngine.Editor.Systems
{
    /// <summary>
    /// Allows the properties window to dynamically update component fields in the editor if entities are modified in the world.
    /// </summary>
    /// <remarks>
    /// Entity IDs are world-local, so the tracked selection is a (world, entity) pair: a
    /// refresh for world A's entity 5 must not rebuild the inspector of world B's entity 5.
    /// </remarks>
    public class PropertiesRefreshSystem : SystemBase
    {
        public override SystemScope Scope => SystemScope.App;

        public override int Priority => -100;

        private static uint lastSelectedEntity = uint.MaxValue;
        private static World? lastSelectedWorld;
        private static readonly HashSet<Type> componentsToRefresh = [];
        private static int framesSinceLastRefresh = 0;
        private static bool needsRefresh = false;

        public override void EditorUpdate()
        {
            if (lastSelectedEntity == uint.MaxValue || lastSelectedWorld == null) return;
            if (!needsRefresh && componentsToRefresh.Count == 0) return;

            // During a project transition the tracked world is no longer loaded: windows are
            // rebuilt by LoadWorldData once the new world exists, so skip this tick instead of
            // letting them rebuild cards from a world the editor is tearing down.
            if (!ReferenceEquals(lastSelectedWorld, WorldManager.CurrentWorld) &&
                !WorldManager.IsWorldLoaded(lastSelectedWorld))
            {
                componentsToRefresh.Clear();
                needsRefresh = false;
                return;
            }

            framesSinceLastRefresh++;
            if (framesSinceLastRefresh >= 2)
            {
                framesSinceLastRefresh = 0;
                needsRefresh = false;

                HashSet<Type> refreshesToProcess = [.. componentsToRefresh];
                componentsToRefresh.Clear();

                // Windows resolve their own displayed (world, entity) pair, so a refresh is a
                // no-op in a window that does not show the changed entity.
                foreach (Type compType in refreshesToProcess)
                    foreach (PropertiesWindow? window in PropertiesWindow.GetCurrentWindows())
                        window?.RefreshComponent(compType);
            }
        }

        /// <summary>
        /// Tracks the entity whose inspector is open, together with the world that owns it.
        /// </summary>
        /// <param name="world">World that owns the entity; falls back to the active world.</param>
        /// <param name="entityId">Selected entity.</param>
        public static void OnEntitySelected(World? world, uint entityId)
        {
            World? targetWorld = world ?? WorldManager.CurrentWorld;
            if (targetWorld == null || !targetWorld.EntityExists(entityId))
            {
                ClearSelection();
                return;
            }

            lastSelectedEntity = entityId;
            lastSelectedWorld = targetWorld;
            componentsToRefresh.Clear();
            needsRefresh = false;
            framesSinceLastRefresh = 0;
        }

        /// <summary>
        /// Compatibility overload that resolves the owning world from the current selection.
        /// </summary>
        /// <param name="entityId">Selected entity.</param>
        public static void OnEntitySelected(uint entityId)
            => OnEntitySelected(Selection.EntityWorld ?? WorldManager.CurrentWorld, entityId);

        /// <summary>
        /// Call this to update the properties window for a specific component type.
        /// </summary>
        /// <param name="world">World that owns the entity, or null when the caller cannot provide it.</param>
        /// <param name="entityId">Entity to update properties for</param>
        /// <param name="componentTypeName">Component type to update properties for</param>
        public static void OnFieldChanged(World? world, uint entityId, string? componentTypeName)
        {
            if (string.IsNullOrEmpty(componentTypeName)) return;

            Type? compType = ScriptAssemblyScope.ResolveType(componentTypeName);
            if (compType == null) return;
            OnFieldChanged(world, entityId, compType);
        }

        /// <summary>
        /// Call this to update the properties window for a specific component type.
        /// </summary>
        /// <param name="entityId">Entity to update properties for</param>
        /// <param name="componentType">Component type to update properties for</param>
        public static void OnFieldChanged(uint entityId, string? componentType)
            => OnFieldChanged(Selection.EntityWorld ?? WorldManager.CurrentWorld, entityId, componentType);

        /// <summary>
        /// Call this to update the properties window for a specific component type.
        /// </summary>
        /// <param name="entityId">Entity to update properties for</param>
        /// <param name="componentType">Component type to update properties for</param>
        public static void OnFieldChanged(uint entityId, Type? componentType)
            => OnFieldChanged(Selection.EntityWorld ?? WorldManager.CurrentWorld, entityId, componentType);

        /// <summary>
        /// Call this to update the properties window for a specific component type. The
        /// world-aware overload lets drag-style callers that know the owning world avoid a
        /// refresh when a same-ID entity in another world is being edited.
        /// </summary>
        /// <param name="world">World that owns the entity, or null when the caller cannot provide it.</param>
        /// <param name="entityId">Entity to update properties for</param>
        /// <param name="componentType">Component type to update properties for</param>
        public static void OnFieldChanged(World? world, uint entityId, Type? componentType)
        {
            if (entityId != lastSelectedEntity || componentType == null) return;

            // Only refuse when both sides know their world: a legacy caller passing null must
            // keep the old entity-ID-only behaviour instead of silently losing its refresh.
            if (world != null && lastSelectedWorld != null && !ReferenceEquals(world, lastSelectedWorld)) return;

            componentsToRefresh.Add(componentType);
            needsRefresh = true;
            framesSinceLastRefresh = 0;
        }

        public static void ClearSelection()
        {
            lastSelectedEntity = uint.MaxValue;
            lastSelectedWorld = null;
            componentsToRefresh.Clear();
            needsRefresh = false;
            framesSinceLastRefresh = 0;
        }
    }
}
