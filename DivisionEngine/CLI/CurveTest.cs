//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.MathUtilities;
using DivisionEngine.Serialization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Math = System.Math;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Headless regression checks for <see cref="Curve"/>: cubic evaluation, weighted
    /// tangents, wrap modes, key editing, cloning and project serialization. Run with
    /// <c>DivisionEngine.Editor.exe --cli curvetest</c>.
    /// </summary>
    internal static class CurveTest
    {
        private static int passed;
        private static int failed;

        /// <summary>Runs the curve checks.</summary>
        /// <param name="args">CLI arguments (unused).</param>
        /// <returns>True when the command was handled.</returns>
        public static bool Run(string[] args)
        {
            passed = 0;
            failed = 0;
            Console.WriteLine("divisioncli curvetest: animation curve checks");

            Check("empty curves evaluate to zero", EmptyCurveEvaluatesToZero);
            Check("single key is constant", SingleKeyIsConstant);
            Check("linear curve matches its keys", LinearCurveMatchesKeys);
            Check("linear curve clamps outside its range", LinearCurveClamps);
            Check("flat-tangent curve eases in and out", EaseInOutCurveIsSmooth);
            Check("explicit Hermite tangents shape the segment", HermiteTangentsShapeCurve);
            Check("weighted tangents bend the segment", WeightedTangentsBendCurve);
            Check("default weights match the Hermite curve", DefaultWeightsMatchHermite);
            Check("unweighted keys ignore weight values", UnweightedKeysIgnoreWeights);
            Check("loop wrap repeats the curve", LoopWrapRepeats);
            Check("ping-pong wrap reflects the curve", PingPongWrapReflects);
            Check("once/default/clamp-forever hold endpoints", OtherWrapModesClamp);
            Check("keys stay sorted when added", AddKeyKeepsSorted);
            Check("duplicate times replace keys", AddKeyReplacesDuplicateTime);
            Check("MoveKey re-sorts and preserves tangents", MoveKeyPreservesShape);
            Check("RemoveKey shrinks the curve", RemoveKeyShrinksCurve);
            Check("SmoothTangents evens out a key", SmoothTangentsEvensOut);
            Check("clone and equality are deep", CloneIsDeep);
            Check("curve text round-trips exactly", TextRoundTrip);
            Check("malformed curve text falls back safely", MalformedTextFallsBack);
            Check("component serialization round-trips a curve", ComponentSerializationRoundTrip);
            Check("curve serialization is culture independent", CultureIndependentSerialization);

            if (HasFlag(args, "--ui"))
            {
                string output = GetString(args, "--out", Path.Combine("artifacts", "curve-field.png"));
                Check($"curve field renders to {output}", () => RenderFieldPreview(output));
            }

            Console.WriteLine();
            Console.WriteLine($"{{\"checks\":{passed + failed},\"passed\":{passed},\"failed\":{failed}}}");
            Console.WriteLine(failed == 0 ? "curvetest: PASS" : "curvetest: FAIL");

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

        private static (bool, string?) Near(float actual, float expected, float tolerance = 1e-4f,
            string? label = null)
        {
            if (Math.Abs(actual - expected) <= tolerance) return (true, null);
            return (false, $"{label ?? "value"} was {actual:G9}, expected {expected:G9}");
        }

        private static (bool, string?) Condition(bool condition, string message) =>
            condition ? (true, null) : (false, message);

        private static (bool, string?) EmptyCurveEvaluatesToZero()
        {
            Curve curve = new();
            return Condition(curve.Length == 0 && curve.Evaluate(0f) == 0f && curve.Evaluate(100f) == 0f,
                "an empty curve should report no keys and evaluate to zero");
        }

        private static (bool, string?) SingleKeyIsConstant()
        {
            Curve curve = new();
            curve.AddKey(3f, 0.75f);
            return Condition(
                Math.Abs(curve.Evaluate(-10f) - 0.75f) < 1e-6f &&
                Math.Abs(curve.Evaluate(3f) - 0.75f) < 1e-6f &&
                Math.Abs(curve.Evaluate(10f) - 0.75f) < 1e-6f,
                "a one-key curve should return its value everywhere");
        }

        private static (bool, string?) LinearCurveMatchesKeys()
        {
            Curve curve = Curve.Linear(0f, 0f, 1f, 1f);
            (bool success, string? detail) = Near(curve.Evaluate(0.25f), 0.25f, label: "Evaluate(0.25)");
            if (!success) return (success, detail);

            (success, detail) = Near(curve.Evaluate(0.5f), 0.5f, label: "Evaluate(0.5)");
            if (!success) return (success, detail);

            return Near(curve.Evaluate(0.75f), 0.75f, label: "Evaluate(0.75)");
        }

        private static (bool, string?) LinearCurveClamps()
        {
            Curve curve = Curve.Linear(0f, 2f, 1f, 4f);
            (bool success, string? detail) = Near(curve.Evaluate(-5f), 2f, label: "Evaluate(-5)");
            if (!success) return (success, detail);
            (success, detail) = Near(curve.Evaluate(float.NegativeInfinity), 2f, label: "Evaluate(-inf)");
            if (!success) return (success, detail);
            (success, detail) = Near(curve.Evaluate(float.PositiveInfinity), 4f, label: "Evaluate(+inf)");
            if (!success) return (success, detail);
            return Near(curve.Evaluate(5f), 4f, label: "Evaluate(5)");
        }

        private static (bool, string?) EaseInOutCurveIsSmooth()
        {
            Curve curve = Curve.EaseInOut(0f, 0f, 1f, 1f);
            (bool success, string? detail) = Near(curve.Evaluate(0.5f), 0.5f, label: "Evaluate(0.5)");
            if (!success) return (success, detail);

            (success, detail) = Near(curve.Evaluate(0.25f), 0.15625f, label: "Evaluate(0.25)");
            if (!success) return (success, detail);

            (success, detail) = Near(curve.Evaluate(0.75f), 0.84375f, label: "Evaluate(0.75)");
            if (!success) return (success, detail);

            // Flat tangents must start slower than the linear curve, never faster.
            return Condition(curve.Evaluate(0.1f) < 0.1f && curve.Evaluate(0.9f) > 0.9f,
                "flat tangents should ease into and out of the keys");
        }

        private static (bool, string?) HermiteTangentsShapeCurve()
        {
            Curve curve = Curve.Linear(0f, 0f, 1f, 1f);
            curve[0] = new CurveKey(0f, 0f, 2f, 2f);
            curve[1] = new CurveKey(1f, 1f, 2f, 2f);

            // u = 0.25: h00 = 0.84375, h10 = 0.140625, h01 = 0.15625, h11 = -0.046875.
            float expected = (0.84375f * 0f) + (0.140625f * 1f * 2f) + (0.15625f * 1f) +
                             (-0.046875f * 1f * 2f);
            return Near(curve.Evaluate(0.25f), expected, label: "Evaluate(0.25)");
        }

        private static (bool, string?) WeightedTangentsBendCurve()
        {
            Curve unweighted = Curve.EaseInOut(0f, 0f, 1f, 1f);
            Curve weighted = Curve.EaseInOut(0f, 0f, 1f, 1f);
            CurveKey first = weighted[0];
            first.weightedMode = CurveWeightedMode.Both;
            first.outWeight = 0.85f;
            first.inWeight = 0.85f;
            weighted[0] = first;

            CurveKey last = weighted[1];
            last.weightedMode = CurveWeightedMode.Both;
            last.outWeight = 0.15f;
            last.inWeight = 0.15f;
            weighted[1] = last;

            (bool success, string? detail) = Near(weighted.Evaluate(0f), 0f, label: "weighted start");
            if (!success) return (success, detail);

            (success, detail) = Near(weighted.Evaluate(1f), 1f, label: "weighted end");
            if (!success) return (success, detail);

            // Zero tangents with asymmetric weights still shift the midpoint because the
            // Bezier control points sit at different distances from the keys.
            float difference = Math.Abs(weighted.Evaluate(0.5f) - unweighted.Evaluate(0.5f));
            return Condition(difference > 0.01f,
                $"weighted curve should differ from the unweighted midpoint, delta was {difference:G9}");
        }

        private static (bool, string?) DefaultWeightsMatchHermite()
        {
            Curve baseline = Curve.EaseInOut(0f, 0f, 1f, 1f);
            Curve weighted = Curve.EaseInOut(0f, 0f, 1f, 1f);
            for (int i = 0; i < weighted.Length; i++)
            {
                CurveKey key = weighted[i];
                key.inWeight = CurveKey.DefaultWeight;
                key.outWeight = CurveKey.DefaultWeight;
                key.weightedMode = CurveWeightedMode.Both;
                weighted[i] = key;
            }

            for (float t = 0f; t <= 1f; t += 0.0625f)
            {
                (bool success, string? detail) = Near(weighted.Evaluate(t), baseline.Evaluate(t),
                    label: $"Evaluate({t})");
                if (!success) return (success, detail);
            }
            return (true, null);
        }

        private static (bool, string?) UnweightedKeysIgnoreWeights()
        {
            Curve baseline = Curve.EaseInOut(0f, 0f, 1f, 1f);
            Curve modified = Curve.EaseInOut(0f, 0f, 1f, 1f);
            CurveKey first = modified[0];
            first.outWeight = 1f;
            first.inWeight = 0f;
            first.weightedMode = CurveWeightedMode.None;
            modified[0] = first;

            for (float t = 0f; t <= 1f; t += 0.125f)
            {
                (bool success, string? detail) = Near(modified.Evaluate(t), baseline.Evaluate(t),
                    label: $"Evaluate({t})");
                if (!success) return (success, detail);
            }
            return (true, null);
        }

        private static (bool, string?) LoopWrapRepeats()
        {
            Curve curve = Curve.Linear(0f, 0f, 1f, 1f);
            curve.PreWrapMode = CurveWrapMode.Loop;
            curve.PostWrapMode = CurveWrapMode.Loop;

            (bool success, string? detail) = Near(curve.Evaluate(-0.25f), 0.75f, label: "Evaluate(-0.25)");
            if (!success) return (success, detail);

            (success, detail) = Near(curve.Evaluate(1.25f), 0.25f, label: "Evaluate(1.25)");
            if (!success) return (success, detail);

            return Near(curve.Evaluate(2.75f), 0.75f, label: "Evaluate(2.75)");
        }

        private static (bool, string?) PingPongWrapReflects()
        {
            Curve curve = Curve.Linear(0f, 0f, 1f, 1f);
            curve.PreWrapMode = CurveWrapMode.PingPong;
            curve.PostWrapMode = CurveWrapMode.PingPong;

            (bool success, string? detail) = Near(curve.Evaluate(1.25f), 0.75f, label: "Evaluate(1.25)");
            if (!success) return (success, detail);

            (success, detail) = Near(curve.Evaluate(-0.25f), 0.25f, label: "Evaluate(-0.25)");
            if (!success) return (success, detail);

            return Near(curve.Evaluate(-1.25f), 0.75f, label: "Evaluate(-1.25)");
        }

        private static (bool, string?) OtherWrapModesClamp()
        {
            foreach (CurveWrapMode mode in new[]
            {
                CurveWrapMode.Once,
                CurveWrapMode.Default,
                CurveWrapMode.Clamp,
                CurveWrapMode.ClampForever,
            })
            {
                Curve curve = Curve.Linear(0f, 2f, 1f, 4f);
                curve.PreWrapMode = mode;
                curve.PostWrapMode = mode;

                (bool success, string? detail) = Near(curve.Evaluate(-100f), 2f, label: $"{mode} pre");
                if (!success) return (success, detail);

                (success, detail) = Near(curve.Evaluate(100f), 4f, label: $"{mode} post");
                if (!success) return (success, detail);
            }
            return (true, null);
        }

        private static (bool, string?) AddKeyKeepsSorted()
        {
            Curve curve = new();
            int indexOne = curve.AddKey(1f, 0f);
            int indexZero = curve.AddKey(0f, 1f);
            int indexHalf = curve.AddKey(0.5f, 0.25f);

            if (indexOne != 0 || indexZero != 0 || indexHalf != 1)
                return (false, $"unexpected indices {indexOne}, {indexZero}, {indexHalf}");

            CurveKey[] keys = curve.Keys;
            return Condition(keys.Length == 3 &&
                             keys[0].time == 0f && keys[1].time == 0.5f && keys[2].time == 1f,
                "keys should be ordered by time");
        }

        private static (bool, string?) AddKeyReplacesDuplicateTime()
        {
            Curve curve = Curve.Linear(0f, 0f, 1f, 1f);
            int index = curve.AddKey(0.5f, 7f);
            return Condition(curve.Length == 3 && index == 1 && curve[1].value == 7f,
                $"duplicate time should replace the key, length={curve.Length}, index={index}");
        }

        private static (bool, string?) MoveKeyPreservesShape()
        {
            Curve curve = Curve.EaseInOut(0f, 0f, 1f, 1f);
            float before = curve[0].outTangent;
            int index = curve.MoveKey(0, new CurveKey(2f, 5f, before, before));
            return Condition(index == 1 && curve.Length == 2 &&
                             curve[0].time == 1f && curve[1].time == 2f &&
                             curve[1].value == 5f && curve[1].inTangent == before,
                "MoveKey should re-sort the moved key and keep its tangents");
        }

        private static (bool, string?) RemoveKeyShrinksCurve()
        {
            Curve curve = Curve.Linear(0f, 0f, 1f, 1f);
            curve.RemoveKey(0);
            return Condition(curve.Length == 1 && curve[0].time == 1f,
                "RemoveKey should remove the requested key");
        }

        private static (bool, string?) SmoothTangentsEvensOut()
        {
            Curve curve = new();
            curve.AddKey(0f, 0f);
            curve.AddKey(1f, 1f);
            curve.AddKey(2f, 2f);
            curve.SmoothTangents(1, 1f);

            (bool success, string? detail) = Near(curve[1].inTangent, 1f, label: "in tangent");
            if (!success) return (success, detail);
            (success, detail) = Near(curve[1].outTangent, 1f, label: "out tangent");
            if (!success) return (success, detail);

            // A local maximum must flatten rather than overshoot.
            Curve peak = new();
            peak.AddKey(0f, 0f);
            peak.AddKey(1f, 1f);
            peak.AddKey(2f, 0f);
            peak.SmoothTangents(1, 1f);
            (success, detail) = Near(peak[1].inTangent, 0f, label: "peak tangent");
            if (!success) return (success, detail);

            // A zero weight leaves the key flat.
            curve.SmoothTangents(0, 0f);
            return Near(curve[0].outTangent, 0f, label: "weight zero tangent");
        }

        private static (bool, string?) CloneIsDeep()
        {
            Curve original = Curve.EaseInOut(0f, 0f, 1f, 1f);
            Curve clone = original.Clone();
            if (!original.Equals(clone)) return (false, "clone should equal the original");

            CurveKey key = clone[0];
            key.value = 3f;
            clone[0] = key;
            return Condition(!original.Equals(clone) && original[0].value == 0f,
                "editing the clone should not modify the original");
        }

        private static (bool, string?) TextRoundTrip()
        {
            Curve original = new()
            {
                PreWrapMode = CurveWrapMode.Loop,
                PostWrapMode = CurveWrapMode.PingPong
            };
            original.AddKey(new CurveKey(0f, 0.25f, 0.5f, -0.5f, 0.2f, 0.8f, CurveWeightedMode.Both));
            original.AddKey(new CurveKey(0.5f, 1.5f, 2f, -2f, 0.75f, 0.125f, CurveWeightedMode.In));
            original.AddKey(new CurveKey(2f, -1f));

            string text = original.ToString();
            Curve parsed = Curve.Parse(text);
            if (!original.Equals(parsed)) return (false, $"parsed curve differs from original: {text}");
            return Condition(parsed.ToString() == text, "re-serializing the parsed curve should be stable");
        }

        private static (bool, string?) MalformedTextFallsBack()
        {
            Curve parsed = Curve.Parse("(Curve:not,a,curve");
            Curve missing = Curve.Parse(null);
            return Condition(parsed.Length == 0 && missing.Length == 0,
                "malformed or missing curve text should return an empty curve");
        }

        private static (bool, string?) ComponentSerializationRoundTrip()
        {
            CurveTestComponent source = new()
            {
                curve = Curve.Linear(0f, 1f, 2f, 3f),
            };
            source.curve.PreWrapMode = CurveWrapMode.Loop;
            source.curve.PostWrapMode = CurveWrapMode.Clamp;

            string json = JsonSerializer.Serialize(new ComponentData(source));
            ComponentData? data = JsonSerializer.Deserialize<ComponentData>(json);
            if (data == null) return (false, "component data did not deserialize");

            CurveTestComponent loaded = new();
            Deserialize.SetComponentProperties(loaded, data.Properties);

            if (!source.curve.Equals(loaded.curve))
                return (false, $"loaded curve differs: {loaded.curve}");
            return Condition(data.Properties.ContainsKey("curve"),
                "serialized properties should contain the curve field");
        }

        private static (bool, string?) CultureIndependentSerialization()
        {
            CultureInfo previousCulture = CultureInfo.CurrentCulture;
            CultureInfo previousUiCulture = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("de-DE");
                CultureInfo.CurrentUICulture = CultureInfo.CurrentCulture;

                Curve curve = Curve.EaseInOut(0.25f, 0.5f, 1.75f, 2.5f);
                string text = curve.ToString();
                Curve parsed = Curve.Parse(text);
                return Condition(curve.Equals(parsed) && !text.Contains("0,25"),
                    $"culture-sensitive formatting leaked into: {text}");
            }
            finally
            {
                CultureInfo.CurrentCulture = previousCulture;
                CultureInfo.CurrentUICulture = previousUiCulture;
            }
        }

        /// <summary>Minimal component used to exercise the world-file field serializer.</summary>
        private sealed class CurveTestComponent : IComponent
        {
            public Curve curve = Curve.EaseInOut(0f, 0f, 1f, 1f);

            public IComponent Clone() => new CurveTestComponent { curve = curve.Clone() };
        }

        private static bool HasFlag(string[] args, string flag) =>
            Array.Exists(args, argument => string.Equals(argument, flag, StringComparison.OrdinalIgnoreCase));

        private static string GetString(string[] args, string name, string fallback)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            }
            return fallback;
        }

        /// <summary>
        /// Renders the real inspector control offscreen so the CLI can produce a visual
        /// artifact for the curve field without opening the whole editor.
        /// </summary>
        private static (bool Success, string? Detail) RenderFieldPreview(string outputPath)
        {
            Window? window = null;
            try
            {
                EditorProgram.BuildAvaloniaApp().SetupWithoutStarting();

                Curve curve = Curve.EaseInOut(0f, 0f, 1f, 1f);
                curve.AddKey(new CurveKey(0.5f, 0.72f));

                CurveFieldPreview compact = new(curve) { Width = 300 };
                CurveFieldControl editor = new(curve, canvasHeight: 220, showCloseButton: true) { Width = 400 };

                StackPanel content = new()
                {
                    Spacing = 5,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = "Inspector field",
                            FontSize = 10,
                            Foreground = new SolidColorBrush(Color.FromRgb(170, 170, 170)),
                        },
                        compact,
                        new TextBlock
                        {
                            Text = "Popup editor",
                            FontSize = 10,
                            Foreground = new SolidColorBrush(Color.FromRgb(170, 170, 170)),
                            Margin = new Thickness(0, 8, 0, 0),
                        },
                        editor,
                    },
                };
                Border host = new()
                {
                    Background = new SolidColorBrush(Color.FromRgb(20, 20, 20)),
                    Padding = new Thickness(14),
                    Child = content,
                };

                // Host the control in an off-screen window so Avalonia applies the
                // application's control themes (buttons, combo boxes, material icons).
                window = new Window
                {
                    Width = 460,
                    Height = 480,
                    Content = host,
                    Background = new SolidColorBrush(Color.FromRgb(20, 20, 20)),
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    SystemDecorations = Avalonia.Controls.WindowDecorations.None,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Position = new PixelPoint(-20000, -20000),
                };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                host.Measure(new Size(460, double.PositiveInfinity));
                host.Arrange(new Rect(host.DesiredSize));
                Dispatcher.UIThread.RunJobs();

                PixelSize pixelSize = new(
                    (int)Math.Ceiling(host.DesiredSize.Width),
                    (int)Math.Ceiling(host.DesiredSize.Height));
                if (pixelSize.Width <= 0 || pixelSize.Height <= 0)
                    return (false, "control laid out to an empty size");

                using RenderTargetBitmap bitmap = new(pixelSize, new Avalonia.Vector(96, 96));
                bitmap.Render(host);

                string fullPath = Path.GetFullPath(outputPath);
                string? directory = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                using (FileStream stream = File.Create(fullPath)) bitmap.Save(stream);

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
    }
}
