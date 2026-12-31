//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;

namespace DivisionEngine.Editor;

/// <summary>
/// Shared pass/fail/skip counters and check runner for headless CLI test commands.
/// Each command runs in its own process, so one process-wide set of counters replaces the
/// per-file <c>passed</c>/<c>failed</c>/<c>Check</c> copies while preserving each command's
/// summary and exit-code behavior.
/// </summary>
internal static class CliChecks
{
    /// <summary>Number of checks that passed in the current command.</summary>
    public static int Passed { get; set; }

    /// <summary>Number of checks that failed in the current command.</summary>
    public static int Failed { get; set; }

    /// <summary>Number of checks intentionally skipped in the current command.</summary>
    public static int Skipped { get; set; }

    /// <summary>Clears the counters at the start of a command.</summary>
    public static void Reset()
    {
        Passed = 0;
        Failed = 0;
        Skipped = 0;
    }

    /// <summary>Prints and counts one named check that returns true/false.</summary>
    public static void Check(string name, Func<bool> check)
    {
        try
        {
            if (check()) Pass(name);
            else Fail(name);
        }
        catch (Exception ex)
        {
            Fail(name, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Prints and counts one named check returning (success, failure detail).</summary>
    public static void Check(string name, Func<(bool Success, string? Detail)> check)
    {
        try
        {
            (bool success, string? detail) = check();
            if (success) Pass(name);
            else Fail(name, detail);
        }
        catch (Exception ex)
        {
            Fail(name, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Prints and counts one named check; null means pass, a string is the failure detail.</summary>
    public static void Check(string name, Func<string?> check)
    {
        try
        {
            string? error = check();
            if (error is null) Pass(name);
            else Fail(name, error);
        }
        catch (Exception ex)
        {
            Fail(name, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Prints and counts one named check that has already been evaluated.</summary>
    public static void Check(string name, bool condition, string? detail = null)
    {
        if (condition) Pass(name);
        else Fail(name, detail);
    }

    /// <summary>Prints and counts a passing check.</summary>
    public static void Pass(string name)
    {
        Passed++;
        Console.WriteLine($"  PASS  {name}");
    }

    /// <summary>Prints and counts a failing check.</summary>
    public static void Fail(string name, string? detail = null)
    {
        Failed++;
        Console.WriteLine(string.IsNullOrEmpty(detail) ? $"  FAIL  {name}" : $"  FAIL  {name}: {detail}");
    }

    /// <summary>Prints and counts a skipped check so missing coverage is visible in the summary.</summary>
    public static void Skip(string name, string reason)
    {
        Skipped++;
        Console.WriteLine($"  SKIP  {name} ({reason})");
    }

    /// <summary>Formats the standard one-line JSON check summary, optionally including the skipped count.</summary>
    public static string Json(bool includeSkipped = false) => includeSkipped
        ? $"{{\"checks\":{Passed + Failed},\"passed\":{Passed},\"failed\":{Failed},\"skipped\":{Skipped}}}"
        : $"{{\"checks\":{Passed + Failed},\"passed\":{Passed},\"failed\":{Failed}}}";
}
