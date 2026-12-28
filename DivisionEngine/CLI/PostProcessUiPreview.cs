//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DivisionEngine.Components;
using DivisionEngine.Components.FieldAttributes;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Editor.Editing;
using DivisionEngine.Rendering.Terrain;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Curve = DivisionEngine.MathUtilities.Curve;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Renders the real PostProcessing inspector offscreen, so the CLI can produce
    /// screenshots of the foldout groups, lens-distortion and chromatic-aberration
    /// controls without a human driving the editor.
    /// </summary>
    internal static class PostProcessUiPreview
    {
        private static readonly string[] ExpectedFoldouts =
        [
            "Color Correction",
            "Vignette",
            "Blur",
            "Bloom",
            "Depth of Field",
            "Tonemapping",
            "Lens Distortion",
            "Chromatic Aberration",
        ];

        /// <summary>
        /// Builds the inspector with a real <see cref="PropertiesWindow"/> owner, checks the
        /// foldout structure and toggle path, and writes collapsed and expanded screenshots.
        /// </summary>
        public static (bool Success, string? Detail) Render(string outputDirectory)
        {
            Window? window = null;
            try
            {
                EditorProgram.BuildAvaloniaApp().SetupWithoutStarting();

                // The inspector builds a world editor when there is no selection, and the
                // post-process card is read from the live world, so give it a default one.
                WorldManager.CreateDefaultWorld(makeCurrent: true);

                PostProcessing settings = new()
                {
                    enableLensDistortion = true,
                    lensDistortionMode = PostProcessing.LensDistortionMode.Fisheye,
                    lensDistortionIntensity = 0.45f,
                    lensDistortionEdgeMode = PostProcessing.LensDistortionEdgeMode.Mirror,
                    enableChromaticAberration = true,
                    chromaticAberrationColorMode = PostProcessing.ChromaticAberrationColorMode.Spectral,
                    toneCurve = Curve.Linear(0f, 0f, 1f, 0.8f),
                };

                PropertiesWindow owner = new();
                ComponentEditorContext context = new(owner, settings, entityId: 0);
                PostProcessingEditor editor = new();
                Control fields = editor.BuildEditor(context);

                List<PropertiesWindow.CardPanel> cards = FindCards(fields);
                if (cards.Count != ExpectedFoldouts.Length)
                    return (false, $"expected {ExpectedFoldouts.Length} foldout groups, found {cards.Count}");

                for (int i = 0; i < ExpectedFoldouts.Length; i++)
                {
                    if (!string.Equals(cards[i].Title, ExpectedFoldouts[i], StringComparison.Ordinal))
                    {
                        return (false,
                            $"foldout {i} is '{cards[i].Title}', expected '{ExpectedFoldouts[i]}'");
                    }
                }

                // Color Correction starts expanded; every other effect starts collapsed.
                PropertiesWindow.CardPanel colorCorrection = cards[0];
                if (!colorCorrection.ContentBorder.IsVisible)
                    return (false, "Color Correction should start expanded");

                foreach (PropertiesWindow.CardPanel card in cards)
                {
                    // Compact foldout headers contain the chevron and the title only.
                    if (card.HeaderPanel.Children.Count != 2)
                        return (false, $"'{card.Title}' header has {card.HeaderPanel.Children.Count} children, expected 2");
                    if (card.SeparatorBorder is null)
                        return (false, $"'{card.Title}' has no foldout separator");
                    if (card.SeparatorBorder.IsVisible != card.ContentBorder.IsVisible)
                        return (false, $"'{card.Title}' separator visibility does not match its content");
                }

                foreach (PropertiesWindow.CardPanel card in cards.Skip(1))
                {
                    if (card.ContentBorder.IsVisible)
                        return (false, $"'{card.Title}' should start collapsed");
                }

                // Exercise the same SetExpanded path the header Tapped handler drives.
                PropertiesWindow.CardPanel vignette = cards[1];
                vignette.SetExpanded(true);
                if (!vignette.ContentBorder.IsVisible)
                    return (false, "'Vignette' did not expand through SetExpanded");
                if (vignette.SeparatorBorder?.IsVisible != true)
                    return (false, "'Vignette' separator did not appear when expanded");
                vignette.SetExpanded(false);
                if (vignette.ContentBorder.IsVisible)
                    return (false, "'Vignette' did not collapse through SetExpanded");
                if (vignette.SeparatorBorder?.IsVisible != false)
                    return (false, "'Vignette' separator did not hide when collapsed");

                (bool defaultFieldsOk, string? defaultFieldsDetail) = CheckDefaultFieldFoldouts(owner);
                if (!defaultFieldsOk) return (false, defaultFieldsDetail);

                (bool componentFieldsOk, string? componentFieldsDetail) = CheckComponentFoldouts(owner);
                if (!componentFieldsOk) return (false, componentFieldsDetail);

                ScrollViewer viewer = new()
                {
                    Width = 420,
                    Height = 1080,
                    Content = fields,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Background = new SolidColorBrush(Color.FromRgb(34, 34, 34)),
                };

                Border host = new()
                {
                    Background = new SolidColorBrush(Color.FromRgb(34, 34, 34)),
                    Padding = new Thickness(8),
                    Child = viewer,
                };

                window = new Window
                {
                    Width = 440,
                    Height = 1120,
                    Content = host,
                    Background = new SolidColorBrush(Color.FromRgb(34, 34, 34)),
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    WindowDecorations = WindowDecorations.None,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Position = new PixelPoint(-20000, -20000),
                };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                host.Measure(new Size(440, double.PositiveInfinity));
                host.Arrange(new Rect(host.DesiredSize));
                Dispatcher.UIThread.RunJobs();
                viewer.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                string topPath = Path.Combine(outputDirectory, "inspector-top.png");
                RenderControl(host, topPath);

                viewer.Offset = new Vector(0, Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height));
                viewer.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                string bottomPath = Path.Combine(outputDirectory, "inspector-bottom.png");
                RenderControl(host, bottomPath);

                // Open the two new effect groups so the screenshot shows their controls
                // while the other groups stay collapsed.
                PropertiesWindow.CardPanel lens = cards.First(card => card.Title == "Lens Distortion");
                PropertiesWindow.CardPanel chromatic = cards.First(card => card.Title == "Chromatic Aberration");
                lens.SetExpanded(true);
                chromatic.SetExpanded(true);
                viewer.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                viewer.Offset = new Vector(0, Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height));
                viewer.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                string expandedPath = Path.Combine(outputDirectory, "inspector-foldouts-expanded.png");
                RenderControl(host, expandedPath);

                // Terrain inspector: the height curve fields are new, and they have to show a
                // usable linear ramp by default (they used to default to an empty curve, which
                // drew nothing and made the field look broken).
                if (!CheckCurveFieldsForCustomEditor(owner, out string? curveDetail))
                    return (false, curveDetail);

                string terrainPath = Path.Combine(outputDirectory, "inspector-terrain.png");
                RenderTerrainInspector(owner, window, terrainPath);

                Console.WriteLine($"posttest: inspector screenshots -> {topPath}, {bottomPath}, " +
                    $"{expandedPath}, {terrainPath}");
                return (true, null);
            }
            catch (Exception ex)
            {
                return (false, $"{ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                window?.Close();
            }
        }

        private static List<PropertiesWindow.CardPanel> FindCards(Control root)
        {
            List<PropertiesWindow.CardPanel> cards = [];
            Walk(root);
            return cards;

            void Walk(Control control)
            {
                if (control is PropertiesWindow.CardPanel card) cards.Add(card);

                switch (control)
                {
                    case Panel panel:
                        foreach (Control child in panel.Children) Walk(child);
                        break;
                    case Decorator decorator when decorator.Child is Control child:
                        Walk(child);
                        break;
                    case ContentControl contentControl when contentControl.Content is Control content:
                        Walk(content);
                        break;
                }
            }
        }

        /// <summary>
        /// The same <see cref="FoldoutAttribute"/> markup has to work for ordinary
        /// reflection-built components, not just custom editors. This builds a throwaway
        /// component's default field list and checks its groups.
        /// </summary>
        private static (bool Success, string? Detail) CheckDefaultFieldFoldouts(PropertiesWindow owner)
        {
            return CheckFoldoutGroups(owner, new FoldoutProbe(), entityId: 0,
                ["Probe Main", "Probe Extra", "Probe Auto", "Probe Last"]);
        }

        /// <summary>
        /// Checks the component foldouts added to Camera, SDFTerrain, SDFTerrainMaterial,
        /// CloudSettings and OceanSettings.
        /// </summary>
        private static (bool Success, string? Detail) CheckComponentFoldouts(PropertiesWindow owner)
        {
            (bool cameraOk, string? cameraDetail) = CheckFoldoutGroups(owner, new Camera(), entityId: 0,
                ["Camera Setup", "SDF Rendering", "Denoising", "Anti-Aliasing"]);
            if (!cameraOk) return (false, cameraDetail);

            (bool terrainOk, string? terrainDetail) = CheckFoldoutGroups(owner, new SDFTerrain(), entityId: 0,
                ["Terrain Settings", "Base Noise", "Heightmap", "Infinite Terrain Quadtree",
                 "Erosion Filter", "Ridge Noise", "Edge Falloff"]);
            if (!terrainOk) return (false, terrainDetail);

            (bool materialOk, string? materialDetail) = CheckFoldoutGroups(owner, new SDFTerrainMaterial(), entityId: 0,
                ["Ground Layer", "Cliff Layer", "Snow Layer", "Detail", "Grass"]);
            if (!materialOk) return (false, materialDetail);

            (bool cloudOk, string? cloudDetail) = CheckFoldoutGroups(owner, new CloudSettings(), entityId: 0,
                ["Clouds", "Cloud Lighting", "Layer 1 - Low (Cumulus)", "Layer 2 - Mid (Altocumulus)",
                 "Layer 3 - High (Cirrus)", "Layer 4 - Optional"]);
            if (!cloudOk) return (false, cloudDetail);

            return CheckFoldoutGroups(owner, new OceanSettings(), entityId: 0,
                ["Ocean", "Wind Waves", "Detail Normals", "Sea State", "Reflection", "Shoreline",
                 "Water Optics", "Horizon Blend", "Crest Foam", "Sun Glitter",
                 "Subsurface Scattering", "Foam Advection", "Temporal History", "Dispersive Wave Layer"]);
        }

        /// <summary>
        /// Checks that the terrain components expose a working curve field: one
        /// <see cref="CurveFieldPreview"/> per component, showing the default linear ramp, with
        /// the properties-window change handler attached.
        /// </summary>
        private static bool CheckCurveFieldsForCustomEditor(PropertiesWindow owner, out string? detail)
        {
            string? failure = null;

            bool Check(IComponent component, string fieldLabel)
            {
                Control fields = owner.BuildDefaultFieldGroups(component, entityId: 0);
                List<CurveFieldPreview> previews = FindDescendants<CurveFieldPreview>(fields);
                if (previews.Count != 1)
                {
                    failure = $"{component.GetType().Name} should have one curve field, found {previews.Count}";
                    return false;
                }

                CurveFieldPreview preview = previews[0];
                if (!TerrainCurves.IsIdentity(preview.Curve) || preview.Curve.Length != 2)
                {
                    failure = $"{component.GetType().Name}.{fieldLabel} default curve is not the " +
                        $"linear ramp ({preview.Curve.Length} keys)";
                    return false;
                }

                System.Reflection.FieldInfo? changedField = typeof(CurveFieldPreview).GetField(
                    "CurveChanged", System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.NonPublic);
                if (changedField?.GetValue(preview) is not Delegate)
                {
                    failure = $"{component.GetType().Name}.{fieldLabel} curve field has no change handler";
                    return false;
                }

                // Drive the same static entry point the curve field's change handler uses, and
                // check the edit lands on the live component. That closes the loop the user could
                // not see: widget -> handler -> component -> terrain rebake.
                System.Reflection.FieldInfo? curveField = component.GetType().GetField(fieldLabel);
                if (curveField == null)
                {
                    failure = $"{component.GetType().Name} has no {fieldLabel} field";
                    return false;
                }

                Curve edited = TerrainCurves.Power(2.4f);
                int before = TerrainCurves.Signature(curveField.GetValue(component) as Curve);
                try
                {
                    PropertiesWindow.ApplyFieldEditForCustomEditor(0, component, curveField, edited);
                }
                catch (Exception)
                {
                    // Undo bookkeeping can be unavailable headless; the field assignment runs
                    // first, which is what this check is about.
                }

                int after = TerrainCurves.Signature(curveField.GetValue(component) as Curve);
                if (after == before || TerrainCurves.IsIdentity(curveField.GetValue(component) as Curve))
                {
                    failure = $"{component.GetType().Name}.{fieldLabel} did not take the panel edit";
                    return false;
                }

                return true;
            }

            bool pass = Check(new SDFTerrain(), "heightCurve")
                && Check(new SDFTerrainMaterial(), "grassHeightCurve");
            detail = pass ? null : failure;
            return pass;
        }

        /// <summary>
        /// Renders the SDFTerrain inspector (with the Base Noise group open) so the default
        /// linear height-curve field can be inspected in a screenshot.
        /// </summary>
        private static void RenderTerrainInspector(PropertiesWindow owner, Window window, string path)
        {
            Control fields = owner.BuildDefaultFieldGroups(new SDFTerrain(), entityId: 0);
            foreach (PropertiesWindow.CardPanel card in FindCards(fields))
            {
                if (card.Title == "Base Noise") card.SetExpanded(true);
            }

            ScrollViewer viewer = new()
            {
                Width = 420,
                Height = 1000,
                Content = fields,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Background = new SolidColorBrush(Color.FromRgb(34, 34, 34)),
            };
            Border host = new()
            {
                Background = new SolidColorBrush(Color.FromRgb(34, 34, 34)),
                Padding = new Thickness(8),
                Child = viewer,
            };

            window.Content = host;
            window.Width = 440;
            window.Height = 1040;
            host.Measure(new Size(440, double.PositiveInfinity));
            host.Arrange(new Rect(host.DesiredSize));
            Dispatcher.UIThread.RunJobs();
            viewer.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            RenderControl(host, path);
        }

        private static List<T> FindDescendants<T>(Control root) where T : Control
        {
            List<T> found = [];
            void Walk(Control control)
            {
                if (control is T match) found.Add(match);
                foreach (Control child in control.GetVisualChildren().OfType<Control>())
                    Walk(child);
            }
            Walk(root);
            return found;
        }

        private static (bool Success, string? Detail) CheckFoldoutGroups(
            PropertiesWindow owner,
            IComponent component,
            uint entityId,
            string[] expectedTitles)
        {
            string componentName = component.GetType().Name;
            Control fields = owner.BuildDefaultFieldGroups(component, entityId);
            List<PropertiesWindow.CardPanel> cards = FindCards(fields);
            if (cards.Count != expectedTitles.Length)
            {
                return (false,
                    $"{componentName} should have {expectedTitles.Length} foldouts, found {cards.Count}");
            }

            for (int i = 0; i < expectedTitles.Length; i++)
            {
                if (cards[i].Title != expectedTitles[i])
                {
                    return (false,
                        $"{componentName} foldout {i} was '{cards[i].Title}', expected '{expectedTitles[i]}'");
                }

                if (cards[i].HeaderPanel.Children.Count != 2)
                {
                    return (false,
                        $"{componentName} foldout '{cards[i].Title}' header has " +
                        $"{cards[i].HeaderPanel.Children.Count} children, expected 2");
                }

                if (cards[i].SeparatorBorder is null)
                    return (false, $"{componentName} foldout '{cards[i].Title}' has no separator");
            }

            if (!cards[0].ContentBorder.IsVisible)
                return (false, $"{componentName} first foldout should start expanded");

            for (int i = 1; i < cards.Count; i++)
            {
                if (cards[i].ContentBorder.IsVisible)
                    return (false, $"{componentName} foldout '{cards[i].Title}' should start collapsed");
            }

            if (cards.Count > 1)
            {
                cards[1].SetExpanded(true);
                if (!cards[1].ContentBorder.IsVisible)
                    return (false, $"{componentName} foldout '{cards[1].Title}' did not expand");
                cards[1].SetExpanded(false);
            }

            return (true, null);
        }

        private sealed class FoldoutProbe : IComponent
        {
            [Foldout("Probe Main", true)] public float first = 1f;
            public float second = 2f;
            [EndFoldout] public float third = 3f;

            [Foldout("Probe Extra")] public float fourth = 4f;
            [EndFoldout] public float fifth = 5f;

            // No EndFoldout here: the next [Foldout] must close this group.
            [Foldout("Probe Auto")] public float sixth = 6f;

            // No EndFoldout here either: the field list ending must close the group.
            [Foldout("Probe Last")] public float seventh = 7f;

            public IComponent Clone() => new FoldoutProbe
            {
                first = first,
                second = second,
                third = third,
                fourth = fourth,
                fifth = fifth,
                sixth = sixth,
                seventh = seventh,
            };
        }

        private static void RenderControl(Control control, string path)
        {
            control.Measure(new Size(440, control.DesiredSize.Height));
            control.Arrange(new Rect(control.DesiredSize));
            Dispatcher.UIThread.RunJobs();

            PixelSize pixelSize = new(
                (int)Math.Ceiling(control.Bounds.Width),
                (int)Math.Ceiling(control.Bounds.Height));
            if (pixelSize.Width <= 0 || pixelSize.Height <= 0)
                throw new InvalidOperationException("inspector laid out to an empty size");

            using RenderTargetBitmap bitmap = new(pixelSize, new Vector(96, 96));
            bitmap.Render(control);
            using FileStream stream = File.Create(path);
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        }
    }
}
