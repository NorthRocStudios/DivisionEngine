//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DivisionEngine.Editor.Systems;
using DivisionEngine.Editor.ViewModels;
using DivisionEngine.Editor.Windowing;
using DivisionEngine.MathLib;
using DivisionEngine.MathUtilities;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Scripting;
using Material.Icons;
using Material.Icons.Avalonia;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace DivisionEngine.Editor;

/// <summary>
/// Class that represents a console window in Division.
/// </summary>
public partial class ConsoleWindow : EditorWindow
{
    public const int MaxDisplayedLogEntries = 1000;

    /// <summary>
    /// Rendering style for the log list. Persisted statically across all
    /// console windows so closing and reopening keeps the same mode.
    /// </summary>
    public enum ConsoleView
    {
        /// <summary>
        /// Detailed cards with caller info, expandable multi-line messages.
        /// </summary>
        Verbose,
        /// <summary>
        /// Compact monospace lines, one per entry. Pairs with the command bar.
        /// </summary>
        Terminal,
    }

    // Display panels
    private readonly StackPanel logList;
    private readonly StackPanel controlsPanel;
    private readonly ScrollViewer scrollViewer;
    private readonly CheckBox autoscrollCheckbox;
    private readonly CheckBox collapseCheckbox;
    private readonly ComboBox filterLogTypeBox;
    private readonly Button clearButton;
    private readonly Button viewToggleButton;
    private readonly MaterialIcon viewToggleIcon;
    private readonly TextBox searchBox;
    private readonly MaterialIcon searchIcon;
    private readonly Border commandBar;
    private readonly TextBox commandInput;
    private readonly Button stopButton;

    // State
    private bool autoScroll;
    private bool collapseEnabled;
    private bool logSubscribed;
    private bool runnerSubscribed;
    private string searchFilter = string.Empty;

    // Static so the view mode persists across console window instances
    private static ConsoleView currentView = ConsoleView.Terminal;

    // Set by `cd`; null means "follow the open project, or the editor's launch directory".
    private static string? workingDirectoryOverride;

    private readonly Lock threadLock;

    // Command history for up/down navigation
    private readonly List<string> commandHistory = [];
    private int historyIndex = -1;

    /// <summary>
    /// Represents a group of identical log entries.
    /// </summary>
    private class GroupedLogEntry
    {
        public LogEntry FirstLog { get; set; } = null!;
        public int Count { get; set; } = 1;
        public Border? Control { get; set; }
    }

    private readonly Dictionary<string, GroupedLogEntry> groupedLogs = [];

