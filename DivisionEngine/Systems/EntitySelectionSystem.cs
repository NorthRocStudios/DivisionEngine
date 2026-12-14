//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.Editor.Settings;
using DivisionEngine.Input;
using DivisionEngine.Rendering;
using System;

namespace DivisionEngine.Editor.Systems
{
    /// <summary>
    /// Selects entities in the world when clicked.
    /// </summary>
    public class EntitySelectionSystem : SystemBase
    {
        public override SystemScope Scope => SystemScope.App;

        /// <summary>
        /// Can perform entity selection.
        /// </summary>
        public static bool CanSelect { get; set; } = false;

        /// <summary>
        /// When an entity is selected, this event is called with its ID.
        /// </summary>
        public static event Action<World, uint>? OnEntitySelected;

        /// <summary>
        /// Called when no entity was found on select.
        /// </summary>
        public static event Action? OnNoEntityFound;

        private bool selectEnabled = false;

        // Set when a click arrived before the picking buffers had been read back for the
        // current render size; the click is resolved as soon as the data lands.
        private bool pendingSelection;

        public override void EditorUpdate()
        {
            RenderPipeline? pipeline = RenderPipeline.Instance;
            bool mouseDown = InputSystem.IsMousePressed(MouseCode.Left);

            if (!mouseDown) selectEnabled = true;

            // A click that had to wait for the ID readback is resolved here, on the next
            // tick (or on release), instead of picking from stale data.
            if (pendingSelection)
            {
                if (pipeline == null || pipeline.HasIdReadback)
                {
                    pendingSelection = false;
                    SelectUnderPointer(pipeline);
                }
                else if (!mouseDown)
                {
                    pendingSelection = false;
                }
                return;
            }

            if (!CanSelect || !selectEnabled || !mouseDown || pipeline == null) return;

            if (!pipeline.HasIdReadback)
            {
                // The ID buffers are only copied back when asked for. Request them and
                // resolve the click on the next tick; reading them now would read the
                // zero-initialised arrays and select entity 0.
                pipeline.RequestIdReadback();
                pendingSelection = true;
                return;
            }

            SelectUnderPointer(pipeline);
        }

        private void SelectUnderPointer(RenderPipeline? pipeline)
        {
            if (pipeline?.ObjectIDs == null) return;

            int width = pipeline.EmbeddedWidth;
            int height = pipeline.EmbeddedHeight;
            int pixelX = (int)InputSystem.MousePosition.x;
            int pixelY = (int)InputSystem.MousePosition.y;

            if (pixelX < 0 || pixelX >= width || pixelY < 0 || pixelY >= height) return;

            // Icons are drawn above the scene and the gizmo, so an icon click selects
            // the entity it represents instead of whatever surface is behind it.
            if (pipeline.TryGetIconAtPosition(pixelX, pixelY, out World? iconWorld, out uint iconEntity))
            {
                iconWorld ??= pipeline.RenderActiveWorld ?? WorldManager.CurrentWorld;
                if (iconWorld == null) return;

                Debug.Info($"EntitySelectionSystem: Click on icon for entity {iconEntity}");
                if (iconWorld.HasComponent<Transform>(iconEntity))
                {
                    Transform? iconTransform = iconWorld.GetComponent<Transform>(iconEntity);
                    pipeline.ShowHandles(iconTransform!.position, EditorSettings.Instance!.EditorHandleScale);
                }
                OnEntitySelected?.Invoke(iconWorld, iconEntity);
                selectEnabled = false;
                return;
            }

            uint handleAtClick = pipeline.GetHandleAtPosition(pixelX, pixelY);
            if (handleAtClick > 0)
            {
                Debug.Info($"EntitySelectionSystem: Click on handle {handleAtClick}, blocking selection");
                selectEnabled = false;
                return;
            }

            int bufferIndex = pixelX + (height - 1 - pixelY) * width;
            if (bufferIndex < 0 || bufferIndex >= pipeline.ObjectIDs.Length) return;

            uint2 picked = pipeline.ObjectIDs[bufferIndex];
            World? pickedWorld = null;
            uint entitySelected = uint.MaxValue;
            if (pipeline.TryGetObjectRef(picked.x, out World? objectWorld, out uint objectEntity))
            {
                pickedWorld = objectWorld;
                entitySelected = objectEntity;
            }
            else if (picked.y != uint.MaxValue)
            {
                // Compatibility for render paths that do not populate the object table.
                pickedWorld = pipeline.RenderActiveWorld ?? WorldManager.CurrentWorld;
                entitySelected = picked.y;
            }

            if (entitySelected != uint.MaxValue && pickedWorld != null)
            {
                if (pickedWorld.HasComponent<Transform>(entitySelected))
                {
                    Transform? transform = pickedWorld.GetComponent<Transform>(entitySelected);
                    pipeline.ShowHandles(transform!.position, EditorSettings.Instance!.EditorHandleScale);
                }
                OnEntitySelected?.Invoke(pickedWorld, entitySelected);
            }
            else
            {
                pipeline.HideHandles();
                OnNoEntityFound?.Invoke();
            }
            selectEnabled = false;
        }
    }
}
