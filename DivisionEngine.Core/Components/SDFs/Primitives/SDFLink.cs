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
    /// Represents a chain-link SDF. The link lies in the XY plane; the tube is swept
    /// around a rounded slot along the Y axis.
    /// </summary>
    public class SDFLink : IComponent
    {
        /// <summary>Half length of the straight part of the slot.</summary>
        public float length = 0.6f;

        /// <summary>Distance from the slot centreline to the centre of the tube.</summary>
        public float radius1 = 0.3f;

        /// <summary>Radius of the tube. Keep it below <see cref="radius1"/> so the link has a hole.</summary>
        public float radius2 = 0.1f;

        public IComponent Clone() => new SDFLink
        {
            length = length,
            radius1 = radius1,
            radius2 = radius2,
        };
    }
}
