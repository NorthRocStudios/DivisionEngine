//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using DivisionEngine.Editor.Windowing;
using System;
using System.Threading.Tasks;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// A borderless, chrome-free image viewer used by the Properties window's texture
    /// thumbnails. The window is exactly the size of the scaled texture, so only the
    /// image is visible. Click anywhere or press Escape to close it.
    /// </summary>
    public sealed class TexturePreviewWindow : Window
    {
        private readonly ScaleTransform popScale = new(0.92, 0.92);

        /// <summary>Creates the preview window for a texture and an optional owner.</summary>
        public TexturePreviewWindow(Bitmap bitmap, string title, Window? owner)
        {
            Title = string.IsNullOrWhiteSpace(title) ? "Texture Preview" : title;
            WindowDecorations = WindowDecorations.None;
            CanResize = false;
            ShowInTaskbar = false;
            Background = Brushes.Transparent;
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
            WindowStartupLocation = owner != null
                ? WindowStartupLocation.CenterOwner
                : WindowStartupLocation.CenterScreen;
            Topmost = owner != null;

            (double width, double height) = FitToScreen(bitmap, owner);
            Width = width;
            Height = height;
            Opacity = 0;

            Image image = new()
            {
                Source = bitmap,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                RenderTransform = popScale,
                RenderTransformOrigin = RelativePoint.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            image.PointerPressed += (_, e) =>
            {
                e.Handled = true;
                Close();
            };

            Content = image;
            KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) Close();
            };
            Opened += (_, _) =>
            {
                _ = DockAnimations.FadeWindowAsync(this, 0, 1, 150);
                _ = PopAsync();
            };
        }

        private async Task PopAsync()
        {
            Animation animation = new()
            {
                Duration = TimeSpan.FromMilliseconds(170),
                Easing = new BackEaseOut(),
                FillMode = FillMode.Forward,
                Children =
                {
                    new KeyFrame
                    {
                        Cue = new Cue(0),
                        Setters =
                        {
                            new Setter(ScaleTransform.ScaleXProperty, 0.92),
                            new Setter(ScaleTransform.ScaleYProperty, 0.92),
                        },
                    },
                    new KeyFrame
                    {
                        Cue = new Cue(1),
                        Setters =
                        {
                            new Setter(ScaleTransform.ScaleXProperty, 1d),
                            new Setter(ScaleTransform.ScaleYProperty, 1d),
                        },
                    },
                },
            };

            try
            {
                await animation.RunAsync(popScale);
            }
            catch
            {
                // The window can be closed while the pop is still running.
            }
            finally
            {
                // An interrupted animation must never leave the image permanently shrunk.
                popScale.ScaleX = 1;
                popScale.ScaleY = 1;
            }
        }

        private static (double Width, double Height) FitToScreen(Bitmap bitmap, Window? owner)
        {
            double pixelWidth = Math.Max(1, bitmap.PixelSize.Width);
            double pixelHeight = Math.Max(1, bitmap.PixelSize.Height);

            double maxWidth = 1100;
            double maxHeight = 800;
            if (owner != null)
            {
                Screen? screen = owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary;
                if (screen != null)
                {
                    maxWidth = screen.WorkingArea.Width / screen.Scaling * 0.84;
                    maxHeight = screen.WorkingArea.Height / screen.Scaling * 0.84;
                }
            }

            double scale = Math.Min(maxWidth / pixelWidth, maxHeight / pixelHeight);
            return (Math.Max(240, pixelWidth * scale), Math.Max(180, pixelHeight * scale));
        }
    }
}
