//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine
{
    /// <summary>
    /// The world whose systems are currently executing. System callbacks run inside a
    /// scope so the global <see cref="W"/> helpers address that system's own world instead
    /// of whichever world happens to be active in the editor.
    /// </summary>
    public static class WorldContext
    {
        [ThreadStatic] private static World? current;

        /// <summary>
        /// The executing world, falling back to the active world outside a callback.
        /// </summary>
        public static World? Current => current ?? WorldManager.CurrentWorld;

        /// <summary>Whether a callback scope is active on this thread.</summary>
        public static bool IsScoped => current != null;

        /// <summary>
        /// Makes <paramref name="world"/> the ambient world until the returned scope is
        /// disposed. Scopes nest; every callback restores the previous value.
        /// </summary>
        public static Scope Enter(World? world)
        {
            Scope scope = new(current);
            current = world;
            return scope;
        }

        /// <summary>A pushed ambient world that restores the previous value when disposed.</summary>
        public readonly struct Scope : IDisposable
        {
            private readonly World? previous;

            internal Scope(World? previous) => this.previous = previous;

            public void Dispose() => current = previous;
        }
    }
}
