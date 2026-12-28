//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Controls;
using Material.Icons;
using System.Collections.Generic;

namespace DivisionEngine.Editor
{
    /// <summary>One entity type offered by the editor's create menus.</summary>
    /// <param name="DisplayName">Label shown in the menu.</param>
    /// <param name="Icon">Glyph shown before the label.</param>
    /// <param name="Key">Entity type key accepted by <see cref="EditorUI.CreateEntityStatic"/>.</param>
    internal sealed record EntityCreationEntry(string DisplayName, MaterialIconKind Icon, string Key);

    /// <summary>One category of entity types offered by the editor's create menus.</summary>
    /// <param name="Title">Submenu label.</param>
    /// <param name="Icon">Glyph shown before the submenu label.</param>
    /// <param name="Entries">Entity types in this category.</param>
    /// <param name="StartsSection">Whether a separator is drawn before the category.</param>
    internal sealed record EntityCreationCategory(string Title, MaterialIconKind Icon,
        EntityCreationEntry[] Entries, bool StartsSection = false);

    /// <summary>
    /// The one list of entity types the editor can create. The World window's background
    /// context menu and the main window's Add menu both build their submenus from it, so
    /// the two surfaces cannot drift apart.
    /// </summary>
    internal static class EntityCreationCatalog
    {
        /// <summary>Every create category, in menu order.</summary>
        public static IReadOnlyList<EntityCreationCategory> Categories { get; } =
        [
            new("Lights", MaterialIconKind.Lightbulb,
            [
                new("Directional Light", MaterialIconKind.WeatherSunny, "directionalLight"),
                new("Point Light", MaterialIconKind.LightbulbOn, "pointLight"),
                new("Area Light", MaterialIconKind.CeilingLight, "areaLight"),
            ]),
            new("Scene", MaterialIconKind.Grass,
            [
                new("Environment", MaterialIconKind.Grass, "environment"),
                new("Camera", MaterialIconKind.Camera, "camera"),
            ]),
            new("SDF Primitives", MaterialIconKind.Shape,
            [
                new("Sphere", MaterialIconKind.Circle, "sphere"),
                new("Box", MaterialIconKind.Square, "box"),
                new("Rounded Box", MaterialIconKind.SquareRounded, "roundedBox"),
                new("Donut", MaterialIconKind.CircleDouble, "torus"),
                new("Pyramid", MaterialIconKind.Pyramid, "pyramid"),
                new("Plane", MaterialIconKind.SquareOutline, "plane"),
                new("Cylinder", MaterialIconKind.Cylinder, "cylinder"),
                new("Capsule", MaterialIconKind.Capsule, "capsule"),
                new("Cone", MaterialIconKind.Cone, "cone"),
                new("Ellipsoid", MaterialIconKind.Ellipse, "ellipsoid"),
                new("Hex Prism", MaterialIconKind.Hexagon, "hexprism"),
                new("Link", MaterialIconKind.Link, "link"),
                new("Terrain", MaterialIconKind.Terrain, "terrain"),
            ], StartsSection: true),
            new("Fluid", MaterialIconKind.Fire,
            [
                new("Fluid Emitter", MaterialIconKind.Fire, "fluidEmitter"),
                new("Fluid Collider", MaterialIconKind.Shape, "fluidCollider"),
            ]),
            new("SDF Fractals", MaterialIconKind.Star,
            [
                new("Mandelbulb", MaterialIconKind.Star, "mandelbulb"),
                new("Menger Sponge", MaterialIconKind.Grain, "mengersponge"),
                new("Mandelbox", MaterialIconKind.Cube, "mandelbox"),
            ]),
            new("Audio", MaterialIconKind.VolumeHigh,
            [
                new("Audio Source", MaterialIconKind.VolumeHigh, "audioSource"),
                new("Audio Listener", MaterialIconKind.Headphones, "audioListener"),
            ], StartsSection: true),
        ];

        /// <summary>
        /// Builds a category submenu using the shared context-menu header layout.
        /// </summary>
        /// <param name="category">Category to build.</param>
        /// <returns>Populated submenu.</returns>
        public static MenuItem CreateCategoryMenu(EntityCreationCategory category)
        {
            List<MenuItem> items = [];
            foreach (EntityCreationEntry entry in category.Entries)
            {
                items.Add(EditorUI.CreateContextMenuItem(entry.DisplayName, entry.Icon,
                    () => EditorUI.CreateEntityStatic(entry.Key)));
            }
            return EditorUI.CreateSubmenu(category.Title, category.Icon, items);
        }
    }
}
