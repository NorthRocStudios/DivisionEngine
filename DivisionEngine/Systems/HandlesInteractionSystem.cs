//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.Editor.Settings;
using DivisionEngine.Editor.Undo;
using DivisionEngine.Input;
using DivisionEngine.MathLib;
using DivisionEngine.MathUtilities;
using DivisionEngine.Rendering;
using DivisionEngine.Systems;
using System;

namespace DivisionEngine.Editor.Systems
{
    /// <summary>
    /// Handles editor transform gizmo interaction.
    /// </summary>
    public class HandleInteractionSystem : SystemBase
    {
        public override SystemScope Scope => SystemScope.App;

        public override int Priority => -10;

        public static bool IsDragging { get; private set; } = false;

        private static uint selectedHandle = 0;
        private static uint draggedEntity = uint.MaxValue;
        private static World? draggedWorld;

        // Last pointer position the hover picking data was requested for.
        private static int lastHoverPixelX = -1;
        private static int lastHoverPixelY = -1;

        // A mouse press is resolved only against a readback requested at the press: the
        // click is pending until that readback is fresh for the latest completed frame, so a
        // handle drag never starts from a stale handle/icon map. clickHandled keeps one press
        // from being re-evaluated every tick while the button stays down.
        private static bool pendingClick;
        private static bool clickHandled;
        private static int pendingClickToken;
        private static int pendingClickPixelX;
        private static int pendingClickPixelY;

        // Translation state
        private static float3 currentPosition;
        private static float2 lastMousePos;
        private static float3 cameraPosition;
        private static float3 cameraRight;
        private static float3 cameraUp;
        private static float distanceToCamera;

        // Rotation state
        private static float3 rotationAxis;
        private static float lastAngle;

        // Scaling state
        private static float3 currentScale;

        // Undo snapshot taken when a drag starts, pushed as one command when it ends
        private static bool dragSnapshotValid;
        private static float3 dragStartPosition;
        private static float4 dragStartRotation;
        private static float3 dragStartScaling;

        public override void Awake()
        {
            Selection.OnSelectionChanged += OnSelectionChanged;
            EngineCore.PlayModeChanged += EngineCore_PlayModeChanged;
        }

        public override void Unload()
        {
            Selection.OnSelectionChanged -= OnSelectionChanged;
            EngineCore.PlayModeChanged -= EngineCore_PlayModeChanged;
            RenderPipeline.Instance?.HideGrid();
        }

        private static void OnSelectionChanged(object? selection)
        {
            if (Selection.SelectedType == SelectionType.Entity && selection is uint entity)
            {
                draggedEntity = entity;
                draggedWorld = Selection.EntityWorld;
                Debug.Info($"HandleInteraction: Entity selected {selection}");
            }
            else
            {
                draggedEntity = uint.MaxValue;
                draggedWorld = null;
                RenderPipeline.Instance?.HideHandles();
                Debug.Info("HandleInteraction: No entity selected");
            }
        }

        private static void EngineCore_PlayModeChanged(bool inPlayMode)
        {
            if (!inPlayMode) return;

            RenderPipeline.Instance?.HideHandles();
            // The grid is an editor-view overlay, so it leaves the viewport with the
            // transform handles when play mode shows the game camera.
            RenderPipeline.Instance?.HideGrid();
        }

        /// <summary>
        /// Mirrors the handles system's grid settings onto the renderer. The grid is an
        /// editor-only overlay: it is hidden while play mode is showing the game view.
        /// </summary>
        private static void SyncEditorGrid()
        {
            RenderPipeline? pipeline = RenderPipeline.Instance;
            if (pipeline == null) return;

            if (Handles.ShowGrid && !EngineCore.IsInPlayMode)
                pipeline.ShowGrid(Handles.GridPlane, Handles.GridCellSize);
            else
                pipeline.HideGrid();
        }

