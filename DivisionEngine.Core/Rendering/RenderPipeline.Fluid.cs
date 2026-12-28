//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.MathUtilities;
using DivisionEngine.Rendering.Fluid;
using DivisionEngine.Rendering.Terrain;
using DivisionEngine.Systems;

namespace DivisionEngine.Rendering
{
    /// <summary>
    /// Fire/smoke runtime: bounded world-anchored Eulerian gas simulation, GPU-only
    /// ping-pong state, terrain/analytic collision snapshots, a half/full-res volumetric
    /// trace and a full-res depth-aware composite. All resources are allocated lazily and
    /// only while an enabled FluidSettings component exists; the off state allocates,
    /// uploads and dispatches nothing.
    /// </summary>
    public partial class RenderPipeline
    {
        private RWTexture3D<float4>? fluidVelocityA;
        private RWTexture3D<float4>? fluidVelocityB;
        private RWTexture3D<float4>? fluidScalarA;
        private RWTexture3D<float4>? fluidScalarB;
        private RWTexture3D<float4>? fluidPressureA;
        private RWTexture3D<float4>? fluidPressureB;
        private RWTexture3D<float4>? fluidDivergence;
        private RWTexture2D<float4>? fluidTraceTex;
        private RWTexture2D<float4>? fluidCompositeTex;
        private RWTexture2D<float4>? fluidDummy2D;
        private StructuredBuffer<FluidEmitterDTO>? fluidEmitterBuffer;
        private StructuredBuffer<FluidColliderDTO>? fluidColliderBuffer;
        private StructuredBuffer<float4>? fluidFloorBuffer;

        private int fluidSimResolution;
        private int fluidPressureResolution;
        private int fluidTraceWidth;
        private int fluidTraceHeight;
        private float3 fluidBoxMin;
        private float3 fluidBoxSize;
        private float fluidSimTime;
        private bool fluidScalarReadIsA = true;
        private bool fluidNeedsReset = true;
        private bool fluidDebugCompositeActive;
        private int fluidLastSeed = int.MinValue;
        private int fluidLastResetToken = int.MinValue;
        private int fluidLastPreset = int.MinValue;
        private float3 fluidLastAnchor;
        private float3 fluidLastDomainSize;
        private World? fluidLastWorld;
        private int fluidEmitterCount;
        private int fluidColliderCount;
        private float fluidFireLightStrength;
        private float3 fluidFireLightPosition;
        private float fluidFireLightRadius = 1.2f;
        private float3 fluidFireSourcePosition;
        private float fluidFireSourceRadius = 0.4f;
        private float fluidFireSourceHeight = 1f;
        private float fluidFireSourceStrength;
        private float fluidFireSourceTemperatureK = 1600f;

        private int fluidFloorTerrainVersion = -1;
        private int fluidFloorResolution;
        private float3 fluidFloorAnchor;
        private float3 fluidFloorSize;
        private bool fluidFloorGround;
        private bool fluidFloorTerrain;
        private int fluidFramesSinceFloorBake;
        private bool fluidTerrainWarningLogged;
        private float4[]? fluidFloorData;
        private FluidMemoryStats lastFluidMemoryStats;

        /// <summary>Requests a deterministic reset of the gas field on the next active frame.</summary>
        public void ResetFluidSimulation()
        {
            fluidNeedsReset = true;
        }

        private static bool FluidSameFloat3(float3 a, float3 b) => a.x == b.x && a.y == b.y && a.z == b.z;

        private FluidSettings? FindActiveFluidSettings(World? world)
        {
            if (world == null) return null;
            foreach ((uint id, FluidSettings settings) in world.QueryData<FluidSettings>())
            {
                if (!world.IsEntityEnabled(id)) continue;
                if (settings.fluidEnabled) return settings;
            }
            return null;
        }

        private void ReleaseFluidResources()
        {
            SafeDispose(fluidVelocityA, nameof(fluidVelocityA));
            SafeDispose(fluidVelocityB, nameof(fluidVelocityB));
            SafeDispose(fluidScalarA, nameof(fluidScalarA));
            SafeDispose(fluidScalarB, nameof(fluidScalarB));
            SafeDispose(fluidPressureA, nameof(fluidPressureA));
            SafeDispose(fluidPressureB, nameof(fluidPressureB));
            SafeDispose(fluidDivergence, nameof(fluidDivergence));
            SafeDispose(fluidTraceTex, nameof(fluidTraceTex));
            SafeDispose(fluidCompositeTex, nameof(fluidCompositeTex));
            SafeDispose(fluidDummy2D, nameof(fluidDummy2D));
            SafeDispose(fluidEmitterBuffer, nameof(fluidEmitterBuffer));
            SafeDispose(fluidColliderBuffer, nameof(fluidColliderBuffer));
            SafeDispose(fluidFloorBuffer, nameof(fluidFloorBuffer));
            fluidVelocityA = fluidVelocityB = null;
            fluidScalarA = fluidScalarB = null;
            fluidPressureA = fluidPressureB = null;
            fluidDivergence = null;
            fluidTraceTex = null;
            fluidCompositeTex = null;
            fluidDummy2D = null;
            fluidEmitterBuffer = null;
            fluidColliderBuffer = null;
            fluidFloorBuffer = null;
            fluidSimResolution = 0;
            fluidPressureResolution = 0;
            fluidTraceWidth = 0;
            fluidTraceHeight = 0;
            fluidFramesSinceFloorBake = 0;
            fluidFloorData = null;
            fluidFloorTerrainVersion = -1;
            fluidFloorResolution = 0;
            fluidScalarReadIsA = true;
            fluidNeedsReset = true;
            fluidLastSeed = int.MinValue;
            fluidLastResetToken = int.MinValue;
            fluidLastPreset = int.MinValue;
            fluidLastWorld = null;
            fluidDebugCompositeActive = false;
            fluidEmitterCount = 0;
            fluidColliderCount = 0;
            fluidFireLightStrength = 0f;
            fluidFireSourceStrength = 0f;
            fluidFireSourceHeight = 1f;
            fluidFireSourceRadius = 0.4f;
            fluidFireSourcePosition = new float3(0f);
            fluidFireSourceTemperatureK = 1600f;
        }

