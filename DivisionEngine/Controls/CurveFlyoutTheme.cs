//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Bare presenter theme for editor flyouts that supply their own card. The stock
    /// FlyoutPresenter adds a themed background, padding and a ScrollViewer around its
    /// content; this theme removes all of that so the card fills the popup exactly and can
    /// never grow a scrollbar.
    /// </summary>
    internal static class CurveFlyoutTheme
    {
        /// <summary>ControlTheme for a chrome-free FlyoutPresenter.</summary>
        public static ControlTheme PresenterTheme { get; } = CreatePresenterTheme();

        private static ControlTheme CreatePresenterTheme()
        {
            ControlTheme theme = new(typeof(FlyoutPresenter));
            theme.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent));
            theme.Setters.Add(new Setter(TemplatedControl.BorderBrushProperty, Brushes.Transparent));
            theme.Setters.Add(new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)));
            theme.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(0)));
            theme.Setters.Add(new Setter(Layoutable.MaxWidthProperty, double.PositiveInfinity));
            theme.Setters.Add(new Setter(Layoutable.MaxHeightProperty, double.PositiveInfinity));
            theme.Setters.Add(new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            theme.Setters.Add(new Setter(ContentControl.VerticalContentAlignmentProperty, VerticalAlignment.Stretch));
            theme.Setters.Add(new Setter(TemplatedControl.TemplateProperty,
                new FuncControlTemplate<FlyoutPresenter>((presenter, _) =>
                {
                    ContentPresenter content = new()
                    {
                        Name = "PART_ContentPresenter",
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        VerticalAlignment = VerticalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        VerticalContentAlignment = VerticalAlignment.Stretch,
                    };
                    content.Bind(ContentControl.ContentProperty,
                        presenter.GetObservable(ContentControl.ContentProperty));
                    content.Bind(ContentControl.ContentTemplateProperty,
                        presenter.GetObservable(ContentControl.ContentTemplateProperty));
                    content.Bind(ContentControl.HorizontalContentAlignmentProperty,
                        presenter.GetObservable(ContentControl.HorizontalContentAlignmentProperty));
                    content.Bind(ContentControl.VerticalContentAlignmentProperty,
                        presenter.GetObservable(ContentControl.VerticalContentAlignmentProperty));
                    return content;
                })));
            return theme;
        }
    }
}