    public ConsoleWindow()
    {
        InitializeComponent();

        autoScroll = true;
        collapseEnabled = false;
        threadLock = new Lock();

        clearButton = new Button
        {
            Content = "Clear",
            Classes = { "editor-tool-button" },
            Margin = new Thickness(4, 0, 4, 0),
        };
        ToolTip.SetTip(clearButton, "Clear logs (script diagnostics are preserved)");
        clearButton.Click += ClearButton_Click;

        autoscrollCheckbox = new CheckBox
        {
            Content = "Auto Scroll",
            Classes = { "console-toggle" },
            IsChecked = autoScroll,
        };
        autoscrollCheckbox.IsCheckedChanged += (_, _) => autoScroll = autoscrollCheckbox.IsChecked == true;

        collapseCheckbox = new CheckBox
        {
            Content = "Collapse",
            Classes = { "console-toggle" },
            IsChecked = collapseEnabled,
        };
        collapseCheckbox.IsCheckedChanged += (_, _) =>
        {
            collapseEnabled = collapseCheckbox.IsChecked == true;
            ReloadLogs();
        };

        searchIcon = new MaterialIcon
        {
            Kind = MaterialIconKind.Search,
            Foreground = EditorColor.FromRGB(128, 128, 128),
            Margin = new Thickness(6, 0, 0, 0),
            Width = 12,
            Height = 12,
        };
        searchBox = new TextBox
        {
            InnerLeftContent = searchIcon,
            PlaceholderText = "Search Logs...",
            Classes = { "console-search" },
        };
        searchBox.TextChanged += SearchBox_TextChanged;

        // Log type filter dropdown
        filterLogTypeBox = BuildFilterDropdown();
        filterLogTypeBox.SelectionChanged += (_, _) => ReloadLogs();

        // View mode toggle - initialized from the static field so the mode
        // is consistent regardless of which window instance is opening.
        viewToggleIcon = new MaterialIcon
        {
            Kind = currentView == ConsoleView.Verbose ? MaterialIconKind.Terminal : MaterialIconKind.ViewList,
            Width = 16,
            Height = 16,
            Foreground = EditorColor.FromRGB(200, 200, 200),
            VerticalAlignment = VerticalAlignment.Center,
        };
        viewToggleButton = new Button
        {
            Content = viewToggleIcon,
            Classes = { "editor-tool-button", "icon" },
            Margin = new Thickness(8, 0, 0, 0),
        };
        ToolTip.SetTip(viewToggleButton, currentView == ConsoleView.Verbose
            ? "Switch to terminal view"
            : "Switch to verbose view");
        AutomationProperties.SetName(viewToggleButton, "Toggle console view");
        viewToggleButton.Click += (_, _) => ToggleView();

        logList = new StackPanel { Orientation = Orientation.Vertical };
        controlsPanel = new StackPanel
        {
            Classes = { "editor-toolbar" },
            Orientation = Orientation.Horizontal,
            Spacing = 0,
        };
        scrollViewer = new ScrollViewer
        {
            Content = logList,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        controlsPanel.Children.Add(clearButton);
        controlsPanel.Children.Add(autoscrollCheckbox);
        controlsPanel.Children.Add(collapseCheckbox);
        controlsPanel.Children.Add(viewToggleButton);
        controlsPanel.Children.Add(searchBox);
        controlsPanel.Children.Add(filterLogTypeBox);

        commandBar = BuildCommandBar(out commandInput, out stopButton);
        commandBar.IsVisible = currentView == ConsoleView.Terminal;
        stopButton.IsVisible = false;

        DockPanel mainPanel = new DockPanel { Background = EditorColor.FromRGB(45, 45, 45) };
        DockPanel.SetDock(controlsPanel, Dock.Top);
        DockPanel.SetDock(commandBar, Dock.Bottom);
        mainPanel.Children.Add(controlsPanel);
        mainPanel.Children.Add(commandBar);
        mainPanel.Children.Add(scrollViewer);

        AttachBackgroundContextMenu();

        Loaded += (_, _) =>
        {
            SubscribeToLogs();
            SubscribeToRunner();
            ReloadLogs();

            if (currentView == ConsoleView.Terminal)
                Dispatcher.UIThread.Post(() => commandInput.Focus(), DispatcherPriority.Background);
        };

        // The dock recreates window content when tabs are switched, so these
        // subscriptions are tied to the visual lifetime instead of the instance.
        Unloaded += (_, _) =>
        {
            UnsubscribeFromLogs();
            UnsubscribeFromRunner();
        };

        ReloadLogs();
        Border? border = this.FindControl<Border>("MainBorder");
        border?.Child = mainPanel;
    }

    private void SubscribeToLogs()
    {
        if (logSubscribed) return;
        Debug.OnLogUpdate += Debug_OnLogUpdate;
        ScriptCompilationPipeline.CompilationCompleted += OnCompilationCompleted;
        logSubscribed = true;
    }

    private void UnsubscribeFromLogs()
    {
        if (!logSubscribed) return;
        Debug.OnLogUpdate -= Debug_OnLogUpdate;
        ScriptCompilationPipeline.CompilationCompleted -= OnCompilationCompleted;
        logSubscribed = false;
    }

    private void SubscribeToRunner()
    {
        if (runnerSubscribed) return;
        CliProcessRunner.Shared.Finished += OnCliCommandFinished;
        runnerSubscribed = true;
        SetCommandRunning(CliProcessRunner.Shared.IsRunning);
    }

    private void UnsubscribeFromRunner()
    {
        if (!runnerSubscribed) return;
        CliProcessRunner.Shared.Finished -= OnCliCommandFinished;
        runnerSubscribed = false;
    }

    #region viewMode

    private void ToggleView()
    {
        currentView = currentView == ConsoleView.Verbose
            ? ConsoleView.Terminal
            : ConsoleView.Verbose;

        viewToggleIcon.Kind = currentView == ConsoleView.Verbose
            ? MaterialIconKind.Terminal
            : MaterialIconKind.ViewList;

        ToolTip.SetTip(viewToggleButton, currentView == ConsoleView.Verbose
            ? "Switch to terminal view"
            : "Switch to verbose view");

        commandBar.IsVisible = currentView == ConsoleView.Terminal;

        ReloadLogs();

        if (currentView == ConsoleView.Terminal)
            Dispatcher.UIThread.Post(() => commandInput.Focus(), DispatcherPriority.Background);
    }

    #endregion
    #region commandBar

    private Border BuildCommandBar(out TextBox input, out Button stop)
    {
        TextBlock prompt = new()
        {
            Text = ">",
            Classes = { "console-prompt" },
        };

        // The help button opens the full command reference instead of a tooltip.
        MaterialIcon helpIcon = new()
        {
            Kind = MaterialIconKind.HelpCircleOutline,
            Width = 14,
            Height = 14,
            Foreground = EditorColor.FromRGB(140, 140, 140),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Button helpButton = new()
        {
            Content = helpIcon,
            Classes = { "editor-tool-button", "icon" },
            Margin = new Thickness(4, 0, 0, 0),
        };
        ToolTip.SetTip(helpButton, "Command reference");
        AutomationProperties.SetName(helpButton, "Console command reference");
        helpButton.Click += (_, _) => CommandHelp([]);

        // Only visible while a child CLI command is running.
        MaterialIcon stopIcon = new()
        {
            Kind = MaterialIconKind.StopCircleOutline,
            Width = 14,
            Height = 14,
            Foreground = EditorColor.FromRGB(220, 130, 110),
            VerticalAlignment = VerticalAlignment.Center,
        };
        stop = new Button
        {
            Content = stopIcon,
            Classes = { "editor-tool-button", "icon" },
            Margin = new Thickness(2, 0, 0, 0),
        };
        ToolTip.SetTip(stop, "Stop the running command");
        AutomationProperties.SetName(stop, "Stop running console command");
        stop.Click += (_, _) => CommandCancel([]);

        input = new TextBox
        {
            Classes = { "console-command-input" },
            PlaceholderText = "Division CLI command or console command",
        };
        AutomationProperties.SetName(input, "Console command input");
        input.KeyDown += CommandInput_KeyDown;

        Border bar = new() { Classes = { "console-command-bar" } };

        DockPanel layout = new();
        DockPanel.SetDock(prompt, Dock.Left);
        DockPanel.SetDock(helpButton, Dock.Right);
        DockPanel.SetDock(stop, Dock.Right);
        layout.Children.Add(prompt);
        layout.Children.Add(helpButton);
        layout.Children.Add(stop);
        layout.Children.Add(input);
        bar.Child = layout;
        return bar;
    }

    private void CommandInput_KeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                ExecuteCommand(commandInput.Text ?? string.Empty);
                commandInput.Text = string.Empty;
                historyIndex = -1;
                e.Handled = true;
                break;

            case Key.Up:
                if (commandHistory.Count == 0) break;
                historyIndex = historyIndex < 0
                    ? commandHistory.Count - 1
                    : math.max(0, historyIndex - 1);
                commandInput.Text = commandHistory[historyIndex];
                commandInput.CaretIndex = commandInput.Text.Length;
                e.Handled = true;
                break;

            case Key.Down:
                if (historyIndex < 0) break;
                historyIndex++;
                if (historyIndex >= commandHistory.Count)
                {
                    historyIndex = -1;
                    commandInput.Text = string.Empty;
                }
                else
                {
                    commandInput.Text = commandHistory[historyIndex];
                }
                commandInput.CaretIndex = commandInput.Text.Length;
                e.Handled = true;
                break;

            case Key.Escape:
                commandInput.Text = string.Empty;
                historyIndex = -1;
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// Splits the typed line, then either handles it as an editor console command or
    /// forwards it to the Division CLI in a child process. Prefixing a command with
    /// <c>--cli</c> forces the CLI path, which is how the headless versions of
    /// <c>recompile</c>, <c>diagnostics</c>, <c>count</c> and <c>log</c> are reached.
    /// </summary>
    private void ExecuteCommand(string rawInput)
    {
        string input = rawInput.Trim();
        if (string.IsNullOrEmpty(input)) return;

        commandHistory.Add(input);
        if (commandHistory.Count > 100) commandHistory.RemoveAt(0);
        historyIndex = -1;

        Debug.Log($"> {input}", LogLevel.Info);

        List<string> tokens;
        try
        {
            tokens = CommandLineParser.Split(input);
        }
        catch (FormatException ex)
        {
            Debug.Error(ex.Message);
            return;
        }

        if (tokens.Count == 0) return;

        bool forceCli = tokens[0].Equals("--cli", StringComparison.OrdinalIgnoreCase);
        if (forceCli)
        {
            tokens.RemoveAt(0);
            if (tokens.Count == 0)
            {
                Debug.Warning("Usage: --cli <command> [options]");
                return;
            }
        }

        string verb = tokens[0].ToLowerInvariant();
        string[] args = [.. tokens.Skip(1)];

        if (!forceCli && ConsoleCommandCatalog.TryFind(verb, out ConsoleCommandInfo consoleCommand))
        {
            ExecuteConsoleCommand(consoleCommand, args);
            return;
        }

        if (CliCommandCatalog.TryFind(verb, out CliCommandInfo cliCommand))
        {
            RunCliCommand(cliCommand, args);
            return;
        }

        Debug.Warning(forceCli
            ? $"Unknown Division CLI command: '{verb}'. Type 'help' for the command reference."
            : $"Unknown command: '{verb}'. Type 'help' for the command reference.");
    }

    private void ExecuteConsoleCommand(ConsoleCommandInfo command, string[] args)
    {
        switch (command.Name)
        {
            case "help": CommandHelp(args); break;
            case "clear": CommandClear(); break;
            case "recompile": CommandRecompile(); break;
            case "filter": CommandFilter(args); break;
            case "search": CommandSearch(args); break;
            case "count": CommandCount(); break;
            case "diagnostics": CommandDiagnostics(); break;
            case "view": CommandView(args); break;
            case "collapse": CommandCollapse(args); break;
            case "autoscroll": CommandAutoscroll(args); break;
            case "log": CommandLog(args); break;
            case "open": CommandLogOpen(); break;
            case "dir": CommandLogDir(); break;
            case "exit": CommandExit(); break;
            case "cancel": CommandCancel(args); break;
            case "cd": CommandCd(args); break;
            case "pwd": CommandPwd(); break;
            case "play": CommandPlay(args); break;
            case "save": CommandSave(); break;
            case "reload-shaders": CommandReloadShaders(); break;
            case "world": CommandWorld(); break;
            case "entities": CommandEntities(args); break;
            case "layout": CommandLayout(args); break;
            default:
                Debug.Warning($"Console command '{command.Name}' is registered but not handled.");
                break;
        }
    }

    private void RunCliCommand(CliCommandInfo command, string[] args)
    {
        if (CliProcessRunner.Shared.IsRunning)
        {
            Debug.Warning($"'{CliProcessRunner.Shared.CurrentCommand}' is still running. Wait for it or type 'cancel'.");
            return;
        }

        List<string> tokens = [command.Name, .. args];
        if (!CliProcessRunner.Shared.TryStart(tokens, WorkingDirectory, out string? error))
        {
            Debug.Error(error ?? "Could not start the Division CLI.");
            return;
        }

        SetCommandRunning(true);
    }

    private void OnCliCommandFinished(CliCommandResult result)
    {
        void UpdateStopButton() => SetCommandRunning(CliProcessRunner.Shared.IsRunning);

        if (Dispatcher.UIThread.CheckAccess())
        {
            UpdateStopButton();
            return;
        }

        try
        {
            Dispatcher.UIThread.Post(UpdateStopButton);
        }
        catch (InvalidOperationException)
        {
            // The editor is shutting down and the dispatcher is already gone.
        }
    }

    private void SetCommandRunning(bool running)
    {
        stopButton.IsVisible = running;
        if (running || currentView != ConsoleView.Terminal) return;

        try
        {
            Dispatcher.UIThread.Post(() => commandInput.Focus(), DispatcherPriority.Background);
        }
        catch (InvalidOperationException)
        {
            // The editor is shutting down and the dispatcher is already gone.
        }
    }

    private async void CommandHelp(string[] args)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            Debug.Warning("The command reference needs an editor window.");
            return;
        }

        ConsoleHelpDialog dialog = new(args.Length == 0 ? null : string.Join(' ', args), WorkingDirectory);
        await dialog.ShowDialog(owner);

        if (currentView == ConsoleView.Terminal)
            Dispatcher.UIThread.Post(() => commandInput.Focus(), DispatcherPriority.Background);
    }

