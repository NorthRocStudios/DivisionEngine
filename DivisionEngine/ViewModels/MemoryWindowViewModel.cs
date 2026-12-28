//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Material.Icons;

namespace DivisionEngine.Editor.ViewModels
{
    /// <summary>
    /// Dockable memory profiler window: process RAM and managed heap, DXGI per-process
    /// VRAM usage and budget, and the fire/smoke volume's owned GPU/CPU memory.
    /// </summary>
    public partial class MemoryWindowViewModel : EditorWindowViewModel
    {
        public MemoryWindowViewModel()
        {
            Title = "Memory";
            Icon = MaterialIconKind.ChartLine;
        }
    }
}
