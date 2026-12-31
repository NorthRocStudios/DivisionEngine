//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using DivisionEngine.Editor.Undo;
using DivisionEngine.Editor.ViewModels;
using DivisionEngine.Input;
using System;

namespace DivisionEngine.Editor.Systems
{
    /// <summary>
    /// Routes editor keyboard shortcuts and shared key state for every editor window.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Avalonia key events bubble from the focused control to the top-level window, so one
    /// class handler on <see cref="Window"/> sees every key in the main window, floating dock
    /// windows and dialogs. Controls that own a key (text boxes, the node graph canvas, the
    /// animation timeline/dope sheet/curve editor) handle it first and are skipped.
    /// </para>
    /// <para>
    /// Scene shortcuts are gated on the focused element: Delete, duplicate and undo/redo never
    /// act while typing in a text field or inside the node editor (which owns its own undo and
    /// delete), and Delete/duplicate never act inside the animation window. Undo/redo stay
    /// available in the animation window because animation edits live on the shared undo stack.
    /// Camera input keeps its own viewport-focus guard in <see cref="EditorCameraSystem"/>.
    /// </para>
    /// </remarks>
    internal static class EditorControlsSystem
    {
        private static bool installed;

        /// <summary>Installs the window-level key handlers. Safe to call more than once.</summary>
        public static void Install()
        {
            if (installed) return;
            installed = true;
            InputElement.KeyDownEvent.AddClassHandler<Window>(
                (window, e) => OnWindowKeyDown(window, e),
                RoutingStrategies.Bubble, handledEventsToo: true);
            InputElement.KeyUpEvent.AddClassHandler<Window>(
                (window, e) => OnWindowKeyUp(window, e),
                RoutingStrategies.Bubble, handledEventsToo: true);
        }

        private static void OnWindowKeyDown(Window window, KeyEventArgs e)
        {
            // Feed the shared key state from every window, including keys a control handled, so
            // releases in a floating window or dialog cannot leave a key stuck in InputSystem.
            App.UserInput?.SetKeyDown(EditorInput.AvaloniaToKeyCode(e.Key));
            // A focused control already consumed the key; do not also run a scene shortcut.
            if (e.Handled) return;
            if (TryDispatchSceneShortcut(e)) e.Handled = true;
        }

        private static void OnWindowKeyUp(Window window, KeyEventArgs e)
        {
            App.UserInput?.SetKeyUp(EditorInput.AvaloniaToKeyCode(e.Key));
        }

        /// <summary>
        /// Runs a scene/project shortcut for an unhandled key press, unless the focused element
        /// owns that key. Returns true when the shortcut acted (and the key should be consumed).
        /// </summary>
        private static bool TryDispatchSceneShortcut(KeyEventArgs e)
        {
            bool control = (e.KeyModifiers & KeyModifiers.Control) != 0;
            Visual? source = e.Source as Visual;
            bool textEntry = IsInside<TextBox>(source) || IsInside<NumericUpDown>(source);
            bool nodeEditor = IsInside<NodeEditorWindow>(source);
            bool animationEditor = IsInside<AnimationWindow>(source);

            switch (e.Key)
            {
                case Key.Delete when !textEntry && !nodeEditor && !animationEditor:
                    return DeleteSelectedEntity();

                case Key.D when control && !textEntry && !nodeEditor && !animationEditor:
                    return DuplicateSelectedEntity();

                // Animation edits share the global undo stack, so Ctrl+Z/Y remain available
                // there; the node editor has its own undo and must never reach the scene stack.
                case Key.Z when control && !textEntry && !nodeEditor:
                    UndoManager.Undo();
                    if (MainWindowViewModel.vm != null)
                        MainWindowViewModel.vm.RecentControlsText = "(Ctrl + Z) : Undo";
                    return true;

                case Key.Y when control && !textEntry && !nodeEditor:
                    UndoManager.Redo();
                    if (MainWindowViewModel.vm != null)
                        MainWindowViewModel.vm.RecentControlsText = "(Ctrl + Y) : Redo";
                    return true;

                case Key.S when control:
                    MainWindowViewModel.vm?.SaveProjectFromShortcut();
                    return true;

                default:
                    return false;
            }
        }

        private static bool DeleteSelectedEntity()
        {
            // Only ever act on an explicitly selected entity: Selection.Entity defaults to
            // uint.MaxValue and an entity selection sets the type.
            World? deleteWorld = Selection.EntityWorld;
            if (Selection.SelectedType != SelectionType.Entity || deleteWorld == null ||
                !WorldManager.IsWorldLoaded(deleteWorld) || !deleteWorld.EntityExists(Selection.Entity))
            {
                return false;
            }

            uint id = Selection.Entity;
            UndoManager.Execute(new RemoveEntityCommand(id, deleteWorld));
            Selection.Clear();
            if (MainWindowViewModel.vm != null)
                MainWindowViewModel.vm.RecentControlsText = $"(Delete) : Removed Entity {id}";
            return true;
        }

        private static bool DuplicateSelectedEntity()
        {
            if (Selection.SelectedType != SelectionType.Entity || Selection.Entity == uint.MaxValue ||
                Selection.EntityWorld is not { } duplicateWorld ||
                !WorldManager.IsWorldLoaded(duplicateWorld) || !duplicateWorld.EntityExists(Selection.Entity))
            {
                return false;
            }

            uint id = Selection.Entity;
            UndoManager.Execute(new DuplicateEntityCommand(id, duplicateWorld));
            if (MainWindowViewModel.vm != null)
                MainWindowViewModel.vm.RecentControlsText = $"(Ctrl + D) : Duplicate Entity {id}";
            return true;
        }

        private static bool IsInside<T>(Visual? source) where T : Visual
        {
            for (Visual? current = source; current != null; current = current.GetVisualParent())
                if (current is T) return true;
            return false;
        }
    }
}
