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
    /// View model for the Animation window. The window draws its own timeline and rebuilds its
    /// chrome imperatively, so this type mainly carries the dock metadata.
    /// </summary>
    public sealed class AnimationWindowViewModel : EditorWindowViewModel
    {
        /// <summary>Creates the animation window view model.</summary>
        public AnimationWindowViewModel()
        {
            Title = "Animation";
            Icon = MaterialIconKind.Animation;
        }
    }
}
