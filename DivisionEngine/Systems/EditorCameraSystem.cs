//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;
using System.Collections.Generic;
using System.Diagnostics;
using DivisionEngine.Components;
using DivisionEngine.Input;
using DivisionEngine.MathUtilities;
using DivisionEngine.Settings;
using DivisionEngine.Systems;

namespace DivisionEngine.Editor.Systems
{
    /// <summary>
    /// A System that manages the editor camera.
    /// </summary>
    public class EditorCameraSystem : SystemBase
    {
        public override SystemScope Scope => SystemScope.App;

        // TimeSystem.DeltaTime is the play simulation clock, which is zero while the engine is
        // stopped (edit mode) or paused. EditorUpdate still runs the editor camera in those
        // states, so edit-mode keyboard movement measures its own real-time frame delta.
        private static readonly Stopwatch EditorFrameClock = Stopwatch.StartNew();
        private static double lastEditorFrameSeconds;

        public override void EditorUpdate()
        {
            Camera? editorCamera;
            if (EngineCore.IsInPlayMode && !EngineCore.IsPaused)
            {
                // Re-activate all non-editor cameras
                foreach (var (entity, camera) in W.QueryData<Camera>())
                    if (!camera.isActive && !W.HasComponent<EditorCamera>(entity))
                        camera.isActive = true;

                // Deactivate the editor camera
                editorCamera = W.GetComponent<Camera>(EditorCamera.EditorCameraId);
                editorCamera?.isActive = false;
            }
            else
            {
                EnsureEditorCamera();

                // Deactivate all non-editor cameras
                foreach (var (entity, camera) in W.QueryData<Camera>())
                    if (camera.isActive && !W.HasComponent<EditorCamera>(entity))
                        camera.isActive = false;

                // Activate the editor camera
                editorCamera = W.GetComponent<Camera>(EditorCamera.EditorCameraId);
                if (editorCamera != null && !editorCamera.isActive) editorCamera.isActive = true;

                HandleEditorCameraInput();
            }
        }

