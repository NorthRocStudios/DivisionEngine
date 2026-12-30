//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components.FieldAttributes;

namespace DivisionEngine.Components.SDFs.Domains
{
    /// <summary>
    /// Repeats the entity's SDF shape (primitive, fractal or <see cref="DSDFInstance"/>)
    /// on an axis-aligned cartesian grid without instancing the shape. The field is
    /// evaluated once per sample: the local query point is wrapped into the nearest
    /// repetition cell, so an infinite grid costs the same as a single object.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One component covers both uniform (infinite) and limited box repetition:
    /// leave <see cref="limits"/> at zero for an infinite grid, or set a total copy
    /// count per axis to limit the grid. A zero <see cref="spacing"/> axis stops
    /// repetition on that axis, so a component can repeat on X and Z while leaving Y
    /// untouched.
    /// </para>
    /// <para>
    /// Repetition happens in the entity's local space, before the shape is evaluated,
    /// so entity translation, rotation and scaling apply to the whole grid. Put the
    /// shape inside one cell (roughly, its half extent should not exceed half the
    /// spacing) or neighbouring copies overlap and the wrapped field is no longer an
    /// exact distance.
    /// </para>
    /// <para>
    /// The component applies to whatever the entity renders: primitives, fractals and
    /// <see cref="DSDFInstance"/> models. Terrain and infinite planes are not repeated.
    /// If an entity also has <see cref="SDFRotationalRepeat"/>, box repetition wins.
    /// </para>
    /// </remarks>
    public class SDFBoxRepeat : IComponent
    {
        /// <summary>
        /// Repetition cell size on each axis, in entity-local units. A zero axis is
        /// not repeated.
        /// </summary>
        [Header("Box Repeat")]
        [Tooltip("Size of one repetition cell on each axis. A zero axis is not repeated.")]
        public float3 spacing = new float3(2f, 2f, 2f);

        /// <summary>
        /// Total number of copies on each axis, centred on the entity. Zero means
        /// unlimited (uniform infinite repetition). Fractions are rounded to whole
        /// copies and negative values are treated as zero. Odd counts keep a copy at
        /// the entity origin; even counts straddle it by half a cell.
        /// </summary>
        [Tooltip("Total copies per axis, centred on the entity. 0 = unlimited (uniform infinite repetition). Even counts straddle the origin by half a cell.")]
        public float3 limits = new float3(0f, 0f, 0f);

        /// <inheritdoc />
        public IComponent Clone() => new SDFBoxRepeat
        {
            spacing = spacing,
            limits = limits,
        };
    }
}
