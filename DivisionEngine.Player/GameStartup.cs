//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Animations;
using DivisionEngine.Input;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Scripting;
using DivisionEngine.Rendering;
using DivisionEngine.Settings;
using Silk.NET.Input;
using Silk.NET.Maths;

namespace DivisionEngine.Player;

/// <summary>
/// Represents the main entry point for the game application.
/// </summary>
public class GameStartup
{
    public static RenderPipeline? Renderer { get; private set; }
    public static InputSystem? UserInput { get; private set; }

    public const int DefaultEngineFrameTimeMS = 16; // Around 60 fps
    public const double DefaultRequestedFPS = 60;

    private static Task? engineCoreTask;
    private static CancellationTokenSource? engineCancellationTokenSource;

    /// <summary>
    /// The main entry point for the game.
    /// </summary>
    /// <param name="args">Command line arguments.</param>
    [STAThread]
    public static void Main(string[] args)
    {
        // Install the real script compiler before anything loads the project. Core already
        // carries Roslyn; without this the pipeline falls back to its null compiler, which
        // loads no player assembly, drops every script component during world load and never
        // runs project script systems - so a Player build is not the game the editor plays.
        ScriptCompilationPipeline.SetCompiler(new RoslynScriptCompiler());

        UserInput = new InputSystem();
        AppSystems.EnsureInitialized();

        string projectPath = ParseCommandLineArgs(args); // Parse command line args
        LoadProjectOrDefaultWorld(projectPath);

        // Run engine loop
        engineCancellationTokenSource = new CancellationTokenSource();
        engineCoreTask = Task.Run(() => RunEngineLoop(engineCancellationTokenSource.Token));

        // Run render pipeline
        Renderer = new RenderPipeline();
        Renderer.InputContextCreated += SetupInputHandlers; // Subscribe input handling at correct time!
        // Stop the simulation task before world teardown so audio/voice disposal and
        // other system cleanup cannot race an in-flight RunFrame on another thread.
        Renderer.Close += StopEngineLoopBeforeShutdown;
        Renderer.Close += ClearProjectAnimation; // Stop driving the active sequence before play ends
        Renderer.Close += EngineCore.Stop; // Stop engine loop
        Renderer.Close += () => WorldManager.CurrentWorld?.CallAppExit(); // Invoke application exit callback

        Renderer.BindCurrentWorld(); // Bind loaded project
        Renderer.Run(DefaultRequestedFPS, false);

        // Cancel and stop engine loop
        engineCancellationTokenSource.Cancel();
        engineCoreTask?.Wait(1000);
        engineCancellationTokenSource.Dispose();
        ClearProjectAnimation();
        AppSystems.Shutdown();
    }

    private static void StopEngineLoopBeforeShutdown()
    {
        engineCancellationTokenSource?.Cancel();
        try
        {
            engineCoreTask?.Wait(1000);
        }
        catch (AggregateException)
        {
            // The renderer is already closing. The main path reports the engine task's
            // failure if it is still observable; do not let it abort world teardown.
        }
    }

    /// <summary>
    /// Parses command line arguments to extract project path.
    /// </summary>
    /// <param name="args">Command line arguments</param>
    /// <returns>Project path if found, empty string otherwise</returns>
    private static string ParseCommandLineArgs(string[] args)
    {
        // Supported project loading formats:
        // --project "C:\MyGame"
        // -p "C:\MyGame"  
        // "C:\MyGame" (just the path as first argument)

        for (int i = 0; i < args.Length; i++)
        {
            Debug.Info($"CMD line arg {i}: \"{args[i]}\"");
            string arg = args[i].ToLower();
            if ((arg == "--project" || arg == "-p") && i + 1 < args.Length)
                return args[i + 1];
            else if (i == 0 && Directory.Exists(args[i])) // First argument is a directory path
                return args[i];
            else if (i == 0 && File.Exists(args[i]) && args[i].EndsWith(".divp")) // First argument is a .divp file, get its directory
                return Path.GetDirectoryName(args[i])!;
        }
        return string.Empty;
    }