        public override void EditorUpdate()
        {
            if (RenderPipeline.Instance == null) return;

            SyncEditorGrid();

            // Handles stay interactive in play mode too, matching the rest of the
            // editor (selection already works while playing). Transform edits made
            // during play are discarded when play mode stops, since the world is
            // restored from its saved state.
            //
            // Always update handle position to match selected entity's transform
            if (draggedEntity != uint.MaxValue && !IsDragging)
            {
                // A disabled world contributes no rendering, so its gizmo has nothing to
                // sit on. The entity stays selected and editable through the inspector.
                if (draggedWorld is { Enabled: false })
                {
                    RenderPipeline.Instance?.HideHandles();
                    return;
                }

                Transform? transform = draggedWorld?.GetComponent<Transform>(draggedEntity);
                if (transform != null) RenderPipeline.Instance?.ShowHandles(transform.position, EditorSettings.Instance!.EditorHandleScale);
                else RenderPipeline.Instance?.HideHandles();
            }

            float2 mousePos = InputSystem.MousePosition;
            int pixelX = (int)mousePos.x;
            int pixelY = (int)mousePos.y;

            // Validate mouse position is within render area before using it
            int width, height;
            if (RenderPipeline.Instance?.Mode == RenderPipeline.RunMode.Embedded)
            {
                width = RenderPipeline.Instance.EmbeddedWidth;
                height = RenderPipeline.Instance.EmbeddedHeight;
            }
            else if (RenderPipeline.Instance?.RendererWindow != null)
            {
                width = RenderPipeline.Instance.RendererWindow.Size.X;
                height = RenderPipeline.Instance.RendererWindow.Size.Y;
            }
            else return;

            // Only update hover if mouse is within bounds
            if (!IsDragging && pixelX >= 0 && pixelX < width && pixelY >= 0 && pixelY < height)
            {
                // The handle IDs are only copied back on request. Ask for them when the
                // pointer moves so the highlight follows the cursor without the renderer
                // reading the picking buffers back every frame.
                if (pixelX != lastHoverPixelX || pixelY != lastHoverPixelY)
                {
                    lastHoverPixelX = pixelX;
                    lastHoverPixelY = pixelY;
                    RenderPipeline.Instance!.RequestIdReadback();
                }

                RenderPipeline.Instance!.UpdateHoveredHandle(pixelX, pixelY);
            }

            // Start dragging
            bool mouseDown = InputSystem.IsMousePressed(MouseCode.Left);
            if (!mouseDown)
            {
                clickHandled = false;
                pendingClick = false;
            }

            bool startDragNow = false;
            uint handleId = 0;
            if (pendingClick)
            {
                int clickX = pendingClickPixelX;
                int clickY = pendingClickPixelY;
                if (clickX < 0 || clickX >= width || clickY < 0 || clickY >= height)
                {
                    pendingClick = false;
                }
                else if (RenderPipeline.Instance!.TryPickPixel(clickX, clickY, pendingClickToken,
                        out RenderPipeline.IdPick pick))
                {
                    pendingClick = false;
                    // Icons are drawn above the gizmo and are selectable; don't start a
                    // transform drag through one. EntitySelectionSystem turns the click into
                    // the selection from the same fresh readback.
                    if (!pick.IconHit && pick.HandleId > 0)
                    {
                        handleId = pick.HandleId;
                        startDragNow = true;
                    }
                }
                else if (mouseDown)
                {
                    // A later frame superseded the requested readback before the UI thread
                    // observed it; ask again so the pending click still resolves fresh.
                    pendingClickToken = RenderPipeline.Instance!.RequestIdReadback();
                }
            }
            else if (mouseDown && !IsDragging && !clickHandled)
            {
                // Resolve the press against a readback requested now; never pick handles or
                // icons from an older frame. clickHandled keeps one click to one resolution.
                clickHandled = true;
                if (pixelX >= 0 && pixelX < width && pixelY >= 0 && pixelY < height)
                {
                    pendingClick = true;
                    pendingClickPixelX = pixelX;
                    pendingClickPixelY = pixelY;
                    pendingClickToken = RenderPipeline.Instance!.RequestIdReadback();
                }
            }

            if (startDragNow)
            {
                // Get camera data first (needed for all operations)
                if (!TryGetFrameCamera(out Transform camTransform, out Camera opticsCamera))
                {
                    Debug.Error("HandleInteraction: No camera found");
                    return;
                }
                cameraPosition = camTransform.position;
                cameraRight = camTransform.Right;
                cameraUp = camTransform.Up;

                Transform? entityTransform = draggedWorld?.GetComponent<Transform>(draggedEntity);
                if (entityTransform == null && handleId > 0)
                {
                    Debug.Error($"HandleInteraction: No Transform component on entity {draggedEntity}");
                    return;
                }

                // Snapshot the transform once, at the start of the drag, so the whole drag can
                // be undone as a single action.
                if (entityTransform != null && handleId >= 1 && handleId <= 10)
                {
                    dragStartPosition = entityTransform.position;
                    dragStartRotation = entityTransform.rotation;
                    dragStartScaling = entityTransform.scaling;
                    dragSnapshotValid = true;
                }

                // Translation handles (1-3)
                if (handleId >= 1 && handleId <= 3 && draggedEntity != uint.MaxValue)
                {
                    IsDragging = true;
                    selectedHandle = handleId;
                    lastMousePos = mousePos;

                    currentPosition = entityTransform!.position;
                    distanceToCamera = math.sqrt(
                        (cameraPosition.x - currentPosition.x) * (cameraPosition.x - currentPosition.x) +
                        (cameraPosition.y - currentPosition.y) * (cameraPosition.y - currentPosition.y) +
                        (cameraPosition.z - currentPosition.z) * (cameraPosition.z - currentPosition.z)
                    );
                    Debug.Info($"HandleInteraction: Started translation on handle {selectedHandle}, position {currentPosition}");
                }
                // Scale handles (5-7)
                else if (handleId >= 5 && handleId <= 7 && draggedEntity != uint.MaxValue)
                {
                    IsDragging = true;
                    selectedHandle = handleId;
                    lastMousePos = mousePos;

                    currentScale = entityTransform!.scaling;

                    // Use the entity's position for distance calculation
                    float3 entityPos = entityTransform.position;
                    distanceToCamera = math.sqrt(
                        (cameraPosition.x - entityPos.x) * (cameraPosition.x - entityPos.x) +
                        (cameraPosition.y - entityPos.y) * (cameraPosition.y - entityPos.y) +
                        (cameraPosition.z - entityPos.z) * (cameraPosition.z - entityPos.z)
                    );
                    Debug.Info($"HandleInteraction: Started scaling on handle {handleId}, scale {currentScale}");
                }
                // Rotation
                else if (handleId >= 8 && handleId <= 10 && draggedEntity != uint.MaxValue)
                {
                    IsDragging = true;
                    selectedHandle = handleId;
                    lastMousePos = mousePos;

                    // Ring normal = u x v from GetRingBasis; the previous values were
                    // negated to compensate for the inverted rotation used when rendering,
                    // which made the drag run against the mouse.
                    rotationAxis = handleId switch
                    {
                        8 => new float3(1, 0, 0),
                        9 => new float3(0, 1, 0),
                        _ => new float3(0, 0, 1)
                    };

                    var (planeU, planeV) = GetRingBasis(handleId);
                    float3 rayDir = GetMouseRayDir(mousePos, camTransform, opticsCamera);
                    float angle = ComputeRingAngle(cameraPosition, rayDir, entityTransform!.position, rotationAxis, planeU, planeV);
                    if (!float.IsNaN(angle)) lastAngle = angle;

                    Debug.Info($"HandleInteraction: Started rotation on handle {selectedHandle}");
                }
            }

            // Dragging
            if (IsDragging && mouseDown)
            {
                // Calculate delta from LAST frame
                float2 delta = new float2(
                    mousePos.x - lastMousePos.x,
                    -(mousePos.y - lastMousePos.y)
                );

                if ((delta.x != 0 || delta.y != 0) && draggedEntity != uint.MaxValue)
                {
                    Transform? transform = draggedWorld?.GetComponent<Transform>(draggedEntity);
                    if (transform == null) return;

                    // Translation
                    if (selectedHandle >= 1 && selectedHandle <= 3)
                    {
                        float3 movement = GetAxisMovement(delta);

                        // Scale by distance to camera for natural feel
                        float distanceScale = distanceToCamera * 0.002f;
                        movement = new float3(
                            movement.x * distanceScale,
                            movement.y * distanceScale,
                            movement.z * distanceScale
                        );

                        currentPosition = new float3(
                            currentPosition.x + movement.x,
                            currentPosition.y + movement.y,
                            currentPosition.z + movement.z
                        );

                        transform.position = currentPosition;
                        PropertiesRefreshSystem.OnFieldChanged(draggedWorld, draggedEntity, typeof(Transform).FullName);
                        RenderPipeline.Instance?.ShowHandles(transform.position, EditorSettings.Instance!.EditorHandleScale);

                        // Update distance as we move
                        distanceToCamera = math.sqrt(
                            (cameraPosition.x - currentPosition.x) * (cameraPosition.x - currentPosition.x) +
                            (cameraPosition.y - currentPosition.y) * (cameraPosition.y - currentPosition.y) +
                            (cameraPosition.z - currentPosition.z) * (cameraPosition.z - currentPosition.z)
                        );
                    }
                    // Scaling
                    else if (selectedHandle >= 5 && selectedHandle <= 7)
                    {
                        // Use the combined delta for scaling (both X and Y movement contribute)
                        float scaleDelta = (delta.x + delta.y) * 0.01f;

                        // Start from CURRENT scale, not original
                        float3 newScale = currentScale;
                        switch (selectedHandle)
                        {
                            case 5: // X Scale (orange square)
                                newScale.x = math.max(0.01f, currentScale.x + scaleDelta);
                                break;
                            case 6: // Y Scale (green square)
                                newScale.y = math.max(0.01f, currentScale.y + scaleDelta);
                                break;
                            case 7: // Z Scale (blue square)
                                newScale.z = math.max(0.01f, currentScale.z + scaleDelta);
                                break;
                        }

                        transform.scaling = newScale;
                        PropertiesRefreshSystem.OnFieldChanged(draggedWorld, draggedEntity, typeof(Transform).FullName);
                        currentScale = newScale; // Update current scale for next frame

                        if (scaleDelta != 0)
                            Debug.Info($"HandleInteraction: Scaling {selectedHandle}: {newScale}");
                    }
                    // Rotation
                    else if (selectedHandle >= 8 && selectedHandle <= 10)
                    {
                        if (TryGetFrameCamera(out Transform viewTransform, out Camera viewOptics))
                        {
                            var (planeU, planeV) = GetRingBasis(selectedHandle);
                            float3 rayDir = GetMouseRayDir(mousePos, viewTransform, viewOptics);
                            float currentAngle = ComputeRingAngle(cameraPosition, rayDir, transform.position, rotationAxis, planeU, planeV);

                            if (!float.IsNaN(currentAngle))
                            {
                                float angleDelta = currentAngle - lastAngle;
                                if (angleDelta > 3.14159265f) angleDelta -= 6.28318530718f;
                                else if (angleDelta < -3.14159265f) angleDelta += 6.28318530718f;

                                // Rotation is stored local->world, so pre-multiplying the
                                // delta rotates around the WORLD axis of the ring (Unity's
                                // global handle). Post-multiplying would rotate around the
                                // object's local axis instead.
                                float4 deltaRot = Quaternion.CreateFromAxisAngle(rotationAxis, angleDelta);
                                transform.rotation = Quaternion.Normalize(Quaternion.Multiply(deltaRot, transform.rotation));

                                PropertiesRefreshSystem.OnFieldChanged(draggedWorld, draggedEntity, typeof(Transform).FullName);
                                lastAngle = currentAngle;
                            }
                        }
                    }
                }

                lastMousePos = mousePos;
            }

            // Stop dragging
            if (!mouseDown && IsDragging)
            {
                Debug.Info($"HandleInteraction: Stopped dragging handle {selectedHandle}");

                // Record the whole drag as one undoable action (no-op when nothing changed).
                if (dragSnapshotValid)
                {
                    Transform? transform = draggedWorld?.GetComponent<Transform>(draggedEntity);
                    if (transform != null &&
                        (!transform.position.Equals(dragStartPosition) ||
                         !transform.rotation.Equals(dragStartRotation) ||
                         !transform.scaling.Equals(dragStartScaling)))
                    {
                        CommitTransformEdit(draggedWorld, draggedEntity,
                            dragStartPosition, dragStartRotation, dragStartScaling);
                    }

                    dragSnapshotValid = false;
                }

                IsDragging = false;
                selectedHandle = 0;
            }
        }

