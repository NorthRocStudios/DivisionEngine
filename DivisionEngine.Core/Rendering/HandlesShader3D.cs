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
    /// Renders editor transformation handles as screen-space overlays on SDF-rendered scenes.
    /// Draws colored axis lines and a center circle without raymarching.
    /// </summary>
    [Shader]
    public struct EditorHandleShader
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

        /// <summary>World position of the handles.</summary>
        public float3 handlePosition;

        /// <summary>Screen-space scale multiplier for the handles.</summary>
        public float handleScale;

        /// <summary>ID of the currently hovered handle (0 = none).</summary>
        public uint hoveredHandle;

        /// <summary>Number of SDF bounding boxes to draw (0 disables the overlay).</summary>
        public int boundingBoxCount;

        /// <summary>1 to draw the selected object's transform handles, 0 for boxes only.</summary>
        public int drawHandles;

        /// <summary>
        /// All SDF objects. The overlay derives editor AABBs from primitive parameters (or
        /// falls back to the culling sphere); the runtime <c>bounds</c> itself is a sphere.
        /// </summary>
        [ShaderResource] public StructuredBuffer<SDFObjectDTO> sdfObjects;

        /// <summary>
        /// World-space DSDF AABB records. Certified instances use leaf-bound lobes
        /// (addressed by <c>dsdfLeafBoundOffset</c>/<c>dsdfLeafBoundCount</c>); uncertified
        /// instances with conservative sub-bounds use whole-object cells appended to the
        /// same table (addressed by <c>dsdfSubBoundOffset</c>/<c>dsdfSubBoundCount</c>).
        /// </summary>
        [ShaderResource] public StructuredBuffer<DsdfLeafBound> dsdfLeafBounds;

        /// <summary>Terrain metadata, used to draw the fixed-terrain bounding box.</summary>
        [ShaderResource] public StructuredBuffer<TerrainDTO> terrainMetadata;

        /// <summary>Render target.</summary>
        [ShaderResource] public RWTexture2D<float4> renderTexture;

        /// <summary>Per-pixel handle ID buffer.</summary>
        [ShaderResource] public RWBuffer<uint> handleIdBuffer;

        private const int ROTATION_RING_SEGMENTS = 48;

        /// <summary>
        /// Projects a 3D world position to 2D screen pixel coordinates.
        /// </summary>
        private float3 WorldToScreen(float3 worldPos)
        {
            float3 relativePos = worldPos - cameraOrigin;

            float camX = math.dot(relativePos, camRight);
            float camY = math.dot(relativePos, camUp);
            float camZ = math.dot(relativePos, camForward);

            if (camZ <= 0.001f) return new float3(-1, -1, -1);

            float2 uv = new float2(camX / camZ / camScreenDist, camY / camZ / camScreenDist);
            uv.x = uv.x / aspect;

            float screenX = (uv.x * 0.5f + 0.5f) * width;
            float screenY = (uv.y * 0.5f + 0.5f) * height;
            return new float3(screenX, screenY, camZ);
        }

        /// <summary>
        /// Returns the signed distance to a line segment.
        /// </summary>
        private static float LineSegmentSDF(float2 p, float2 a, float2 b)
        {
            float2 pa = p - a;
            float2 ba = b - a;
            float h = math.saturate(math.dot(pa, ba) / math.dot(ba, ba));
            return math.length(pa - ba * h);
        }

        /// <summary>
        /// Returns the signed distance to a circle.
        /// </summary>
        private static float CircleOutlineSDF(float2 p, float2 center, float radius, float thickness)
        {
            float d = math.length(p - center) - radius;
            if (d < 0) return float.MaxValue;
            return d - thickness;
        }

        /// <summary>
        /// Returns the signed distance to a square (axis-aligned rectangle).
        /// </summary>
        private static float SquareSDF(float2 p, float2 center, float size, float thickness)
        {
            float2 halfSize = new float2(size * 0.5f, size * 0.5f);
            float2 d = math.abs(p - center) - halfSize;
            float distToSquare = math.max(d.x, d.y);
            if (distToSquare < 0) return float.MaxValue;
            return distToSquare - thickness;
        }

        /// <summary>
        /// Returns the final color of a handle SDF.
        /// </summary>
        private static float3 DrawSDF(float distance, float thickness, float3 color, float3 currentColor, bool isHovered)
        {
            float alpha = math.saturate(1.0f - math.abs(distance) / thickness);
            if (isHovered)
            {
                alpha = math.saturate(alpha * 1.2f);
                color *= 1.5f;
            }
            return math.lerp(currentColor, color, alpha);
        }

        private float RotationRingDistance(float2 pixelUV, float3 center, float3 planeU, float3 planeV, float radius)
        {
            float minDist = float.MaxValue;
            float3 prevWorld = center + planeU * radius;
            float3 prevScreen = WorldToScreen(prevWorld);
            for (int i = 1; i <= ROTATION_RING_SEGMENTS; i++)
            {
                float angle = i / (float)ROTATION_RING_SEGMENTS * 6.28318530718f;
                float3 dir = math.cos(angle) * planeU + math.sin(angle) * planeV;
                float3 curWorld = center + dir * radius;
                float3 curScreen = WorldToScreen(curWorld);

                float d = LineSegmentSDF(pixelUV, prevScreen.xy, curScreen.xy);
                if (d < minDist) minDist = d;
                prevScreen = curScreen;
            }
            return minDist;
        }

        /// <summary>
        /// Local-space axis-aligned bounds of one SDF primitive.
        /// </summary>
        /// <remarks>
        /// The renderer's <c>bounds.w</c> is a bounding-sphere radius used for culling; drawing
        /// a cube of that radius makes a 2000-unit-wide thin glass slab look like a 3000-unit
        /// cube. This derives the actual extents from the primitive parameters instead.
        /// Types without parameter extents (pyramid, cone, ellipsoid, fractals, …) fall
        /// back to a cube of the culling radius; the editor box is a visual aid and is never
        /// used as a runtime bound. DSDF is drawn separately from its per-leaf bound lobes
        /// (see DrawBoundingBoxes); the old local-radius fallback was wrong for it.
        /// </remarks>
        private static void LocalBounds(SDFObjectDTO obj, out float3 center, out float3 halfExtent)
        {
            center = new float3(0f);
            halfExtent = new float3(math.max(obj.bounds.w, 0.001f));
            float4 p = obj.parameters;

            if (obj.type == 0) halfExtent = new float3(p.x);                       // sphere
            else if (obj.type == 1) halfExtent = math.max(p.xyz, new float3(0.001f)); // box: half extents
            else if (obj.type == 2) halfExtent = math.max(p.xyz, new float3(0.001f)); // rounded box: size is the outer half extent
            else if (obj.type == 3) halfExtent = new float3(p.x + p.y, p.y, p.x + p.y); // torus (R, r)
            else if (obj.type == 6) halfExtent = new float3(p.x, p.y, p.x);        // cylinder (radius, half height)
            else if (obj.type == 7)                                          // capsule: segment 0..h, radius r
            {
                center = new float3(0f, p.y * 0.5f, 0f);
                halfExtent = new float3(p.x, p.y * 0.5f + p.x, p.x);
            }
        }

        /// <summary>
        /// Transforms a local AABB into a world AABB under the object's rotation and scale.
        /// </summary>
        private static void WorldBounds(SDFObjectDTO obj, out float3 center, out float3 halfExtent)
        {
            // Repeated objects have a widened culling sphere covering every copy; the
            // base primitive extents would draw only one cell. Infinite repetition is
            // filtered out by DrawBoundingBoxes (1e9 radius).
            if (obj.repetitionParams.w > 0.5f)
            {
                center = obj.bounds.xyz;
                halfExtent = new float3(math.max(obj.bounds.w, 0.001f));
                return;
            }
            LocalBounds(obj, out float3 localCenter, out float3 localHalf);
            float3 invScale = new float3(
                math.max(obj.scaling.x, 1e-5f),
                math.max(obj.scaling.y, 1e-5f),
                math.max(obj.scaling.z, 1e-5f));
            float3 scaledCenter = localCenter / invScale;
            float3 scaledHalf = localHalf / invScale;

            float3 ex = ShaderMath.RotateVector(new float3(scaledHalf.x, 0f, 0f), obj.rotation);
            float3 ey = ShaderMath.RotateVector(new float3(0f, scaledHalf.y, 0f), obj.rotation);
            float3 ez = ShaderMath.RotateVector(new float3(0f, 0f, scaledHalf.z), obj.rotation);
            halfExtent = math.abs(ex) + math.abs(ey) + math.abs(ez);
            center = obj.position + ShaderMath.RotateVector(scaledCenter, obj.rotation);
        }

        /// <summary>
        /// Fixed-terrain axis-aligned bounding box. Infinite terrain has no finite box and is
        /// skipped; the Terrain Traversal Grid debug view is where DDA cells are visualized.
        /// Only unrotated, positive-uniformly scaled terrain with valid fixed bounds is drawn.
        /// </summary>
        private float3 DrawTerrainBounds(float2 pixel, SDFObjectDTO obj, float3 currentColor)
        {
            if (obj.terrainDataIndex < 0 || obj.terrainDataIndex >= terrainMetadata.Length)
                return currentColor;
            TerrainDTO meta = terrainMetadata[obj.terrainDataIndex];
            if (meta.worldSpace != 0 || meta.boundsParams.y < 0.5f || meta.grassEnabled == 1)
                return currentColor;
            if (math.abs(obj.rotation.x) + math.abs(obj.rotation.y) + math.abs(obj.rotation.z) > 1e-4f)
                return currentColor;
            float3 s = obj.scaling;
            if (s.x <= 0f || s.y <= 0f || s.z <= 0f) return currentColor;
            float smallest = math.min(s.x, math.min(s.y, s.z));
            float largest = math.max(s.x, math.max(s.y, s.z));
            if (largest > smallest * 1.02f) return currentColor;

            const float EDGE_THICKNESS = 1.25f;
            float3 boundsColor = new float3(0.25f, 0.85f, 1f);
            float scale = s.x;
            float3 mn = obj.position + new float3(-meta.size, meta.heightFloor, -meta.size) * scale;
            float3 mx = obj.position + new float3(meta.size, meta.boundsParams.x, meta.size) * scale;
            float d = BoxEdgeDistance(pixel, mn, mx);
            if (d <= EDGE_THICKNESS)
                currentColor = math.lerp(currentColor, boundsColor,
                    math.saturate(1f - d / EDGE_THICKNESS));
            return currentColor;
        }

        /// <summary>
        /// Draws every SDF's bounding box as a screen-space wireframe cube.
        /// </summary>
        /// <remarks>
        /// The boxes are derived from each primitive's parameters and the object transform,
        /// then clipped per edge against the near plane. Infinite planes and primitives with
        /// an unbounded extent are skipped: a box around the whole world is noise, not a
        /// handle. Terrains draw their fixed AABB only; infinite terrain is skipped and its
        /// DDA cells live in the Terrain Traversal Grid debug view instead. Drawn before the
        /// selected object's transform handles so those stay on top.
        /// </remarks>
        private float3 DrawBoundingBoxes(float2 pixel, float3 currentColor)
        {
            const float THICKNESS = 1.25f;
            float3 boxColor = new float3(0.25f, 0.85f, 1f);

            for (int i = 0; i < boundingBoxCount; i++)
            {
                SDFObjectDTO obj = sdfObjects[i];
                if (obj.type == 5) continue; // infinite plane
                if (obj.type == 9)
                {
                    currentColor = DrawTerrainBounds(pixel, obj, currentColor);
                    continue;
                }
                if (!IsFinite(obj.bounds.xyz) || !IsFinite(obj.bounds.w)) continue;

                if (obj.type == 16)
                {
                    // DSDF: certified programs expose per-leaf AABB lobes; uncertified
                    // programs with sub-bounds expose conservative whole-object cells. Both
                    // live in dsdfLeafBounds, so draw every cell/lobe cyan and the union
                    // envelope amber. With neither (sub-bounds disabled or unsupported),
                    // fall back to the gray culling-sphere box.
                    int boundOffset = -1;
                    int boundCount = 0;
                    if (obj.dsdfLeafBoundCount > 0 && obj.dsdfLeafBoundOffset >= 0 &&
                        obj.dsdfLeafBoundOffset + obj.dsdfLeafBoundCount <= (int)dsdfLeafBounds.Length)
                    {
                        boundOffset = obj.dsdfLeafBoundOffset;
                        boundCount = obj.dsdfLeafBoundCount;
                    }
                    else if (obj.dsdfSubBoundCount > 0 && obj.dsdfSubBoundOffset >= 0 &&
                        obj.dsdfSubBoundOffset + obj.dsdfSubBoundCount <= (int)dsdfLeafBounds.Length)
                    {
                        boundOffset = obj.dsdfSubBoundOffset;
                        boundCount = obj.dsdfSubBoundCount;
                    }

                    if (boundCount > 0)
                    {
                        float3 unionMin = new float3(1e30f);
                        float3 unionMax = new float3(-1e30f);
                        for (int k = 0; k < boundCount; k++)
                        {
                            DsdfLeafBound leaf = dsdfLeafBounds[boundOffset + k];
                            if (!IsFinite(leaf.Min.xyz) || !IsFinite(leaf.Max.xyz)) continue;
                            float ld = BoxEdgeDistance(pixel, leaf.Min.xyz, leaf.Max.xyz);
                            if (ld <= THICKNESS)
                                currentColor = math.lerp(currentColor, boxColor,
                                    math.saturate(1f - ld / THICKNESS));
                            unionMin = math.min(unionMin, leaf.Min.xyz);
                            unionMax = math.max(unionMax, leaf.Max.xyz);
                        }
                        const float UNION_THICKNESS = 1.75f;
                        float ud = BoxEdgeDistance(pixel, unionMin, unionMax);
                        if (ud <= UNION_THICKNESS)
                            currentColor = math.lerp(currentColor, new float3(1f, 0.72f, 0.2f),
                                math.saturate(1f - ud / UNION_THICKNESS));
                    }
                    else if (obj.bounds.w <= 1e7f)
                    {
                        float3 sMin = obj.bounds.xyz - new float3(obj.bounds.w);
                        float3 sMax = obj.bounds.xyz + new float3(obj.bounds.w);
                        float sd = BoxEdgeDistance(pixel, sMin, sMax);
                        if (sd <= THICKNESS)
                            currentColor = math.lerp(currentColor,
                                new float3(0.55f, 0.6f, 0.65f),
                                math.saturate(1f - sd / THICKNESS));
                    }
                    continue;
                }

                WorldBounds(obj, out float3 center, out float3 halfSize);
                if (!IsFinite(center) || !IsFinite(halfSize)) continue;
                if (halfSize.x + halfSize.y + halfSize.z > 3e7f) continue;

                float distance = BoxEdgeDistance(pixel, center - halfSize, center + halfSize);
                if (distance <= THICKNESS)
                {
                    float alpha = math.saturate(1f - distance / THICKNESS);
                    currentColor = math.lerp(currentColor, boxColor, alpha);
                }
            }
            return currentColor;
        }

        /// <summary>
        /// Screen-space distance to one world-space AABB's wireframe edges. Edges that
        /// cross behind the camera are skipped rather than wrapped across the screen.
        /// </summary>
        private float BoxEdgeDistance(float2 pixel, float3 boxMin, float3 boxMax)
        {
            float3 c000 = WorldToScreen(new float3(boxMin.x, boxMin.y, boxMin.z));
            float3 c100 = WorldToScreen(new float3(boxMax.x, boxMin.y, boxMin.z));
            float3 c110 = WorldToScreen(new float3(boxMax.x, boxMax.y, boxMin.z));
            float3 c010 = WorldToScreen(new float3(boxMin.x, boxMax.y, boxMin.z));
            float3 c001 = WorldToScreen(new float3(boxMin.x, boxMin.y, boxMax.z));
            float3 c101 = WorldToScreen(new float3(boxMax.x, boxMin.y, boxMax.z));
            float3 c111 = WorldToScreen(new float3(boxMax.x, boxMax.y, boxMax.z));
            float3 c011 = WorldToScreen(new float3(boxMin.x, boxMax.y, boxMax.z));

            float distance = float.MaxValue;
            if (AllInFront(c000, c100)) distance = math.min(distance, LineSegmentSDF(pixel, c000.xy, c100.xy));
            if (AllInFront(c100, c110)) distance = math.min(distance, LineSegmentSDF(pixel, c100.xy, c110.xy));
            if (AllInFront(c110, c010)) distance = math.min(distance, LineSegmentSDF(pixel, c110.xy, c010.xy));
            if (AllInFront(c010, c000)) distance = math.min(distance, LineSegmentSDF(pixel, c010.xy, c000.xy));
            if (AllInFront(c001, c101)) distance = math.min(distance, LineSegmentSDF(pixel, c001.xy, c101.xy));
            if (AllInFront(c101, c111)) distance = math.min(distance, LineSegmentSDF(pixel, c101.xy, c111.xy));
            if (AllInFront(c111, c011)) distance = math.min(distance, LineSegmentSDF(pixel, c111.xy, c011.xy));
            if (AllInFront(c011, c001)) distance = math.min(distance, LineSegmentSDF(pixel, c011.xy, c001.xy));
            if (AllInFront(c000, c001)) distance = math.min(distance, LineSegmentSDF(pixel, c000.xy, c001.xy));
            if (AllInFront(c100, c101)) distance = math.min(distance, LineSegmentSDF(pixel, c100.xy, c101.xy));
            if (AllInFront(c110, c111)) distance = math.min(distance, LineSegmentSDF(pixel, c110.xy, c111.xy));
            if (AllInFront(c010, c011)) distance = math.min(distance, LineSegmentSDF(pixel, c010.xy, c011.xy));
            return distance;
        }

        private static bool AllInFront(float3 a, float3 b)
        {
            return a.z > 0.001f && b.z > 0.001f;
        }

        private static bool IsFinite(float value)
        {
            // NaN fails both comparisons, so this also rejects non-finite values and avoids
            // the self-comparison warning the other shaders carry.
            return value < 1e30f && value > -1e30f;
        }

        private static bool IsFinite(float3 value)
        {
            return IsFinite(value.x) && IsFinite(value.y) && IsFinite(value.z);
        }

        /// <summary>Draws the handles over one texel per thread.</summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            // Trailing threads of the last 8x8 group fall outside the viewport; without this
            // guard their handle-ID writes land on the next scanline of the ID buffer.
            if (pixel.x >= width || pixel.y >= height) return;
            float2 uv = new float2(pixel.x, pixel.y);

            float4 existingColor = renderTexture[pixel];
            float3 finalColor = existingColor.xyz;
            if (boundingBoxCount > 0)
                finalColor = DrawBoundingBoxes(uv, finalColor);
            if (drawHandles == 0)
            {
                handleIdBuffer[pixel.x + pixel.y * (int)width] = 0;
                renderTexture[pixel] = new float4(finalColor, existingColor.w);
                return;
            }

            float cameraDist = math.distance(cameraOrigin, handlePosition);

            float axisLength = handleScale * cameraDist;
            float scaleHandlePosition = axisLength * 0.6f; // Position of scale square (60% along the axis)

            // Calculate end points in world space
            float3 xEnd = handlePosition + new float3(axisLength, 0, 0);
            float3 yEnd = handlePosition + new float3(0, axisLength, 0);
            float3 zEnd = handlePosition + new float3(0, 0, axisLength);

            // Scale handle positions in world space
            float3 xScale = handlePosition + new float3(scaleHandlePosition, 0, 0);
            float3 yScale = handlePosition + new float3(0, scaleHandlePosition, 0);
            float3 zScale = handlePosition + new float3(0, 0, scaleHandlePosition);

            // Project main points to screen
            float3 centerScreen = WorldToScreen(handlePosition);
            float3 xEndScreen = WorldToScreen(xEnd);
            float3 yEndScreen = WorldToScreen(yEnd);
            float3 zEndScreen = WorldToScreen(zEnd);

            // Project scale handle positions to screen
            float3 xScaleScreen = WorldToScreen(xScale);
            float3 yScaleScreen = WorldToScreen(yScale);
            float3 zScaleScreen = WorldToScreen(zScale);

            if (centerScreen.z < 0)
            {
                // The selected object's handles are behind the camera, but its bounding
                // boxes (drawn above) may still be on screen.
                handleIdBuffer[pixel.x + pixel.y * (int)width] = 0;
                renderTexture[pixel] = new float4(finalColor, existingColor.w);
                return;
            }

            // Calculate screen-space arrow directions
            float2 xDir = math.normalize(xEndScreen.xy - centerScreen.xy);
            float2 yDir = math.normalize(yEndScreen.xy - centerScreen.xy);
            float2 zDir = math.normalize(zEndScreen.xy - centerScreen.xy);

            // Perpendicular directions for arrow wings
            float2 xPerp = new float2(-xDir.y, xDir.x);
            float2 yPerp = new float2(-yDir.y, yDir.x);
            float2 zPerp = new float2(-zDir.y, zDir.x);

            // Arrow wing endpoints
            float arrowSize = 12f;
            float2 xArrow1 = xEndScreen.xy - xDir * arrowSize * 0.8f + xPerp * arrowSize * 0.5f;
            float2 xArrow2 = xEndScreen.xy - xDir * arrowSize * 0.8f - xPerp * arrowSize * 0.5f;
            float2 yArrow1 = yEndScreen.xy - yDir * arrowSize * 0.8f + yPerp * arrowSize * 0.5f;
            float2 yArrow2 = yEndScreen.xy - yDir * arrowSize * 0.8f - yPerp * arrowSize * 0.5f;
            float2 zArrow1 = zEndScreen.xy - zDir * arrowSize * 0.8f + zPerp * arrowSize * 0.5f;
            float2 zArrow2 = zEndScreen.xy - zDir * arrowSize * 0.8f - zPerp * arrowSize * 0.5f;

            float lineThickness = 1.5f;
            float hoveredLineThickness = 3f;
            float circleRadius = 2f;
            float circleThickness = 1.5f;
            float squareSize = 4f; // Screen-space pixel size for scale squares

            // Use thicker lines when hovered
            float xThickness = (hoveredHandle == 1) ? hoveredLineThickness : lineThickness;
            float yThickness = (hoveredHandle == 2) ? hoveredLineThickness : lineThickness;
            float zThickness = (hoveredHandle == 3) ? hoveredLineThickness : lineThickness;
            float xScaleThickness = (hoveredHandle == 5) ? hoveredLineThickness : lineThickness;
            float yScaleThickness = (hoveredHandle == 6) ? hoveredLineThickness : lineThickness;
            float zScaleThickness = (hoveredHandle == 7) ? hoveredLineThickness : lineThickness;
            float circleThicknessActual = (hoveredHandle == 4) ? hoveredLineThickness : circleThickness;

            // Main axis lines
            float distX = (xEndScreen.z > 0) ? LineSegmentSDF(uv, centerScreen.xy, xEndScreen.xy) : float.MaxValue;
            float distY = (yEndScreen.z > 0) ? LineSegmentSDF(uv, centerScreen.xy, yEndScreen.xy) : float.MaxValue;
            float distZ = (zEndScreen.z > 0) ? LineSegmentSDF(uv, centerScreen.xy, zEndScreen.xy) : float.MaxValue;

            // Arrow lines
            float distXArrow1 = (xEndScreen.z > 0) ? LineSegmentSDF(uv, xEndScreen.xy, xArrow1) : float.MaxValue;
            float distXArrow2 = (xEndScreen.z > 0) ? LineSegmentSDF(uv, xEndScreen.xy, xArrow2) : float.MaxValue;
            float distYArrow1 = (yEndScreen.z > 0) ? LineSegmentSDF(uv, yEndScreen.xy, yArrow1) : float.MaxValue;
            float distYArrow2 = (yEndScreen.z > 0) ? LineSegmentSDF(uv, yEndScreen.xy, yArrow2) : float.MaxValue;
            float distZArrow1 = (zEndScreen.z > 0) ? LineSegmentSDF(uv, zEndScreen.xy, zArrow1) : float.MaxValue;
            float distZArrow2 = (zEndScreen.z > 0) ? LineSegmentSDF(uv, zEndScreen.xy, zArrow2) : float.MaxValue;

            // Scale squares
            float distXScale = (xScaleScreen.z > 0) ? SquareSDF(uv, xScaleScreen.xy, squareSize, xScaleThickness) : float.MaxValue;
            float distYScale = (yScaleScreen.z > 0) ? SquareSDF(uv, yScaleScreen.xy, squareSize, yScaleThickness) : float.MaxValue;
            float distZScale = (zScaleScreen.z > 0) ? SquareSDF(uv, zScaleScreen.xy, squareSize, zScaleThickness) : float.MaxValue;

            // Rotation
            float rotRadius = axisLength * 1.333f;

            float3 xRingU = new float3(0, 1, 0), xRingV = new float3(0, 0, 1);
            float3 yRingU = new float3(0, 0, 1), yRingV = new float3(1, 0, 0);
            float3 zRingU = new float3(1, 0, 0), zRingV = new float3(0, 1, 0);

            float xRotThickness = (hoveredHandle == 8) ? hoveredLineThickness : lineThickness;
            float yRotThickness = (hoveredHandle == 9) ? hoveredLineThickness : lineThickness;
            float zRotThickness = (hoveredHandle == 10) ? hoveredLineThickness : lineThickness;

            float distXRing = RotationRingDistance(uv, handlePosition, xRingU, xRingV, rotRadius);
            float distYRing = RotationRingDistance(uv, handlePosition, yRingU, yRingV, rotRadius);
            float distZRing = RotationRingDistance(uv, handlePosition, zRingU, zRingV, rotRadius);

            float distCenterCircle = CircleOutlineSDF(uv, centerScreen.xy, circleRadius, circleThicknessActual);

            uint handleId = 0;

            // Check center circle first
            if (math.abs(distCenterCircle) <= circleThicknessActual)
            {
                handleId = 4;
                bool isHovered = hoveredHandle == 4;
                finalColor = DrawSDF(distCenterCircle, circleThicknessActual, new float3(1f, 1f, 1f), finalColor, isHovered);
            }
            // X Scale Square
            else if (math.abs(distXScale) <= xScaleThickness)
            {
                handleId = 5;
                bool isHovered = hoveredHandle == 5;
                finalColor = DrawSDF(distXScale, xScaleThickness, new float3(1f, 0.2f, 0.2f), finalColor, isHovered);
            }
            // Y Scale Square
            else if (math.abs(distYScale) <= yScaleThickness)
            {
                handleId = 6;
                bool isHovered = hoveredHandle == 6;
                finalColor = DrawSDF(distYScale, yScaleThickness, new float3(0.2f, 1f, 0.2f), finalColor, isHovered);
            }
            // Z Scale Square
            else if (math.abs(distZScale) <= zScaleThickness)
            {
                handleId = 7;
                bool isHovered = hoveredHandle == 7;
                finalColor = DrawSDF(distZScale, zScaleThickness, new float3(0.2f, 0.6f, 1f), finalColor, isHovered);
            }
            // X Rotation Ring
            else if (distXRing <= xRotThickness)
            {
                handleId = 8;
                bool isHovered = hoveredHandle == 8;
                finalColor = DrawSDF(distXRing, xRotThickness, new float3(1f, 0.2f, 0.2f), finalColor, isHovered);
            }
            // Y Rotation Ring
            else if (distYRing <= yRotThickness)
            {
                handleId = 9;
                bool isHovered = hoveredHandle == 9;
                finalColor = DrawSDF(distYRing, yRotThickness, new float3(0.2f, 1f, 0.2f), finalColor, isHovered);
            }
            // Z Rotation Ring
            else if (distZRing <= zRotThickness)
            {
                handleId = 10;
                bool isHovered = hoveredHandle == 10;
                finalColor = DrawSDF(distZRing, zRotThickness, new float3(0.2f, 0.4f, 1f), finalColor, isHovered);
            }
            // X axis
            else if (distX <= xThickness || distXArrow1 <= xThickness || distXArrow2 <= xThickness)
            {
                handleId = 1;
                bool isHovered = hoveredHandle == 1;
                if (distX <= xThickness)
                    finalColor = DrawSDF(distX, xThickness, new float3(1f, 0.2f, 0.2f), finalColor, isHovered);
                if (distXArrow1 <= xThickness)
                    finalColor = DrawSDF(distXArrow1, xThickness, new float3(1f, 0.2f, 0.2f), finalColor, isHovered);
                if (distXArrow2 <= xThickness)
                    finalColor = DrawSDF(distXArrow2, xThickness, new float3(1f, 0.2f, 0.2f), finalColor, isHovered);
            }
            // Y axis
            else if (distY <= yThickness || distYArrow1 <= yThickness || distYArrow2 <= yThickness)
            {
                handleId = 2;
                bool isHovered = hoveredHandle == 2;
                if (distY <= yThickness)
                    finalColor = DrawSDF(distY, yThickness, new float3(0.2f, 1f, 0.2f), finalColor, isHovered);
                if (distYArrow1 <= yThickness)
                    finalColor = DrawSDF(distYArrow1, yThickness, new float3(0.2f, 1f, 0.2f), finalColor, isHovered);
                if (distYArrow2 <= yThickness)
                    finalColor = DrawSDF(distYArrow2, yThickness, new float3(0.2f, 1f, 0.2f), finalColor, isHovered);
            }
            // Z axis
            else if (distZ <= zThickness || distZArrow1 <= zThickness || distZArrow2 <= zThickness)
            {
                handleId = 3;
                bool isHovered = hoveredHandle == 3;
                if (distZ <= zThickness)
                    finalColor = DrawSDF(distZ, zThickness, new float3(0.2f, 0.4f, 1f), finalColor, isHovered);
                if (distZArrow1 <= zThickness)
                    finalColor = DrawSDF(distZArrow1, zThickness, new float3(0.2f, 0.4f, 1f), finalColor, isHovered);
                if (distZArrow2 <= zThickness)
                    finalColor = DrawSDF(distZArrow2, zThickness, new float3(0.2f, 0.4f, 1f), finalColor, isHovered);
            }

            handleIdBuffer[pixel.x + pixel.y * (int)width] = handleId;
            renderTexture[pixel] = new float4(finalColor, existingColor.w);
        }
    }
}
