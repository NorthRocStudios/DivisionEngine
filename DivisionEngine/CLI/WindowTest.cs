//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Layout;
using DivisionEngine.Editor.Controls;
using DivisionEngine.Editor.Settings;
using DivisionEngine.Editor.Systems;
using DivisionEngine.Editor.Tasks;
using DivisionEngine.Editor.ViewModels;
using DivisionEngine.Editor.Windowing;
using DivisionEngine.Nodes;
using DivisionEngine.Nodes.Math;
using DivisionEngine.Nodes.Values;
using DivisionEngine.Projects;
using DivisionEngine.Serialization;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Headless checks for the dockable window layout: tree operations, floating groups,
    /// drop geometry and project persistence. Invoked as
    /// <c>DivisionEngine.Editor.exe --cli windowtest</c>.
    /// </summary>
    internal static class WindowTest
    {
        private static int passed;
        private static int failed;

        /// <summary>Runs every windowing check. Exits 1 when any check fails.</summary>
        public static bool Run(string[] args)
        {
            Console.WriteLine("divisioncli windowtest: dockable window layout checks");

            Check("default layout matches the classic four panels", DefaultLayoutShape);
            Check("legacy empty panels collapse to one group", MinimalLegacyLayout);
            Check("legacy layout conversion keeps panel sizes and selection", LegacyConversionDetails);
            Check("legacy bottom panel keeps its height without a centre panel", LegacyBottomWithoutCentre);
            Check("split right group above", SplitAbove);
            Check("split left group to the left", SplitLeft);
            Check("split centre group below", SplitBelowCentre);
            Check("split bottom group left/right uses flexible columns", SplitBottomHorizontally);
            Check("split a pixel-width side panel vertically keeps its width", SplitSidePanelVertically);
            Check("move tabs between groups", MoveTabsBetweenGroups);
            Check("reorder tabs within a group", ReorderWithinGroup);
            Check("closing tabs collapses empty groups", CloseCollapsesGroups);
            Check("closing the last tab of the last group keeps an empty group", LastGroupStaysEmpty);
            Check("float a tab and dock it back", FloatAndDockBack);
            Check("dock-back target is never a floating group", DockBackTargetIsDocked);
            Check("floating groups keep independent selections", FloatingSelections);
            Check("layout survives JSON project round-trip", PersistenceRoundTrip);
            Check("locked Properties windows persist independently", LockedPropertiesWindowsPersist);
            Check("Properties lock state survives layout clones", LockStateCloneIndependence);
            Check("saved layout also refreshes the legacy panel fields", LegacyFieldsWritten);
            Check("unknown window types are skipped when loading", UnknownWindowTypeSkipped);
            Check("empty floating groups are ignored when loading", EmptyFloatingGroupSkipped);
            Check("geometry: drop zones", DropZoneGeometry);
            Check("geometry: tab insertion index", InsertionIndexGeometry);
            Check("geometry: same-group reorder compensation", ReorderCompensation);
            Check("window catalog duplicates concrete types", CatalogDuplication);
            Check("Systems window is available in every zone and persists", SystemsWindowCatalog);
            Check("Geometry Editor window is available and persists", GeometryEditorCatalog);
            Check("layout invariants hold after mixed operations", MixedOperationInvariants);
            Check("built-in layout presets are unique and complete", PresetDefinitions);
            Check("built-in layout presets build valid dock trees", PresetLayoutsBuild);
            Check("Default preset matches the classic editor layout", DefaultPresetMatchesClassicLayout);
            Check("applying a preset clears custom groups and floating windows", PresetReplacesCustomState);
            Check("layout data clones are independent", LayoutCloneIndependence);
            Check("custom layout names are validated and replace case-insensitively", CustomLayoutNameRules);
            Check("custom layouts restore custom groups and multiple floating windows", CustomLayoutRoundTrip);
            Check("custom layout store persists through settings JSON", CustomLayoutSettingsRoundTrip);
            Check("custom layout store persists on save and delete", CustomLayoutPersistenceCallback);
            Check("empty tab groups can be closed explicitly", EmptyGroupClose);
            Check("Euler rotation control round-trips quaternions", EulerRotationControlRoundTrip);
            Check("node graph zoom reaches five percent", NodeGraphZoomRange);
            Check("polymorphic math ports report their resolved type", MathPortTypeDisplay);
            Check("task list order is deterministic with compile rows sorted after aggregate tasks", TaskListOrdering);
            Check("automatic tasks cannot be cleared through user paths", AutomaticTaskRemoval);
            Check("background shader preload covers ocean and cloud shaders", PreloadCoversOceanAndCloud);

            Console.WriteLine($"windowtest: {passed} passed, {failed} failed");
            DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
            return true;
        }

        private static string? MathPortTypeDisplay()
        {
            NodeEditorExampleViewModel editor = new();
            NodeTypeRegistration addRegistration = NodeTypeRegistry.All
                .First(registration => registration.NodeType == typeof(AddNode));
            NodeTypeRegistration vectorRegistration = NodeTypeRegistry.All
                .First(registration => registration.NodeType == typeof(Vector3Node));

            NodeViewModel? add = editor.AddNode(addRegistration, 400, 200);
            NodeViewModel? vector = editor.AddNode(vectorRegistration, 100, 200);
            if (add is null || vector is null) return ("could not create the math test nodes");

            if (!editor.Graph.TryConnect(vector.Outputs[0].Model,
                    add.Inputs.First(port => port.Name == "A").Model, out _, out string? error))
                return (error);

            NodePortViewModel output = add.Outputs[0];
            NodePortViewModel input = add.Inputs.First(port => port.Name == "A");
            if (output.TypeName != "Vector3")
                return ($"math output displays '{output.TypeName}' instead of Vector3");
            if (input.TypeName != "Vector3")
                return ($"math input displays '{input.TypeName}' instead of Vector3");
            if (output.Kind != NodeValueKind.Vector3)
                return ($"math output colour kind is {output.Kind} instead of Vector3");
            return null;
        }

        private static string? TaskListOrdering()
        {
            EditorTask preload = EditorTaskManager.Create("Test Preload", "aggregate", 0f, automatic: true);
            EditorTask manual = EditorTaskManager.Create("Test Manual", "manual", 0f);
            EditorTask compileB = EditorTaskManager.Create("Compiling B", "kernel", 0f,
                automatic: true, sortOrder: 1, sortKey: "BShader|0|Execute");
            EditorTask compileA = EditorTaskManager.Create("Compiling A", "kernel", 0f,
                automatic: true, sortOrder: 1, sortKey: "AShader|0|Execute");
            try
            {
                List<Guid> order = [.. EditorTaskManager.GetAll().Select(t => t.Id)];
                int preloadIndex = order.IndexOf(preload.Id);
                int manualIndex = order.IndexOf(manual.Id);
                int compileAIndex = order.IndexOf(compileA.Id);
                int compileBIndex = order.IndexOf(compileB.Id);

                if (preloadIndex < 0 || manualIndex < 0 || compileAIndex < 0 || compileBIndex < 0)
                    return "a created task is missing from GetAll()";
                if (preloadIndex >= manualIndex)
                    return "aggregate tasks should stay in creation order";
                if (compileAIndex >= compileBIndex)
                    return "compile rows should be sorted by their stable sort key, not creation order";
                if (manualIndex >= compileAIndex)
                    return "compile rows should sort after aggregate tasks";

                // A second read must return the exact same order (the dictionary order alone
                // is arbitrary and was what made rows jump around).
                List<Guid> again = [.. EditorTaskManager.GetAll().Select(t => t.Id)];
                if (!order.SequenceEqual(again)) return "task order is not stable between reads";
                return null;
            }
            finally
            {
                EditorTaskManager.Remove(preload.Id, force: true);
                EditorTaskManager.Remove(manual.Id);
                EditorTaskManager.Remove(compileA.Id, force: true);
                EditorTaskManager.Remove(compileB.Id, force: true);
            }
        }

        private static string? AutomaticTaskRemoval()
        {
            EditorTask automatic = EditorTaskManager.Create("Test Automatic", "auto", 0f, automatic: true);
            EditorTask manual = EditorTaskManager.Create("Test Removable", "manual", 0f);
            try
            {
                if (automatic.CanUserRemove) return "automatic task reports CanUserRemove";
                if (!manual.CanUserRemove) return "manual task reports non-removable";

                EditorTaskManager.Complete(automatic.Id);
                if (EditorTaskManager.Remove(automatic.Id))
                    return "an automatic task was removed without owner force";
                if (!EditorTaskManager.TaskExists(automatic.Id))
                    return "refused removal still removed the automatic task";

                if (!EditorTaskManager.Remove(automatic.Id, force: true))
                    return "the owner could not force-remove its automatic task";

                EditorTaskManager.Complete(manual.Id);
                if (!EditorTaskManager.Remove(manual.Id))
                    return "a completed manual task could not be removed";
                return null;
            }
            finally
            {
                EditorTaskManager.Remove(automatic.Id, force: true);
                EditorTaskManager.Remove(manual.Id);
            }
        }

        private static string? PreloadCoversOceanAndCloud()
        {
            List<string> names = [.. ShaderPreloadSystem.GetPreloadPlan().Select(t => t.Name)];
            string[] required =
            [
                "OceanSeascapeShader", "OceanSpectrumFftShader", "OceanFoamStateShader", "OceanFluidInitParticlesShader",
                "OceanFluidRenderShader", "OceanFluidSdfScatterShader", "OceanFluidSdfFinalizeShader",
                "CloudNoiseShader", "SkyDetailShader", "AtmosphereLutsShader",
                "SunShaftMaskShader", "SunShaftBlurShader", "SunShaftCompositeShader",
            ];
            foreach (string shader in required)
                if (!names.Contains(shader, StringComparer.Ordinal))
                    return $"background preload is missing {shader}";

            if (names.Contains("SDFShader3D", StringComparer.Ordinal))
                return "SDFShader3D is owned by the renderer and must stay out of the preload";
            if (names.Contains("DsdfPreviewShader", StringComparer.Ordinal))
                return "DsdfPreviewShader is hand-written HLSL and must stay out of the preload";
            if (names.Any(n => n.EndsWith("Probe", StringComparison.Ordinal)))
                return "editor test probes leaked into the background preload";
            return null;
        }

        private static string? NodeGraphZoomRange()
        {
            NodeEditorExampleViewModel example = new()
            {
                Zoom = 0.01
            };
            if (Math.Abs(example.Zoom - 0.05) > 1e-9)
                return ($"zoom clamped to {example.Zoom:0.###} instead of the 5% minimum");
            if (example.ZoomText != "5%")
                return ($"zoom label is '{example.ZoomText}' instead of 5%");
            example.Zoom = 10;
            if (Math.Abs(example.Zoom - 2.5) > 1e-9)
                return ($"zoom clamped to {example.Zoom:0.###} instead of the 250% maximum");
            return null;
        }

        private static string? EulerRotationControlRoundTrip()
        {
            EulerRotationControl control = new(new float4(0f, 0f, 0f, 1f));
            if (MathF.Abs(control.EulerDegrees.x) > 1e-3f ||
                MathF.Abs(control.EulerDegrees.y) > 1e-3f ||
                MathF.Abs(control.EulerDegrees.z) > 1e-3f)
                return ("identity quaternion did not map to zero Euler angles");

            // 90 degrees around Y.
            float half = MathF.Sqrt(0.5f);
            control.SetRotation(new float4(0f, half, 0f, half));
            if (MathF.Abs(control.EulerDegrees.y - 90f) > 0.01f)
                return ($"Y rotation read as {control.EulerDegrees.y:0.###} instead of 90");

            float4? emitted = null;
            control.RotationChanged += rotation => emitted = rotation;
            control.ResetRotation();
            if (emitted is null)
                return ("reset did not raise a rotation change");
            if (MathF.Abs(emitted.Value.w - 1f) > 1e-3f ||
                MathF.Abs(emitted.Value.x) > 1e-3f ||
                MathF.Abs(emitted.Value.y) > 1e-3f ||
                MathF.Abs(emitted.Value.z) > 1e-3f)
                return ("reset quaternion is not identity");
            return null;
        }

        private static void Check(string name, Func<string?> check)
        {
            try
            {
                string? error = check();
                if (error == null)
                {
                    passed++;
                    Console.WriteLine($"  PASS  {name}");
                }
                else
                {
                    failed++;
                    Console.WriteLine($"  FAIL  {name}: {error}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  FAIL  {name}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static string? Expect(bool condition, string message) => condition ? null : message;

        private static string? Invariants(DockLayout layout)
        {
            List<string> problems = layout.Validate();
            return problems.Count == 0 ? null : string.Join("; ", problems);
        }

        private static DockLayout NewLayout()
        {
            DockLayout layout = new();
            layout.Load(DockLayoutSerialization.BuildLegacy(DefaultProjectData()));
            return layout;
        }

        private static EditorLayoutData DefaultProjectData() => new()
        {
            LeftPanelWidth = 200,
            RightPanelWidth = 300,
            BottomPanelHeight = 250,
            LeftTabs = "WorldWindow",
            CenterTabs = "EnvironmentWindow",
            RightTabs = "PropertiesWindow,SettingsWindow",
            BottomTabs = "AssetsWindow,ConsoleWindow",
            SelectedLeftTab = "WorldWindow",
            SelectedCenterTab = "EnvironmentWindow",
            SelectedRightTab = "PropertiesWindow",
            SelectedBottomTab = "AssetsWindow",
        };

        private static DockGroupNode Zone(DockLayout layout, string zone) =>
            layout.Groups.First(group => string.Equals(group.Zone, zone, StringComparison.OrdinalIgnoreCase));

        private static EditorWindowViewModel Tab(DockLayout layout, string typeName) =>
            layout.AllTabs.First(tab => DockLayoutSerialization.GetTypeName(tab) == typeName);

        private static string? DefaultLayoutShape()
        {
            DockLayout layout = NewLayout();
            string? invariant = Invariants(layout);
            if (invariant != null) return invariant;

            if (layout.Root is not DockSplitNode root || root.Orientation != Orientation.Horizontal)
                return "root should be a horizontal split";
            if (root.Children.Count != 2) return $"expected left+centre region and right panel, got {root.Children.Count} root children";

            if (root.Children[0] is not DockSplitNode region || region.Orientation != Orientation.Vertical)
                return "the left+centre region should be a vertical split";
            if (region.Children.Count != 2) return "the left+centre region should have a top row and a bottom row";

            if (region.Children[0] is not DockSplitNode topRow || topRow.Orientation != Orientation.Horizontal)
                return "the top row should be a horizontal split";
            if (topRow.Children.Count != 2) return "the top row should contain left and centre";

            DockGroupNode left = Zone(layout, "left");
            DockGroupNode center = Zone(layout, "center");
            DockGroupNode bottom = Zone(layout, "bottom");
            DockGroupNode right = Zone(layout, "right");

            if (!ReferenceEquals(topRow.Children[0], left)) return "left should be the first top-row column";
            if (!ReferenceEquals(topRow.Children[1], center)) return "centre should be the second top-row column";
            if (!ReferenceEquals(region.Children[1], bottom)) return "bottom should span under the left+centre top row";
            if (!ReferenceEquals(root.Children[1], right)) return "right should sit beside the whole left+centre region";

            if (left.Tabs.Count != 1 || DockLayoutSerialization.GetTypeName(left.Tabs[0]) != "WorldWindow")
                return "left group should contain WorldWindow";
            if (!left.Size.Equals(DockSize.Pixels(200))) return $"left size should be 200px, got {left.Size}";
            if (!center.Size.Equals(DockSize.Star(1))) return $"centre size should be 1*, got {center.Size}";
            if (!bottom.Size.Equals(DockSize.Pixels(250))) return $"bottom size should be 250px, got {bottom.Size}";
            if (bottom.Tabs.Count != 2) return "bottom group should contain two tabs";
            if (right.Tabs.Count != 2) return "right group should contain two tabs";
            if (!right.Size.Equals(DockSize.Pixels(300))) return $"right size should be 300px, got {right.Size}";
            if (layout.FloatingGroups.Count != 0) return "no floating groups expected";
            if (layout.AllTabs.Count() != 6) return $"expected 6 tabs, got {layout.AllTabs.Count()}";
            return null;
        }

        private static string? MinimalLegacyLayout()
        {
            EditorLayoutData data = new()
            {
                LeftTabs = "",
                RightTabs = "",
                CenterTabs = "EnvironmentWindow",
                BottomTabs = "",
                SelectedCenterTab = "EnvironmentWindow",
            };
            DockLayout layout = new();
            layout.Load(DockLayoutSerialization.BuildLegacy(data));

            if (layout.Root is not DockGroupNode group) return "minimal layout should be a single group root";
            if (group.Tabs.Count != 1) return "minimal layout should have one tab";
            return Invariants(layout);
        }

        private static string? LegacyConversionDetails()
        {
            EditorLayoutData data = new()
            {
                LeftPanelWidth = 180,
                RightPanelWidth = 260,
                BottomPanelHeight = 220,
                LeftTabs = "WorldWindow,AssetsWindow",
                CenterTabs = "ConsoleWindow",
                RightTabs = "PropertiesWindow",
                BottomTabs = "DeveloperWindow",
                SelectedLeftTab = "AssetsWindow",
                SelectedCenterTab = "ConsoleWindow",
                SelectedRightTab = "PropertiesWindow",
                SelectedBottomTab = "DeveloperWindow",
            };
            DockLayout layout = new();
            layout.Load(DockLayoutSerialization.BuildLegacy(data));

            DockGroupNode left = Zone(layout, "left");
            if (left.Tabs.Count != 2) return "left group should have two tabs";
            if (DockLayoutSerialization.GetTypeName(left.SelectedTab!) != "AssetsWindow")
                return "left group should restore the saved selected tab";
            if (!left.Size.Equals(DockSize.Pixels(180))) return $"left size should be 180px, got {left.Size}";
            if (!Zone(layout, "right").Size.Equals(DockSize.Pixels(260))) return "right size was not restored";
            if (!Zone(layout, "bottom").Size.Equals(DockSize.Pixels(220))) return "bottom size was not restored";
            return Invariants(layout);
        }

        private static string? LegacyBottomWithoutCentre()
        {
            EditorLayoutData data = new()
            {
                LeftTabs = "",
                RightTabs = "",
                CenterTabs = "",
                BottomTabs = "ConsoleWindow",
                SelectedBottomTab = "ConsoleWindow",
                BottomPanelHeight = 220,
            };
            DockLayout layout = new();
            layout.Load(DockLayoutSerialization.BuildLegacy(data));

            if (layout.Root is not DockSplitNode root || root.Orientation != Orientation.Vertical)
                return "bottom-without-centre should produce a vertical split";
            if (root.Children.Count != 2) return "expected an empty centre group above the bottom group";
            if (root.Children[0] is not DockGroupNode centre || centre.Tabs.Count != 0)
                return "the upper group should be empty";
            if (root.Children[1] is not DockGroupNode bottom || bottom.Tabs.Count != 1)
                return "the bottom group should contain Console";
            if (!bottom.Size.Equals(DockSize.Pixels(220)))
                return $"bottom height should be 220px, got {bottom.Size}";
            return Invariants(layout);
        }

        private static string? SplitAbove()
        {
            DockLayout layout = NewLayout();
            DockGroupNode right = Zone(layout, "right");
            EditorWindowViewModel settings = right.Tabs[1];
            DockGroupNode newGroup = layout.SplitGroupWithTab(right, DockZone.Top, settings);

            if (right.Tabs.Count != 1 || right.Tabs[0].Title != "Properties") return "original group should keep Properties";
            if (newGroup.Tabs.Count != 1 || newGroup.Tabs[0] != settings) return "new group should contain Settings";
            if (right.Parent is not DockSplitNode split || split.Orientation != Orientation.Vertical)
                return "right group should now be in a vertical split";
            if (!ReferenceEquals(split.Children[0], newGroup) || !ReferenceEquals(split.Children[1], right))
                return "new group should be above the original group";
            if (!newGroup.Size.Equals(DockSize.Star(1)) || !right.Size.Equals(DockSize.Star(1)))
                return $"split rows should be flexible, got {newGroup.Size}/{right.Size}";
            if (!split.Size.Equals(DockSize.Pixels(300))) return $"split should keep the old 300px width, got {split.Size}";
            return Invariants(layout);
        }

        private static string? SplitLeft()
        {
            DockLayout layout = NewLayout();
            DockGroupNode left = Zone(layout, "left");
            EditorWindowViewModel world = left.Tabs[0];
            DockGroupNode newGroup = layout.SplitGroupWithTab(left, DockZone.Left, world);

            if (left.Tabs.Count != 0) return "original group should be left empty";
            if (newGroup.Parent is not DockSplitNode split || split.Orientation != Orientation.Horizontal)
                return "split should be horizontal";
            if (!ReferenceEquals(split.Children[0], newGroup) || !ReferenceEquals(split.Children[1], left))
                return "new group should be to the left";
            if (!newGroup.Size.Equals(DockSize.Star(1)) || !left.Size.Equals(DockSize.Star(1)))
                return $"split columns should be flexible, got {newGroup.Size}/{left.Size}";
            if (!split.Size.Equals(DockSize.Star(1)))
                return $"a pixel side panel should become flexible when split, got {split.Size}";
            return Invariants(layout);
        }

        private static string? SplitBelowCentre()
        {
            DockLayout layout = NewLayout();
            DockGroupNode center = Zone(layout, "center");
            EditorWindowViewModel environment = center.Tabs[0];
            DockGroupNode newGroup = layout.SplitGroupWithTab(center, DockZone.Bottom, environment);

            if (center.Parent is not DockSplitNode split || split.Orientation != Orientation.Vertical)
                return "centre group should now be in a vertical split";
            if (!ReferenceEquals(split.Children[0], center) || !ReferenceEquals(split.Children[1], newGroup))
                return "new group should be below the centre";
            if (!center.Size.Equals(DockSize.Star(1)) || !newGroup.Size.Equals(DockSize.Star(1)))
                return $"split rows should be flexible, got {center.Size}/{newGroup.Size}";
            return Invariants(layout);
        }

        private static string? SplitBottomHorizontally()
        {
            foreach ((DockZone zone, bool newGroupFirst) in
                     new[] { (DockZone.Right, false), (DockZone.Left, true) })
            {
                DockLayout layout = NewLayout();
                DockGroupNode bottom = Zone(layout, "bottom");
                EditorWindowViewModel console = bottom.Tabs[1];

                DockGroupNode newGroup = layout.SplitGroupWithTab(bottom, zone, console);

                if (bottom.Parent is not DockSplitNode split || split.Orientation != Orientation.Horizontal)
                    return $"the bottom group should be split horizontally ({zone})";
                int newIndex = newGroupFirst ? 0 : 1;
                int oldIndex = newGroupFirst ? 1 : 0;
                if (!ReferenceEquals(split.Children[newIndex], newGroup) ||
                    !ReferenceEquals(split.Children[oldIndex], bottom))
                    return $"unexpected group order after a {zone} split";
                if (!bottom.Size.Equals(DockSize.Star(1)) || !newGroup.Size.Equals(DockSize.Star(1)))
                    return $"the new columns must be flexible ({zone}), got {bottom.Size}/{newGroup.Size} " +
                           "(a 250px row was halved into fixed 125px columns)";
                if (!split.Size.Equals(DockSize.Pixels(250)))
                    return $"the bottom row must keep its 250px height ({zone}), got {split.Size}";
                if (split.Parent is not DockSplitNode rows || rows.Orientation != Orientation.Vertical)
                    return $"the horizontal split should remain the bottom row of the vertical region ({zone})";

                string? invariant = Invariants(layout);
                if (invariant != null) return invariant;
            }
            return null;
        }

        private static string? SplitSidePanelVertically()
        {
            DockLayout layout = NewLayout();
            DockGroupNode left = Zone(layout, "left");
            EditorWindowViewModel world = left.Tabs[0];

            DockGroupNode newGroup = layout.SplitGroupWithTab(left, DockZone.Top, world);

            if (left.Parent is not DockSplitNode split || split.Orientation != Orientation.Vertical)
                return "the left group should be split vertically";
            if (!left.Size.Equals(DockSize.Star(1)) || !newGroup.Size.Equals(DockSize.Star(1)))
                return $"vertical rows should be flexible, got {left.Size}/{newGroup.Size}";
            if (!split.Size.Equals(DockSize.Pixels(200)))
                return $"the left panel should keep its 200px width when split vertically, got {split.Size}";
            return Invariants(layout);
        }

        private static string? MoveTabsBetweenGroups()
        {
            DockLayout layout = NewLayout();
            DockGroupNode left = Zone(layout, "left");
            DockGroupNode right = Zone(layout, "right");

            EditorWindowViewModel properties = Tab(layout, "PropertiesWindow");
            if (!layout.MoveTab(properties, left, 1)) return "move failed";
            if (!left.Tabs.Contains(properties)) return "properties should be in the left group";
            if (right.Tabs.Count != 1) return "right group should keep Settings";
            if (!ReferenceEquals(left.SelectedTab, properties)) return "moved tab should be selected";

            EditorWindowViewModel settings = Tab(layout, "SettingsWindow");
            if (!layout.MoveTab(settings, left)) return "second move failed";
            if (layout.Groups.Any(group => ReferenceEquals(group, right))) return "empty right group should have been removed";
            if (!left.Tabs.Contains(settings) || !left.Tabs.Contains(properties)) return "left should contain both moved tabs";
            return Invariants(layout);
        }

        private static string? ReorderWithinGroup()
        {
            DockLayout layout = NewLayout();
            DockGroupNode bottom = Zone(layout, "bottom");
            EditorWindowViewModel assets = bottom.Tabs[0];
            EditorWindowViewModel console = bottom.Tabs[1];

            if (!layout.MoveTab(assets, bottom, 1)) return "reorder failed";
            if (!ReferenceEquals(bottom.Tabs[0], console) || !ReferenceEquals(bottom.Tabs[1], assets))
                return $"unexpected order {string.Join(",", bottom.Tabs.Select(t => t.Title))}";
            if (!ReferenceEquals(bottom.SelectedTab, assets)) return "reordered tab should be selected";
            return Invariants(layout);
        }

        private static string? CloseCollapsesGroups()
        {
            DockLayout layout = NewLayout();
            DockGroupNode right = Zone(layout, "right");
            EditorWindowViewModel settings = Tab(layout, "SettingsWindow");
            EditorWindowViewModel properties = Tab(layout, "PropertiesWindow");

            layout.CloseTab(settings);
            if (!layout.Groups.Contains(right) || right.Tabs.Count != 1) return "right group should remain with Properties";
            layout.CloseTab(properties);
            if (layout.Groups.Contains(right)) return "right group should be gone after its last tab closes";
            if (layout.Groups.Count() != 3) return $"expected 3 groups, got {layout.Groups.Count()}";
            return Invariants(layout);
        }

        private static string? LastGroupStaysEmpty()
        {
            DockLayout layout = NewLayout();
            foreach (EditorWindowViewModel tab in layout.AllTabs.ToList())
                layout.CloseTab(tab);

            if (layout.Root is not DockGroupNode group) return "closing everything should leave one group root";
            if (group.Tabs.Count != 0) return "root group should be empty";
            if (layout.FloatingGroups.Count != 0) return "no floating groups expected";
            if (group.SelectedTab != null) return "empty group should not select a tab";
            return Invariants(layout);
        }

        private static string? FloatAndDockBack()
        {
            DockLayout layout = NewLayout();
            EditorWindowViewModel environment = Tab(layout, "EnvironmentWindow");
            DockFloatingGroup? floating = layout.FloatTab(environment, 400, 300, 460, 340);

            if (floating == null) return "floating a tab returned null";
            if (layout.FloatingGroups.Count != 1) return "expected one floating group";
            if (!floating.Group.Tabs.Contains(environment)) return "floating group should contain the tab";
            if (layout.Root!.Contains(floating.Group)) return "floating group must not be part of the dock tree";
            if (layout.AllTabs.Count() != 6) return "floating must not lose tabs";
            if (layout.Validate().Count != 0) return string.Join("; ", layout.Validate());

            DockGroupNode left = Zone(layout, "left");
            if (!layout.MoveTab(environment, left, 0)) return "docking back failed";
            if (layout.FloatingGroups.Count != 0) return "floating group should be removed after docking back";
            if (!ReferenceEquals(left.Tabs[0], environment)) return "docked tab should be first in the left group";
            return Invariants(layout);
        }

        private static string? DockBackTargetIsDocked()
        {
            DockLayout layout = NewLayout();
            layout.FloatTab(Tab(layout, "EnvironmentWindow"), 100, 100);

            DockGroupNode? target = layout.PreferredDockGroup();
            if (target == null) return "no dock-back target";
            if (!layout.IsDocked(target)) return "dock-back target must be in the main dock tree";
            if (layout.FindGroupByZone("center") is { } zoneGroup && !layout.IsDocked(zoneGroup))
                return "new windows should still prefer a docked group";
            return Invariants(layout);
        }

        private static string? FloatingSelections()
        {
            DockLayout layout = NewLayout();
            EditorWindowViewModel assets = Tab(layout, "AssetsWindow");
            EditorWindowViewModel console = Tab(layout, "ConsoleWindow");
            DockFloatingGroup? first = layout.FloatTab(assets, 100, 100);
            DockFloatingGroup? second = layout.FloatTab(console, 500, 300);
            if (first == null || second == null) return "floating failed";
            if (ReferenceEquals(first.Group, second.Group)) return "floating two tabs should create two groups";
            if (!ReferenceEquals(first.Group.SelectedTab, assets) || !ReferenceEquals(second.Group.SelectedTab, console))
                return "each floating group should select its own tab";
            if (layout.AllTabs.Count() != 6) return "tabs were lost";
            return Invariants(layout);
        }

        private static string? PersistenceRoundTrip()
        {
            DockLayout original = NewLayout();
            original.FloatTab(Tab(original, "PropertiesWindow"), 120, 160, 420, 300);
            original.FloatTab(Tab(original, "ConsoleWindow"), 700, 260, 500, 360);
            DockGroupNode bottom = Zone(original, "bottom");
            original.SplitGroupWithTab(bottom, DockZone.Right, Tab(original, "AssetsWindow"));

            string before = DockLayoutSerialization.Describe(original.Root);
            string beforeFloating = string.Join(";", original.FloatingGroups.Select(f =>
                $"{DockLayoutSerialization.Describe(f.Group)}@{f.X},{f.Y},{f.Width:0}x{f.Height:0}"));

            EditorLayoutData data = new();
            DockLayoutSerialization.Capture(data, original);
            string json = Serialize.Default(data);
            EditorLayoutData? reloaded = Deserialize.Default<EditorLayoutData>(json);
            if (reloaded == null) return "JSON deserialization returned null";
            if (reloaded.DockTree == null) return "captured data has no dock tree";

            DockLayout restored = new();
            DockLayoutSerialization.Apply(reloaded, restored);

            string after = DockLayoutSerialization.Describe(restored.Root);
            string afterFloating = string.Join(";", restored.FloatingGroups.Select(f =>
                $"{DockLayoutSerialization.Describe(f.Group)}@{f.X},{f.Y},{f.Width:0}x{f.Height:0}"));

            if (before != after) return $"dock tree changed:\n  before {before}\n  after  {after}";
            if (beforeFloating != afterFloating)
                return $"floating groups changed:\n  before {beforeFloating}\n  after  {afterFloating}";
            if (restored.AllTabs.Count() != original.AllTabs.Count()) return "tab count changed";
            return Invariants(restored);
        }

        /// <summary>
        /// Two Properties windows locked to different objects must survive a layout
        /// round-trip independently, including one living in a floating window. The
        /// unlocked window must stay unlocked.
        /// </summary>
        private static string? LockedPropertiesWindowsPersist()
        {
            DockLayout original = NewLayout();
            DockGroupNode right = Zone(original, "right");

            PropertiesWindowViewModel lockedEntity = right.Tabs.OfType<PropertiesWindowViewModel>().First();
            if (!lockedEntity.LockEntity(7, "Rounded Box"))
                return "could not lock the first Properties window";

            PropertiesWindowViewModel lockedAsset = new();
            original.AddTab(right, lockedAsset);
            if (!lockedAsset.LockAsset("asset-guid-123", "Checker"))
                return "could not lock the second Properties window";

            PropertiesWindowViewModel unlocked = new();
            original.AddTab(right, unlocked);

            // Put one locked inspector in its own floating window: state must follow the
            // tab wherever the layout stores it.
            if (original.FloatTab(lockedAsset, 180, 140, 460, 340) == null)
                return "could not float the second Properties window";

            EditorLayoutData data = new();
            DockLayoutSerialization.Capture(data, original);
            string json = Serialize.Default(data);
            if (!json.Contains("WindowStates", StringComparison.Ordinal))
                return "the captured layout has no window states";
            if (!json.Contains("asset-guid-123", StringComparison.Ordinal))
                return "the asset lock target was not serialized";

            EditorLayoutData? reloaded = Deserialize.Default<EditorLayoutData>(json);
            if (reloaded == null) return "JSON deserialization returned null";

            DockLayout restored = new();
            DockLayoutSerialization.Apply(reloaded, restored);
            string? invariant = Invariants(restored);
            if (invariant != null) return invariant;

            List<PropertiesWindowViewModel> properties = [.. restored.AllTabs
                .OfType<PropertiesWindowViewModel>()];
            if (properties.Count != 3)
                return $"expected three Properties windows, got {properties.Count}";

            PropertiesWindowViewModel? entity = properties.FirstOrDefault(
                window => window is { IsLocked: true, LockKind: PropertiesLockKind.Entity });
            if (entity == null) return "the entity lock was lost";
            if (entity.LockedEntityId != 7)
                return $"the entity lock points at {entity.LockedEntityId} instead of 7";
            if (entity.Title != "Rounded Box")
                return $"the restored entity lock title is '{entity.Title}'";

            PropertiesWindowViewModel? asset = properties.FirstOrDefault(
                window => window is { IsLocked: true, LockKind: PropertiesLockKind.Asset });
            if (asset == null) return "the asset lock was lost";
            if (asset.LockedAssetId != "asset-guid-123")
                return $"the asset lock points at '{asset.LockedAssetId}'";
            if (!asset.Title.Contains("Checker", StringComparison.Ordinal))
                return $"the restored asset lock title is '{asset.Title}'";

            PropertiesWindowViewModel? plain = properties.FirstOrDefault(window => !window.IsLocked);
            if (plain == null) return "the unlocked Properties window did not stay unlocked";

            if (!restored.FloatingGroups.Any(group =>
                    group.Group.Tabs.Contains(asset)))
                return "the locked Properties window lost its floating group";
            return null;
        }

        /// <summary>
        /// Custom layouts are stored as independent clones; mutating a clone's window
        /// state must not change the original layout definition.
        /// </summary>
        private static string? LockStateCloneIndependence()
        {
            EditorLayoutData original = EditorLayoutPresets.DefaultPreset.Create();
            EditorDockNodeData right = FindGroupData(original.DockTree!, "right");
            if (right == null) return "the Default preset has no right group";

            EditorWindowStateData state = new()
            {
                TabIndex = 0,
                Type = "PropertiesWindow",
                Locked = true,
                LockKind = "entity",
                LockTargetId = "3",
            };
            right.WindowStates.Add(state);

            EditorLayoutData clone = original.Clone();
            EditorDockNodeData clonedRight = FindGroupData(clone.DockTree!, "right")!;
            if (clonedRight.WindowStates.Count != 1) return "the clone lost the window state entry";
            if (ReferenceEquals(right.WindowStates, clonedRight.WindowStates))
                return "window state lists are shared between clones";
            if (ReferenceEquals(state, clonedRight.WindowStates[0]))
                return "window state entries are shared between clones";

            clonedRight.WindowStates[0].LockTargetId = "99";
            clonedRight.WindowStates.Clear();
            if (right.WindowStates.Count != 1 || state.LockTargetId != "3")
                return "mutating the clone changed the original lock state";
            return null;
        }

        private static EditorDockNodeData? FindGroupData(EditorDockNodeData node, string zone)
        {
            if (string.Equals(node.Type, "group", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(node.Zone, zone, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }

            foreach (EditorDockNodeData child in node.Children ?? [])
            {
                EditorDockNodeData? found = FindGroupData(child, zone);
                if (found != null) return found;
            }
            return null;
        }

        private static string? LegacyFieldsWritten()
        {
            DockLayout layout = NewLayout();
            layout.MoveTab(Tab(layout, "SettingsWindow"), Zone(layout, "left"), 1);
            EditorLayoutData data = new();
            DockLayoutSerialization.Capture(data, layout);

            if (data.DockTree == null) return "dock tree was not captured";
            if (!data.LeftTabs.Contains("SettingsWindow", StringComparison.Ordinal))
                return $"left legacy tabs should include Settings, got '{data.LeftTabs}'";
            if (data.RightTabs != "PropertiesWindow")
                return $"right legacy tabs should be Properties only, got '{data.RightTabs}'";
            if (data.SelectedLeftTab != "SettingsWindow")
                return $"selected left tab should be Settings, got '{data.SelectedLeftTab}'";

            // The old fields must still produce the same layout if a legacy editor opens
            // the project and ignores DockTree.
            DockLayout legacy = new();
            EditorLayoutData legacyOnly = new()
            {
                LeftPanelWidth = data.LeftPanelWidth,
                RightPanelWidth = data.RightPanelWidth,
                BottomPanelHeight = data.BottomPanelHeight,
                LeftTabs = data.LeftTabs,
                CenterTabs = data.CenterTabs,
                RightTabs = data.RightTabs,
                BottomTabs = data.BottomTabs,
                SelectedLeftTab = data.SelectedLeftTab,
                SelectedCenterTab = data.SelectedCenterTab,
                SelectedRightTab = data.SelectedRightTab,
                SelectedBottomTab = data.SelectedBottomTab,
            };
            legacy.Load(DockLayoutSerialization.BuildLegacy(legacyOnly));

            string expected = DockLayoutSerialization.Describe(layout.Root);
            string actual = DockLayoutSerialization.Describe(legacy.Root);
            return expected == actual ? null : $"legacy view differs: {expected} vs {actual}";
        }

        private static string? UnknownWindowTypeSkipped()
        {
            EditorLayoutData data = new()
            {
                DockTree = new EditorDockNodeData
                {
                    Type = "group",
                    Zone = "center",
                    Tabs = ["WorldWindow", "ThisWindowDoesNotExist"],
                    SelectedTab = "ThisWindowDoesNotExist",
                },
            };
            DockLayout layout = new();
            DockLayoutSerialization.Apply(data, layout);

            if (layout.Root is not DockGroupNode group) return "expected a group root";
            if (group.Tabs.Count != 1) return $"expected one valid tab, got {group.Tabs.Count}";
            if (DockLayoutSerialization.GetTypeName(group.Tabs[0]) != "WorldWindow") return "wrong tab survived";
            if (!ReferenceEquals(group.SelectedTab, group.Tabs[0])) return "selection should fall back to the first tab";
            return Invariants(layout);
        }

        private static string? EmptyFloatingGroupSkipped()
        {
            EditorLayoutData data = new()
            {
                DockTree = new EditorDockNodeData
                {
                    Type = "group",
                    Zone = "center",
                    Tabs = ["EnvironmentWindow"],
                    SelectedTab = "EnvironmentWindow",
                },
                FloatingGroups =
                [
                    new EditorFloatingGroupData
                    {
                        Node = new EditorDockNodeData { Type = "group", Tabs = [] },
                        X = 200,
                        Y = 100,
                    },
                ],
            };
            DockLayout layout = new();
            DockLayoutSerialization.Apply(data, layout);

            if (layout.FloatingGroups.Count != 0) return "an empty floating group should not be restored";
            if (layout.AllTabs.Count() != 1) return "unexpected tab count";
            return Invariants(layout);
        }

        private static string? DropZoneGeometry()
        {
            Rect bounds = new(100, 50, 400, 300);
            const double header = 28;

            if (DockGeometry.GetZone(bounds, new Point(300, 200), header) != DockZone.Center)
                return "content centre should be Centre";
            if (DockGeometry.GetZone(bounds, new Point(110, 200), header) != DockZone.Left)
                return "left edge should be Left";
            if (DockGeometry.GetZone(bounds, new Point(490, 200), header) != DockZone.Right)
                return "right edge should be Right";
            if (DockGeometry.GetZone(bounds, new Point(300, 330), header) != DockZone.Bottom)
                return "bottom edge should be Bottom";
            if (DockGeometry.GetZone(bounds, new Point(300, 85), header) != DockZone.Top)
                return "top content edge should be Top";
            if (DockGeometry.GetZone(bounds, new Point(105, 60), header) != DockZone.Center)
                return "the tab strip should always be a Centre target";
            if (DockGeometry.GetZone(default, new Point(0, 0), header) != DockZone.Center)
                return "empty bounds should fall back to Centre";
            return null;
        }

        private static string? InsertionIndexGeometry()
        {
            List<Rect> headers = [new(0, 0, 80, 28), new(80, 0, 80, 28), new(160, 0, 80, 28)];
            if (DockGeometry.GetInsertionIndex(headers, 10) != 0) return "x=10 should insert at 0";
            if (DockGeometry.GetInsertionIndex(headers, 39) != 0) return "x=39 should insert at 0";
            if (DockGeometry.GetInsertionIndex(headers, 41) != 1) return "x=41 should insert at 1";
            if (DockGeometry.GetInsertionIndex(headers, 199) != 2) return "x=199 should insert at 2";
            if (DockGeometry.GetInsertionIndex(headers, 200) != 3) return "the exact midpoint should append";
            if (DockGeometry.GetInsertionIndex(headers, 500) != 3) return "past the end should append";
            if (DockGeometry.GetInsertionIndex([], 50) != 0) return "empty headers should insert at 0";
            return null;
        }

        private static string? ReorderCompensation()
        {
            // [A, B, C]; dragging each item to each gap.
            if (DockGeometry.AdjustIndexForSameGroupRemoval(2, 0) != 1) return "dropping A after B should become index 1";
            if (DockGeometry.AdjustIndexForSameGroupRemoval(1, 2) != 1) return "dropping C before B should stay at index 1";
            if (DockGeometry.AdjustIndexForSameGroupRemoval(1, 0) != 0) return "dropping A before B should be a no-op";
            if (DockGeometry.AdjustIndexForSameGroupRemoval(0, 0) != 0) return "index 0 should not shift";
            if (DockGeometry.AdjustIndexForSameGroupRemoval(3, 1) != 2) return "append should shift by one";
            if (DockGeometry.AdjustIndexForSameGroupRemoval(2, -1) != 2) return "different group must not shift";
            return null;
        }

        private static string? CatalogDuplication()
        {
            EditorWindowViewModel original = new ConsoleWindowViewModel();
            EditorWindowViewModel? duplicate = EditorWindowCatalog.Duplicate(original);
            if (duplicate == null) return "duplicate returned null";
            if (duplicate.GetType() != original.GetType()) return "duplicate has the wrong type";
            if (ReferenceEquals(duplicate, original)) return "duplicate should be a new instance";
            if (duplicate.Title != original.Title) return "duplicate should keep the window title";
            return null;
        }

        private static string? SystemsWindowCatalog()
        {
            EditorWindowCatalogEntry? entry = EditorWindowCatalog.Entries.FirstOrDefault(
                candidate => candidate.ViewModelType == typeof(SystemsWindowViewModel));
            if (entry == null) return "Systems window is missing from the View menu catalog";
            if (!string.Equals(entry.Title, "Systems", StringComparison.Ordinal))
                return $"Systems window title is '{entry.Title}'";
            foreach (string zone in new[] { "left", "center", "right", "bottom" })
                if (!entry.AllowedZones.Contains(zone, StringComparer.OrdinalIgnoreCase))
                    return $"Systems window cannot be added to the {zone} zone";

            EditorWindowViewModel? created = DockLayoutSerialization.CreateViewModel("SystemsWindow");
            if (created is not SystemsWindowViewModel)
                return "layout serialization could not recreate the Systems window";

            DockLayout layout = NewLayout();
            DockGroupNode bottom = Zone(layout, "bottom");
            layout.AddTab(bottom, created);

            EditorLayoutData data = new();
            DockLayoutSerialization.Capture(data, layout);
            DockLayout restored = new();
            DockLayoutSerialization.Apply(data, restored);
            if (!restored.AllTabs.Any(tab => tab is SystemsWindowViewModel))
                return "Systems window did not survive serialization";
            if (!DockLayoutSerialization.Describe(restored.Root).Contains("SystemsWindow", StringComparison.Ordinal))
                return "serialized layouts do not name the Systems window";
            return Invariants(restored);
        }

        private static string? GeometryEditorCatalog()
        {
            EditorWindowCatalogEntry? entry = EditorWindowCatalog.Entries.FirstOrDefault(
                candidate => candidate.ViewModelType == typeof(GeometryEditorViewModel));
            if (entry == null) return "Geometry Editor is missing from the View menu catalog";
            if (!string.Equals(entry.Title, "Geometry Editor", StringComparison.Ordinal))
                return $"Geometry Editor window title is '{entry.Title}'";
            foreach (string zone in new[] { "left", "center", "right", "bottom" })
                if (!entry.AllowedZones.Contains(zone, StringComparer.OrdinalIgnoreCase))
                    return $"Geometry Editor cannot be added to the {zone} zone";

            // Layout persistence stores the class name without the ViewModel suffix.
            EditorWindowViewModel? created = DockLayoutSerialization.CreateViewModel("GeometryEditor");
            if (created is not GeometryEditorViewModel editor)
                return "layout serialization could not recreate the Geometry Editor window";
            if (!editor.HasDocumentTransfer)
                return "Geometry Editor does not expose the .dsdf import/export actions";

            DockLayout layout = NewLayout();
            DockGroupNode centre = Zone(layout, "center");
            layout.AddTab(centre, created);

            EditorLayoutData data = new();
            DockLayoutSerialization.Capture(data, layout);
            DockLayout restored = new();
            DockLayoutSerialization.Apply(data, restored);
            if (!restored.AllTabs.Any(tab => tab is GeometryEditorViewModel))
                return "Geometry Editor window did not survive serialization";
            if (!DockLayoutSerialization.Describe(restored.Root).Contains("GeometryEditor", StringComparison.Ordinal))
                return "serialized layouts do not name the Geometry Editor window";
            return Invariants(restored);
        }

        private static string? MixedOperationInvariants()
        {
            DockLayout layout = NewLayout();

            // Split, move, float, close, re-split, dock back, reorder.
            DockGroupNode center = Zone(layout, "center");
            layout.SplitGroupWithTab(center, DockZone.Left, Tab(layout, "ConsoleWindow"));
            layout.MoveTab(Tab(layout, "WorldWindow"), center, 0);
            layout.FloatTab(Tab(layout, "SettingsWindow"), 200, 200);
            layout.CloseTab(Tab(layout, "ConsoleWindow"));
            DockGroupNode bottom = Zone(layout, "bottom");
            layout.SplitGroupWithTab(bottom, DockZone.Right, Tab(layout, "AssetsWindow"));
            layout.DockTabToMain(Tab(layout, "SettingsWindow"));
            layout.MoveTab(Tab(layout, "PropertiesWindow"), center);

            if (layout.AllTabs.Count() < 3) return "mixed operations lost too many tabs";
            return Invariants(layout);
        }

        // ---------------------------------------------------------------------
        // Built-in layout presets and custom layouts
        // ---------------------------------------------------------------------

        private static void CollectTabNames(EditorDockNodeData? node, List<string> names)
        {
            if (node == null) return;
            if (string.Equals(node.Type, "split", StringComparison.OrdinalIgnoreCase))
            {
                foreach (EditorDockNodeData child in node.Children ?? [])
                    CollectTabNames(child, names);
                return;
            }
            if (node.Tabs != null) names.AddRange(node.Tabs);
        }

        private static string FloatingShape(DockLayout layout) => string.Join(";",
            layout.FloatingGroups.Select(floating =>
                $"{DockLayoutSerialization.Describe(floating.Group)}@{floating.X},{floating.Y}," +
                $"{floating.Width:0}x{floating.Height:0}"));

        private static DockLayout LayoutFromPreset(string id)
        {
            EditorLayoutPreset preset = EditorLayoutPresets.Find(id)
                ?? throw new InvalidOperationException($"Missing preset '{id}'.");
            DockLayout layout = new();
            DockLayoutSerialization.Apply(preset.Create(), layout);
            return layout;
        }

        private static string? PresetDefinitions()
        {
            if (EditorLayoutPresets.All.Count == 0) return "no built-in layouts are defined";

            HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
            HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
            foreach (EditorLayoutPreset preset in EditorLayoutPresets.All)
            {
                if (string.IsNullOrWhiteSpace(preset.Id)) return "a preset has an empty id";
                if (!ids.Add(preset.Id)) return $"duplicate preset id '{preset.Id}'";
                if (string.IsNullOrWhiteSpace(preset.Name)) return $"preset '{preset.Id}' has an empty name";
                if (!names.Add(preset.Name)) return $"duplicate preset name '{preset.Name}'";
                if (string.IsNullOrWhiteSpace(preset.Description))
                    return $"preset '{preset.Name}' has no description";
                if (preset.Create().DockTree == null)
                    return $"preset '{preset.Name}' does not build a dock tree";
            }

            if (!ReferenceEquals(EditorLayoutPresets.DefaultPreset, EditorLayoutPresets.All[0]))
                return "the default preset must be first in the menu order";
            if (EditorLayoutPresets.Find("DEFAULT") == null)
                return "preset lookup should be case-insensitive";

            // Every call must produce fresh data; a shared tree would let one apply
            // mutate the preset for every later apply.
            EditorLayoutData first = EditorLayoutPresets.DefaultPreset.Create();
            EditorLayoutData second = EditorLayoutPresets.DefaultPreset.Create();
            if (ReferenceEquals(first.DockTree, second.DockTree))
                return "preset builds share one dock tree";
            first.DockTree!.Children.Clear();
            if (second.DockTree!.Children.Count == 0)
                return "mutating one preset build changed another";
            return null;
        }

        private static string? PresetLayoutsBuild()
        {
            foreach (EditorLayoutPreset preset in EditorLayoutPresets.All)
            {
                EditorLayoutData data = preset.Create();
                List<string> typeNames = [];
                CollectTabNames(data.DockTree, typeNames);

                if (typeNames.Count == 0) return $"{preset.Name} opens no windows";
                if (typeNames.Distinct(StringComparer.Ordinal).Count() != typeNames.Count)
                    return $"{preset.Name} lists the same window twice";
                foreach (string typeName in typeNames)
                {
                    if (DockLayoutSerialization.CreateViewModel(typeName) == null)
                        return $"{preset.Name} references unknown window '{typeName}'";
                }

                DockLayout layout = new();
                DockLayoutSerialization.Apply(data, layout);

                string? invariant = Invariants(layout);
                if (invariant != null) return $"{preset.Name}: {invariant}";
                if (layout.AllTabs.Count() != typeNames.Count)
                    return $"{preset.Name} opened {layout.AllTabs.Count()} of {typeNames.Count} windows";
                if (!layout.AllTabs.Any(tab => tab is EnvironmentWindowViewModel))
                    return $"{preset.Name} does not contain the viewport";
                if (layout.AllGroups.Any(group => group.Tabs.Count == 0))
                    return $"{preset.Name} builds an empty tab group";
            }
            return null;
        }

        private static string? DefaultPresetMatchesClassicLayout()
        {
            DockLayout layout = LayoutFromPreset("default");

            if (layout.Root is not DockSplitNode root || root.Orientation != Orientation.Horizontal ||
                root.Children.Count != 2)
                return "the Default root should be the main region beside the right panel";
            if (root.Children[0] is not DockSplitNode main || main.Orientation != Orientation.Vertical ||
                main.Children.Count != 2)
                return "the Default main region should be a vertical split";
            if (main.Children[0] is not DockSplitNode topRow ||
                topRow.Orientation != Orientation.Horizontal || topRow.Children.Count != 2)
                return "the Default top row should contain World and Environment";

            DockGroupNode left = Zone(layout, "left");
            DockGroupNode center = Zone(layout, "center");
            DockGroupNode right = Zone(layout, "right");
            DockGroupNode bottom = Zone(layout, "bottom");

            if (!ReferenceEquals(topRow.Children[0], left) || !ReferenceEquals(topRow.Children[1], center))
                return "World should sit left of Environment";
            if (!ReferenceEquals(main.Children[1], bottom))
                return "the bottom tabs should span beneath World and Environment";
            if (!ReferenceEquals(root.Children[1], right))
                return "Properties and Settings should run the full height on the right";

            if (left.Tabs.Count != 1 || left.Tabs[0] is not WorldWindowViewModel)
                return "the Default left panel should contain only World";
            if (!left.Size.Equals(DockSize.Pixels(200)))
                return $"the Default left panel should be 200px, got {left.Size}";
            if (center.Tabs.Count != 1 || center.Tabs[0] is not EnvironmentWindowViewModel)
                return "the Default centre panel should contain only Environment";
            if (!center.Size.Equals(DockSize.Star(1)))
                return $"the Default centre panel should be flexible, got {center.Size}";
            if (right.Tabs.Count != 2 ||
                right.Tabs[0] is not PropertiesWindowViewModel ||
                right.Tabs[1] is not SettingsWindowViewModel)
                return "the Default right panel should be Properties then Settings";
            if (!right.Size.Equals(DockSize.Pixels(300)))
                return $"the Default right panel should be 300px, got {right.Size}";
            if (bottom.Tabs.Count != 3 ||
                bottom.Tabs[0] is not AssetsWindowViewModel ||
                bottom.Tabs[1] is not ConsoleWindowViewModel ||
                bottom.Tabs[2] is not DeveloperWindowViewModel)
                return "the Default bottom panel should be Assets, Console, Developer";
            if (!bottom.Size.Equals(DockSize.Pixels(250)))
                return $"the Default bottom panel should be 250px, got {bottom.Size}";
            if (layout.AllTabs.Count() != 7)
                return $"the Default layout should open 7 windows, got {layout.AllTabs.Count()}";
            if (layout.AllGroups.Count() != 4)
                return $"the Default layout should have 4 tab groups, got {layout.AllGroups.Count()}";
            if (layout.AllTabs.Any(tab => tab is SystemsWindowViewModel))
                return "the Default layout should not include Systems";
            return Invariants(layout);
        }

        private static string? PresetReplacesCustomState()
        {
            DockLayout layout = NewLayout();

            // Build a layout the user customized: an extra bottom group, a viewport
            // split, and two floating windows.
            layout.SplitGroupWithTab(Zone(layout, "bottom"), DockZone.Right, Tab(layout, "ConsoleWindow"));
            layout.SplitGroupWithTab(Zone(layout, "center"), DockZone.Top, Tab(layout, "EnvironmentWindow"));
            if (layout.FloatTab(Tab(layout, "AssetsWindow"), 40, 50, 440, 300) == null)
                return "failed to float the first tab";
            if (layout.FloatTab(Tab(layout, "SettingsWindow"), 520, 80, 460, 340) == null)
                return "failed to float the second tab";
            if (layout.FloatingGroups.Count != 2)
                return $"expected two floating groups, got {layout.FloatingGroups.Count}";

            DockLayoutSerialization.Apply(EditorLayoutPresets.DefaultPreset.Create(), layout);

            if (layout.FloatingGroups.Count != 0)
                return "applying a preset must close every floating group";
            if (layout.AllTabs.Count() != 7)
                return $"the Default preset should open 7 windows, got {layout.AllTabs.Count()}";
            if (layout.Groups.Count() != 4)
                return $"the Default preset should have 4 tab groups, got {layout.Groups.Count()}";
            if (layout.Root is not DockSplitNode root || root.Orientation != Orientation.Horizontal ||
                root.Children.Count != 2)
                return "the Default preset root should be the main region beside the right panel";
            if (Zone(layout, "left").Tabs.Any(tab => tab is SystemsWindowViewModel))
                return "the Default preset should not tab Systems under World";
            if (Zone(layout, "bottom").Tabs.Count != 3)
                return "the Default preset should keep the three bottom tabs together";
            if (!Zone(layout, "bottom").Tabs.All(tab =>
                    tab is AssetsWindowViewModel or ConsoleWindowViewModel or DeveloperWindowViewModel))
                return "the Default preset should keep Assets, Console and Developer in the bottom row";
            return Invariants(layout);
        }

        private static string? LayoutCloneIndependence()
        {
            EditorLayoutData original = EditorLayoutPresets.DefaultPreset.Create();
            EditorLayoutData clone = original.Clone();

            if (ReferenceEquals(original.DockTree, clone.DockTree))
                return "the dock tree was not cloned";
            if (ReferenceEquals(original.FloatingGroups, clone.FloatingGroups))
                return "the floating group list was not cloned";

            EditorDockNodeData originalLeft = original.DockTree!.Children[0];
            EditorDockNodeData clonedLeft = clone.DockTree!.Children[0];
            if (ReferenceEquals(originalLeft.Tabs, clonedLeft.Tabs))
                return "tab lists are shared between clones";

            clonedLeft.Tabs.Add("ExtraWindow");
            clonedLeft.SelectedTab = "ExtraWindow";
            clonedLeft.Size = 999;
            if (originalLeft.Tabs.Contains("ExtraWindow") || originalLeft.SelectedTab == "ExtraWindow" ||
                originalLeft.Size == 999)
                return "mutating a cloned node changed the original";

            clone.FloatingGroups.Add(new EditorFloatingGroupData
            {
                Node = new EditorDockNodeData { Tabs = ["ConsoleWindow"], SelectedTab = "ConsoleWindow" },
                X = 10,
                Y = 20,
            });
            if (original.FloatingGroups.Count != 0)
                return "mutating cloned floating groups changed the original";
            return null;
        }

        private static string? CustomLayoutNameRules()
        {
            CustomLayoutStore store = new();
            EditorLayoutData layout = EditorLayoutPresets.DefaultPreset.Create();

            if (store.TrySave("", layout, false, out string? emptyError) || emptyError == null)
                return "an empty name should be rejected";
            if (store.TrySave("   ", layout, false, out string? blankError) || blankError == null)
                return "a whitespace name should be rejected";
            if (store.TrySave(new string('x', CustomLayoutStore.MaxNameLength + 1), layout, false,
                    out string? longError) || longError == null)
                return "an over-long name should be rejected";
            if (store.TrySave("Bad\nName", layout, false, out string? controlError) || controlError == null)
                return "a name containing a control character should be rejected";
            if (store.TrySave("Default", layout, false, out string? reservedError) || reservedError == null)
                return "a built-in layout name should be reserved";

            if (!store.TrySave("  My   Layout  ", layout, false, out string? saveError))
                return $"a valid name was rejected: {saveError}";
            if (store.Names.Count != 1 || store.Names[0] != "My Layout")
                return $"the name was not normalized, got '{string.Join(",", store.Names)}'";

            if (store.TrySave("my layout", layout, false, out string? duplicateError) || duplicateError == null)
                return "duplicate names should be rejected when overwrite is false";
            if (!store.TrySave("MY LAYOUT", layout, true, out string? overwriteError))
                return $"overwriting an existing name failed: {overwriteError}";
            if (store.Count != 1) return "overwriting created a second entry";

            if (!store.TryGetLayout("my layout", out EditorLayoutData loaded))
                return "saved layouts should be found case-insensitively";
            if (loaded.DockTree == null) return "the retrieved layout has no dock tree";

            string maxName = new('a', CustomLayoutStore.MaxNameLength);
            if (!store.TrySave(maxName, layout, false, out string? maxError))
                return $"a name of exactly {CustomLayoutStore.MaxNameLength} characters was rejected: {maxError}";
            if (store.Count != 2) return "the max-length layout was not added";

            if (!store.TryDelete("my layout")) return "delete failed";
            if (store.Contains("My Layout")) return "the deleted layout is still present";
            if (store.TryDelete("my layout")) return "deleting a missing layout should fail";
            return null;
        }

        private static string? CustomLayoutRoundTrip()
        {
            DockLayout original = NewLayout();

            // Custom tab groups: Settings moves into the left group, and the bottom
            // group is split so the console gets its own group.
            DockGroupNode left = Zone(original, "left");
            if (!original.MoveTab(Tab(original, "SettingsWindow"), left, 1))
                return "failed to build the custom left group";
            DockGroupNode bottom = Zone(original, "bottom");
            original.SplitGroupWithTab(bottom, DockZone.Right, Tab(original, "ConsoleWindow"));

            // Multiple floating windows, each with its own selection and bounds.
            if (original.FloatTab(Tab(original, "AssetsWindow"), 120, 140, 500, 360) == null)
                return "failed to float Assets";
            if (original.FloatTab(Tab(original, "SettingsWindow"), 700, 300, 420, 300) == null)
                return "failed to float Settings";
            if (original.FloatingGroups.Count != 2)
                return $"expected two floating groups, got {original.FloatingGroups.Count}";

            // Custom layouts must carry the inspector lock too, not just project layouts.
            PropertiesWindowViewModel lockedProperties = Zone(original, "right").Tabs
                .OfType<PropertiesWindowViewModel>().First();
            if (!lockedProperties.LockEntity(4, "Mandelbulb"))
                return "failed to lock the Properties window for the custom layout";

            string expectedTree = DockLayoutSerialization.Describe(original.Root);
            string expectedFloating = FloatingShape(original);
            int expectedTabs = original.AllTabs.Count();

            EditorLayoutData captured = new();
            DockLayoutSerialization.Capture(captured, original);

            CustomLayoutStore store = new();
            if (!store.TrySave("Workbench", captured, false, out string? saveError))
                return $"saving the captured layout failed: {saveError}";

            // Mutating the captured data after saving must not affect the stored copy.
            captured.DockTree!.Children.Clear();
            captured.FloatingGroups.Clear();

            if (!store.TryGetLayout("workbench", out EditorLayoutData stored))
                return "the saved layout could not be retrieved";

            DockLayout restored = new();
            DockLayoutSerialization.Apply(stored, restored);
            if (DockLayoutSerialization.Describe(restored.Root) != expectedTree)
                return "the restored dock tree does not match the saved one";
            if (FloatingShape(restored) != expectedFloating)
                return "the restored floating groups do not match the saved ones";
            if (restored.AllTabs.Count() != expectedTabs)
                return "the restored layout lost tabs";
            string? invariant = Invariants(restored);
            if (invariant != null) return invariant;

            PropertiesWindowViewModel? restoredProperties = restored.AllTabs
                .OfType<PropertiesWindowViewModel>().FirstOrDefault(window => window.IsLocked);
            if (restoredProperties == null || restoredProperties.LockedEntityId != 4)
                return "the custom layout lost the Properties lock";
            if (restoredProperties.Title != "Mandelbulb")
                return $"the restored custom-layout lock title is '{restoredProperties.Title}'";

            // Applying a stored layout must also work on a copy: closing a tab in the
            // applied layout must not edit the definition.
            EditorWindowViewModel floatingTab = restored.FloatingGroups[0].Group.Tabs[0];
            restored.CloseTab(floatingTab);
            if (!store.TryGetLayout("Workbench", out EditorLayoutData again))
                return "the saved layout disappeared after applying it";
            if (again.FloatingGroups.Count != 2)
                return "the applied layout shares data with the stored definition";
            return null;
        }

        private static string? CustomLayoutSettingsRoundTrip()
        {
            DockLayout original = NewLayout();
            if (original.FloatTab(Tab(original, "ConsoleWindow"), 64, 96, 480, 320) == null)
                return "failed to float the console";
            string expectedTree = DockLayoutSerialization.Describe(original.Root);
            string expectedFloating = FloatingShape(original);

            EditorLayoutData captured = new();
            DockLayoutSerialization.Capture(captured, original);

            CustomLayoutStore store = new();
            if (!store.TrySave("JSON Layout", captured, false, out string? saveError))
                return $"saving failed: {saveError}";

            LayoutSettings settings = new()
            {
                CustomLayouts = store.Snapshot()
            };
            string json = Serialize.Default(settings);

            LayoutSettings? reloaded = Deserialize.Default<LayoutSettings>(json);
            if (reloaded == null) return "settings JSON did not deserialize";
            if (reloaded.CustomLayouts.Count != 1)
                return $"expected one reloaded layout, got {reloaded.CustomLayouts.Count}";

            CustomLayoutStore restoredStore = new(reloaded.CustomLayouts);
            if (!restoredStore.TryGetLayout("json layout", out EditorLayoutData restoredData))
                return "the reloaded layout could not be found";

            DockLayout restored = new();
            DockLayoutSerialization.Apply(restoredData, restored);
            if (DockLayoutSerialization.Describe(restored.Root) != expectedTree)
                return "the reloaded dock tree differs from the saved one";
            if (FloatingShape(restored) != expectedFloating)
                return "the reloaded floating groups differ from the saved ones";
            return Invariants(restored);
        }

        private static string? CustomLayoutPersistenceCallback()
        {
            List<CustomLayoutData> persisted = [];
            CustomLayoutStore store = new(null, entries =>
                persisted = [.. entries.Select(entry => entry.ToData())]);
            EditorLayoutData layout = EditorLayoutPresets.DefaultPreset.Create();

            if (persisted.Count != 0) return "the store persisted before anything was saved";
            if (!store.TrySave("A", layout, false, out string? saveError))
                return $"save failed: {saveError}";
            if (persisted.Count != 1 || persisted[0].Name != "A")
                return "saving did not write the store";

            if (!store.TrySave("A", layout, true, out string? overwriteError))
                return $"overwrite failed: {overwriteError}";
            if (persisted.Count != 1) return "overwriting persisted a duplicate";

            if (!store.TryDelete("A")) return "delete failed";
            if (persisted.Count != 0) return "deleting did not write the store";
            return null;
        }

        private static string? EmptyGroupClose()
        {
            DockLayout layout = NewLayout();
            DockGroupNode center = Zone(layout, "center");
            EditorWindowViewModel environment = Tab(layout, "EnvironmentWindow");

            // Splitting a group's only tab leaves the original group empty.
            DockGroupNode populated = layout.SplitGroupWithTab(center, DockZone.Top, environment);
            if (center.Tabs.Count != 0) return "expected the original centre group to be empty";
            if (!layout.CanCloseEmptyGroup(center)) return "an empty docked group should be closable";
            if (!layout.CloseEmptyGroup(center)) return "closing the empty group failed";
            if (layout.Groups.Contains(center)) return "the empty group is still present";
            if (!layout.Groups.Contains(populated)) return "the populated group was removed";
            string? invariant = Invariants(layout);
            if (invariant != null) return invariant;

            if (layout.CanCloseEmptyGroup(populated) || layout.CloseEmptyGroup(populated))
                return "a populated group must not be closed as an empty group";

            // The editor keeps one group so windows always have somewhere to open.
            DockLayout last = new();
            if (last.Root is not DockGroupNode rootGroup) return "expected a single group root";
            if (last.CanCloseEmptyGroup(rootGroup) || last.CloseEmptyGroup(rootGroup))
                return "the last remaining group must stay open";

            // A floating group can be empty too (for example after a tab is dragged out).
            DockGroupNode emptyFloating = new("center");
            last.FloatingGroups.Add(new DockFloatingGroup(emptyFloating, 20, 20));
            if (!last.CanCloseEmptyGroup(emptyFloating))
                return "an empty floating group should be closable";
            if (!last.CloseEmptyGroup(emptyFloating))
                return "closing the empty floating group failed";
            if (last.FloatingGroups.Count != 0)
                return "the empty floating group is still present";
            return Invariants(last);
        }
    }
}
