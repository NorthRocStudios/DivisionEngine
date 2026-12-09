//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;
using System.Collections.Generic;
using System.Linq;

namespace DivisionEngine.Editor;

/// <summary>
/// One command handled locally by the console terminal (as opposed to a Division
/// CLI command, which runs as a child process).
/// </summary>
internal sealed class ConsoleCommandInfo(
    string name,
    string usage,
    string summary,
    params string[] aliases)
{
    /// <summary>Canonical command name.</summary>
    public string Name { get; } = name;

    /// <summary>Short usage line shown in the command reference.</summary>
    public string Usage { get; } = usage;

    /// <summary>One-line description shown in the command reference.</summary>
    public string Summary { get; } = summary;

    /// <summary>Alternative names.</summary>
    public IReadOnlyList<string> Aliases { get; } = aliases;

    /// <summary>Aliases formatted for display, or an empty string.</summary>
    public string AliasLabel => Aliases.Count == 0 ? string.Empty : string.Join(", ", Aliases);

    /// <summary>Whether <paramref name="command"/> names this command or one of its aliases.</summary>
    public bool Matches(string command) =>
        Name.Equals(command, StringComparison.OrdinalIgnoreCase) ||
        Aliases.Any(alias => alias.Equals(command, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The commands the console terminal handles inside the editor. Commands not listed
/// here are looked up in <see cref="CliCommandCatalog"/> and forwarded to the
/// Division CLI as a child process.
/// </summary>
internal static class ConsoleCommandCatalog
{
    /// <summary>Every console command, in help order.</summary>
    public static IReadOnlyList<ConsoleCommandInfo> All { get; } =
    [
        new("help",
            "help [command]",
            "Open the searchable command reference.",
            "?"),
        new("clear",
            "clear",
            "Clear non-diagnostic log entries.",
            "cls"),
        new("recompile",
            "recompile",
            "Recompile the open project's scripts and report the result.",
            "build"),
        new("filter",
            "filter <all|info|debug|warning|error>",
            "Set the log-level filter."),
        new("search",
            "search [text]",
            "Set or clear the log search filter."),
        new("count",
            "count",
            "Show log and compile-diagnostic counts."),
        new("diagnostics",
            "diagnostics",
            "Show the last script compile's diagnostics.",
            "diag"),
        new("view",
            "view <terminal|verbose>",
            "Switch between terminal and verbose console views."),
        new("collapse",
            "collapse <on|off>",
            "Toggle grouping of identical log entries."),
        new("autoscroll",
            "autoscroll <on|off>",
            "Toggle automatic scrolling to the newest entry."),
        new("log",
            "log <open|dir>",
            "Open the current editor log file or its directory."),
        new("open",
            "open",
            "Open the current editor log file."),
        new("dir",
            "dir",
            "Open the editor log directory."),
        new("exit",
            "exit",
            "Close the console window.",
            "close"),
        new("cancel",
            "cancel",
            "Stop the running Division CLI command.",
            "stop"),
        new("cd",
            "cd <dir>",
            "Change the working directory used by Division CLI commands."),
        new("pwd",
            "pwd",
            "Print the working directory used by Division CLI commands."),
        new("play",
            "play [start|pause|resume|stop|step]",
            "Read or change play mode."),
        new("save",
            "save",
            "Save the open project."),
        new("reload-shaders",
            "reload-shaders",
            "Recompile and reload the live renderer's shaders."),
        new("world",
            "world",
            "Print a world, project and engine summary."),
        new("entities",
            "entities [filter]",
            "List entities with their names and component types."),
        new("layout",
            "layout [name]",
            "List or apply a built-in editor layout."),
    ];

    private static readonly Dictionary<string, ConsoleCommandInfo> Lookup = BuildLookup();

    private static Dictionary<string, ConsoleCommandInfo> BuildLookup()
    {
        Dictionary<string, ConsoleCommandInfo> lookup = new(StringComparer.OrdinalIgnoreCase);
        foreach (ConsoleCommandInfo command in All)
        {
            lookup[command.Name] = command;
            foreach (string alias in command.Aliases)
                lookup[alias] = command;
        }
        return lookup;
    }

    /// <summary>Finds a console command by canonical name or alias.</summary>
    public static bool TryFind(string command, out ConsoleCommandInfo info)
    {
        if (Lookup.TryGetValue(command, out ConsoleCommandInfo? found))
        {
            info = found;
            return true;
        }

        info = null!;
        return false;
    }
}