        /// <summary>
        /// Snapshot of the active fluid volume's memory footprint for the editor memory profiler.
        /// Does not read back any simulated field and does not allocate. Takes the renderer lock
        /// only when it is free; otherwise it returns the last UI-thread snapshot so opening the
        /// profiler never stalls a frame.
        /// </summary>
        public FluidMemoryStats GetFluidMemoryStats()
        {
            if (!SyncLock.TryEnter()) return lastFluidMemoryStats;
            try
            {
                if (fluidVelocityA == null || fluidScalarA == null || fluidPressureA == null ||
                    fluidDivergence == null || fluidSimResolution <= 0)
                {
                    lastFluidMemoryStats = default;
                    return lastFluidMemoryStats;
                }

                long n = fluidSimResolution;
                long p = fluidPressureResolution;
                // 4 full-resolution RGBA32F fields (velocity A/B, scalar A/B) + 3 half-resolution
                // RGBA32F fields (pressure A/B, divergence).
                long fieldBytes = (4L * n * n * n + 3L * p * p * p) * 16L;
                long traceBytes = (long)fluidTraceWidth * fluidTraceHeight * 16L;
                long compositeBytes = fluidCompositeTex != null
                    ? (long)fluidCompositeTex.Width * fluidCompositeTex.Height * 16L
                    : 0L;
                // Structured buffers: float4 floor field + fixed emitter/collider DTO arrays.
                long bufferBytes = n * n * 16L
                    + FluidConstants.MaxEmitters * 6L * 16L
                    + FluidConstants.MaxColliders * 3L * 16L;
                long cpuFloorBytes = fluidFloorData != null ? fluidFloorData.Length * 16L : 0L;
                lastFluidMemoryStats = new FluidMemoryStats(
                    true, fluidSimResolution, fluidPressureResolution, fieldBytes, traceBytes + compositeBytes,
                    bufferBytes, cpuFloorBytes, fluidTraceWidth, fluidTraceHeight,
                    fluidCompositeTex?.Width ?? 0, fluidCompositeTex?.Height ?? 0);
                return lastFluidMemoryStats;
            }
            finally
            {
                SyncLock.Exit();
            }
        }

        /// <summary>Disposes all fluid targets and buffers. Called from CleanupResources.</summary>
        private void DisposeFluidResources()
        {
            ReleaseFluidResources();
        }

        private void CreateFluidSimTargets(int resolution)
        {
            ReleaseFluidResources();
            DivisionComputeContext context = Context!;
            int pressureResolution = System.Math.Max(24, resolution / 2);
            fluidVelocityA = context.CreateRWTexture3D<float4>(resolution, resolution, resolution);
            fluidVelocityB = context.CreateRWTexture3D<float4>(resolution, resolution, resolution);
            fluidScalarA = context.CreateRWTexture3D<float4>(resolution, resolution, resolution);
            fluidScalarB = context.CreateRWTexture3D<float4>(resolution, resolution, resolution);
            // Pressure and divergence live on a half-resolution grid: the dominant cost of
            // the solver is the Poisson solve, and a smooth pressure gradient reconstructed
            // on the full grid loses no visible advection detail.
            fluidPressureA = context.CreateRWTexture3D<float4>(pressureResolution, pressureResolution, pressureResolution);
            fluidPressureB = context.CreateRWTexture3D<float4>(pressureResolution, pressureResolution, pressureResolution);
            fluidDivergence = context.CreateRWTexture3D<float4>(pressureResolution, pressureResolution, pressureResolution);
            fluidEmitterBuffer = context.CreateStructuredBuffer(new FluidEmitterDTO[FluidConstants.MaxEmitters]);
            fluidColliderBuffer = context.CreateStructuredBuffer(new FluidColliderDTO[FluidConstants.MaxColliders]);
            fluidFloorBuffer = context.CreateStructuredBuffer(new float4[resolution * resolution]);
            fluidSimResolution = resolution;
            fluidPressureResolution = pressureResolution;
            fluidNeedsReset = true;
        }

        private void EnsureFluidRenderTargets(int width, int height, float traceScale)
        {
            int traceW = System.Math.Max(1, (int)System.MathF.Round(width * traceScale));
            int traceH = System.Math.Max(1, (int)System.MathF.Round(height * traceScale));
            traceW = System.Math.Min(traceW, width);
            traceH = System.Math.Min(traceH, height);
            if (fluidTraceTex == null || fluidTraceTex.Width != traceW || fluidTraceTex.Height != traceH)
            {
                SafeDispose(fluidTraceTex, nameof(fluidTraceTex));
                fluidTraceTex = Context!.CreateRWTexture2D<float4>(traceW, traceH);
                fluidTraceWidth = traceW;
                fluidTraceHeight = traceH;
            }
            if (fluidCompositeTex == null || fluidCompositeTex.Width != width || fluidCompositeTex.Height != height)
            {
                SafeDispose(fluidCompositeTex, nameof(fluidCompositeTex));
                fluidCompositeTex = Context!.CreateRWTexture2D<float4>(width, height);
            }
        }

