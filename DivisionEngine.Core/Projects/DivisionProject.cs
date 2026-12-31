//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Animations;
using System.Text.Json.Serialization;

namespace DivisionEngine.Projects
{
    /// <summary>
    /// Represents a project in the Division Engine, used for serializing project data.
    /// </summary>
    public class DivisionProject
    {
        /// <summary>Current on-disk project format version written by this build.</summary>
        public const int CurrentFormatVersion = 1;

        /// <summary>
        /// On-disk format version. Missing or 0 means the project was written before
        /// format versioning and is treated as an old-format project for one-time migrations.
        /// </summary>
        public int FormatVersion { get; set; }

        public string Name { get; set; }
        public string Version { get; set; }
        public DateTime LastSaved { get; set; }

        /// <summary>
        /// Path, relative to the project folder, of the world the editor had open when
        /// the project was saved. Null for projects written before worlds became assets.
        /// </summary>
        public string? ActiveWorld { get; set; }

        /// <summary>
        /// Worlds that were loaded when the project was saved, in load order. Empty for
        /// projects written before additive worlds existed; <see cref="ActiveWorld"/> is
        /// then used as the single-world fallback.
        /// </summary>
        public List<ProjectWorldEntry> LoadedWorlds { get; set; } = [];

        /// <summary>
        /// Animation sequences authored in this project. Sequences live in the project file
        /// rather than as separate assets so they can reference world entities by id without a
        /// cross-file binding pass; the animation window edits them directly and the Play
        /// control plays the active one.
        /// </summary>
        public List<AnimationSequence> Sequences { get; set; } = [];

        /// <summary>Id of the sequence the animation window had open when the project was saved.</summary>
        public string? ActiveSequenceId { get; set; }

        private EditorLayoutData? editorLayout;

        public EditorLayoutData EditorLayout
        {
            get => editorLayout ??= new EditorLayoutData();
            set => editorLayout = value;
        }

        public DivisionProject()
        {
            Name = string.Empty;
            Version = string.Empty;
            editorLayout = new EditorLayoutData();
        }

        public DivisionProject(string name)
        {
            FormatVersion = CurrentFormatVersion;
            Name = name;
            Version = "1.0.0";
            LastSaved = DateTime.Now;
            editorLayout = new EditorLayoutData();
        }
    }

    /// <summary>
    /// One world in a project's loaded set. The file path identifies the world; the
    /// enabled flag is the editor's scene-visibility/simulation state.
    /// </summary>
    public class ProjectWorldEntry
    {
        /// <summary>Path of the world file, relative to the project folder.</summary>
        public string RelativePath { get; set; } = string.Empty;

        /// <summary>Whether the world was enabled when the project was saved.</summary>
        public bool Enabled { get; set; } = true;
    }

    /// <summary>
    /// Stores editor layout configuration for a project.
    /// </summary>
    /// <remarks>
    /// <see cref="DockTree"/> and <see cref="FloatingGroups"/> are the current layout
    /// format. The older fixed-panel strings below are kept for projects written by
    /// earlier builds: when <see cref="DockTree"/> is null the editor converts the old
    /// four-panel layout into a dock tree, so existing projects keep opening with the
    /// layout they were saved with.
    /// </remarks>
    public class EditorLayoutData
    {
        // Grid splitter positions (legacy four-panel layout)
        public double LeftPanelWidth { get; set; } = 200;
        public double RightPanelWidth { get; set; } = 300;
        public double BottomPanelHeight { get; set; } = 250;
        public double CenterTopHeight { get; set; } = -1; // -1 means automatic/not set

        // Selected tabs per panel (legacy four-panel layout)
        public string SelectedLeftTab { get; set; } = "WorldWindow";
        public string SelectedRightTab { get; set; } = "PropertiesWindow";
        public string SelectedCenterTab { get; set; } = "EnvironmentWindow";
        public string SelectedBottomTab { get; set; } = "AssetsWindow";

        // Comma-separated tab lists (legacy four-panel layout)
        public string LeftTabs { get; set; } = "WorldWindow";
        public string RightTabs { get; set; } = "PropertiesWindow,SettingsWindow";
        public string CenterTabs { get; set; } = "EnvironmentWindow";
        public string BottomTabs { get; set; } = "AssetsWindow,ConsoleWindow,DeveloperWindow";

        /// <summary>
        /// The full dock tree: arbitrary tab groups arranged in horizontal and vertical
        /// splits. Null for projects saved before the dockable layout existed.
        /// </summary>
        public EditorDockNodeData? DockTree { get; set; }

        /// <summary>Tab groups that were floating in their own windows when the project was saved.</summary>
        public List<EditorFloatingGroupData> FloatingGroups { get; set; } = [];

        /// <summary>
        /// Creates a deep copy of this layout. Custom layouts are stored independently of
        /// the live project layout, so applying one must never alias the stored data.
        /// </summary>
        public EditorLayoutData Clone() => new()
        {
            LeftPanelWidth = LeftPanelWidth,
            RightPanelWidth = RightPanelWidth,
            BottomPanelHeight = BottomPanelHeight,
            CenterTopHeight = CenterTopHeight,
            SelectedLeftTab = SelectedLeftTab,
            SelectedRightTab = SelectedRightTab,
            SelectedCenterTab = SelectedCenterTab,
            SelectedBottomTab = SelectedBottomTab,
            LeftTabs = LeftTabs,
            RightTabs = RightTabs,
            CenterTabs = CenterTabs,
            BottomTabs = BottomTabs,
            DockTree = DockTree?.Clone(),
            FloatingGroups = FloatingGroups?.Select(group => group.Clone()).ToList() ?? [],
        };
    }

