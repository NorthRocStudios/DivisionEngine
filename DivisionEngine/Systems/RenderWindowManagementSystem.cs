//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Editor.Systems
{
    /// <summary>
    /// Manages render window state (visible, focus, position, etc).
    /// </summary>
    public class RenderWindowManagementSystem : SystemBase
    {
        public override SystemScope Scope => SystemScope.App;

        /// <summary>
        /// Editor window is in focus.
        /// </summary>
        public static bool EditorFocused { get; set; }

        /// <summary>
        /// Renderer window is in focus.
        /// </summary>
        public static bool RendererFocused { get; set; } = true;

        private bool subscribed;

        public override void Awake()
        {
            if (subscribed) return;
            subscribed = true;

            App.AppFocused += OnAppFocused;
            EntitySelectionSystem.CanSelect = true;
            EntitySelectionSystem.OnEntitySelected += OnEntitySelected;
            EntitySelectionSystem.OnNoEntityFound += OnNoEntityFound;
        }

        public override void Unload()
        {
            if (!subscribed) return;
            subscribed = false;

            App.AppFocused -= OnAppFocused;
            EntitySelectionSystem.OnEntitySelected -= OnEntitySelected;
            EntitySelectionSystem.OnNoEntityFound -= OnNoEntityFound;
        }

        private static void OnAppFocused(bool focused) => EditorFocused = focused;

        private static void OnEntitySelected(World world, uint entityId) =>
            Selection.SelectEntity(entityId, world);

        private static void OnNoEntityFound()
        {
            Selection.Clear();
            PropertiesWindow.LoadWorldData(WorldManager.CurrentWorld);
        }
    }
}