        private void EnsureFluidFloorField(World world, FluidSettings settings, int resolution,
            float3 boxMin, float3 boxSize)
        {
            bool geometryChanged = fluidFloorBuffer == null || fluidFloorResolution != resolution ||
                !FluidSameFloat3(fluidFloorAnchor, boxMin) || !FluidSameFloat3(fluidFloorSize, boxSize) ||
                fluidFloorGround != settings.fluidGroundCollision || fluidFloorTerrain != settings.fluidTerrainCollision;
            // Only the heightmap DataVersion is a meaningful trigger. ChunkInfoVersion is
            // bumped by the terrain streamer on every update (even when no height changed),
            // so using it here made the fluid floor rebake every 8 frames forever. That
            // churned a 256 KiB LOH array + 16k terrain samples + an upload per bake while
            // the editor sat idle, which showed up as steady CPU-memory growth in the
            // editor. Reuse the scratch array as well so streaming updates allocate nothing.
            int terrainVersion = TerrainSystem.DataVersion;
            bool terrainChanged = settings.fluidTerrainCollision && fluidFloorTerrainVersion != terrainVersion;
            if (!geometryChanged && !terrainChanged)
            {
                fluidFramesSinceFloorBake++;
                return;
            }
            // Terrain chunk streaming bumps the version frequently during a warmup. Rebuild
            // immediately on a domain/settings change, otherwise throttle to a low cadence.
            if (!geometryChanged && fluidFloorBuffer != null && fluidFramesSinceFloorBake < 8)
            {
                fluidFramesSinceFloorBake++;
                return;
            }

            if (fluidFloorData == null || fluidFloorData.Length != resolution * resolution)
                fluidFloorData = new float4[resolution * resolution];
            float4[] data = fluidFloorData;
            float baseFloor = settings.fluidGroundCollision ? boxMin.y : -1e20f;
            TerrainDTO[]? metas = settings.fluidTerrainCollision ? TerrainSystem.AllTerrainMetadata : null;
            float4[]? heights = settings.fluidTerrainCollision ? TerrainSystem.AllTerrainData : null;
            int4[]? chunkInfo = settings.fluidTerrainCollision ? TerrainSystem.AllTerrainChunkInfo : null;
            bool useTerrain = metas is { Length: > 0 } && heights is { Length: > 0 } && chunkInfo is { Length: > 0 };
            for (int z = 0; z < resolution; z++)
            {
                float wz = boxMin.z + (z + 0.5f) / resolution * boxSize.z;
                for (int x = 0; x < resolution; x++)
                {
                    float wx = boxMin.x + (x + 0.5f) / resolution * boxSize.x;
                    float floor = baseFloor;
                    float terrainY = baseFloor;
                    float foundFlag = 0f;
                    if (useTerrain)
                    {
                        for (int t = 0; t < metas!.Length; t++)
                        {
                            TerrainDTO meta = metas[t];
                            float2 localXZ = new float2(wx - meta.position.x, wz - meta.position.z);
                            if (meta.worldSpace == 0 &&
                                (System.MathF.Abs(localXZ.x) > meta.size || System.MathF.Abs(localXZ.y) > meta.size))
                                continue;
                            try
                            {
                                float4 sample = TerrainSampling.Sample(meta, heights!, chunkInfo!, localXZ, out int found, out _);
                                if (found == 0) continue;
                                float worldY = meta.position.y + sample.x;
                                if (!float.IsFinite(worldY)) continue;
                                terrainY = worldY;
                                foundFlag = 1f;
                                if (worldY > floor) floor = worldY;
                                break;
                            }
                            catch (Exception ex)
                            {
                                if (!fluidTerrainWarningLogged)
                                {
                                    fluidTerrainWarningLogged = true;
                                    Debug.Warning("Fluid: terrain heightfield collision sample failed; falling back to the anchor floor", ex);
                                }
                                break;
                            }
                        }
                    }
                    data[z * resolution + x] = new float4(floor, terrainY, foundFlag, 0f);
                }
            }
            fluidFloorBuffer!.SetData(data);
            fluidFloorResolution = resolution;
            fluidFloorAnchor = boxMin;
            fluidFloorSize = boxSize;
            fluidFloorGround = settings.fluidGroundCollision;
            fluidFloorTerrain = settings.fluidTerrainCollision;
            fluidFloorTerrainVersion = terrainVersion;
            fluidFramesSinceFloorBake = 0;
        }

        /// <summary>Debug/test probe: samples the CPU copy of the baked collision floor at a world XZ.</summary>
        public bool TrySampleFluidFloor(float worldX, float worldZ, out float floorY, out float terrainY, out bool terrainFound)
        {
            floorY = terrainY = 0f;
            terrainFound = false;
            if (fluidFloorData == null || fluidFloorResolution <= 0) return false;
            int ix = (int)((worldX - fluidFloorAnchor.x) / fluidFloorSize.x * fluidFloorResolution);
            int iz = (int)((worldZ - fluidFloorAnchor.z) / fluidFloorSize.z * fluidFloorResolution);
            if (ix < 0 || iz < 0 || ix >= fluidFloorResolution || iz >= fluidFloorResolution) return false;
            float4 sample = fluidFloorData[iz * fluidFloorResolution + ix];
            floorY = sample.x;
            terrainY = sample.y;
            terrainFound = sample.z > 0.5f;
            return true;
        }

