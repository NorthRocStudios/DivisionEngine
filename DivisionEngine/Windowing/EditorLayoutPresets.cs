//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Editor.ViewModels;
using DivisionEngine.Projects;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DivisionEngine.Editor.Windowing
{
    /// <summary>
    /// One of the built-in editor layouts offered under Main Menu -> Layouts.
    /// </summary>
    /// <remarks>Creates a preset.</remarks>
    /// <param name="id">Stable identifier used by tests and future key bindings.</param>
    /// <param name="name">Name shown in the Layouts menu.</param>
    /// <param name="description">Short explanation shown as the menu item's tooltip.</param>
    /// <param name="createLayout">Builds a fresh layout tree; every call returns new data.</param>
    /// <param name="startsSection">True when a separator belongs above this preset in the menu.</param>
    public sealed class EditorLayoutPreset(string id, string name, string description,
        Func<EditorLayoutData> createLayout, bool startsSection = false)
    {
        private readonly Func<EditorLayoutData> createLayout = createLayout;

        /// <summary>Stable identifier of the preset.</summary>
        public string Id { get; } = id;

        /// <summary>Name shown in the Layouts menu.</summary>
        public string Name { get; } = name;

        /// <summary>Short explanation shown as the menu item's tooltip.</summary>
        public string Description { get; } = description;

        /// <summary>True when a separator belongs above this preset in the menu.</summary>
        public bool StartsSection { get; } = startsSection;

        /// <summary>Builds a fresh, independently mutable layout tree.</summary>
        public EditorLayoutData Create() => createLayout();
    }

    /// <summary>
    /// The built-in layouts. Each one is expressed as a full dock tree rather than the
    /// old fixed left/centre/right/bottom strings, so presets can use any number of tab
    /// groups and split arrangements.
    /// </summary>
    public static class EditorLayoutPresets
    {
        // Window type names are derived from the view model classes so a rename cannot
        // silently leave a preset pointing at a window type that no longer exists.
        private static readonly string World = TypeName<WorldWindowViewModel>();
        private static readonly string Environment = TypeName<EnvironmentWindowViewModel>();
        private static readonly string Assets = TypeName<AssetsWindowViewModel>();
        private static readonly string Console = TypeName<ConsoleWindowViewModel>();
        private static readonly string Properties = TypeName<PropertiesWindowViewModel>();
        private static readonly string Settings = TypeName<SettingsWindowViewModel>();
        private static readonly string Developer = TypeName<DeveloperWindowViewModel>();
        private static readonly string Systems = TypeName<SystemsWindowViewModel>();
        private static readonly string Animation = TypeName<AnimationWindowViewModel>();

        /// <summary>Every built-in layout, in menu order.</summary>
        public static IReadOnlyList<EditorLayoutPreset> All { get; } =
        [
            new("default", "Default",
                "The classic editor arrangement: World on the left, viewport in the centre, " +
                "Properties and Settings on the right, and Assets, Console and Developer " +
                "tabbed along the bottom.",
                Default),
            new("focus-editor", "Focus Editor",
                "Keeps the asset browser and console beside a large viewport while editing.",
                FocusEditor),
            new("focus-assets", "Focus Assets",
                "Gives the asset browser the largest area, with the viewport above it.",
                FocusAssets),
            new("wide-viewport", "Wide Viewport",
                "Collapses everything except the hierarchy, viewport and properties.",
                WideViewport),
            new("animation", "Animation",
                "A video-production layout: World and viewport above a tall Animation timeline, " +
                "with Properties on the right for keyed component fields.",
                AnimationLayout),
            new("minimal", "Minimal",
                "A single full-window viewport and nothing else.",
                Minimal, startsSection: true),
            new("debug", "Debug",
                "Makes room for the console, developer tools and systems while debugging.",
                DebugLayout),
        ];

        /// <summary>The layout used for a fresh editor session.</summary>
        public static EditorLayoutPreset DefaultPreset => All[0];

        /// <summary>Finds a preset by its stable identifier.</summary>
        public static EditorLayoutPreset? Find(string? id) =>
            All.FirstOrDefault(preset => string.Equals(preset.Id, id, StringComparison.OrdinalIgnoreCase));

        private static string TypeName<T>() where T : EditorWindowViewModel =>
            typeof(T).Name.Replace("ViewModel", string.Empty, StringComparison.Ordinal);

        private static EditorLayoutData Create(EditorDockNodeData root) => new()
        {
            DockTree = root,
            FloatingGroups = [],
        };

        /// <summary>
        /// The editor's classic four-panel arrangement. The right column runs the full
        /// height, while the bottom tab group spans the left and centre columns.
        /// </summary>
        private static EditorLayoutData Default() => Create(
            H(
                V(
                    H(
                        Group("left", 200, pixel: true, World),
                        Group("center", 1, pixel: false, Environment)),
                    Group("bottom", 250, pixel: true, Assets, Console, Developer)),
                Group("right", 300, pixel: true, Properties, Settings)));

        /// <summary>Assets and the console stay visible while the viewport keeps most of the room.</summary>
        private static EditorLayoutData FocusEditor() => Create(
            H(
                V(
                    H(
                        Group("left", 240, pixel: true, Assets, World),
                        Group("center", 1, pixel: false, Environment)),
                    Group("bottom", 210, pixel: true, Console, Developer)),
                Group("right", 340, pixel: true, Properties, Settings)));

        /// <summary>The asset browser gets the tall half of the centre column.</summary>
        private static EditorLayoutData FocusAssets() => Create(
            H(
                Group("left", 200, pixel: true, World),
                V(
                    Group("center", 1, pixel: false, Environment),
                    Group("center", 2, pixel: false, Assets)),
                Group("right", 340, pixel: true, Properties, Settings)));

        /// <summary>Only the three panels needed to frame and tweak a scene remain.</summary>
        private static EditorLayoutData WideViewport() => Create(
            H(
                Group("left", 180, pixel: true, World),
                Group("center", 1, pixel: false, Environment),
                Group("right", 260, pixel: true, Properties)));

        /// <summary>A single full-window viewport.</summary>
        private static EditorLayoutData Minimal() =>
            Create(Group("center", 1, pixel: false, Environment));

        /// <summary>Animation authoring and video-production arrangement.</summary>
        private static EditorLayoutData AnimationLayout() => Create(
            H(
                V(
                    H(
                        Group("left", 220, pixel: true, World),
                        Group("center", 1, pixel: false, Environment)),
                    Group("bottom", 340, pixel: true, Animation, Assets, Console)),
                Group("right", 320, pixel: true, Properties)));

        /// <summary>Large console and systems view for debugging.</summary>
        private static EditorLayoutData DebugLayout() => Create(
            H(
                Group("left", 260, pixel: true, Systems, World),
                V(
                    Group("center", 1, pixel: false, Environment),
                    Group("bottom", 340, pixel: true, Console, Developer, Assets)),
                Group("right", 340, pixel: true, Properties, Settings)));

        private static EditorDockNodeData Group(string zone, double size, bool pixel, params string[] tabs) => new()
        {
            Type = "group",
            Zone = zone,
            Size = size,
            SizeType = pixel ? "pixel" : "star",
            Tabs = [.. tabs],
            SelectedTab = tabs.Length > 0 ? tabs[0] : null,
        };

        private static EditorDockNodeData H(params EditorDockNodeData[] children) =>
            Split("horizontal", 1, pixel: false, children);

        private static EditorDockNodeData H(double size, bool pixel, params EditorDockNodeData[] children) =>
            Split("horizontal", size, pixel, children);

        private static EditorDockNodeData V(params EditorDockNodeData[] children) =>
            Split("vertical", 1, pixel: false, children);

        private static EditorDockNodeData V(double size, bool pixel, params EditorDockNodeData[] children) =>
            Split("vertical", size, pixel, children);

        private static EditorDockNodeData Split(string orientation, double size, bool pixel,
            EditorDockNodeData[] children) => new()
        {
            Type = "split",
            Orientation = orientation,
            Size = size,
            SizeType = pixel ? "pixel" : "star",
            Children = [.. children],
        };
    }
}
