//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Media.Imaging;
using DivisionEngine.Dsdf;
using DivisionEngine.Nodes;
using DivisionEngine.Nodes.Geometry;
using DivisionEngine.Nodes.Sdf;
using Material.Icons;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DivisionEngine.Editor.ViewModels
{
    /// <summary>
    /// The Geometry Editor: the node editor window for building SDF shapes. Geometry
    /// operators map one to one to DSDF format opcodes, so a graph can be opened from a
    /// <c>.dsdf</c> file, edited with the shared node canvas, exported back to a portable
    /// asset, and previewed with a software raymarcher in the same window.
    /// </summary>
    /// <remarks>
    /// The editor deliberately keeps the working document in the native node-graph form:
    /// numeric nodes (math, constants) can feed parameter ports and are baked into
    /// constants on export, while the <c>.dsdf</c> asset stays a pure, portable,
    /// spec-shaped description of the shape.
    /// </remarks>
    public sealed class GeometryEditorViewModel : NodeEditorWindowViewModel
    {
        private const int PreviewWidth = 304;
        private const int PreviewHeight = 228;
        private const int FastPreviewWidth = 152;
        private const int FastPreviewHeight = 114;
        private const int PreviewDebounceMilliseconds = 70;
        private const int PreviewRefineDelayMilliseconds = 160;

        /// <summary>
        /// Upper bound on the GPU preview target so a high-DPI or expanded side panel
        /// cannot make orbit rendering hitch. At the normal 320px side panel the surface
        /// is about 300x250 CSS pixels, rendered at 2x (about 600x500) for a crisp
        /// downscale.
        /// </summary>
        private const double PreviewPixelBudget = 600_000;

        private CancellationTokenSource? previewCancellation;
        private GeometryPreviewCamera camera = new()
        {
            Target = new float3(0f, 0.22f, 0f),
            Yaw = 0.65f,
            Pitch = 0.34f,
            Distance = 3.6f,
        };
        private DsdfBounds? bounds;
        private List<DsdfMaterial> materials = [];
        private bool viewAttached;
        private int previewGeneration;

        // GPU preview loop state. The flattened program is cached across camera moves;
        // graph edits rebuild it once and then every frame is just uniforms + dispatch.
        private int previewRenderWidth = 600;
        private int previewRenderHeight = 500;
        private DsdfPreviewProgram? gpuProgram;
        private string gpuPreviewStatus = string.Empty;
        private bool previewFrameDirty;
        private bool previewGraphDirty = true;
        private bool previewLoopRunning;
        private bool gpuRenderingDisabled;

        /// <summary>Creates the Geometry Editor with a starter graph.</summary>
        public GeometryEditorViewModel() : base("Geometry Graph", MaterialIconKind.GraphOutline)
        {
            Title = "Geometry Editor";
            ShowPreviewPane = true;
            PreviewTitle = "Shape Preview";
            BuildStarterGraph();
            GraphStructureChanged += (_, _) => RequestPreviewRefresh();
            NodeValueChanged += (_, _) => RequestPreviewRefresh();
        }

        /// <inheritdoc />
        public override bool HasDocumentTransfer => true;

        /// <inheritdoc />
        public override string DocumentImportLabel => "Import .dsdf";

        /// <inheritdoc />
        public override string DocumentExportLabel => "Export .dsdf";

        /// <inheritdoc />
        public override void OnViewAttached()
        {
            if (viewAttached) return;
            viewAttached = true;
            // The first fit has to wait for the dock layout to measure the canvas;
            // otherwise the graph is framed against the pre-layout viewport and opens
            // at an unreadable zoom.
            RequestFrameAfterLayout();
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                FrameAll();
                RequestPreviewRefresh();
            }, Avalonia.Threading.DispatcherPriority.Background);
            _ = WarmUpComputePreviewAsync();

            // The dock host may only hand the canvas its final measured size after the
            // first layout and render passes. A short one-shot timer re-frames once the
            // window has settled so the graph opens readable rather than at the tiny
            // pre-layout zoom.
            Avalonia.Threading.DispatcherTimer settleTimer = new()
            {
                Interval = TimeSpan.FromMilliseconds(350),
            };
            settleTimer.Tick += (_, _) =>
            {
                settleTimer.Stop();
                FrameAll();
                StatusText = "Right-click or press Space to add a geometry node. Import/export a .dsdf file from the toolbar.";
                RequestPreviewRefresh();
            };
            settleTimer.Start();
        }

        private async Task WarmUpComputePreviewAsync()
        {
            bool ready = await DsdfComputePreview.WarmUpAsync();
            if (!ready || !viewAttached) return;
            gpuRenderingDisabled = false;
            previewGraphDirty = true;
            StartGpuPreview();
        }

        /// <inheritdoc />
        public override void OnPreviewSizeChanged(double width, double height, double renderScaling)
        {
            if (width < 16 || height < 16) return;

            // Render above the on-screen pixel size and let the Image control downscale
            // with high-quality filtering. That removes the fixed 304x228 upscale the
            // old preview used, and the GPU can afford the extra pixels.
            double displayWidth = width * Math.Max(1.0, renderScaling);
            double displayHeight = height * Math.Max(1.0, renderScaling);
            double supersample = 2.0;
            while (supersample > 1.0 &&
                   displayWidth * displayHeight * supersample * supersample > PreviewPixelBudget)
                supersample -= 0.25;

            int targetWidth = Math.Clamp((int)Math.Round(displayWidth * supersample), 256, 1600);
            int targetHeight = Math.Clamp((int)Math.Round(displayHeight * supersample), 192, 1200);
            if (targetWidth == previewRenderWidth && targetHeight == previewRenderHeight) return;

            previewRenderWidth = targetWidth;
            previewRenderHeight = targetHeight;
            if (viewAttached) RequestPreviewCameraChanged();
        }

        /// <inheritdoc />
        public override bool ImportDocument(string path)
        {
            try
            {
                DsdfReadResult result = DsdfReader.ReadFile(path);
                DsdfImportResult imported = DsdfGraphConverter.Import(result.Document);
                materials = [.. result.Document.Materials.Select(CloneMaterial)];
                bounds = result.Document.Bounds;
                SetGraphModel(imported.Graph, markDirty: false, resetHistory: true);
                GraphName = string.IsNullOrWhiteSpace(result.Document.Metadata.Name)
                    ? System.IO.Path.GetFileNameWithoutExtension(path)
                    : result.Document.Metadata.Name;
                Title = string.IsNullOrWhiteSpace(GraphName) ? "Geometry Editor" : GraphName;
                camera = CameraForBounds(bounds);
                IsDirty = false;
                string noun = imported.Graph.Nodes.Count == 1 ? "node" : "nodes";
                string warning = imported.Warnings.Count == 0
                    ? string.Empty
                    : $" · {imported.Warnings.Count} warning{(imported.Warnings.Count == 1 ? "" : "s")}: " +
                      imported.Warnings[0];
                StatusText = $"Imported {System.IO.Path.GetFileName(path)} " +
                             $"({imported.Graph.Nodes.Count} {noun}, {result.Document.Nodes.Count} DSDF nodes){warning}";
                PreviewStatus = imported.Warnings.Count == 0
                    ? "Ready."
                    : $"Imported with {imported.Warnings.Count} warning{(imported.Warnings.Count == 1 ? "" : "s")}.";
                RequestPreviewRefresh();
                return true;
            }
            catch (Exception ex)
            {
                StatusText = $"Could not import '{path}': {ex.Message}";
                return false;
            }
        }

        /// <inheritdoc />
        public override bool ExportDocument(string path)
        {
            try
            {
                DsdfExportResult export = DsdfGraphConverter.Export(Graph, Graph.Name,
                    materials.Count > 0 ? materials : null, bounds);
                DsdfWriter.WriteFile(export.Document, path);
                materials = [.. export.Document.Materials.Select(CloneMaterial)];
                bounds = export.Document.Bounds;
                string warning = export.Warnings.Count == 0
                    ? string.Empty
                    : $" · {export.Warnings.Count} warning{(export.Warnings.Count == 1 ? "" : "s")}: " +
                      export.Warnings[0];
                StatusText = $"Exported {System.IO.Path.GetFileName(path)} " +
                             $"({export.Document.Nodes.Count} nodes, {export.Document.Materials.Count} materials, " +
                             $"{export.Document.Controls.Count} controls){warning}";
                PreviewStatus = export.Warnings.Count == 0
                    ? "Exported successfully."
                    : $"Exported with {export.Warnings.Count} warning{(export.Warnings.Count == 1 ? "" : "s")}.";
                return true;
            }
            catch (Exception ex)
            {
                StatusText = $"Could not export '{path}': {ex.Message}";
                return false;
            }
        }

        /// <inheritdoc />
        public override void OnPreviewPointerWheel(double delta)
        {
            if (Math.Abs(delta) < 0.001) return;
            float factor = delta > 0 ? 0.88f : 1.14f;
            camera.Distance = Math.Clamp(camera.Distance * factor, 0.05f, 500f);
            StatusText = $"Preview distance {camera.Distance:0.00} m";
            RequestPreviewCameraChanged();
        }

        /// <inheritdoc />
        public override void OnPreviewPointerDrag(double deltaX, double deltaY)
        {
            camera.Yaw -= (float)deltaX * 0.01f;
            camera.Pitch = Math.Clamp(camera.Pitch + (float)deltaY * 0.01f, -1.45f, 1.45f);
            StatusText = $"Preview orbit yaw {camera.Yaw * 180f / MathF.PI:0}° " +
                         $"pitch {camera.Pitch * 180f / MathF.PI:0}°";
            RequestPreviewCameraChanged();
        }

        /// <inheritdoc />
        public override void OnPreviewReset()
        {
            camera = CameraForBounds(bounds);
            RequestPreviewCameraChanged();
        }

        /// <summary>Creates the preview node visuals for the geometry output node.</summary>
        /// <param name="node">Model node.</param>
        protected override NodeViewModel CreateNodeViewModel(Node node) => node switch
        {
            GeometryOutputNode => new ShapePreviewNodeViewModel(node, this),
            _ => base.CreateNodeViewModel(node),
        };

        /// <summary>
        /// The Geometry Editor is the only editor that lists geometry operators; the base
        /// node editors only expose math, value and input nodes.
        /// </summary>
        /// <param name="registration">Registered node type.</param>
        protected override bool IsNodeTypeVisible(NodeTypeRegistration registration) =>
            !registration.Hidden;

        private void RequestPreviewRefresh()
        {
            if (!viewAttached) return;
            previewGraphDirty = true;
            if (CanUseGpuPreview)
                StartGpuPreview();
            else
                StartCpuPreviewRefresh();
        }

        /// <summary>
        /// Camera-only changes reuse the cached flattened GPU program, so orbiting and
        /// zooming run at display rate instead of rebuilding and re-flattening the graph.
        /// </summary>
        private void RequestPreviewCameraChanged()
        {
            if (!viewAttached) return;
            // A null program with no pending graph rebuild means the graph is not
            // representable on the GPU; in that case the CPU path owns the preview.
            if (CanUseGpuPreview && (gpuProgram is not null || previewGraphDirty))
                StartGpuPreview();
            else
                StartCpuPreviewRefresh();
        }

        private bool CanUseGpuPreview => DsdfComputePreview.IsReady && !gpuRenderingDisabled;

        private void StartGpuPreview()
        {
            if (!CanUseGpuPreview)
            {
                StartCpuPreviewRefresh();
                return;
            }

            // A CPU frame may still be in flight from before shader warm-up.
            previewCancellation?.Cancel();
            previewGeneration++;
            previewFrameDirty = true;
            if (previewLoopRunning) return;
            previewLoopRunning = true;
            _ = RunGpuPreviewLoopAsync();
        }

        /// <summary>
        /// Coalescing GPU render loop. A request that arrives while a frame is in flight
        /// simply keeps the loop running for one more frame; frames are never queued or
        /// cancelled, which is what made the old debounced pipeline feel laggy.
        /// </summary>
        private async Task RunGpuPreviewLoopAsync()
        {
            try
            {
                while (viewAttached && previewFrameDirty && !gpuRenderingDisabled)
                {
                    previewFrameDirty = false;

                    if (previewGraphDirty)
                    {
                        previewGraphDirty = false;
                        if (!RebuildGpuPreview())
                        {
                            gpuProgram = null;
                            previewFrameDirty = false;
                            StartCpuPreviewRefresh();
                            return;
                        }
                    }

                    DsdfPreviewProgram? program = gpuProgram;
                    if (program is null)
                    {
                        previewFrameDirty = false;
                        StartCpuPreviewRefresh();
                        return;
                    }

                    GeometryPreviewCamera snapshot = camera.Clone();
                    int width = previewRenderWidth;
                    int height = previewRenderHeight;
                    (bool Ok, byte[]? Pixels, string? Failure) = await Task.Run(() =>
                    {
                        bool rendered = DsdfComputePreview.TryRender(program, snapshot, width, height,
                            out byte[]? gpuPixels, out string? failure);
                        return (rendered, gpuPixels, failure);
                    });
                    if (!viewAttached) return;

                    // The graph changed while this frame was in flight. Do not display a
                    // stale shape; the loop will rebuild and render the new one.
                    if (previewGraphDirty) continue;

                    if (!Ok || Pixels is null)
                    {
                        gpuRenderingDisabled = true;
                        previewFrameDirty = false;
                        StartCpuPreviewRefresh();
                        return;
                    }

                    UpdatePreview(GeometryPreviewRenderer.CreateBitmap(Pixels, width, height),
                        $"{gpuPreviewStatus} · GPU · {DsdfComputePreview.LastRenderMilliseconds:0} ms");
                }
            }
            catch (Exception ex)
            {
                gpuRenderingDisabled = true;
                previewFrameDirty = false;
                UpdatePreview(null, "Preview failed: " + FirstLine(ex.Message));
                StartCpuPreviewRefresh();
            }
            finally
            {
                previewLoopRunning = false;
                if (viewAttached && previewFrameDirty && !gpuRenderingDisabled) StartGpuPreview();
            }
        }

        private bool RebuildGpuPreview()
        {
            DsdfExportResult export;
            try
            {
                export = DsdfGraphConverter.Export(Graph, Graph.Name,
                    materials.Count > 0 ? materials : null, bounds);
            }
            catch (Exception ex)
            {
                UpdatePreview(null, "Preview unavailable: " + FirstLine(ex.Message));
                return false;
            }

            DsdfEvaluator evaluator = new(export.Document);
            gpuPreviewStatus = PreviewSummary(export, evaluator);
            if (!DsdfPreviewProgram.TryBuild(export.Document, out DsdfPreviewProgram? program, out _) ||
                program is null)
                return false;

            gpuProgram = program;
            return true;
        }

        private void StartCpuPreviewRefresh()
        {
            if (!viewAttached) return;
            previewCancellation?.Cancel();
            CancellationTokenSource cancellation = new();
            previewCancellation = cancellation;
            _ = RenderCpuPreviewAsync(cancellation, ++previewGeneration);
        }

        private async Task RenderCpuPreviewAsync(CancellationTokenSource cancellation, int generation)
        {
            CancellationToken token = cancellation.Token;
            try
            {
                // Coalesce bursts of edits and orbit drags into one render. The delay is
                // deliberately not cancellable: letting Task.Delay throw would make every
                // superseded edit surface as a debugger exception even though the render
                // is intentionally abandoned.
                await Task.Delay(PreviewDebounceMilliseconds);
                if (token.IsCancellationRequested || generation != previewGeneration) return;

                DsdfExportResult export;
                try
                {
                    export = DsdfGraphConverter.Export(Graph, Graph.Name,
                        materials.Count > 0 ? materials : null, bounds);
                }
                catch (Exception ex)
                {
                    UpdatePreview(null, "Preview unavailable: " + FirstLine(ex.Message));
                    return;
                }

                DsdfEvaluator evaluator = new(export.Document);
                evaluator.TryCreateFastShape(out SdfShape? fastShape);
                GeometryPreviewCamera snapshot = camera.Clone();
                string status = PreviewSummary(export, evaluator);

                // CPU fallback: first a low-resolution pass for immediate feedback, then
                // refine to the full panel size.
                byte[] fastPixels = await Task.Run(() => GeometryPreviewRenderer.RenderDocument(
                    export.Document, evaluator, snapshot, FastPreviewWidth, FastPreviewHeight,
                    token, fastShape));
                if (token.IsCancellationRequested || generation != previewGeneration) return;
                UpdatePreview(GeometryPreviewRenderer.CreateBitmap(fastPixels, FastPreviewWidth,
                    FastPreviewHeight), status + " · CPU · previewing");

                await Task.Delay(PreviewRefineDelayMilliseconds);
                if (token.IsCancellationRequested || generation != previewGeneration) return;

                byte[] pixels = await Task.Run(() => GeometryPreviewRenderer.RenderDocument(
                    export.Document, evaluator, snapshot, PreviewWidth, PreviewHeight, token, fastShape));
                if (token.IsCancellationRequested || generation != previewGeneration) return;

                WriteableBitmap bitmap = GeometryPreviewRenderer.CreateBitmap(pixels, PreviewWidth, PreviewHeight);
                UpdatePreview(bitmap, status + " · CPU");
            }
            catch (OperationCanceledException)
            {
                // A newer edit superseded this render.
            }
            catch (Exception ex)
            {
                UpdatePreview(null, "Preview failed: " + FirstLine(ex.Message));
            }
        }

        private static string PreviewSummary(DsdfExportResult export, DsdfEvaluator evaluator)
        {
            string warning = export.Warnings.Count == 0
                ? string.Empty
                : $" · {export.Warnings.Count} warning{(export.Warnings.Count == 1 ? "" : "s")}";
            return $"{export.Document.Nodes.Count} DSDF nodes · " +
                   $"{evaluator.DistinctNodeCount} distinct · " +
                   $"{export.Document.Materials.Count} material" +
                   $"{(export.Document.Materials.Count == 1 ? "" : "s")}{warning}";
        }
        private void BuildStarterGraph()
        {
            // Kept deliberately small so the window opens with readable node labels even
            // when the centre dock is sharing width with the Properties panel. The
            // interesting operators are one Add Node search away.
            NodeGraph graph = new("Geometry Graph");

            GeometryParameterNode control = new()
            {
                Name = "Corner Radius",
                DefaultValue = 0.08f,
                Minimum = 0f,
                Maximum = 0.25f,
                X = 40,
                Y = 60,
            };
            graph.AddNode(control);

            DsdfRoundedBoxNode box = new() { Name = "Box", X = 40, Y = 240 };
            box.ApplyParameters([0.5f, 0.5f, 0.5f, 0.08f]);
            graph.AddNode(box);
            graph.TryConnect(control.Outputs[0],
                box.FindPort("Rounding", NodePortDirection.Input), out _, out _);

            DsdfSetMaterialNode material = new()
            {
                Name = "Set Material",
                X = 330,
                Y = 210,
                BaseColor = new float4(0.24f, 0.62f, 0.58f, 1f),
                Roughness = 0.45f
            };
            graph.AddNode(material);
            graph.TryConnect(box.Outputs[0],
                material.FindPort("SDF", NodePortDirection.Input), out _, out _);

            GeometryOutputNode output = new() { Name = "Geometry Output", X = 620, Y = 210 };
            graph.AddNode(output);
            graph.TryConnect(material.Outputs[0],
                output.FindPort("SDF", NodePortDirection.Input), out _, out _);

            SetGraphModel(graph, markDirty: false, resetHistory: true);
            StatusText = "Right-click or press Space to add a geometry node. Import/export a .dsdf file from the toolbar.";
            PreviewStatus = "Rendering…";
        }

        private static GeometryPreviewCamera CameraForBounds(DsdfBounds? bounds)
        {
            if (bounds is null || !bounds.IsFinite || !bounds.IsOrdered)
            {
                return new GeometryPreviewCamera
                {
                    Target = new float3(0f, 0.22f, 0f),
                    Yaw = 0.65f,
                    Pitch = 0.34f,
                    Distance = 3.6f,
                };
            }

            float3 center = new(
                (bounds.Min.x + bounds.Max.x) * 0.5f,
                (bounds.Min.y + bounds.Max.y) * 0.5f,
                (bounds.Min.z + bounds.Max.z) * 0.5f);
            float extent = MathF.Max(bounds.Max.x - bounds.Min.x,
                MathF.Max(bounds.Max.y - bounds.Min.y, bounds.Max.z - bounds.Min.z));
            return new GeometryPreviewCamera
            {
                Target = center,
                Yaw = 0.55f,
                Pitch = 0.3f,
                Distance = Math.Clamp(extent * 2.6f, 0.8f, 200f),
            };
        }

        private static DsdfMaterial CloneMaterial(DsdfMaterial material) => new()
        {
            Name = material.Name,
            BaseColor = material.BaseColor,
            Metallic = material.Metallic,
            Roughness = material.Roughness,
            Emission = material.Emission,
            Specular = material.Specular,
            Ior = material.Ior,
            Transmission = material.Transmission,
            AbsorptionColor = material.AbsorptionColor,
            AbsorptionDistance = material.AbsorptionDistance,
            EmissionStrength = material.EmissionStrength,
            NormalStrength = material.NormalStrength,
            Occlusion = material.Occlusion,
        };

        private static string FirstLine(string message)
        {
            int lineBreak = message.IndexOfAny(['\r', '\n']);
            return lineBreak < 0 ? message : message[..lineBreak];
        }
    }
}
