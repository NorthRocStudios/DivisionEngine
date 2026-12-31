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

        // Set when a click arrived and the readback requested for it has not landed yet;
        // the click is resolved once that readback is fresh for the latest completed frame.
        private bool pendingSelection;

        // Token returned by the readback request the pending click waits for. Pending clicks
        // re-request when a newer frame supersedes the readback before this thread sees it.
        private int pendingToken;

        // Pixel under the pointer when the click was pressed. The pending click selects what
        // was under the pointer at the press, not wherever the cursor drifted while waiting
        // for the readback, and matches the handle system's press-pixel picking.
        private int pendingPixelX;
        private int pendingPixelY;

        public override void EditorUpdate()
        {
            RenderPipeline? pipeline = RenderPipeline.Instance;
            bool mouseDown = InputSystem.IsMousePressed(MouseCode.Left);

            if (!mouseDown) selectEnabled = true;

            // A click is always resolved against a readback requested at the press: request
            // -> wait for that readback to land fresh -> select once. Picking therefore never
            // reads IDs from an earlier frame or from a hover readback that predates the click.
            if (pendingSelection)
            {
                if (pipeline == null)
                {
                    pendingSelection = false;
                    return;
                }

                int pixelX = pendingPixelX;
                int pixelY = pendingPixelY;
                if (pixelX < 0 || pixelX >= pipeline.EmbeddedWidth ||
                    pixelY < 0 || pixelY >= pipeline.EmbeddedHeight)
                {
                    pendingSelection = false;
                    return;
                }

                // One atomic pick validates freshness and captures the IDs with the object
                // and icon tables of the same frame, so the click can neither read a
                // superseded readback nor be dropped by a frame landing mid-check.
                if (pipeline.TryPickPixel(pixelX, pixelY, pendingToken, out RenderPipeline.IdPick pick))
                {
                    pendingSelection = false;
                    ApplySelection(pipeline, pick);
                }
                else if (!mouseDown)
                {
                    pendingSelection = false;
                }
                else
                {
                    // A later frame superseded the requested readback before the UI thread
                    // observed it; ask again so the pending click still resolves against a
                    // readback that is fresh for the latest completed frame.
                    pendingToken = pipeline.RequestIdReadback();
                }
                return;
            }

            if (!CanSelect || !selectEnabled || !mouseDown || pipeline == null) return;

            // The ID buffers are only copied back on request. Ask for a readback for this
            // click and resolve on a later tick once it is fresh; reading the arrays now
            // could read an older frame (or the zero-initialised buffers before any readback).
            pendingSelection = true;
            pendingPixelX = (int)InputSystem.MousePosition.x;
            pendingPixelY = (int)InputSystem.MousePosition.y;
            pendingToken = pipeline.RequestIdReadback();
        }

        private void ApplySelection(RenderPipeline pipeline, RenderPipeline.IdPick pick)
        {
            // Icons are drawn above the scene and the gizmo, so an icon click selects
            // the entity it represents instead of whatever surface is behind it.
            if (pick.IconHit)
            {
                World? iconWorld = pick.IconWorld ?? pipeline.RenderActiveWorld ?? WorldManager.CurrentWorld;
                uint iconEntity = pick.IconEntityId;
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

            if (pick.HandleId > 0)
            {
                Debug.Info($"EntitySelectionSystem: Click on handle {pick.HandleId}, blocking selection");
                selectEnabled = false;
                return;
            }

            World? pickedWorld = null;
            uint entitySelected = uint.MaxValue;
            if (pick.ObjectRef is { } objectRef)
            {
                pickedWorld = objectRef.World;
                entitySelected = objectRef.EntityId;
            }
            else if (pick.ObjectId.y != uint.MaxValue)
            {
                // Compatibility for render paths that do not populate the object table.
                pickedWorld = pipeline.RenderActiveWorld ?? WorldManager.CurrentWorld;
                entitySelected = pick.ObjectId.y;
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