        /// <summary>
        /// Debug/test-only readback of the live scalar/velocity/divergence fields. Never called
        /// from the per-frame path; used by the fluid CLI test for NaN, projection and pause checks.
        /// </summary>
        public FluidDiagnostics? ReadFluidDiagnostics()
        {
            if (fluidScalarA == null || fluidVelocityA == null || fluidDivergence == null || fluidSimResolution <= 0)
                return null;
            float4[] scalars = (fluidScalarReadIsA ? fluidScalarA : fluidScalarB!).GetData();
            float4[] velocity = fluidVelocityA.GetData();
            float4[] divergence = fluidDivergence.GetData();
            float maxSmoke = 0f, maxTemp = 0f, maxFuel = 0f, maxFlame = 0f, maxSpeed = 0f, maxDiv = 0f, sumDiv = 0f;
            int nonFinite = 0;
            for (int i = 0; i < scalars.Length; i++)
            {
                float4 s = scalars[i];
                if (!float.IsFinite(s.x) || !float.IsFinite(s.y) || !float.IsFinite(s.z) || !float.IsFinite(s.w)) { nonFinite++; continue; }
                if (s.x > maxSmoke) maxSmoke = s.x;
                float tempK = 300f + System.Math.Clamp(s.y, 0f, 1f) * 1700f;
                if (tempK > maxTemp) maxTemp = tempK;
                if (s.z > maxFuel) maxFuel = s.z;
                if (s.w > maxFlame) maxFlame = s.w;
                float4 v = velocity[i];
                if (!float.IsFinite(v.x) || !float.IsFinite(v.y) || !float.IsFinite(v.z)) { nonFinite++; continue; }
                float speed = System.MathF.Sqrt(v.x * v.x + v.y * v.y + v.z * v.z);
                if (speed > maxSpeed) maxSpeed = speed;
            }
            for (int i = 0; i < divergence.Length; i++)
            {
                float d = divergence[i].x;
                if (!float.IsFinite(d)) { nonFinite++; continue; }
                float ad = System.MathF.Abs(d);
                if (ad > maxDiv) maxDiv = ad;
                sumDiv += ad;
            }
            return new FluidDiagnostics(fluidSimResolution, fluidPressureResolution, fluidSimTime, maxSmoke, maxTemp,
                maxFuel, maxFlame, maxSpeed, maxDiv, divergence.Length > 0 ? sumDiv / divergence.Length : 0f, nonFinite);
        }

        private bool FluidEmitterActiveAt(FluidEmitterDTO emitter, float time)
        {
            if (emitter.timing.z < 0.5f) return false;
            if (time + 0.00001f < emitter.timing.x) return false;
            if (emitter.timing.y > 0f && time >= emitter.timing.x + emitter.timing.y) return false;
            return true;
        }

