//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Controls;
using Avalonia.Interactivity;
using DivisionEngine.Projects;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DivisionEngine.Editor;

/// <summary>
/// Asks for the name of a new world asset. Names are validated as the user types, including
/// collisions with world files that already exist in the target folder.
/// </summary>
public partial class WorldNameDialog : Window
{
    private readonly string relativeFolder;
    private readonly IReadOnlyList<string> existingNames;
    private bool interacted;

    /// <summary>Creates the dialog with no folder or existing names.</summary>
    public WorldNameDialog() : this(string.Empty, [])
    {
    }

    /// <summary>
    /// Creates the dialog for a world in <paramref name="relativeFolder"/>.
    /// </summary>
    /// <param name="relativeFolder">Project-relative folder shown in the hint line</param>
    /// <param name="existingNames">World names already used in that folder</param>
    public WorldNameDialog(string relativeFolder, IEnumerable<string> existingNames)
    {
        InitializeComponent();
        this.relativeFolder = relativeFolder;
        this.existingNames = [.. existingNames];

        // Prefill the conventional name; it is selected on open so typing replaces it.
        NameBox.Text = "New World";
        NameBox.TextChanged += (_, _) =>
        {
            interacted = true;
            ValidateName();
        };
        Opened += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
        ValidateName();
    }

    /// <summary>
    /// Trims the typed name and drops a trailing <c>.wld</c>, so typing the extension does
    /// not produce a <c>.wld.wld</c> file.
    /// </summary>
    public static string NormalizeName(string? rawName)
    {
        string name = (rawName ?? string.Empty).Trim();
        if (name.EndsWith(WorldStore.Extension, StringComparison.OrdinalIgnoreCase))
            name = name[..^WorldStore.Extension.Length].TrimEnd();
        return name;
    }

    /// <summary>
    /// Returns a human-readable reason when <paramref name="rawName"/> cannot be used for a
    /// world in the dialog's folder, or null when it is valid.
    /// </summary>
    public static string? ValidateName(string? rawName, IReadOnlyList<string> existingNames)
    {
        string name = NormalizeName(rawName);
        if (name.Length == 0) return "Enter a world name.";
        if (name.Length > 64) return "Keep the name to 64 characters or fewer.";
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return "The name contains characters that cannot be used in a file name.";
        if (existingNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            return $"A world named \"{name}\" already exists in this folder.";
        return null;
    }

    private void ValidateName()
    {
        string? error = ValidateName(NameBox.Text, existingNames);

        // The conventional name is prefilled, so a collision with it is worth reporting
        // immediately; an empty box only shows its error after the user starts typing.
        bool showError = error != null && (interacted || !string.IsNullOrWhiteSpace(NameBox.Text));
        ErrorText.Text = showError ? error! : string.Empty;
        ErrorText.IsVisible = showError;
        FolderHint.Text = $"Saved as {relativeFolder}\\{NormalizeName(NameBox.Text)}{WorldStore.Extension}";
        CreateButton.IsEnabled = error == null;
    }

    private void Create_Click(object? sender, RoutedEventArgs e)
    {
        if (ValidateName(NameBox.Text, existingNames) != null) return;
        Close(NormalizeName(NameBox.Text));
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(null);
}
