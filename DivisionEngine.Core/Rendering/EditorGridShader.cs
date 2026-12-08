//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering.ShaderUtilities;

namespace DivisionEngine.Rendering
{
    /// <summary>
    /// Draws the editor's semi-transparent grid as a screen-space overlay on SDF-rendered scenes.
    /// </summary>
    /// <remarks>
    /// The whole plane is drawn analytically in one full-screen dispatch: distance-to-line in
    /// plane space gives both the minor and the ten-cell major grids, the screen-space
    /// footprint from two neighbouring rays keeps every line about a pixel wide and drives
    /// the cell-size fades, and the SDF pass's depth buffer hides the part of the plane that
    /// is behind geometry. The handles system owns when it runs and which plane it uses.
    /// </remarks>
    [Shader]
    public struct EditorGridShader
    {
        /// <summary>Width of the target.</summary>
        public float width;

        /// <summary>Height of the target.</summary>
        public float height;

        /// <summary>Aspect ratio of the target.</summary>
        public float aspect;

        /// <summary>Camera screen distance.</summary>
        public float camScreenDist;

        /// <summary>Camera origin.</summary>
        public float3 cameraOrigin;

        /// <summary>Camera forward vector.</summary>
        public float3 camForward;

        /// <summary>Camera right vector.</summary>
        public float3 camRight;

        /// <summary>Camera up vector.</summary>
        public float3 camUp;

        /// <summary>Camera near plane.</summary>
        public float nearPlane;

        /// <summary>Camera far plane.</summary>
        public float farPlane;

        /// <summary>Plane to draw: 0 = XZ, 1 = XY, 2 = YZ.</summary>
        public int gridPlane;

        /// <summary>World-space size of one minor grid cell.</summary>
        public float cellSize;

        /// <summary>Overall opacity multiplier; 1 draws the designer colours unchanged.</summary>
        public float opacity;

        /// <summary>Depth and world normals written by the primary SDF pass (r = normalized depth).</summary>
        [ShaderResource] public Texture2D<float4> depthNormals;

        /// <summary>Render target.</summary>
        [ShaderResource] public RWTexture2D<float4> renderTexture;

        /// <summary>
        /// Camera ray for one pixel centre. Matches the primary SDF pass so the plane's
        /// depth compares directly against the scene depth.
        /// </summary>
        private float3 RayDirection(float2 pixel)
        {
            float2 uv = (pixel + new float2(0.5f, 0.5f)) / new float2(width, height) * 2f - 1f;
            return ShaderMath.GetCameraRayDirNew(aspect, uv, camScreenDist, camForward, camRight, camUp);
        }

        /// <summary>
        /// Intersects a camera ray with the grid plane through the world origin and returns
        /// the hit in plane coordinates (u, v), plus the distance along the ray.
        /// </summary>
        private bool PlaneHit(float3 rayDir, out float distance, out float u, out float v)
        {
            distance = 0f;
            u = 0f;
            v = 0f;

            float denominator;
            float originOffset;
            if (gridPlane == 0)
            {
                denominator = rayDir.y;
                originOffset = cameraOrigin.y;
            }
            else if (gridPlane == 1)
            {
                denominator = rayDir.z;
                originOffset = cameraOrigin.z;
            }
            else
            {
                denominator = rayDir.x;
                originOffset = cameraOrigin.x;
            }

            // Rays parallel to the plane never meet it (or meet it at infinity).
            if (math.abs(denominator) < 1e-5f) return false;

            distance = -originOffset / denominator;
            if (distance <= 0.01f) return false;

            float3 hitPoint = cameraOrigin + rayDir * distance;
            if (gridPlane == 0)
            {
                u = hitPoint.x;
                v = hitPoint.z;
            }
            else if (gridPlane == 1)
            {
                u = hitPoint.x;
                v = hitPoint.y;
            }
            else
            {
                u = hitPoint.y;
                v = hitPoint.z;
            }
            return true;
        }

        /// <summary>
        /// Antialiased coverage of one grid axis. <paramref name="coordinate"/> is in cell
        /// units and <paramref name="derivative"/> is the number of cell units one screen
        /// pixel spans, so the line width stays roughly constant on screen.
        /// </summary>
        private static float GridCoverage(float coordinate, float derivative)
        {
            // Signed distance to the nearest integer line, in [-0.5, 0.5] cell units.
            float nearest = coordinate - math.floor(coordinate + 0.5f);
            float lineDistance = math.abs(nearest);
            float pixel = math.max(derivative, 1e-6f);
            // Full coverage to 0.35 px, faded out by 1 px: a solid one-pixel line
            // that still antialiases instead of breaking into dots at shallow angles.
            return 1f - math.smoothstep(0.35f * pixel, pixel, lineDistance);
        }

        /// <summary>
        /// Axis line colours for a plane: u is the horizontal axis, v the vertical one.
        /// </summary>
        private static void AxisColors(int plane, out float3 uAxisColor, out float3 vAxisColor)
        {
            if (plane == 0)
            {
                uAxisColor = new float3(0.95f, 0.25f, 0.25f); // X
                vAxisColor = new float3(0.30f, 0.45f, 1f);    // Z
            }
            else if (plane == 1)
            {
                uAxisColor = new float3(0.95f, 0.25f, 0.25f); // X
                vAxisColor = new float3(0.30f, 0.85f, 0.35f); // Y
            }
            else
            {
                uAxisColor = new float3(0.30f, 0.85f, 0.35f); // Y
                vAxisColor = new float3(0.30f, 0.45f, 1f);    // Z
            }
        }