    private void CommandClear()
    {
        Debug.ClearLogs();
        ReloadLogs();
    }

    private async void CommandRecompile()
    {
        Debug.Info("Recompiling project scripts...");
        try
        {
            ScriptCompileResult result = await ScriptCompilationPipeline.RefreshAndCompileAsync();
            int errors = result.Diagnostics.Count(d => d.Severity == ScriptDiagnosticSeverity.Error);
            int warnings = result.Diagnostics.Count(d => d.Severity == ScriptDiagnosticSeverity.Warning);
            string summary = $"{errors} error(s), {warnings} warning(s) in {result.Duration.TotalMilliseconds:F0} ms";
            if (result.Success) Debug.Info($"Recompile finished: {summary}");
            else Debug.Error($"Recompile failed: {summary}");
        }
        catch (Exception ex)
        {
            Debug.Error("Recompile failed", ex);
        }
    }

    private void CommandFilter(string[] args)
    {
        if (args.Length == 0)
        {
            Debug.Warning("Usage: filter <all|info|debug|warning|error>");
            return;
        }
        int index = args[0].ToLowerInvariant() switch
        {
            "all" => 0,
            "info" => 1,
            "debug" => 2,
            "warning" or "warn" => 3,
            "error" => 4,
            _ => -1,
        };
        if (index < 0)
        {
            Debug.Warning($"Unknown filter level: '{args[0]}'");
            return;
        }
        filterLogTypeBox.SelectedIndex = index;
    }

    private void CommandSearch(string[] args) =>
        searchBox.Text = args.Length == 0 ? string.Empty : string.Join(' ', args);

    private static void CommandCount()
    {
        int logCount = Debug.Logs.Count;
        int diagCount = ScriptCompilationPipeline.LastResult?.Diagnostics.Count(d => d.Severity != ScriptDiagnosticSeverity.Info) ?? 0;
        Debug.Info($"Logs: {logCount} | Diagnostics: {diagCount}");
    }

