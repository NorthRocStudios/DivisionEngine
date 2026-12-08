//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Rendering
{
    /// <summary>
    /// API for drawing editor handles and shapes in world space.
    /// </summary>
    /// <remarks>
    /// The editor grid belongs to this system too: <see cref="ShowGrid"/> and
    /// <see cref="GridPlane"/> select a semi-transparent plane grid, which the
    /// renderer draws as part of the handles overlay (one analytic pass, not one
    /// line shape per gridline).
    /// </remarks>
    public static class Handles
    {
        private static readonly Dictionary<uint, HandleShape> shapesToDraw = [];
        private static uint nextShapeId = 1000;

        /// <summary>
        /// Whether the editor gridlines should be drawn. Only the editor turns this
        /// on, so player builds never show the grid.
        /// </summary>
        public static bool ShowGrid { get; set; }

        /// <summary>
        /// Plane the editor gridlines are drawn on.
        /// </summary>
        public static GridPlane GridPlane { get; set; } = GridPlane.XZ;

        /// <summary>
        /// World-space size of one minor grid cell.
        /// </summary>
        public static float GridCellSize { get; set; } = 1f;

        public static void DrawBounds(uint entityId, float3 center, float3 size, float3 color, float thickness = 2.0f)
        {
            float3 halfSize = size * 0.5f;
            float3 min = center - halfSize;
            float3 max = center + halfSize;

            // Define the 12 edges of the bounding box
            var edges = new[]
            {
                // Bottom edges
                (new float3(min.x, min.y, min.z), new float3(max.x, min.y, min.z)),
                (new float3(max.x, min.y, min.z), new float3(max.x, min.y, max.z)),
                (new float3(max.x, min.y, max.z), new float3(min.x, min.y, max.z)),
                (new float3(min.x, min.y, max.z), new float3(min.x, min.y, min.z)),
                // Top edges
                (new float3(min.x, max.y, min.z), new float3(max.x, max.y, min.z)),
                (new float3(max.x, max.y, min.z), new float3(max.x, max.y, max.z)),
                (new float3(max.x, max.y, max.z), new float3(min.x, max.y, max.z)),
                (new float3(min.x, max.y, max.z), new float3(min.x, max.y, min.z)),
                // Vertical edges
                (new float3(min.x, min.y, min.z), new float3(min.x, max.y, min.z)),
                (new float3(max.x, min.y, min.z), new float3(max.x, max.y, min.z)),
                (new float3(max.x, min.y, max.z), new float3(max.x, max.y, max.z)),
                (new float3(min.x, min.y, max.z), new float3(min.x, max.y, max.z))
            };

            uint shapeId = nextShapeId++;
            foreach (var edge in edges)
            {
                shapesToDraw[shapeId] = new HandleShape
                {
                    Type = (uint)ShapeType.Line,
                    Start = edge.Item1,
                    End = edge.Item2,
                    Color = color,
                    Thickness = thickness,
                    EntityId = entityId,
                };
                shapeId++;
            }
        }

        public static void DrawLine(uint entityId, float3 start, float3 end, float3 color, float thickness = 2.0f)
        {
            uint shapeId = nextShapeId++;
            shapesToDraw[shapeId] = new HandleShape
            {
                Type = (uint)ShapeType.Line,
                Start = start,
                End = end,
                Color = color,
                Thickness = thickness,
                EntityId = entityId,
            };
        }

        public static void DrawWireCircle(uint entityId, float3 center, float radius, float3 color, float thickness = 2.0f)
        {
            uint shapeId = nextShapeId++;
            shapesToDraw[shapeId] = new HandleShape
            {
                Type = (uint)ShapeType.Circle,
                Center = center,
                Radius = radius,
                Color = color,
                Thickness = thickness,
                EntityId = entityId,
            };
        }

        public static void DrawWireSphere(uint entityId, float3 center, float radius, float3 color, float thickness = 2.0f)
        {
            // Draw 3 circles for sphere (XY, XZ, YZ planes)
            DrawWireCircle(entityId, center, radius, color, thickness);

            uint shapeId = nextShapeId++;
            shapesToDraw[shapeId] = new HandleShape
            {
                Type = (uint)ShapeType.CircleXZ,
                Center = center,
                Radius = radius,
                Color = color,
                Thickness = thickness,
                EntityId = entityId,
            };

            shapeId = nextShapeId++;
            shapesToDraw[shapeId] = new HandleShape
            {
                Type = (uint)ShapeType.CircleYZ,
                Center = center,
                Radius = radius,
                Color = color,
                Thickness = thickness,
                EntityId = entityId,
            };
        }

        /// <summary>
        /// Enables the editor grid on the given plane.
        /// </summary>
        public static void DrawGrid(GridPlane plane)
        {
            GridPlane = plane;
            ShowGrid = true;
        }

        /// <summary>
        /// Disables the editor grid.
        /// </summary>
        public static void HideGrid() => ShowGrid = false;

        public static void Clear()
        {
            shapesToDraw.Clear();
        }

        internal static Dictionary<uint, HandleShape> GetShapes() => shapesToDraw;
    }

    public struct HandleShape
    {
        public uint Type;
        public float3 Start;
        public float3 End;
        public float3 Center;
        public float Radius;
        public float3 Color;
        public float Thickness;
        public uint EntityId;
    }

    public enum ShapeType : uint
    {
        Line = 0,
        Circle = 1,
        CircleXZ = 2,
        CircleYZ = 3,
    }

    /// <summary>
    /// Plane the editor grid is drawn on. The grid always passes through the world
    /// origin; the plane names the two axes that span it.
    /// </summary>
    public enum GridPlane
    {
        /// <summary>Ground plane: X across, Z towards the camera.</summary>
        XZ = 0,

        /// <summary>Front plane: X across, Y up.</summary>
        XY = 1,

        /// <summary>Side plane: Y up, Z towards the camera.</summary>
        YZ = 2,
    }
}
