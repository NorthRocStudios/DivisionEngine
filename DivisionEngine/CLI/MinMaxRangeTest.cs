//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DivisionEngine.Components.FieldAttributes;
using DivisionEngine.Editor.Controls;
using DivisionEngine.Editor.Undo;
using DivisionEngine.Projects;
using DivisionEngine.Serialization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Headless and offscreen checks for the <see cref="MinMaxRangeAttribute"/> vector
    /// range slider. Invoked as
    /// <c>DivisionEngine.Editor.exe --cli minmaxtest [--ui] [--out &lt;dir&gt;]</c>.
    /// </summary>
    internal static class MinMaxRangeTest
    {
        private static int passed;
        private static int failed;
        private static PropertiesWindow? owner;
        private static string artifactDirectory = string.Empty;

        /// <summary>Runs every range-slider check. Exits 1 when any check fails.</summary>
        public static bool Run(string[] args)
        {
            passed = 0;
            failed = 0;
            artifactDirectory = GetString(args, "--out",
                Path.Combine(System.Environment.CurrentDirectory, "artifacts", "minmax-range"));

            Console.WriteLine("divisioncli minmaxtest: MinMaxRange vector field checks");
            EnsureApplication();
            owner = new PropertiesWindow();

            Check("attribute stores its limits and targets fields", AttributeStoresLimits);
            Check("slider normalizes limits and keeps values ordered", SliderNormalizesValues);
            Check("integer sliders snap to whole numbers", IntegerSliderSnaps);
            Check("all five vector types get a range editor", AllSupportedTypes);
            Check("private [MinMaxRange] fields opt into the inspector", PrivateFieldIsIncluded);
            Check("unsupported field types keep their normal editor", UnsupportedFieldFallsBack);
            Check("slider and value boxes write typed vector fields", EditorsWriteTypedFields);
            Check("range edits clamp and stay ordered", RangeEditsClampAndOrder);
            Check("all five range types round-trip through component serialization",
                VectorSerializationRoundTrip);
            Check("legacy type-prefixed vector text still deserializes", LegacyVectorTextDeserializes);

            if (HasFlag(args, "--ui"))
                Check($"Properties window renders to {artifactDirectory}", PropertiesWindowRenders);
            else
                Console.WriteLine("  SKIP  Properties window render (pass --ui)");

            Console.WriteLine();
            Console.WriteLine($"{{\"checks\":{passed + failed},\"passed\":{passed},\"failed\":{failed}}}");
            Console.WriteLine(failed == 0 ? "minmaxtest: PASS" : "minmaxtest: FAIL");

            DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
            return true;
        }

        private static void Check(string name, Func<(bool Success, string? Detail)> test)
        {
            try
            {
                (bool success, string? detail) = test();
                if (success)
                {
                    passed++;
                    Console.WriteLine($"  PASS  {name}");
                }
                else
                {
                    failed++;
                    Console.WriteLine($"  FAIL  {name}: {detail ?? "no detail"}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  FAIL  {name}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static (bool, string?) Condition(bool condition, string message) =>
            condition ? (true, null) : (false, message);

        private static (bool Success, string? Detail) Near(double actual, double expected, double tolerance,
            string label)
        {
            if (double.IsFinite(actual) && System.Math.Abs(actual - expected) <= tolerance)
                return (true, null);
            return (false, $"{label} was {actual:G9}, expected {expected:G9}");
        }

        private static (bool, string?) AttributeStoresLimits()
        {
            MinMaxRangeAttribute integerBounds = new(5, 10);
            MinMaxRangeAttribute fractionalBounds = new(-2.5, 4.25);
            FieldInfo field = typeof(RangeProbe).GetField(nameof(RangeProbe.floatRange))!;
            MinMaxRangeAttribute? found = field.GetCustomAttribute<MinMaxRangeAttribute>();
            AttributeUsageAttribute? usage =
                typeof(MinMaxRangeAttribute).GetCustomAttribute<AttributeUsageAttribute>();

            return Condition(
                integerBounds.Min == 5 && integerBounds.Max == 10 &&
                fractionalBounds.Min == -2.5 && fractionalBounds.Max == 4.25 &&
                found != null && found.Min == 5 && found.Max == 10 &&
                usage != null && usage.ValidOn == AttributeTargets.Field && !usage.AllowMultiple,
                "the attribute did not keep its limits, field target or single-use usage");
        }

        private static (bool, string?) SliderNormalizesValues()
        {
            MinMaxSlider slider = new(10, 0, 8, 4);
            if (!Near(slider.Minimum, 0, 0, "Minimum").Success ||
                !Near(slider.Maximum, 10, 0, "Maximum").Success ||
                !Near(slider.LowerValue, 4, 0, "LowerValue").Success ||
                !Near(slider.UpperValue, 8, 0, "UpperValue").Success)
            {
                return (false,
                    $"limits became {slider.Minimum}-{slider.Maximum}, values " +
                    $"{slider.LowerValue}-{slider.UpperValue}; expected limits 0-10 and values 4-8");
            }

            slider.SetValues(-5, 50);
            if (!Near(slider.LowerValue, 0, 0, "clamped lower").Success ||
                !Near(slider.UpperValue, 10, 0, "clamped upper").Success)
            {
                return (false, $"values did not clamp to the limits ({slider.LowerValue}-{slider.UpperValue})");
            }

            slider.SetValues(9, 3);
            if (!Near(slider.LowerValue, 3, 0, "ordered lower").Success ||
                !Near(slider.UpperValue, 9, 0, "ordered upper").Success)
            {
                return (false, $"reversed input was not ordered ({slider.LowerValue}-{slider.UpperValue})");
            }

            int changes = 0;
            slider.ValuesChanged += (_, _) => changes++;
            slider.SetValues(2, 7, notify: false);
            int silentChanges = changes;
            slider.SetValues(1, 6, notify: true);
            return Condition(silentChanges == 0 && changes == 1,
                $"notify control raised {silentChanges} silent and {changes - silentChanges} notified changes");
        }

        private static (bool, string?) IntegerSliderSnaps()
        {
            MinMaxSlider slider = new(0, 10, 2.4, 7.6, 1, true);
            if (!Near(slider.LowerValue, 2, 0, "snapped lower").Success ||
                !Near(slider.UpperValue, 8, 0, "snapped upper").Success)
            {
                return (false, $"values did not snap ({slider.LowerValue}-{slider.UpperValue})");
            }

            slider.SetValues(4.6, 4.6);
            if (!Near(slider.LowerValue, 5, 0, "snapped equal lower").Success ||
                !Near(slider.UpperValue, 5, 0, "snapped equal upper").Success)
            {
                return (false, $"equal values did not snap ({slider.LowerValue}-{slider.UpperValue})");
            }

            return Condition(slider.SnapToStep && slider.StepFrequency == 1,
                "the integer slider did not report a one-unit snap");
        }

        private static (bool, string?) AllSupportedTypes()
        {
            RangeProbe probe = new();
            StackPanel fields = BuildFields(probe);
            (string Label, string Field, double Lower, double Upper, bool Integral)[] cases =
            [
                ("Float Range", nameof(RangeProbe.floatRange), 5, 9, false),
                ("Int Range", nameof(RangeProbe.intRange), 6, 9, true),
                ("Uint Range", nameof(RangeProbe.uintRange), 5, 8, true),
                ("Half Range", nameof(RangeProbe.halfRange), 5.5, 9.5, false),
                ("Double Range", nameof(RangeProbe.doubleRange), 5.25, 9.75, false),
            ];

            foreach ((string label, string field, double lower, double upper, bool integral) in cases)
            {
                (MinMaxSlider Slider, NumericUpDown[] Boxes)? editor = GetRangeEditor(fields, label);
                if (editor is not { } rangeEditor)
                    return (false, $"'{label}' did not build a two-handle range editor");

                MinMaxSlider slider = rangeEditor.Slider;
                if (!Near(slider.Minimum, 5, 0, $"{label} minimum").Success ||
                    !Near(slider.Maximum, 10, 0, $"{label} maximum").Success)
                {
                    return (false, $"'{label}' limits were {slider.Minimum}-{slider.Maximum}, expected 5-10");
                }
                if (!Near(slider.LowerValue, lower, 1e-4, $"{label} lower").Success ||
                    !Near(slider.UpperValue, upper, 1e-4, $"{label} upper").Success)
                {
                    return (false, $"'{label}' started at {slider.LowerValue}-{slider.UpperValue}, " +
                        $"expected {lower}-{upper}");
                }
                if (slider.SnapToStep != integral || slider.StepFrequency != (integral ? 1 : 0))
                    return (false, $"'{label}' snapping was {slider.SnapToStep} every {slider.StepFrequency}");
                if (!slider.Classes.Contains("field-editor"))
                    return (false, $"'{label}' slider is missing the field-editor class");
                if (!rangeEditor.Boxes.All(box => box.Classes.Contains("props-range-box")))
                    return (false, $"'{label}' value boxes are missing the props-range-box class");

                (double readLower, double readUpper) = ReadRange(probe, field);
                if (!Near(readLower, slider.LowerValue, 1e-4, $"{label} stored lower").Success ||
                    !Near(readUpper, slider.UpperValue, 1e-4, $"{label} stored upper").Success)
                {
                    return (false, $"'{label}' box values did not match the field");
                }
            }

            Control? plain = FindEditor(fields, "Plain Vector");
            return Condition(plain is Grid plainGrid &&
                !plainGrid.Children.OfType<MinMaxSlider>().Any() &&
                plainGrid.Children.OfType<NumericUpDown>().Count() == 2,
                "a plain float2 field did not keep its two axis boxes");
        }

        private static (bool, string?) PrivateFieldIsIncluded()
        {
            StackPanel fields = BuildFields(new RangeProbe());
            (MinMaxSlider Slider, NumericUpDown[] Boxes)? editor = GetRangeEditor(fields, "Private Range");
            return Condition(editor is { } rangeEditor &&
                rangeEditor.Slider.Minimum == 0 && rangeEditor.Slider.Maximum == 1 &&
                rangeEditor.Slider.LowerValue == 0.25 && rangeEditor.Slider.UpperValue == 0.75,
                "the private [MinMaxRange] field did not appear as a range slider");
        }

        private static (bool, string?) UnsupportedFieldFallsBack()
        {
            StackPanel fields = BuildFields(new RangeProbe());
            Control? editor = FindEditor(fields, "Unsupported Range");
            return Condition(editor is NumericUpDown &&
                editor.Classes.Contains("field-editor"),
                "a [MinMaxRange] attribute on a scalar field did not fall back to the scalar editor");
        }

        private static (bool, string?) EditorsWriteTypedFields()
        {
            UndoManager.Clear();
            RangeProbe probe = new();
            StackPanel fields = BuildFields(probe);
            (string Label, string Field, double SliderLower, double SliderUpper,
                double BoxLower, double BoxUpper, double Tolerance)[] cases =
            [
                ("Float Range", nameof(RangeProbe.floatRange), 6.25, 9.5, 6.75, 9.25, 1e-5),
                ("Int Range", nameof(RangeProbe.intRange), 6, 9, 7, 10, 0),
                ("Uint Range", nameof(RangeProbe.uintRange), 6, 8, 7, 9, 0),
                ("Half Range", nameof(RangeProbe.halfRange), 5.5, 8.25, 6.5, 9.75, 1e-5),
                ("Double Range", nameof(RangeProbe.doubleRange), 5.125, 9.875, 6.0625, 9.25, 1e-9),
            ];

            foreach (var item in cases)
            {
                (MinMaxSlider Slider, NumericUpDown[] Boxes)? editor = GetRangeEditor(fields, item.Label);
                if (editor is not { } rangeEditor)
                    return (false, $"'{item.Label}' did not build a range editor");

                MinMaxSlider slider = rangeEditor.Slider;
                NumericUpDown lowerBox = rangeEditor.Boxes[0];
                NumericUpDown upperBox = rangeEditor.Boxes[1];

                slider.SetValues(item.SliderLower, item.SliderUpper, notify: true);
                Pump();
                (bool ok, string? detail) = CheckRange(probe, item.Field,
                    item.SliderLower, item.SliderUpper, item.Tolerance, item.Label + " slider");
                if (!ok) return (ok, detail);
                if (!Near(BoxValue(lowerBox), item.SliderLower, item.Tolerance, item.Label + " lower box").Success ||
                    !Near(BoxValue(upperBox), item.SliderUpper, item.Tolerance, item.Label + " upper box").Success)
                {
                    return (false, $"'{item.Label}' boxes did not follow the slider");
                }

                lowerBox.Value = (decimal)item.BoxLower;
                Pump();
                (ok, detail) = CheckRange(probe, item.Field, item.BoxLower, item.SliderUpper,
                    item.Tolerance, item.Label + " lower box edit");
                if (!ok) return (ok, detail);

                upperBox.Value = (decimal)item.BoxUpper;
                Pump();
                (ok, detail) = CheckRange(probe, item.Field, item.BoxLower, item.BoxUpper,
                    item.Tolerance, item.Label + " upper box edit");
                if (!ok) return (ok, detail);
            }

            UndoManager.Clear();
            return (true, null);
        }

        private static (bool, string?) RangeEditsClampAndOrder()
        {
            RangeProbe probe = new();
            StackPanel fields = BuildFields(probe);
            (MinMaxSlider Slider, NumericUpDown[] Boxes)? editor = GetRangeEditor(fields, "Float Range");
            if (editor is not { } rangeEditor) return (false, "the float range editor was not built");

            rangeEditor.Slider.SetValues(-100, 100, notify: true);
            Pump();
            (bool ok, string? detail) = CheckRange(probe, nameof(RangeProbe.floatRange),
                5, 10, 1e-5, "clamped range");
            if (!ok) return (false, detail);

            rangeEditor.Slider.SetValues(8, 6, notify: true);
            Pump();
            (ok, detail) = CheckRange(probe, nameof(RangeProbe.floatRange), 6, 8, 1e-5, "ordered range");
            if (!ok) return (ok, detail);

            rangeEditor.Boxes[0].Value = 7.5m;
            Pump();
            rangeEditor.Boxes[1].Value = 6.5m;
            Pump();
            if (rangeEditor.Slider.LowerValue > rangeEditor.Slider.UpperValue)
                return (false, "the value boxes let the lower bound pass the upper bound");
            if (rangeEditor.Slider.LowerValue < 5 || rangeEditor.Slider.UpperValue > 10)
                return (false, "a value box edit left the slider limits");

            return (true, null);
        }

        private static (bool, string?) VectorSerializationRoundTrip()
        {
            RangeProbe original = new()
            {
                floatRange = new float2(6.5f, 9.5f),
                intRange = new int2(7, 10),
                uintRange = new uint2(6, 9),
                halfRange = new half2(6.5f, 9.5f),
                doubleRange = new double2(5.125, 9.875),
            };
            Dictionary<string, string> data = Serialize.Component(original);
            RangeProbe copy = new();
            Deserialize.SetComponentProperties(copy, data);

            (string Field, double Lower, double Upper, double Tolerance)[] cases =
            [
                (nameof(RangeProbe.floatRange), 6.5, 9.5, 1e-5),
                (nameof(RangeProbe.intRange), 7, 10, 0),
                (nameof(RangeProbe.uintRange), 6, 9, 0),
                (nameof(RangeProbe.halfRange), 6.5, 9.5, 1e-5),
                (nameof(RangeProbe.doubleRange), 5.125, 9.875, 1e-12),
            ];
            foreach ((string field, double lower, double upper, double tolerance) in cases)
            {
                (bool ok, string? detail) = CheckRange(copy, field, lower, upper, tolerance,
                    $"{field} round-trip");
                if (!ok) return (ok, detail);
            }
            return (true, null);
        }

        private static (bool, string?) LegacyVectorTextDeserializes()
        {
            // Older builds had no converter for these types and their ToString() was
            // written to the world file as "int2(x, y)". Existing saves must still load.
            RangeProbe probe = new();
            Deserialize.SetComponentProperties(probe, new Dictionary<string, string>
            {
                [nameof(RangeProbe.intRange)] = "int2(-3, 7)",
                [nameof(RangeProbe.uintRange)] = "uint2(4, 8)",
                [nameof(RangeProbe.halfRange)] = "half2(1.5, 2.5)",
                [nameof(RangeProbe.doubleRange)] = "double2(1.25, 2.75)",
            });

            (string Field, double Lower, double Upper, double Tolerance)[] cases =
            [
                (nameof(RangeProbe.intRange), -3, 7, 0),
                (nameof(RangeProbe.uintRange), 4, 8, 0),
                (nameof(RangeProbe.halfRange), 1.5, 2.5, 1e-5),
                (nameof(RangeProbe.doubleRange), 1.25, 2.75, 1e-12),
            ];
            foreach ((string field, double lower, double upper, double tolerance) in cases)
            {
                (bool ok, string? detail) = CheckRange(probe, field, lower, upper, tolerance,
                    $"{field} legacy text");
                if (!ok) return (ok, detail);
            }
            return (true, null);
        }

        private static (bool, string?) PropertiesWindowRenders()
        {
            World world = new("minmax_ui");
            uint entityId = world.CreateTransformEntity("Range Probe");
            world.AddComponent(entityId, new RangeProbe());

            World? previous = EnterWorld(world);
            Window? host = null;
            try
            {
                Directory.CreateDirectory(artifactDirectory);
                PropertiesWindow properties = new();
                host = new Window
                {
                    Width = 420,
                    Height = 920,
                    Content = properties,
                    Background = new SolidColorBrush(Color.FromRgb(34, 34, 34)),
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    WindowDecorations = WindowDecorations.None,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Position = new PixelPoint(-20000, -20000),
                };
                host.Show();
                Pump();
                LayOut(properties, 420, 920);

                UndoManager.Clear();
                Selection.SelectEntity(entityId, world);
                Pump();
                LayOut(properties, 420, 920);

                List<MinMaxSlider> sliders = FindDescendants<MinMaxSlider>(properties);
                if (sliders.Count != 6)
                    return (false, $"the Properties window built {sliders.Count} range sliders, expected 6");
                foreach (MinMaxSlider slider in sliders)
                {
                    if (slider.Height != 20)
                        return (false, $"a range slider's styled height is {slider.Height}, expected 20");
                    if (!slider.Classes.Contains("field-editor"))
                        return (false, "a range slider lost its field-editor class");
                }

                List<NumericUpDown> boxes = [.. FindDescendants<NumericUpDown>(properties).Where(box => box.Classes.Contains("props-range-box"))];
                if (boxes.Count != 12)
                    return (false, $"the Properties window built {boxes.Count} range value boxes, expected 12");
                if (boxes.Any(box => box.Width != 40))
                    return (false, "the range value boxes did not pick up their stylesheet width");

                Grid? floatRow = FindRowByLabel(properties, "Float Range");
                if (floatRow == null)
                    return (false, "the float range field row was not found in the Properties window");
                Control? floatEditor = floatRow.Children.OfType<Control>()
                    .FirstOrDefault(control => Grid.GetColumn(control) == 1);
                MinMaxSlider? floatSlider = (floatEditor as Grid)?.Children.OfType<MinMaxSlider>().FirstOrDefault();
                if (floatSlider == null)
                    return (false, "the float range field row has no range slider");

                floatSlider.SetValues(6, 9, notify: true);
                Pump();
                RangeProbe? live = world.GetComponent<RangeProbe>(entityId);
                if (live == null)
                    return (false, "the range probe component disappeared from the world");
                (double lower, double upper) = ReadRange(live, nameof(RangeProbe.floatRange));
                if (Math.Abs(lower - 6) > 1e-5 || Math.Abs(upper - 9) > 1e-5)
                    return (false, $"the Properties window edit stored {lower}-{upper}, expected 6-9");

                string path = Path.Combine(artifactDirectory, "properties-minmax-range.png");
                RenderControl(properties, 420, 920, path);
                Console.WriteLine($"        range inspector screenshot -> {path}");
                return (true, null);
            }
            finally
            {
                host?.Close();
                Selection.Clear();
                LeaveWorld(previous);
                UndoManager.Clear();
            }
        }

        private static void EnsureApplication()
        {
            if (Application.Current == null)
                EditorProgram.BuildAvaloniaApp().SetupWithoutStarting();
        }

        private static World? EnterWorld(World world)
        {
            World? previous = WorldManager.CurrentWorld;
            WorldManager.SetWorld(world);
            WorldManager.SwitchWorld(world.Name);
            return previous;
        }

        private static void LeaveWorld(World? previous)
        {
            if (previous == null) return;
            WorldManager.SetWorld(previous);
            WorldManager.SwitchWorld(previous.Name);
        }

        private static (bool Success, string? Detail) CheckRange(object component, string fieldName,
            double lower, double upper, double tolerance, string label)
        {
            (double actualLower, double actualUpper) = ReadRange(component, fieldName);
            if (System.Math.Abs(actualLower - lower) > tolerance ||
                System.Math.Abs(actualUpper - upper) > tolerance)
            {
                return (false,
                    $"{label} stored {actualLower:G9}-{actualUpper:G9}, expected {lower:G9}-{upper:G9}");
            }
            return (true, null);
        }

        private static (double Lower, double Upper) ReadRange(object component, string fieldName)
        {
            FieldInfo field = component.GetType().GetField(fieldName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
            object value = field.GetValue(component)!;
            return value switch
            {
                float2 f2 => (f2.x, f2.y),
                int2 i2 => (i2.x, i2.y),
                uint2 u2 => (u2.x, u2.y),
                half2 h2 => (h2.x, h2.y),
                double2 d2 => (d2.x, d2.y),
                _ => throw new InvalidOperationException($"{fieldName} is not a supported 2D vector"),
            };
        }

        private static double BoxValue(NumericUpDown box) =>
            box.Value.HasValue ? (double)box.Value.Value : double.NaN;

        private static StackPanel BuildFields(IComponent component) =>
            (StackPanel)owner!.BuildDefaultFieldGroups(component, entityId: 0);

        private static (MinMaxSlider Slider, NumericUpDown[] Boxes)? GetRangeEditor(
            StackPanel fields, string label)
        {
            Control? editor = FindEditor(fields, label);
            if (editor is not Grid grid) return null;
            MinMaxSlider? slider = grid.Children.OfType<MinMaxSlider>().FirstOrDefault();
            NumericUpDown[] boxes = [.. grid.Children.OfType<NumericUpDown>()];
            return slider != null && boxes.Length == 2 ? (slider, boxes) : null;
        }

        private static Control? FindEditor(StackPanel fields, string label)
        {
            Grid? row = fields.Children.OfType<Grid>().FirstOrDefault(grid =>
                grid.Children.OfType<TextBlock>().Any(text => text.Text == label));
            return row?.Children.OfType<Control>().FirstOrDefault(control => Grid.GetColumn(control) == 1);
        }

        private static Grid? FindRowByLabel(Control root, string label)
        {
            foreach (Grid grid in FindDescendants<Grid>(root))
            {
                if (grid.Children.OfType<TextBlock>().Any(text => text.Text == label)) return grid;
            }
            return null;
        }

        private static List<T> FindDescendants<T>(Control root) where T : Control
        {
            List<T> found = [];
            void Walk(Control control)
            {
                if (control is T match) found.Add(match);
                foreach (Control child in control.GetVisualChildren().OfType<Control>()) Walk(child);
            }
            Walk(root);
            return found;
        }

        private static void Pump()
        {
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
            Dispatcher.UIThread.RunJobs();
        }

        private static void LayOut(Control control, double width, double height)
        {
            control.Measure(new Size(width, height));
            control.Arrange(new Rect(0, 0, width, height));
            Dispatcher.UIThread.RunJobs();
        }

        private static void RenderControl(Control control, double width, double height, string path)
        {
            LayOut(control, width, height);
            PixelSize pixelSize = new(
                (int)System.Math.Ceiling(control.Bounds.Width),
                (int)System.Math.Ceiling(control.Bounds.Height));
            if (pixelSize.Width <= 0 || pixelSize.Height <= 0)
                throw new InvalidOperationException("the Properties window laid out to an empty size");

            using RenderTargetBitmap bitmap = new(pixelSize, new Avalonia.Vector(96, 96));
            bitmap.Render(control);
            using FileStream stream = File.Create(path);
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        }

        private static string GetString(string[] args, string name, string fallback)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
        }

        private static bool HasFlag(string[] args, string name) => Array.IndexOf(args, name) >= 0;

        private sealed class RangeProbe : IComponent
        {
            [DisplayName("Float Range")]
            [MinMaxRange(5, 10)]
            public float2 floatRange = new(5f, 9f);

            [DisplayName("Int Range")]
            [MinMaxRange(5, 10)]
            public int2 intRange = new(6, 9);

            [DisplayName("Uint Range")]
            [MinMaxRange(5, 10)]
            public uint2 uintRange = new(5, 8);

            [DisplayName("Half Range")]
            [MinMaxRange(5, 10)]
            public half2 halfRange = new(5.5f, 9.5f);

            [DisplayName("Double Range")]
            [MinMaxRange(5, 10)]
            public double2 doubleRange = new(5.25, 9.75);

            [DisplayName("Private Range")]
            [MinMaxRange(0, 1)]
            private float2 privateRange = new(0.25f, 0.75f);

            [DisplayName("Unsupported Range")]
            [MinMaxRange(0, 1)]
            public float unsupportedRange = 0.5f;

            [DisplayName("Plain Vector")]
            public float2 plainVector = new(0f, 0f);

            public IComponent Clone() => new RangeProbe
            {
                floatRange = floatRange,
                intRange = intRange,
                uintRange = uintRange,
                halfRange = halfRange,
                doubleRange = doubleRange,
                privateRange = privateRange,
                unsupportedRange = unsupportedRange,
                plainVector = plainVector,
            };
        }
    }
}
