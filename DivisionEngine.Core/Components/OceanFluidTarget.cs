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
    /// Marks an entity as an Ocean Fluid hero target. The first enabled target that is a
    /// cage anchor defines the bounded FLIP cage and hull collider; additional targets
    /// (for example separate cabin primitives) can share the automatic sail motion.
    /// Add this to the boat/object; the Ocean Settings checkbox alone is enough for a
    /// static fallback anchor, but a moving target is what produces a wake.
    /// </summary>
    public class OceanFluidTarget : IComponent
    {
        [Foldout("Ocean Fluid Target", true)]
        [Tooltip("When enabled, the engine sails this entity along the auto-sail direction at the auto-sail speed on each fixed 60 Hz step. Leave off when your own code moves the Transform.")]
        public bool autoSail = false;
        [Tooltip("Auto-sail speed in metres per second.")]
        [Range(0f, 20f)] public float autoSailSpeed = 1.5f;
        [Tooltip("World-space auto-sail direction in XZ; normalised by the runtime.")]
        public float3 autoSailDirection = new float3(1f, 0f, 0f);
        [Tooltip("Use this entity as the cage anchor and analytic collider. Disable on extra boat primitives that only need to follow the auto-sail motion.")]
        public bool cageAnchor = true;
        [Tooltip("Analytic ellipsoid collider half extents in the target's local frame (X = length, Y = height, Z = beam). Zero disables the collider.")]
        public float3 colliderRadii = new float3(2.2f, 0.55f, 0.85f);
        [Tooltip("Collider centre offset from the entity Transform, in local metres.")]
        [EndFoldout] public float3 colliderOffset = new float3(0f, 0.15f, 0f);

        public IComponent Clone() => new OceanFluidTarget
        {
            autoSail = autoSail,
            autoSailSpeed = autoSailSpeed,
            autoSailDirection = autoSailDirection,
            cageAnchor = cageAnchor,
            colliderRadii = colliderRadii,
            colliderOffset = colliderOffset,
        };
    }
}