        /// <summary>
        /// Commits a finished transform drag as one undo entry and auto-keys the new pose
        /// when the Animation window is recording.
        /// </summary>
        /// <remarks>
        /// A transform command raises UndoStateRestored, and the animation preview refreshes
        /// on that event. While auto-key is armed that refresh would re-apply the old curve
        /// after the drag but before the new pose is keyed, snapping the object back to its
        /// start. Keep the preview still until the recording below has written the new key;
        /// the key's own undo entry then refreshes the new pose.
        /// </remarks>
        internal static void CommitTransformEdit(World? world, uint entityId,
            float3 oldPosition, float4 oldRotation, float3 oldScaling)
        {
            Transform? transform = world?.GetComponent<Transform>(entityId);
            if (transform == null) return;
            if (transform.position.Equals(oldPosition) &&
                transform.rotation.Equals(oldRotation) &&
                transform.scaling.Equals(oldScaling))
                return;

            TransformCommand command = new(
                entityId, oldPosition, oldRotation, oldScaling,
                transform.position, transform.rotation, transform.scaling, world);
            if (!AnimationRecordService.IsRecording)
            {
                UndoManager.Execute(command);
                return;
            }

            using (AnimationRecordService.SuspendPreviewRefresh())
            {
                UndoManager.Execute(command);
            }

            try
            {
                AnimationRecordService.OnTransformEdited(world, entityId);
            }
            catch (Exception ex)
            {
                Debug.Warning($"Animation auto-key failed for transform drag: {ex.Message}");
            }
        }

