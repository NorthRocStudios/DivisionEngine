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
    /// State for the editor grid. World-space SDF bounds and transform handles are drawn
    /// analytically by <see cref="HandlesShader3D"/>; this type only controls the grid overlay.
    /// </summary>
    public static class Handles
    {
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