        private void UpdateFluidActors(World world, FluidSettings settings)
        {
            FluidEmitterDTO[] emitters = new FluidEmitterDTO[FluidConstants.MaxEmitters];
            int emitterCount = 0;
            float maxFireStrength = 0f;
            float3 fireWeightedPosition = new float3(0f);
            float fireWeightSum = 0f;
            float fireRadius = 1.2f;
            float3 sourcePosition = new float3(0f);
            float sourceRadius = 0.4f;
            float sourceHeight = 1f;
            float sourceTemperature = 1600f;

            foreach ((uint id, Transform transform, FluidEmitter emitter) in world.QueryData<Transform, FluidEmitter>())
            {
                if (emitterCount >= FluidConstants.MaxEmitters) break;
                if (!world.IsEntityEnabled(id) || !emitter.emitterEnabled) continue;
                float3 velocity = transform.rotation.RotateVector(emitter.emitterVelocity);
                float3 halfExtents = emitter.emitterShape == FluidEmitter.EmitterShape.Box
                    ? emitter.emitterHalfExtents
                    : new float3(emitter.emitterRadius, emitter.emitterRadius, emitter.emitterRadius);
                emitters[emitterCount++] = new FluidEmitterDTO
                {
                    positionRadius = new float4(transform.position.x, transform.position.y, transform.position.z, emitter.emitterRadius),
                    halfExtentsShape = new float4(halfExtents, emitter.emitterShape == FluidEmitter.EmitterShape.Box ? 1f : 0f),
                    rotation = transform.rotation,
                    velocityRate = new float4(velocity, emitter.emitterSmokeRate),
                    tempFuelRadial = new float4(emitter.emitterTemperatureK, emitter.emitterFuel,
                        emitter.emitterRadialSpeed, emitter.emitterFireStrength),
                    timing = new float4(emitter.emitterStartTime, emitter.emitterDuration, 1f, emitter.emitterSootYield),
                };
                if (emitter.emitterFireStrength > 0f && FluidEmitterActiveAt(emitters[emitterCount - 1], fluidSimTime))
                {
                    float weight = emitter.emitterFireStrength;
                    float emitterRadius = emitter.emitterShape == FluidEmitter.EmitterShape.Box
                        ? System.MathF.Max(emitter.emitterHalfExtents.x, emitter.emitterHalfExtents.z)
                        : emitter.emitterRadius;
                    fireWeightedPosition += (transform.position + new float3(0f, emitterRadius * 0.8f, 0f)) * weight;
                    fireWeightSum += weight;
                    if (weight > maxFireStrength)
                    {
                        maxFireStrength = weight;
                        sourcePosition = transform.position;
                        sourceRadius = emitterRadius;
                        sourceHeight = (0.06f + emitterRadius * 2.6f) * weight;
                        sourceTemperature = emitter.emitterTemperatureK;
                    }
                    fireRadius = System.Math.Max(fireRadius, 0.28f + emitterRadius * 0.9f);
                }
            }

            if (emitterCount == 0 && settings.fluidPreset != FluidSettings.FluidPreset.Custom &&
                FluidPresets.TryCreateImplicitEmitter(settings.fluidPreset, settings.fluidAnchor, out FluidEmitterDTO implicitEmitter,
                    out float implicitFireStrength))
            {
                emitters[emitterCount++] = implicitEmitter;
                if (implicitFireStrength > 0f && FluidEmitterActiveAt(implicitEmitter, fluidSimTime))
                {
                    float radius = implicitEmitter.positionRadius.w;
                    sourcePosition = new float3(implicitEmitter.positionRadius.x, implicitEmitter.positionRadius.y,
                        implicitEmitter.positionRadius.z);
                    sourceRadius = radius;
                    sourceHeight = (0.06f + radius * 2.6f) * implicitFireStrength;
                    sourceTemperature = implicitEmitter.tempFuelRadial.x;
                    fireWeightedPosition = (new float3(implicitEmitter.positionRadius.x,
                        implicitEmitter.positionRadius.y + radius * 0.8f, implicitEmitter.positionRadius.z)) * implicitFireStrength;
                    fireWeightSum = implicitFireStrength;
                    maxFireStrength = implicitFireStrength;
                    fireRadius = System.Math.Max(fireRadius, 0.28f + radius * 0.9f);
                }
            }

            fluidEmitterCount = emitterCount;
            fluidFireLightStrength = maxFireStrength;
            fluidFireLightRadius = fireRadius;
            fluidFireLightPosition = fireWeightSum > 0f
                ? fireWeightedPosition / fireWeightSum
                : settings.fluidAnchor + new float3(0f, 0.5f, 0f);
            fluidFireSourcePosition = maxFireStrength > 0f ? sourcePosition : settings.fluidAnchor + new float3(0f, 0.55f, 0f);
            fluidFireSourceRadius = sourceRadius;
            fluidFireSourceHeight = sourceHeight;
            fluidFireSourceStrength = maxFireStrength;
            fluidFireSourceTemperatureK = sourceTemperature;
            if (emitterCount == 0)
            {
                emitters[0] = default;
                fluidEmitterBuffer!.SetData(emitters.AsSpan(0, 1));
            }
            else
            {
                fluidEmitterBuffer!.SetData(emitters.AsSpan(0, emitterCount));
            }

            FluidColliderDTO[] colliders = new FluidColliderDTO[FluidConstants.MaxColliders];
            int colliderCount = 0;
            if (settings.fluidCollidersEnabled)
            {
                foreach ((uint id, Transform transform, FluidCollider collider) in world.QueryData<Transform, FluidCollider>())
                {
                    if (colliderCount >= FluidConstants.MaxColliders) break;
                    if (!world.IsEntityEnabled(id) || !collider.colliderEnabled) continue;
                    float2 halfExtents = new float2(collider.colliderHalfExtents.x, collider.colliderHalfExtents.y);
                    float4 halfShape = collider.colliderShape switch
                    {
                        FluidCollider.ColliderShape.Box =>
                            new float4(collider.colliderHalfExtents, (float)FluidCollider.ColliderShape.Box),
                        FluidCollider.ColliderShape.Capsule =>
                            new float4(halfExtents.x, collider.colliderHalfHeight, halfExtents.y,
                                (float)FluidCollider.ColliderShape.Capsule),
                        FluidCollider.ColliderShape.Plane =>
                            new float4(0f, 0f, 0f, (float)FluidCollider.ColliderShape.Plane),
                        _ => new float4(collider.colliderRadius, collider.colliderRadius, collider.colliderRadius,
                            (float)FluidCollider.ColliderShape.Sphere),
                    };
                    colliders[colliderCount++] = new FluidColliderDTO
                    {
                        positionRadius = new float4(transform.position, collider.colliderRadius),
                        halfExtentsShape = halfShape,
                        rotation = transform.rotation,
                    };
                }
            }
            fluidColliderCount = colliderCount;
            if (colliderCount == 0)
            {
                colliders[0] = default;
                fluidColliderBuffer!.SetData(colliders.AsSpan(0, 1));
            }
            else
            {
                fluidColliderBuffer!.SetData(colliders.AsSpan(0, colliderCount));
            }
        }