        private static float3 GetAxisMovement(float2 delta)
        {
            float3 axisDirection = selectedHandle switch
            {
                1 => new float3(1, 0, 0),
                2 => new float3(0, 1, 0),
                3 => new float3(0, 0, 1),
                _ => float3.zero
            };

            // Project the axis direction onto camera's screen plane
            float2 screenAxis = new float2(
                Vector.Dot(axisDirection, cameraRight),
                Vector.Dot(axisDirection, cameraUp)
            );

            // Normalize the screen axis to get direction
            float screenAxisLength = math.sqrt(screenAxis.x * screenAxis.x + screenAxis.y * screenAxis.y);
            if (screenAxisLength > 0.001f)
                screenAxis = new float2(screenAxis.x / screenAxisLength, screenAxis.y / screenAxisLength);
            else screenAxis = selectedHandle == 1 ? new float2(1, 0) : new float2(0, 1);
            float projection = delta.x * screenAxis.x + delta.y * screenAxis.y;

            // Convert back to world movement
            return new float3(
                axisDirection.x * projection,
                axisDirection.y * projection,
                axisDirection.z * projection
            );
        }

        /// <summary>
        /// The frame's single camera identity: the view transform supplies the ray origin/basis
        /// and the settings camera supplies the FOV the renderer used. In the editor's editing
        /// view that pairs the editor camera's view with the previewed scene camera's optics.
        /// </summary>
        private static bool TryGetFrameCamera(out Transform viewTransform, out Camera opticsCamera)
        {
            World? world = RenderPipeline.Instance?.RenderActiveWorld ?? WorldManager.CurrentWorld;
            if (SDFRenderSystem.SelectFrameCamera(world) is { } frameCamera)
            {
                viewTransform = frameCamera.ViewTransform;
                opticsCamera = frameCamera.SettingsCamera;
                return true;
            }
            viewTransform = null!;
            opticsCamera = null!;
            return false;
        }