    private static void CommandDiagnostics()
    {
        ScriptCompileResult? last = ScriptCompilationPipeline.LastResult;
        if (last == null)
        {
            Debug.Info("No compile has run yet.");
            return;
        }

        int errors = last.Diagnostics.Count(d => d.Severity == ScriptDiagnosticSeverity.Error);
        int warnings = last.Diagnostics.Count(d => d.Severity == ScriptDiagnosticSeverity.Warning);

        if (errors == 0 && warnings == 0)
        {
            Debug.Info($"Last build: clean ({last.Duration.TotalMilliseconds:F0}ms)");
            return;
        }

        Debug.Info($"Last build: {errors} error(s), {warnings} warning(s)");
        foreach (ScriptDiagnostic diag in last.Diagnostics)
        {
            if (diag.Severity == ScriptDiagnosticSeverity.Info) continue;
            string location = string.IsNullOrEmpty(diag.FilePath)
                ? string.Empty
                : $"{Path.GetFileName(diag.FilePath)}({diag.Line},{diag.Column}): ";
            string level = diag.Severity.ToString().ToLowerInvariant();
            Debug.Info($"  {location}{level}: {diag.Message}");
        }
    }

    private void CommandView(string[] args)
    {
        if (args.Length == 0)
        {
            Debug.Info($"Current view: {(currentView == ConsoleView.Terminal ? "terminal" : "verbose")}");
            return;
        }
        ConsoleView target = args[0].ToLowerInvariant() switch
        {
            "verbose" => ConsoleView.Verbose,
            "terminal" => ConsoleView.Terminal,
            _ => (ConsoleView)(-1),
        };
        if ((int)target == -1)
        {
            Debug.Warning($"Unknown view: '{args[0]}'");
            return;
        }
        if (target != currentView) ToggleView();
    }

    private void CommandCollapse(string[] args)
    {
        if (args.Length == 0)
        {
            Debug.Warning("Usage: collapse <on|off>");
            return;
        }
        collapseCheckbox.IsChecked = args[0].Equals("on", StringComparison.InvariantCultureIgnoreCase);
    }

    private void CommandAutoscroll(string[] args)
    {
        if (args.Length == 0)
        {
            Debug.Warning("Usage: autoscroll <on|off>");
            return;
        }
        autoscrollCheckbox.IsChecked = args[0].Equals("on", StringComparison.InvariantCultureIgnoreCase);
    }

    private static void CommandLog(string[] args)
    {
        if (args.Length == 0)
        {
            Debug.Warning("Usage: log <open|dir>");
            return;
        }
        switch (args[0].ToLowerInvariant())
        {
            case "open": Debug.OpenLogFile(); break;
            case "dir": Debug.OpenLogDirectory(); break;
            default: Debug.Warning($"Unknown log subcommand: '{args[0]}'"); break;
        }
    }

    private static void CommandLogOpen() => Debug.OpenLogFile();

    private static void CommandLogDir() => Debug.OpenLogDirectory();

    private void CommandExit()
    {
        if (DataContext is not EditorWindowViewModel tab ||
            App.MainWindow?.DataContext is not MainWindowViewModel main)
        {
            Debug.Warning("This console is not hosted in an editor tab.");
            return;
        }

        if (CliProcessRunner.Shared.IsRunning)
            Debug.Warning($"'{CliProcessRunner.Shared.CurrentCommand}' will keep running after the console closes; type 'cancel' first to stop it.");

        // Closing the tab disposes this view, so do it after the command finishes.
        Dispatcher.UIThread.Post(() => main.Layout.CloseTab(tab));
    }

    private void CommandCancel(string[] args)
    {
        if (!CliProcessRunner.Shared.IsRunning)
        {
            Debug.Info("No Division CLI command is running.");
            return;
        }

        if (CliProcessRunner.Shared.Cancel()) Debug.Warning("Stopping the running command...");
        else Debug.Warning("The running command could not be stopped.");
    }

    private void CommandCd(string[] args)
    {
        if (args.Length == 0)
        {
            Debug.Info($"Working directory: {WorkingDirectory}");
            return;
        }

        string target = string.Join(' ', args);
        string resolved;
        try
        {
            resolved = Path.GetFullPath(Path.IsPathRooted(target)
                ? target
                : Path.Combine(WorkingDirectory, target));
        }
        catch (Exception ex)
        {
            Debug.Warning($"Invalid path: {ex.Message}");
            return;
        }

        if (!Directory.Exists(resolved))
        {
            Debug.Warning($"Directory not found: {resolved}");
            return;
        }

        workingDirectoryOverride = resolved;
        Debug.Info($"Working directory: {resolved}");
    }

    private static void CommandPwd() => Debug.Info(WorkingDirectory);

    private void CommandPlay(string[] args)
    {
        if (args.Length == 0)
        {
            string state = !EngineCore.IsInPlayMode
                ? "stopped"
                : EngineCore.IsPaused ? "paused" : "playing";
            Debug.Info($"Play mode: {state}");
            return;
        }

        switch (args[0].ToLowerInvariant())
        {
            case "start":
                if (EngineCore.IsInPlayMode) Debug.Warning("Already in play mode.");
                else EngineCore.EnterPlayMode();
                break;
            case "stop":
                if (!EngineCore.IsInPlayMode) Debug.Warning("Not in play mode.");
                else EngineCore.ExitPlayMode();
                break;
            case "pause":
                if (!EngineCore.IsInPlayMode) Debug.Warning("Not in play mode.");
                else EngineCore.Pause();
                break;
            case "resume":
                if (!EngineCore.IsInPlayMode) Debug.Warning("Not in play mode.");
                else EngineCore.Resume();
                break;
            case "step":
                if (!EngineCore.IsInPlayMode) Debug.Warning("Not in play mode.");
                else if (!EngineCore.IsPaused) Debug.Warning("Pause play mode before stepping a frame.");
                else if (!EngineCore.RunFrame(step: true)) Debug.Warning("The frame could not be run.");
                break;
            default:
                Debug.Warning("Usage: play [start|pause|resume|stop|step]");
                break;
        }
    }

    private void CommandSave()
    {
        if (!ProjectManager.IsCurrentLoaded)
        {
            Debug.Warning("No project is open.");
            return;
        }

        if (ProjectManager.SaveCurrentProject())
            Debug.Info($"Saved project '{ProjectManager.CurrentProjectName}'.");
        else
            Debug.Error("The project could not be saved.");
    }

