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
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DivisionEngine.Editor.Tasks;
using DivisionEngine.Projects.Scripting;
using Material.Icons;
using Material.Icons.Avalonia;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Unity-style ECS systems inspector: lists every system in the current world, shows
    /// which callbacks each one overrides, and reports live call counts, timings and
    /// errors. The window can live in any tab group and is listed in View.
    /// </summary>
    public partial class SystemsWindow : EditorWindow
    {
        private static readonly SystemCallback[] CallbackOrder =
        [
            SystemCallback.AppStart,
            SystemCallback.Awake,
            SystemCallback.Update,
            SystemCallback.EditorUpdate,
            SystemCallback.FixedUpdate,
            SystemCallback.Render,
            SystemCallback.Unload,
            SystemCallback.AppExit,
        ];

        private readonly DispatcherTimer refreshTimer;

        private readonly TextBlock summaryText;
        private readonly TextBox searchBox;
        private readonly TextBlock compileStatusText;
        private readonly ProgressBar compileProgress;
        private readonly Border compileBanner;
        private readonly Border issuesBanner;
        private readonly TextBlock issuesText;
        private readonly TextBlock emptyText;
        private readonly StackPanel rowsPanel;

        private readonly Dictionary<SystemBase, SystemRow> rows = [];
        private readonly List<SystemBase> renderedSystems = [];

        private World? renderedWorld;
        private string filter = string.Empty;
        private bool eventsSubscribed;
        private long activeCompilePassId;

        private sealed class SystemRow
        {
            public required SystemBase System { get; init; }
            public required Border Root { get; init; }
            public required TextBlock NameText { get; init; }
            public required TextBlock DetailsText { get; init; }
            public required TextBlock ErrorText { get; init; }
            public required Border ErrorBadge { get; init; }
            public required TextBlock ErrorBadgeText { get; init; }
            public required Dictionary<SystemCallback, (Border Border, TextBlock Text, bool Overridden)> Chips { get; init; }
            public required string SearchBlob { get; init; }
        }

        public SystemsWindow()
        {
            InitializeComponent();

            summaryText = new TextBlock
            {
                Text = "No world loaded",
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = EditorColor.FromRGB(220, 220, 220),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };

            searchBox = new TextBox
            {
                PlaceholderText = "Filter systems...",
                FontSize = 12,
                Width = 220,
                Height = 26,
                Foreground = EditorColor.FromRGB(220, 220, 220),
                Background = EditorColor.FromRGB(17, 17, 17),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(3),
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            searchBox.TextChanged += (_, _) =>
            {
                filter = searchBox.Text?.Trim() ?? string.Empty;
                ApplyFilter();
            };

            DockPanel header = new() { Margin = new Thickness(10, 7, 10, 7) };
            header.Children.Add(summaryText);
            DockPanel.SetDock(searchBox, Dock.Right);
            header.Children.Add(searchBox);

            Border headerBorder = new()
            {
                Background = EditorColor.FromRGB(30, 30, 30),
                BorderBrush = EditorColor.FromRGB(12, 12, 12),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = header,
            };

            compileProgress = new ProgressBar
            {
                Width = 120,
                Height = 8,
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                IsVisible = false,
                Background = EditorColor.FromRGB(20, 20, 20),
                Foreground = EditorColor.FromRGB(0, 160, 160),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
            };
            compileStatusText = new TextBlock
            {
                Text = "No scripts compiled yet",
                FontSize = 11,
                Foreground = EditorColor.FromRGB(150, 150, 150),
                VerticalAlignment = VerticalAlignment.Center,
            };

            DockPanel compileRow = new() { Margin = new Thickness(10, 4) };
            compileRow.Children.Add(compileStatusText);
            DockPanel.SetDock(compileProgress, Dock.Right);
            compileRow.Children.Add(compileProgress);

            compileBanner = new Border
            {
                Background = EditorColor.FromRGB(22, 22, 22),
                BorderBrush = EditorColor.FromRGB(12, 12, 12),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = compileRow,
            };

            issuesText = new TextBlock
            {
                FontSize = 11,
                Foreground = EditorColor.FromRGB(240, 190, 90),
                TextWrapping = TextWrapping.Wrap,
            };
            issuesBanner = new Border
            {
                Background = EditorColor.FromRGB(52, 42, 18),
                BorderBrush = EditorColor.FromRGB(120, 92, 32),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(10, 5),
                Child = issuesText,
                IsVisible = false,
            };

            emptyText = new TextBlock
            {
                Text = "No systems are loaded in the current world.",
                FontSize = 12,
                Foreground = EditorColor.FromRGB(140, 140, 140),
                Margin = new Thickness(12, 14),
                IsVisible = false,
            };

            rowsPanel = new StackPanel
            {
                Spacing = 4,
                Margin = new Thickness(6),
            };

            StackPanel listContent = new();
            listContent.Children.Add(emptyText);
            listContent.Children.Add(rowsPanel);

            ScrollViewer scroll = new()
            {
                Content = listContent,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };

            Grid main = new()
            {
                RowDefinitions =
                {
                    new RowDefinition(GridLength.Auto),
                    new RowDefinition(GridLength.Auto),
                    new RowDefinition(GridLength.Auto),
                    new RowDefinition(GridLength.Star),
                },
            };
            Grid.SetRow(headerBorder, 0);
            Grid.SetRow(compileBanner, 1);
            Grid.SetRow(issuesBanner, 2);
            Grid.SetRow(scroll, 3);
            main.Children.Add(headerBorder);
            main.Children.Add(compileBanner);
            main.Children.Add(issuesBanner);
            main.Children.Add(scroll);

            this.FindControl<Border>("MainBorder")!.Child = main;

            ScriptCompilationPipeline.CompilationStarted += OnCompilationStarted;
            ScriptCompilationPipeline.CompilationProgress += OnCompilationProgress;
            ScriptCompilationPipeline.CompilationCompleted += OnCompilationCompleted;
            eventsSubscribed = true;
            UpdateCompileStatusFromLastResult();

            refreshTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(250),
            };
            refreshTimer.Tick += (_, _) => Refresh();
            refreshTimer.Start();
            Refresh();
        }

        /// <inheritdoc/>
        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            if (!eventsSubscribed)
            {
                ScriptCompilationPipeline.CompilationStarted += OnCompilationStarted;
                ScriptCompilationPipeline.CompilationProgress += OnCompilationProgress;
                ScriptCompilationPipeline.CompilationCompleted += OnCompilationCompleted;
                eventsSubscribed = true;
            }
            refreshTimer.Start();
            UpdateCompileStatusFromLastResult();
            Refresh();
        }

        /// <inheritdoc/>
        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            refreshTimer.Stop();
            if (!eventsSubscribed) return;
            ScriptCompilationPipeline.CompilationStarted -= OnCompilationStarted;
            ScriptCompilationPipeline.CompilationProgress -= OnCompilationProgress;
            ScriptCompilationPipeline.CompilationCompleted -= OnCompilationCompleted;
            eventsSubscribed = false;
        }

        #region compilationStatus

        private void OnCompilationStarted() => RunOnUi(() =>
        {
            activeCompilePassId = ScriptCompilationPipeline.CurrentPassId;
            compileBanner.IsVisible = true;
            compileProgress.IsVisible = true;
            compileProgress.Value = 0;
            compileProgress.IsIndeterminate = false;
            compileStatusText.Text = "Compiling project scripts...";
            compileStatusText.Foreground = EditorColor.FromRGB(0, 190, 190);
        });

        private void OnCompilationProgress(ScriptCompilationProgress progress) => RunOnUi(() =>
        {
            // A worker-thread progress post can be delivered after CompilationCompleted
            // (or after the next pass has already started). Never let that drag the bar
            // back down from the finished state.
            if (activeCompilePassId == 0)
            {
                long currentPass = ScriptCompilationPipeline.CurrentPassId;
                if (currentPass == 0 || progress.PassId != currentPass) return;
                activeCompilePassId = currentPass;
            }

            if (progress.PassId != 0 && progress.PassId != activeCompilePassId) return;

            compileProgress.IsVisible = true;
            compileProgress.Value = progress.ClampedFraction * 100;
            compileStatusText.Text = $"{progress.Stage} ({progress.ClampedFraction:P0})";
        });

        private void OnCompilationCompleted(ScriptCompileResult result) => RunOnUi(() =>
        {
            activeCompilePassId = 0;
            compileProgress.IsVisible = true;
            compileProgress.Value = 100;
            int errors = result.Diagnostics.Count(d => d.Severity == ScriptDiagnosticSeverity.Error);
            int warnings = result.Diagnostics.Count(d => d.Severity == ScriptDiagnosticSeverity.Warning);

            if (result.Success)
            {
                compileStatusText.Text = errors > 0
                    ? $"Scripts compiled in {result.Duration.TotalMilliseconds:F0} ms with {errors} error(s)"
                    : $"Scripts compiled in {result.Duration.TotalMilliseconds:F0} ms" +
                      (warnings > 0 ? $" ({warnings} warning(s))" : string.Empty);
                compileStatusText.Foreground = errors > 0
                    ? EditorColor.FromRGB(240, 190, 90)
                    : EditorColor.FromRGB(110, 200, 120);
                compileProgress.Foreground = EditorColor.FromRGB(60, 170, 90);
            }
            else
            {
                compileStatusText.Text = $"Script compilation failed - {errors} error(s), {warnings} warning(s)";
                compileStatusText.Foreground = EditorColor.FromRGB(240, 110, 110);
                compileProgress.Foreground = EditorColor.FromRGB(190, 70, 70);
            }
        });

        private void UpdateCompileStatusFromLastResult()
        {
            // If the window was opened mid-compile, resume from the live pass instead
            // of showing the previous completed result until the next event arrives.
            long currentPass = ScriptCompilationPipeline.CurrentPassId;
            if (currentPass != 0)
            {
                activeCompilePassId = currentPass;
                ScriptCompilationProgress progress = ScriptCompilationPipeline.LastProgress;
                compileProgress.IsVisible = true;
                compileProgress.Value = progress.ClampedFraction * 100;
                compileStatusText.Text = $"{progress.Stage} ({progress.ClampedFraction:P0})";
                compileStatusText.Foreground = EditorColor.FromRGB(0, 190, 190);
                return;
            }

            activeCompilePassId = 0;
            ScriptCompileResult? last = ScriptCompilationPipeline.LastResult;
            if (last == null)
            {
                compileStatusText.Text = "No scripts compiled yet";
                compileProgress.IsVisible = false;
                return;
            }

            int errors = last.Diagnostics.Count(d => d.Severity == ScriptDiagnosticSeverity.Error);
            compileStatusText.Text = last.Success
                ? $"Last compile succeeded in {last.Duration.TotalMilliseconds:F0} ms" +
                  (errors > 0 ? $" ({errors} error(s))" : string.Empty)
                : $"Last compile failed - {errors} error(s)";
            compileStatusText.Foreground = last.Success
                ? EditorColor.FromRGB(110, 200, 120)
                : EditorColor.FromRGB(240, 110, 110);
            compileProgress.IsVisible = true;
            compileProgress.Value = 100;
            compileProgress.Foreground = last.Success
                ? EditorColor.FromRGB(60, 170, 90)
                : EditorColor.FromRGB(190, 70, 70);
        }

        #endregion

        #region systemList

        private void Refresh()
        {
            World? world = WorldManager.CurrentWorld;
            if (world == null)
            {
                summaryText.Text = "No world loaded";
                issuesBanner.IsVisible = false;
                emptyText.Text = "No world is loaded.";
                emptyText.IsVisible = true;
                SetRows(world, []);
                return;
            }

            List<SystemBase> systems = [.. world.systems];
            if (!ReferenceEquals(world, renderedWorld) || !SameSystems(systems, renderedSystems))
                Rebuild(world, systems);

            UpdateRows(world);
            UpdateIssues(world);
            ApplyFilter();
        }

        private static bool SameSystems(List<SystemBase> left, List<SystemBase> right)
        {
            if (left.Count != right.Count) return false;
            for (int i = 0; i < left.Count; i++)
                if (!ReferenceEquals(left[i], right[i])) return false;
            return true;
        }

        private void SetRows(World? world, List<SystemBase> systems)
        {
            renderedWorld = world;
            renderedSystems.Clear();
            renderedSystems.AddRange(systems);
            rowsPanel.Children.Clear();
            rows.Clear();
        }

        private void Rebuild(World world, List<SystemBase> systems)
        {
            SetRows(world, systems);
            systems.Sort(static (a, b) =>
            {
                int priority = a.Priority.CompareTo(b.Priority);
                if (priority != 0) return priority;
                return string.Compare(a.GetType().FullName, b.GetType().FullName, StringComparison.Ordinal);
            });

            foreach (SystemBase system in systems)
                AddRow(system);

            emptyText.IsVisible = systems.Count == 0;
        }

        private void AddRow(SystemBase system)
        {
            Type type = system.GetType();
            string assemblyName = type.Assembly.GetName().Name ?? "unknown";
            string category = ClassifyAssembly(assemblyName);
            Color accent = category switch
            {
                "EDITOR" => Color.FromRgb(120, 160, 235),
                "SCRIPT" => Color.FromRgb(120, 205, 160),
                "SCRIPT (EDITOR)" => Color.FromRgb(190, 150, 235),
                _ => Color.FromRgb(160, 160, 160),
            };

            MaterialIcon icon = new()
            {
                Kind = category.StartsWith("SCRIPT", StringComparison.Ordinal)
                    ? MaterialIconKind.CodeBraces
                    : MaterialIconKind.CogOutline,
                Width = 15,
                Height = 15,
                Foreground = new SolidColorBrush(accent),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
            };

            TextBlock nameText = new()
            {
                Text = type.Name,
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = EditorColor.FromRGB(225, 225, 225),
                VerticalAlignment = VerticalAlignment.Center,
            };

            Border assemblyBadge = CreateBadge(category, accent);
            Border priorityBadge = CreateBadge($"P{system.Priority}", Color.FromRgb(140, 140, 140));

            TextBlock errorBadgeText = new()
            {
                Text = string.Empty,
                FontSize = 10,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brushes.White,
            };
            Border errorBadge = new()
            {
                Background = new SolidColorBrush(Color.FromRgb(150, 55, 55)),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 1),
                Margin = new Thickness(6, 0, 0, 0),
                Child = errorBadgeText,
                IsVisible = false,
                VerticalAlignment = VerticalAlignment.Center,
            };

            StackPanel header = new()
            {
                Orientation = Orientation.Horizontal,
                Spacing = 0,
                VerticalAlignment = VerticalAlignment.Center,
            };
            header.Children.Add(icon);
            header.Children.Add(nameText);
            header.Children.Add(assemblyBadge);
            header.Children.Add(priorityBadge);
            header.Children.Add(errorBadge);

            TextBlock detailsText = new()
            {
                Text = type.FullName ?? type.Name,
                FontSize = 10,
                Foreground = EditorColor.FromRGB(145, 145, 145),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(21, 1, 0, 0),
            };

            WrapPanel chipsPanel = new()
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(21, 4, 0, 0),
            };

            Dictionary<SystemCallback, (Border, TextBlock, bool)> chips = [];
            foreach (SystemCallback callback in CallbackOrder)
            {
                bool overridden = IsOverridden(type, callback);
                Border chipBorder = new()
                {
                    CornerRadius = new CornerRadius(3),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(5, 1),
                    Margin = new Thickness(0, 0, 4, 3),
                    Background = new SolidColorBrush(overridden
                        ? Color.FromRgb(32, 48, 48)
                        : Color.FromRgb(24, 24, 24)),
                    BorderBrush = new SolidColorBrush(overridden
                        ? Color.FromRgb(55, 105, 105)
                        : Color.FromRgb(38, 38, 38)),
                };

                TextBlock chipText = new()
                {
                    Text = CallbackLabel(callback),
                    FontSize = 10,
                    Foreground = new SolidColorBrush(overridden
                        ? Color.FromRgb(180, 225, 225)
                        : Color.FromRgb(95, 95, 95)),
                };

                chipBorder.Child = chipText;
                chipsPanel.Children.Add(chipBorder);
                chips[callback] = (chipBorder, chipText, overridden);
            }

            TextBlock errorText = new()
            {
                FontSize = 10,
                Foreground = EditorColor.FromRGB(240, 130, 130),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(21, 2, 0, 0),
                IsVisible = false,
            };

            StackPanel content = new()
            {
                Spacing = 0,
                Children = { header, detailsText, chipsPanel, errorText },
            };

            Border row = new()
            {
                Background = EditorColor.FromRGB(26, 26, 26),
                BorderBrush = EditorColor.FromRGB(14, 14, 14),
                BorderThickness = new Thickness(0, 0, 0, 1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(7, 5),
                Child = content,
            };

            SystemRow systemRow = new()
            {
                System = system,
                Root = row,
                NameText = nameText,
                DetailsText = detailsText,
                ErrorText = errorText,
                ErrorBadge = errorBadge,
                ErrorBadgeText = errorBadgeText,
                Chips = chips,
                SearchBlob = $"{type.Name} {type.FullName} {assemblyName}".ToLowerInvariant(),
            };

            rows[system] = systemRow;
            rowsPanel.Children.Add(row);
        }

        private void UpdateRows(World world)
        {
            double updateMilliseconds = 0;
            int callbackCount = 0;

            foreach (SystemBase system in renderedSystems)
            {
                if (!rows.TryGetValue(system, out SystemRow? row)) continue;

                Type type = system.GetType();
                SystemRuntimeStats stats = system.RuntimeStats;

                foreach (SystemCallback callback in CallbackOrder)
                {
                    (Border border, TextBlock text, bool overridden) = row.Chips[callback];
                    if (!overridden) continue;

                    long calls = stats.GetCallCount(callback);
                    TimeSpan last = stats.GetLastDuration(callback);
                    TimeSpan total = stats.GetTotalDuration(callback);

                    text.Text = $"{CallbackLabel(callback)} {calls:N0}";
                    border.Opacity = calls > 0 ? 1.0 : 0.62;
                    ToolTip.SetTip(border,
                        $"{CallbackLabel(callback)}\n" +
                        $"Calls: {calls:N0}\n" +
                        $"Last: {last.TotalMilliseconds:F3} ms\n" +
                        $"Total: {total.TotalMilliseconds:F2} ms");
                }

                if (stats.GetCallCount(SystemCallback.Update) > 0)
                    updateMilliseconds += stats.GetLastDuration(SystemCallback.Update).TotalMilliseconds;
                if (stats.GetCallCount(SystemCallback.EditorUpdate) > 0)
                    updateMilliseconds += stats.GetLastDuration(SystemCallback.EditorUpdate).TotalMilliseconds;

                callbackCount += CallbackOrder.Count(callback => row.Chips[callback].Overridden);

                long failures = stats.FailureCount;
                row.ErrorBadge.IsVisible = failures > 0;
                row.ErrorBadgeText.Text = failures == 1 ? "1 error" : $"{failures:N0} errors";

                if (failures > 0 && stats.LastError != null)
                {
                    string firstLine = stats.LastError
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        .FirstOrDefault() ?? stats.LastError;
                    row.ErrorText.Text = $"{stats.LastErrorCallback} threw: {firstLine.Trim()}";
                    row.ErrorText.IsVisible = true;
                    row.Root.BorderBrush = new SolidColorBrush(Color.FromRgb(120, 55, 55));
                }
                else
                {
                    row.ErrorText.IsVisible = false;
                    row.Root.BorderBrush = EditorColor.FromRGB(14, 14, 14);
                }
            }

            string mode = EngineCore.IsInPlayMode
                ? (EngineCore.IsPaused ? "Paused" : "Playing")
                : "Editing";
            summaryText.Text = $"{renderedSystems.Count} systems - {world.Name} - {mode} - " +
                               $"{callbackCount} callbacks - {updateMilliseconds:F2} ms/frame";
        }

        private void UpdateIssues(World world)
        {
            IReadOnlyList<string> issues = world.SystemLoadErrors;
            issuesBanner.IsVisible = issues.Count > 0;
            if (issues.Count == 0) return;

            issuesText.Text = "System load issues:\n" + string.Join('\n', issues.Take(8));
        }

        private void ApplyFilter()
        {
            int visible = 0;
            foreach (SystemRow row in rows.Values)
            {
                bool show = string.IsNullOrWhiteSpace(filter) ||
                            row.SearchBlob.Contains(filter, StringComparison.OrdinalIgnoreCase);
                row.Root.IsVisible = show;
                if (show) visible++;
            }

            if (rows.Count > 0)
            {
                emptyText.Text = "No systems match the filter.";
                emptyText.IsVisible = visible == 0;
            }
            else
            {
                emptyText.Text = "No systems are loaded in the current world.";
                emptyText.IsVisible = WorldManager.CurrentWorld != null;
            }
        }

        private static bool IsOverridden(Type type, SystemCallback callback)
        {
            MethodInfo? method = type.GetMethod(
                CallbackLabel(callback),
                BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);
            return method != null && method.DeclaringType != typeof(SystemBase);
        }

        private static string CallbackLabel(SystemCallback callback) => callback switch
        {
            SystemCallback.AppStart => "AppStart",
            SystemCallback.Awake => "Awake",
            SystemCallback.Update => "Update",
            SystemCallback.EditorUpdate => "EditorUpdate",
            SystemCallback.FixedUpdate => "FixedUpdate",
            SystemCallback.Render => "Render",
            SystemCallback.Unload => "Unload",
            SystemCallback.AppExit => "AppExit",
            _ => callback.ToString(),
        };

        private static string ClassifyAssembly(string assemblyName)
        {
            ScriptLoadContext? context = ScriptCompilationPipeline.CurrentLoadContext;
            if (context != null)
            {
                foreach (Assembly assembly in context.LoadedAssemblies)
                {
                    if (!string.Equals(assembly.GetName().Name, assemblyName, StringComparison.Ordinal))
                        continue;
                    return assemblyName.EndsWith(".Editor", StringComparison.Ordinal)
                        ? "SCRIPT (EDITOR)"
                        : "SCRIPT";
                }
            }

            if (string.Equals(assemblyName, typeof(World).Assembly.GetName().Name, StringComparison.Ordinal))
                return "ENGINE";
            if (string.Equals(assemblyName, typeof(App).Assembly.GetName().Name, StringComparison.Ordinal))
                return "EDITOR";
            return assemblyName;
        }

        private static Border CreateBadge(string text, Color color) => new()
        {
            Background = new SolidColorBrush(Color.FromArgb(32, color.R, color.G, color.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(110, color.R, color.G, color.B)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(5, 1),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 9,
                FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(color),
            },
        };

        private static void RunOnUi(Action action)
        {
            if (Dispatcher.UIThread.CheckAccess()) action();
            else Dispatcher.UIThread.Post(action);
        }

        #endregion
    }
}
