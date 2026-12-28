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
    /// Entity-based gas source for the fire/smoke system. The emitter's Transform position is
    /// used as its world-space centre and its rotation orients box emitters and the emission
    /// velocity. Enabled FluidEmitter entities take precedence over the FluidSettings preset's
    /// implicit emitter. Emission is GPU-side; no per-frame readback is involved.
    /// </summary>
    public class FluidEmitter : IComponent
    {
        /// <summary>Analytic source volume shape.</summary>
        public enum EmitterShape
        {
            Sphere = 0,
            Box = 1,
        }

        [Foldout("Fluid Emitter", true)]
        [Tooltip("Enable this emitter. Disabled emitters are not uploaded.")]
        public bool emitterEnabled = true;
        [Tooltip("Sphere (uses Emitter Radius) or box (uses Emitter Half Extents); both follow the entity Transform rotation.")]
        public EmitterShape emitterShape = EmitterShape.Sphere;
        [Tooltip("Sphere radius in metres.")]
        [Range(0.01f, 8f)] public float emitterRadius = 0.35f;
        [Tooltip("Box half extents in metres (local X, Y, Z).")]
        public float3 emitterHalfExtents = new float3(0.35f, 0.2f, 0.35f);
        [Tooltip("Smoke density injected per second inside the source volume.")]
        [Range(0f, 20f)] public float emitterSmokeRate = 2.8f;
        [Tooltip("Injected gas temperature in Kelvin; values above Fluid Settings > Ignition Temperature ignite fuel.")]
        [Range(300f, 2000f)] public float emitterTemperatureK = 1400f;
        [Tooltip("Fuel fraction injected into the volume (0 = smoke only).")]
        [Range(0f, 1f)] public float emitterFuel = 0.85f;
        [Tooltip("Extra soot/smoke produced per unit of fuel burned by combustion.")]
        [Range(0f, 3f)] public float emitterSootYield = 0.9f;
        [Tooltip("World-space emission velocity in m/s, oriented by the Transform rotation.")]
        public float3 emitterVelocity = new float3(0f, 0.8f, 0f);
        [Tooltip("Outward radial burst speed in m/s at the emitter edge; 0 = no radial kick.")]
        [Range(0f, 12f)] public float emitterRadialSpeed = 0f;
        [Tooltip("Seconds after reset before the emitter turns on.")]
        [Range(0f, 60f)] public float emitterStartTime = 0f;
        [Tooltip("Emission duration in seconds; 0 = continuous.")]
        [Range(0f, 60f)] public float emitterDuration = 0f;
        [Tooltip("Fire strength: 0 = smoke/steam only, 1 = normal flame. Also scales the fire light cast on smoke.")]
        [Range(0f, 4f)] public float emitterFireStrength = 1f;

        public IComponent Clone() => new FluidEmitter
        {
            emitterEnabled = emitterEnabled,
            emitterShape = emitterShape,
            emitterRadius = emitterRadius,
            emitterHalfExtents = emitterHalfExtents,
            emitterSmokeRate = emitterSmokeRate,
            emitterTemperatureK = emitterTemperatureK,
            emitterFuel = emitterFuel,
            emitterSootYield = emitterSootYield,
            emitterVelocity = emitterVelocity,
            emitterRadialSpeed = emitterRadialSpeed,
            emitterStartTime = emitterStartTime,
            emitterDuration = emitterDuration,
            emitterFireStrength = emitterFireStrength,
        };
    }
}