        private void RunFluidSimulation(SDFWorldDTO worldData, GpuTimingCapture? timedCapture)
        {
            World? world = RenderActiveWorld ?? boundWorld;
            FluidSettings? settings = FindActiveFluidSettings(world);
            if (world == null || settings == null)
            {
                if (fluidVelocityA != null || fluidCompositeTex != null || fluidEmitterBuffer != null)
                    ReleaseFluidResources();
                fluidDebugCompositeActive = false;
                return;
            }

            if (settings.fluidPresetApplied != (int)settings.fluidPreset)
            {
                FluidPresets.Apply(settings, settings.fluidPreset);
                Debug.Info($"Fluid: applied preset '{FluidPresets.DisplayName(settings.fluidPreset)}' " +
                    $"(domain {settings.fluidDomainSizeM.x:0.##}x{settings.fluidDomainSizeM.y:0.##}x{settings.fluidDomainSizeM.z:0.##} m, " +
                    $"anchor {settings.fluidAnchor.x:0.##},{settings.fluidAnchor.y:0.##},{settings.fluidAnchor.z:0.##}); " +
                    "inspector fields refresh on reselect");
            }

            int resolution = FluidConstants.ResolveSimulationResolution(settings);
            float3 boxSize = new float3(System.MathF.Max(settings.fluidDomainSizeM.x, 0.25f),
                System.MathF.Max(settings.fluidDomainSizeM.y, 0.25f),
                System.MathF.Max(settings.fluidDomainSizeM.z, 0.25f));
            float3 boxMin = new float3(settings.fluidAnchor.x - boxSize.x * 0.5f, settings.fluidAnchor.y,
                settings.fluidAnchor.z - boxSize.z * 0.5f);

            bool recreate = fluidVelocityA == null || fluidSimResolution != resolution;
            bool reset = fluidNeedsReset || recreate || fluidLastWorld != world ||
                fluidLastSeed != settings.fluidSeed || fluidLastResetToken != settings.fluidResetToken ||
                fluidLastPreset != (int)settings.fluidPreset ||
                !FluidSameFloat3(fluidLastAnchor, boxMin) || !FluidSameFloat3(fluidLastDomainSize, boxSize);
            if (recreate)
            {
                CreateFluidSimTargets(resolution);
                reset = true;
            }

            fluidBoxMin = boxMin;
            fluidBoxSize = boxSize;
            fluidLastAnchor = boxMin;
            fluidLastDomainSize = boxSize;
            fluidLastSeed = settings.fluidSeed;
            fluidLastResetToken = settings.fluidResetToken;
            fluidLastPreset = (int)settings.fluidPreset;
            fluidLastWorld = world;

            EnsureFluidFloorField(world, settings, resolution, boxMin, boxSize);
            UpdateFluidActors(world, settings);

            int pressureResolution = fluidPressureResolution;
            int pressureGroups = (pressureResolution + 3) / 4;
            DivisionShader clear = GetShader(typeof(FluidClearShader));
            clear.SetInt("resolution", resolution);
            clear.SetInt("pressureResolution", pressureResolution);
            clear.SetRWTexture3D("velocityA", fluidVelocityA!);
            clear.SetRWTexture3D("velocityB", fluidVelocityB!);
            clear.SetRWTexture3D("scalarA", fluidScalarA!);
            clear.SetRWTexture3D("scalarB", fluidScalarB!);
            clear.SetRWTexture3D("pressureA", fluidPressureA!);
            clear.SetRWTexture3D("pressureB", fluidPressureB!);
            int groups = (resolution + 3) / 4;
            if (reset)
            {
                clear.Dispatch(clear.FindKernel("ClearAll"), (uint)groups, (uint)groups, (uint)groups);
                fluidSimTime = 0f;
                fluidScalarReadIsA = true;
                fluidNeedsReset = false;
                // Update actor timing/fire focus now that the clock restarted at zero.
                UpdateFluidActors(world, settings);
            }

            if (settings.fluidPaused) return;

            int substeps = FluidConstants.ResolveSubsteps(settings);
            int iterations = FluidConstants.ResolvePressureIterations(settings);
            float dt = FluidConstants.FixedDeltaSeconds / substeps;
            int emitterCount = fluidEmitterCount;
            int colliderCount = fluidColliderCount;
            int groundCollision = settings.fluidGroundCollision ? 1 : 0;
            int collidersEnabled = settings.fluidCollidersEnabled ? 1 : 0;

            DivisionShader force = GetShader(typeof(FluidAdvectForceShader));
            force.SetInt("resolution", resolution);
            force.SetFloat("dt", dt);
            force.SetInt("seed", settings.fluidSeed);
            force.SetInt("emitterCount", emitterCount);
            force.SetInt("colliderCount", colliderCount);
            force.SetInt("groundCollision", groundCollision);
            force.SetInt("collidersEnabled", collidersEnabled);
            force.SetVector("boxMin", boxMin);
            force.SetVector("boxSize", boxSize);
            force.SetFloat("buoyancy", settings.fluidBuoyancy);
            force.SetVector("wind", settings.fluidWind);
            force.SetFloat("windGust", settings.fluidWindGust);
            force.SetFloat("turbulence", settings.fluidTurbulence);
            force.SetFloat("vorticity", settings.fluidVorticity);
            force.SetFloat("damping", settings.fluidVelocityDamping);
            force.SetStructuredBuffer("emitters", fluidEmitterBuffer!);
            force.SetStructuredBuffer("colliders", fluidColliderBuffer!);
            force.SetStructuredBuffer("floorField", fluidFloorBuffer!);

            DivisionShader divergence = GetShader(typeof(FluidDivergenceShader));
            divergence.SetInt("resolution", pressureResolution);
            divergence.SetVector("boxSize", boxSize);
            divergence.SetTexture3D("velocityRead", fluidVelocityB!);
            divergence.SetRWTexture3D("divergenceWrite", fluidDivergence!);

            DivisionShader pressure = GetShader(typeof(FluidPressureShader));
            pressure.SetInt("resolution", pressureResolution);
            pressure.SetVector("boxSize", boxSize);
            pressure.SetFloat("dt", dt);
            pressure.SetTexture3D("divergenceRead", fluidDivergence!);

            DivisionShader gradient = GetShader(typeof(FluidGradientShader));
            gradient.SetInt("resolution", resolution);
            gradient.SetInt("pressureResolution", pressureResolution);
            gradient.SetVector("boxMin", boxMin);
            gradient.SetVector("boxSize", boxSize);
            gradient.SetFloat("dt", dt);
            gradient.SetTexture3D("velocityRead", fluidVelocityB!);
            gradient.SetTexture3D("pressureRead", fluidPressureA!);
            gradient.SetRWTexture3D("velocityWrite", fluidVelocityA!);

            DivisionShader scalar = GetShader(typeof(FluidSimScalarShader));
            scalar.SetInt("resolution", resolution);
            scalar.SetFloat("dt", dt);
            scalar.SetInt("emitterCount", emitterCount);
            scalar.SetInt("colliderCount", colliderCount);
            scalar.SetInt("groundCollision", groundCollision);
            scalar.SetInt("collidersEnabled", collidersEnabled);
            scalar.SetVector("boxMin", boxMin);
            scalar.SetVector("boxSize", boxSize);
            scalar.SetFloat("ignitionTemperature",
                FluidConstants.TemperatureToNormalized(settings.fluidIgnitionTemperatureK));
            scalar.SetFloat("burnRate", settings.fluidBurnRate);
            scalar.SetFloat("heatRelease", settings.fluidHeatRelease);
            scalar.SetFloat("smokeYield", settings.fluidSmokeYield);
            scalar.SetFloat("smokeDissipation", settings.fluidSmokeDissipation);
            scalar.SetFloat("temperatureCooling", settings.fluidTemperatureCooling);
            scalar.SetStructuredBuffer("emitters", fluidEmitterBuffer!);
            scalar.SetStructuredBuffer("colliders", fluidColliderBuffer!);
            scalar.SetStructuredBuffer("floorField", fluidFloorBuffer!);

            // All substeps and solver stages are recorded into one command list. The backend
            // inserts a UAV barrier after every dispatch, so the ping-pong dependencies are
            // preserved while submission overhead stays one list per frame instead of ~30.
            TimedSectionBegin(timedCapture, GpuTimingCapture.SlotFluidSim);
            using (DivisionCommandList list = Context!.DirectQueue.CreateCommandList())
            {
                for (int substep = 0; substep < substeps; substep++)
                {
                    // 1. Semi-Lagrangian velocity advection + forces/sources: A -> B.
                    force.SetFloat("simTime", fluidSimTime);
                    force.SetTexture3D("velocityRead", fluidVelocityA!);
                    force.SetTexture3D("scalarRead", fluidScalarReadIsA ? fluidScalarA! : fluidScalarB!);
                    force.SetRWTexture3D("velocityWrite", fluidVelocityB!);
                    force.Dispatch(list, force.FindKernel("Execute"), (uint)groups, (uint)groups, (uint)groups);

                    // 2. Coarse-grid divergence of the intermediate velocity B -> divergence A.
                    divergence.Dispatch(list, divergence.FindKernel("Execute"), (uint)pressureGroups, (uint)pressureGroups, (uint)pressureGroups);

                    // 3. Warm-started Jacobi pressure solve: A->B on even iterations and
                    // B->A on odd; an even iteration count ends in A. Pressure A retains the
                    // previous step's solution as the initial guess (cleared only on reset).
                    for (int iteration = 0; iteration < iterations; iteration++)
                    {
                        bool readA = (iteration & 1) == 0;
                        pressure.SetTexture3D("pressureRead", readA ? fluidPressureA! : fluidPressureB!);
                        pressure.SetRWTexture3D("pressureWrite", readA ? fluidPressureB! : fluidPressureA!);
                        pressure.Dispatch(list, pressure.FindKernel("Execute"), (uint)pressureGroups, (uint)pressureGroups, (uint)pressureGroups);
                    }

                    // 4. Subtract pressure gradient: velocity B -> A (the projected velocity).
                    gradient.Dispatch(list, gradient.FindKernel("Execute"), (uint)groups, (uint)groups, (uint)groups);

                    // 5. Advect scalars through the projected velocity, inject sources,
                    // combust fuel and apply cooling/dissipation: current -> other.
                    scalar.SetFloat("simTime", fluidSimTime);
                    scalar.SetTexture3D("velocityRead", fluidVelocityA!);
                    scalar.SetTexture3D("scalarRead", fluidScalarReadIsA ? fluidScalarA! : fluidScalarB!);
                    scalar.SetRWTexture3D("scalarWrite", fluidScalarReadIsA ? fluidScalarB! : fluidScalarA!);
                    scalar.Dispatch(list, scalar.FindKernel("Execute"), (uint)groups, (uint)groups, (uint)groups);
                    fluidScalarReadIsA = !fluidScalarReadIsA;
                    fluidSimTime += dt;
                }
                list.Submit();
            }
            TimedSectionEnd(timedCapture, GpuTimingCapture.SlotFluidSim);
        }

