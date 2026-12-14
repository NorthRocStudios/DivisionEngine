//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System.Reflection;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// The editor version string, taken from the assembly metadata the build produces
    /// from the single <c>&lt;Version&gt;</c> property in DivisionEngine.Editor.csproj.
    /// </summary>
    /// <remarks>
    /// The welcome screen is the first thing a user sees, so the number it shows has to
    /// be the same one the binary was built with, not a literal that drifts. .NET appends
    /// the source revision as build metadata (<c>0.1.0-alpha+1a2b3c</c>) when it is known;
    /// that suffix is stripped here because it is not part of the version a user reads.
    /// </remarks>
    internal static class EditorVersion
    {
        /// <summary>
        /// The version to display, such as <c>0.1.0-alpha</c>.
        /// </summary>
        public static string Display { get; } = ReadDisplayVersion();

        private static string ReadDisplayVersion()
        {
            Assembly assembly = typeof(EditorVersion).Assembly;

            string? informational = assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion;

            string version = informational
                ?? assembly.GetName().Version?.ToString()
                ?? "0.0.0";

            // "1.2.3-rc1+<commit>" -> "1.2.3-rc1": the build metadata is not user facing.
            int metadata = version.IndexOf('+');
            if (metadata >= 0) version = version[..metadata];

            return version.Trim();
        }
    }
}
