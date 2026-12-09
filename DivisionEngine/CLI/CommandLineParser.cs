//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;
using System.Collections.Generic;
using System.Text;

namespace DivisionEngine.Editor;

/// <summary>
/// Splits a console command line the way a shell would for the arguments the Division
/// CLI expects: whitespace separates tokens, double quotes group a token, and a
/// backslash escapes a quote or another backslash.
/// </summary>
internal static class CommandLineParser
{
    /// <summary>Splits <paramref name="input"/> into tokens.</summary>
    /// <exception cref="FormatException">A quoted token is not closed.</exception>
    public static List<string> Split(string input)
    {
        ArgumentNullException.ThrowIfNull(input);

        List<string> tokens = [];
        StringBuilder token = new();
        bool inQuotes = false;

        for (int i = 0; i < input.Length; i++)
        {
            char current = input[i];

            if (current == '\\' && i + 1 < input.Length &&
                (input[i + 1] == '"' || input[i + 1] == '\\'))
            {
                token.Append(input[++i]);
                continue;
            }

            if (current == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (!inQuotes && char.IsWhiteSpace(current))
            {
                if (token.Length > 0)
                {
                    tokens.Add(token.ToString());
                    token.Clear();
                }
                continue;
            }

            token.Append(current);
        }

        if (inQuotes)
            throw new FormatException("Unterminated quote in command; add a closing double quote.");

        if (token.Length > 0)
            tokens.Add(token.ToString());

        return tokens;
    }
}
