//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DivisionEngine.Components.FieldAttributes;
using DivisionEngine.Editor.Undo;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Regression checks for the Properties window field editors. Invoked as
    /// <c>DivisionEngine.Editor.exe --cli propertiestest [--ui] [--out &lt;dir&gt;]</c>.
    /// </summary>
    /// <remarks>
    /// The checks host the real <see cref="PropertiesWindow"/> in an offscreen window, select a
    /// probe entity and drive the controls the way a user would. They assert observable behaviour:
    /// typing a valid number moves the paired slider and the live scene value, out-of-range typing
    /// clamps the slider, component and committed text to the [Range] limits, long labels wrap at a
    /// natural per-row width without clipping or squeezing the editor, and a burst of typing stays
    /// one undo step.
    /// </remarks>
    internal static class PropertiesFieldTest
    {
        private const double NarrowWidth = 280;
        private const double WideWidth = 420;
        private const double HostHeight = 600;
        private const double MinUsableEditorWidth = 108;
        private const double MaxLabelGap = 32;
        private const double Tolerance = 1e-4;

        private const string ShortLabel = "Wind";
        private const string LongLabel = "Ocean Wind Direction Deg";
        private const string IntLabel = "Samples";
        private const string DenoiseLabel = "Denoise Temporal Weight";
        private const string SunLabel = "Sun Disc Size";
        private const string LegacyLabel = "Legacy Coverage";
        private const string PlainLabel = "Plain Scalar";

        private static readonly string[] AllLabels =
            [ShortLabel, LongLabel, IntLabel, DenoiseLabel, SunLabel, LegacyLabel, PlainLabel];

        private static int passed;
        private static int failed;
        private static string artifactDirectory = string.Empty;

        /// <summary>Runs every Properties field-editor check. Exits 1 when any check fails.</summary>
        public static bool Run(string[] args)
        {
            passed = 0;
            failed = 0;
            artifactDirectory = Path.GetFullPath(GetString(args, "--out",
                Path.Combine(System.Environment.CurrentDirectory, "artifacts", "properties-fields")));

            Console.WriteLine("divisioncli propertiestest: Properties window field-editor checks");
            EnsureApplication();

            Check("probe rows build sliders and number boxes", ProbeRowsBuild);
            Check("typing a number moves the slider and live component", TypingMovesSliderAndComponentLive);
            Check("out-of-range typing clamps slider, component and committed box", OutOfRangeClamps);
            Check("out-of-range integer typing clamps and commits too", IntegerOutOfRangeClamps);
            Check("at Min>0, clearing and Enter restores the slider value (not 0 or Min)", ClearAtMinAboveZeroEnterRestores);
            Check("at Min>0, clearing and focus loss restores the slider value (not 0 or Min)", ClearAtMinAboveZeroFocusLossRestores);
            Check("a loaded out-of-range field displays clamped without rewriting storage", LoadedOutOfRangeIsNotRewritten);
            Check("typing and Enter normalizes a loaded out-of-range field", LoadedOutOfRangeNormalizesOnEdit);
            Check("at 0, an in-range 0.004 displays and stays 0.004 after Enter and focus loss", InRangeSmallValueSurvivesCommit);
            Check("a small-coverage range keeps 0.0093 and clamps -5 to 0.001, not 0", SmallCoverageRangePrecision);
            Check("at 280 labels show full text, wrap and never ellipsize", NarrowLabelsAreComplete);
            Check("at 280 the long label wraps and editors keep usable width", NarrowLongLabelWraps);
            Check("at 280 short-label editors start left of the long-label editor", NarrowEditorsAreRagged);
            Check("at 420 labels size naturally without clipping", WideLabelsSizeNaturally);
            Check("a burst of range typing is one undo step", RangeEditsUndoCleanly);

            if (HasFlag(args, "--ui"))
                Check($"Properties window screenshots render to {artifactDirectory}", ScreenshotsRender);
            else
                Console.WriteLine("  SKIP  Properties window screenshots (pass --ui)");

            Console.WriteLine();
            Console.WriteLine($"{{\"checks\":{passed + failed},\"passed\":{passed},\"failed\":{failed}}}");
            Console.WriteLine(failed == 0 ? "propertiestest: PASS" : "propertiestest: FAIL");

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

        private static (bool, string?) ProbeRowsBuild()
        {
            return InWindow(WideWidth, session =>
            {
                if (FindAllRows(session, out string? detail) is not { } rows)
                    return (false, detail);

                foreach ((string label, FieldRow row) in rows)
                {
                    if (row.Box == null)
                        return (false, $"'{label}' did not build a number box");
                    if (InnerTextBox(row.Box) == null)
                        return (false, $"'{label}' has no inner text box to type into");
                }

                FieldRow shortRow = RowFor(rows, ShortLabel);
                FieldRow longRow = RowFor(rows, LongLabel);
                FieldRow intRow = RowFor(rows, IntLabel);
                FieldRow denoiseRow = RowFor(rows, DenoiseLabel);
                FieldRow sunRow = RowFor(rows, SunLabel);
                FieldRow legacyRow = RowFor(rows, LegacyLabel);
                FieldRow plainRow = RowFor(rows, PlainLabel);
                if (shortRow.Slider == null || longRow.Slider == null || intRow.Slider == null ||
                    denoiseRow.Slider == null || sunRow.Slider == null || legacyRow.Slider == null)
                {
                    return (false, "a [Range] field did not build a paired slider");
                }
                if (plainRow.Slider != null)
                    return (false, $"the non-range field '{PlainLabel}' unexpectedly built a slider");

                if (!Close(shortRow.Slider.Minimum, 0) || !Close(shortRow.Slider.Maximum, 10) ||
                    !Close(longRow.Slider.Minimum, 0) || !Close(longRow.Slider.Maximum, 360) ||
                    !Close(intRow.Slider.Minimum, 0) || !Close(intRow.Slider.Maximum, 10) ||
                    !Close(denoiseRow.Slider.Minimum, 0.02) || !Close(denoiseRow.Slider.Maximum, 0.5) ||
                    !Close(sunRow.Slider.Minimum, 0.001) || !Close(sunRow.Slider.Maximum, 0.5) ||
                    !Close(legacyRow.Slider.Minimum, 0) || !Close(legacyRow.Slider.Maximum, 1))
                {
                    return (false, "the sliders did not take their limits from the [Range] attribute");
                }

                return (true, null);
            });
        }

        private static (bool, string?) TypingMovesSliderAndComponentLive()
        {
            return InWindow(WideWidth, session =>
            {
                FieldRow? row = FindRow(session, LongLabel);
                if (row?.Slider == null || row.Box == null)
                    return (false, $"the '{LongLabel}' range editor was not built");
                FieldProbe? probe = LiveProbe(session);
                if (probe == null) return (false, "the probe component is not in the live world");

                // Type a valid intermediate value, pump, then finish the number.
                Type(row.Box, "1");
                if (!Close(row.Slider.Value, 1) || !Close(probe.oceanWindDirectionDeg, 1))
                {
                    return (false,
                        $"after typing '1': slider={row.Slider.Value:G9}, component={probe.oceanWindDirectionDeg:G9}; expected both 1");
                }

                Type(row.Box, "7.5");
                if (!Close(row.Slider.Value, 7.5) || !Close(probe.oceanWindDirectionDeg, 7.5))
                {
                    return (false,
                        $"after typing '7.5': slider={row.Slider.Value:G9}, component={probe.oceanWindDirectionDeg:G9}; expected both 7.5");
                }

                if (!Close(row.Slider.Value, probe.oceanWindDirectionDeg))
                {
                    return (false,
                        $"the slider ({row.Slider.Value:G9}) and live component ({probe.oceanWindDirectionDeg:G9}) disagree");
                }

                return (true, null);
            });
        }

        private static (bool, string?) OutOfRangeClamps()
        {
            return InWindow(WideWidth, session =>
            {
                FieldRow? row = FindRow(session, ShortLabel);
                if (row?.Slider == null || row.Box == null)
                    return (false, $"the '{ShortLabel}' range editor was not built");
                FieldProbe? probe = LiveProbe(session);
                if (probe == null) return (false, "the probe component is not in the live world");

                Type(row.Box, "999");
                if (!Close(row.Slider.Value, 10) || !Close(probe.wind, 10))
                {
                    return (false,
                        $"typing '999' left slider={row.Slider.Value:G9}, component={probe.wind:G9}; expected both clamped live to 10");
                }

                CommitWithEnter(row.Box);
                if (!TryReadShownNumber(row.Box, out double shownUpper) || !Close(shownUpper, 10) || !Close(BoxNumber(row.Box), 10))
                {
                    return (false,
                        $"after Enter the box shows '{ShownText(row.Box)}' (Value={BoxNumber(row.Box):G9}); expected the clamped 10");
                }
                if (!Close(row.Slider.Value, 10) || !Close(probe.wind, 10))
                {
                    return (false,
                        $"after Enter the clamp did not stick: slider={row.Slider.Value:G9}, component={probe.wind:G9}");
                }

                Type(row.Box, "-5");
                if (!Close(row.Slider.Value, 0) || !Close(probe.wind, 0))
                {
                    return (false,
                        $"typing '-5' left slider={row.Slider.Value:G9}, component={probe.wind:G9}; expected both clamped live to 0");
                }

                CommitWithFocusLoss(row.Box);
                if (!TryReadShownNumber(row.Box, out double shownLower) || !Close(shownLower, 0) || !Close(BoxNumber(row.Box), 0))
                {
                    return (false,
                        $"after focus loss the box shows '{ShownText(row.Box)}' (Value={BoxNumber(row.Box):G9}); expected the clamped 0");
                }
                if (!Close(row.Slider.Value, 0) || !Close(probe.wind, 0))
                {
                    return (false,
                        $"after focus loss the clamp did not stick: slider={row.Slider.Value:G9}, component={probe.wind:G9}");
                }

                return (true, null);
            });
        }

        private static (bool, string?) IntegerOutOfRangeClamps()
        {
            return InWindow(WideWidth, session =>
            {
                FieldRow? row = FindRow(session, IntLabel);
                if (row?.Slider == null || row.Box == null)
                    return (false, $"the '{IntLabel}' range editor was not built");
                FieldProbe? probe = LiveProbe(session);
                if (probe == null) return (false, "the probe component is not in the live world");

                Type(row.Box, "999");
                if (!Close(row.Slider.Value, 10) || probe.samples != 10)
                {
                    return (false,
                        $"typing '999': slider={row.Slider.Value:G9}, component={probe.samples}; expected both clamped live to 10");
                }

                CommitWithEnter(row.Box);
                if (!TryReadShownNumber(row.Box, out double shownUpper) || !Close(shownUpper, 10) || !Close(BoxNumber(row.Box), 10))
                {
                    return (false,
                        $"after Enter the integer box shows '{ShownText(row.Box)}' (Value={BoxNumber(row.Box):G9}); expected 10");
                }

                Type(row.Box, "-3");
                if (!Close(row.Slider.Value, 0) || probe.samples != 0)
                {
                    return (false,
                        $"typing '-3': slider={row.Slider.Value:G9}, component={probe.samples}; expected both clamped live to 0");
                }

                CommitWithFocusLoss(row.Box);
                if (!TryReadShownNumber(row.Box, out double shownLower) || !Close(shownLower, 0) || !Close(BoxNumber(row.Box), 0))
                {
                    return (false,
                        $"after focus loss the integer box shows '{ShownText(row.Box)}' (Value={BoxNumber(row.Box):G9}); expected 0");
                }

                return (true, null);
            });
        }

        private static (bool, string?) ClearAtMinAboveZeroEnterRestores() =>
            ClearAtMinAboveZero("Enter", CommitWithEnter);

        private static (bool, string?) ClearAtMinAboveZeroFocusLossRestores() =>
            ClearAtMinAboveZero("focus loss", CommitWithFocusLoss);

        /// <summary>
        /// Clearing a range box whose Minimum is above zero must fall back to the value the
        /// slider already holds. Zero is outside the range and the minimum is not what the user
        /// had, so neither is an acceptable restore value.
        /// </summary>
        private static (bool, string?) ClearAtMinAboveZero(string commitName, Action<NumericUpDown> commit)
        {
            return InWindow(WideWidth, session =>
            {
                FieldRow? row = FindRow(session, DenoiseLabel);
                if (row?.Slider == null || row.Box == null)
                    return (false, $"the '{DenoiseLabel}' range editor was not built");
                FieldProbe? probe = LiveProbe(session);
                if (probe == null) return (false, "the probe component is not in the live world");

                if (!Close(row.Slider.Value, 0.2) || !Close(probe.denoiseTemporalWeight, 0.2) ||
                    !TryReadShownNumber(row.Box, out double initialShown) || !Close(initialShown, 0.2))
                {
                    return (false,
                        $"initial '{DenoiseLabel}' was box='{ShownText(row.Box)}', slider={row.Slider.Value:G9}, " +
                        $"component={probe.denoiseTemporalWeight:G9}; expected 0.2");
                }

                UndoManager.Clear();
                Type(row.Box, "");
                commit(row.Box);
                if (!Close(row.Slider.Value, 0.2) || !Close(probe.denoiseTemporalWeight, 0.2) ||
                    !TryReadShownNumber(row.Box, out double restoredShown) || !Close(restoredShown, 0.2))
                {
                    return (false,
                        $"clearing then committing with {commitName} left box='{ShownText(row.Box)}' " +
                        $"(Value={BoxNumber(row.Box):G9}), slider={row.Slider.Value:G9}, " +
                        $"component={probe.denoiseTemporalWeight:G9}; expected all restored to the previous 0.2, " +
                        "not 0 and not the 0.02 minimum");
                }
                if (UndoManager.CanUndo)
                {
                    return (false,
                        $"clearing then committing with {commitName} recorded an undo entry even though the value stayed 0.2");
                }
                return (true, null);
            });
        }

        private static (bool, string?) LoadedOutOfRangeIsNotRewritten()
        {
            return InWindow(WideWidth, session =>
            {
                FieldRow? row = FindRow(session, LegacyLabel);
                if (row?.Slider == null || row.Box == null)
                    return (false, $"the '{LegacyLabel}' range editor was not built");
                FieldProbe? probe = LiveProbe(session);
                if (probe == null) return (false, "the probe component is not in the live world");

                if (!Close(row.Slider.Value, 1) || !Close(BoxNumber(row.Box), 1) ||
                    !TryReadShownNumber(row.Box, out double shown) || !Close(shown, 1))
                {
                    return (false,
                        $"loaded '{LegacyLabel}' displays box='{ShownText(row.Box)}' (Value={BoxNumber(row.Box):G9}) " +
                        $"and slider={row.Slider.Value:G9}; expected both clamped to 1");
                }
                if (!Close(probe.legacyCoverage, 1.02))
                {
                    return (false,
                        $"opening the Properties window rewrote the loaded out-of-range '{LegacyLabel}' " +
                        $"component to {probe.legacyCoverage:G9}; expected the stored 1.02 to stay until the user edits it");
                }
                if (UndoManager.CanUndo)
                    return (false, "opening the Properties window recorded an undo entry for the loaded out-of-range value");
                return (true, null);
            });
        }

        private static (bool, string?) LoadedOutOfRangeNormalizesOnEdit()
        {
            return InWindow(WideWidth, session =>
            {
                FieldRow? row = FindRow(session, LegacyLabel);
                if (row?.Slider == null || row.Box == null)
                    return (false, $"the '{LegacyLabel}' range editor was not built");
                FieldProbe? probe = LiveProbe(session);
                if (probe == null) return (false, "the probe component is not in the live world");

                Type(row.Box, "999");
                CommitWithEnter(row.Box);
                if (!Close(row.Slider.Value, 1) || !Close(BoxNumber(row.Box), 1) ||
                    !Close(probe.legacyCoverage, 1) ||
                    !TryReadShownNumber(row.Box, out double shown) || !Close(shown, 1))
                {
                    return (false,
                        $"after typing '999' and Enter: box='{ShownText(row.Box)}' (Value={BoxNumber(row.Box):G9}), " +
                        $"slider={row.Slider.Value:G9}, component={probe.legacyCoverage:G9}; " +
                        "expected display, slider and stored value all 1");
                }
                return (true, null);
            });
        }

        /// <summary>
        /// A small in-range value typed into a [0,1] box must survive commit untouched: the
        /// committed display, box.Value, slider and stored value all have to stay 0.004 instead
        /// of the display format rounding it through "0".
        /// </summary>
        private static (bool, string?) InRangeSmallValueSurvivesCommit()
        {
            (bool enterOk, string? enterDetail) = InWindow(WideWidth,
                session => LegacySmallValueSurvives(session, "Enter", CommitWithEnter));
            (bool focusOk, string? focusDetail) = InWindow(WideWidth,
                session => LegacySmallValueSurvives(session, "focus loss", CommitWithFocusLoss));
            if (!enterOk && !focusOk)
                return (false, $"Enter: {enterDetail}; focus loss: {focusDetail}");
            if (!enterOk) return (false, enterDetail);
            if (!focusOk) return (false, focusDetail);
            return (true, null);
        }

        private static (bool, string?) LegacySmallValueSurvives(FieldSession session,
            string commitName, Action<NumericUpDown> commit)
        {
            FieldRow? row = FindRow(session, LegacyLabel);
            if (row?.Slider == null || row.Box == null)
                return (false, $"the '{LegacyLabel}' range editor was not built");
            FieldProbe? probe = LiveProbe(session);
            if (probe == null) return (false, "the probe component is not in the live world");

            Type(row.Box, "0.004");
            if (!Close(BoxNumber(row.Box), 0.004) || !Close(row.Slider.Value, 0.004) ||
                !Close(probe.legacyCoverage, 0.004))
            {
                return (false,
                    $"typing '0.004' live left box.Value={BoxNumber(row.Box):G9}, slider={row.Slider.Value:G9}, " +
                    $"component={probe.legacyCoverage:G9}; expected all 0.004");
            }

            commit(row.Box);
            if (!TryReadShownNumber(row.Box, out double shown) || !Close(shown, 0.004) ||
                !Close(BoxNumber(row.Box), 0.004) || !Close(row.Slider.Value, 0.004) ||
                !Close(probe.legacyCoverage, 0.004))
            {
                return (false,
                    $"typing '0.004' then committing with {commitName} left box='{ShownText(row.Box)}' " +
                    $"(Value={BoxNumber(row.Box):G9}), slider={row.Slider.Value:G9}, " +
                    $"component={probe.legacyCoverage:G9}; expected committed display, box.Value, slider " +
                    "and component all to stay 0.004, not round to 0");
            }
            return (true, null);
        }

        /// <summary>
        /// A range whose minimum needs three decimals must keep a four-decimal starting value and
        /// must clamp through its real minimum (0.001), not display/parse it as zero.
        /// </summary>
        private static (bool, string?) SmallCoverageRangePrecision()
        {
            return InWindow(WideWidth, session =>
            {
                FieldRow? row = FindRow(session, SunLabel);
                if (row?.Slider == null || row.Box == null)
                    return (false, $"the '{SunLabel}' range editor was not built");
                FieldProbe? probe = LiveProbe(session);
                if (probe == null) return (false, "the probe component is not in the live world");

                if (!TryReadShownNumber(row.Box, out double initialShown) || !Close(initialShown, 0.0093) ||
                    !Close(BoxNumber(row.Box), 0.0093) || !Close(row.Slider.Value, 0.0093) ||
                    !Close(probe.sunDiscSize, 0.0093))
                {
                    return (false,
                        $"initial '{SunLabel}': box='{ShownText(row.Box)}' (Value={BoxNumber(row.Box):G9}), " +
                        $"slider={row.Slider.Value:G9}, component={probe.sunDiscSize:G9}; expected 0.0093 everywhere");
                }

                Type(row.Box, "-5");
                CommitWithEnter(row.Box);
                if (!TryReadShownNumber(row.Box, out double clampedShown) || !Close(clampedShown, 0.001) ||
                    !Close(BoxNumber(row.Box), 0.001) || !Close(row.Slider.Value, 0.001) ||
                    !Close(probe.sunDiscSize, 0.001))
                {
                    return (false,
                        $"typing '-5' and Enter: box='{ShownText(row.Box)}' (Value={BoxNumber(row.Box):G9}), " +
                        $"slider={row.Slider.Value:G9}, component={probe.sunDiscSize:G9}; expected all clamped to 0.001, not 0");
                }

                Type(row.Box, "0.004");
                CommitWithEnter(row.Box);
                if (!TryReadShownNumber(row.Box, out double keptShown) || !Close(keptShown, 0.004) ||
                    !Close(BoxNumber(row.Box), 0.004) || !Close(row.Slider.Value, 0.004) ||
                    !Close(probe.sunDiscSize, 0.004))
                {
                    return (false,
                        $"typing '0.004' and Enter: box='{ShownText(row.Box)}' (Value={BoxNumber(row.Box):G9}), " +
                        $"slider={row.Slider.Value:G9}, component={probe.sunDiscSize:G9}; expected all to stay 0.004");
                }
                return (true, null);
            });
        }

        private static (bool, string?) NarrowLabelsAreComplete()
        {
            return InWindow(NarrowWidth, session =>
            {
                if (FindAllRows(session, out string? detail) is not { } rows)
                    return (false, detail);
                foreach ((string label, FieldRow row) in rows)
                {
                    if (!LabelIsComplete(row, label, NarrowWidth, out string? why))
                        return (false, why);
                }
                return (true, null);
            });
        }

        private static (bool, string?) NarrowLongLabelWraps()
        {
            return InWindow(NarrowWidth, session =>
            {
                if (FindAllRows(session, out string? detail) is not { } rows)
                    return (false, detail);
                FieldRow shortRow = RowFor(rows, ShortLabel);
                FieldRow longRow = RowFor(rows, LongLabel);
                TextLayout longLayout = longRow.Label.TextLayout;
                if (longLayout.TextLines.Count < 2)
                {
                    return (false,
                        $"at 280px the long label stayed on {longLayout.TextLines.Count} line (width {longRow.Label.Bounds.Width:0.#}px); expected it to wrap");
                }
                if (longRow.Label.Bounds.Height < shortRow.Label.Bounds.Height * 1.5)
                {
                    return (false,
                        $"at 280px the long label is {longRow.Label.Bounds.Height:0.#}px tall, not taller than one {shortRow.Label.Bounds.Height:0.#}px line");
                }
                if (!CheckRowGeometry(session, rows, NarrowWidth, out string? geometryDetail))
                    return (false, geometryDetail);

                Console.WriteLine($"        280px: short editor x={shortRow.EditorLeft:0.#} w={shortRow.EditorWidth:0.#}; " +
                    $"long label {longRow.Label.Bounds.Width:0.#}x{longRow.Label.Bounds.Height:0.#} " +
                    $"({longLayout.TextLines.Count} lines), editor x={longRow.EditorLeft:0.#} w={longRow.EditorWidth:0.#}");
                return (true, null);
            });
        }

        private static (bool, string?) NarrowEditorsAreRagged()
        {
            return InWindow(NarrowWidth, session =>
            {
                if (FindAllRows(session, out string? detail) is not { } rows)
                    return (false, detail);
                FieldRow shortRow = RowFor(rows, ShortLabel);
                FieldRow longRow = RowFor(rows, LongLabel);
                if (!(shortRow.EditorLeft + 1 < longRow.EditorLeft))
                {
                    return (false,
                        $"at 280px the short-label editor starts at x={shortRow.EditorLeft:0.#} and the long-label editor at x={longRow.EditorLeft:0.#}; " +
                        "natural per-row labels need the short row's editor further left");
                }
                return (true, null);
            });
        }

        private static (bool, string?) WideLabelsSizeNaturally()
        {
            return InWindow(WideWidth, session =>
            {
                if (FindAllRows(session, out string? detail) is not { } rows)
                    return (false, detail);
                foreach ((string label, FieldRow row) in rows)
                {
                    if (!LabelIsComplete(row, label, WideWidth, out string? why))
                        return (false, why);
                }
                if (!CheckRowGeometry(session, rows, WideWidth, out string? geometryDetail))
                    return (false, geometryDetail);

                FieldRow shortRow = RowFor(rows, ShortLabel);
                FieldRow longRow = RowFor(rows, LongLabel);
                if (!(shortRow.EditorLeft + 1 < longRow.EditorLeft))
                {
                    return (false,
                        $"at 420px the short-label editor starts at x={shortRow.EditorLeft:0.#} and the long-label editor at x={longRow.EditorLeft:0.#}; labels should still size naturally");
                }

                Console.WriteLine($"        420px: short editor x={shortRow.EditorLeft:0.#} w={shortRow.EditorWidth:0.#}; " +
                    $"long label {longRow.Label.Bounds.Width:0.#}x{longRow.Label.Bounds.Height:0.#} " +
                    $"({longRow.Label.TextLayout.TextLines.Count} line(s)), editor x={longRow.EditorLeft:0.#} w={longRow.EditorWidth:0.#}");
                return (true, null);
            });
        }

        private static (bool, string?) RangeEditsUndoCleanly()
        {
            return InWindow(WideWidth, session =>
            {
                FieldRow? row = FindRow(session, LongLabel);
                if (row?.Slider == null || row.Box == null)
                    return (false, $"the '{LongLabel}' range editor was not built");
                FieldProbe? probe = LiveProbe(session);
                if (probe == null) return (false, "the probe component is not in the live world");

                UndoManager.Clear();
                Type(row.Box, "1");
                Type(row.Box, "7.5");
                CommitWithEnter(row.Box);
                if (!Close(probe.oceanWindDirectionDeg, 7.5) || !Close(row.Slider.Value, 7.5))
                {
                    return (false,
                        $"typing 1 then 7.5 left slider={row.Slider.Value:G9}, component={probe.oceanWindDirectionDeg:G9}");
                }

                UndoManager.Undo();
                Pump();
                FieldProbe? restored = LiveProbe(session);
                if (restored == null) return (false, "the component disappeared after Undo");
                if (!Close(restored.oceanWindDirectionDeg, 0))
                {
                    return (false,
                        $"one Undo() left component={restored.oceanWindDirectionDeg:G9}, expected the original 0; " +
                        "the typing burst should be one merged undo entry");
                }

                UndoManager.Redo();
                Pump();
                FieldProbe? redone = LiveProbe(session);
                if (redone == null) return (false, "the component disappeared after Redo");
                if (!Close(redone.oceanWindDirectionDeg, 7.5))
                {
                    return (false,
                        $"Redo() left component={redone.oceanWindDirectionDeg:G9}, expected 7.5");
                }

                return (true, null);
            });
        }

        private static (bool, string?) ScreenshotsRender()
        {
            Directory.CreateDirectory(artifactDirectory);
            (double Width, string FileName)[] shots =
            [
                (NarrowWidth, "properties-fields-280.png"),
                (WideWidth, "properties-fields-420.png"),
            ];
            foreach ((double width, string fileName) in shots)
            {
                string path = Path.Combine(artifactDirectory, fileName);
                (bool ok, string? detail) = InWindow(width, session =>
                {
                    RenderControl(session.Window, width, HostHeight, path);
                    if (!File.Exists(path)) return (false, $"the screenshot was not written to {path}");
                    long bytes = new FileInfo(path).Length;
                    if (bytes < 4096) return (false, $"the screenshot {path} is only {bytes} bytes");
                    Console.WriteLine($"        screenshot -> {path} ({bytes / 1024} KB)");
                    return (true, null);
                });
                if (!ok) return (false, detail);
            }
            return (true, null);
        }

        private static bool LabelIsComplete(FieldRow row, string expected, double width, out string? detail)
        {
            detail = null;
            TextBlock label = row.Label;
            if (!string.Equals(label.Text, expected, StringComparison.Ordinal))
            {
                detail = $"expected label '{expected}' but found '{label.Text}'";
                return false;
            }
            if (label.TextWrapping == TextWrapping.NoWrap)
            {
                detail = $"'{expected}' at {width:0}px has TextWrapping=NoWrap";
                return false;
            }
            if (label.TextTrimming != TextTrimming.None)
            {
                detail = $"'{expected}' at {width:0}px trims its text with {label.TextTrimming}";
                return false;
            }
            if (label.Bounds.Width <= 0 || label.Bounds.Height <= 0)
            {
                detail = $"'{expected}' at {width:0}px laid out to {label.Bounds.Width:0.#}x{label.Bounds.Height:0.#}";
                return false;
            }

            TextLayout layout = label.TextLayout;
            foreach (TextLine line in layout.TextLines)
            {
                if (line.HasCollapsed)
                {
                    detail = $"'{expected}' at {width:0}px has a collapsed line (ellipsis)";
                    return false;
                }
            }
            if (layout.Height > label.Bounds.Height + 1.5)
            {
                detail = $"'{expected}' at {width:0}px needs {layout.Height:0.#}px of height but its label is {label.Bounds.Height:0.#}px tall (clipped)";
                return false;
            }
            if (layout.Width > label.Bounds.Width + 1.5)
            {
                detail = $"'{expected}' at {width:0}px needs {layout.Width:0.#}px of width but its label is {label.Bounds.Width:0.#}px wide (clipped)";
                return false;
            }
            return true;
        }

        private static bool CheckRowGeometry(FieldSession session, (string Label, FieldRow Row)[] rows,
            double width, out string? detail)
        {
            detail = null;
            foreach ((string label, FieldRow row) in rows)
            {
                if (row.EditorWidth < MinUsableEditorWidth)
                {
                    detail = $"at {width:0}px '{label}' has only {row.EditorWidth:0.#}px of editor (need >= {MinUsableEditorWidth:0}px)";
                    return false;
                }
                if (row.EditorRight > session.Window.Bounds.Width + 0.5)
                {
                    detail = $"at {width:0}px '{label}' editor ends at x={row.EditorRight:0.#}, past the {session.Window.Bounds.Width:0.#}px window";
                    return false;
                }
                double gap = row.EditorLeft - (row.LabelLeft + row.LabelWidth);
                if (gap < -0.5)
                {
                    detail = $"at {width:0}px '{label}' label overlaps its editor by {-gap:0.#}px";
                    return false;
                }
                if (gap > MaxLabelGap)
                {
                    detail = $"at {width:0}px '{label}' leaves a {gap:0.#}px gap after the label, so the editor does not start right after it";
                    return false;
                }
            }
            return true;
        }

        private static (string Label, FieldRow Row)[]? FindAllRows(FieldSession session, out string? detail)
        {
            List<(string Label, FieldRow Row)> rows = [];
            foreach (string label in AllLabels)
            {
                FieldRow? row = FindRow(session, label);
                if (row == null)
                {
                    detail = $"the '{label}' field row was not found in the Properties window";
                    return null;
                }
                rows.Add((label, row));
            }
            detail = null;
            return [.. rows];
        }

        private static FieldRow RowFor((string Label, FieldRow Row)[] rows, string label) =>
            rows.First(entry => entry.Label == label).Row;

        /// <summary>
        /// Finds the field row for a label: the nearest ancestor that owns a field-editor control,
        /// then the label, its paired slider/number box and their laid-out positions in the window.
        /// </summary>
        private static FieldRow? FindRow(FieldSession session, string labelText)
        {
            Control root = session.Window;
            foreach (TextBlock label in FindDescendants<TextBlock>(root).Where(text => text.Text == labelText))
            {
                Control? row = FindRowContainer(label, root);
                if (row == null) continue;
                Slider? slider = FindDescendants<Slider>(row).FirstOrDefault();
                NumericUpDown? box = FindDescendants<NumericUpDown>(row).FirstOrDefault();
                if (slider == null && box == null) continue;
                Point? labelOrigin = label.TranslatePoint(new Point(0, 0), root);
                if (labelOrigin == null) continue;

                double left = double.PositiveInfinity;
                double right = double.NegativeInfinity;
                foreach (Control? editor in new Control?[] { slider, box })
                {
                    if (editor == null) continue;
                    Point? origin = editor.TranslatePoint(new Point(0, 0), root);
                    if (origin == null) continue;
                    left = System.Math.Min(left, origin.Value.X);
                    right = System.Math.Max(right, origin.Value.X + editor.Bounds.Width);
                }
                if (!double.IsFinite(left) || !double.IsFinite(right)) continue;

                return new FieldRow(label, slider, box, labelOrigin.Value.X, label.Bounds.Width,
                    label.Bounds.Height, left, right);
            }
            return null;
        }

        private static Control? FindRowContainer(TextBlock label, Control root)
        {
            Visual? parent = label.GetVisualParent();
            while (parent is Control control && !ReferenceEquals(control, root))
            {
                if (FindDescendants<Control>(control).Any(child => child.Classes.Contains("field-editor")))
                    return control;
                parent = control.GetVisualParent();
            }
            return null;
        }

        private static TextBox? InnerTextBox(NumericUpDown box) =>
            FindDescendants<TextBox>(box).FirstOrDefault();

        private static string? ShownText(NumericUpDown box) => InnerTextBox(box)?.Text ?? box.Text;

        private static bool TryReadShownNumber(NumericUpDown box, out double value)
        {
            string? text = ShownText(box);
            if (!string.IsNullOrWhiteSpace(text) &&
                double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value))
                return true;
            value = double.NaN;
            return false;
        }

        private static double BoxNumber(NumericUpDown box) =>
            box.Value.HasValue ? (double)box.Value.Value : double.NaN;

        private static void Type(NumericUpDown box, string text)
        {
            TextBox inner = InnerTextBox(box)
                ?? throw new InvalidOperationException("the number box has no inner text box");
            inner.Text = text;
            Pump();
        }

        private static void CommitWithEnter(NumericUpDown box)
        {
            // A real Enter press is handled by the NumericUpDown when it bubbles up from the
            // focused inner text box, so send it from there.
            TextBox? inner = InnerTextBox(box);
            Control target = inner ?? (Control)box;
            target.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Enter,
                Source = target,
            });
            Pump();
        }

        private static void CommitWithFocusLoss(NumericUpDown box)
        {
            box.RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent)
            {
                Source = box,
                OldFocusedElement = box,
            });
            Pump();
        }

        private static FieldProbe? LiveProbe(FieldSession session) =>
            session.World.GetComponent<FieldProbe>(session.EntityId);

        private static bool Close(double actual, double expected) =>
            double.IsFinite(actual) && System.Math.Abs(actual - expected) <= Tolerance;

        private static (bool Success, string? Detail) InWindow(double width,
            Func<FieldSession, (bool Success, string? Detail)> body)
        {
            FieldSession? session = null;
            try
            {
                session = FieldSession.Open(width, HostHeight);
                return body(session);
            }
            finally
            {
                session?.Dispose();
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
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Input);
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
            Dispatcher.UIThread.RunJobs();
        }

        private static void LayOut(Control control, double width, double height)
        {
            control.Measure(new Size(width, height));
            control.Arrange(new Rect(0, 0, width, height));
            Pump();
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
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            }
            return fallback;
        }

        private static bool HasFlag(string[] args, string name) => Array.IndexOf(args, name) >= 0;

        private sealed record FieldRow(
            TextBlock Label,
            Slider? Slider,
            NumericUpDown? Box,
            double LabelLeft,
            double LabelWidth,
            double LabelHeight,
            double EditorLeft,
            double EditorRight)
        {
            public double EditorWidth => EditorRight - EditorLeft;
        }

        /// <summary>One offscreen Properties window bound to a fresh probe entity in a fresh world.</summary>
        private sealed class FieldSession : IDisposable
        {
            private readonly World? previousWorld;
            private bool disposed;

            private FieldSession(World world, uint entityId, PropertiesWindow window, Window host,
                World? previousWorld, double width)
            {
                World = world;
                EntityId = entityId;
                Window = window;
                Host = host;
                this.previousWorld = previousWorld;
                Width = width;
            }

            public World World { get; }
            public uint EntityId { get; }
            public PropertiesWindow Window { get; }
            public Window Host { get; }
            public double Width { get; }

            public static FieldSession Open(double width, double height)
            {
                World world = new("properties_field_test");
                uint entityId = world.CreateTransformEntity("Field Probe");
                world.AddComponent(entityId, new FieldProbe());
                World? previous = EnterWorld(world);
                Window? host = null;
                try
                {
                    PropertiesWindow window = new();
                    host = new Window
                    {
                        Width = width,
                        Height = height,
                        Content = window,
                        Background = new SolidColorBrush(Color.FromRgb(34, 34, 34)),
                        ShowInTaskbar = false,
                        ShowActivated = false,
                        WindowDecorations = WindowDecorations.None,
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Position = new PixelPoint(-20000, -20000),
                    };
                    host.Show();
                    Pump();
                    LayOut(window, width, height);

                    UndoManager.Clear();
                    Selection.SelectEntity(entityId, world);
                    Pump();
                    for (int pass = 0; pass < 4; pass++)
                    {
                        LayOut(window, width, height);
                        Pump();
                    }
                    return new FieldSession(world, entityId, window, host, previous, width);
                }
                catch
                {
                    host?.Close();
                    Selection.Clear();
                    LeaveWorld(previous);
                    UndoManager.Clear();
                    throw;
                }
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                Host.Close();
                Pump();
                Selection.Clear();
                LeaveWorld(previousWorld);
                UndoManager.Clear();
            }
        }

        /// <summary>Probe component with the field shapes the Properties window has to lay out.</summary>
        private sealed class FieldProbe : IComponent
        {
            [DisplayName("Wind")]
            [Range(0f, 10f)]
            public float wind;

            [DisplayName("Ocean Wind Direction Deg")]
            [Range(0f, 360f)]
            public float oceanWindDirectionDeg;

            [DisplayName("Samples")]
            [Range(0f, 10f)]
            public int samples;

            [DisplayName("Denoise Temporal Weight")]
            [Range(0.02f, 0.5f)]
            public float denoiseTemporalWeight = 0.2f;

            [DisplayName("Sun Disc Size")]
            [Range(0.001f, 0.5f)]
            public float sunDiscSize = 0.0093f;

            [DisplayName("Legacy Coverage")]
            [Range(0f, 1f)]
            public float legacyCoverage = 1.02f;

            [DisplayName("Plain Scalar")]
            public float plainScalar = 3.5f;

            public IComponent Clone() => new FieldProbe
            {
                wind = wind,
                oceanWindDirectionDeg = oceanWindDirectionDeg,
                samples = samples,
                denoiseTemporalWeight = denoiseTemporalWeight,
                sunDiscSize = sunDiscSize,
                legacyCoverage = legacyCoverage,
                plainScalar = plainScalar,
            };
        }
    }
}