    private void CommandReloadShaders()
    {
        if (ShaderReload.IsRunning)
        {
            Debug.Info("Shader reload is already in progress.");
            return;
        }

        ShaderReload.Run();
    }

    private static void CommandWorld()
    {
        World? world = WorldManager.CurrentWorld;
        if (world is null)
        {
            Debug.Warning("No current world.");
            return;
        }

        uint[] entities = world.GetEntityIds();
        int componentTypes = world.GetComponentTypeCounts().Count;
        string project = ProjectManager.IsCurrentLoaded
            ? $"{ProjectManager.CurrentProjectName} ({ProjectManager.CurrentProjectPath})"
            : "(none)";
        string engine = EngineCore.IsInPlayMode
            ? EngineCore.IsPaused ? "play mode, paused" : "play mode, running"
            : EngineCore.IsRunning ? "running, not in play mode" : "stopped";

        Debug.Info($"World: {world.Name} | entities: {entities.Length} | systems: {world.systems.Count} | component types: {componentTypes}");
        Debug.Info($"Project: {project}");
        Debug.Info($"Engine: {engine}");

        if (world.SystemLoadErrors.Count > 0)
        {
            Debug.Warning($"System load errors: {world.SystemLoadErrors.Count}");
            foreach (string error in world.SystemLoadErrors)
                Debug.Warning($"  {error}");
        }
    }

    private static void CommandEntities(string[] args)
    {
        World? world = WorldManager.CurrentWorld;
        if (world is null)
        {
            Debug.Warning("No current world.");
            return;
        }

        string filter = string.Join(' ', args);
        uint[] entities = world.GetEntityIds();
        Array.Sort(entities);

        const int limit = 200;
        int matched = 0;
        int shown = 0;
        foreach (uint id in entities)
        {
            DivisionEngine.Components.Name? name = world.GetComponent<DivisionEngine.Components.Name>(id);
            string label = name?.name ?? string.Empty;
            bool matches = filter.Length == 0 ||
                           id.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                           label.Contains(filter, StringComparison.OrdinalIgnoreCase);
            if (!matches) continue;

            matched++;
            if (shown >= limit) continue;

            List<IComponent> components = world.GetAllComponents(id);
            string componentList = string.Join(", ", components.Select(component => component.GetType().Name));
            Debug.Info($"#{id} {(string.IsNullOrEmpty(label) ? "(unnamed)" : label)} [{componentList}]");
            shown++;
        }

        string noun = matched == 1 ? "entity" : "entities";
        Debug.Info(matched == 0
            ? $"No {noun} matched{(filter.Length == 0 ? "." : $" '{filter}'.")}"
            : $"{matched} {noun} matched" + (matched > shown ? $"; showing the first {shown}." : "."));
    }

    private async void CommandLayout(string[] args)
    {
        if (args.Length == 0)
        {
            Debug.Info("Available layouts:");
            foreach (EditorLayoutPreset available in EditorLayoutPresets.All)
                Debug.Info($"  {available.Id,-14} {available.Name} — {available.Description}");
            Debug.Info("Usage: layout <name>");
            return;
        }

        string name = string.Join(' ', args);
        EditorLayoutPreset? preset = EditorLayoutPresets.Find(name);
        preset ??= EditorLayoutPresets.All.FirstOrDefault(candidate =>
            candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        if (preset is null)
        {
            Debug.Warning($"Unknown layout: '{name}'. Run 'layout' to list the built-in layouts.");
            return;
        }

        if (App.MainWindow?.DataContext is not MainWindowViewModel main)
        {
            Debug.Warning("The main editor window is unavailable.");
            return;
        }

        Debug.Info($"Applying layout '{preset.Name}'...");
        try
        {
            await main.ApplyEditorLayoutAsync(preset.Create());
            Debug.Info($"Applied layout '{preset.Name}'.");
        }
        catch (Exception ex)
        {
            Debug.Error($"Applying layout '{preset.Name}' failed", ex);
        }
    }

    private static string DefaultWorkingDirectory =>
        ProjectManager.IsCurrentLoaded && !string.IsNullOrEmpty(ProjectManager.CurrentProjectPath)
            ? ProjectManager.CurrentProjectPath!
            : Environment.CurrentDirectory;

    private static string WorkingDirectory => workingDirectoryOverride ?? DefaultWorkingDirectory;

    #endregion

    #region compilationDiagnostics

    private void OnCompilationCompleted(ScriptCompileResult result) => Dispatcher.UIThread.Post(ReloadLogs);

    #endregion
    #region contextMenu

    private void AttachBackgroundContextMenu()
    {
        ContextMenu menu = EditorMenus.Create();
        menu.Items.Add(EditorMenus.Item("Clear All", MaterialIconKind.Delete,
            () => ClearButton_Click(null, null!), Brushes.OrangeRed));
        menu.Items.Add(new Separator());
        menu.Items.Add(EditorMenus.Item("Copy All", MaterialIconKind.ContentCopy, CopyAllLogs));
        menu.Items.Add(EditorMenus.Item("Open Log File", MaterialIconKind.FileDocument, Debug.OpenLogFile));
        menu.Items.Add(EditorMenus.Item("Open Log Directory", MaterialIconKind.FolderOpen, Debug.OpenLogDirectory));
        menu.Items.Add(new Separator());
        menu.Items.Add(EditorMenus.Item("Toggle Terminal View", MaterialIconKind.Terminal, ToggleView));
        scrollViewer.ContextMenu = menu;
    }

    /// <summary>
    /// Copies text to the system clipboard. Ignores the request when the window has no
    /// clipboard (for example while closing).
    /// </summary>
    /// <param name="text">Text to copy.</param>
    private async void CopyText(string text)
    {
        IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        DataTransfer data = new();
        data.Add(DataTransferItem.CreateText(text));
        await clipboard.SetDataAsync(data);
    }

    private async void CopyAllLogs()
    {
        try
        {
            IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard == null) return;

            // Logs first, then diagnostics, matching visual order
            List<string> lines = [.. Debug.Logs.Select(l => l.ToFileString())];

            ScriptCompileResult? last = ScriptCompilationPipeline.LastResult;
            if (last != null)
            {
                foreach (ScriptDiagnostic diag in last.Diagnostics)
                {
                    if (diag.Severity == ScriptDiagnosticSeverity.Info) continue;
                    string location = string.IsNullOrEmpty(diag.FilePath)
                        ? string.Empty
                        : $"{diag.FilePath}({diag.Line},{diag.Column}): ";
                    lines.Add($"[{diag.Severity}] {location}{diag.Message}");
                }
            }

            string all = string.Join(Environment.NewLine, lines);
            DataTransfer data = new DataTransfer();
            data.Add(DataTransferItem.CreateText(all));
            await clipboard.SetDataAsync(data);
            Debug.Info($"Copied {lines.Count} entries to clipboard");
        }
        catch (Exception ex)
        {
            Debug.Error($"Failed to copy logs: {ex.Message}");
        }
    }