    /// <summary>
    /// Serialized form of one dock layout node (a tab group or a split).
    /// </summary>
    public class EditorDockNodeData
    {
        /// <summary>Node kind: "group" or "split".</summary>
        public string Type { get; set; } = "group";

        /// <summary>For splits: "horizontal" (columns) or "vertical" (rows).</summary>
        public string Orientation { get; set; } = "horizontal";

        /// <summary>Size within the parent split.</summary>
        public double Size { get; set; } = 1;

        /// <summary>Size unit: "star" (proportional) or "pixel".</summary>
        public string SizeType { get; set; } = "star";

        /// <summary>
        /// For groups: the logical panel kind (left/center/right/bottom). New groups
        /// inherit the kind of the group they were split from.
        /// </summary>
        public string Zone { get; set; } = "center";

        /// <summary>Child nodes when this is a split.</summary>
        public List<EditorDockNodeData> Children { get; set; } = [];

        /// <summary>Window type names when this is a group, in tab order.</summary>
        public List<string> Tabs { get; set; } = [];

        /// <summary>Selected window type name when this is a group.</summary>
        public string? SelectedTab { get; set; }

        /// <summary>
        /// Per-window state for tabs in this group. Entries are matched to
        /// <see cref="Tabs"/> by <see cref="EditorWindowStateData.TabIndex"/> and type,
        /// so a window that has no state (or a layout written before state existed)
        /// simply keeps its defaults.
        /// </summary>
        public List<EditorWindowStateData> WindowStates { get; set; } = [];

        /// <summary>Creates a deep copy of this node and everything below it.</summary>
        public EditorDockNodeData Clone() => new()
        {
            Type = Type,
            Orientation = Orientation,
            Size = Size,
            SizeType = SizeType,
            Zone = Zone,
            Children = Children?.Select(child => child.Clone()).ToList() ?? [],
            Tabs = Tabs is null ? [] : [.. Tabs],
            SelectedTab = SelectedTab,
            WindowStates = WindowStates is null ? [] : [.. WindowStates.Select(state => state.Clone())],
        };
    }

    /// <summary>
    /// Serialized per-window state for one tab in a dock group. Today this carries the
    /// Properties window's lock, but the type/index pair lets future windows add their
    /// own fields without changing the tab list format.
    /// </summary>
    public class EditorWindowStateData
    {
        /// <summary>Index of the window within the group's tab list.</summary>
        public int TabIndex { get; set; }

        /// <summary>Window type name (the view model class name without "ViewModel").</summary>
        public string Type { get; set; } = string.Empty;

        /// <summary>True when the window is pinned to its target.</summary>
        public bool Locked { get; set; }

        /// <summary>Kind of locked target: "entity", "asset" or "none".</summary>
        public string LockKind { get; set; } = "none";

        /// <summary>Entity ID (decimal) or asset GUID, when <see cref="Locked"/> is true.</summary>
        public string? LockTargetId { get; set; }

        /// <summary>
        /// Display name captured with the lock. It keeps the tab title meaningful even
        /// when the layout is loaded without a live world (for example in tests), and
        /// the view replaces it with the live name once the target is available.
        /// </summary>
        public string? LockTargetName { get; set; }

        /// <summary>
        /// Identifier of the world that owns a locked entity: the world asset's GUID when
        /// known, otherwise its project-relative file path. Null for asset locks and for
        /// layouts written before locks carried their world; those fall back to the active
        /// world when restored. Optional so older layouts keep loading unchanged.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? LockWorldId { get; set; }

        /// <summary>Creates a deep copy of this state.</summary>
        public EditorWindowStateData Clone() => new()
        {
            TabIndex = TabIndex,
            Type = Type,
            Locked = Locked,
            LockKind = LockKind,
            LockTargetId = LockTargetId,
            LockTargetName = LockTargetName,
            LockWorldId = LockWorldId,
        };
    }

    /// <summary>
    /// Serialized form of a floating tab group and its window bounds.
    /// </summary>
    public class EditorFloatingGroupData
    {
        /// <summary>The floating tab group.</summary>
        public EditorDockNodeData Node { get; set; } = new();

        /// <summary>Screen X position of the floating window.</summary>
        public int X { get; set; }

        /// <summary>Screen Y position of the floating window.</summary>
        public int Y { get; set; }

        /// <summary>Window width.</summary>
        public double Width { get; set; } = 440;

        /// <summary>Window height.</summary>
        public double Height { get; set; } = 320;

        /// <summary>Creates a deep copy of this floating group.</summary>
        public EditorFloatingGroupData Clone() => new()
        {
            Node = Node?.Clone() ?? new EditorDockNodeData(),
            X = X,
            Y = Y,
            Width = Width,
            Height = Height,
        };
    }
}
