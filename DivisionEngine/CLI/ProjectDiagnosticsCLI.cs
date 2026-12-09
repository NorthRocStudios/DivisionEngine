//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Projects;
using DivisionEngine.Projects.Scripting;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace DivisionEngine.Editor;

/// <summary>
/// Headless project tooling for the terminal's editor-only commands: compile a
/// Division project's scripts (<c>recompile</c> / <c>diagnostics</c>) and report the
/// log and diagnostic counts (<c>count</c>), plus <c>log open|dir</c>.
/// </summary>
internal static class ProjectDiagnosticsCLI
{
    private sealed class CompileOutcome
    {
        public required string ProjectPath { get; init; }
        public ScriptCompileResult? Result { get; init; }
        public int ScriptCount { get; init; }
        public string? Failure { get; init; }
    }

    /// <summary>Runs <c>--cli recompile</c>: compile the project and report diagnostics.</summary>
    public static bool RunRecompile(string[] args) => RunCompile(args, "recompile", showSummary: true);

    /// <summary>Runs <c>--cli diagnostics</c>: compile and list only diagnostics.</summary>
    public static bool RunDiagnostics(string[] args) => RunCompile(args, "diagnostics", showSummary: false);

    /// <summary>Runs <c>--cli count</c>: compile and print log/diagnostic counts.</summary>
    public static bool RunCount(string[] args)
    {
        bool verbose = HasFlag(args, "--verbose");
        CompileOutcome outcome = Compile(args, "count");

        if (outcome.Failure is not null)
        {
            Console.Error.WriteLine($"count: {outcome.Failure}");
            DivisionCLI.SetExitCode(1);
            return true;
        }

        ScriptCompileResult result = outcome.Result!;
        int errors = result.Diagnostics.Count(d => d.Severity == ScriptDiagnosticSeverity.Error);
        int warnings = result.Diagnostics.Count(d => d.Severity == ScriptDiagnosticSeverity.Warning);
        int diagnostics = verbose
            ? result.Diagnostics.Count
            : result.Diagnostics.Count(d => d.Severity != ScriptDiagnosticSeverity.Info);
        int logs = Debug.Logs.Count;

        Console.WriteLine($"Logs: {logs} | Diagnostics: {diagnostics}");
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "{{\"project\":\"{0}\",\"logs\":{1},\"diagnostics\":{2},\"errors\":{3},\"warnings\":{4},\"scripts\":{5}}}",
            EscapeJson(outcome.ProjectPath.Replace('\\', '/')), logs, diagnostics, errors, warnings,
            outcome.ScriptCount));

        DivisionCLI.SetExitCode(0);
        return true;
    }

    /// <summary>Runs <c>--cli log open|dir</c>.</summary>
    public static bool RunLog(string[] args)
    {
        string subcommand = args.Length > 2 ? args[2].ToLowerInvariant() : "help";
        string directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DivisionEngine", "Logs");

        switch (subcommand)
        {
            case "dir":
                Console.WriteLine(directory);
                if (!Directory.Exists(directory))
                {
                    Console.Error.WriteLine($"log: '{directory}' does not exist yet.");
                    DivisionCLI.SetExitCode(1);
                    return true;
                }
                TryOpen(directory);
                DivisionCLI.SetExitCode(0);
                return true;

            case "open":
                string? newest = FindNewestLog(directory);
                if (newest is null)
                {
                    Console.WriteLine(directory);
                    Console.Error.WriteLine("log: no editor logs found yet.");
                    DivisionCLI.SetExitCode(1);
                    return true;
                }
                Console.WriteLine(newest);
                TryOpen(newest);
                DivisionCLI.SetExitCode(0);
                return true;

            default:
                Console.Error.WriteLine("Usage: DivisionEngine.Editor.exe --cli log <open|dir>");
                DivisionCLI.SetExitCode(1);
                return true;
        }
    }

    private static bool RunCompile(string[] args, string command, bool showSummary)
    {
        bool verbose = HasFlag(args, "--verbose");
        CompileOutcome outcome = Compile(args, command);

        if (outcome.Failure is not null)
        {
            Console.Error.WriteLine($"{command}: {outcome.Failure}");
            DivisionCLI.SetExitCode(1);
            return true;
        }

        ScriptCompileResult result = outcome.Result!;
        int errors = result.Diagnostics.Count(d => d.Severity == ScriptDiagnosticSeverity.Error);
        int warnings = result.Diagnostics.Count(d => d.Severity == ScriptDiagnosticSeverity.Warning);

        if (showSummary)
        {
            Console.WriteLine($"  scripts : {outcome.ScriptCount}");
            Console.WriteLine($"  duration: {result.Duration.TotalMilliseconds:F0} ms");
            Console.WriteLine($"  errors  : {errors}");
            Console.WriteLine($"  warnings: {warnings}");
        }

        IEnumerable<ScriptDiagnostic> shown = verbose
            ? result.Diagnostics
            : result.Diagnostics.Where(d => d.Severity != ScriptDiagnosticSeverity.Info);

        int listed = 0;
        foreach (ScriptDiagnostic diagnostic in shown)
        {
            string location = string.IsNullOrEmpty(diagnostic.FilePath)
                ? string.Empty
                : $"{diagnostic.FilePath}({diagnostic.Line},{diagnostic.Column}): ";
            Console.WriteLine($"  {location}{diagnostic.Severity.ToString().ToLowerInvariant()}: {diagnostic.Message}");
            listed++;
        }

        if (listed == 0)
            Console.WriteLine(result.Success ? "  clean" : "  no diagnostics were reported");
        else if (!showSummary)
            Console.WriteLine($"  {errors} error(s), {warnings} warning(s)");

        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "{{\"project\":\"{0}\",\"scripts\":{1},\"errors\":{2},\"warnings\":{3},\"success\":{4},\"durationMs\":{5}}}",
            EscapeJson(outcome.ProjectPath.Replace('\\', '/')), outcome.ScriptCount, errors, warnings,
            result.Success.ToString().ToLowerInvariant(), result.Duration.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)));

        DivisionCLI.SetExitCode(result.Success && errors == 0 ? 0 : 1);
        return true;
    }

    /// <summary>
    /// Loads the project and waits for its initial script compile. Uses the same
    /// pipeline the editor boots with, so the diagnostics match what the editor's
    /// Scripts window and console show.
    /// </summary>
    private static CompileOutcome Compile(string[] args, string command)
    {
        string requested = GetString(args, "--project", Environment.CurrentDirectory);
        string projectPath;
        try
        {
            projectPath = Path.GetFullPath(requested);
            if (File.Exists(projectPath) && Path.GetExtension(projectPath).Equals(".divp", StringComparison.OrdinalIgnoreCase))
                projectPath = Path.GetDirectoryName(projectPath)!;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"divisioncli {command}: {requested}");
            return new CompileOutcome { ProjectPath = requested, Failure = ex.Message };
        }

        Console.WriteLine($"divisioncli {command}: {projectPath}");

        if (!Directory.Exists(projectPath))
            return new CompileOutcome { ProjectPath = projectPath, Failure = "the project directory does not exist." };

        if (!Directory.EnumerateFiles(projectPath, "*.divp", SearchOption.TopDirectoryOnly).Any())
        {
            return new CompileOutcome
            {
                ProjectPath = projectPath,
                Failure = "no .divp project file was found; pass --project <dir> or run from a project directory.",
            };
        }

        ScriptCompilationPipeline.SetCompiler(new RoslynScriptCompiler());
        WorldManager.CreateDefaultWorld(makeCurrent: true);

        using ManualResetEventSlim finished = new(false);
        ScriptCompileResult? result = null;
        void OnCompilationCompleted(ScriptCompileResult compileResult)
        {
            // Only the first pass is the project's initial compile; later debounced
            // passes appear when scripts change on disk while the command runs.
            if (result is not null) return;
            result = compileResult;
            finished.Set();
        }

        ScriptCompilationPipeline.CompilationCompleted += OnCompilationCompleted;
        string? failure = null;
        try
        {
            if (!ProjectManager.LoadProject(projectPath))
            {
                failure = "ProjectManager.LoadProject returned false.";
            }
            else if (!finished.Wait(TimeSpan.FromMinutes(2)))
            {
                failure = "timed out waiting for script compilation.";
            }
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }
        finally
        {
            ScriptCompilationPipeline.CompilationCompleted -= OnCompilationCompleted;
        }

        int scriptCount = ScriptCompilationPipeline.CurrentManifest is { } manifest
            ? manifest.PlayerScripts.Count + manifest.EditorScripts.Count
            : 0;

        try
        {
            if (ProjectManager.IsCurrentLoaded) ProjectManager.CloseProject();
        }
        catch (Exception ex)
        {
            Debug.Warning($"{command}: cleaning up the project failed | {ex.Message}");
        }

        return new CompileOutcome
        {
            ProjectPath = projectPath,
            Result = result,
            ScriptCount = scriptCount,
            Failure = failure ?? (result is null ? "no compile result was produced." : null),
        };
    }

    private static string? FindNewestLog(string directory)
    {
        if (!Directory.Exists(directory)) return null;
        return Directory.EnumerateFiles(directory, "Editor_*.log", SearchOption.TopDirectoryOnly)
            .Select(path => new FileInfo(path))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .Select(file => file.FullName)
            .FirstOrDefault();
    }

    private static void TryOpen(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"log: could not open '{path}': {ex.Message}");
        }
    }

    private static string EscapeJson(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static string GetString(string[] args, string name, string fallback)
    {
        int index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
    }

    private static bool HasFlag(string[] args, string name) => Array.IndexOf(args, name) >= 0;
}
