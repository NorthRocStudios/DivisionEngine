//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components.FieldAttributes;

namespace DivisionEngine.Components
{
    /// <summary>
    /// Lets an entity be switched off without being deleted. A disabled entity keeps all of
    /// its components and data; it simply stops contributing to the world: it is not
    /// rendered, its lights are off, its audio is silent and its scene-level components
    /// (camera, environment, fog, post-processing) are ignored.
    /// </summary>
    /// <remarks>
    /// The component is opt-in. Entities that do not have it are enabled, so worlds authored
    /// before it existed behave exactly as they always did. Use
    /// <see cref="World.IsEntityEnabled"/> to test an entity, because that helper treats a
    /// missing component as enabled.
    /// </remarks>
    public class Enabled : IComponent
    {
        /// <summary>
        /// Creates a component that leaves the entity enabled.
        /// </summary>
        public Enabled()
        {
        }

        /// <summary>
        /// Creates a component with an explicit state.
        /// </summary>
        /// <param name="isEnabled">Whether the entity starts enabled</param>
        public Enabled(bool isEnabled)
        {
            this.isEnabled = isEnabled;
        }

        /// <summary>
        /// Whether the entity takes part in the world.
        /// </summary>
        [Tooltip("Turn this object on or off without deleting it")]
        public bool isEnabled = true;

        public IComponent Clone() => new Enabled
        {
            isEnabled = isEnabled,
        };
    }
}
