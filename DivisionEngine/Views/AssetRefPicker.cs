//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using DivisionEngine.Projects.Assets;
using Material.Icons;
using Material.Icons.Avalonia;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Searchable asset chooser for an AssetRef field. It uses a Flyout only as a host and
    /// draws its own borderless dark surface, lazy-loads small texture thumbnails only when
    /// the chooser opens (and only for rows that are visible), and shows type icons for
    /// other assets.
    /// </summary>
    internal sealed class AssetRefPicker
    {
        private const double ThumbnailSize = 30;
        private const int ThumbnailDecodeWidth = 40;

        // Thumbnails live for the editor session; they are tiny and reused by every
        // AssetRef field pointing at the same asset.
        private static readonly Dictionary<string, Bitmap?> thumbnailCache = [];
        private static readonly object thumbnailLock = new();
        private static readonly SemaphoreSlim thumbnailGate = new(1, 1);

        private readonly AssetType expectedType;
        private readonly Func<string?> currentId;
        private readonly Action<AssetMetadata?> onSelected;
        private readonly Control target;
        private readonly Flyout flyout;
        private readonly TextBox searchBox;
        private readonly StackPanel rowsPanel;
        private readonly TextBlock emptyLabel;
        private readonly List<AssetRow> rows = [];
        private CancellationTokenSource? loadCancellation;
        private long closedAt;

        /// <summary>Creates a chooser anchored to an AssetRef field.</summary>
        public AssetRefPicker(Control target, AssetType expectedType,
            Func<string?> currentId, Action<AssetMetadata?> onSelected)
        {
            this.expectedType = expectedType;
            this.currentId = currentId;
            this.onSelected = onSelected;
            this.target = target;

            searchBox = new TextBox
            {
                PlaceholderText = "Search assets...",
                FontSize = 12,
                Foreground = EditorColor.FromRGB(224, 224, 224),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                VerticalContentAlignment = VerticalAlignment.Center,
                CaretBrush = EditorColor.FromRGB(0, 198, 210),
            };
            searchBox.TextChanged += (_, _) => FilterRows();
            searchBox.KeyDown += OnSearchKeyDown;

            DockPanel searchRow = new()
            {
                Height = 34,
                LastChildFill = true,
            };
            MaterialIcon searchIcon = new()
            {
                Kind = MaterialIconKind.Search,
                Width = 14,
                Height = 14,
                Margin = new Thickness(10, 0, 8, 0),
                Foreground = EditorColor.FromRGB(128, 128, 128),
                VerticalAlignment = VerticalAlignment.Center,
            };
            DockPanel.SetDock(searchIcon, Dock.Left);
            searchRow.Children.Add(searchIcon);
            searchRow.Children.Add(searchBox);

            Border searchSurface = new()
            {
                Height = 34,
                Background = EditorColor.FromRGB(24, 24, 24),
                Child = searchRow,
            };

            rowsPanel = new StackPanel { Spacing = 1, Margin = new Thickness(3) };
            ScrollViewer list = new()
            {
                Content = rowsPanel,
                MaxHeight = 330,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };

            emptyLabel = new TextBlock
            {
                Text = "No matching assets",
                FontSize = 11,
                Foreground = EditorColor.FromRGB(130, 130, 130),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 14, 0, 16),
                IsVisible = false,
            };

            Grid listHost = new();
            listHost.Children.Add(list);
            listHost.Children.Add(emptyLabel);

            DockPanel body = new() { LastChildFill = true };
            Border separator = new()
            {
                Height = 1,
                Background = EditorColor.FromRGB(40, 40, 40),
            };
            DockPanel.SetDock(searchSurface, Dock.Top);
            body.Children.Add(searchSurface);
            DockPanel.SetDock(separator, Dock.Top);
            body.Children.Add(separator);
            body.Children.Add(listHost);

            Border surface = new()
            {
                Width = 320,
                MaxHeight = 430,
                Background = EditorColor.FromRGB(18, 18, 18),
                BorderBrush = EditorColor.FromRGB(68, 68, 68),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Child = body,
            };

            flyout = new Flyout
            {
                Content = surface,
                Placement = PlacementMode.BottomEdgeAlignedRight,
                ShowMode = FlyoutShowMode.TransientWithDismissOnPointerMoveAway,
            };
            flyout.FlyoutPresenterClasses.Add("asset-picker");
            flyout.Opened += OnPopupOpened;
            flyout.Closed += OnPopupClosed;
        }

        /// <summary>Opens the chooser, or closes it when it is already open.</summary>
        public void Toggle()
        {
            if (flyout.IsOpen)
            {
                flyout.Hide();
                return;
            }

            // Clicking the anchor while the popup is open first light-dismisses the
            // popup and then raises Click. Do not immediately reopen in that case.
            if (Environment.TickCount64 - closedAt < 160) return;

            Open();
        }

        /// <summary>Closes the chooser and cancels any pending thumbnail work.</summary>
        public void Close()
        {
            flyout.Hide();
            CancelLoads();
        }

        private void Open()
        {
            loadCancellation = new CancellationTokenSource();
            BuildRows();
            searchBox.Text = string.Empty;
            FilterRows();
            flyout.ShowAt(target);
        }

        private void OnPopupOpened(object? sender, EventArgs e)
        {
            searchBox.Focus();
            EnsureVisibleThumbnails();
        }

        private void OnPopupClosed(object? sender, EventArgs e)
        {
            closedAt = Environment.TickCount64;
            CancelLoads();
        }

        private void OnSearchKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                AssetRow? first = rows.FirstOrDefault(row => row.Container.IsVisible);
                first?.Choose();
                e.Handled = true;
            }
        }

        private void BuildRows()
        {
            rows.Clear();
            rowsPanel.Children.Clear();

            string? selectedId = currentId();
            AddRow(null, "None", "Clear this reference", selectedId == null || selectedId.Length == 0);

            IEnumerable<AssetMetadata> assets = expectedType == AssetType.None
                ? AssetDatabase.AllAssetsByID.Values
                : AssetDatabase.GetAssetsByType(expectedType);

            foreach (AssetMetadata asset in assets
                         .Where(asset => asset != null)
                         .OrderBy(asset => asset.FileName, StringComparer.OrdinalIgnoreCase))
            {
                string name = Path.GetFileNameWithoutExtension(asset.FileName);
                string detail = string.IsNullOrWhiteSpace(asset.RelativePath)
                    ? asset.Type.ToString()
                    : asset.RelativePath;
                AddRow(asset, name, detail, string.Equals(asset.ID, selectedId, StringComparison.Ordinal));
            }
        }

        private void AddRow(AssetMetadata? asset, string name, string detail, bool selected)
        {
            Grid thumbnailHost = new()
            {
                Width = ThumbnailSize,
                Height = ThumbnailSize,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Border thumbnailFrame = new()
            {
                Width = ThumbnailSize,
                Height = ThumbnailSize,
                Background = EditorColor.FromRGB(12, 12, 12),
                BorderBrush = EditorColor.FromRGB(42, 42, 42),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                ClipToBounds = true,
                Child = thumbnailHost,
            };

            Image? thumbnail = null;
            MaterialIcon? placeholder = null;
            if (asset is { Type: AssetType.Texture })
            {
                placeholder = new MaterialIcon
                {
                    Kind = MaterialIconKind.Image,
                    Width = 14,
                    Height = 14,
                    Foreground = EditorColor.FromRGB(82, 82, 82),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                thumbnail = new Image
                {
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    IsVisible = false,
                };
                thumbnailHost.Children.Add(placeholder);
                thumbnailHost.Children.Add(thumbnail);
            }
            else if (asset == null)
            {
                thumbnailHost.Children.Add(new MaterialIcon
                {
                    Kind = MaterialIconKind.Close,
                    Width = 14,
                    Height = 14,
                    Foreground = EditorColor.FromRGB(128, 128, 128),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            else
            {
                MaterialIcon icon = EditorUI.CreateAssetTypeIcon(asset.Type, 16);
                icon.HorizontalAlignment = HorizontalAlignment.Center;
                icon.VerticalAlignment = VerticalAlignment.Center;
                thumbnailHost.Children.Add(icon);
            }

            TextBlock nameText = new()
            {
                Text = name,
                FontSize = 12,
                Foreground = selected ? Brushes.White : EditorColor.FromRGB(210, 210, 210),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            TextBlock detailText = new()
            {
                Text = detail,
                FontSize = 10,
                Foreground = EditorColor.FromRGB(120, 120, 120),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            StackPanel textStack = new()
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 4, 0),
                Children = { nameText, detailText },
            };

            MaterialIcon check = new()
            {
                Kind = MaterialIconKind.Check,
                Width = 14,
                Height = 14,
                Foreground = EditorColor.FromRGB(0, 198, 210),
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = selected,
            };

            Grid content = new()
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Auto),
                },
            };
            content.Children.Add(thumbnailFrame);
            Grid.SetColumn(textStack, 1);
            content.Children.Add(textStack);
            Grid.SetColumn(check, 2);
            content.Children.Add(check);

            Button row = new()
            {
                Content = content,
                Background = selected ? EditorColor.FromRGB(32, 32, 32) : Brushes.Transparent,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 3),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            IBrush normalBackground = row.Background ?? Brushes.Transparent;
            row.PointerEntered += (_, _) => row.Background = EditorColor.FromRGB(30, 30, 30);
            row.PointerExited += (_, _) => row.Background = normalBackground;

            AssetRow assetRow = new(asset, row, thumbnail, placeholder,
                $"{name} {detail} {asset?.Type}".ToLowerInvariant(),
                () =>
                {
                    onSelected(asset);
                    Close();
                });
            row.Click += (_, _) => assetRow.Choose();
            rowsPanel.Children.Add(row);
            rows.Add(assetRow);
        }

        private void FilterRows()
        {
            string query = searchBox.Text?.Trim().ToLowerInvariant() ?? string.Empty;
            int visible = 0;
            foreach (AssetRow row in rows)
            {
                bool match = query.Length == 0 || row.SearchText.Contains(query, StringComparison.Ordinal);
                row.Container.IsVisible = match;
                if (match) visible++;
            }

            emptyLabel.IsVisible = visible == 0;
            EnsureVisibleThumbnails();
        }

        private void EnsureVisibleThumbnails()
        {
            if (loadCancellation == null) return;
            CancellationToken token = loadCancellation.Token;

            foreach (AssetRow row in rows)
            {
                if (!row.Container.IsVisible || row.ThumbnailRequested) continue;
                if (row.Asset is not { Type: AssetType.Texture } || row.Thumbnail == null) continue;
                row.ThumbnailRequested = true;
                _ = LoadThumbnailAsync(row, token);
            }
        }

        private async Task LoadThumbnailAsync(AssetRow row, CancellationToken token)
        {
            if (row.Asset == null || row.Thumbnail == null) return;

            string key = $"{row.Asset.ID}|{row.Asset.LastModified.Ticks}";
            if (TryGetCachedThumbnail(key, out Bitmap? cached))
            {
                ApplyThumbnail(row, cached);
                return;
            }

            string? path = AssetDatabase.GetAssetFullPath(row.Asset.ID);
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

            try
            {
                await thumbnailGate.WaitAsync(token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                if (token.IsCancellationRequested) return;
                if (TryGetCachedThumbnail(key, out cached))
                {
                    ApplyThumbnail(row, cached);
                    return;
                }

                Bitmap? bitmap = await Task.Run(() =>
                {
                    using FileStream stream = File.OpenRead(path);
                    return Bitmap.DecodeToWidth(stream, ThumbnailDecodeWidth,
                        BitmapInterpolationMode.HighQuality);
                }, token).ConfigureAwait(true);

                if (bitmap != null)
                {
                    lock (thumbnailLock) thumbnailCache[key] = bitmap;
                    if (!token.IsCancellationRequested) ApplyThumbnail(row, bitmap);
                }
            }
            catch (OperationCanceledException)
            {
                // The chooser closed while the thumbnail was decoding.
            }
            catch (Exception ex)
            {
                Debug.Warning($"Could not load thumbnail for asset '{row.Asset.FileName}': {ex.Message}");
            }
            finally
            {
                thumbnailGate.Release();
            }
        }

        private void ApplyThumbnail(AssetRow row, Bitmap? bitmap)
        {
            if (bitmap == null || !rows.Contains(row) || row.Thumbnail == null) return;
            row.Thumbnail.Source = bitmap;
            row.Thumbnail.IsVisible = true;
            if (row.Placeholder != null) row.Placeholder.IsVisible = false;
        }

        private static bool TryGetCachedThumbnail(string key, out Bitmap? bitmap)
        {
            lock (thumbnailLock) return thumbnailCache.TryGetValue(key, out bitmap);
        }

        private void CancelLoads()
        {
            if (loadCancellation == null) return;
            loadCancellation.Cancel();
            loadCancellation.Dispose();
            loadCancellation = null;
        }

        private sealed class AssetRow
        {
            public AssetRow(AssetMetadata? asset, Button container, Image? thumbnail,
                MaterialIcon? placeholder, string searchText, Action choose)
            {
                Asset = asset;
                Container = container;
                Thumbnail = thumbnail;
                Placeholder = placeholder;
                SearchText = searchText;
                Choose = choose;
            }

            public AssetMetadata? Asset { get; }

            public Button Container { get; }

            public Image? Thumbnail { get; }

            public MaterialIcon? Placeholder { get; }

            public string SearchText { get; }

            public Action Choose { get; }

            public bool ThumbnailRequested { get; set; }
        }
    }
}