        private static void EnsureEditorCamera()
        {
            // Check if editor camera already exists and verify its components if it does
            if (EditorCamera.EditorCameraId != 0 && W.EntityExists(EditorCamera.EditorCameraId) &&
                W.HasComponent<Transform>(EditorCamera.EditorCameraId) &&
                W.HasComponent<Camera>(EditorCamera.EditorCameraId) &&
                W.HasComponent<EditorCamera>(EditorCamera.EditorCameraId))
                return;

            // Rebuild editor camera entity
            if (EditorCamera.EditorCameraId != 0 && W.EntityExists(EditorCamera.EditorCameraId))
                W.DestroyEntity(EditorCamera.EditorCameraId);
            WorldManager.CurrentWorld?.entities.Add(EditorCamera.EditorCameraId);

            // Find existing camera to copy position from
            float3 defaultPosition = new float3(0, 2, 7);
            float4 defaultRotation = Quaternion.Identity;

            foreach (var (entity, transform, _) in W.QueryData<Transform, Camera>())
            {
                if (entity != EditorCamera.EditorCameraId)
                {
                    defaultPosition = transform.position;
                    defaultRotation = transform.rotation;
                    break;
                }
            }

            // Add components
            W.AddComponent(EditorCamera.EditorCameraId, new Transform
            {
                position = defaultPosition,
                rotation = defaultRotation
            });
            W.AddComponent(EditorCamera.EditorCameraId, new Camera());
            W.AddComponent(EditorCamera.EditorCameraId, new EditorCamera());

            // Development hook: start the editor camera with a set of anti-aliasing
            // systems so comparison screenshots do not need UI automation. Accepts a
            // comma/plus/space separated list ("ctss,smaa"), or "none"; unset keeps the
            // camera's default.
            string? forcedAa = System.Environment.GetEnvironmentVariable("DIVISION_EDITOR_AA");
            if (!string.IsNullOrWhiteSpace(forcedAa))
            {
                Camera camera = W.GetComponent<Camera>(EditorCamera.EditorCameraId)!;
                camera.enableFxaa = false;
                camera.enableCtss = false;
                camera.enableSmaa = false;
                camera.enableTaa = false;

                string[] tokens = forcedAa.Split(
                    [',', '+', ' '],
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                foreach (string token in tokens)
                {
                    switch (token.ToLowerInvariant())
                    {
                        case "fxaa": camera.enableFxaa = true; break;
                        case "ctss": camera.enableCtss = true; break;
                        case "smaa": camera.enableSmaa = true; break;
                        case "taa": camera.enableTaa = true; break;
                        case "none":
                            camera.enableFxaa = false;
                            camera.enableCtss = false;
                            camera.enableSmaa = false;
                            camera.enableTaa = false;
                            break;
                    }
                }

                List<string> enabled = [];
                if (camera.enableFxaa) enabled.Add("FXAA");
                if (camera.enableCtss) enabled.Add("CTSS");
                if (camera.enableSmaa) enabled.Add("SMAA");
                if (camera.enableTaa) enabled.Add("TAA");
                Debug.Info($"Editor camera anti-aliasing forced to " +
                    $"{(enabled.Count > 0 ? string.Join(", ", enabled) : "None")} (DIVISION_EDITOR_AA).");
            }

            Debug.Info($"Editor camera created with ID: {EditorCamera.EditorCameraId}");
        }

        /// <summary>
        /// Levels the editor camera by restoring its default orientation: level horizon,
        /// looking down -Z with +Y up. The camera keeps its position; only the rotation is
        /// reset, so it can recover from an awkward or rolled view.
        /// </summary>
        /// <returns>True when an editor camera existed and its rotation was reset.</returns>
        public static bool ResetRotation()
        {
            if (WorldManager.CurrentWorld == null || !W.EntityExists(EditorCamera.EditorCameraId))
                return false;

            Transform? transform = W.GetComponent<Transform>(EditorCamera.EditorCameraId);
            if (transform == null) return false;

            transform.rotation = Quaternion.Identity;
            return true;
        }

        private static void HandleEditorCameraInput()
        {
            // Keyboard/mouse-look input belongs to the 3D viewport. Without this guard a
            // text field anywhere in the editor would still drive the camera through the
            // window-wide key state.
            if (!InputSystem.WorldViewportFocused) return;

            Transform? transform = W.GetComponent<Transform>(EditorCamera.EditorCameraId);
            EditorCamera? editorCamera = W.GetComponent<EditorCamera>(EditorCamera.EditorCameraId);

            if (transform == null || editorCamera == null) return;

            HandleKeyboardMovement(transform, editorCamera);
            HandleMouseLook(transform, editorCamera);
        }

        private static void HandleKeyboardMovement(Transform transform, EditorCamera editorCamera)
        {
            float deltaTime = GetEditorMovementDelta();
            float speed = editorCamera.movementSpeed * deltaTime;

            if (InputSystem.IsPressed(KeyCode.ShiftLeft) || InputSystem.IsPressed(KeyCode.ShiftRight))
                speed *= editorCamera.sprintMultiplier;

            float3 position = transform.position;
            float3 forward = transform.Forward;
            float3 right = transform.Right;
            float3 up = transform.Up;

            float3 movement = new float3(0f, 0f, 0f);
            if (InputSystem.IsPressed(KeyCode.W) || InputSystem.IsPressed(KeyCode.ArrowUp))
                movement = movement.Add(forward.Multiply(speed));
            if (InputSystem.IsPressed(KeyCode.A) || InputSystem.IsPressed(KeyCode.ArrowLeft))
                movement = movement.Subtract(right.Multiply(speed));
            if (InputSystem.IsPressed(KeyCode.S) || InputSystem.IsPressed(KeyCode.ArrowDown))
                movement = movement.Subtract(forward.Multiply(speed));
            if (InputSystem.IsPressed(KeyCode.D) || InputSystem.IsPressed(KeyCode.ArrowRight))
                movement = movement.Add(right.Multiply(speed));
            if (InputSystem.IsPressed(KeyCode.Q) || InputSystem.IsPressed(KeyCode.PageDown))
                movement = movement.Subtract(up.Multiply(speed));
            if (InputSystem.IsPressed(KeyCode.E) || InputSystem.IsPressed(KeyCode.PageUp))
                movement = movement.Add(up.Multiply(speed));

            editorCamera.movementSpeed += InputSystem.ScrollDelta.y * editorCamera.movementSpeed * 0.05f;
            position = position.Add(movement);
            transform.position = position;
        }

        /// <summary>
        /// Frame delta for editor-camera movement. Uses the play simulation delta while the
        /// engine is actually simulating; in edit mode and while play is paused that clock is
        /// frozen, so a clamped wall-clock delta keeps WASD navigation real-time.
        /// </summary>
        private static float GetEditorMovementDelta()
        {
            double now = EditorFrameClock.Elapsed.TotalSeconds;
            double wallDelta = now - lastEditorFrameSeconds;
            lastEditorFrameSeconds = now;

            if (EngineCore.IsRunning && !EngineCore.IsPaused) return TimeSystem.DeltaTimeF;
            if (double.IsNaN(wallDelta) || wallDelta <= 0d) return 0f;
            return (float)System.Math.Min(wallDelta, 0.1);
        }

        private static void HandleMouseLook(Transform transform, EditorCamera editorCamera)
        {
            // Always consume the accumulated delta, even when the look button is up: a delta
            // left unread (the normal clear runs on the play loop, which is skipped while
            // paused) would be re-applied on every editor frame and spin the camera away.
            float2 mouseDelta = InputSystem.ConsumeMouseUVDelta();

            if (!InputSystem.IsMousePressed(MouseCode.Right)) return;
            if (mouseDelta.x == 0f && mouseDelta.y == 0f) return;

            EngineSettings settings = EngineSettings.Instance;
            // Positive rotation about +Y turns the view to the left, so yaw is
            // negated to keep "drag mouse right -> look right".
            float yaw = -mouseDelta.x * editorCamera.mouseSensitivity * settings.MouseSensitivity;
            float pitch = -mouseDelta.y * editorCamera.mouseSensitivity * settings.MouseSensitivity;

            float4 currentRot = transform.rotation;
            float4 yawRot = Quaternion.CreateFromAxisAngle(new float3(0, 1, 0), yaw);
            float4 pitchRot = Quaternion.CreateFromAxisAngle(new float3(1, 0, 0), pitch);

            // Pitch around the camera's LOCAL right axis, then yaw around WORLD up:
            //     q' = Ry * q * Rx
            // Keeping that order means q always stays a pure yaw-then-pitch rotation,
            // so the camera's right vector never leaves the horizon (no barrel roll).
            // The old order (pitchRot * q * yawRot) pitched around world X instead,
            // which turns into roll as soon as the camera has any yaw.
            float4 newRot = Quaternion.Multiply(currentRot, pitchRot);
            newRot = Quaternion.Multiply(yawRot, newRot);
            transform.rotation = newRot.Normalize();
        }
    }
}
