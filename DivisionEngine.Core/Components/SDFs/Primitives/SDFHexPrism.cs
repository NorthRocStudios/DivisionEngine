//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Components.SDFs.Primitives
{
    /// <summary>
    /// Represents a hexagonal prism SDF aligned with the Y axis.
    /// </summary>
    public class SDFHexPrism : IComponent
    {
        /// <summary>Circumradius of the hexagonal cross-section.</summary>
        public float radius = 0.8f;

        /// <summary>Half height along the Y axis.</summary>
        public float height = 1.2f;

        public IComponent Clone() => new SDFHexPrism
        {
            radius = radius,
            height = height,
        };
    }
}