    #endregion
    #region rendering

    private static string GetCollapseKey(LogEntry log) =>
        $"{log.CallerInfo}|{log.Message}|{log.Level}";

    /// <summary>
    /// Rebuilds the entire log list: regular Debug logs followed by the
    /// current pipeline diagnostics. Called on every event that could change
    /// the view - window load, compile completion, filter change, clear.
    /// </summary>
    private void ReloadLogs()
    {
        logList.Children.Clear();
        groupedLogs.Clear();

        if (collapseEnabled)
        {
            foreach (LogEntry log in Debug.Logs)
            {
                string key = GetCollapseKey(log);
                if (!groupedLogs.TryGetValue(key, out GroupedLogEntry? group))
                    groupedLogs[key] = new GroupedLogEntry { FirstLog = log, Count = 1 };
                else
                    group.Count++;
            }

            foreach (GroupedLogEntry group in groupedLogs.Values)
            {
                if (!ShouldShowLog(group.FirstLog)) continue;
                Border control = CreateLogControl(group.FirstLog, group.Count);
                group.Control = control;
                logList.Children.Add(control);
            }
        }
        else
        {
            lock (threadLock)
            {
                foreach (LogEntry log in Debug.Logs.ToArray())
                    if (ShouldShowLog(log))
                        logList.Children.Add(CreateLogControl(log, 1));
            }
        }

        RenderDiagnostics();
        if (autoScroll) Dispatcher.UIThread.Post(scrollViewer.ScrollToEnd, DispatcherPriority.Background);
    }

    private void RenderDiagnostics()
    {
        ScriptCompileResult? last = ScriptCompilationPipeline.LastResult;
        if (last == null) return;

        foreach (ScriptDiagnostic diag in last.Diagnostics)
        {
            if (diag.Severity == ScriptDiagnosticSeverity.Info) continue;
            if (!ShouldShowDiagnostic(diag)) continue;

            logList.Children.Add(currentView == ConsoleView.Terminal
                ? CreateTerminalDiagnosticLine(diag)
                : CreateVerboseDiagnosticControl(diag));
        }
    }

    private bool ShouldShowLog(LogEntry log)
    {
        bool matchesLevel = filterLogTypeBox.SelectedIndex == 0 || log.Level == (LogLevel)(filterLogTypeBox.SelectedIndex - 1);
        if (!matchesLevel) return false;

        if (!string.IsNullOrWhiteSpace(searchFilter))
        {
            return log.Message.Contains(searchFilter, StringComparison.OrdinalIgnoreCase)
                || log.Timestamp.ToString().Contains(searchFilter, StringComparison.OrdinalIgnoreCase)
                || log.Level.ToString().Contains(searchFilter, StringComparison.OrdinalIgnoreCase)
                || log.CallerInfo.Contains(searchFilter, StringComparison.OrdinalIgnoreCase);
        }
        return true;
    }

    private bool ShouldShowDiagnostic(ScriptDiagnostic diag)
    {
        LogLevel level = diag.Severity switch
        {
            ScriptDiagnosticSeverity.Error => LogLevel.Error,
            ScriptDiagnosticSeverity.Warning => LogLevel.Warning,
            _ => LogLevel.Info,
        };

        bool matchesLevel = filterLogTypeBox.SelectedIndex == 0 || level == (LogLevel)(filterLogTypeBox.SelectedIndex - 1);
        if (!matchesLevel) return false;
        if (!string.IsNullOrWhiteSpace(searchFilter))
        {
            return diag.Message.Contains(searchFilter, StringComparison.OrdinalIgnoreCase)
                || (diag.FilePath?.Contains(searchFilter, StringComparison.OrdinalIgnoreCase) ?? false)
                || level.ToString().Contains(searchFilter, StringComparison.OrdinalIgnoreCase);
        }
        return true;
    }

