//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System.Runtime.InteropServices;
using DivisionEngine.Components;

namespace DivisionEngine.Rendering.Fluid
{
    /// <summary>
    /// One GPU-side gas emitter record. All vectors are packed into float4 lanes so the
    /// managed and HLSL layouts agree without relying on implicit padding. Built each
    /// step from enabled FluidEmitter entities, or synthesized from the active preset.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FluidEmitterDTO
    {
        /// <summary>xyz = world-space centre, w = sphere radius.</summary>
        public float4 positionRadius;
        /// <summary>xyz = box half extents, w = shape (0 sphere, 1 box).</summary>
        public float4 halfExtentsShape;
        /// <summary>xyzw = local-to-world rotation quaternion.</summary>
        public float4 rotation;
        /// <summary>xyz = world-space emission velocity (m/s), w = smoke density rate (per second).</summary>
        public float4 velocityRate;
        /// <summary>x = temperature (K), y = injected fuel 0..1, z = radial burst speed (m/s), w = fire strength.</summary>
        public float4 tempFuelRadial;
        /// <summary>x = start time (s), y = duration (0 = continuous), z = enabled (1), w = soot/smoke yield.</summary>
        public float4 timing;
    }

    /// <summary>
    /// One GPU-side analytic collider record. Shapes are sphere (0), oriented box (1),
    /// Y-axis capsule (2) and half-space plane (3, blocking the negative side of the
    /// rotated local +Y normal).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FluidColliderDTO
    {
        /// <summary>xyz = world-space centre, w = radius for spheres/capsules.</summary>
        public float4 positionRadius;
        /// <summary>xyz = box half extents or capsule local Y half segment, w = shape.</summary>
        public float4 halfExtentsShape;
        /// <summary>xyzw = local-to-world rotation quaternion.</summary>
        public float4 rotation;
    }

    /// <summary>On-demand solver diagnostics read back from the GPU fields (debug/test only).</summary>
    public readonly record struct FluidDiagnostics(
        int Resolution,
        int PressureResolution,
        float SimTime,
        float MaxSmoke,
        float MaxTemperatureK,
        float MaxFuel,
        float MaxFlame,
        float MaxSpeed,
        float MaxAbsDivergence,
        float MeanAbsDivergence,
        int NonFiniteCount);

    /// <summary>
    /// On-demand accounting of the active fire/smoke volume's memory. Every simulation field
    /// and render target lives in D3D12 textures (VRAM); the only non-trivial CPU-side state is
    /// the collision floor snapshot, which is rewritten from the terrain only when the terrain
    /// data actually changes. Used by the editor memory profiler and tests, never per frame.
    /// </summary>
    public readonly record struct FluidMemoryStats(
        bool Active,
        int Resolution,
        int PressureResolution,
        long FieldBytes,
        long TargetBytes,
        long BufferBytes,
        long CpuFloorSnapshotBytes,
        int TraceWidth,
        int TraceHeight,
        int CompositeWidth,
        int CompositeHeight)
    {
        /// <summary>Total D3D12 memory owned by the fluid volume (fields + render targets + buffers).</summary>
        public long GpuBytes => FieldBytes + TargetBytes + BufferBytes;
        /// <summary>CPU memory held by the collision floor snapshot (settings/DTO objects are tiny and not counted).</summary>
        public long CpuBytes => CpuFloorSnapshotBytes;
    }

    /// <summary>
    /// CPU-baked cell floors for the active fluid volume. x = collision floor world Y,
    /// y = sampled terrain world Y, z = 1 when a terrain sample was found.
    /// </summary>
    public static class FluidConstants
    {
        public const int MaxEmitters = 8;
        public const int MaxColliders = 16;
        public const float FixedDeltaSeconds = 1f / 60f;
        public const float TemperatureMinK = 300f;
        public const float TemperatureMaxK = 2000f;
        public const float TemperatureSpanK = TemperatureMaxK - TemperatureMinK;

        public static float TemperatureToNormalized(float kelvin)
            => System.Math.Clamp((kelvin - TemperatureMinK) / TemperatureSpanK, 0f, 1f);

        public static float NormalizedToTemperature(float normalized)
            => TemperatureMinK + System.Math.Clamp(normalized, 0f, 1f) * TemperatureSpanK;

        public static int ResolveSimulationResolution(FluidSettings settings)
        {
            if (settings.fluidSimResolution > 0) return System.Math.Clamp(settings.fluidSimResolution, 32, 192);
            return settings.fluidQuality switch
            {
                FluidSettings.FluidQuality.Low => 64,
                FluidSettings.FluidQuality.High => 192,
                _ => 128,
            };
        }

        public static int ResolveSubsteps(FluidSettings settings)
        {
            if (settings.fluidSubsteps > 0) return System.Math.Clamp(settings.fluidSubsteps, 1, 4);
            return settings.fluidQuality switch
            {
                FluidSettings.FluidQuality.Low => 1,
                FluidSettings.FluidQuality.High => 2,
                _ => 1,
            };
        }

        public static int ResolvePressureIterations(FluidSettings settings)
        {
            int iterations = settings.fluidPressureIterations > 0
                ? System.Math.Clamp(settings.fluidPressureIterations, 2, 64)
                : settings.fluidQuality switch
                {
                    FluidSettings.FluidQuality.Low => 8,
                    FluidSettings.FluidQuality.High => 16,
                    _ => 12,
                };
            // The ping-pong pressure solve starts reading A and writes B first; an even
            // iteration count leaves the final solution in pressure A for the gradient pass.
            return iterations + (iterations & 1);
        }

        public static float ResolveTraceScale(FluidSettings settings)
        {
            if (settings.fluidTraceScale > 0f) return System.Math.Clamp(settings.fluidTraceScale, 0.25f, 1f);
            return settings.fluidQuality switch
            {
                FluidSettings.FluidQuality.Low => 0.5f,
                FluidSettings.FluidQuality.High => 1f,
                _ => 0.75f,
            };
        }

        public static int ResolveViewSteps(FluidSettings settings)
        {
            if (settings.fluidViewSteps > 0) return System.Math.Clamp(settings.fluidViewSteps, 4, 64);
            return settings.fluidQuality switch
            {
                FluidSettings.FluidQuality.Low => 20,
                FluidSettings.FluidQuality.High => 40,
                _ => 32,
            };
        }

        public static int ResolveShadowSteps(FluidSettings settings)
        {
            if (settings.fluidShadowSteps > 0) return System.Math.Clamp(settings.fluidShadowSteps, 1, 12);
            return settings.fluidQuality switch
            {
                FluidSettings.FluidQuality.Low => 2,
                FluidSettings.FluidQuality.High => 6,
                _ => 4,
            };
        }
    }
}
