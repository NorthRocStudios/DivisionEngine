//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using DivisionEngine.Editor.Settings;
using DivisionEngine.Editor.Systems;
using DivisionEngine.Editor.ViewModels;
using DivisionEngine.Input;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Scripting;
using DivisionEngine.Rendering;
using DivisionEngine.Settings;
using System;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Divsion Engine editor application backend.
    /// </summary>
    public partial class App : Application
    {
        /// <summary>
        /// Reference to the Division SDF render pipeline.
        /// </summary>
        public static RenderPipeline? Renderer { get; private set; }

        /// <summary>
        /// Current input system for the Division editor.
        /// </summary>
        public static InputSystem? UserInput { get; private set; }

        /// <summary>
        /// Current input system for the Division editor.
        /// </summary>
        public static Window? MainWindow { get; private set; }

        /// <summary>
        /// Whether the application is focused or not.
        /// </summary>
        public static event Action<bool>? AppFocused;

        /// <summary>
        /// Constant FPS ms Division maintains in the editor.
        /// </summary>
        public const long EngineCoreFrameTime = 16; // Around 60 fps

        /// <summary>
        /// Constant FPS rate Division maintains in the editor.
        /// </summary>
        public const double RequestedFPS = 60;

        /// <summary>
        /// Initializes the Avalonia UI base app.
        /// </summary>
        public override void Initialize() => AvaloniaXamlLoader.Load(this);

        /// <summary>
        /// Forwards a DivisionCompute shader-compilation message into the engine log.
        /// </summary>
        /// <remarks>
        /// Compilation can run on the render thread or the background preload task, so
        /// the message is marshalled onto the UI thread before it reaches the console.
        /// Takes the severity by name so the bridge does not depend on which namespace
        /// DivisionCompute's <c>ShaderLogLevel</c> lives in (the sibling checkout and the
        /// NuGet package differ).
        /// </remarks>
        private static void ForwardShaderCompileLog(string severity, string message)
        {
            void Write()
            {
                // Attribute the entry to the compiler rather than to this forwarder.
                LogLevel logLevel = severity switch
                {
                    "Error" => LogLevel.Error,
                    "Warning" => LogLevel.Warning,
                    _ => LogLevel.Info,
                };
                Debug.Log(message, logLevel, "DivisionShaderCompiler.cs", "CompileHLSL", 0);
            }

            if (Dispatcher.UIThread.CheckAccess()) Write();
            else Dispatcher.UIThread.Post(Write);
        }

        private static bool shaderSettingsApplied;
        private static DxcOptimizationLevel appliedOptimizationLevel;
        private static DivisionShaderModel appliedShaderModel;
        private static bool appliedShaderCacheEnabled;

        /// <summary>
        /// Applies the editor's shader compilation preferences to DivisionCompute and the
        /// renderer. Called at startup and whenever a setting is toggled in the settings
        /// window.
        /// </summary>
        public static void ApplyShaderCacheSetting()
        {
            EditorSettings settings = EditorSettings.Instance;
            DivisionShaderCompiler.CacheDirectory = settings.ShaderCacheEnabled
                ? DivisionShaderCompiler.DefaultCacheDirectory
                : null;

            EngineSettings engine = EngineSettings.Instance;
            DxcOptimizationLevel optimization = engine.ShaderOptimizationLevel;
            DivisionShaderModel shaderModel = engine.ShaderModel;
            if (!shaderSettingsApplied)
            {
                shaderSettingsApplied = true;
                appliedOptimizationLevel = optimization;
                appliedShaderModel = shaderModel;
                appliedShaderCacheEnabled = settings.ShaderCacheEnabled;
                return;
            }

            bool optimizationChanged = appliedOptimizationLevel != optimization;
            bool shaderModelChanged = appliedShaderModel != shaderModel;
            bool shaderCacheChanged = appliedShaderCacheEnabled != settings.ShaderCacheEnabled;
            appliedOptimizationLevel = optimization;
            appliedShaderModel = shaderModel;
            appliedShaderCacheEnabled = settings.ShaderCacheEnabled;

            if (shaderModelChanged)
            {
                Renderer?.RequestContextRebuild();
                Debug.Info($"Renderer: shader model changed to {RenderPipeline.FormatShaderModel(shaderModel)} - " +
                           "rebuilding the graphics device");
            }

            if (optimizationChanged)
            {
                Renderer?.ReloadShaders();
                Debug.Info($"Renderer: shader optimization changed to {optimization} - recompiling shaders");
            }

            if (shaderCacheChanged)
            {
                Debug.Info($"Renderer: shader cache {(settings.ShaderCacheEnabled ? "enabled" : "disabled")} - " +
                           "restarting the background preload");
            }

            if (optimizationChanged || shaderModelChanged || shaderCacheChanged)
            {
                // Drop task rows belonging to compiles started with the old settings; the
                // preload generation bump cancels the old worker and starts a new one for the
                // new model/level/cache state (see ShaderPreloadSystem.Restart).
                ShaderCompileTaskSystem.Reset();
                ShaderPreloadSystem.Restart();
            }
        }

        public static void StartRenderer()
        {
            if (Renderer != null) return;

            Renderer = new RenderPipeline();
            Renderer.BindCurrentWorld();
            Renderer.RunEmbedded(RequestedFPS); // no window, no Silk.NET input context needed

            EnvironmentWindow.SyncToolValuesToRenderer();
        }

        /// <summary>
        /// Runs when Avalonia finishes initialization.
        /// </summary>
        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                // Floating dock windows must not keep the process alive after the main
                // editor window is closed.
                desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;

                // Install the Roslyn compiler so projects compile scripts as they load.
                // Core already references Roslyn and the Player installs the same compiler in
                // its startup path; doing it here wires the editor's script pipeline.
                ScriptCompilationPipeline.SetCompiler(new RoslynScriptCompiler());

                // DivisionCompute shader compilation messages go to the editor console
                // next to the rest of the engine's logs.
                DivisionShaderCompiler.Log += (level, message) => ForwardShaderCompileLog(level.ToString(), message);

                // Settings are automatically loaded when Instance is first accessed
                EditorSettings settings = EditorSettings.Instance;
                ApplyShaderCacheSetting();

                desktop.MainWindow = new MainWindow();
                MainWindowViewModel vm = new MainWindowViewModel(desktop.MainWindow);
                desktop.MainWindow.DataContext = vm;
                MainWindow = desktop.MainWindow;

                // Editor services live once for the application, not once per world.
                AppSystems.EnsureInitialized();

                // Startup editor: always begin with a world, project or not.
                WorldManager.EnsureDefaultWorld();
                StartEditorEngineLoop();
                UserInput = new InputSystem();
                // Editor starts with no 3D viewport focus; keyboard/mouse camera input
                // turns on when the render view is clicked.
                InputSystem.WorldViewportFocused = false;
                StartRenderer(); // Start the SDFRenderer in a separate thread
                SetupAvaloniaInput(desktop);

                // Bind editor callbacks
                desktop.Exit += (s, e) =>
                {
                    Debug.Info($"Editor application exit with code: {e.ApplicationExitCode}");

                    // A long-running console CLI child must not outlive the editor.
                    CliProcessRunner.ShutdownShared();

                    // Project close runs AppExit for the world set exactly once; a
                    // project-less editor still has the startup world to exit.
                    if (!ProjectManager.IsCurrentLoaded)
                        WorldManager.CurrentWorld?.CallAppExit();
                    SettingsManager.SaveSettings(settings); // Save editor settings on editor close
                    // The editor uses the embedded renderer. Stop its loop so the device
                    // teardown (resources, shaders, static GPU caches, then the D3D12
                    // context) runs while the process is still alive; RendererWindow is
                    // null in this mode, so Close() alone would not tear it down.
                    Renderer?.StopEmbedded();
                    // The DSDF preview owns a second D3D12 device; release it on exit too.
                    DsdfComputePreview.Shutdown();
                    Renderer?.RendererWindow?.Close();

                    // Close project if open on exit
                    if (ProjectManager.IsCurrentLoaded) ProjectManager.CloseProject();
                    AppSystems.Shutdown();
                };
                desktop.MainWindow.Activated += (_, _) => AppFocused?.Invoke(true);
                desktop.MainWindow.Deactivated += (_, _) => AppFocused?.Invoke(false);
                vm.RequestClose += () => desktop.Shutdown(); // Bind close request

                if (!string.IsNullOrEmpty(EditorProgram.StartupProjectPath))
                {
                    string projectPath = EditorProgram.StartupProjectPath;
                    Debug.Info($"Opening startup project '{projectPath}'");
                    // Queue the load instead of waiting for Window.Opened: the lifetime can
                    // show the main window before OnFrameworkInitializationCompleted runs, in
                    // which case Opened has already fired and a late subscription never runs.
                    // Background priority runs once the window is up and the dispatcher is
                    // pumping, without blocking the first frame.
                    Dispatcher.UIThread.Post(async () =>
                    {
                        try { await vm.LoadProjectFromPathAsync(projectPath); }
                        catch (Exception ex) { Debug.Error($"Startup project failed: {projectPath}", ex); }
                    }, DispatcherPriority.Loaded);
                }
            }

            base.OnFrameworkInitializationCompleted();
        }

        /// <summary>
        /// Pumps the editor's ECS/engine loop from the UI dispatcher.
        /// </summary>
        private void StartEditorEngineLoop()
        {
            // EngineCore.RunFrame advances simulation from its own wall clock and fixed-step
            // accumulator; this timer only decides how often the editor pumps frames.
            DispatcherTimer engineTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(EngineCoreFrameTime / 2)
            };
            engineTimer.Tick += EngineTimer_Tick;
            engineTimer.Start();
        }

        /// <summary>
        /// Runs each frame of the core engine in the editor.
        /// </summary>
        /// <param name="sender">Sender obj</param>
        /// <param name="e">Event args</param>
        private void EngineTimer_Tick(object? sender, EventArgs e)
        {
            WorldManager.CurrentWorld?.CallEditorUpdate(); // Only called here
            AppSystems.CallEditorUpdate();
            if (EngineCore.IsRunning && !EngineCore.IsPaused) EngineCore.RunFrame();
        }

        /// <summary>
        /// Installs the window-level keyboard handlers that feed input state and route editor
        /// shortcuts for the main window, floating dock windows and dialogs.
        /// </summary>
        /// <param name="desktop">The desktop application lifetime for Avalonia UI.</param>
        private static void SetupAvaloniaInput(IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Class handlers on Window cover every top-level editor window, not just the main
            // window; EditorControlsSystem decides which shortcuts the focused control owns.
            EditorControlsSystem.Install();
        }
    }
}