        private bool RunFluidComposite(SDFWorldDTO worldData, int texWidth, int texHeight, float2 cameraJitter,
            int frameIndex, RWTexture2D<float4>? inputColor, GpuTimingCapture? timedCapture)
        {
            fluidDebugCompositeActive = false;
            World? world = RenderActiveWorld ?? boundWorld;
            FluidSettings? settings = FindActiveFluidSettings(world);
            if (world == null || settings == null || inputColor == null || depthNormalsTex == null ||
                fluidScalarA == null || fluidVelocityA == null || fluidDivergence == null ||
                fluidSimResolution <= 0)
            {
                return false;
            }
            if (CurrentDebugMode != DebugMode.None) return false;

            float traceScale = FluidConstants.ResolveTraceScale(settings);
            EnsureFluidRenderTargets(texWidth, texHeight, traceScale);
            if (fluidTraceTex == null || fluidCompositeTex == null) return false;

            float3 sunDir = worldData.mainLightDir;
            if (sunDir.x == 0f && sunDir.y == 0f && sunDir.z == 0f) sunDir = new float3(0.3f, 0.8f, 0.2f);
            float sunLength = System.MathF.Sqrt(sunDir.x * sunDir.x + sunDir.y * sunDir.y + sunDir.z * sunDir.z);
            if (sunLength > 1e-6f) sunDir = sunDir / sunLength;
            float3 fallbackAmbient = new float3(worldData.skyColor.x, worldData.skyColor.y, worldData.skyColor.z)
                * worldData.skyIntensity * 0.65f;
            float aspect = texWidth / (float)texHeight;
            float flameLightIntensity = settings.fluidFlameLight * fluidFireLightStrength;

            DivisionShader render = GetShader(typeof(FluidRenderShader));
            render.SetFloat("width", texWidth);
            render.SetFloat("height", texHeight);
            render.SetFloat("traceWidth", fluidTraceWidth);
            render.SetFloat("traceHeight", fluidTraceHeight);
            render.SetInt("resolution", fluidSimResolution);
            render.SetVector("camOrigin", worldData.cameraOrigin);
            render.SetVector("camForward", worldData.camForward);
            render.SetVector("camRight", worldData.camRight);
            render.SetVector("camUp", worldData.camUp);
            render.SetFloat("camScreenDist", worldData.camScreenDist);
            render.SetFloat("aspect", aspect);
            render.SetFloat("nearPlane", worldData.nearPlane);
            render.SetFloat("farPlane", worldData.farPlane);
            render.SetVector("boxMin", fluidBoxMin);
            render.SetVector("boxSize", fluidBoxSize);
            render.SetVector("sunDir", sunDir);
            render.SetVector("sunColor", new float3(worldData.sunColor.x, worldData.sunColor.y, worldData.sunColor.z));
            render.SetFloat("sunIntensity", worldData.sunIntensity);
            render.SetFloat("sunGain", 0.4f);
            render.SetFloat("atmosphereExposure", worldData.atmosphereExposure);
            render.SetFloat("skyIntensity", worldData.skyIntensity);
            render.SetVector("skyBaseColor", new float3(worldData.skyColor.x, worldData.skyColor.y, worldData.skyColor.z));
            RWTexture2D<float4>? skyViewTex = atmosphereSkyViewLut ?? atmosphereDummyLut;
            int skyType = skyViewTex != null ? worldData.skyType : 0;
            if (skyViewTex == null)
            {
                fluidDummy2D ??= Context!.CreateRWTexture2D<float4>(1, 1);
                skyViewTex = fluidDummy2D;
            }
            render.SetInt("skyType", skyType);
            render.SetTexture2D("skyView", skyViewTex);
            render.SetVector("ambientColor", fallbackAmbient);
            render.SetFloat("ambientStrength", settings.fluidAmbient);
            render.SetVector("smokeColor", new float3(settings.fluidSmokeColor.x, settings.fluidSmokeColor.y, settings.fluidSmokeColor.z));
            render.SetVector("fireLightColor", new float3(settings.fluidFireColor.x, settings.fluidFireColor.y, settings.fluidFireColor.z));
            render.SetVector("fireLightPos", fluidFireLightPosition);
            render.SetFloat("fireLightRadius", fluidFireLightRadius);
            render.SetFloat("fireLightIntensity", flameLightIntensity);
            render.SetVector("fireSourcePos", fluidFireSourcePosition);
            render.SetFloat("fireSourceRadius", fluidFireSourceRadius);
            render.SetFloat("fireSourceHeight", fluidFireSourceHeight);
            render.SetFloat("fireSourceStrength", fluidFireSourceStrength);
            render.SetFloat("fireSourceTemperatureK", fluidFireSourceTemperatureK);
            render.SetFloat("extinction", settings.fluidExtinction);
            render.SetFloat("anisotropy", settings.fluidAnisotropy);
            render.SetFloat("shadowStrength", settings.fluidShadowStrength);
            render.SetFloat("shadowDistance", settings.fluidShadowDistance);
            render.SetFloat("emissionGain", settings.fluidEmissionGain);
            render.SetFloat("renderGain", settings.fluidRenderGain);
            render.SetInt("viewSteps", FluidConstants.ResolveViewSteps(settings));
            render.SetInt("shadowSteps", FluidConstants.ResolveShadowSteps(settings));
            render.SetInt("debugView", (int)settings.fluidDebugView);
            render.SetInt("frameIndex", frameIndex);
            render.SetInt("seed", settings.fluidSeed);
            render.SetFloat("time", fluidSimTime);
            float detailStrength = settings.fluidDetailStrength;
            RWTexture3D<float4>? detailNoise = cloudBaseNoiseVolume ?? cloudDetailNoiseVolume ?? atmosphereAerialPerspectiveLut;
            if (detailNoise == null)
            {
                // The atmosphere LUT builder normally allocates these; if a world bypasses
                // it, park a valid 3D texture and disable the modulation rather than fail.
                detailNoise = fluidPressureA!;
                detailStrength = 0f;
            }
            render.SetFloat("detailStrength", detailStrength);
            render.SetFloat("detailScale", System.MathF.Max(settings.fluidDetailScaleM, 0.05f));
            render.SetTexture2D("depthNormals", depthNormalsTex);
            render.SetTexture3D("scalarField", fluidScalarReadIsA ? fluidScalarA : fluidScalarB!);
            render.SetTexture3D("velocityField", fluidVelocityA);
            render.SetTexture3D("divergenceField", fluidDivergence);
            render.SetTexture3D("detailNoise", detailNoise);
            render.SetRWTexture2D("traceOut", fluidTraceTex);
            TimedDispatch2D(timedCapture, render, render.FindKernel("Execute"), fluidTraceWidth, fluidTraceHeight,
                GpuTimingCapture.SlotFluidRender);

            DivisionShader resolve = GetShader(typeof(FluidResolveShader));
            resolve.SetFloat("width", texWidth);
            resolve.SetFloat("height", texHeight);
            resolve.SetFloat("traceWidth", fluidTraceWidth);
            resolve.SetFloat("traceHeight", fluidTraceHeight);
            resolve.SetFloat("nearPlane", worldData.nearPlane);
            resolve.SetFloat("farPlane", worldData.farPlane);
            resolve.SetInt("debugView", (int)settings.fluidDebugView);
            resolve.SetTexture2D("sceneColor", inputColor);
            resolve.SetTexture2D("depthNormals", depthNormalsTex);
            resolve.SetTexture2D("fluidTrace", fluidTraceTex);
            resolve.SetRWTexture2D("output", fluidCompositeTex);
            TimedDispatch2D(timedCapture, resolve, resolve.FindKernel("Execute"), texWidth, texHeight,
                GpuTimingCapture.SlotFluidResolve);
            fluidDebugCompositeActive = settings.fluidDebugView != FluidSettings.FluidDebugView.None;
            return true;
        }
    }
}
