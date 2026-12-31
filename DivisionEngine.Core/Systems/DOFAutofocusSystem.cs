//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering;

namespace DivisionEngine.Systems
{
    /// <summary>
    /// Automatically adjusts postEffects focus distance and focal length based on scene content.
    /// </summary>
    public class DOFAutofocusSystem : SystemBase
    {
        public override SystemScope Scope => SystemScope.App;

        private int framesSinceUpdate = 0;

        /// <summary>
        /// Update interval in frames (update every N frames for performance).
        /// </summary>
        public int UpdateIntervalFrames { get; set; } = 4;

        /// <summary>
        /// Minimum focus distance.
        /// </summary>
        public float MinFocusDistance { get; set; } = 0.5f;

        /// <summary>
        /// Maximum focus distance.
        /// </summary>
        public float MaxFocusDistance { get; set; } = 1000f;

        public override void EditorUpdate()
        {
            if (!EngineCore.IsInPlayMode)
                RunForFrameCamera();
        }

        public override void Update()
        {
            RunForFrameCamera();
        }

        /// <summary>
        /// Runs autofocus for the frame's single camera identity (shared with the renderer and
        /// SDFRenderSystem). Only the settings camera's post-processing stack drives DOF, and
        /// its clip planes are the ones the depth buffer was normalized with; in the editor's
        /// editing view that is the previewed scene camera while the editor camera supplies
        /// the view. Previously every non-editor or active camera was updated, including
        /// cameras the renderer never displayed, with each camera's own clip planes.
        /// </summary>
        private void RunForFrameCamera()
        {
            RenderPipeline? pipeline = RenderPipeline.Instance;
            World? world = pipeline?.RenderActiveWorld ?? WorldManager.CurrentWorld;
            if (SDFRenderSystem.SelectFrameCamera(world) is not { } frameCamera) return;
            if (frameCamera.PostProcess is not { } postProcess) return;
            ExecuteDOFIteration(frameCamera.SettingsCamera, postProcess);
        }

        private void ExecuteDOFIteration(Camera camera, PostProcessing postEffects)
        {
            // Only update every N frames for performance
            framesSinceUpdate++;
            if (framesSinceUpdate < UpdateIntervalFrames) return;
            framesSinceUpdate = 0;

            // Only the autofocus path needs the depth/normal readback; request it for the
            // next frame instead of forcing every frame to pay the GPU->CPU copy.
            if (!postEffects.enableDepthOfField || !postEffects.enableAutofocus) return;
            RenderPipeline.Instance?.RequestDepthReadback();
            if (RenderPipeline.Instance?.DepthNormalPixels == null) return;

            // Sample the depth buffer. The buffer is sized to the renderer's actual viewport
            // (in the editor the pipeline is embedded and RendererWindow is null), so the
            // dimensions must come from the pipeline itself - a hard-coded 1920x1080 either
            // pinned focus to the minimum or indexed past the buffer.
            RenderPipeline pipeline = RenderPipeline.Instance!;
            int width = pipeline.Mode == RenderPipeline.RunMode.Embedded
                ? pipeline.EmbeddedWidth
                : (pipeline.RendererWindow?.Size.X ?? 1920);
            int height = pipeline.Mode == RenderPipeline.RunMode.Embedded
                ? pipeline.EmbeddedHeight
                : (pipeline.RendererWindow?.Size.Y ?? 1080);

            var (focusDistance, focalLength) = AnalyzeDepthBuffer(
                pipeline.DepthNormalPixels,
                width,
                height,
                camera.nearClip,
                camera.farClip
            );

            postEffects.focusDistance = math.clamp(
                focusDistance,
                MinFocusDistance,
                MaxFocusDistance
            );
            postEffects.focalLength = math.max(focalLength, 1f);
        }

        /// <summary>
        /// Analyzes the depth buffer to find optimal focus settings.
        /// </summary>
        private static (float focusDistance, float focalLength) AnalyzeDepthBuffer(
            float4[] depthNormals,
            int width,
            int height,
            float nearPlane,
            float farPlane)
        {
            float centerX = width / 2f;
            float centerY = height / 2f;

            // Start with center pixel as focus distance
            int centerIndex = (int)centerX + (int)centerY * width;
            if (centerIndex < 0 || centerIndex >= depthNormals.Length) return (0f, farPlane);
            float focusDistance = depthNormals[centerIndex].x * farPlane;

            // Find the closest object within the center region (25% of screen)
            int regionRadius = (int)(math.min(width, height) * 0.125f); // 12.5% radius from center
            float closestDepth = farPlane;

            for (int y = (int)centerY - regionRadius; y <= (int)centerY + regionRadius; y++)
            {
                if (y < 0 || y >= height) continue;
                for (int x = (int)centerX - regionRadius; x <= (int)centerX + regionRadius; x++)
                {
                    if (x < 0 || x >= width) continue;
                    int index = x + y * width;
                    if (index < 0 || index >= depthNormals.Length) continue;
                    float depth = depthNormals[index].x * farPlane;

                    // Skip background
                    if (depth < farPlane - 1f && depth < closestDepth) closestDepth = depth;
                }
            }

            // If we found a closer object in the center region, use that
            if (closestDepth < farPlane - 1f) focusDistance = closestDepth;

            // Calculate focal length based on depth range in the scene
            float minDepth = farPlane;
            float maxDepth = nearPlane;

            // Sample every 8th pixel for performance
            for (int i = 0; i < depthNormals.Length; i += 8)
            {
                float depth = depthNormals[i].x * farPlane;
                if (depth < farPlane - 1f) // Skip background
                {
                    if (depth < minDepth) minDepth = depth;
                    if (depth > maxDepth) maxDepth = depth;
                }
            }

            // Calc depth range
            float depthRange = maxDepth - minDepth;
            float focalLength = math.max(depthRange * 0.3f, 5f);
            focalLength = math.min(focalLength, 100f);
            return (focusDistance, focalLength);
        }
    }
}