    private void ClearButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        // Clears only Debug.Logs diagnostics come from the pipeline and are not affected
        int diagCount = ScriptCompilationPipeline.LastResult?.Diagnostics
            .Count(d => d.Severity != ScriptDiagnosticSeverity.Info) ?? 0;
        Debug.ClearLogs();
        ReloadLogs();
    }

    private void Debug_OnLogUpdate(LogEntry entry) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (collapseEnabled)
            {
                string key = GetCollapseKey(entry);
                if (groupedLogs.TryGetValue(key, out GroupedLogEntry? group))
                {
                    group.Count++;
                    if (group.Control != null && ShouldShowLog(entry)) UpdateLogCount(group.Control, group.Count);
                }
                else if (ShouldShowLog(entry))
                {
                    GroupedLogEntry newGroup = new() { FirstLog = entry, Count = 1 };
                    Border control = CreateLogControl(entry, 1);
                    newGroup.Control = control;
                    groupedLogs[key] = newGroup;
                    logList.Children.Add(control);
                    if (autoScroll) scrollViewer.ScrollToEnd();
                }
            }
            else if (ShouldShowLog(entry))
            {
                logList.Children.Add(CreateLogControl(entry, 1));
                if (autoScroll) scrollViewer.ScrollToEnd();
            }
        });

    private static void UpdateLogCount(Border control, int count)
    {
        if (control.Child is not StackPanel mainPanel) return;
        foreach (Control child in mainPanel.Children)
        {
            if (child is not Grid grid) continue;
            foreach (Control gridChild in grid.Children)
            {
                if (gridChild is Border badge && badge.Classes.Contains("count-badge"))
                {
                    if (badge.Child is TextBlock text) text.Text = count.ToString();
                    return;
                }
            }
            return;
        }
    }

    private void SearchBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        searchFilter = searchBox.Text?.Trim() ?? string.Empty;
        ReloadLogs();
    }

    private Border CreateLogControl(LogEntry log, int count) => currentView switch
    {
        ConsoleView.Terminal => CreateTerminalLine(log, count),
        _ => CreateVerboseLogControl(log, count),
    };

    private Border CreateTerminalLine(LogEntry log, int count)
    {
        IBrush lineColor = log.Level switch
        {
            LogLevel.Error => new SolidColorBrush(Color.FromRgb(240, 100, 100)),
            LogLevel.Warning => new SolidColorBrush(Color.FromRgb(230, 200, 90)),
            LogLevel.Info => new SolidColorBrush(Color.FromRgb(180, 200, 220)),
            _ => new SolidColorBrush(Color.FromRgb(150, 150, 150)),
        };

        string levelTag = log.Level switch
        {
            LogLevel.Error => "ERR",
            LogLevel.Warning => "WRN",
            LogLevel.Info => "INF",
            LogLevel.Debug => "DBG",
            _ => "LOG",
        };

        string countSuffix = count > 1 ? $" (×{count})" : "";

        Border wrapper = new()
        {
            Classes = { "console-terminal-line" },
            Tag = log,
            Child = new SelectableTextBlock
            {
                Text = $"[{log.Timestamp:HH:mm:ss}] [{levelTag}] {log.Message}{countSuffix}",
                Classes = { "console-terminal-text" },
                Foreground = lineColor,
            },
        };

        ContextMenu lineMenu = EditorMenus.Create();
        lineMenu.Items.Add(EditorMenus.Item("Copy Line", MaterialIconKind.ContentCopy,
            () => CopyText(log.ToFileString()), iconSize: 14));
        lineMenu.Items.Add(new Separator());
        lineMenu.Items.Add(EditorMenus.Item("Delete", MaterialIconKind.Delete,
            () => ClickDeleteButton(log), Brushes.OrangeRed, 14));

        wrapper.ContextMenu = lineMenu;
        return wrapper;
    }

    private Border CreateVerboseLogControl(LogEntry log, int count)
    {
        bool isMultiLine = log.Message.Contains('\n') || log.Message.Length > 100;
        bool hasCallerInfo = !string.IsNullOrEmpty(log.CallerInfo);
        bool isGrouped = count > 1;

        Border logBorder = new()
        {
            Classes = { "editor-row" },
            Tag = log,
        };

        StackPanel mainPanel = new() { Orientation = Orientation.Vertical, Spacing = 2 };

        Grid headerGrid = new()
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(new GridLength(1, GridUnitType.Star)),
                new ColumnDefinition(GridLength.Auto),
            },
        };

        Button? expandButton = null;
        if (isMultiLine)
        {
            expandButton = new Button
            {
                Classes = { "console-row-button" },
                Content = new MaterialIcon { Kind = MaterialIconKind.ChevronRight, Width = 12, Height = 12, Foreground = Brushes.Gray },
            };
            headerGrid.Children.Add(expandButton);
            Grid.SetColumn(expandButton, 0);
        }

        int columnOffset = isMultiLine ? 1 : 0;

        headerGrid.Children.Add(new TextBlock
        {
            Text = $"[{log.Timestamp.TimeOfDay:hh':'mm':'ss'.'fff}]",
            Classes = { "console-header-text" },
            Foreground = Brushes.Gray,
        });
        Grid.SetColumn(headerGrid.Children[^1], columnOffset);

        headerGrid.Children.Add(new TextBlock
        {
            Text = $"[{log.Level}]",
            Classes = { "console-header-text" },
            Foreground = GetLogColor(log.Level),
        });
        Grid.SetColumn(headerGrid.Children[^1], columnOffset + 1);

        if (isGrouped)
        {
            Border countBadge = new()
            {
                Classes = { "count-badge" },
                Child = new TextBlock { Text = count.ToString() },
            };
            headerGrid.Children.Add(countBadge);
            Grid.SetColumn(headerGrid.Children[^1], columnOffset + 2);
        }

        string displayMessage = log.Message;
        if (isMultiLine)
        {
            int firstNewline = log.Message.IndexOf('\n');
            if (firstNewline >= 0)
                displayMessage = string.Concat(log.Message.AsSpan(0, math.min(firstNewline, 100)), "...");
            else if (log.Message.Length > 100)
                displayMessage = string.Concat(log.Message.AsSpan(0, 100), "...");
        }

        headerGrid.Children.Add(new SelectableTextBlock
        {
            Text = displayMessage,
            Classes = { "console-log-message" },
        });
        Grid.SetColumn(headerGrid.Children[^1], columnOffset + 3);

        Button deleteButton = new()
        {
            Classes = { "console-delete-button" },
            Content = new MaterialIcon { Kind = MaterialIconKind.Delete, Width = 12, Height = 12, Foreground = EditorColor.FromRGB(200, 200, 200) },
        };
        deleteButton.Click += (_, _) => ClickDeleteButton(log);
        headerGrid.Children.Add(deleteButton);
        Grid.SetColumn(headerGrid.Children[^1], columnOffset + 4);

        mainPanel.Children.Add(headerGrid);

        if (hasCallerInfo)
        {
            mainPanel.Children.Add(new TextBlock
            {
                Text = $"└─ {log.CallerInfo}",
                Classes = { "console-log-caller" },
                Margin = new Thickness(isMultiLine ? 24 : 0, 0, 0, 2),
            });
        }

        if (isMultiLine)
        {
            Border expandedContent = new()
            {
                Classes = { "console-log-expanded" },
                IsVisible = false,
                Child = new SelectableTextBlock
                {
                    Text = log.Message,
                    Classes = { "console-log-expanded-text" },
                }
            };
            mainPanel.Children.Add(expandedContent);

            bool isExpanded = false;
            expandButton!.Click += (_, _) =>
            {
                isExpanded = !isExpanded;
                expandedContent.IsVisible = isExpanded;
                if (expandButton.Content is MaterialIcon icon)
                    icon.Kind = isExpanded ? MaterialIconKind.ChevronDown : MaterialIconKind.ChevronRight;
            };
        }

        logBorder.Child = mainPanel;
        return logBorder;
    }

    /// <summary>
    /// Compact terminal-style diagnostic line. No timestamp (diagnostics
    /// don't have one), file(line,col) prefix, colored left bar.
    /// </summary>
    private Border CreateTerminalDiagnosticLine(ScriptDiagnostic diag)
    {
        Color accent = diag.Severity switch
        {
            ScriptDiagnosticSeverity.Error => Color.FromRgb(240, 100, 100),
            ScriptDiagnosticSeverity.Warning => Color.FromRgb(230, 200, 90),
            _ => Color.FromRgb(150, 150, 150),
        };

        string levelTag = diag.Severity switch
        {
            ScriptDiagnosticSeverity.Error => "ERR",
            ScriptDiagnosticSeverity.Warning => "WRN",
            _ => "INF",
        };

        string location = string.IsNullOrEmpty(diag.FilePath)
            ? string.Empty
            : $"{Path.GetFileName(diag.FilePath)}({diag.Line},{diag.Column}): ";

        Border wrapper = new()
        {
            Classes = { "console-diagnostic-line" },
            Background = new SolidColorBrush(Color.FromArgb(24, accent.R, accent.G, accent.B)),
            BorderBrush = new SolidColorBrush(accent),
            Child = new SelectableTextBlock
            {
                Text = $"[{levelTag}] {location}{diag.Message}",
                Classes = { "console-terminal-text" },
                Foreground = new SolidColorBrush(accent),
            },
        };

        AttachDiagnosticContextMenu(wrapper, diag);
        return wrapper;
    }

    /// <summary>
    /// Card-style diagnostic entry. Distinct from regular log cards: colored
    /// left edge, prominent file/line header, message body, no delete button.
    /// </summary>
    private Border CreateVerboseDiagnosticControl(ScriptDiagnostic diag)
    {
        Color accent = diag.Severity switch
        {
            ScriptDiagnosticSeverity.Error => Color.FromRgb(220, 80, 80),
            ScriptDiagnosticSeverity.Warning => Color.FromRgb(220, 180, 60),
            _ => Color.FromRgb(150, 150, 150),
        };
        string levelLabel = diag.Severity switch
        {
            ScriptDiagnosticSeverity.Error => "error",
            ScriptDiagnosticSeverity.Warning => "warning",
            _ => "info",
        };
        Border card = new()
        {
            Classes = { "console-diagnostic-card" },
            BorderBrush = new SolidColorBrush(accent),
        };

        StackPanel content = new() { Orientation = Orientation.Vertical, Spacing = 3 };
        StackPanel header = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
        header.Children.Add(new TextBlock
        {
            Text = levelLabel,
            Classes = { "console-mono" },
            FontWeight = FontWeight.Bold,
            Foreground = new SolidColorBrush(accent),
            VerticalAlignment = VerticalAlignment.Center,
        });

        if (!string.IsNullOrEmpty(diag.FilePath))
        {
            header.Children.Add(new TextBlock
            {
                Text = $"{Path.GetFileName(diag.FilePath)}({diag.Line},{diag.Column})",
                Classes = { "console-mono" },
                Foreground = EditorColor.FromRGB(160, 160, 160),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        content.Children.Add(header);
        content.Children.Add(new SelectableTextBlock
        {
            Text = diag.Message,
            FontSize = 12,
            Foreground = Brushes.White,
            TextWrapping = TextWrapping.Wrap,
        });

        card.Child = content;
        AttachDiagnosticContextMenu(card, diag);
        return card;
    }

    private void AttachDiagnosticContextMenu(Control target, ScriptDiagnostic diag)
    {
        string location = string.IsNullOrEmpty(diag.FilePath)
            ? string.Empty
            : $"{diag.FilePath}({diag.Line},{diag.Column}): ";
        string text = $"{location}{diag.Severity.ToString().ToLowerInvariant()}: {diag.Message}";

        ContextMenu menu = EditorMenus.Create();
        menu.Items.Add(EditorMenus.Item("Copy", MaterialIconKind.ContentCopy, () => CopyText(text), iconSize: 14));

        // No delete item - diagnostics can't be removed manually. They
        // disappear only when the next compile resolves them.
        target.ContextMenu = menu;
    }

    #endregion
    #region deleteButton

    /// <summary>
    /// Called when a log delete button is clicked. Only regular log entries
    /// reach this method - diagnostics don't have delete buttons.
    /// </summary>
    private void ClickDeleteButton(LogEntry logEntry)
    {
        if (collapseEnabled)
        {
            string key = GetCollapseKey(logEntry);
            if (groupedLogs.TryGetValue(key, out GroupedLogEntry? group))
            {
                if (group.Control != null) logList.Children.Remove(group.Control);
                groupedLogs.Remove(key);
            }

            List<LogEntry> toRemove = [.. Debug.Logs.Where(l => GetCollapseKey(l) == key)];
            foreach (LogEntry log in toRemove) Debug.ClearLog(log);
        }
        else
        {
            Debug.ClearLog(logEntry);
            foreach (Control child in logList.Children.ToArray())
            {
                if (child is Border border && ReferenceEquals(border.Tag, logEntry))
                {
                    logList.Children.Remove(border);
                    break;
                }
            }
        }
    }

    #endregion
    #region helpers

    private static IBrush GetLogColor(LogLevel level) => level switch
    {
        LogLevel.Debug => Brushes.White,
        LogLevel.Info => Brushes.White,
        LogLevel.Warning => Brushes.Yellow,
        LogLevel.Error => Brushes.Red,
        _ => Brushes.Green,
    };

    private static ComboBox BuildFilterDropdown()
    {
        static StackPanel MakeItem(MaterialIconKind icon, string label, IBrush? iconColor = null)
        {
            StackPanel panel = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
            panel.Children.Add(new MaterialIcon { Kind = icon, Foreground = iconColor ?? Brushes.White });
            panel.Children.Add(new TextBlock { Text = label });
            return panel;
        }

        return new ComboBox
        {
            Classes = { "editor-toolbar-combo" },
            Items =
            {
                new ComboBoxItem { Content = MakeItem(MaterialIconKind.AllInclusive, "All") },
                new ComboBoxItem { Content = MakeItem(MaterialIconKind.Info, "Info") },
                new ComboBoxItem { Content = MakeItem(MaterialIconKind.DebugStepOver, "Debug") },
                new ComboBoxItem { Content = MakeItem(MaterialIconKind.Warning, "Warning", EditorColor.FromRGB(200, 200, 0)) },
                new ComboBoxItem { Content = MakeItem(MaterialIconKind.Error, "Error", EditorColor.FromRGB(200, 0, 0)) },
            },
            SelectedIndex = 0,
        };
    }

    #endregion
}
