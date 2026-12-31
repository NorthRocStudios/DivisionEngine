//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;
using System.Collections.Generic;
using System.Globalization;

namespace DivisionEngine.Editor;

/// <summary>
/// Shared strict option parser for the Division CLI. One helper replaces the per-command
/// <c>GetString</c>/<c>GetInt</c>/<c>GetFloat</c>/<c>HasFlag</c> copies so every command
/// accepts the same forms and fails loudly on typos instead of silently using defaults.
/// </summary>
/// <remarks>
/// Supported forms: <c>--name value</c>, <c>--name=value</c> and (for presence checks)
/// <c>--name</c>. Option names are matched case-insensitively; values are preserved
/// verbatim. A flag present without a value, or a value that cannot be parsed as the
/// requested number type, throws <see cref="ArgumentException"/>.
/// </remarks>
internal static class CliArgs
{
    private const StringComparison NameComparison = StringComparison.OrdinalIgnoreCase;

    private readonly record struct Match(string Name, string? InlineValue, int Index, string? FollowingValue);

    private static List<Match> FindAll(string[] args, string name)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentException.ThrowIfNullOrEmpty(name);

        List<Match> matches = [];
        for (int i = 0; i < args.Length; i++)
        {
            string token = args[i];
            if (!token.StartsWith("--", StringComparison.Ordinal)) continue;
            int equals = token.IndexOf('=');
            string optionName = equals >= 0 ? token[..equals] : token;
            if (!optionName.Equals(name, NameComparison)) continue;

            if (equals >= 0)
            {
                matches.Add(new Match(optionName, token[(equals + 1)..], i, null));
                continue;
            }

            string? following = null;
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                following = args[i + 1];
            matches.Add(new Match(optionName, null, i, following));
        }
        return matches;
    }

    /// <summary>True when <paramref name="name"/> appears, as <c>--name</c>, <c>--name=value</c> or <c>--name value</c>.</summary>
    public static bool HasFlag(string[] args, string name) => FindAll(args, name).Count > 0;

    /// <summary>Returns the first value of <paramref name="name"/>, or null when the flag is absent.</summary>
    /// <exception cref="ArgumentException">The flag is present but has no value.</exception>
    public static string? GetOptionalString(string[] args, string name)
    {
        List<Match> matches = FindAll(args, name);
        if (matches.Count == 0) return null;
        return ValueOf(matches[0]);
    }

    /// <summary>Returns the first value of <paramref name="name"/>, or <paramref name="fallback"/> when absent.</summary>
    public static string GetString(string[] args, string name, string fallback) =>
        GetOptionalString(args, name) ?? fallback;

    /// <summary>
    /// Resolves an output file/directory from either <c>--out</c> or <c>--out-dir</c> (for
    /// commands that historically used only the latter). Passing both is an error.
    /// </summary>
    public static string GetOutputPath(string[] args, string fallback)
    {
        string? outValue = GetOptionalString(args, "--out");
        string? outDirValue = GetOptionalString(args, "--out-dir");
        if (outValue is not null && outDirValue is not null)
            throw new ArgumentException("Use only one of --out or --out-dir.");
        return outValue ?? outDirValue ?? fallback;
    }

    /// <summary>
    /// Like <see cref="GetOptionalString"/> but allows a flag to appear without a value; in that
    /// case <paramref name="bareValue"/> is returned. Used by switches such as <c>--clouds</c> and
    /// <c>--ocean</c> that default to on when written bare.
    /// </summary>
    public static string? GetOptionalValueAllowBare(string[] args, string name, string bareValue = "on")
    {
        List<Match> matches = FindAll(args, name);
        if (matches.Count == 0) return null;
        Match match = matches[0];
        return match.InlineValue ?? match.FollowingValue ?? bareValue;
    }

    /// <summary>Returns every value of a repeatable option in command-line order.</summary>
    /// <exception cref="ArgumentException">An occurrence has no value.</exception>
    public static string[] GetAll(string[] args, string name)
    {
        List<Match> matches = FindAll(args, name);
        if (matches.Count == 0) return [];
        string[] values = new string[matches.Count];
        for (int i = 0; i < matches.Count; i++) values[i] = ValueOf(matches[i]);
        return values;
    }

    /// <summary>Compatibility helper for callers that also need to know whether a value flag was present.</summary>
    public static string? GetValue(string[] args, string name, out bool present)
    {
        List<Match> matches = FindAll(args, name);
        present = matches.Count > 0;
        return present ? ValueOf(matches[0]) : null;
    }

    /// <summary>Returns the first integer value of <paramref name="name"/>, or null when absent.</summary>
    /// <exception cref="ArgumentException">The flag is present without a value, or the value is not an integer.</exception>
    public static int? GetOptionalInt(string[] args, string name)
    {
        string? text = GetOptionalString(args, name);
        if (text is null) return null;
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
            throw new ArgumentException($"{name} expects an integer (got '{text}').");
        return value;
    }

    /// <summary>Returns the first integer value of <paramref name="name"/>, or <paramref name="fallback"/> when absent.</summary>
    public static int GetInt(string[] args, string name, int fallback) =>
        GetOptionalInt(args, name) ?? fallback;

    /// <summary>Returns the first float value of <paramref name="name"/>, or null when absent.</summary>
    /// <exception cref="ArgumentException">The flag is present without a value, or the value is not a number.</exception>
    public static float? GetOptionalFloat(string[] args, string name)
    {
        string? text = GetOptionalString(args, name);
        if (text is null) return null;
        if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
            throw new ArgumentException($"{name} expects a number (got '{text}').");
        return value;
    }

    /// <summary>Returns the first float value of <paramref name="name"/>, or <paramref name="fallback"/> when absent.</summary>
    public static float GetFloat(string[] args, string name, float fallback) =>
        GetOptionalFloat(args, name) ?? fallback;

    /// <summary>
    /// Rejects unknown <c>--options</c> outside <paramref name="allowedFlags"/> and the optional
    /// <paramref name="alsoAllowed"/> predicate. Tokens that do not start with <c>--</c> are treated as
    /// values or positional arguments and are not inspected here; missing values are reported by the
    /// typed getters.
    /// </summary>
    public static void Validate(string[] args, IEnumerable<string> allowedFlags, int startIndex = 2, Func<string, bool>? alsoAllowed = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        HashSet<string> allowed = new(allowedFlags, StringComparer.OrdinalIgnoreCase);
        for (int i = Math.Max(0, startIndex); i < args.Length; i++)
        {
            string token = args[i];
            if (!token.StartsWith("--", StringComparison.Ordinal)) continue;
            int equals = token.IndexOf('=');
            string name = equals >= 0 ? token[..equals] : token;
            if (allowed.Contains(name)) continue;
            if (alsoAllowed is not null && alsoAllowed(name)) continue;
            throw new ArgumentException($"Unknown option '{name}'.");
        }
    }

    private static string ValueOf(Match match)
    {
        if (match.InlineValue is not null) return match.InlineValue;
        if (match.FollowingValue is not null) return match.FollowingValue;
        throw new ArgumentException($"{match.Name} requires a value.");
    }
}