    /// <summary>
    /// Runs the main engine core loop.
    /// </summary>
    /// <param name="cancellationToken">Engine loop thread cancellation token</param>
    private static void RunEngineLoop(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                EngineCore.RunFrame();

                // EngineCore advances the simulation from its own wall clock, so this loop
                // only needs to wake at a steady cadence. MaxFPS = 0 means "no explicit
                // limit": fall back to the renderer's target FPS instead of dividing by zero
                // (1f / 0 produced a non-positive sleep that silently fell through to 8 ms).
                // Never sleep 0 ms: that would spin a core at 100% while yielding no
                // simulation time.
                int maxFps = EngineSettings.Instance.MaxFPS;
                double targetFps = maxFps > 0 ? maxFps : DefaultRequestedFPS;
                int engineSleep = Math.Max(1,
                    MathUtilities.Math.RoundToInt((float)(1000.0 / Math.Max(1.0, targetFps))));
                Thread.Sleep(engineSleep);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Binds the project's saved active animation sequence so play mode advances it exactly
    /// as the editor does. Falls back to the first sequence whose target world is loaded, then
    /// to the first sequence, and clears playback when no sequence exists.
    /// </summary>
    private static void StartProjectAnimation()
    {
        DivisionProject? project = ProjectManager.CurrentProjectData;
        if (project == null || project.Sequences.Count == 0)
        {
            AnimationPlaybackSystem.SetActive(null, null);
            return;
        }

        AnimationSequence? sequence = project.Sequences.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, project.ActiveSequenceId, StringComparison.Ordinal));
        sequence ??= project.Sequences.FirstOrDefault(candidate =>
            ResolveSequenceWorld(candidate, fallbackToCurrentWorld: false) != null);
        sequence ??= project.Sequences[0];

        World? world = ResolveSequenceWorld(sequence, fallbackToCurrentWorld: true);
        AnimationPlaybackSystem.SetActive(sequence, world);
        Debug.Info($"Player: active animation sequence '{sequence.Name}' bound to world " +
                   $"'{world?.Name ?? "<none>"}'");
    }

    /// <summary>
    /// Resolves the world a sequence targets. Mirrors <see cref="AnimationBinder.ResolveWorld"/>:
    /// a sequence saved against a world file follows that loaded world, while an unbound
    /// sequence follows the current world. With <paramref name="fallbackToCurrentWorld"/> off
    /// this only reports a match for a path-bound sequence whose world is actually loaded.
    /// </summary>
    private static World? ResolveSequenceWorld(AnimationSequence sequence, bool fallbackToCurrentWorld)
    {
        if (!string.IsNullOrWhiteSpace(sequence.WorldRelativePath))
        {
            World? bound = WorldManager.FindLoadedWorld(null, sequence.WorldRelativePath!);
            if (bound != null) return bound;
            if (!fallbackToCurrentWorld) return null;
        }
        return WorldManager.CurrentWorld;
    }

    /// <summary>Releases the active animation binding when the Player shuts down.</summary>
    private static void ClearProjectAnimation() => AnimationPlaybackSystem.SetActive(null, null);

    /// <summary>
    /// Loads the project path provided or a default world if the path is empty into the current world.
    /// </summary>
    /// <param name="projectPath">Path to project</param>
    private static void LoadProjectOrDefaultWorld(string projectPath)
    {
        if (string.IsNullOrEmpty(projectPath)) WorldManager.CreateDefaultWorld(true);
        else
        {
            bool loadedProject = ProjectManager.LoadProject(projectPath);
            if (!loadedProject) WorldManager.CreateDefaultWorld(true);
        }
        WorldManager.CurrentWorld?.CallAppStart(); // Invoke application start callback

        // Enter play mode (for consistent state management even though this isnt the editor)
        EngineCore.EnterPlayMode();

        // Play mode is running by now, so the project's saved active sequence can be bound to
        // its world; AnimationPlaybackSystem advances it after every world update.
        StartProjectAnimation();
    }

    /// <summary>
    /// Setup input handling for borderless Silk.NET threaded render GLFW window.
    /// </summary>
    private static void SetupInputHandlers(IInputContext input)
    {
        Debug.Info("Setup Input Handlers: Configuring input...");
        foreach (IKeyboard keyboard in input.Keyboards)
        {
            keyboard.KeyDown += (kb, key, code) => UserInput?.SetKeyDown(PlayerInput.SilkNetToKeyCode(key));
            keyboard.KeyUp += (kb, key, code) => UserInput?.SetKeyUp(PlayerInput.SilkNetToKeyCode(key));
        }

        foreach (IMouse mouse in input.Mice)
        {
            mouse.MouseDown += (m, code) => UserInput?.SetMouseKeyDown(PlayerInput.SilkNetToMouseCode(code));
            mouse.MouseUp += (m, code) => UserInput?.SetMouseKeyUp(PlayerInput.SilkNetToMouseCode(code));

            mouse.MouseMove += (m, pos) =>
            {
                float2 posConverted = new float2(pos.X, pos.Y);
                UserInput?.SetMousePosition(posConverted);

                if (Renderer == null || Renderer.RendererWindow == null) return;
                Vector2D<int> screenSizeInt = Renderer.RendererWindow.Size;
                float2 screenSize = new float2(screenSizeInt.X, screenSizeInt.Y);
                UserInput?.SetRelativeMousePosition(posConverted, screenSize);
            };

            mouse.Scroll += (m, wheel) =>
            {
                float2 posConverted = new float2(wheel.X, wheel.Y);
                UserInput?.SetMouseWheel(posConverted);
            };
        }
        Debug.Info("Setup Input Handlers: Input configured successfully");
    }
}
