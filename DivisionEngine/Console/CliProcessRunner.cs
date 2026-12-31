//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace DivisionEngine.Editor;

/// <summary>The outcome of one Division CLI child process.</summary>
/// <param name="Command">The command that was run, without the executable name.</param>
/// <param name="ExitCode">Process exit code, or -1 when it could not be read.</param>
/// <param name="Canceled">True when the user stopped the command.</param>
internal sealed record CliCommandResult(string Command, int ExitCode, bool Canceled);

/// <summary>
/// Runs a Division CLI command in a separate <c>DivisionEngine.Editor.exe --cli</c>
/// process and streams its output back to the console. Keeping the command in its own
/// process means render/test commands can never replace the editor's live world or
/// hold the UI thread, and every CLI command works without extra wiring.
/// </summary>
internal sealed class CliProcessRunner : IDisposable
{
    private static CliProcessRunner? shared;

    private readonly Lock gate = new();
    private Process? active;
    private string? currentCommand;
    private bool canceled;
    private bool disposed;

    /// <summary>
    /// The process runner shared by every console view. The dock recreates window
    /// content when tabs are switched, so command state cannot live in a single view;
    /// output is logged as it arrives and a recreated console can still show the
    /// running state and stop the command.
    /// </summary>
    public static CliProcessRunner Shared => shared ??= new CliProcessRunner();

    /// <summary>
    /// Stops the shared command and releases it. Called when the editor exits so a
    /// long CLI child cannot outlive its parent.
    /// </summary>
    public static void ShutdownShared()
    {
        shared?.Dispose();
        shared = null;
    }

    /// <summary>Raised once when the child process exits.</summary>
    public event Action<CliCommandResult>? Finished;

    /// <summary>Whether a command is currently running.</summary>
    public bool IsRunning
    {
        get
        {
            lock (gate)
                return active is not null;
        }
    }

    /// <summary>The running command, or null when idle.</summary>
    public string? CurrentCommand
    {
        get
        {
            lock (gate) return currentCommand;
        }
    }

    /// <summary>
    /// Starts <paramref name="commandTokens"/> (without the leading <c>--cli</c>) as a
    /// child process in <paramref name="workingDirectory"/>.
    /// </summary>
    /// <returns>False when another command is running or the process could not start.</returns>
    public bool TryStart(IReadOnlyList<string> commandTokens, string workingDirectory, out string? error)
    {
        error = null;
        if (commandTokens.Count == 0)
        {
            error = "No command was given.";
            return false;
        }

        lock (gate)
        {
            if (disposed)
            {
                error = "The console window is closing.";
                return false;
            }

            if (active is not null)
            {
                error = $"'{currentCommand}' is still running. Wait for it or type 'cancel'.";
                return false;
            }

            string commandLine = string.Join(' ', commandTokens);
            Process? startedProcess = null;
            try
            {
                (string fileName, string[] prefixArguments) = ResolveHost();
                ProcessStartInfo startInfo = new()
                {
                    FileName = fileName,
                    WorkingDirectory = workingDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };

                foreach (string argument in prefixArguments)
                    startInfo.ArgumentList.Add(argument);
                startInfo.ArgumentList.Add("--cli");
                foreach (string token in commandTokens)
                    startInfo.ArgumentList.Add(token);

                Process process = new()
                {
                    StartInfo = startInfo,
                    EnableRaisingEvents = true,
                };
                startedProcess = process;
                process.OutputDataReceived += (_, args) =>
                {
                    if (!string.IsNullOrWhiteSpace(args.Data))
                        Debug.Log(args.Data, LogLevel.Info);
                };
                process.ErrorDataReceived += (_, args) =>
                {
                    if (!string.IsNullOrWhiteSpace(args.Data))
                        Debug.Log(args.Data, LogLevel.Error);
                };
                process.Exited += (_, _) => OnProcessExited(process, commandLine);

                if (!process.Start())
                {
                    process.Dispose();
                    startedProcess = null;
                    error = $"Could not start '{fileName}'.";
                    return false;
                }

                active = process;
                currentCommand = commandLine;
                canceled = false;

                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                return true;
            }
            catch (Exception ex)
            {
                if (startedProcess is not null)
                {
                    try { startedProcess.Kill(entireProcessTree: true); }
                    catch { /* already gone */ }
                    startedProcess.Dispose();
                }

                active = null;
                currentCommand = null;
                error = $"Could not start the Division CLI: {ex.Message}";
                return false;
            }
        }
    }

    /// <summary>Stops the running command and its child processes.</summary>
    /// <returns>True when a running process was asked to stop.</returns>
    public bool Cancel()
    {
        Process? target;
        lock (gate)
        {
            target = active;
            if (target is null) return false;
            canceled = true;
        }

        try
        {
            target.Kill(entireProcessTree: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Stops the running command and prevents new ones from starting.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
        }
        Cancel();
    }

    private void OnProcessExited(Process process, string commandLine)
    {
        int exitCode = -1;
        try
        {
            // WaitForExit() without a timeout also flushes the async output readers, so
            // the console sees every line before the exit notice.
            process.WaitForExit();
            exitCode = process.ExitCode;
        }
        catch (Exception ex)
        {
            Debug.Warning($"cli: could not read the exit code of '{commandLine}' | {ex.Message}");
        }

        bool wasCanceled;
        lock (gate)
        {
            wasCanceled = canceled;
            if (ReferenceEquals(active, process))
            {
                active = null;
                currentCommand = null;
            }
        }

        process.Dispose();

        if (wasCanceled)
            Debug.Warning("Command stopped.");
        else if (exitCode == 0)
            Debug.Info("Command finished (exit code 0).");
        else
            Debug.Error($"Command exited with code {exitCode}.");

        Finished?.Invoke(new CliCommandResult(commandLine, exitCode, wasCanceled));
    }

    /// <summary>
    /// Finds the editor executable to relaunch in CLI mode. When the editor was started
    /// with <c>dotnet DivisionEngine.Editor.dll</c>, the DLL is passed to the host.
    /// </summary>
    private static (string FileName, string[] PrefixArguments) ResolveHost()
    {
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(processPath) &&
            Path.GetFileNameWithoutExtension(processPath)
                .Equals("DivisionEngine.Editor", StringComparison.OrdinalIgnoreCase))
        {
            return (processPath, []);
        }

        string localExecutable = Path.Combine(AppContext.BaseDirectory, "DivisionEngine.Editor.exe");
        if (File.Exists(localExecutable))
            return (localExecutable, []);

        string localAssembly = Path.Combine(AppContext.BaseDirectory, "DivisionEngine.Editor.dll");
        if (!string.IsNullOrEmpty(processPath) &&
            Path.GetFileNameWithoutExtension(processPath)
                .Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(localAssembly))
        {
            return (processPath, [localAssembly]);
        }

        throw new FileNotFoundException(
            $"Could not find the Division Engine editor executable next to '{AppContext.BaseDirectory}'.",
            localExecutable);
    }
}
