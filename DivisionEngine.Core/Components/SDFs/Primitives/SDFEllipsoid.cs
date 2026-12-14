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
    /// Represents an axis-aligned ellipsoid SDF. The radii are half extents along X, Y and Z.
    /// </summary>
    public class SDFEllipsoid : IComponent
    {
        public float3 radii = new float3(1f, 0.6f, 1.2f);

        public IComponent Clone() => new SDFEllipsoid
        {
            radii = radii,
        };
    }
}
