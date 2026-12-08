//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using DivisionEngine.Nodes;
using DivisionEngine.Nodes.Sdf;
using System;

namespace DivisionEngine.Editor.ViewModels
{
    /// <summary>
    /// Node view that renders a small ray-marched preview of the signed distance field
    /// feeding any node with an SDF input, such as the geometry output. This is the reference implementation for
    /// custom node visualisations: derive from <see cref="NodeViewModel"/>, override
    /// <see cref="NodeViewModel.ContentHeight"/> and <see cref="NodeViewModel.DrawContent"/>.
    /// </summary>
    public sealed class ShapePreviewNodeViewModel : NodeViewModel
    {
        private const int PreviewWidth = 144;
        private const int PreviewHeight = 88;

        private WriteableBitmap? preview;
        private bool previewDirty = true;
        private string? previewError;
        private string previewDescription = "SDF";

        /// <summary>
        /// Creates the preview node view.
        /// </summary>
        /// <param name="model">Model node.</param>
        /// <param name="editor">Owning editor.</param>
        public ShapePreviewNodeViewModel(Node model, NodeEditorWindowViewModel editor) : base(model, editor)
        {
            Editor.NodeValueChanged += OnNodeValueChanged;
            Editor.GraphStructureChanged += OnGraphStructureChanged;
        }

        /// <inheritdoc />
        public override double ContentHeight => 156;

        /// <summary>The preview is a full-bleed image: no body-colour strip below it.</summary>
        public override double ContentBottomPadding => 0;

        private void OnNodeValueChanged(object? sender, NodeViewModel node) => previewDirty = true;

        private void OnGraphStructureChanged(object? sender, EventArgs e) => previewDirty = true;

        /// <inheritdoc />
        public override void DrawContent(NodeContentDrawContext context)
        {
            Rect bounds = context.Bounds;
            if (bounds.Width < 8 || bounds.Height < 8) return;

            if (previewDirty)
            {
                RebuildPreview();
                previewDirty = false;
            }

            Rect imageBounds = bounds;
            if (preview is not null)
            {
                context.Context.DrawImage(preview, imageBounds);
            }
            else
            {
                context.Context.DrawRectangle(NodeEditorTheme.FieldBackground, null, imageBounds, 4, 4);
                string message = previewError ?? "Connect an SDF shape";
                FormattedText text = context.CreateText(message, 10.5, NodeEditorTheme.TextDim,
                    Math.Max(20, imageBounds.Width - 16));
                context.Context.DrawText(text, new Point(
                    imageBounds.X + (imageBounds.Width - text.Width) / 2,
                    imageBounds.Y + (imageBounds.Height - text.Height) / 2));
            }

            double labelSize = 9.5 * context.Zoom;
            if (labelSize >= 6 && previewDescription.Length > 0)
            {
                FormattedText label = context.CreateText(previewDescription, 9.5,
                    NodeEditorTheme.TextSecondary, Math.Max(20, imageBounds.Width - 16));
                Rect labelBackground = new(imageBounds.X + 4 * context.Zoom,
                    imageBounds.Bottom - label.Height - 8 * context.Zoom,
                    Math.Min(imageBounds.Width - 8 * context.Zoom, label.Width + 8 * context.Zoom),
                    label.Height + 2 * context.Zoom);
                context.Context.DrawRectangle(new SolidColorBrush(Color.FromArgb(170, 16, 18, 21)),
                    null, labelBackground, 2, 2);
                context.Context.DrawText(label, new Point(labelBackground.X + 4 * context.Zoom,
                    labelBackground.Y + context.Zoom));
            }
        }

        private void RebuildPreview()
        {
            previewError = null;
            previewDescription = "SDF";
            NodePort? input = Model.FindPort("SDF", NodePortDirection.Input);
            string? error = null;
            if (input is null || !Editor.Graph.TryEvaluateInput(input, out object? value, out error))
            {
                previewError = error ?? "Connect an SDF shape";
                DisposePreview();
                return;
            }

            if (value is not SdfShape shape)
            {
                previewError = "No SDF shape connected";
                DisposePreview();
                return;
            }

            previewDescription = shape.Description;
            byte[] pixels = GeometryPreviewRenderer.RenderShape(shape, PreviewWidth, PreviewHeight);
            preview = GeometryPreviewRenderer.CreateBitmap(pixels, PreviewWidth, PreviewHeight);
        }

        private void DisposePreview()
        {
            preview?.Dispose();
            preview = null;
        }

        /// <inheritdoc />
        public override void Dispose()
        {
            Editor.NodeValueChanged -= OnNodeValueChanged;
            Editor.GraphStructureChanged -= OnGraphStructureChanged;
            DisposePreview();
            base.Dispose();
        }
    }
}