        /// <summary>Draws the grid over one texel per thread.</summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            // Trailing threads of the last 8x8 group fall outside the viewport.
            if (pixel.x >= width || pixel.y >= height) return;

            float3 rayDir = RayDirection(new float2(pixel.x, pixel.y));
            if (!PlaneHit(rayDir, out float distance, out float u, out float v)) return;

            // The primary SDF pass stores ray distance normalized by the depth range;
            // a zero (sky) means nothing occludes the plane there. A small relative bias
            // stops geometry lying exactly on the plane from z-fighting with it.
            float sceneDistance = depthNormals[pixel].r * (farPlane - nearPlane);
            if (sceneDistance > 1e-5f &&
                distance > sceneDistance + math.max(0.02f, sceneDistance * 0.002f))
                return;

            float spacing = math.max(cellSize, 1e-4f);
            float majorSpacing = spacing * 10f;

            // One pixel of plane-space distance, from the two neighbouring rays. The
            // direction perpendicular to the plane compresses the footprint at grazing
            // angles, which keeps lines from turning into a solid wash near the horizon.
            float footprintU = 2f * distance * camScreenDist / math.max(height, 1f);
            float footprintV = footprintU;
            float3 rayDirX = RayDirection(new float2(pixel.x + 1f, pixel.y));
            float3 rayDirY = RayDirection(new float2(pixel.x, pixel.y + 1f));
            if (PlaneHit(rayDirX, out float distanceX, out float uX, out float vX))
            {
                float du = uX - u;
                float dv = vX - v;
                footprintU = math.max(math.sqrt(du * du + dv * dv), 1e-6f);
            }
            if (PlaneHit(rayDirY, out float distanceY, out float uY, out float vY))
            {
                float du = uY - u;
                float dv = vY - v;
                footprintV = math.max(math.sqrt(du * du + dv * dv), 1e-6f);
            }

            // Cell-space footprint and how many pixels one cell covers.
            float2 minorDerivative = new float2(footprintU / spacing, footprintV / spacing);
            float minorCellPixels = 1f / math.max(math.max(minorDerivative.x, minorDerivative.y), 1e-6f);
            float2 majorDerivative = new float2(minorDerivative.x / 10f, minorDerivative.y / 10f);
            float majorCellPixels = minorCellPixels * 10f;

            // Fade the grid out with distance and drop each level once its cells shrink
            // towards a pixel (otherwise the far plane turns into aliasing noise).
            float distanceFade = 1f - math.smoothstep(spacing * 50f, spacing * 140f, distance);
            float minorFade = distanceFade * math.smoothstep(6f, 14f, minorCellPixels);
            float majorFade = distanceFade * math.smoothstep(3f, 9f, majorCellPixels);

            // A pixel lights up when it is near a line in either plane axis, so combine
            // the two axes with max (min would only light the intersections).
            float minor = math.max(
                GridCoverage(u / spacing, minorDerivative.x),
                GridCoverage(v / spacing, minorDerivative.y));
            float major = math.max(
                GridCoverage(u / majorSpacing, majorDerivative.x),
                GridCoverage(v / majorSpacing, majorDerivative.y));

            AxisColors(gridPlane, out float3 uAxisColor, out float3 vAxisColor);

            // Axis lines are constant width in pixels and brighter than the regular grid.
            float uAxisPixels = math.abs(v) / math.max(footprintV, 1e-6f);
            float vAxisPixels = math.abs(u) / math.max(footprintU, 1e-6f);
            float uAxis = (1f - math.smoothstep(0.4f, 1.1f, uAxisPixels)) * distanceFade;
            float vAxis = (1f - math.smoothstep(0.4f, 1.1f, vAxisPixels)) * distanceFade;

            float4 existingColor = renderTexture[pixel];
            float3 finalColor = existingColor.xyz;

            // Pick the line colour against the current background so the grid stays
            // readable on a dark scene and on the bright default sky/ground.
            float backgroundLuminance = math.dot(finalColor,
                new float3(0.299f, 0.587f, 0.114f));
            float3 minorColor;
            float3 majorColor;
            if (backgroundLuminance > 0.45f)
            {
                minorColor = new float3(0.24f, 0.25f, 0.27f);
                majorColor = new float3(0.14f, 0.15f, 0.17f);
            }
            else
            {
                minorColor = new float3(0.70f, 0.72f, 0.76f);
                majorColor = new float3(0.86f, 0.88f, 0.92f);
            }

            finalColor = math.lerp(finalColor, minorColor,
                minor * minorFade * 0.32f * opacity);
            finalColor = math.lerp(finalColor, majorColor,
                major * majorFade * 0.50f * opacity);
            finalColor = math.lerp(finalColor, uAxisColor, uAxis * 0.85f * opacity);
            finalColor = math.lerp(finalColor, vAxisColor, vAxis * 0.85f * opacity);
            renderTexture[pixel] = new float4(finalColor, existingColor.w);
        }
    }
}
