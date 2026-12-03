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
    /// Window that shows every ECS system in the current world, which callbacks it
    /// overrides, and live call/timing/error statistics.
    /// </summary>
    public partial class SystemsWindowViewModel : EditorWindowViewModel
    {
        public SystemsWindowViewModel()
        {
            Title = "Systems";
            Icon = MaterialIconKind.Cog;
        }
    }
}
