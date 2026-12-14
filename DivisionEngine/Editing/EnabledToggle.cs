//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.Editor.Undo;
using System;

namespace DivisionEngine.Editor.Editing
{
    /// <summary>
    /// The one path editor chrome uses to switch an entity's <see cref="Enabled"/> component
    /// on or off. The world window's eye button, the properties window's header checkbox and
    /// the component's own field row all go through here, so every shortcut records the same
    /// undo entry and every other window is told to refresh.
    /// </summary>
    internal static class EnabledToggle
    {
        /// <summary>
        /// Raised after an entity's enabled state changed through editor chrome, with the
        /// entity that changed. Listeners refresh their own copy of the value.
        /// </summary>
        public static event Action<World?, uint>? Changed;

        /// <summary>
        /// Whether chrome should offer the shortcut for an entity: it has to own the
        /// component, because the shortcuts are "<see cref="Enabled"/> is present" only.
        /// </summary>
        /// <param name="world">World to inspect, may be null.</param>
        /// <param name="entityId">Entity to inspect.</param>
        public static bool CanToggle(World? world, uint entityId) =>
            world != null
            && entityId != uint.MaxValue
            && world.HasComponent<Enabled>(entityId);

        /// <summary>
        /// Live enabled state of an entity. Entities without the component are enabled.
        /// </summary>
        /// <param name="world">World to inspect, may be null.</param>
        /// <param name="entityId">Entity to inspect.</param>
        public static bool IsEnabled(World? world, uint entityId) =>
            world == null || world.IsEntityEnabled(entityId);

        /// <summary>
        /// Applies a new enabled state and records it on the undo stack. No-op when the entity
        /// has no <see cref="Enabled"/> component or already has the requested value.
        /// </summary>
        /// <param name="entityId">Entity to change.</param>
        /// <param name="isEnabled">New state.</param>
        /// <returns>True when the component value changed.</returns>
        public static bool Set(uint entityId, bool isEnabled)
            => Set(WorldManager.CurrentWorld, entityId, isEnabled);

        /// <summary>
        /// Applies a new enabled state in the entity's own world.
        /// </summary>
        public static bool Set(World? world, uint entityId, bool isEnabled)
        {
            Enabled? component = world?.GetComponent<Enabled>(entityId);
            if (component == null || component.isEnabled == isEnabled) return false;

            bool previous = component.isEnabled;

            // Update the live value first, then push the command. ModifyFieldCommand.Do()
            // re-applies the same value, so a later undo restores the previous one.
            component.isEnabled = isEnabled;
            UndoManager.Execute(new ModifyFieldCommand(entityId, typeof(Enabled),
                nameof(Enabled.isEnabled), previous, isEnabled, world));

            Changed?.Invoke(world, entityId);
            return true;
        }

        /// <summary>
        /// Re-broadcasts a change that was made somewhere else (the inspector's own field row),
        /// so the shortcuts in every window catch up with it.
        /// </summary>
        /// <param name="entityId">Entity whose state was edited directly.</param>
        public static void NotifyEdited(World? world, uint entityId) => Changed?.Invoke(world, entityId);
    }
}
