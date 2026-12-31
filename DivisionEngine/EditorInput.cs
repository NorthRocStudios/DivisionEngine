//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Input;
using Silk.NET.Input;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Handles input extensions for the Division Engine editor.
    /// </summary>
    internal static class EditorInput
    {
        /// <summary>
        /// Converts an Avalonia <see cref="Avalonia.Input.Key"/> to its corresponding <see cref="KeyCode"/>.
        /// </summary>
        /// <param name="key">The Avalonia key to convert.</param>
        /// <returns>The corresponding <see cref="KeyCode"/> value.</returns>
        public static KeyCode AvaloniaToKeyCode(Avalonia.Input.Key key)
        {
            return key switch
            {
                // Letters
                Avalonia.Input.Key.A => KeyCode.A,
                Avalonia.Input.Key.B => KeyCode.B,
                Avalonia.Input.Key.C => KeyCode.C,
                Avalonia.Input.Key.D => KeyCode.D,
                Avalonia.Input.Key.E => KeyCode.E,
                Avalonia.Input.Key.F => KeyCode.F,
                Avalonia.Input.Key.G => KeyCode.G,
                Avalonia.Input.Key.H => KeyCode.H,
                Avalonia.Input.Key.I => KeyCode.I,
                Avalonia.Input.Key.J => KeyCode.J,
                Avalonia.Input.Key.K => KeyCode.K,
                Avalonia.Input.Key.L => KeyCode.L,
                Avalonia.Input.Key.M => KeyCode.M,
                Avalonia.Input.Key.N => KeyCode.N,
                Avalonia.Input.Key.O => KeyCode.O,
                Avalonia.Input.Key.P => KeyCode.P,
                Avalonia.Input.Key.Q => KeyCode.Q,
                Avalonia.Input.Key.R => KeyCode.R,
                Avalonia.Input.Key.S => KeyCode.S,
                Avalonia.Input.Key.T => KeyCode.T,
                Avalonia.Input.Key.U => KeyCode.U,
                Avalonia.Input.Key.V => KeyCode.V,
                Avalonia.Input.Key.W => KeyCode.W,
                Avalonia.Input.Key.X => KeyCode.X,
                Avalonia.Input.Key.Y => KeyCode.Y,
                Avalonia.Input.Key.Z => KeyCode.Z,

                // Numbers
                Avalonia.Input.Key.D0 => KeyCode.D0,
                Avalonia.Input.Key.D1 => KeyCode.D1,
                Avalonia.Input.Key.D2 => KeyCode.D2,
                Avalonia.Input.Key.D3 => KeyCode.D3,
                Avalonia.Input.Key.D4 => KeyCode.D4,
                Avalonia.Input.Key.D5 => KeyCode.D5,
                Avalonia.Input.Key.D6 => KeyCode.D6,
                Avalonia.Input.Key.D7 => KeyCode.D7,
                Avalonia.Input.Key.D8 => KeyCode.D8,
                Avalonia.Input.Key.D9 => KeyCode.D9,

                // Function keys
                Avalonia.Input.Key.F1 => KeyCode.F1,
                Avalonia.Input.Key.F2 => KeyCode.F2,
                Avalonia.Input.Key.F3 => KeyCode.F3,
                Avalonia.Input.Key.F4 => KeyCode.F4,
                Avalonia.Input.Key.F5 => KeyCode.F5,
                Avalonia.Input.Key.F6 => KeyCode.F6,
                Avalonia.Input.Key.F7 => KeyCode.F7,
                Avalonia.Input.Key.F8 => KeyCode.F8,
                Avalonia.Input.Key.F9 => KeyCode.F9,
                Avalonia.Input.Key.F10 => KeyCode.F10,
                Avalonia.Input.Key.F11 => KeyCode.F11,
                Avalonia.Input.Key.F12 => KeyCode.F12,

                // Control keys
                Avalonia.Input.Key.Escape => KeyCode.Escape,
                Avalonia.Input.Key.Tab => KeyCode.Tab,
                Avalonia.Input.Key.CapsLock => KeyCode.CapsLock,
                Avalonia.Input.Key.LeftShift => KeyCode.ShiftLeft,
                Avalonia.Input.Key.RightShift => KeyCode.ShiftRight,
                Avalonia.Input.Key.LeftCtrl => KeyCode.ControlLeft,
                Avalonia.Input.Key.RightCtrl => KeyCode.ControlRight,
                Avalonia.Input.Key.LeftAlt => KeyCode.AltLeft,
                Avalonia.Input.Key.RightAlt => KeyCode.AltRight,
                Avalonia.Input.Key.Space => KeyCode.Space,
                Avalonia.Input.Key.Enter => KeyCode.Enter,
                Avalonia.Input.Key.Back => KeyCode.Backspace,

                // Navigation keys
                Avalonia.Input.Key.Insert => KeyCode.Insert,
                Avalonia.Input.Key.Delete => KeyCode.Delete,
                Avalonia.Input.Key.Home => KeyCode.Home,
                Avalonia.Input.Key.End => KeyCode.End,
                Avalonia.Input.Key.PageUp => KeyCode.PageUp,
                Avalonia.Input.Key.PageDown => KeyCode.PageDown,

                // Arrow keys
                Avalonia.Input.Key.Up => KeyCode.ArrowUp,
                Avalonia.Input.Key.Down => KeyCode.ArrowDown,
                Avalonia.Input.Key.Left => KeyCode.ArrowLeft,
                Avalonia.Input.Key.Right => KeyCode.ArrowRight,

                // Symbols
                Avalonia.Input.Key.OemMinus => KeyCode.Minus,
                Avalonia.Input.Key.OemPlus => KeyCode.Equals,
                Avalonia.Input.Key.OemOpenBrackets => KeyCode.LeftBracket,
                Avalonia.Input.Key.OemCloseBrackets => KeyCode.RightBracket,
                Avalonia.Input.Key.OemBackslash => KeyCode.Backslash,
                Avalonia.Input.Key.OemSemicolon => KeyCode.Semicolon,
                Avalonia.Input.Key.OemQuotes => KeyCode.Quote,
                Avalonia.Input.Key.OemComma => KeyCode.Comma,
                Avalonia.Input.Key.OemPeriod => KeyCode.Period,
                Avalonia.Input.Key.OemQuestion => KeyCode.Slash,
                Avalonia.Input.Key.OemTilde => KeyCode.Grave,

                // Numpad
                Avalonia.Input.Key.NumLock => KeyCode.NumLock,
                Avalonia.Input.Key.NumPad0 => KeyCode.Numpad0,
                Avalonia.Input.Key.NumPad1 => KeyCode.Numpad1,
                Avalonia.Input.Key.NumPad2 => KeyCode.Numpad2,
                Avalonia.Input.Key.NumPad3 => KeyCode.Numpad3,
                Avalonia.Input.Key.NumPad4 => KeyCode.Numpad4,
                Avalonia.Input.Key.NumPad5 => KeyCode.Numpad5,
                Avalonia.Input.Key.NumPad6 => KeyCode.Numpad6,
                Avalonia.Input.Key.NumPad7 => KeyCode.Numpad7,
                Avalonia.Input.Key.NumPad8 => KeyCode.Numpad8,
                Avalonia.Input.Key.NumPad9 => KeyCode.Numpad9,

                Avalonia.Input.Key.Divide => KeyCode.NumpadDivide,
                Avalonia.Input.Key.Multiply => KeyCode.NumpadMultiply,
                Avalonia.Input.Key.Subtract => KeyCode.NumpadMinus,
                Avalonia.Input.Key.Add => KeyCode.NumpadPlus,
                Avalonia.Input.Key.Decimal => KeyCode.NumpadPeriod,
                // (Numpad Enter is currently unhandled)

                // Lock keys
                Avalonia.Input.Key.Scroll => KeyCode.ScrollLock,

                // Windows keys
                Avalonia.Input.Key.LWin => KeyCode.WindowsLeft,
                Avalonia.Input.Key.RWin => KeyCode.WindowsRight,

                // Handle no mapping
                _ => KeyCode.Unknown
            };
        }

        // Insert Avalonia UI mouse button handling here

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
