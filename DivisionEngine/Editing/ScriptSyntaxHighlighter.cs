//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Controls.Documents;
using Avalonia.Media;
using System;
using System.Collections.Generic;

namespace DivisionEngine.Editor.Editing
{
    /// <summary>
    /// Produces lightweight, colourised inlines for C# source shown in the editor's
    /// script preview. This is intentionally a small lexer rather than a full parser:
    /// it handles comments, strings, characters, preprocessor lines, numbers and
    /// keywords, which is enough to make a source preview readable without pulling a
    /// syntax tree into the UI layer.
    /// </summary>
    public static class ScriptSyntaxHighlighter
    {
        private static readonly IBrush DefaultForeground =
            new SolidColorBrush(Color.FromRgb(212, 212, 212));

        private static readonly IBrush KeywordForeground =
            new SolidColorBrush(Color.FromRgb(86, 156, 214));

        private static readonly IBrush StringForeground =
            new SolidColorBrush(Color.FromRgb(206, 145, 120));

        private static readonly IBrush CommentForeground =
            new SolidColorBrush(Color.FromRgb(106, 153, 85));

        private static readonly IBrush NumberForeground =
            new SolidColorBrush(Color.FromRgb(181, 206, 168));

        private static readonly IBrush PreprocessorForeground =
            new SolidColorBrush(Color.FromRgb(155, 155, 155));

        private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
        {
            "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char",
            "checked", "class", "const", "continue", "decimal", "default", "delegate",
            "do", "double", "else", "enum", "event", "explicit", "extern", "false",
            "finally", "fixed", "float", "for", "foreach", "goto", "if", "implicit",
            "in", "int", "interface", "internal", "is", "lock", "long", "namespace",
            "new", "null", "object", "operator", "out", "override", "params", "private",
            "protected", "public", "readonly", "ref", "return", "sbyte", "sealed",
            "short", "sizeof", "stackalloc", "static", "string", "struct", "switch",
            "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked",
            "unsafe", "ushort", "using", "virtual", "void", "volatile", "while",
            // Contextual keywords that read like language constructs in source.
            "add", "and", "async", "await", "dynamic", "file", "get", "global", "init",
            "managed", "nameof", "not", "or", "partial", "record", "remove", "required",
            "scoped", "set", "unmanaged", "value", "var", "when", "where", "with",
            "yield",
        };

        /// <summary>
        /// Colour used for ordinary source text. Exposed so the caller can append
        /// truncation notes or other plain text in the same shade.
        /// </summary>
        public static IBrush DefaultBrush => DefaultForeground;

        /// <summary>
        /// Colour used for comments. Exposed so truncation notes can be appended in
        /// the comment shade.
        /// </summary>
        public static IBrush CommentBrush => CommentForeground;

        /// <summary>
        /// Splits <paramref name="source"/> into coloured inlines. Adjacent spans with
        /// the same colour are merged so a long preview becomes a small number of runs.
        /// </summary>
        public static List<Inline> CreateInlines(string? source)
        {
            List<Inline> inlines = [];
            if (string.IsNullOrEmpty(source)) return inlines;

            string text = source.Replace("\r\n", "\n").Replace('\r', '\n');
            int index = 0;
            while (index < text.Length)
            {
                char character = text[index];

                if (character == '/' && index + 1 < text.Length && text[index + 1] == '/')
                {
                    int start = index;
                    index += 2;
                    while (index < text.Length && text[index] != '\n') index++;
                    Add(inlines, text[start..index], CommentForeground);
                    continue;
                }

                if (character == '/' && index + 1 < text.Length && text[index + 1] == '*')
                {
                    int start = index;
                    index += 2;
                    while (index + 1 < text.Length &&
                           !(text[index] == '*' && text[index + 1] == '/'))
                    {
                        index++;
                    }
                    index = Math.Min(text.Length, index + 2);
                    Add(inlines, text[start..index], CommentForeground);
                    continue;
                }

                if (character == '@' && index + 1 < text.Length && text[index + 1] == '"')
                {
                    int start = index;
                    index += 2;
                    while (index < text.Length)
                    {
                        if (text[index] != '"')
                        {
                            index++;
                            continue;
                        }

                        if (index + 1 < text.Length && text[index + 1] == '"')
                        {
                            index += 2;
                            continue;
                        }

                        index++;
                        break;
                    }
                    Add(inlines, text[start..index], StringForeground);
                    continue;
                }

                if (character == '"')
                {
                    int start = index++;
                    while (index < text.Length)
                    {
                        if (text[index] == '\\' && index + 1 < text.Length)
                        {
                            index += 2;
                            continue;
                        }

                        if (text[index] == '"')
                        {
                            index++;
                            break;
                        }

                        if (text[index] == '\n') break;
                        index++;
                    }
                    Add(inlines, text[start..index], StringForeground);
                    continue;
                }

                if (character == '\'')
                {
                    int start = index++;
                    while (index < text.Length)
                    {
                        if (text[index] == '\\' && index + 1 < text.Length)
                        {
                            index += 2;
                            continue;
                        }

                        if (text[index] == '\'')
                        {
                            index++;
                            break;
                        }

                        if (text[index] == '\n') break;
                        index++;
                    }
                    Add(inlines, text[start..index], StringForeground);
                    continue;
                }

                if (character == '#' && IsAtLineStart(text, index))
                {
                    int start = index;
                    while (index < text.Length && text[index] != '\n') index++;
                    Add(inlines, text[start..index], PreprocessorForeground);
                    continue;
                }

                if (char.IsDigit(character) ||
                    (character == '.' && index + 1 < text.Length && char.IsDigit(text[index + 1])))
                {
                    int start = index;
                    index = ScanNumber(text, index);
                    Add(inlines, text[start..index], NumberForeground);
                    continue;
                }

                if (char.IsLetter(character) || character == '_' ||
                    (character == '@' && index + 1 < text.Length &&
                     (char.IsLetter(text[index + 1]) || text[index + 1] == '_')))
                {
                    int start = index;
                    if (character == '@') index++;
                    while (index < text.Length &&
                           (char.IsLetterOrDigit(text[index]) || text[index] == '_'))
                    {
                        index++;
                    }

                    string identifier = text[start..index];
                    IBrush brush = identifier[0] != '@' && Keywords.Contains(identifier)
                        ? KeywordForeground
                        : DefaultForeground;
                    Add(inlines, identifier, brush);
                    continue;
                }

                int plainStart = index;
                while (index < text.Length && !IsTokenStart(text, index)) index++;
                Add(inlines, text[plainStart..index], DefaultForeground);
            }

            return inlines;
        }