        private static (float3 u, float3 v) GetRingBasis(uint handleId) => handleId switch
        {
            8 => (new float3(0, 1, 0), new float3(0, 0, 1)),
            9 => (new float3(0, 0, 1), new float3(1, 0, 0)),
            10 => (new float3(1, 0, 0), new float3(0, 1, 0)),
            _ => (new float3(1, 0, 0), new float3(0, 1, 0))
        };

        private static float3 GetMouseRayDir(float2 mousePos, Transform camTransform, Camera? camera)
        {
            if (camera == null || RenderPipeline.Instance == null) return new float3(0, 0, 1);

            int screenW = RenderPipeline.Instance.EmbeddedWidth;
            int screenH = RenderPipeline.Instance.EmbeddedHeight;
            if (screenW < 1 || screenH < 1) return new float3(0, 0, 1);

            float aspect = screenW / (float)screenH;
            float camScreenDist = DivisionEngine.Systems.CameraSystem.FovToScreenDistance(camera);

            float flippedY = screenH - 1 - mousePos.y;
            float uvX = mousePos.x / screenW * 2f - 1f;
            float uvY = flippedY / screenH * 2f - 1f;

            float px = uvX * aspect * camScreenDist;
            float py = uvY * camScreenDist;

            float3 dir = new float3(
                camTransform.Forward.x + camTransform.Right.x * px + camTransform.Up.x * py,
                camTransform.Forward.y + camTransform.Right.y * px + camTransform.Up.y * py,
                camTransform.Forward.z + camTransform.Right.z * px + camTransform.Up.z * py);

            float len = math.sqrt(dir.x * dir.x + dir.y * dir.y + dir.z * dir.z);
            if (len > 0.0001f) dir = new float3(dir.x / len, dir.y / len, dir.z / len);
            return dir;
        }

        private static float ComputeRingAngle(float3 rayOrigin, float3 rayDir, float3 center, float3 axis, float3 planeU, float3 planeV)
        {
            float denom = Vector.Dot(rayDir, axis);
            if (math.abs(denom) < 0.0001f) return float.NaN;

            float3 toCenter = new float3(center.x - rayOrigin.x, center.y - rayOrigin.y, center.z - rayOrigin.z);
            float t = Vector.Dot(toCenter, axis) / denom;
            if (t < 0f) return float.NaN;

            float3 hitPoint = new float3(rayOrigin.x + rayDir.x * t, rayOrigin.y + rayDir.y * t, rayOrigin.z + rayDir.z * t);
            float3 rel = new float3(hitPoint.x - center.x, hitPoint.y - center.y, hitPoint.z - center.z);

            float u = Vector.Dot(rel, planeU);
            float v = Vector.Dot(rel, planeV);
            return math.atan2(v, u);
        }
    }
}
