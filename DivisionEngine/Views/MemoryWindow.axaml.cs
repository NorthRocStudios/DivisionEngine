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
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DivisionEngine.Rendering.Fluid;
using DivisionEngine.Rendering.Ocean;
using System;
using System.Collections.Generic;
using System.Globalization;
using Math = System.Math;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Memory profiler window: live CPU RAM, DXGI per-process VRAM usage/budget and the
    /// fire/smoke volume's and Ocean Fluid module's owned GPU memory, with 60 seconds of
    /// working-set and dedicated-VRAM history. Polled at 2 Hz; does not read any fluid
    /// field back.
    /// </summary>
    public partial class MemoryWindow : EditorWindow
    {
        private const int HistoryLength = 120;
        private const int SampleMilliseconds = 500;

        private static readonly IBrush CardBackground = EditorColor.FromRGB(38, 38, 38);
        private static readonly IBrush CardBorder = EditorColor.FromRGB(58, 58, 58);
        private static readonly IBrush PrimaryText = EditorColor.FromRGB(232, 232, 232);
        private static readonly IBrush SecondaryText = EditorColor.FromRGB(160, 160, 160);
        private static readonly IBrush MutedText = EditorColor.FromRGB(120, 120, 120);
        private static readonly Color RamColor = Color.FromRgb(102, 187, 106);
        private static readonly Color VramColor = Color.FromRgb(79, 195, 247);
        private static readonly Color FluidColor = Color.FromRgb(255, 152, 67);
        private static readonly Color OceanFluidColor = Color.FromRgb(92, 200, 255);
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private readonly DispatcherTimer refreshTimer;
        private readonly Dictionary<string, TextBlock> ramDetail = [];
        private readonly Dictionary<string, TextBlock> gpuDetail = [];
        private readonly Dictionary<string, TextBlock> fluidDetail = [];
        private readonly Dictionary<string, TextBlock> oceanFluidDetail = [];

        private MemoryGraph ramGraph = null!;
        private MemoryGraph vramGraph = null!;
        private TextBlock adapterText = null!;
        private TextBlock ramBigText = null!;
        private TextBlock ramSubText = null!;
        private TextBlock ramSub2Text = null!;
        private TextBlock gpuBigText = null!;
        private TextBlock gpuSubText = null!;
        private TextBlock gpuSub2Text = null!;
        private TextBlock fluidBigText = null!;
        private TextBlock fluidSubText = null!;
        private TextBlock fluidSub2Text = null!;
        private TextBlock oceanFluidBigText = null!;
        private TextBlock oceanFluidSubText = null!;
        private TextBlock oceanFluidSub2Text = null!;
        private TextBlock ramRangeText = null!;
        private TextBlock vramRangeText = null!;
        private ProgressBar ramBar = null!;
        private ProgressBar gpuBar = null!;

        public MemoryWindow()
        {
            InitializeComponent();
            BuildUi();

            refreshTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(SampleMilliseconds),
            };
            refreshTimer.Tick += (_, _) => Refresh();
            refreshTimer.Start();
            Refresh();
        }

        /// <inheritdoc/>
        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            refreshTimer.Start();
            Refresh();
        }

        /// <inheritdoc/>
        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            refreshTimer.Stop();
        }

        private void BuildUi()
        {
            TextBlock title = new()
            {
                Text = "Memory Profiler",
                FontSize = 15,
                FontWeight = FontWeight.SemiBold,
                Foreground = PrimaryText,
                VerticalAlignment = VerticalAlignment.Center,
            };
            TextBlock subtitle = new()
            {
                Text = "RAM · VRAM · fire/smoke · ocean fluid — live at 2 Hz, 60 s history",
                FontSize = 11,
                Foreground = MutedText,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0),
            };
            StackPanel titleRow = new()
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { title, subtitle },
            };

            adapterText = new TextBlock
            {
                Text = "GPU: starting…",
                FontSize = 11,
                Foreground = SecondaryText,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Button clearButton = new()
            {
                Content = "Clear graphs",
                Classes = { "menu-btn" },
                Padding = new Thickness(8, 3),
                VerticalAlignment = VerticalAlignment.Center,
            };
            clearButton.Click += (_, _) =>
            {
                ramGraph.Clear();
                vramGraph.Clear();
                ramRangeText.Text = "collecting…";
                vramRangeText.Text = "collecting…";
            };
            StackPanel rightRow = new()
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { adapterText, clearButton },
            };

            Grid header = new()
            {
                Margin = new Thickness(12, 10, 12, 6),
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Auto),
                },
            };
            header.Children.Add(titleRow);
            Grid.SetColumn(rightRow, 1);
            header.Children.Add(rightRow);

            // --- Summary cards -------------------------------------------------------
            StackPanel ramContent = CardContent("CPU RAM", RamColor);
            ramBigText = new TextBlock { Text = "—", FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = PrimaryText, TextWrapping = TextWrapping.Wrap };
            ramSubText = new TextBlock { Text = "Private — · Managed —", FontSize = 11, Foreground = SecondaryText, TextWrapping = TextWrapping.Wrap };
            ramSub2Text = new TextBlock { Text = "System RAM —", FontSize = 10, Foreground = MutedText, TextWrapping = TextWrapping.Wrap };
            ramBar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 1,
                Height = 6,
                MinHeight = 6,
                Foreground = new SolidColorBrush(RamColor),
                Background = EditorColor.FromRGB(55, 55, 55),
                Margin = new Thickness(0, 6, 0, 4),
            };
            ramContent.Children.Add(ramBigText);
            ramContent.Children.Add(ramSubText);
            ramContent.Children.Add(ramBar);
            ramContent.Children.Add(ramSub2Text);

            StackPanel gpuContent = CardContent("GPU VRAM (this process)", VramColor);
            gpuBigText = new TextBlock { Text = "—", FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = PrimaryText, TextWrapping = TextWrapping.Wrap };
            gpuSubText = new TextBlock { Text = "Dedicated usage / budget", FontSize = 11, Foreground = SecondaryText, TextWrapping = TextWrapping.Wrap };
            gpuSub2Text = new TextBlock { Text = "Shared spill —", FontSize = 10, Foreground = MutedText, TextWrapping = TextWrapping.Wrap };
            gpuBar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 1,
                Height = 6,
                MinHeight = 6,
                Foreground = new SolidColorBrush(VramColor),
                Background = EditorColor.FromRGB(55, 55, 55),
                Margin = new Thickness(0, 6, 0, 4),
            };
            gpuContent.Children.Add(gpuBigText);
            gpuContent.Children.Add(gpuSubText);
            gpuContent.Children.Add(gpuBar);
            gpuContent.Children.Add(gpuSub2Text);

            StackPanel fluidContent = CardContent("FIRE / SMOKE", FluidColor);
            fluidBigText = new TextBlock { Text = "Off", FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = PrimaryText, TextWrapping = TextWrapping.Wrap };
            fluidSubText = new TextBlock { Text = "Enable Fluid on the Environment to allocate", FontSize = 11, Foreground = SecondaryText, TextWrapping = TextWrapping.Wrap };
            fluidSub2Text = new TextBlock { Text = "No fluid D3D12 resources are allocated while off", FontSize = 10, Foreground = MutedText, TextWrapping = TextWrapping.Wrap };
            fluidContent.Children.Add(fluidBigText);
            fluidContent.Children.Add(fluidSubText);
            fluidContent.Children.Add(fluidSub2Text);

            StackPanel oceanFluidContent = CardContent("OCEAN FLUID", OceanFluidColor);
            oceanFluidBigText = new TextBlock { Text = "Off", FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = PrimaryText, TextWrapping = TextWrapping.Wrap };
            oceanFluidSubText = new TextBlock { Text = "Enable Ocean Fluid on the Environment (Ocean on required) to allocate", FontSize = 11, Foreground = SecondaryText, TextWrapping = TextWrapping.Wrap };
            oceanFluidSub2Text = new TextBlock { Text = "No Ocean Fluid D3D12 resources while off", FontSize = 10, Foreground = MutedText, TextWrapping = TextWrapping.Wrap };
            oceanFluidContent.Children.Add(oceanFluidBigText);
            oceanFluidContent.Children.Add(oceanFluidSubText);
            oceanFluidContent.Children.Add(oceanFluidSub2Text);

            Grid cards = new()
            {
                Margin = new Thickness(12, 2, 12, 4),
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Star),
                    // Ocean Fluid carries a longer big line (grid · particles · VRAM), so it
                    // gets a little more room than the three fixed-format cards.
                    new ColumnDefinition(new GridLength(1.25, GridUnitType.Star)),
                },
            };
            Border ramCard = Card(ramContent, 8);
            Border gpuCard = Card(gpuContent, 8);
            Border fluidCard = Card(fluidContent, 8);
            Border oceanFluidCard = Card(oceanFluidContent, 0);
            Grid.SetColumn(ramCard, 0);
            Grid.SetColumn(gpuCard, 1);
            Grid.SetColumn(fluidCard, 2);
            Grid.SetColumn(oceanFluidCard, 3);
            cards.Children.Add(ramCard);
            cards.Children.Add(gpuCard);
            cards.Children.Add(fluidCard);
            cards.Children.Add(oceanFluidCard);

            // --- History graphs ------------------------------------------------------
            ramGraph = new MemoryGraph(HistoryLength, RamColor);
            vramGraph = new MemoryGraph(HistoryLength, VramColor);
            ramRangeText = new TextBlock { Text = "collecting…", FontSize = 10, Foreground = MutedText, VerticalAlignment = VerticalAlignment.Center };
            vramRangeText = new TextBlock { Text = "collecting…", FontSize = 10, Foreground = MutedText, VerticalAlignment = VerticalAlignment.Center };

            Grid graphs = new()
            {
                Margin = new Thickness(12, 8, 12, 4),
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Star),
                },
            };
            Border ramGraphCard = Card(GraphPanel("Working set — last 60 s", ramGraph, ramRangeText), 8);
            Border vramGraphCard = Card(GraphPanel("Dedicated VRAM — last 60 s", vramGraph, vramRangeText), 0);
            Grid.SetColumn(ramGraphCard, 0);
            Grid.SetColumn(vramGraphCard, 1);
            graphs.Children.Add(ramGraphCard);
            graphs.Children.Add(vramGraphCard);

            // --- Detail columns ------------------------------------------------------
            Control ramDetails = DetailsColumn("RAM DETAILS", RamColor, [
                "Working set", "Peak working set", "Private bytes", "Managed heap",
                "GC committed", "GC heap size", "Threads", "System RAM",
            ], ramDetail);
            Control gpuDetails = DetailsColumn("GPU DETAILS", VramColor, [
                "Adapter", "Adapter VRAM", "Dedicated used", "Dedicated budget",
                "Shared used", "Shared budget", "Source",
            ], gpuDetail);
            Control fluidDetails = DetailsColumn("FLUID DETAILS", FluidColor, [
                "State", "Grid", "Fields (VRAM)", "Render targets (VRAM)", "Buffers (VRAM)",
                "Total (VRAM)", "CPU floor snapshot", "Data path",
            ], fluidDetail);
            Control oceanFluidDetails = DetailsColumn("OCEAN FLUID DETAILS", OceanFluidColor, [
                "State", "Quality / grid", "Particles", "SDF grid", "Particle buffers (VRAM)",
                "Grid buffers (VRAM)", "SDF buffers (VRAM)", "Coupling buffers (VRAM)",
                "Render targets (VRAM)", "Total (VRAM)", "Substeps / PCG",
            ], oceanFluidDetail);

            Grid detailGrid = new()
            {
                Margin = new Thickness(12, 8, 12, 4),
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(new GridLength(1.25, GridUnitType.Star)),
                },
            };
            Border ramDetailCard = Card(ramDetails, 8);
            Border gpuDetailCard = Card(gpuDetails, 8);
            Border fluidDetailCard = Card(fluidDetails, 8);
            Border oceanFluidDetailCard = Card(oceanFluidDetails, 0);
            Grid.SetColumn(ramDetailCard, 0);
            Grid.SetColumn(gpuDetailCard, 1);
            Grid.SetColumn(fluidDetailCard, 2);
            Grid.SetColumn(oceanFluidDetailCard, 3);
            detailGrid.Children.Add(ramDetailCard);
            detailGrid.Children.Add(gpuDetailCard);
            detailGrid.Children.Add(fluidDetailCard);
            detailGrid.Children.Add(oceanFluidDetailCard);

            TextBlock footer = new()
            {
                Text = "VRAM: DXGI QueryVideoMemoryInfo for this process (Local = dedicated VRAM, NonLocal = shared system memory). " +
                       "Fluid figures are the volume's owned D3D12 fields, render targets and buffers; the only non-trivial CPU-side fluid state is the " +
                       "collision floor snapshot. Ocean Fluid figures are the module's owned D3D12 particle, grid, SDF, coupling and liquid-pass snapshot " +
                       "allocations (coupling includes the 64² pressure debug slice); the CPU keeps only settings and state. Simulation and rendering run " +
                       "on the GPU, and fields are read back only by on-demand test diagnostics.",
                FontSize = 10,
                Foreground = MutedText,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(12, 8, 12, 14),
            };

            StackPanel body = new();
            body.Children.Add(cards);
            body.Children.Add(graphs);
            body.Children.Add(detailGrid);
            body.Children.Add(footer);

            ScrollViewer scroll = new()
            {
                Content = body,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };

            Grid root = new()
            {
                RowDefinitions =
                {
                    new RowDefinition(GridLength.Auto),
                    new RowDefinition(GridLength.Star),
                },
            };
            Grid.SetRow(header, 0);
            Grid.SetRow(scroll, 1);
            root.Children.Add(header);
            root.Children.Add(scroll);
            this.FindControl<Border>("MainBorder")!.Child = root;
        }

        private void Refresh()
        {
            MemorySnapshot snapshot;
            try
            {
                snapshot = MemoryProbe.Read();
            }
            catch (Exception ex)
            {
                adapterText.Text = "Memory probe error: " + ex.Message;
                return;
            }

            RamMemorySnapshot ram = snapshot.Ram;
            GpuMemorySnapshot gpu = snapshot.Gpu;
            FluidMemoryStats fluid = snapshot.Fluid;
            OceanFluidMemoryStats oceanFluid = snapshot.OceanFluid;

            // CPU RAM
            adapterText.Text = gpu.Available ? "GPU: " + gpu.AdapterName : "GPU: unavailable";
            ramBigText.Text = FormatBytes(ram.WorkingSetBytes);
            ramSubText.Text = $"Private {FormatBytes(ram.PrivateBytes)} · Managed {FormatBytes(ram.ManagedHeapBytes)}";
            ramBar.IsVisible = ram.SystemTotalBytes > 0;
            ramBar.Value = ram.SystemTotalBytes > 0 ? Math.Clamp(ram.SystemLoadPercent / 100.0, 0.0, 1.0) : 0;
            ramSub2Text.Text = ram.SystemTotalBytes > 0
                ? $"System RAM {ram.SystemLoadPercent}% used · {FormatBytes(ram.SystemAvailableBytes)} free of {FormatBytes(ram.SystemTotalBytes)}"
                : "System RAM counters unavailable";
            ramGraph.Push((float)(ram.WorkingSetBytes / 1048576.0));
            ramRangeText.Text = GraphRange(ramGraph, ram.WorkingSetBytes / 1048576.0);

            ramDetail["Working set"].Text = FormatBytes(ram.WorkingSetBytes);
            ramDetail["Peak working set"].Text = FormatBytes(ram.PeakWorkingSetBytes);
            ramDetail["Private bytes"].Text = FormatBytes(ram.PrivateBytes);
            ramDetail["Managed heap"].Text = FormatBytes(ram.ManagedHeapBytes);
            ramDetail["GC committed"].Text = FormatBytes(ram.GcCommittedBytes);
            ramDetail["GC heap size"].Text = FormatBytes(ram.GcHeapBytes);
            ramDetail["Threads"].Text = ram.ThreadCount.ToString(Inv);
            ramDetail["System RAM"].Text = ram.SystemTotalBytes > 0
                ? $"{ram.SystemLoadPercent}% used · {FormatBytes(ram.SystemAvailableBytes)} free of {FormatBytes(ram.SystemTotalBytes)}"
                : "unavailable";

            // GPU VRAM
            if (gpu.Available)
            {
                gpuBigText.Text = $"{FormatVram(gpu.ProcessDedicatedUsageBytes)} / {FormatVram(gpu.ProcessDedicatedBudgetBytes)}";
                gpuSubText.Text = "Dedicated VRAM used / budget (this process)";
                gpuSub2Text.Text = $"Shared spill {FormatVram(gpu.ProcessSharedUsageBytes)} / {FormatVram(gpu.ProcessSharedBudgetBytes)} · adapter {FormatBytes((double)gpu.AdapterDedicatedBytes)}";
                gpuBar.IsVisible = gpu.ProcessDedicatedBudgetBytes > 0;
                gpuBar.Value = gpu.ProcessDedicatedBudgetBytes > 0
                    ? Math.Clamp((double)gpu.ProcessDedicatedUsageBytes / gpu.ProcessDedicatedBudgetBytes, 0.0, 1.0)
                    : 0;
                vramGraph.Push((float)(gpu.ProcessDedicatedUsageBytes / 1048576.0));
                vramRangeText.Text = GraphRange(vramGraph, gpu.ProcessDedicatedUsageBytes / 1048576.0);

                gpuDetail["Adapter"].Text = gpu.AdapterName;
                gpuDetail["Adapter VRAM"].Text = FormatBytes((double)gpu.AdapterDedicatedBytes);
                gpuDetail["Dedicated used"].Text = FormatVram(gpu.ProcessDedicatedUsageBytes);
                gpuDetail["Dedicated budget"].Text = FormatVram(gpu.ProcessDedicatedBudgetBytes);
                gpuDetail["Shared used"].Text = FormatVram(gpu.ProcessSharedUsageBytes);
                gpuDetail["Shared budget"].Text = FormatVram(gpu.ProcessSharedBudgetBytes);
                gpuDetail["Source"].Text = "DXGI QueryVideoMemoryInfo (Local / NonLocal)";
            }
            else
            {
                gpuBigText.Text = "Unavailable";
                gpuSubText.Text = string.IsNullOrWhiteSpace(gpu.Error) ? "DXGI metrics unavailable" : gpu.Error;
                gpuSub2Text.Text = "Simulation still runs on the GPU; only the usage counters are unavailable";
                gpuBar.IsVisible = false;
                if (!vramGraph.HasSamples) vramRangeText.Text = "GPU metrics unavailable";
                gpuDetail["Adapter"].Text = string.IsNullOrWhiteSpace(gpu.AdapterName) ? "—" : gpu.AdapterName;
                gpuDetail["Adapter VRAM"].Text = gpu.AdapterDedicatedBytes > 0 ? FormatBytes((double)gpu.AdapterDedicatedBytes) : "—";
                gpuDetail["Dedicated used"].Text = "—";
                gpuDetail["Dedicated budget"].Text = "—";
                gpuDetail["Shared used"].Text = "—";
                gpuDetail["Shared budget"].Text = "—";
                gpuDetail["Source"].Text = string.IsNullOrWhiteSpace(gpu.Error) ? "unavailable" : gpu.Error;
            }

            // Fluid
            if (fluid.Active)
            {
                fluidBigText.Text = $"{fluid.Resolution}³ · {FormatMiB(fluid.GpuBytes)} VRAM";
                fluidSubText.Text = $"Fields {FormatMiB(fluid.FieldBytes)} · targets {FormatMiB(fluid.TargetBytes)} · buffers {FormatKiB(fluid.BufferBytes)}";
                fluidSub2Text.Text = $"CPU floor snapshot {FormatKiB(fluid.CpuFloorSnapshotBytes)} · simulation and rendering on GPU";
                fluidDetail["State"].Text = "Active";
                fluidDetail["Grid"].Text = $"{fluid.Resolution}³ sim · {fluid.PressureResolution}³ pressure";
                fluidDetail["Fields (VRAM)"].Text = FormatMiB(fluid.FieldBytes);
                fluidDetail["Render targets (VRAM)"].Text = $"{FormatMiB(fluid.TargetBytes)} ({fluid.TraceWidth}×{fluid.TraceHeight} + {fluid.CompositeWidth}×{fluid.CompositeHeight})";
                fluidDetail["Buffers (VRAM)"].Text = FormatKiB(fluid.BufferBytes);
                fluidDetail["Total (VRAM)"].Text = FormatMiB(fluid.GpuBytes);
                fluidDetail["CPU floor snapshot"].Text = FormatKiB(fluid.CpuFloorSnapshotBytes);
                fluidDetail["Data path"].Text = "GPU fields + targets; CPU: settings, DTOs, floor snapshot";
            }
            else
            {
                fluidBigText.Text = "Off";
                fluidSubText.Text = "Enable Fluid on the Environment to allocate";
                fluidSub2Text.Text = "No fluid D3D12 resources are allocated while off";
                fluidDetail["State"].Text = "Off";
                fluidDetail["Grid"].Text = "—";
                fluidDetail["Fields (VRAM)"].Text = "—";
                fluidDetail["Render targets (VRAM)"].Text = "—";
                fluidDetail["Buffers (VRAM)"].Text = "—";
                fluidDetail["Total (VRAM)"].Text = "—";
                fluidDetail["CPU floor snapshot"].Text = "—";
                fluidDetail["Data path"].Text = "No fluid resources";
            }

            // Ocean Fluid
            if (oceanFluid.Active)
            {
                string quality = oceanFluid.Quality switch
                {
                    (int)OceanFluidQuality.Low => "Low",
                    (int)OceanFluidQuality.Medium => "Medium",
                    (int)OceanFluidQuality.High => "High",
                    _ => oceanFluid.Quality.ToString(Inv),
                };
                oceanFluidBigText.Text = $"{oceanFluid.GridResolution}³ · {oceanFluid.ParticleCapacity.ToString("N0", Inv)} particles · {FormatMiB(oceanFluid.TotalBytes)} VRAM";
                oceanFluidSubText.Text = $"SDF {oceanFluid.SdfResolution}³ · particles {FormatMiB(oceanFluid.ParticleBufferBytes)} · grid {FormatMiB(oceanFluid.GridBytes)} · SDF {FormatMiB(oceanFluid.SdfBytes)}";
                oceanFluidSub2Text.Text = $"coupling {FormatMiB(oceanFluid.CouplingBytes)} · targets {FormatMiB(oceanFluid.RenderTargetBytes)} · CPU: settings only";
                oceanFluidDetail["State"].Text = "Active";
                oceanFluidDetail["Quality / grid"].Text = $"{quality} · {oceanFluid.GridResolution}³";
                oceanFluidDetail["Particles"].Text = $"{oceanFluid.ParticleCapacity.ToString("N0", Inv)} (capacity)";
                oceanFluidDetail["SDF grid"].Text = $"{oceanFluid.SdfResolution}³";
                oceanFluidDetail["Particle buffers (VRAM)"].Text = FormatMiB(oceanFluid.ParticleBufferBytes);
                oceanFluidDetail["Grid buffers (VRAM)"].Text = FormatMiB(oceanFluid.GridBytes);
                oceanFluidDetail["SDF buffers (VRAM)"].Text = FormatMiB(oceanFluid.SdfBytes);
                oceanFluidDetail["Coupling buffers (VRAM)"].Text = FormatMiB(oceanFluid.CouplingBytes);
                oceanFluidDetail["Render targets (VRAM)"].Text = FormatMiB(oceanFluid.RenderTargetBytes);
                oceanFluidDetail["Total (VRAM)"].Text = FormatMiB(oceanFluid.TotalBytes);
                oceanFluidDetail["Substeps / PCG"].Text = $"{oceanFluid.SimulatedSubsteps} per frame · PCG {oceanFluid.PressureIterations} iters";
            }
            else
            {
                oceanFluidBigText.Text = "Off";
                oceanFluidSubText.Text = "Enable Ocean Fluid on the Environment (Ocean on required) to allocate";
                oceanFluidSub2Text.Text = "No Ocean Fluid D3D12 resources while off";
                oceanFluidDetail["State"].Text = "Off";
                oceanFluidDetail["Quality / grid"].Text = "—";
                oceanFluidDetail["Particles"].Text = "—";
                oceanFluidDetail["SDF grid"].Text = "—";
                oceanFluidDetail["Particle buffers (VRAM)"].Text = "—";
                oceanFluidDetail["Grid buffers (VRAM)"].Text = "—";
                oceanFluidDetail["SDF buffers (VRAM)"].Text = "—";
                oceanFluidDetail["Coupling buffers (VRAM)"].Text = "—";
                oceanFluidDetail["Render targets (VRAM)"].Text = "—";
                oceanFluidDetail["Total (VRAM)"].Text = "—";
                oceanFluidDetail["Substeps / PCG"].Text = "—";
            }
        }

        private static StackPanel CardContent(string title, Color accent) => new()
        {
            Spacing = 2,
            Children =
            {
                new TextBlock
                {
                    Text = title.ToUpperInvariant(),
                    FontSize = 10,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = new SolidColorBrush(accent),
                },
            },
        };

        private static Border Card(Control content, double marginRight) => new()
        {
            Background = CardBackground,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10),
            Margin = new Thickness(0, 0, marginRight, 0),
            Child = content,
        };

        private static StackPanel GraphPanel(string title, MemoryGraph graph, TextBlock rangeText)
        {
            Grid header = new()
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Auto),
                },
                Margin = new Thickness(0, 0, 0, 4),
            };
            header.Children.Add(new TextBlock { Text = title, FontSize = 11, Foreground = SecondaryText });
            Grid.SetColumn(rangeText, 1);
            header.Children.Add(rangeText);
            return new StackPanel { Spacing = 0, Children = { header, graph } };
        }

        private static StackPanel DetailsColumn(string title, Color accent, string[] keys, Dictionary<string, TextBlock> values)
        {
            StackPanel panel = new() { Spacing = 1 };
            panel.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 10,
                FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(accent),
                Margin = new Thickness(0, 0, 0, 4),
            });
            foreach (string key in keys)
            {
                Grid row = new()
                {
                    ColumnDefinitions =
                    {
                        new ColumnDefinition(GridLength.Auto),
                        new ColumnDefinition(GridLength.Star),
                    },
                    Margin = new Thickness(0, 2, 0, 2),
                };
                TextBlock label = new()
                {
                    Text = key,
                    Foreground = SecondaryText,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 0, 12, 0),
                };
                TextBlock value = new()
                {
                    Text = "—",
                    Foreground = PrimaryText,
                    FontSize = 11,
                    TextAlignment = TextAlignment.Right,
                    TextWrapping = TextWrapping.Wrap,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(value, 1);
                row.Children.Add(label);
                row.Children.Add(value);
                panel.Children.Add(row);
                values[key] = value;
            }
            return panel;
        }

        private static string GraphRange(MemoryGraph graph, double nowMb)
        {
            if (!graph.HasSamples) return "collecting…";
            return $"{graph.Minimum.ToString("0", Inv)}–{graph.Maximum.ToString("0", Inv)} MB · now {nowMb.ToString("0", Inv)} MB";
        }

        private static string FormatBytes(long bytes) => FormatBytes((double)bytes);

        private static string FormatBytes(double bytes)
        {
            if (bytes >= 1073741824.0) return (bytes / 1073741824.0).ToString("0.00", Inv) + " GB";
            if (bytes >= 1048576.0) return (bytes / 1048576.0).ToString("0.0", Inv) + " MB";
            if (bytes >= 1024.0) return (bytes / 1024.0).ToString("0", Inv) + " KB";
            return bytes.ToString("0", Inv) + " B";
        }

        private static string FormatVram(ulong bytes) => ((double)bytes / 1048576.0).ToString("N0", Inv) + " MB";

        private static string FormatMiB(long bytes) => (bytes / 1048576.0).ToString("0.0", Inv) + " MiB";

        private static string FormatKiB(long bytes) => (bytes / 1024.0).ToString("0", Inv) + " KiB";
    }
}
