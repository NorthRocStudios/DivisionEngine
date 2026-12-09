//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using System;
using System.Collections.Generic;

namespace DivisionEngine.Editor;

/// <summary>
/// Searchable reference for every console command and every Division CLI command.
/// Opened from the console's help button (and the <c>help</c> console command).
/// </summary>
public partial class ConsoleHelpDialog : Window
{
    private sealed record HelpEntry(
        string Group,
        string Kind,
        string Name,
        string Aliases,
        string Usage,
        string Summary)
    {
        public string SearchText =>
            $"{Group} {Kind} {Name} {Aliases} {Usage} {Summary}";

        public bool Matches(string query) =>
            SearchText.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class HelpGroup(string title, string subtitle)
    {
        public string Title { get; } = title;
        public string Subtitle { get; } = subtitle;
        public StackPanel Panel { get; } = new() { Orientation = Orientation.Vertical, Spacing = 4 };
        public List<(HelpEntry Entry, Border Row)> Rows { get; } = [];
    }

    private readonly List<HelpEntry> entries = [];
    private readonly List<HelpGroup> groups = [];
    private TextBox searchBox = null!;
    private TextBlock countText = null!;
    private TextBlock emptyText = null!;

    /// <summary>Creates the dialog with no filter. Avalonia's loader uses this constructor.</summary>
    public ConsoleHelpDialog() : this(null, null)
    {
    }

    /// <summary>Creates the dialog, optionally pre-filtered by <paramref name="initialFilter"/>.</summary>
    /// <param name="initialFilter">Text to pre-fill the search box with.</param>
    /// <param name="workingDirectory">Working directory shown in the footer, if known.</param>
    public ConsoleHelpDialog(string? initialFilter, string? workingDirectory)
    {
        InitializeComponent();

        entries.AddRange(BuildEntries());
        BuildContent(workingDirectory);

        Opened += (_, _) =>
        {
            searchBox.Focus();
            if (!string.IsNullOrEmpty(searchBox.Text)) searchBox.SelectAll();
        };

        if (!string.IsNullOrEmpty(initialFilter))
        {
            searchBox.Text = initialFilter;
            searchBox.CaretIndex = searchBox.Text.Length;
        }
        ApplyFilter(searchBox.Text);
    }

    private static List<HelpEntry> BuildEntries()
    {
        List<HelpEntry> result = [];

        foreach (ConsoleCommandInfo command in ConsoleCommandCatalog.All)
        {
            result.Add(new HelpEntry(
                "Console",
                "editor",
                command.Name,
                command.AliasLabel,
                command.Usage,
                command.Summary));
        }

        foreach (CliCommandInfo command in CliCommandCatalog.All)
        {
            result.Add(new HelpEntry(
                "Division CLI",
                "cli",
                command.Invocation,
                command.AliasLabel,
                command.Usage,
                command.Summary));
        }

        return result;
    }

    private void BuildContent(string? workingDirectory)
    {
        StackPanel header = new() { Spacing = 5 };
        header.Children.Add(new TextBlock
        {
            Text = "Console Command Reference",
            Classes = { "console-help-title" },
        });
        header.Children.Add(new TextBlock
        {
            Text = "Console commands run inside the editor. Division CLI commands run in a " +
                   "separate DivisionEngine.Editor.exe --cli process, so their output streams " +
                   "into this terminal without touching the live editor. Prefix a command with " +
                   "--cli to force the CLI path (for example \"--cli recompile\").",
            Classes = { "console-help-subtitle" },
        });

        searchBox = new TextBox
        {
            PlaceholderText = "Filter commands by name, alias or description…",
            Classes = { "console-help-search" },
            Margin = new Thickness(0, 8, 0, 6),
        };
        AutomationProperties.SetName(searchBox, "Filter console commands");
        searchBox.TextChanged += (_, _) => ApplyFilter(searchBox.Text);
        header.Children.Add(searchBox);

        countText = new TextBlock { Classes = { "console-help-count" } };
        header.Children.Add(countText);

        StackPanel list = new() { Orientation = Orientation.Vertical, Spacing = 6, Margin = new Thickness(0, 10, 0, 8) };
        emptyText = new TextBlock
        {
            Text = "No commands match that filter.",
            Classes = { "console-help-empty" },
            IsVisible = false,
        };

        foreach (string groupName in new[] { "Console", "Division CLI" })
        {
            List<HelpEntry> groupEntries = entries.FindAll(entry => entry.Group == groupName);
            if (groupEntries.Count == 0) continue;

            HelpGroup group = new(
                groupName == "Console" ? "CONSOLE" : "DIVISION CLI",
                groupName == "Console"
                    ? "Run inside the editor"
                    : "Run as a separate DivisionEngine.Editor.exe --cli process");

            StackPanel heading = new() { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(2, 10, 0, 2) };
            heading.Children.Add(new TextBlock { Text = group.Title, Classes = { "console-help-group" } });
            heading.Children.Add(new TextBlock { Text = group.Subtitle, Classes = { "console-help-group-subtitle" } });
            group.Panel.Children.Add(heading);

            foreach (HelpEntry entry in groupEntries)
            {
                Border row = BuildRow(entry);
                group.Rows.Add((entry, row));
                group.Panel.Children.Add(row);
            }

            groups.Add(group);
            list.Children.Add(group.Panel);
        }

        list.Children.Add(emptyText);

        ScrollViewer scroller = new()
        {
            Content = list,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        DockPanel footer = new() { Margin = new Thickness(0, 6, 0, 0) };
        TextBlock workingDirectoryLabel = new()
        {
            Text = string.IsNullOrWhiteSpace(workingDirectory)
                ? "Division CLI commands run in the editor's working directory."
                : $"Working directory: {workingDirectory}",
            Classes = { "console-help-footer" },
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Button closeButton = new()
        {
            Content = "Close",
            Classes = { "editor-tool-button" },
            Width = 84,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        AutomationProperties.SetName(closeButton, "Close command reference");
        closeButton.Click += (_, _) => Close();
        DockPanel.SetDock(closeButton, Dock.Right);
        footer.Children.Add(closeButton);
        footer.Children.Add(workingDirectoryLabel);

        DockPanel root = new() { Margin = new Thickness(18) };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(header);
        root.Children.Add(footer);
        root.Children.Add(scroller);

        Border? border = this.FindControl<Border>("MainBorder");
        border?.Child = root;

        KeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            Close();
            args.Handled = true;
        };
    }

    private static Border BuildRow(HelpEntry entry)
    {
        Border row = new() { Classes = { "console-help-row" } };

        Grid grid = new()
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(new GridLength(245)),
                new ColumnDefinition(new GridLength(1, GridUnitType.Star)),
                new ColumnDefinition(GridLength.Auto),
            },
        };

        StackPanel namePanel = new() { Orientation = Orientation.Vertical, Spacing = 2, Margin = new Thickness(0, 0, 12, 0) };
        namePanel.Children.Add(new SelectableTextBlock
        {
            Text = entry.Name,
            Classes = { "console-help-name" },
        });
        if (!string.IsNullOrEmpty(entry.Aliases))
        {
            namePanel.Children.Add(new TextBlock
            {
                Text = $"aliases: {entry.Aliases}",
                Classes = { "console-help-alias" },
            });
        }
        grid.Children.Add(namePanel);
        Grid.SetColumn(namePanel, 0);

        StackPanel detail = new() { Orientation = Orientation.Vertical, Spacing = 3 };
        detail.Children.Add(new SelectableTextBlock
        {
            Text = entry.Summary,
            Classes = { "console-help-summary" },
        });
        detail.Children.Add(new SelectableTextBlock
        {
            Text = entry.Usage,
            Classes = { "console-help-usage" },
        });
        grid.Children.Add(detail);
        Grid.SetColumn(detail, 1);

        Border tag = new()
        {
            Classes = { "console-help-tag", entry.Kind },
            Child = new TextBlock
            {
                Text = entry.Kind == "cli" ? "CLI" : "EDITOR",
                Classes = { "console-help-tag-text" },
            },
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(10, 1, 0, 0),
        };
        grid.Children.Add(tag);
        Grid.SetColumn(tag, 2);

        row.Child = grid;
        return row;
    }

    private void ApplyFilter(string? query)
    {
        string filter = query?.Trim() ?? string.Empty;
        int visible = 0;

        foreach (HelpGroup group in groups)
        {
            int groupVisible = 0;
            foreach ((HelpEntry entry, Border row) in group.Rows)
            {
                bool show = filter.Length == 0 || entry.Matches(filter);
                row.IsVisible = show;
                if (show)
                {
                    groupVisible++;
                    visible++;
                }
            }

            group.Panel.IsVisible = groupVisible > 0;
        }

        emptyText.IsVisible = visible == 0;
        countText.Text = filter.Length == 0
            ? $"{visible} command{(visible == 1 ? string.Empty : "s")}"
            : $"{visible} of {entries.Count} commands {(visible == 1 ? "matches" : "match")} \"{filter}\"";
    }
}
