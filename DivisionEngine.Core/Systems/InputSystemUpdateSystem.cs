//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Input;

namespace DivisionEngine.Systems
{
    /// <summary>
    /// Updates the input system from the current ECS world on the fixed update loop (or on editor update loop based on circumstance).
    /// </summary>
    internal class InputSystemUpdateSystem : SystemBase
    {
        public override SystemScope Scope => SystemScope.App;

        public override int Priority => 1000;

        public override void FixedUpdate()
        {
            if (EngineCore.IsInPlayMode)
                InputSystem.Instance?.InvokeInputUpdate();
        }

        public override void EditorUpdate()
        {
            // Clear the per-frame deltas whenever the editor loop is the one consuming
            // input: while editing, and also while a play session is paused, because the
            // play loop (and so FixedUpdate, which normally clears them) is skipped then.
            // Without this the deltas pile up for as long as the pause lasts, and the
            // editor camera re-applies the whole pile every frame - spinning away.
            if (!EngineCore.IsInPlayMode || EngineCore.IsPaused)
                InputSystem.Instance?.InvokeInputUpdate();
        }
    }
}
