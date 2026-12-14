//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// `DivisionEngine.Editor.exe --cli welcometest` - checks the startup welcome screen
// without a human in front of it: the version and links it was built with, the banner,
// the recent-project list, and the two ways out (a click outside the panel and Escape).
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Builds the real welcome panel offscreen, checks the parts a user relies on, and
    /// writes screenshots of it. Invoked as
    /// <c>DivisionEngine.Editor.exe --cli welcometest</c>.
    /// </summary>
    internal static class WelcomeTest
    {
        private static int passed;
        private static int failed;
        private static string artifactDirectory = string.Empty;
        private static string testRoot = string.Empty;
        private static WelcomeScreen screen = null!;
        private static Border host = null!;
        private static Border frame = null!;
        private static Window window = null!;
        private static readonly List<string> recentProjects = [];

        /// <summary>Runs the welcome screen checks. Exits 1 when any check fails.</summary>
        public static bool Run(string[] args)
        {
            Console.WriteLine("divisioncli welcometest: startup welcome panel, dismissal and links");

            passed = 0;
            failed = 0;
            artifactDirectory = GetString(args, "--out",
                Path.Combine(Environment.CurrentDirectory, "artifacts", "welcome"));
            testRoot = Path.Combine(Path.GetTempPath(), $"DivisionEngineWelcomeTest_{Guid.NewGuid():N}");

            try
            {
                PrepareRecentProjects();

                // The panel needs the application object for its stylesheet, the asset
                // loader and the icon fonts, exactly like the editor at startup.
                EditorProgram.BuildAvaloniaApp().SetupWithoutStarting();
                screen = new WelcomeScreen();
                host = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)),
                    Child = screen,
                };

                // The panel is templated and arranged only once it is in a window's visual
                // tree, so host it offscreen the way the other editor-chrome tests do. The
                // fixed-size frame is what the layout checks resize, not the window.
                frame = new Border
                {
                    Width = 1280,
                    Height = 720,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    Child = host,
                };
                Grid shell = new();
                shell.Children.Add(frame);
                window = new Window
                {
                    Width = 1920,
                    Height = 1080,
                    Content = shell,
                    Background = Brushes.Black,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    WindowDecorations = WindowDecorations.None,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Position = new PixelPoint(-20000, -20000),
                };
                window.Show();
                Pump();
                Resize(1280, 720);

                Check("the version comes from the build", VersionIsFromTheBuild);
                Check("the panel starts closed and opens on request", StartsClosedThenOpens);
                Check("the banner is the shipped screenshot", BannerIsLoaded);
                Check("the version chip shows the build version", VersionChipMatchesTheBuild);
                Check("the footer links point at the project pages", LinksPointAtTheProjectPages);
                Check("recent projects are listed", RecentProjectsAreListed);
                Check("a missing project stays listed but is marked", MissingProjectIsMarked);
                Check("the empty state replaces the list", EmptyStateReplacesTheList);
                Check("a recent-project row opens that project", RecentRowRaisesTheRequest);
                Check("a press inside the panel leaves it open", PressInsideKeepsThePanelOpen);
                Check("a press outside the panel closes it", PressOutsideClosesThePanel);
                Check("Escape closes the panel", EscapeClosesThePanel);
                Check("the panel stays centred and the overlay covers the window", PanelIsCentredAndCoversTheWindow);
                Check("the overlay darkens the editor only slightly", OverlayDarkensTheBackground);

                WriteScreenshots();
            }
            catch (Exception ex)
            {
                failed++;
                Console.Error.WriteLine($"welcometest: {ex}");
            }
            finally
            {
                Teardown();
            }

            Console.WriteLine();
            Console.WriteLine($"{{\"checks\":{passed + failed},\"passed\":{passed},\"failed\":{failed}}}");
            Console.WriteLine(failed == 0 ? "welcometest: PASS" : "welcometest: FAIL");

            DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
            return true;
        }

        private static bool VersionIsFromTheBuild()
        {
            string display = EditorVersion.Display;
            Console.WriteLine($"        editor version: {display}");

            string? informational = typeof(EditorVersion).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion;
            string expected = informational is null ? string.Empty : informational.Split('+')[0];

            bool shaped = display.Length > 0 && char.IsDigit(display[0]) && !display.Contains('+');
            bool matches = expected.Length == 0 || string.Equals(display, expected, StringComparison.Ordinal);
            if (!shaped) Console.WriteLine($"        '{display}' does not look like a version");
            if (!matches) Console.WriteLine($"        '{display}' does not match the assembly metadata '{expected}'");
            return shaped && matches;
        }

        private static bool StartsClosedThenOpens()
        {
            bool closed = !screen.IsOpen && !screen.IsVisible;
            if (!closed) Fail("the panel is visible before anything asked for it");

            screen.Open(recentProjects);
            // Controls only template themselves once they are visible and laid out, and
            // every check below inspects the real tree.
            Resize(1280, 720);
            bool open = screen.IsOpen && screen.IsVisible;
            if (!open) Fail("Open did not show the panel");
            return closed && open;
        }

        private static bool BannerIsLoaded()
        {
            Border? banner = screen.FindControl<Border>("BannerBorder");
            if (banner?.Background is not ImageBrush { Source: Bitmap bitmap })
                return Fail("the banner border has no image brush");

            PixelSize size = bitmap.PixelSize;
            Console.WriteLine($"        banner: {size.Width}x{size.Height}");

            if (size.Width < 640 || size.Height < 240)
                return Fail($"the banner bitmap is only {size.Width}x{size.Height}");
            if (size.Width <= size.Height)
                return Fail("the banner bitmap is not landscape");
            return true;
        }

        private static bool VersionChipMatchesTheBuild()
        {
            TextBlock? chip = screen.FindControl<TextBlock>("VersionText");
            if (chip is null) return Fail("the banner has no version text");
            if (!string.Equals(chip.Text, EditorVersion.Display, StringComparison.Ordinal))
                return Fail($"the chip reads '{chip.Text}', expected '{EditorVersion.Display}'");
            return true;
        }

        private static bool LinksPointAtTheProjectPages()
        {
            (string Name, string Expected)[] links =
            [
                ("RepositoryLink", EditorLinks.Repository),
                ("WikiLink", EditorLinks.Wiki),
                ("WebsiteLink", EditorLinks.Website),
            ];

            bool ok = true;
            foreach ((string name, string expected) in links)
            {
                Button? button = screen.FindControl<Button>(name);
                if (button is null)
                {
                    Fail($"the footer has no {name}");
                    ok = false;
                    continue;
                }

                string? url = button.Tag as string;
                if (!string.Equals(url, expected, StringComparison.Ordinal))
                {
                    Fail($"{name} points at '{url}', expected '{expected}'");
                    ok = false;
                }

                string label = string.Concat(FindDescendants<TextBlock>(button).Select(text => text.Text));
                Console.WriteLine($"        link: {label} -> {url}");
                if (label.Length == 0)
                {
                    Fail($"{name} has no visible label");
                    ok = false;
                }
            }

            // All three have to be distinct: a copy/paste slip would silently point the
            // wiki button at the repository.
            ok &= links.Select(link => (string?)screen.FindControl<Button>(link.Name)?.Tag)
                .Distinct(StringComparer.Ordinal).Count() == links.Length;
            return ok;
        }

        private static bool RecentProjectsAreListed()
        {
            screen.SetRecentProjects(recentProjects);
            Resize(1280, 720);
            StackPanel? list = screen.FindControl<StackPanel>("RecentList");
            if (list is null) return Fail("the panel has no recent-project list");

            List<Button> rows = [.. list.Children.OfType<Button>()];
            if (rows.Count != recentProjects.Count)
                return Fail($"{rows.Count} rows for {recentProjects.Count} recent projects");

            bool ok = true;
            for (int i = 0; i < recentProjects.Count; i++)
            {
                string expectedName = Path.GetFileName(recentProjects[i]);
                string actualName = FindDescendants<TextBlock>(rows[i]).FirstOrDefault()?.Text ?? string.Empty;
                if (!string.Equals(actualName, expectedName, StringComparison.Ordinal))
                {
                    Fail($"row {i} is '{actualName}', expected '{expectedName}'");
                    ok = false;
                }
            }

            if (!screen.RecentProjects.SequenceEqual(recentProjects))
            {
                Fail("the panel did not keep the order of the recent projects");
                ok = false;
            }

            return ok;
        }

        private static bool MissingProjectIsMarked()
        {
            StackPanel? list = screen.FindControl<StackPanel>("RecentList");
            if (list is null) return Fail("the panel has no recent-project list");

            List<Button> rows = [.. list.Children.OfType<Button>()];
            List<Button> missing = [.. rows.Where(row => row.Classes.Contains("missing"))];
            if (missing.Count != 1)
                return Fail($"{missing.Count} rows are marked missing, expected 1");
            if (!missing[0].Classes.Contains("welcome-recent-row"))
                return Fail("the missing row lost its base style class");
            if (ToolTip.GetTip(missing[0]) is not string tip || tip.Length == 0)
                return Fail("the missing row has no tooltip explaining why");

            Console.WriteLine($"        missing: {tip}");
            return true;
        }

        private static bool EmptyStateReplacesTheList()
        {
            StackPanel? list = screen.FindControl<StackPanel>("RecentList");
            StackPanel? empty = screen.FindControl<StackPanel>("RecentEmpty");
            ScrollViewer? scroll = screen.FindControl<ScrollViewer>("RecentScroll");
            if (list is null || empty is null || scroll is null) return Fail("the recent-project area is incomplete");

            screen.SetRecentProjects([]);
            bool emptyShown = empty.IsVisible && !scroll.IsVisible && list.Children.Count == 0;
            if (!emptyShown) Fail("an empty list did not show the empty state");

            screen.SetRecentProjects(recentProjects);
            Resize(1280, 720);
            bool restored = !empty.IsVisible && scroll.IsVisible && list.Children.Count == recentProjects.Count;
            if (!restored) Fail("the empty state survived setting recent projects again");
            return emptyShown && restored;
        }

        private static bool RecentRowRaisesTheRequest()
        {
            screen.Open(recentProjects);
            Resize(1280, 720);
            StackPanel? list = screen.FindControl<StackPanel>("RecentList");
            if (list?.Children.OfType<Button>().FirstOrDefault() is not { } row)
                return Fail("there is no recent-project row to click");

            string? requested = null;
            void OnRequested(string path) => requested = path;

            screen.RecentProjectRequested += OnRequested;
            try
            {
                row.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            finally
            {
                screen.RecentProjectRequested -= OnRequested;
            }

            if (!string.Equals(requested, recentProjects[0], StringComparison.Ordinal))
                return Fail($"clicking the first row requested '{requested}'");
            return true;
        }

        private static bool PressInsideKeepsThePanelOpen()
        {
            screen.Open(recentProjects);
            Resize(1280, 720);

            if (!TryGetPanelCentre(out Point centre)) return Fail("the panel could not be located");
            bool closed = screen.HandlePressAt(centre);

            if (closed) Fail("a press inside the panel closed it");
            if (!screen.IsOpen) Fail("the panel is closed after a press inside it");
            return !closed && screen.IsOpen;
        }

        private static bool PressOutsideClosesThePanel()
        {
            screen.Open(recentProjects);
            Resize(1280, 720);

            int dismissals = 0;
            void OnDismissed(object? sender, EventArgs e) => dismissals++;

            screen.Dismissed += OnDismissed;
            bool closed;
            try
            {
                // The panel is centred and only about 660px wide, so the overlay's corner
                // is outside it at any window size the editor can have.
                closed = screen.HandlePressAt(new Point(4, 4));
            }
            finally
            {
                screen.Dismissed -= OnDismissed;
            }

            if (!closed) Fail("a press outside the panel did not close it");
            if (screen.IsOpen) Fail("the panel is still open after a press outside it");
            if (dismissals != 1) Fail($"{dismissals} Dismissed events, expected 1");
            return closed && !screen.IsOpen && dismissals == 1;
        }

        private static bool EscapeClosesThePanel()
        {
            screen.Open(recentProjects);

            bool escaped = screen.HandleKey(Key.Escape);
            if (!escaped) return Fail("Escape did not close the panel");
            if (screen.IsOpen) return Fail("the panel is still open after Escape");

            // A second Escape on a closed panel is a no-op, not a second Dismissed event.
            bool again = screen.HandleKey(Key.Escape);
            if (again) return Fail("Escape on a closed panel reported a dismissal");
            return !again && !screen.IsOpen;
        }

        private static bool PanelIsCentredAndCoversTheWindow()
        {
            screen.Open(recentProjects);
            Resize(1280, 720);
            if (!TryGetPanelCentre(out Point small)) return Fail("the panel could not be located at 1280x720");

            Grid? root = screen.FindControl<Grid>("OverlayRoot");
            bool covers = root is not null
                && Math.Abs(root.Bounds.Width - 1280) <= 1
                && Math.Abs(root.Bounds.Height - 720) <= 1;
            if (!covers) Fail("the overlay does not cover the whole window, so clicks outside the panel would miss it");

            Resize(1600, 900);
            if (!TryGetPanelCentre(out Point large)) return Fail("the panel could not be located at 1600x900");

            bool first = Math.Abs(small.X - 640) <= 2 && Math.Abs(small.Y - 360) <= 2;
            bool second = Math.Abs(large.X - 800) <= 2 && Math.Abs(large.Y - 450) <= 2;
            if (!first || !second)
                Fail($"panel centres were ({small.X:F1},{small.Y:F1}) and ({large.X:F1},{large.Y:F1})");

            // Restore the size the screenshots use.
            Resize(1280, 720);
            return covers && first && second;
        }

        private static bool OverlayDarkensTheBackground()
        {
            Resize(1280, 720);
            screen.Open(recentProjects);

            // The design value lives in Styles/WelcomeScreen.axaml; read it back so this
            // check measures what the panel actually paints rather than a copy of it.
            if (screen.FindControl<Grid>("OverlayRoot")?.Background is not ISolidColorBrush scrim)
                return Fail("the overlay has no solid scrim brush");
            int alpha = scrim.Color.A;
            bool slight = alpha is >= 32 and <= 96;
            if (!slight) Fail($"the scrim is {alpha / 255.0:P0} black, which is not a slight darkening");

            // Put a known white backdrop under the overlay so the dimming can be measured
            // instead of eyeballed, then put the editor-grey backdrop back.
            IBrush original = host.Background!;
            host.Background = Brushes.White;
            SKColor corner;
            try
            {
                using RenderTargetBitmap bitmap = new(new PixelSize(1280, 720), new Vector(96, 96));
                bitmap.Render(host);
                corner = DecodePixel(bitmap, 4, 4);
            }
            finally
            {
                host.Background = original;
                Pump();
            }

            // Allow for rounding and any colour-space conversion inside the render target.
            int expected = (int)Math.Round(255 * (1 - alpha / 255.0));
            bool dimmed = Math.Abs(corner.Red - expected) <= 6
                && Math.Abs(corner.Green - expected) <= 6
                && Math.Abs(corner.Blue - expected) <= 6;
            Console.WriteLine($"        scrim: {alpha / 255.0:P0} black; white under it renders " +
                $"#{corner.Red:X2}{corner.Green:X2}{corner.Blue:X2} (expected around {expected})");
            if (!dimmed) Fail("the overlay does not darken the editor by the expected amount");
            return slight && dimmed;
        }

        private static void WriteScreenshots()
        {
            Directory.CreateDirectory(artifactDirectory);
            screen.SetRecentProjects(recentProjects);
            screen.Open(recentProjects);

            string defaultPath = Path.Combine(artifactDirectory, "welcome.png");
            Render(1280, 720, defaultPath);

            string smallPath = Path.Combine(artifactDirectory, "welcome-small-window.png");
            Render(760, 420, smallPath);

            screen.SetRecentProjects([]);
            string emptyPath = Path.Combine(artifactDirectory, "welcome-no-recent-projects.png");
            Render(1280, 720, emptyPath);

            screen.SetRecentProjects(recentProjects);
            Console.WriteLine($"        screenshots -> {defaultPath}, {smallPath}, {emptyPath}");
        }

        private static void PrepareRecentProjects()
        {
            Directory.CreateDirectory(testRoot);

            string terrain = Path.Combine(testRoot, "TerrainDemo");
            string racer = Path.Combine(testRoot, "Racer Alpha");
            Directory.CreateDirectory(terrain);
            Directory.CreateDirectory(racer);

            recentProjects.Add(terrain);
            recentProjects.Add(racer);
            // Never created: a project the user moved or deleted after opening it.
            recentProjects.Add(Path.Combine(testRoot, "Archived", "MovedProject"));
        }

        #region helpers

        private static bool TryGetPanelCentre(out Point centre)
        {
            centre = default;
            Border? panel = screen.FindControl<Border>("WelcomePanel");
            Grid? root = screen.FindControl<Grid>("OverlayRoot");
            if (panel is null || root is null) return false;

            if (panel.TranslatePoint(new Point(panel.Bounds.Width / 2, panel.Bounds.Height / 2), root)
                is not Point point) return false;

            centre = point;
            return true;
        }

        private static void Check(string name, Func<bool> check)
        {
            try
            {
                if (check())
                {
                    passed++;
                    Console.WriteLine($"  PASS  {name}");
                }
                else
                {
                    failed++;
                    Console.WriteLine($"  FAIL  {name}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  FAIL  {name} ({ex.GetType().Name}: {ex.Message})");
            }
        }

        private static bool Fail(string detail)
        {
            Console.WriteLine($"        {detail}");
            return false;
        }

        private static void Pump()
        {
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
            Dispatcher.UIThread.RunJobs();
        }

        /// <summary>
        /// Sizes the viewport the panel lives in. The welcome panel is laid out against its
        /// container, so this is what a user shrinking or maximising the editor does to it.
        /// </summary>
        private static void Resize(double width, double height)
        {
            frame.Width = width;
            frame.Height = height;
            host.Measure(new Size(width, height));
            host.Arrange(new Rect(0, 0, width, height));
            Pump();
        }

        private static void Render(double width, double height, string path)
        {
            Resize(width, height);

            using RenderTargetBitmap bitmap = new(
                new PixelSize((int)Math.Ceiling(width), (int)Math.Ceiling(height)), new Vector(96, 96));
            bitmap.Render(host);

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            using FileStream stream = File.Create(path);
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        }

        private static SKColor DecodePixel(RenderTargetBitmap bitmap, int x, int y)
        {
            using MemoryStream stream = new();
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
            stream.Position = 0;
            using SKBitmap decoded = SKBitmap.Decode(stream)
                ?? throw new InvalidOperationException("the rendered overlay did not encode");
            return decoded.GetPixel(x, y);
        }

        private static List<T> FindDescendants<T>(Control root) where T : Control
        {
            List<T> found = [];
            void Walk(Control control)
            {
                if (control is T match) found.Add(match);
                foreach (Control child in control.GetVisualChildren().OfType<Control>()) Walk(child);
            }

            Walk(root);
            return found;
        }

        private static void Teardown()
        {
            window?.Close();

            try
            {
                if (Directory.Exists(testRoot)) Directory.Delete(testRoot, recursive: true);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"welcometest: could not delete '{testRoot}': {ex.Message}");
            }
        }

        private static string GetString(string[] args, string name, string fallback)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
        }

        #endregion
    }
}
