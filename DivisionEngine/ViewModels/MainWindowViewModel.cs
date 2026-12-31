//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using DivisionEngine.Editor.Settings;
using DivisionEngine.Editor.Systems;
using DivisionEngine.Editor.Tasks;
using DivisionEngine.Editor.Undo;
using DivisionEngine.Editor.Windowing;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Scripting;
using DivisionEngine.Settings;
using DivisionEngine.Systems;
using Material.Icons.Avalonia;
using ReactiveUI;
using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace DivisionEngine.Editor.ViewModels
{
    /// <summary>
    /// The view model for the Division Engine editor's parent window.
    /// </summary>
    public partial class MainWindowViewModel : ViewModelBase
    {
        // Window storage
        public static MainWindowViewModel? vm;
        private readonly Window mainWindow;

        // Main window menu bindings
        public Action? RequestClose { get; set; }
        public static bool CanUndo => UndoManager.CanUndo;
        public static bool CanRedo => UndoManager.CanRedo;
        public static bool LayoutsEnabled => ProjectManager.IsCurrentLoaded;
        public static bool HasProject => ProjectManager.IsCurrentLoaded;

        // Dockable editor window layout (tab groups, splits and floating groups)
        public DockLayout Layout { get; } = new();

        // Recent projects
        private ObservableCollection<string> recentProjects = [];
        public ObservableCollection<string> RecentProjects
        {
            get => recentProjects;
            set => this.RaiseAndSetIfChanged(ref recentProjects, value);
        }
        private ObservableCollection<object> recentProjectMenuItems = [];
        public ObservableCollection<object> RecentProjectMenuItems
        {
            get => recentProjectMenuItems;
            set => this.RaiseAndSetIfChanged(ref recentProjectMenuItems, value);
        }

        public bool HasRecentProjects => RecentProjects.Count > 0;

        // Main Window API

        private string? recentControlsText;

        /// <summary>
        /// States what the recent controls text should be.
        /// </summary>
        public string? RecentControlsText
        {
            get => recentControlsText;
            set => this.RaiseAndSetIfChanged(ref recentControlsText, value);
        }

        /// <summary>
        /// Builds the main window view model and initializes default tabs.
        /// </summary>
        public MainWindowViewModel(Window mainWindow)
        {
            this.mainWindow = mainWindow;
            vm = this;

            // A built-in preset defines the startup arrangement; loading a project
            // replaces it with the project's saved dock tree.
            DockLayoutSerialization.Apply(CreateStartupLayoutData(), Layout);

            LoadRecentProjects(); // Load recent projects

            // Undo setup
            UndoManager.UndoStackChanged += OnUndoStackChanged;
            UndoManager.UndoStateRestored += OnUndoStateRestored;
            ProjectManager.ProjectLoaded += ProjectStateChanged;
            ProjectManager.ProjectClosed += ProjectStateChanged;
            ProjectManager.WorldsRebuilt += OnWorldsRebuilt;
            EngineCore.PlayModeChanged += OnPlayModeChanged;
        }

        /// <summary>
        /// Drops undo history and selection when the world is replaced (play mode restores a
        /// snapshot on stop, project transitions create a new world). Entity IDs are world
        /// local, so commands and selections from the previous world must not carry over.
        /// </summary>
        private static void ResetEditorStateForNewWorld()
        {
            UndoManager.Clear();
            Selection.Clear();
        }

        private static void OnPlayModeChanged(bool inPlayMode)
        {
            // Entering play mode leaves the edited world intact; leaving it restores the
            // pre-play snapshot, which replaces every component instance.
            if (!inPlayMode) ResetEditorStateForNewWorld();
        }

        private void ProjectStateChanged()
        {
            // Project transitions replace every world instance; old selections and undo
            // commands refer to worlds that are no longer loaded.
            ResetEditorStateForNewWorld();
            // The Debug Mode selector belongs to the old project too. A rebuilt
            // Environment window starts at None; clear the renderer to match it (and
            // reset any surviving Environment windows) so debug views cannot leak into
            // the newly opened project.
            EnvironmentWindow.ResetDebugMode();
            this.RaisePropertyChanged(nameof(LayoutsEnabled));
            this.RaisePropertyChanged(nameof(HasProject));
        }

        private void OnUndoStackChanged()
        {
            // Update menu item enabled states. Do NOT rebuild the properties panel here:
            // this also runs for every live field edit (slider drags, typing in number
            // boxes), and rebuilding would take focus away from the control being edited.
            this.RaisePropertyChanged(nameof(CanUndo));
            this.RaisePropertyChanged(nameof(CanRedo));
        }

        private static void OnUndoStateRestored() => RefreshEditorUI();

        private static void OnWorldsRebuilt()
        {
            // Script recompiles replace every world instance; IDs may exist in the new
            // worlds but the old selection/undo commands point at unloaded instances.
            // The compile callback can run on a worker thread, so editor state must be
            // touched on the UI thread.
            if (Dispatcher.UIThread.CheckAccess())
            {
                ResetEditorStateForNewWorld();
                RefreshEditorUI();
            }
            else
            {
                Dispatcher.UIThread.Post(() =>
                {
                    ResetEditorStateForNewWorld();
                    RefreshEditorUI();
                });
            }
        }

        private static void RefreshEditorUI()
        {
            if (Selection.SelectedType == SelectionType.Entity && Selection.Entity != uint.MaxValue)
            {
                // If the entity no longer exists in its own world, clear the selection.
                World? selectedWorld = Selection.EntityWorld ?? WorldManager.CurrentWorld;
                if (selectedWorld == null || !WorldManager.IsWorldLoaded(selectedWorld) ||
                    !selectedWorld.EntityExists(Selection.Entity)) Selection.Clear();
                else PropertiesWindow.LoadEntityComponents(Selection.Entity);
            }
            else if (Selection.SelectedType == SelectionType.Asset && !string.IsNullOrEmpty(Selection.Asset))
            {
                // Refresh asset properties
                // PropertiesWindow.LoadAssetProperties(Selection.Asset);
            }
            else PropertiesWindow.LoadWorldData(WorldManager.CurrentWorld);

            // Locked inspectors do not follow the selection, but undo/redo and world rebuilds
            // can change their pinned target too; refresh them explicitly.
            PropertiesWindow.RefreshLockedWindows();
        }

        private void LoadRecentProjects()
        {
            EditorSettings settings = EditorSettings.Instance;
            RecentProjects = new ObservableCollection<string>(settings.RecentProjects);
            this.RaisePropertyChanged(nameof(HasRecentProjects));
            UpdateRecentProjectMenuItems();

            Debug.Info($"Loaded {RecentProjects.Count} recent projects");
        }

        private void AddToRecentProjects(string path)
        {
            EditorSettings.Instance.AddRecentProject(path);
            SettingsManager.SaveSettings(EditorSettings.Instance);
            LoadRecentProjects(); // Reload to update the collection
        }

        private void UpdateRecentProjectMenuItems()
        {
            ObservableCollection<object> items = [];

            // Add project items
            foreach (string project in RecentProjects)
            {
                MenuItem menuItem = new MenuItem
                {
                    Foreground = Brushes.White,
                    Command = OpenRecentProjectCommand,
                    CommandParameter = project,
                    Header = CreateRecentProjectHeader(project),
                };
                items.Add(menuItem);
            }

            // Add separator and clear all if there are items
            if (items.Count > 0)
            {
                items.Add(new Separator());
                MenuItem clearMenuItem = new MenuItem
                {
                    Foreground = Brushes.White,
                    Command = ClearRecentProjectsCommand,
                    Header = CreateClearAllHeader(),
                };
                items.Add(clearMenuItem);
            }
            RecentProjectMenuItems = items;
        }

        private static StackPanel CreateRecentProjectHeader(string projectPath)
        {
            StackPanel displayPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Margin = new Thickness(2, 2, 10, 2),
            };
            displayPanel.Children.Add(new MaterialIcon
            {
                Kind = Material.Icons.MaterialIconKind.Folder,
                Width = 16,
                Height = 16,
                Foreground = EditorColor.FromRGB(200, 200, 200),
                VerticalAlignment = VerticalAlignment.Center,
            });

            StackPanel textPanel = new StackPanel
            {
                Orientation = Orientation.Vertical,
                Spacing = 0,
            };
            textPanel.Children.Add(new TextBlock
            {
                Text = Path.GetFileName(projectPath),
                FontWeight = FontWeight.SemiBold,
                FontSize = 12,
                Foreground = Brushes.White,
            });
            textPanel.Children.Add(new TextBlock
            {
                Text = Path.GetDirectoryName(projectPath) ?? "",
                FontSize = 10,
                Foreground = Brushes.Gray,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 300,
            });

            displayPanel.Children.Add(textPanel);
            return displayPanel;
        }

        private static StackPanel CreateClearAllHeader()
        {
            StackPanel panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
            };
            panel.Children.Add(new MaterialIcon
            {
                Kind = Material.Icons.MaterialIconKind.Delete,
                Width = 14,
                Height = 14,
                Foreground = EditorColor.FromRGB(200, 128, 128),
            });
            panel.Children.Add(new TextBlock
            {
                Text = "Clear All",
                Foreground = Brushes.White,
            });
            return panel;
        }

        [RelayCommand]
        private async Task NewProject()
        {
            try
            {
                ConfirmationDialog confirmDialog = new ConfirmationDialog("New Project",
                        $"Would you like to create a new project?");
                if (await confirmDialog.ShowDialog<bool>(mainWindow))
                {
                    await CreateNewProjectAsync();
                }
            }
            catch (Exception ex)
            {
                Debug.Error($"Error creating new project", ex);
            }
        }

        /// <summary>
        /// Saves the open project, closes it, and returns the editor to the state a freshly
        /// started editor has: a new default world, the default layout, and no project
        /// loaded. File > New calls this after the user confirms.
        /// </summary>
        public async Task CreateNewProjectAsync()
        {
            // Save before closing: closing drops the live world. The layout is part of the
            // project file too, so the user's arrangement is not lost with the project.
            if (ProjectManager.IsCurrentLoaded)
            {
                if (mainWindow is MainWindow layoutWindow) layoutWindow.SaveEditorLayoutToProject();
                ProjectManager.SaveCurrentProject();
            }

            ProjectManager.CloseProject();

            // Closing a project unbinds the renderer and clears every world. Rebind the
            // renderer here through EnsureDefaultWorld, otherwise the environment window
            // keeps presenting the last frame of the closed project and ignores edits.
            WorldManager.EnsureDefaultWorld();
            ResetEditorStateForNewWorld();

            // A project provides its own saved layout when opened. With no project left,
            // a new project starts from the same built-in arrangement as editor startup.
            await ApplyEditorLayoutAsync(CreateStartupLayoutData());
            RecentControlsText = null;
        }

        [RelayCommand]
        private async Task NewWorld()
        {
            try
            {
                if (!ProjectManager.IsCurrentLoaded) return;

                string folder = Path.Combine(
                    ProjectManager.CurrentProjectPath!, "Assets", WorldStore.FolderName);
                await EditorWorlds.CreateWorldInteractiveAsync(mainWindow, folder);
            }
            catch (Exception ex)
            {
                Debug.Error("Error creating world", ex);
            }
        }

        [RelayCommand]
        private async Task OpenProject()
        {
            try
            {
                var suggestedLocation = await GetSuggestedProjectLocation(); // Get the starting folder
                var result = await mainWindow.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = "Open Project Folder",
                    AllowMultiple = false,
                    SuggestedStartLocation = suggestedLocation
                });

                if (result.Count > 0 && !string.IsNullOrEmpty(result[0].Path.LocalPath))
                {
                    string projectPath = result[0].Path.LocalPath;
                    projectPath = Path.TrimEndingDirectorySeparator(projectPath);
                    await OpenProjectAtPath(projectPath);
                }
            }
            catch (Exception ex)
            {
                Debug.Error($"Error opening project", ex);
            }
        }

        /// <summary>
        /// Determines the best starting folder for the open project dialog.
        /// </summary>
        private async Task<IStorageFolder?> GetSuggestedProjectLocation()
        {
            try
            {
                // Use the most recent project's folder (if it exists)
                if (RecentProjects.Count > 0)
                {
                    string mostRecentProject = RecentProjects[0];
                    string? parentDirectory = Path.GetDirectoryName(mostRecentProject);
                    if (!string.IsNullOrEmpty(parentDirectory) && Directory.Exists(parentDirectory))
                    {
                        var parentFolder = await mainWindow.StorageProvider.TryGetFolderFromPathAsync(parentDirectory);
                        if (parentFolder != null)
                        {
                            Debug.Info($"Using parent folder of most recent project: {parentDirectory}");
                            return parentFolder;
                        }
                    }
                }

                // Fallback to Documents folder
                var documents = await mainWindow.StorageProvider.TryGetWellKnownFolderAsync(WellKnownFolder.Documents);
                if (documents != null)
                {
                    Debug.Info("Using Documents folder as fallback");
                    return documents;
                }
            }
            catch (Exception ex)
            {
                Debug.Error($"Error determining suggested project location", ex);
            }

            return null;
        }

        [RelayCommand]
        private async Task OpenRecentProject(string path)
        {
            try
            {
                await OpenProjectAtPath(path);
            }
            catch (Exception ex)
            {
                Debug.Error($"Error opening recent project: {path}", ex);
            }
        }

        /// <summary>
        /// Opens a project directly, without the folder picker. Used by the
        /// <c>--project</c> startup option and the interactive UI tests.
        /// </summary>
        public Task LoadProjectFromPathAsync(string projectPath) => OpenProjectAtPath(projectPath);

        private async Task OpenProjectAtPath(string projectPath)
        {
            if (ProjectManager.IsDivisionProject(projectPath)) // Check if this is a valid project directory
            {
                bool success = ProjectManager.LoadProject(projectPath);
                if (success) // Check if loaded project
                {
                    // The new project has its own world and entity IDs: drop the previous
                    // project's undo history and selection before anything can act on them.
                    ResetEditorStateForNewWorld();
                    AddToRecentProjects(projectPath);
                    AssetsWindow.LoadAssetsForCurrentProject();
                }
                else
                {
                    Debug.Error($"Failed to load project: {projectPath}");
                    // Loading closes the previous project before validating the new one,
                    // so a failed open must leave the editor with a world to edit.
                    WorldManager.EnsureDefaultWorld();
                }
            }
            else Debug.Info("Selected folder is not a valid Division Engine project");
        }

        [RelayCommand]
        private void ClearRecentProjects()
        {
            EditorSettings.Instance.ClearRecentProjects();
            SettingsManager.SaveSettings(EditorSettings.Instance); // Save immediately 
            LoadRecentProjects(); // Reload in ViewModel
            this.RaisePropertyChanged(nameof(HasRecentProjects)); // Force UI update
        }

        [RelayCommand]
        private async Task SaveProject()
        {
            try
            {
                if (EngineCore.IsInPlayMode)
                {
                    RecentControlsText = "Save is disabled while play mode is running.";
                    return;
                }

                if (ProjectManager.IsCurrentLoaded)
                {
                    // Keep the dock tree and floating-window bounds in step with the
                    // project file when the user saves manually, not only on close.
                    if (mainWindow is MainWindow editorWindow) editorWindow.SaveEditorLayoutToProject();
                    bool saved = ProjectManager.SaveCurrentProject();
                    RecentControlsText = saved ? "Project saved." : "The project could not be saved.";
                }
                else await SaveProjectAs();
            }
            catch (Exception ex)
            {
                Debug.Error($"Error saving project", ex);
            }
        }

        /// <summary>
        /// Invokes the same guarded save path as File &gt; Save for the global Ctrl+S shortcut.
        /// </summary>
        public void SaveProjectFromShortcut() => _ = SaveProject();

        [RelayCommand]
        private async Task SaveProjectAs()
        {
            EditorTask t = EditorTaskManager.Create("Saving Project", "Creating new project...", 0f);
            try
            {
                EditorTaskManager.Update(t.Id, 0.25f);

                // Get project name
                ProjectNameDialog projectNameDialog = new ProjectNameDialog();
                string? projectName = await projectNameDialog.ShowDialog<string>(mainWindow);
                EditorTaskManager.Update(t.Id, 0.5f);

                if (string.IsNullOrWhiteSpace(projectName))
                {
                    EditorTaskManager.Complete(t.Id);
                    return;
                }

                // Get suggested location for saving
                var suggestedLocation = await GetSuggestedProjectLocation();

                // Choose folder location
                var folderResult = await mainWindow.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = "Select Project Location",
                    AllowMultiple = false,
                    SuggestedStartLocation = suggestedLocation
                });
                EditorTaskManager.Update(t.Id, 0.75f);

                if (folderResult.Count == 0 || string.IsNullOrEmpty(folderResult[0].Path.LocalPath))
                {
                    EditorTaskManager.Complete(t.Id);
                    return;
                }

                string selectedFolder = folderResult[0].Path.LocalPath;
                string projectPath = Path.Combine(selectedFolder, projectName);

                // Check if folder already exists
                if (Directory.Exists(projectPath) && Directory.GetFiles(projectPath, "*.divp").Length > 0)
                {
                    ConfirmationDialog confirmDialog = new ConfirmationDialog("Project Exists",
                        $"A project named '{projectName}' already exists at this location. Overwrite?");
                    bool overwrite = await confirmDialog.ShowDialog<bool>(mainWindow);
                    EditorTaskManager.Update(t.Id, 1f);
                    if (!overwrite)
                    {
                        EditorTaskManager.Complete(t.Id);
                        return;
                    }
                }

                // SaveNewProject raises ProjectLoaded; the current layout is already the
                // one we want, so skip the automatic reload and write it into the new
                // project instead (rather than rebuilding every editor window).
                if (mainWindow is MainWindow layoutWindow) layoutWindow.SkipNextProjectLayoutLoad();

                // Save project
                bool success = ProjectManager.SaveNewProject(projectName, projectPath);
                if (success)
                {
                    // SaveNewProject writes a default layout; replace it with the layout
                    // the user is currently looking at.
                    if (mainWindow is MainWindow editorWindow)
                    {
                        editorWindow.SaveEditorLayoutToProject();
                        ProjectManager.SaveCurrentProject();
                    }
                    AddToRecentProjects(projectPath);
                    AssetsWindow.LoadAssetsForCurrentProject();
                }
                else
                {
                    if (mainWindow is MainWindow failedWindow) failedWindow.CancelSkipNextProjectLayoutLoad();
                    Debug.Error("Failed to save project");
                }
                EditorTaskManager.Complete(t.Id);
            }
            catch (Exception ex)
            {
                Debug.Error($"Error saving project", ex);
                EditorTaskManager.Complete(t.Id);
            }
        }

        [RelayCommand]
        private void Exit()
        {
            Debug.Info("Exiting Division Engine Editor");
            RequestClose?.Invoke();
        }

        [RelayCommand]
        private static void Undo() => UndoManager.Undo();

        [RelayCommand]
        private static void Redo() => UndoManager.Redo();

        [RelayCommand]
        private static void ReloadTextures() => TextureSystem.MarkDirty();

        [RelayCommand]
        private static void ReloadAllShaders() => ShaderReload.Run();

        [RelayCommand]
        private static async Task RecompileScripts()
        {
            if (!ProjectManager.IsCurrentLoaded)
            {
                Debug.Warning("Recompile Scripts: no project is loaded.");
                return;
            }

            await ScriptCompilationPipeline.RefreshAndCompileAsync();
        }

        [RelayCommand]
        private static void ClearShaderCache() => ShaderCacheTools.ClearAndRecompile();

        [RelayCommand]
        private static void About()
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = EditorLinks.Wiki,
                UseShellExecute = true,
            });
        }

        [RelayCommand]
        private static void Roadmap()
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = EditorLinks.Roadmap,
                UseShellExecute = true,
            });
        }

        [RelayCommand]
        private static void Forum()
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = EditorLinks.Discussions,
                UseShellExecute = true,
            });
        }

        [RelayCommand]
        private static void NorthRoc()
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = EditorLinks.Website,
                UseShellExecute = true,
            });
        }

        [RelayCommand]
        private static void OpenLogDirectory() => Debug.OpenLogDirectory();

        [RelayCommand]
        private static void OpenLogFile() => Debug.OpenLogFile();

        /// <summary>
        /// Creates an entity straight from the "Add" menu.
        /// </summary>
        /// <param name="entityType">Entity type to add (as camel case string key)</param>
        [RelayCommand]
        private static void CreateEntity(string entityType) => EditorUI.CreateEntityStatic(entityType);

        /// <summary>
        /// Opens a window in the first tab group of a logical zone, creating no new group.
        /// Used by the View menu and by the tab group plus buttons.
        /// </summary>
        public void OpenWindow(EditorWindowViewModel viewModel, string zone)
        {
            DockGroupNode? group = Layout.FindGroupByZone(zone);
            if (group == null) return;
            Layout.AddTab(group, viewModel);
            group.SelectedTab = viewModel;
        }

        /// <summary>Selects a tab wherever it currently lives (docked or floating).</summary>
        public void FocusTab(EditorWindowViewModel tab)
        {
            DockGroupNode? group = Layout.FindGroup(tab);
            group?.SelectedTab = tab;
        }

        /// <summary>
        /// The layout the editor starts with before a project is loaded. It comes from the
        /// Default preset, so the startup arrangement and the Layouts menu cannot drift apart.
        /// </summary>
        private static EditorLayoutData CreateStartupLayoutData() =>
            EditorLayoutPresets.DefaultPreset.Create();

        /// <summary>
        /// Replaces the live editor layout and records it as the project's layout, so the
        /// choice is saved with the project. The input is cloned: preset and custom layout
        /// definitions are shared, and must never become project state themselves.
        /// </summary>
        /// <param name="layout">Layout to apply.</param>
        public async Task ApplyEditorLayoutAsync(EditorLayoutData layout)
        {
            EditorLayoutData copy = layout.Clone();
            ProjectManager.CurrentProjectData?.EditorLayout = copy;

            if (mainWindow is MainWindow window)
            {
                await window.LoadEditorLayoutAsync(copy);
                return;
            }

            DockLayoutSerialization.Apply(copy, Layout);
        }
    }
}
