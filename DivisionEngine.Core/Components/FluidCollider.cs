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
    /// Simple analytic obstacle for the fire/smoke solver. Colliders are fluid-local and
    /// intentionally do not evaluate arbitrary DSDF geometry. The Transform position is the
    /// shape centre and its rotation orients box/capsule/plane colliders; plane colliders
    /// block the half-space behind their local +Y normal.
    /// </summary>
    public class FluidCollider : IComponent
    {
        /// <summary>Analytic collider shape.</summary>
        public enum ColliderShape
        {
            Sphere = 0,
            Box = 1,
            Capsule = 2,
            Plane = 3,
        }

        [Foldout("Fluid Collider", true)]
        [Tooltip("Enable this collider. Disabled colliders are not uploaded.")]
        public bool colliderEnabled = true;
        [Tooltip("Sphere, oriented box, Y-axis capsule, or half-space plane (blocks the negative side of its rotated +Y normal).")]
        public ColliderShape colliderShape = ColliderShape.Sphere;
        [Tooltip("Sphere or capsule radius in metres.")]
        [Range(0.02f, 32f)] public float colliderRadius = 0.6f;
        [Tooltip("Box half extents in metres (local X, Y, Z).")]
        public float3 colliderHalfExtents = new float3(0.6f, 0.6f, 0.6f);
        [Tooltip("Half length of the capsule's cylindrical section in metres (total half height = this + collider radius).")]
        [Range(0f, 32f)] public float colliderHalfHeight = 0.8f;

        public IComponent Clone() => new FluidCollider
        {
            colliderEnabled = colliderEnabled,
            colliderShape = colliderShape,
            colliderRadius = colliderRadius,
            colliderHalfExtents = colliderHalfExtents,
            colliderHalfHeight = colliderHalfHeight,
        };
    }
}
