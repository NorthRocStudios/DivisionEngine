//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;
using System.Runtime.InteropServices;
using Vortice.DXGI;
using DivisionEngine.Rendering;
using DivisionEngine.Rendering.Fluid;
using DivisionEngine.Rendering.Ocean;
using Process = System.Diagnostics.Process;

namespace DivisionEngine.Editor
{
    /// <summary>Process RAM / managed-heap snapshot for the editor Memory window.</summary>
    internal readonly record struct RamMemorySnapshot(
        long WorkingSetBytes,
        long PeakWorkingSetBytes,
        long PrivateBytes,
        long ManagedHeapBytes,
        long GcCommittedBytes,
        long GcHeapBytes,
        long GcAvailableBytes,
        int ThreadCount,
        long SystemTotalBytes,
        long SystemAvailableBytes,
        int SystemLoadPercent);

    /// <summary>
    /// Per-process GPU memory snapshot from DXGI QueryVideoMemoryInfo. Local is dedicated
    /// VRAM; NonLocal is shared system memory that spills over when VRAM is tight.
    /// </summary>
    internal readonly record struct GpuMemorySnapshot(
        bool Available,
        string AdapterName,
        ulong AdapterDedicatedBytes,
        ulong ProcessDedicatedUsageBytes,
        ulong ProcessDedicatedBudgetBytes,
        ulong ProcessSharedUsageBytes,
        ulong ProcessSharedBudgetBytes,
        string Error);

    /// <summary>One reading for the Memory window.</summary>
    internal readonly record struct MemorySnapshot(
        RamMemorySnapshot Ram,
        GpuMemorySnapshot Gpu,
        FluidMemoryStats Fluid,
        OceanFluidMemoryStats OceanFluid);

    /// <summary>
    /// Live memory probe for the editor. RAM comes from the current process and the GC;
    /// VRAM comes from DXGI's per-process QueryVideoMemoryInfo (the same counter Task
    /// Manager / GPU-Z report as "dedicated GPU memory"); fluid and ocean fluid figures
    /// come from the renderer's own resource accounting. Cheap enough to poll at 2 Hz from
    /// the UI thread.
    /// </summary>
    internal static class MemoryProbe
    {
        public static MemorySnapshot Read()
        {
            RamMemorySnapshot ram = ReadRam();
            GpuMemorySnapshot gpu = ReadGpu();
            FluidMemoryStats fluid = RenderPipeline.Instance?.GetFluidMemoryStats() ?? default;
            OceanFluidMemoryStats oceanFluid = RenderPipeline.Instance?.GetOceanFluidMemoryStats() ?? default;
            return new MemorySnapshot(ram, gpu, fluid, oceanFluid);
        }

        private static RamMemorySnapshot ReadRam()
        {
            using Process process = Process.GetCurrentProcess();
            GCMemoryInfo gc = GC.GetGCMemoryInfo();
            long systemTotal = 0, systemAvailable = 0;
            int systemLoad = 0;
            try
            {
                MemoryStatusEx status = new() { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
                if (GlobalMemoryStatusEx(ref status))
                {
                    systemTotal = (long)status.TotalPhys;
                    systemAvailable = (long)status.AvailPhys;
                    systemLoad = (int)status.MemoryLoad;
                }
            }
            catch
            {
                // Optional system-wide RAM figures; process RAM still works without them.
            }
            return new RamMemorySnapshot(
                process.WorkingSet64,
                process.PeakWorkingSet64,
                process.PrivateMemorySize64,
                GC.GetTotalMemory(false),
                gc.TotalCommittedBytes,
                gc.HeapSizeBytes,
                gc.TotalAvailableMemoryBytes,
                process.Threads.Count,
                systemTotal,
                systemAvailable,
                systemLoad);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint Length;
            public uint MemoryLoad;
            public ulong TotalPhys;
            public ulong AvailPhys;
            public ulong TotalPageFile;
            public ulong AvailPageFile;
            public ulong TotalVirtual;
            public ulong AvailVirtual;
            public ulong AvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

        private static GpuMemorySnapshot ReadGpu()
        {
            try
            {
                RenderPipeline? pipeline = RenderPipeline.Instance;
                string preferredName = pipeline?.Context?.Features.AdapterName ?? string.Empty;
                GpuMemorySnapshot fallback = default;
                bool haveFallback = false;

                using IDXGIFactory4 factory = DXGI.CreateDXGIFactory1<IDXGIFactory4>();
                for (uint index = 0; index < 16; index++)
                {
                    if (factory.EnumAdapters1(index, out IDXGIAdapter1 adapter).Failure || adapter is null) break;
                    using (adapter)
                    {
                        AdapterDescription1 description = adapter.Description1;
                        string name = description.Description?.Trim() ?? "GPU";
                        GpuMemorySnapshot snapshot = QueryAdapter(adapter, name, description.DedicatedVideoMemory);
                        if (!haveFallback)
                        {
                            fallback = snapshot;
                            haveFallback = true;
                        }
                        if (!string.IsNullOrEmpty(preferredName) &&
                            name.Equals(preferredName, StringComparison.OrdinalIgnoreCase))
                            return snapshot;
                    }
                }
                if (haveFallback) return fallback;
                return new GpuMemorySnapshot(false, string.Empty, 0, 0, 0, 0, 0, "No DXGI adapter found");
            }
            catch (Exception ex)
            {
                return new GpuMemorySnapshot(false, string.Empty, 0, 0, 0, 0, 0, ex.Message);
            }
        }

        private static GpuMemorySnapshot QueryAdapter(IDXGIAdapter1 adapter, string name, ulong adapterDedicatedBytes)
        {
            try
            {
                using IDXGIAdapter3 adapter3 = adapter.QueryInterface<IDXGIAdapter3>();
                QueryVideoMemoryInfo local = adapter3.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
                QueryVideoMemoryInfo shared = adapter3.QueryVideoMemoryInfo(0, MemorySegmentGroup.NonLocal);
                return new GpuMemorySnapshot(true, name, adapterDedicatedBytes,
                    local.CurrentUsage, local.Budget, shared.CurrentUsage, shared.Budget, string.Empty);
            }
            catch (Exception ex)
            {
                return new GpuMemorySnapshot(false, name, adapterDedicatedBytes, 0, 0, 0, 0, ex.Message);
            }
        }
    }
}
