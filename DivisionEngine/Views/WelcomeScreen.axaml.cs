//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Material.Icons;
using Material.Icons.Avalonia;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// The startup welcome panel: banner, version, start actions, recent projects and the
    /// project links.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The control is a view only. It raises the events the main window wires to the
    /// editor's commands, which keeps it buildable (and testable, via
    /// <c>--cli welcometest</c>) without a live window or view model.
    /// </para>
    /// <para>
    /// It is deliberately not a <see cref="Window"/>: it lives in the main window's
    /// content, so it cannot be moved or resized on its own. Any pointer press outside the
    /// panel closes it, which is what the dimmed area around the panel is for.
    /// </para>
    /// </remarks>
    public partial class WelcomeScreen : UserControl
    {
        /// <summary>Raised after the panel is closed.</summary>
        public event EventHandler? Dismissed;

        /// <summary>Raised when New Project is chosen.</summary>
        public event EventHandler? NewProjectRequested;

        /// <summary>Raised when Open Project is chosen.</summary>
        public event EventHandler? OpenProjectRequested;

        /// <summary>Raised when Exit is chosen.</summary>
        public event EventHandler? ExitRequested;

        /// <summary>Raised with the project directory when a recent project is chosen.</summary>
        public event Action<string>? RecentProjectRequested;

        /// <summary>
        /// Initializes the panel, fills in the build's version and the project links, and
        /// starts closed.
        /// </summary>
        public WelcomeScreen()
        {
            InitializeComponent();

            VersionText.Text = EditorVersion.Display;

            // The URLs live in EditorLinks so the menus and this panel cannot drift apart.
            RepositoryLink.Tag = EditorLinks.Repository;
            WikiLink.Tag = EditorLinks.Wiki;
            WebsiteLink.Tag = EditorLinks.Website;

            OverlayRoot.PointerPressed += OnOverlayPointerPressed;

            IsVisible = false;
            SetRecentProjects([]);
        }

        /// <summary>Whether the panel is currently on screen.</summary>
        public bool IsOpen => IsVisible;

        /// <summary>The recent project directories currently listed, newest first.</summary>
        internal IReadOnlyList<string> RecentProjects { get; private set; } = [];

        /// <summary>
        /// Opens the panel in front of the editor, listing <paramref name="recentProjects"/>.
        /// </summary>
        /// <param name="recentProjects">Project directories from the editor settings.</param>
        public void Open(IReadOnlyList<string> recentProjects)
        {
            SetRecentProjects(recentProjects);
            // A reopened panel starts at the top of the list, not where it was left.
            RecentScroll.Offset = default;
            IsVisible = true;
        }

        /// <summary>Closes the panel. Does nothing when it is already closed.</summary>
        public void Dismiss()
        {
            if (!IsVisible) return;
            IsVisible = false;
            Dismissed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Replaces the recent-project rows. Missing folders keep their row, dimmed and
        /// tooltipped, because a moved project is still worth showing.
        /// </summary>
        /// <param name="projectPaths">Project directories, newest first.</param>
        public void SetRecentProjects(IReadOnlyList<string> projectPaths)
        {
            RecentProjects = projectPaths;
            RecentList.Children.Clear();
            foreach (string projectPath in projectPaths) RecentList.Children.Add(CreateRecentProjectRow(projectPath));

            bool empty = projectPaths.Count == 0;
            RecentScroll.IsVisible = !empty;
            RecentEmpty.IsVisible = empty;
        }

        /// <summary>
        /// Applies a pointer press in overlay coordinates. Only clicks outside the panel
        /// close it, so the buttons inside behave normally.
        /// </summary>
        /// <param name="position">Pointer position relative to the overlay.</param>
        /// <returns>True when the press closed the panel.</returns>
        internal bool HandlePressAt(Point position)
        {
            if (!IsVisible) return false;
            if (IsPointInsidePanel(position)) return false;

            Dismiss();
            return true;
        }

        /// <summary>
        /// Applies a key press. Escape closes the panel, matching the many dialogs that
        /// can be dismissed without a pointer.
        /// </summary>
        /// <param name="key">Key that was pressed.</param>
        /// <returns>True when the key closed the panel.</returns>
        internal bool HandleKey(Key key)
        {
            if (!IsVisible || key != Key.Escape) return false;
            Dismiss();
            return true;
        }

        /// <summary>Hit test for the panel in overlay coordinates.</summary>
        /// <param name="position">Pointer position relative to the overlay.</param>
        internal bool IsPointInsidePanel(Point position)
        {
            // The panel sits in a Viewbox that shrinks it on a small window, so both
            // corners are translated instead of using its untransformed bounds.
            if (WelcomePanel.TranslatePoint(new Point(0, 0), OverlayRoot) is not Point topLeft) return false;
            if (WelcomePanel.TranslatePoint(
                    new Point(WelcomePanel.Bounds.Width, WelcomePanel.Bounds.Height), OverlayRoot) is not Point bottomRight)
                return false;

            double left = Math.Min(topLeft.X, bottomRight.X);
            double top = Math.Min(topLeft.Y, bottomRight.Y);
            Rect panel = new(left, top,
                Math.Abs(bottomRight.X - topLeft.X),
                Math.Abs(bottomRight.Y - topLeft.Y));
            return panel.Contains(position);
        }

        private void OnOverlayPointerPressed(object? sender, PointerPressedEventArgs e) =>
            HandlePressAt(e.GetPosition(OverlayRoot));

        private Button CreateRecentProjectRow(string projectPath)
        {
            string trimmed = Path.TrimEndingDirectorySeparator(projectPath);
            string name = Path.GetFileName(trimmed);
            if (string.IsNullOrEmpty(name)) name = projectPath;
            string? folder = Path.GetDirectoryName(trimmed);

            StackPanel text = new() { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = name, Classes = { "welcome-recent-name" } });
            if (!string.IsNullOrEmpty(folder))
                text.Children.Add(new TextBlock { Text = folder, Classes = { "welcome-recent-path" } });

            // A grid rather than a horizontal panel: the text column has to be constrained
            // to the row, or a long project path would grow past it instead of trimming.
            Grid content = new() { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            content.Children.Add(new MaterialIcon
            {
                Kind = MaterialIconKind.Folder,
                Classes = { "welcome-recent-icon" },
            });
            Grid.SetColumn(text, 1);
            text.Margin = new Thickness(10, 0, 0, 0);
            content.Children.Add(text);

            Button row = new()
            {
                Content = content,
                Classes = { "welcome-recent-row" },
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };

            if (!Directory.Exists(projectPath))
            {
                row.Classes.Add("missing");
                ToolTip.SetTip(row, $"Project folder not found: {projectPath}");
            }

            row.Click += (_, _) => RecentProjectRequested?.Invoke(projectPath);
            return row;
        }

        private void NewProject_Click(object? sender, RoutedEventArgs e) =>
            NewProjectRequested?.Invoke(this, EventArgs.Empty);

        private void OpenProject_Click(object? sender, RoutedEventArgs e) =>
            OpenProjectRequested?.Invoke(this, EventArgs.Empty);

        private void Exit_Click(object? sender, RoutedEventArgs e) =>
            ExitRequested?.Invoke(this, EventArgs.Empty);

        private void Link_Click(object? sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string url }) return;
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)) return;

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = uri.AbsoluteUri,
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                Debug.Error($"Could not open '{url}'", ex);
            }
        }
    }
}