        private static bool IsTokenStart(string text, int index)
        {
            char character = text[index];
            if (character == '/' && index + 1 < text.Length &&
                (text[index + 1] == '/' || text[index + 1] == '*'))
            {
                return true;
            }

            if (character is '"' or '\'' or '_') return true;
            if (character == '@' && index + 1 < text.Length &&
                (text[index + 1] == '"' || char.IsLetter(text[index + 1])))
            {
                return true;
            }

            if (character == '#' && IsAtLineStart(text, index)) return true;
            if (char.IsLetterOrDigit(character)) return true;
            if (character == '.' && index + 1 < text.Length && char.IsDigit(text[index + 1])) return true;

            return false;
        }

        private static bool IsAtLineStart(string text, int index)
        {
            for (int cursor = index - 1; cursor >= 0; cursor--)
            {
                char character = text[cursor];
                if (character == '\n') return true;
                if (character != ' ' && character != '\t') return false;
            }

            return true;
        }

        private static int ScanNumber(string text, int index)
        {
            int start = index;
            bool hex = index + 1 < text.Length && text[index] == '0' &&
                       (text[index + 1] == 'x' || text[index + 1] == 'X');
            bool binary = index + 1 < text.Length && text[index] == '0' &&
                          (text[index + 1] == 'b' || text[index + 1] == 'B');

            if (hex || binary)
            {
                index += 2;
                while (index < text.Length &&
                       (char.IsLetterOrDigit(text[index]) || text[index] == '_'))
                {
                    index++;
                }
                return index;
            }

            while (index < text.Length &&
                   (char.IsDigit(text[index]) || text[index] == '_'))
            {
                index++;
            }

            if (index < text.Length && text[index] == '.' &&
                index + 1 < text.Length && char.IsDigit(text[index + 1]))
            {
                index++;
                while (index < text.Length &&
                       (char.IsDigit(text[index]) || text[index] == '_'))
                {
                    index++;
                }
            }

            if (index < text.Length && (text[index] == 'e' || text[index] == 'E'))
            {
                int exponent = index + 1;
                if (exponent < text.Length && (text[exponent] == '+' || text[exponent] == '-'))
                    exponent++;
                if (exponent < text.Length && char.IsDigit(text[exponent]))
                {
                    index = exponent + 1;
                    while (index < text.Length && char.IsDigit(text[index])) index++;
                }
            }

            while (index < text.Length && "fFdDmMuUlL".Contains(text[index])) index++;
            return Math.Max(index, start + 1);
        }

        private static void Add(List<Inline> inlines, string text, IBrush brush)
        {
            if (text.Length == 0) return;

            if (inlines.Count > 0 && inlines[^1] is Run last &&
                ReferenceEquals(last.Foreground, brush))
            {
                last.Text += text;
                return;
            }

            inlines.Add(new Run(text) { Foreground = brush });
        }
    }
}
