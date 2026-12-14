//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DivisionEngine.Editor.Tasks;
using DivisionEngine.Editor.ViewModels;
using DivisionEngine.Editor.Windowing;
using DivisionEngine.MathUtilities;
using DivisionEngine.Projects;
using DivisionEngine.Settings;
using Material.Icons;
using Material.Icons.Avalonia;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Represents the main UI window of the Division Engine editor.
    /// </summary>
    public partial class MainWindow : Window
    {
        // Bottom nav bar vars
        private static Flyout? tasksFlyout;

        // Docking
        private DockLayout? dockLayout;
        private DockSurface? mainSurface;
        private FloatingWindowManager? floatingManager;
        private bool dockAttached;
        private bool skipNextProjectLayoutLoad;
        private bool mainWindowClosed;

        // Named layouts saved by the user (stored outside any project)
        private readonly CustomLayoutStore customLayouts = CustomLayoutStore.Editor;

        /// <summary>
        /// Initializes a new instance of the <see cref="MainWindow"/> class.
        /// </summary>
        public MainWindow()
        {
            InitializeComponent(); // Initialize the main window components
            if (DataContext is MainWindowViewModel vm) vm.RequestClose = Close;
            SetupViewMenu();
            SetupLayoutsMenu();
            SetupAddMenu();
            SetupUniversalProgressBar(); // Build editor task system UI
            SetupPlayControls();
            SubscribeToEngineEvents();
            UpdatePlayControlsUI();
            SubscribeToProjectEvents();
            SetupWelcomeScreen();
            Opened += OnWindowOpened;
            KeyDown += OnWindowKeyDown;
        }

        /// <inheritdoc/>
        protected override void OnDataContextChanged(EventArgs e)
        {
            base.OnDataContextChanged(e);
            AttachDockWorkspace();
        }

        /// <summary>
        /// Binds the dock host, the floating window manager and the main surface to the
        /// view model's layout. Runs once the DataContext is assigned (the view model is
        /// created after the window in the application startup path).
        /// </summary>
        private void AttachDockWorkspace()
        {
            if (dockAttached || DataContext is not MainWindowViewModel vm) return;

            dockAttached = true;
            dockLayout = vm.Layout;
            floatingManager = new FloatingWindowManager(this, dockLayout);
            mainSurface = new DockSurface(this, EditorDockHost, dockLayout, null, floatingManager);
            EditorDockHost.Attach(mainSurface);
            mainSurface.Register();
            floatingManager.Attach();
        }

        private void SubscribeToProjectEvents()
        {
            ProjectManager.ProjectLoaded += OnProjectLoaded;
            ProjectManager.ProjectClosing += OnProjectClosing;
        }

        /// <summary>
        /// Fills the View menu from the shared window catalog. Regular editor windows
        /// are listed directly; example windows are grouped under an Examples submenu
        /// so they are clearly demonstrations rather than production tools.
        /// </summary>
        private void SetupViewMenu()
        {
            ViewMenu.Items.Clear();

            foreach (EditorWindowCatalogEntry entry in EditorWindowCatalog.Entries)
            {
                if (entry.IsExample) continue;
                ViewMenu.Items.Add(CreateWindowMenuItem(entry));
            }

            List<EditorWindowCatalogEntry> examples = [.. EditorWindowCatalog.Entries.Where(entry => entry.IsExample)];
            if (examples.Count == 0) return;

            ViewMenu.Items.Add(new Separator());
            MenuItem examplesMenu = new()
            {
                Header = CreateWindowMenuHeader("Examples", MaterialIconKind.FlaskOutline),
                Classes = { "main-menu-item" },
            };
            foreach (EditorWindowCatalogEntry example in examples)
                examplesMenu.Items.Add(CreateWindowMenuItem(example));
            ViewMenu.Items.Add(examplesMenu);
        }

        private MenuItem CreateWindowMenuItem(EditorWindowCatalogEntry entry)
        {
            MenuItem item = new()
            {
                Header = CreateWindowMenuHeader(entry.Title, entry.Icon),
                Classes = { "main-menu-item" },
            };
            item.Click += (_, _) => OpenOrFocusWindow(entry);
            return item;
        }

        /// <summary>
        /// Fills Main Menu -> Add from the same catalog and with the same icon-bearing
        /// submenu layout as the World window's background context menu.
        /// </summary>
        private void SetupAddMenu()
        {
            AddMenu.Items.Clear();

            AddMenu.Items.Add(EditorUI.CreateContextMenuItem("Empty Entity", MaterialIconKind.DotsGrid,
                () => EditorUI.CreateEntityStatic("empty")));
            AddMenu.Items.Add(EditorUI.CreateContextMenuItem("Empty Transform", MaterialIconKind.Axis,
                () => EditorUI.CreateEntityStatic("emptyTransform")));
            AddMenu.Items.Add(new Separator());

            foreach (EntityCreationCategory category in EntityCreationCatalog.Categories)
            {
                if (category.StartsSection) AddMenu.Items.Add(new Separator());
                AddMenu.Items.Add(EntityCreationCatalog.CreateCategoryMenu(category));
            }
        }

        private static StackPanel CreateWindowMenuHeader(string title, MaterialIconKind icon)
        {
            StackPanel header = new() { Classes = { "main-menu-header" } };
            header.Children.Add(new MaterialIcon
            {
                Kind = icon,
                Classes = { "main-menu-icon" },
            });
            header.Children.Add(new TextBlock
            {
                Text = title,
                Classes = { "main-menu-header-text" },
            });
            return header;
        }

        /// <summary>
        /// Fills Main Menu -> Layouts. Built-in presets come from the shared preset
        /// catalog; user-saved layouts live in their own "Custom Layouts" section and are
        /// rebuilt whenever one is saved or deleted.
        /// </summary>
        private void SetupLayoutsMenu()
        {
            LayoutsMenu.Items.Clear();

            foreach (EditorLayoutPreset preset in EditorLayoutPresets.All)
            {
                if (preset.StartsSection && LayoutsMenu.Items.Count > 0)
                    LayoutsMenu.Items.Add(new Separator());

                EditorLayoutPreset captured = preset;
                LayoutsMenu.Items.Add(CreateLayoutMenuItem(preset.Name, preset.Description,
                    () => ApplyPresetAsync(captured)));
            }

            LayoutsMenu.Items.Add(new Separator());
            IReadOnlyList<string> names = customLayouts.Names;

            if (names.Count > 0)
            {
                MenuItem customMenu = CreateLayoutSubmenu("Custom Layouts",
                    "Layouts you saved from the current editor arrangement.");
                foreach (string name in names)
                {
                    string capturedName = name;
                    customMenu.Items.Add(CreateLayoutMenuItem(name, "Apply this saved layout.",
                        () => ApplyCustomLayoutAsync(capturedName)));
                }
                LayoutsMenu.Items.Add(customMenu);
            }

            LayoutsMenu.Items.Add(CreateLayoutMenuItem("Save Current Layout...",
                "Save the current tab groups and floating windows as a named layout.",
                SaveCurrentLayoutAsync));

            if (names.Count > 0)
            {
                MenuItem deleteMenu = CreateLayoutSubmenu("Delete Custom Layout",
                    "Remove a saved layout from every project.");
                foreach (string name in names)
                {
                    string capturedName = name;
                    deleteMenu.Items.Add(CreateLayoutMenuItem(name, "Delete this saved layout.",
                        () => DeleteCustomLayoutAsync(capturedName)));
                }
                LayoutsMenu.Items.Add(deleteMenu);
            }
        }

        private static MenuItem CreateLayoutMenuItem(string header, string tooltip, Func<Task> action)
        {
            MenuItem item = new()
            {
                Header = header,
                Classes = { "main-menu-item" },
            };
            if (!string.IsNullOrWhiteSpace(tooltip)) ToolTip.SetTip(item, tooltip);

            item.Click += async (_, _) =>
            {
                try
                {
                    await action();
                }
                catch (Exception ex)
                {
                    Debug.Error($"Layout action '{header}' failed", ex);
                }
            };
            return item;
        }

        private static MenuItem CreateLayoutSubmenu(string header, string tooltip)
        {
            MenuItem item = new()
            {
                Header = header,
                Classes = { "main-menu-item" },
            };
            if (!string.IsNullOrWhiteSpace(tooltip)) ToolTip.SetTip(item, tooltip);
            return item;
        }

        private async Task ApplyPresetAsync(EditorLayoutPreset preset)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            await vm.ApplyEditorLayoutAsync(preset.Create());
        }

        private async Task ApplyCustomLayoutAsync(string name)
        {
            if (DataContext is not MainWindowViewModel vm) return;

            if (!customLayouts.TryGetLayout(name, out EditorLayoutData layout))
            {
                Debug.Warning($"Custom layout '{name}' is no longer available.");
                SetupLayoutsMenu();
                return;
            }

            await vm.ApplyEditorLayoutAsync(layout);
        }

        /// <summary>
        /// Captures the live layout (including floating-window bounds) and saves it under
        /// a user-chosen name. Saving over an existing name replaces it.
        /// </summary>
        private async Task SaveCurrentLayoutAsync()
        {
            if (DataContext is not MainWindowViewModel vm || ProjectManager.CurrentProjectData == null)
                return;

            // The model stores the last known bounds; take them from the live windows first
            // so a custom layout reopens floating groups where the user left them.
            floatingManager?.CaptureBoundsToLayout();
            EditorLayoutData captured = new();
            DockLayoutSerialization.Capture(captured, vm.Layout);

            LayoutNameDialog dialog = new(customLayouts.Names);
            string? name = await dialog.ShowDialog<string?>(this);
            if (string.IsNullOrWhiteSpace(name)) return;

            bool overwrite = customLayouts.Contains(name);
            if (!customLayouts.TrySave(name, captured, overwrite, out string? error))
            {
                ConfirmationDialog failure = new("Save Layout", error ?? "The layout could not be saved.");
                await failure.ShowDialog<bool>(this);
                return;
            }

            SetupLayoutsMenu();
            Debug.Info($"Saved custom editor layout '{CustomLayoutStore.NormalizeName(name)}'.");
        }

        private async Task DeleteCustomLayoutAsync(string name)
        {
            if (!customLayouts.Contains(name)) return;

            ConfirmationDialog confirm = new("Delete Layout",
                $"Delete the custom layout \"{name}\"? This cannot be undone.");
            if (!await confirm.ShowDialog<bool>(this)) return;

            if (!customLayouts.TryDelete(name)) return;
            SetupLayoutsMenu();
            Debug.Info($"Deleted custom editor layout '{name}'.");
        }

        /// <summary>
        /// Opens a window from the View menu. If that window type is already open,
        /// focuses the existing tab instead of creating a duplicate.
        /// </summary>
        private void OpenOrFocusWindow(EditorWindowCatalogEntry entry)
        {
            if (DataContext is not MainWindowViewModel vm) return;

            // Properties windows are deliberately multi-instance: each can be locked to a
            // different object, so View > Properties always opens a fresh inspector
            // (Unity's Inspector behaves the same way). Other window types keep the
            // single-instance focus behaviour.
            if (entry.ViewModelType == typeof(PropertiesWindowViewModel))
            {
                if (EditorWindowCatalog.Create(entry.ViewModelType) is not { } properties) return;
                vm.OpenWindow(properties, entry.DefaultZone);
                ActivateGroup(vm.Layout.FindGroup(properties));
                return;
            }

            EditorWindowViewModel? existing = vm.Layout.AllTabs
                .FirstOrDefault(window => entry.ViewModelType.IsInstanceOfType(window));

            if (existing is not null)
            {
                vm.FocusTab(existing);
                ActivateGroup(vm.Layout.FindGroup(existing));
                return;
            }

            if (EditorWindowCatalog.Create(entry.ViewModelType) is not { } window) return;
            vm.OpenWindow(window, entry.DefaultZone);
            ActivateGroup(vm.Layout.FindGroup(window));
        }

        /// <summary>Brings the main window or the floating window that owns a group to the front.</summary>
        private void ActivateGroup(DockGroupNode? group)
        {
            if (group == null) return;

            // A maximized group hides the rest of the main dock tree. Restore the normal
            // tree before activating a tab that lives in one of the hidden groups.
            mainSurface?.Host.RevealGroup(group);

            if (mainSurface?.Host.ContainsGroup(group) == true) mainSurface.Activate();
            else floatingManager?.WindowForGroup(group)?.Activate();
        }

        private void OnProjectLoaded()
        {
            // Creating a project via Save As already displays the layout that was just
            // written to it; reloading it would rebuild every editor window for nothing.
            if (skipNextProjectLayoutLoad)
            {
                skipNextProjectLayoutLoad = false;
                return;
            }

            Dispatcher.UIThread.Post(async () => await LoadEditorLayoutFromProjectAsync());
        }

        /// <summary>
        /// Skips the next automatic project layout load. Used by Save As, where the
        /// current layout is saved into the new project and already on screen.
        /// </summary>
        public void SkipNextProjectLayoutLoad() => skipNextProjectLayoutLoad = true;

        /// <summary>Cancels a pending <see cref="SkipNextProjectLayoutLoad"/> when project creation failed.</summary>
        public void CancelSkipNextProjectLayoutLoad() => skipNextProjectLayoutLoad = false;

        private void OnProjectClosing()
        {
            SaveEditorLayoutToProject();
            ProjectManager.SaveCurrentProject();
        }

        #region layouts

        /// <summary>
        /// Saves the current editor layout to the loaded project data.
        /// </summary>
        public void SaveEditorLayoutToProject()
        {
            // OnClosing captures the layout before the dock visuals are disposed. Any
            // later save (project close during application shutdown) must not recapture
            // from a torn-down window.
            if (mainWindowClosed) return;
            if (DataContext is not MainWindowViewModel vm || ProjectManager.CurrentProjectData == null) return;

            try
            {
                // Capture live floating-window positions before serializing.
                floatingManager?.CaptureBoundsToLayout();
                DockLayoutSerialization.Capture(ProjectManager.CurrentProjectData.EditorLayout, vm.Layout);
            }
            catch (Exception ex)
            {
                Debug.Error($"Failed to save editor layout: {ex.Message}");
            }
        }

        /// <summary>
        /// Loads the editor layout from the loaded project data. Projects from before the
        /// dockable layout are converted from their four-panel representation.
        /// </summary>
        public Task LoadEditorLayoutFromProjectAsync()
        {
            if (ProjectManager.CurrentProjectData is not DivisionProject project)
                return Task.CompletedTask;

            return LoadEditorLayoutAsync(project.EditorLayout);
        }

        /// <summary>
        /// Replaces the live dock layout with a specific layout tree. Used for project
        /// layouts, built-in presets and saved custom layouts alike.
        /// </summary>
        public Task LoadEditorLayoutAsync(EditorLayoutData data)
        {
            if (DataContext is not MainWindowViewModel vm) return Task.CompletedTask;

            try
            {
                DockLayoutSerialization.Apply(data, vm.Layout);
            }
            catch (Exception ex)
            {
                Debug.Error($"Failed to load editor layout: {ex.Message}");
            }
            return Task.CompletedTask;
        }

        #endregion layouts

        #region welcome

        /// <summary>
        /// Connects the welcome panel to the editor commands. The panel is a plain view:
        /// it reports what was chosen, and the window performs it.
        /// </summary>
        private void SetupWelcomeScreen()
        {
            WelcomeOverlay.NewProjectRequested += async (_, _) =>
            {
                WelcomeOverlay.Dismiss();
                if (DataContext is MainWindowViewModel vm) await vm.NewProjectCommand.ExecuteAsync(null);
            };

            WelcomeOverlay.OpenProjectRequested += async (_, _) =>
            {
                WelcomeOverlay.Dismiss();
                if (DataContext is MainWindowViewModel vm) await vm.OpenProjectCommand.ExecuteAsync(null);
            };

            WelcomeOverlay.ExitRequested += (_, _) =>
            {
                WelcomeOverlay.Dismiss();
                if (DataContext is MainWindowViewModel vm) vm.ExitCommand.Execute(null);
            };

            WelcomeOverlay.RecentProjectRequested += path =>
            {
                WelcomeOverlay.Dismiss();
                if (DataContext is MainWindowViewModel vm) vm.OpenRecentProjectCommand.Execute(path);
            };
        }

        /// <summary>
        /// Shows the welcome panel over the editor. Called at startup and from
        /// Help &gt; Welcome Screen.
        /// </summary>
        public void ShowWelcomeScreen()
        {
            if (DataContext is not MainWindowViewModel vm) return;
            WelcomeOverlay.Open(vm.RecentProjects);
        }

        private void OnWindowOpened(object? sender, EventArgs e)
        {
            // `--project` asks to go straight into a project (the interactive UI tests and
            // file associations use it), so that path deliberately skips the welcome.
            if (EditorProgram.StartupProjectPath is not null) return;
            ShowWelcomeScreen();
        }

        /// <summary>Escape closes the welcome panel, like the dialogs elsewhere in the editor.</summary>
        private void OnWindowKeyDown(object? sender, KeyEventArgs e)
        {
            if (WelcomeOverlay.HandleKey(e.Key)) e.Handled = true;
        }

        private void WelcomeMenuItem_Click(object? sender, RoutedEventArgs e) => ShowWelcomeScreen();

        #endregion
        #region playMode

        /// <summary>
        /// Sets up the play controls toolbar.
        /// </summary>
        private void SetupPlayControls()
        {
            PlayButton?.Click += PlayButton_Click;
            if (PauseButton != null)
            {
                PauseButton.Click += PauseButton_Click;
                PauseButton.Click += (_, _) => UpdatePlayControlsUI();
            }
            AdvanceFrameButton?.Click += AdvanceFrameButton_Click;

            if (VoxelToggle != null)
            {
                VoxelToggle.IsChecked = EngineSettings.Instance.VoxelSdfRendering;
                VoxelToggle.IsCheckedChanged += (_, _) =>
                {
                    EngineSettings.Instance.VoxelSdfRendering = VoxelToggle.IsChecked ?? false;
                    UpdateVoxelToggleUI();
                };
                EngineSettings.VoxelRenderingChanged += () => Dispatcher.UIThread.Post(UpdateVoxelToggleUI);
                UpdateVoxelToggleUI();
            }
        }

        /// <summary>
        /// Reflects the live voxel/exact renderer choice in the toolbar toggle.
        /// </summary>
        private void UpdateVoxelToggleUI()
        {
            bool enabled = EngineSettings.Instance.VoxelSdfRendering;
            if (VoxelToggle != null && VoxelToggle.IsChecked != enabled)
                VoxelToggle.IsChecked = enabled;

            bool on = enabled;
            VoxelText?.Foreground = on ? EditorColor.FromRGB(180, 255, 60) : EditorColor.FromRGB(136, 136, 136);
            VoxelIcon?.Foreground = on ? EditorColor.FromRGB(180, 255, 60) : EditorColor.FromRGB(136, 136, 136);
            VoxelToggle?.BorderBrush = on
                    ? EditorColor.FromRGB(120, 180, 30)
                    : EditorPalette.Brush("Div.Surface.Window", "#111111");
        }

        /// <summary>
        /// Subscribes to engine core events.
        /// </summary>
        private void SubscribeToEngineEvents()
        {
            EngineCore.PlayModeChanged += OnPlayModeChanged;
            EngineCore.PauseChanged += OnPauseChanged;
        }

        /// <summary>
        /// Called when play mode changes.
        /// </summary>
        /// <param name="inPlayMode">Is the engine in play mode or no</param>
        private void OnPlayModeChanged(bool inPlayMode) => Dispatcher.UIThread.Post(UpdatePlayControlsUI);

        /// <summary>Pause and resume do not change play mode, so refresh the pill separately.</summary>
        private void OnPauseChanged(bool isPaused) => Dispatcher.UIThread.Post(UpdatePlayControlsUI);

        /// <summary>
        /// Updates the play controls UI based on current engine state.
        /// </summary>
        private void UpdatePlayControlsUI()
        {
            if (EngineCore.IsInPlayMode)
            {
                FileMenu.IsEnabled = false;
                // The welcome screen offers the same project actions as the File menu, so
                // it is not offered while play mode is running either.
                WelcomeMenuItem.IsEnabled = false;

                if (EngineCore.IsPaused)
                {
                    // Paused
                    PlayIcon.Kind = MaterialIconKind.Stop;
                    PauseIcon.Kind = MaterialIconKind.Play;
                    PlayIcon.Foreground = EditorColor.FromColor(ColorPalette.TomatoRed);
                    PauseIcon.Foreground = EditorColor.FromColor(ColorPalette.Azure);
                    GameModeText.Text = "Paused";
                    GameModeText.Foreground = EditorColor.FromRGB(255, 183, 77);
                    GameModeIndicator.Background = EditorColor.FromRGB(50, 40, 20);

                    AdvanceFrameButton.IsEnabled = true;
                    PauseButton.IsEnabled = true;
                }
                else
                {
                    // Playing
                    PlayIcon.Kind = MaterialIconKind.Stop;
                    PauseIcon.Kind = MaterialIconKind.Pause;
                    PlayIcon.Foreground = EditorColor.FromColor(ColorPalette.TomatoRed);
                    PauseIcon.Foreground = EditorColor.FromColor(ColorPalette.Orange);
                    GameModeText.Text = "Playing";
                    GameModeText.Foreground = EditorColor.FromRGB(139, 195, 74);
                    GameModeIndicator.Background = EditorColor.FromRGB(30, 50, 20);

                    AdvanceFrameButton.IsEnabled = false;
                    PauseButton.IsEnabled = true;
                }
            }
            else
            {
                // Editing
                PlayIcon.Kind = MaterialIconKind.Play;
                PauseIcon.Kind = MaterialIconKind.Pause;
                PlayIcon.Foreground = EditorColor.FromColor(ColorPalette.Lime);
                PauseIcon.Foreground = EditorColor.FromColor(ColorPalette.Orange);
                GameModeText.Text = "Editing";
                GameModeText.Foreground = EditorColor.FromRGB(136, 136, 136);
                GameModeIndicator.Background = EditorColor.FromRGB(40, 40, 40);

                AdvanceFrameButton.IsEnabled = false;
                PauseButton.IsEnabled = false;

                FileMenu.IsEnabled = true;
                WelcomeMenuItem.IsEnabled = true;
            }
        }

        /// <summary>
        /// Play button click handler.
        /// </summary>
        private void PlayButton_Click(object? sender, RoutedEventArgs e)
        {
            if (EngineCore.IsInPlayMode) EngineCore.ExitPlayMode();
            else EngineCore.EnterPlayMode();
        }

        /// <summary>
        /// Pause button click handler.
        /// </summary>
        private void PauseButton_Click(object? sender, RoutedEventArgs e)
        {
            if (EngineCore.IsInPlayMode)
            {
                if (EngineCore.IsPaused) EngineCore.Resume();
                else EngineCore.Pause();
            }
        }

        /// <summary>
        /// Advance frame button click handler.
        /// </summary>
        private void AdvanceFrameButton_Click(object? sender, RoutedEventArgs e)
        {
            if (EngineCore.IsInPlayMode && EngineCore.IsPaused) EngineCore.RunFrame(step: true);
        }

        #endregion
        #region taskManagement

        /// <summary>
        /// Initializes the universal progress bar at the bottom of the editor.
        /// </summary>
        private void SetupUniversalProgressBar()
        {
            EditorTaskManager.TasksChanged += UpdateUniversalProgressBar;

            // Find the progress bar container
            Border? progressBarContainer = this.FindControl<Border>("ProgressBarContainer");
            if (progressBarContainer != null)
            {
                // Create editor tasks flyout
                tasksFlyout = new Flyout
                {
                    Placement = PlacementMode.Top, // Shows above progress bar
                    ShowMode = FlyoutShowMode.TransientWithDismissOnPointerMoveAway,
                    FlyoutPresenterClasses = { "tasks-foldout" }
                };
                UpdateTaskFoldoutContent(tasksFlyout); // Set flyout content

                // Attach click handler to show the flyout
                progressBarContainer.PointerPressed += (s, e) =>
                {
                    if (e.GetCurrentPoint(progressBarContainer).Properties.IsLeftButtonPressed)
                    {
                        UpdateTaskFoldoutContent(tasksFlyout); // Refresh before showing
                        tasksFlyout.ShowAt(progressBarContainer);
                    }
                };
            }
            UpdateUniversalProgressBar();
        }

        /// <summary>
        /// Updates the universal progress bar at the bottom of the editor.
        /// </summary>
        private void UpdateUniversalProgressBar()
        {
            List<EditorTask> tasks = [.. EditorTaskManager.GetAll()];
            TextBlock? progressText = this.FindControl<TextBlock>("ProgressPercentageText");
            TextBlock? taskCountText = this.FindControl<TextBlock>("TaskCountText");

            if (tasks.Count > 0)
            {
                float avgProgress = tasks.Average(t => t.Progress);
                // A task that cannot report progress (a shader compile is one blocking
                // D3DCompile call) animates the bar instead of pinning it to 0%.
                bool indeterminate = tasks.Any(t => t.IsIndeterminate && !t.IsComplete);
                UniversalProgressBar.IsIndeterminate = indeterminate;
                UniversalProgressBar.Value = avgProgress * 100;
                if (progressText != null)
                {
                    progressText.Text = indeterminate ? "..." : $"{avgProgress:P0}";
                    progressText.Foreground = avgProgress >= 1 ? Brushes.White : Brushes.Aquamarine;
                }
                if (taskCountText != null)
                {
                    taskCountText.Text = $"{tasks.Count} task{(tasks.Count != 1 ? "s" : "")}";
                    taskCountText.Foreground = avgProgress >= 1 ? Brushes.White : Brushes.Aquamarine;
                }
                UniversalProgressBar.Foreground = avgProgress >= 1 ? Brushes.SeaGreen : Brushes.Teal;
                UniversalProgressBar.IsVisible = true;
            }
            else
            {
                UniversalProgressBar.IsVisible = false;
                UniversalProgressBar.Value = 0;
                progressText?.Text = "0%";
                taskCountText?.Text = "";
            }

            if (tasksFlyout != null) UpdateTaskFoldoutContent(tasksFlyout);
        }

        /// <summary>
        /// Updates the editor task manager context menu.
        /// </summary>
        /// <param name="flyout">List of tasks in the context menu</param>
        private static void UpdateTaskFoldoutContent(Flyout flyout)
        {
            List<EditorTask> tasks = [.. EditorTaskManager.GetAll()];
            if (tasks.Count == 0)
            {
                flyout.Content = new TextBlock
                {
                    Text = "No background tasks",
                    Classes = { "main-task-empty" },
                };
                return;
            }

            // Create main container that stretches full width
            // The flyout is anchored to the progress bar at the right edge of the window,
            // so it has to stay narrow enough to fit; long descriptions wrap instead of
            // stretching the panel past the window edge.
            StackPanel container = new StackPanel
            {
                Classes = { "main-task-list" },
            };

            // Add each task as a full-width item
            foreach (EditorTask task in tasks)
            {
                Border taskBorder = new Border
                {
                    Child = CreateTaskFoldoutItem(task), // Reuse your existing CreateTaskMenuItem but modify for full width
                    Classes = { "main-task-card" },
                };
                container.Children.Add(taskBorder);
            }

            // Add clear completed section
            List<EditorTask> completedTasks = [.. tasks.Where(t => t.Progress >= 1)];
            if (completedTasks.Count > 0)
            {
                Button clearButton = new Button
                {
                    Content = $"Clear completed ({completedTasks.Count})",
                    Classes = { "main-task-clear" },
                };
                clearButton.Click += (s, e) =>
                {
                    List<EditorTask> currentTasks = [.. EditorTaskManager.GetAll()];
                    IEnumerable<EditorTask> toRemove = [.. currentTasks.Where(t => t.Progress >= 1)];
                    foreach (EditorTask task in toRemove) EditorTaskManager.Remove(task.Id);
                    flyout.Hide();
                };
                container.Children.Add(clearButton);
            }
            flyout.Content = container;
        }

        /// <summary>
        /// Creates a full-width task item for the foldout.
        /// </summary>
        private static Grid CreateTaskFoldoutItem(EditorTask task)
        {
            Grid grid = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(new GridLength(1, GridUnitType.Star)),
                    new ColumnDefinition(GridLength.Auto),
                },
                RowDefinitions =
                {
                    new RowDefinition(GridLength.Auto),
                    new RowDefinition(GridLength.Auto),
                    new RowDefinition(GridLength.Auto),
                },
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };

            // Icon
            MaterialIcon icon = new MaterialIcon
            {
                Kind = task.Icon,
                Classes = { "main-task-icon" },
                Foreground = task.Progress >= 1 ? Brushes.SeaGreen : Brushes.Teal,
            };
            Grid.SetColumn(icon, 0);
            Grid.SetRow(icon, 0);
            Grid.SetRowSpan(icon, 2);

            // Name and close button container
            Grid nameContainer = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition(new GridLength(1, GridUnitType.Star)), // Name
                    new ColumnDefinition(GridLength.Auto), // Close button
                },
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            TextBlock nameText = new TextBlock
            {
                Text = task.Name,
                Classes = { "main-task-name" },
            };
            Grid.SetColumn(nameText, 0);
            MaterialIcon removeIcon = new MaterialIcon
            {
                Kind = MaterialIconKind.Delete,
                Classes = { "main-task-remove-icon" },
                Foreground = Brushes.Gray,
            };
            Button removeButton = new Button
            {
                Content = removeIcon,
                Classes = { "main-task-remove" },
                Tag = task.Id,
            };
            removeButton.PointerEntered += (s, e) => removeIcon.Foreground = Brushes.White;
            removeButton.PointerExited += (s, e) => removeIcon.Foreground = Brushes.Gray;
            removeButton.Click += (s, e) =>
            {
                if (removeButton.Tag is Guid taskId) EditorTaskManager.Remove(taskId);
                e.Handled = true;
            };
            Grid.SetColumn(removeButton, 1);

            nameContainer.Children.Add(nameText);
            nameContainer.Children.Add(removeButton);
            Grid.SetColumn(nameContainer, 1);
            Grid.SetRow(nameContainer, 0);

            // Description
            TextBlock descText = new TextBlock
            {
                Text = task.Description,
                Classes = { "main-task-description" },
            };
            Grid.SetColumn(descText, 1);
            Grid.SetColumnSpan(descText, 2);
            Grid.SetRow(descText, 1);

            // Progress tab
            TextBlock progressText = new TextBlock
            {
                Text = task.IsIndeterminate ? "..." : $"{task.Progress:P0}",
                Classes = { "main-task-progress" },
            };
            Grid.SetColumn(progressText, 1);
            Grid.SetRow(progressText, 1);

            // Progress bar
            ProgressBar progressBar = new ProgressBar
            {
                Value = task.Progress * 100,
                Maximum = 100,
                IsIndeterminate = task.IsIndeterminate && !task.IsComplete,
                Classes = { "main-task-progress-bar" },
                Foreground = task.Progress >= 1 ? Brushes.SeaGreen : Brushes.Teal,
            };
            Grid.SetColumn(progressBar, 0);
            Grid.SetColumnSpan(progressBar, 3);
            Grid.SetRow(progressBar, 2);

            grid.Children.Add(icon);
            grid.Children.Add(nameContainer);
            grid.Children.Add(descText);
            grid.Children.Add(progressText);
            grid.Children.Add(progressBar);
            return grid;
        }

        #endregion

        /// <inheritdoc/>
        protected override void OnClosing(WindowClosingEventArgs e)
        {
            if (ProjectManager.IsCurrentLoaded) SaveEditorLayoutToProject();
            floatingManager?.PrepareForShutdown();
            base.OnClosing(e);
        }

        /// <inheritdoc/>
        protected override void OnClosed(EventArgs e)
        {
            mainWindowClosed = true;
            EditorTaskManager.TasksChanged -= UpdateUniversalProgressBar;
            floatingManager?.Detach();
            mainSurface?.Unregister();
            EditorDockHost.Dispose();
            base.OnClosed(e);
        }
    }
}
