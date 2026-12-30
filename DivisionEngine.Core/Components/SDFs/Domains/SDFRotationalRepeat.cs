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
    /// around an axis without instancing the shape. The local query point is rotated
    /// into the nearest angular sector and then offset by <see cref="radius"/>, so a
    /// full ring costs the same as a single object.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The copies sit on a ring of <see cref="radius"/> around the chosen axis, with
    /// <see cref="count"/> evenly spaced copies making one full turn. A primitive
    /// centred on the entity origin needs a non-zero radius to spread its copies
    /// out; a DSDF model whose geometry is already offset from the origin can use a
    /// zero radius to rotate that offset into a ring.
    /// </para>
    /// <para>
    /// Repetition happens in the entity's local space before the shape is evaluated,
    /// so entity translation, rotation and scaling apply to the whole ring. As with
    /// any angular domain repetition, the field is exact while a copy fits inside its
    /// angular sector; larger shapes overlap their neighbours.
    /// </para>
    /// <para>
    /// The component applies to whatever the entity renders: primitives, fractals and
    /// <see cref="DSDFInstance"/> models. Terrain and infinite planes are not repeated.
    /// If an entity also has <see cref="SDFBoxRepeat"/>, box repetition wins and this
    /// component is ignored.
    /// </para>
    /// </remarks>
    public class SDFRotationalRepeat : IComponent
    {
        /// <summary>Axis the copies are arranged around.</summary>
        public enum Axis
        {
            /// <summary>Repeat around the local X axis.</summary>
            X = 0,
            /// <summary>Repeat around the local Y axis.</summary>
            Y = 1,
            /// <summary>Repeat around the local Z axis.</summary>
            Z = 2,
        }

        /// <summary>Number of evenly spaced copies making one full turn around the axis.</summary>
        [Header("Rotational Repeat")]
        [Range(1f, 256f)]
        [Tooltip("Number of evenly spaced copies around the axis.")]
        public int count = 6;

        /// <summary>
        /// Distance from the rotation axis to each copy, in entity-local units. Zero
        /// repeats a shape that is already offset from the axis around the entity origin.
        /// </summary>
        [Min(0f)]
        [Tooltip("Ring radius: distance from the rotation axis to each copy. 0 rotates an already-offset shape around the entity origin.")]
        public float radius = 2f;

        /// <summary>Local axis the copies are arranged around.</summary>
        [Tooltip("Axis the copies are arranged around.")]
        public Axis axis = Axis.Y;

        /// <inheritdoc />
        public IComponent Clone() => new SDFRotationalRepeat
        {
            count = count,
            radius = radius,
            axis = axis,
        };
    }
}
