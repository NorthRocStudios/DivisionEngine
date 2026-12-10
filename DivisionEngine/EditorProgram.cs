//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;
using System.IO;
using System.Linq;
using Avalonia;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Startup class for the Division Engine Avalonia editor application.
    /// </summary>
    internal sealed class EditorProgram
    {
        /// <summary>
        /// Project directory passed with <c>--project &lt;dir&gt;</c>, opened after the
        /// editor window is ready. Used by the interactive UI tests and by developers
        /// launching straight into a project.
        /// </summary>
        public static string? StartupProjectPath { get; private set; }

        // Initialization code. Don't use any Avalonia, third-party APIs or any
        // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
        // yet and stuff might break.
        [STAThread]
        public static int Main(string[] args)
        {
            // `--cli <command>` runs headless commands (benchmark, info) without opening the editor.
            if (DivisionCLI.TryRun(args)) return DivisionCLI.ExitCode;

            string[] avaloniaArgs = ParseStartupOptions(args);
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(avaloniaArgs);
        }

        /// <summary>
        /// Extracts editor-only startup options before Avalonia sees the argument list.
        /// </summary>
        private static string[] ParseStartupOptions(string[] args)
        {
            int projectIndex = Array.FindIndex(args,
                value => string.Equals(value, "--project", StringComparison.OrdinalIgnoreCase));
            if (projectIndex >= 0 && projectIndex + 1 < args.Length)
            {
                // Start-Process and some shells split an unquoted path containing spaces
                // into several argv entries. The project option is last, so rejoin the
                // remaining arguments rather than losing the path.
                string candidate = string.Join(" ", args.Skip(projectIndex + 1));
                candidate = Path.GetFullPath(candidate);
                if (Directory.Exists(candidate) && Directory.EnumerateFiles(candidate, "*.divp").Any())
                    StartupProjectPath = candidate;
                else
                    Console.Error.WriteLine($"--project: '{candidate}' is not a Division Engine project");

                return args.Take(projectIndex).ToArray();
            }
            return args;
        }

        // Avalonia configuration, don't remove; also used by visual designer.
        public static AppBuilder BuildAvaloniaApp()
            => AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .WithInterFont()
                .LogToTrace();
    }
}

