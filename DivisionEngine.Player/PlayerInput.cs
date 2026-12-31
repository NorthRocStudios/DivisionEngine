//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Input;
using Silk.NET.Input;

namespace DivisionEngine.Player
{
    /// <summary>
    /// Handles input extensions for the Division Engine player.
    /// </summary>
    internal static class PlayerInput
    {
        /// <summary>
        /// Converts a <see cref="Key"/> value from Silk.NET to its corresponding <see cref="KeyCode"/> value.
        /// </summary>
        /// <param name="silkKey">The Silk.NET <see cref="Key"/> to be converted.</param>
        /// <returns>The corresponding <see cref="KeyCode"/> value that matches the provided Silk.NET <see cref="Key"/>.</returns>
        public static KeyCode SilkNetToKeyCode(Key silkKey) => SilkNetInputMapper.ToKeyCode(silkKey);

        /// <summary>
        /// Convert a Silk.Net mouse button to a Division Engine mouse code.
        /// </summary>
        /// <param name="mouseButton">Silk.Net mouse button</param>
        /// <returns>Division engine mouse code mapping</returns>
        public static MouseCode SilkNetToMouseCode(MouseButton mouseButton) => SilkNetInputMapper.ToMouseCode(mouseButton);
    }
}
