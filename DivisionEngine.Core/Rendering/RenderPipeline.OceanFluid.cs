//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Ocean Fluid — Stage 1: real local FLIP/APIC water inside a bounded moving cage,
// coupled two-way to the spectral ocean outer surface through a local feedback height/foam
// field, with a particle→SDF sphere-traced render integrated into the ocean G-buffer.
//
// This is deliberately NOT a global FLIP ocean and NOT the Wang 2026 Hamiltonian outer
// solver. The outer surface is the unperturbed spectral c0..c2 field (no Gerstner); the
// FLIP→ocean response is the interim damped 2D wave field in
// RenderPipeline.OceanFluid.cs / OceanFluidFeedbackShader. Stage 2 replaces the outer
// provider and the feedback contract (see artifacts/ocean-fluid/DESIGN.md).
//
// Everything here allocates and dispatches only while the Ocean Settings checkbox is
// on and the ocean pass is enabled; the off state touches no resource and the ocean
// shader early-outs before sampling the feedback texture.
//
using DivisionEngine.Components;
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.MathUtilities;
using DivisionEngine.Rendering.Ocean;

namespace DivisionEngine.Rendering
{
    public partial class RenderPipeline
    {
        /// <summary>Per-invocation --ocean-fluid-diagnostics: on-demand readbacks/timing
        /// lines for the Ocean Fluid module. Never needed for normal rendering.</summary>
        public static bool OceanFluidDiagnostics { get; set; }

        /// <summary>Information the ocean pass and liquid pass need after one Ocean Fluid update.</summary>
        private struct OceanFluidFrameInfo
        {
            public bool FeedbackActive;
            public bool PressureDebug;
            public int DebugView;
            public float Bound;
            public float OriginX;
            public float OriginZ;
            public float FoamGain;
        }

        /// <summary>World-space hull/cage state resolved from the active OceanFluidTarget.</summary>
        private struct OceanFluidTargetState
        {
            public int EntityId;
            public float3 Center;
            public float3 AxisX;
            public float3 AxisY;
            public float3 AxisZ;
            public float3 Radii;
            public float3 Velocity;
            public bool HullEnabled;
        }

        private static readonly OceanFluidFrameInfo OceanFluidOff = new()
        {
            FeedbackActive = false,
            PressureDebug = false,
            DebugView = 0,
            Bound = 0f,
            OriginX = 0f,
            OriginZ = 0f,
            FoamGain = 0f,
        };

        // ---- allocation state ------------------------------------------------------
        private bool oceanFluidActive;
        private bool oceanFluidInitialized;
        private int oceanFluidAllocatedQuality = -1;
        private int oceanFluidGridN;
        private int oceanFluidSdfN;
        private int oceanFluidParticleCapacity;
        private int oceanFluidSubsteps;
        private int oceanFluidPressureIterations;
        private float oceanFluidDx;
        private float oceanFluidSdfDx;
        private float oceanFluidRestParticlesPerCell;
        private float oceanFluidParticleRadius;
        private int oceanFluidPcgBlockCount;

        // ---- frame state -----------------------------------------------------------
        private float3 oceanFluidCageMin;
        private float3 oceanFluidCageSize;
        private float3 oceanFluidHullCenter;
        private float3 oceanFluidHullAxisX = new float3(1f, 0f, 0f);
        private float3 oceanFluidHullAxisY = new float3(0f, 1f, 0f);
        private float3 oceanFluidHullAxisZ = new float3(0f, 0f, 1f);
        private float3 oceanFluidHullRadii;
        private float3 oceanFluidHullVelocity;
        private bool oceanFluidHullEnabled;
        private float3 oceanFluidPrevHullCenter;
        private bool oceanFluidHasPrevHull;
        private int oceanFluidLastFrameIndex = int.MinValue;
        private int oceanFluidLastResetToken;
        private int oceanFluidLastSeed;
        private int oceanFluidSignature;
        private bool oceanFluidSignatureSet;
        private World? oceanFluidLastWorld;
        private int oceanFluidParticleFlip;
        private int oceanFluidFeedbackFlip;
        private bool oceanFluidFeedbackOriginSet;
        private float oceanFluidFeedbackOriginX;
        private float oceanFluidFeedbackOriginZ;
        private bool oceanFluidFeedbackClearPending = true;
        private bool oceanFluidCouplingWasOn;
        private bool oceanFluidLogged;
        private float oceanFluidLastResidual;
        private int oceanFluidLastIterations;
        private float oceanFluidOuterOriginX;
        private float oceanFluidOuterOriginZ;
        private RWStructuredBuffer<float>? oceanFluidDiagnosticScalar;
        private float oceanFluidSimTime;
        private RWStructuredBuffer<float4>? oceanFluidCombinedSimBuffer;
        private long oceanFluidCombinedSimBytes;
        private sealed class OceanFluidMemoryHolder
        {
            public OceanFluidMemoryStats Value;
        }
        private OceanFluidMemoryHolder? oceanFluidMemorySnapshot;

        // ---- grid resources --------------------------------------------------------
        private RWStructuredBuffer<int>? oceanFluidMassAccum;
        private RWStructuredBuffer<int>? oceanFluidUNum;
        private RWStructuredBuffer<int>? oceanFluidUDen;
        private RWStructuredBuffer<int>? oceanFluidVNum;
        private RWStructuredBuffer<int>? oceanFluidVDen;
        private RWStructuredBuffer<int>? oceanFluidWNum;
        private RWStructuredBuffer<int>? oceanFluidWDen;
        private RWStructuredBuffer<int>? oceanFluidCellType;
        private RWStructuredBuffer<float>? oceanFluidRhs;
        private RWStructuredBuffer<float>? oceanFluidPressure;
        private RWStructuredBuffer<float>? oceanFluidPcgR;
        private RWStructuredBuffer<float>? oceanFluidPcgZ;
        private RWStructuredBuffer<float>? oceanFluidPcgQ;
        private RWStructuredBuffer<float>? oceanFluidPcgD;
        private RWStructuredBuffer<float>? oceanFluidPcgPartial;
        private RWStructuredBuffer<float>? oceanFluidPcgScalarA;
        private RWStructuredBuffer<float>? oceanFluidPcgScalarB;
        private RWStructuredBuffer<float>? oceanFluidUVel;
        private RWStructuredBuffer<float>? oceanFluidVVel;
        private RWStructuredBuffer<float>? oceanFluidWVel;

        // ---- coupling resources ----------------------------------------------------
        private RWStructuredBuffer<float4>? oceanFluidOuterField;
        private RWStructuredBuffer<float4>? oceanFluidFeedbackStateA;
        private RWStructuredBuffer<float4>? oceanFluidFeedbackStateB;
        private RWStructuredBuffer<float4>? oceanFluidFeedbackDrive;
        private RWStructuredBuffer<float4>? oceanFluidFeedbackAux;
        private RWStructuredBuffer<int>? oceanFluidFlipHeight;
        private RWStructuredBuffer<int>? oceanFluidFoamAccum;
        private RWTexture2D<float4>? oceanFluidFeedbackSurface;
        private RWTexture2D<float4>? oceanFluidDebugField;

        // ---- particle + SDF resources ----------------------------------------------
        private RWStructuredBuffer<OceanFluidParticle>? oceanFluidParticlesA;
        private RWStructuredBuffer<OceanFluidParticle>? oceanFluidParticlesB;
        private RWStructuredBuffer<int>? oceanFluidSdfRawMin;
        private RWStructuredBuffer<int>? oceanFluidSdfRawSpeed;
        private RWStructuredBuffer<float>? oceanFluidSdfField;
        private RWStructuredBuffer<float>? oceanFluidSdfSpeedField;

        // ---- liquid pass snapshots -------------------------------------------------
        private RWTexture2D<float4>? oceanFluidDepthBefore;
        private RWTexture2D<float4>? oceanFluidColorBefore;
        private RWTexture2D<float4>? oceanFluidMaterialBefore;

        /// <summary>True when a particle/Target auto-sail step is allowed this frame.</summary>
        private bool OceanFluidAovActive
        {
            get
            {
                if (!oceanFluidActive) return false;
                OceanSettings? ocean = GetActiveOceanSettings();
                return ocean is not null &&
                    ocean.oceanFluidDebug is OceanFluidDebugView.Mask or OceanFluidDebugView.Feedback
                        or OceanFluidDebugView.Pressure or OceanFluidDebugView.Particles;
            }
        }

        /// <summary>True when a particle/Target auto-sail step is allowed this frame.</summary>
        private static bool OceanFluidAutoSailAllowed(World world)
        {
            foreach ((uint id, OceanSettings settings) in world.QueryData<OceanSettings>())
            {
                if (!world.IsEntityEnabled(id)) continue;
                if (settings.oceanEnabled && settings.oceanFluidEnabled && !settings.oceanFluidPaused)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Moves auto-sail OceanFluidTarget entities on the fixed 60 Hz simulation step
        /// before world data is gathered, so the SDF hull and the FLIP cage/collider see
        /// the same transform. This is the only place the engine animates a target; a
        /// user world can leave autoSail off and move its own Transform instead.
        /// </summary>
        private void UpdateOceanFluidTargets(List<World> worlds, double delta)
        {
            // Auto-sail exists for deterministic CLI hero captures (shot/bench/gputimings).
            // In the editor it would mutate the saved Transform every frame and dirty the
            // world, so the editor relies on the user's own motion/scripts instead.
            if (!offscreenRendering) return;
            float dt = OceanFluidConstants.FixedDelta;
            foreach (World world in worlds)
            {
                if (!OceanFluidAutoSailAllowed(world)) continue;
                foreach ((uint id, OceanFluidTarget target) in world.QueryData<OceanFluidTarget>())
                {
                    if (!world.IsEntityEnabled(id) || !target.autoSail) continue;
                    Transform? transform = world.GetComponent<Transform>(id);
                    if (transform is null) continue;
                    float3 dir = target.autoSailDirection;
                    float len = MathF.Sqrt(dir.x * dir.x + dir.z * dir.z);
                    if (len < 1e-5f) continue;
                    dir = new float3(dir.x / len, 0f, dir.z / len);
                    float speed = MathF.Max(0f, target.autoSailSpeed);
                    transform.position = new float3(
                        transform.position.x + dir.x * speed * dt,
                        transform.position.y,
                        transform.position.z + dir.z * speed * dt);
                    // Local +X is the hull's long axis; align it with the travel direction.
                    float yaw = MathF.Atan2(-dir.z, dir.x);
                    transform.rotation = new float3(0f, yaw, 0f).EulerToQuaternion().Normalize();
                }
            }
        }

        /// <summary>
        /// Resolves the cage anchor + analytic hull collider from the first enabled
        /// cage-anchor OceanFluidTarget. No target falls back to OceanSettings.oceanFluidAnchor
        /// with no collider (static FLIP window).
        /// </summary>
        private OceanFluidTargetState ResolveOceanFluidTarget(World? world, OceanSettings ocean)
        {
            OceanFluidTargetState state = default;
            state.EntityId = -1;
            state.AxisX = new float3(1f, 0f, 0f);
            state.AxisY = new float3(0f, 1f, 0f);
            state.AxisZ = new float3(0f, 0f, 1f);
            OceanFluidTarget? found = null;
            Transform? foundTransform = null;
            if (world is not null)
            {
                foreach ((uint id, OceanFluidTarget target) in world.QueryData<OceanFluidTarget>())
                {
                    if (!world.IsEntityEnabled(id) || !target.cageAnchor) continue;
                    Transform? transform = world.GetComponent<Transform>(id);
                    if (transform is null) continue;
                    found = target;
                    foundTransform = transform;
                    state.EntityId = (int)id;
                    break;
                }
            }

            if (found is not null && foundTransform is not null)
            {
                float3 offset = DivisionEngine.MathUtilities.Quaternion.RotateVector(
                    foundTransform.rotation, found.colliderOffset);
                state.Center = foundTransform.position + offset;
                state.AxisX = DivisionEngine.MathUtilities.Quaternion.RotateVector(
                    foundTransform.rotation, new float3(1f, 0f, 0f)).Normalize();
                state.AxisY = DivisionEngine.MathUtilities.Quaternion.RotateVector(
                    foundTransform.rotation, new float3(0f, 1f, 0f)).Normalize();
                state.AxisZ = DivisionEngine.MathUtilities.Quaternion.RotateVector(
                    foundTransform.rotation, new float3(0f, 0f, 1f)).Normalize();
                float3 s = foundTransform.scaling;
                state.Radii = new float3(
                    MathF.Abs(found.colliderRadii.x * s.x),
                    MathF.Abs(found.colliderRadii.y * s.y),
                    MathF.Abs(found.colliderRadii.z * s.z));
                state.HullEnabled = state.Radii.x > 1e-4f && state.Radii.y > 1e-4f && state.Radii.z > 1e-4f;
            }
            else
            {
                state.Center = new float3(ocean.oceanFluidAnchor.x, ocean.oceanLevel + 0.15f,
                    ocean.oceanFluidAnchor.z);
                state.Radii = new float3(0f);
                state.HullEnabled = false;
            }
            return state;
        }

        private int OceanFluidSignatureFor(OceanSettings ocean, int targetEntity, OceanFluidTargetState target)
        {
            HashCode h = new HashCode();
            h.Add((int)ocean.oceanFluidQuality);
            h.Add(ocean.oceanFluidSeed);
            h.Add(targetEntity);
            h.Add(ocean.oceanFluidAnchor.x);
            h.Add(ocean.oceanFluidAnchor.z);
            h.Add(ocean.oceanLevel);
            // The outer surface (init/respawn/feedback target) changes with the spectral
            // authoring; reset the cage when it changes so particles are not seeded against a
            // stale surface.
            h.Add(ocean.oceanSeed);
            h.Add(ocean.oceanWaveScale);
            h.Add(ocean.oceanWaveHeight);
            h.Add(ocean.oceanWindDirectionDeg);
            h.Add(ocean.oceanWindSpeed);
            h.Add((int)ocean.oceanSeaState);
            h.Add(ocean.oceanSpectrumChop);
            h.Add(ocean.oceanFetchM);
            h.Add(ocean.oceanSwellHeightM);
            h.Add(ocean.oceanSwellPeriodS);
            h.Add(ocean.oceanSwellDirectionDeg);
            h.Add(ocean.oceanSpectrumHorizontalScale);
            for (int c = 0; c < OceanSpectrumCascades.Count; c++)
            {
                h.Add(OceanSpectrumCascades.RequestedWavelengthScale(ocean, c));
                h.Add(OceanSpectrumCascades.RequestedWidthScale(ocean, c));
            }
            h.Add(OceanCurves.Signature(ocean.oceanSpectrumAmplitudeCurve));
            h.Add(OceanCurves.Signature(ocean.oceanSpectrumWavelengthCurve));
            return h.ToHashCode();
        }

        // ---------------------------------------------------------------------------
        // Allocation / disposal
        // ---------------------------------------------------------------------------

        private bool OceanFluidResourcesExist =>
            oceanFluidParticlesA is not null || oceanFluidGridN > 0 || oceanFluidAllocatedQuality >= 0;

        /// <summary>Disposes every Ocean Fluid GPU resource and resets all state so a
        /// later enable starts deterministically from a fresh init.</summary>
        private void ReleaseOceanFluidResources()
        {
            SafeDispose(oceanFluidMassAccum, nameof(oceanFluidMassAccum));
            SafeDispose(oceanFluidUNum, nameof(oceanFluidUNum));
            SafeDispose(oceanFluidUDen, nameof(oceanFluidUDen));
            SafeDispose(oceanFluidVNum, nameof(oceanFluidVNum));
            SafeDispose(oceanFluidVDen, nameof(oceanFluidVDen));
            SafeDispose(oceanFluidWNum, nameof(oceanFluidWNum));
            SafeDispose(oceanFluidWDen, nameof(oceanFluidWDen));
            SafeDispose(oceanFluidCellType, nameof(oceanFluidCellType));
            SafeDispose(oceanFluidRhs, nameof(oceanFluidRhs));
            SafeDispose(oceanFluidPressure, nameof(oceanFluidPressure));
            SafeDispose(oceanFluidPcgR, nameof(oceanFluidPcgR));
            SafeDispose(oceanFluidPcgZ, nameof(oceanFluidPcgZ));
            SafeDispose(oceanFluidPcgQ, nameof(oceanFluidPcgQ));
            SafeDispose(oceanFluidPcgD, nameof(oceanFluidPcgD));
            SafeDispose(oceanFluidPcgPartial, nameof(oceanFluidPcgPartial));
            SafeDispose(oceanFluidPcgScalarA, nameof(oceanFluidPcgScalarA));
            SafeDispose(oceanFluidPcgScalarB, nameof(oceanFluidPcgScalarB));
            SafeDispose(oceanFluidUVel, nameof(oceanFluidUVel));
            SafeDispose(oceanFluidVVel, nameof(oceanFluidVVel));
            SafeDispose(oceanFluidWVel, nameof(oceanFluidWVel));
            SafeDispose(oceanFluidOuterField, nameof(oceanFluidOuterField));
            SafeDispose(oceanFluidCombinedSimBuffer, nameof(oceanFluidCombinedSimBuffer));
            SafeDispose(oceanFluidFeedbackStateA, nameof(oceanFluidFeedbackStateA));
            SafeDispose(oceanFluidFeedbackStateB, nameof(oceanFluidFeedbackStateB));
            SafeDispose(oceanFluidFeedbackDrive, nameof(oceanFluidFeedbackDrive));
            SafeDispose(oceanFluidFeedbackAux, nameof(oceanFluidFeedbackAux));
            SafeDispose(oceanFluidFlipHeight, nameof(oceanFluidFlipHeight));
            SafeDispose(oceanFluidFoamAccum, nameof(oceanFluidFoamAccum));
            SafeDispose(oceanFluidFeedbackSurface, nameof(oceanFluidFeedbackSurface));
            SafeDispose(oceanFluidDebugField, nameof(oceanFluidDebugField));
            SafeDispose(oceanFluidParticlesA, nameof(oceanFluidParticlesA));
            SafeDispose(oceanFluidParticlesB, nameof(oceanFluidParticlesB));
            SafeDispose(oceanFluidSdfRawMin, nameof(oceanFluidSdfRawMin));
            SafeDispose(oceanFluidSdfRawSpeed, nameof(oceanFluidSdfRawSpeed));
            SafeDispose(oceanFluidSdfField, nameof(oceanFluidSdfField));
            SafeDispose(oceanFluidSdfSpeedField, nameof(oceanFluidSdfSpeedField));
            SafeDispose(oceanFluidDepthBefore, nameof(oceanFluidDepthBefore));
            SafeDispose(oceanFluidColorBefore, nameof(oceanFluidColorBefore));
            SafeDispose(oceanFluidMaterialBefore, nameof(oceanFluidMaterialBefore));

            oceanFluidMassAccum = oceanFluidUNum = oceanFluidUDen = null;
            oceanFluidVNum = oceanFluidVDen = oceanFluidWNum = oceanFluidWDen = null;
            oceanFluidCellType = null;
            oceanFluidRhs = oceanFluidPressure = null;
            oceanFluidPcgR = oceanFluidPcgZ = oceanFluidPcgQ = oceanFluidPcgD = null;
            oceanFluidPcgPartial = oceanFluidPcgScalarA = oceanFluidPcgScalarB = null;
            oceanFluidUVel = oceanFluidVVel = oceanFluidWVel = null;
            oceanFluidOuterField = null;
            oceanFluidCombinedSimBuffer = null;
            oceanFluidCombinedSimBytes = 0L;
            oceanFluidFeedbackStateA = oceanFluidFeedbackStateB = null;
            oceanFluidFeedbackDrive = oceanFluidFeedbackAux = null;
            oceanFluidFlipHeight = oceanFluidFoamAccum = null;
            oceanFluidFeedbackSurface = oceanFluidDebugField = null;
            oceanFluidParticlesA = oceanFluidParticlesB = null;
            oceanFluidSdfRawMin = oceanFluidSdfRawSpeed = null;
            oceanFluidSdfField = oceanFluidSdfSpeedField = null;
            oceanFluidDepthBefore = oceanFluidColorBefore = oceanFluidMaterialBefore = null;

            oceanFluidAllocatedQuality = -1;
            oceanFluidGridN = 0;
            oceanFluidSdfN = 0;
            oceanFluidParticleCapacity = 0;
            oceanFluidSubsteps = 0;
            oceanFluidPressureIterations = 0;
            oceanFluidDx = 0f;
            oceanFluidSdfDx = 0f;
            oceanFluidRestParticlesPerCell = 0f;
            oceanFluidParticleRadius = 0f;
            oceanFluidPcgBlockCount = 0;
            oceanFluidActive = false;
            oceanFluidInitialized = false;
            oceanFluidParticleFlip = 0;
            oceanFluidFeedbackFlip = 0;
            oceanFluidFeedbackOriginSet = false;
            oceanFluidFeedbackClearPending = true;
            oceanFluidCouplingWasOn = false;
            oceanFluidHasPrevHull = false;
            oceanFluidLastFrameIndex = int.MinValue;
            oceanFluidSignatureSet = false;
            oceanFluidLastWorld = null;
            oceanFluidLastResidual = 0f;
            oceanFluidLastIterations = 0;
            oceanFluidLogged = false;
            oceanFluidDiagnosticScalar = null;
            oceanFluidOuterOriginX = 0f;
            oceanFluidOuterOriginZ = 0f;
            oceanFluidSimTime = 0f;
            Volatile.Write(ref oceanFluidMemorySnapshot, new OceanFluidMemoryHolder
            {
                Value = default,
            });
        }

        // ---------------------------------------------------------------------------
        // Coupling shader dispatches
        // ---------------------------------------------------------------------------

        /// <summary>
        /// Evaluates the unperturbed spectral outer surface over the 24 m field centred on the
        /// cage: the two-iteration displacement-mapped c0..c2 height (no LOD fades, no shallow
        /// attenuation, no Gerstner, no feedback) with outerField.w = 0. Runs after
        /// RunOceanSpectrumGeneration so the cascade targets can be sampled as SRVs here.
        /// Output is the outer-surface contract the FLIP side reads for init, particle respawn
        /// and feedback targets; Stage 2 swaps this provider for the Hamiltonian patch without
        /// changing the solver. Returns immediately when the c0..c2 targets are not available
        /// this frame (the ocean pass has already disabled itself in that case; no Seascape
        /// fallback).
        /// </summary>
        private void DispatchOceanFluidOuterField(OceanSettings ocean, float oceanTime)
        {
            if (oceanFluidOuterField is null) return;
            if (oceanSpectrumResolutions.Length < 3 ||
                oceanSpectrumResolutions[0] <= 0 || oceanSpectrumResolutions[1] <= 0 ||
                oceanSpectrumResolutions[2] <= 0 ||
                oceanSpectrumDisp.Length < 3 || oceanSpectrumSurf.Length < 3 ||
                oceanSpectrumDisp[0] is null || oceanSpectrumSurf[0] is null ||
                oceanSpectrumDisp[1] is null || oceanSpectrumSurf[1] is null ||
                oceanSpectrumDisp[2] is null || oceanSpectrumSurf[2] is null)
                return;
            DivisionShader shader = GetShader(typeof(OceanFluidOuterShader));

            shader.SetInt("outerRes", OceanFluidConstants.OuterFieldResolution);
            shader.SetFloat("outerOriginX", oceanFluidOuterOriginX);
            shader.SetFloat("outerOriginZ", oceanFluidOuterOriginZ);
            shader.SetFloat("outerExtentM", OceanFluidConstants.OuterFieldExtentM);
            shader.SetFloat("oceanTime", oceanTime);
            shader.SetFloat("oceanLevel", ocean.oceanLevel);
            shader.SetFloat("oceanSpectrumDispBound",
                MathF.Max(oceanSpectrumSetup?.TotalDispBound ?? 0.05f, 0.05f));
            for (int c = 0; c < 3; c++)
            {
                int cascadeResolution = oceanSpectrumResolutions[c];
                shader.SetFloat($"oceanSpectrumTile{c}", OceanSpectrumCascades.TileM(c, ocean.oceanQuality));
                shader.SetFloat($"oceanSpectrumHalfTexel{c}", 0.5f / MathF.Max(cascadeResolution, 1));
                OceanSpectrumSetup? setup = oceanSpectrumSetup;
                float4 xform = setup is not null
                    ? new float4(setup.AxisCos[c], setup.AxisSin[c], setup.AlongScale[c], setup.WidthScale[c])
                    : new float4(1f, 0f, 1f, 1f);
                shader.SetVector($"oceanSpectrumXform{c}", xform);
            }
            for (int c = 0; c < 3; c++)
            {
                shader.SetTexture2D($"oceanSpectrumDisp{c}", oceanSpectrumDisp[c]!);
                shader.SetTexture2D($"oceanSpectrumSurf{c}", oceanSpectrumSurf[c]!);
            }
            shader.SetRWStructuredBuffer("outerField", oceanFluidOuterField);
            int count = OceanFluidConstants.OuterFieldResolution * OceanFluidConstants.OuterFieldResolution;
            shader.Dispatch(shader.FindKernel("Execute"), (uint)((count + 63) / 64), 1, 1);
        }

        /// <summary>Clears the world-anchored feedback state, drive, scatter buffers and
        /// surface. Runs on reset, feedback recentre, or coupling off→on.</summary>
        private void ClearOceanFluidFeedbackBuffers()
        {
            if (oceanFluidFeedbackStateA is null || oceanFluidFeedbackStateB is null ||
                oceanFluidFeedbackDrive is null || oceanFluidFeedbackAux is null ||
                oceanFluidFlipHeight is null || oceanFluidFoamAccum is null ||
                oceanFluidFeedbackSurface is null) return;
            DivisionShader shader = GetShader(typeof(OceanFluidFeedbackClearShader));
            shader.SetInt("feedbackRes", OceanFluidConstants.FeedbackResolution);
            shader.SetRWStructuredBuffer("feedbackStateA", oceanFluidFeedbackStateA);
            shader.SetRWStructuredBuffer("feedbackStateB", oceanFluidFeedbackStateB);
            shader.SetRWStructuredBuffer("feedbackDrive", oceanFluidFeedbackDrive);
            shader.SetRWStructuredBuffer("feedbackAux", oceanFluidFeedbackAux);
            shader.SetRWStructuredBuffer("flipHeight", oceanFluidFlipHeight);
            shader.SetRWStructuredBuffer("foamAccum", oceanFluidFoamAccum);
            shader.SetRWTexture2D("feedbackSurface", oceanFluidFeedbackSurface);
            int count = OceanFluidConstants.FeedbackResolution * OceanFluidConstants.FeedbackResolution;
            shader.Dispatch(shader.FindKernel("Clear"), (uint)((count + 63) / 64), 1, 1);
            oceanFluidFeedbackFlip = 0;
            oceanFluidFeedbackClearPending = false;
        }

        /// <summary>
        /// One frame of the FLIP→ocean local feedback: scatter particle column height and
        /// splash foam, drive a target elevation over the cage footprint, advance the
        /// damped 2D wave field, and publish (eta, slope, foam) for the ocean/liquid
        /// shaders. This is the Stage-1 interim coupling, not Wang's DNO/FAB relaxation.
        /// </summary>
        private void DispatchOceanFluidFeedback(OceanSettings ocean, GpuTimingCapture? timedCapture)
        {
            if (oceanFluidFeedbackStateA is null || oceanFluidFeedbackStateB is null ||
                oceanFluidFeedbackDrive is null || oceanFluidFeedbackAux is null ||
                oceanFluidFlipHeight is null || oceanFluidFoamAccum is null ||
                oceanFluidFeedbackSurface is null || oceanFluidOuterField is null ||
                oceanFluidParticlesA is null || oceanFluidParticlesB is null) return;

            const int res = OceanFluidConstants.FeedbackResolution;
            int count = res * res;
            uint gridGroups = (uint)((count + 63) / 64);
            uint particleGroups = (uint)((oceanFluidParticleCapacity + 63) / 64);
            int foamEnabled = ocean.oceanFluidFoam ? 1 : 0;
            float fixedScale = OceanFluidConstants.FixedPointScale;
            RWStructuredBuffer<OceanFluidParticle> particles =
                oceanFluidParticleFlip == 0 ? oceanFluidParticlesA : oceanFluidParticlesB;
            RWStructuredBuffer<float4> stateRead =
                oceanFluidFeedbackFlip == 0 ? oceanFluidFeedbackStateA : oceanFluidFeedbackStateB;
            RWStructuredBuffer<float4> stateWrite =
                oceanFluidFeedbackFlip == 0 ? oceanFluidFeedbackStateB : oceanFluidFeedbackStateA;

            if (timedCapture is not null)
                TimedSectionBegin(timedCapture, GpuTimingCapture.SlotOceanFluidFeedback);

            // 1) outer eta per feedback cell + clear per-frame scatter buffers.
            DivisionShader prepare = GetShader(typeof(OceanFluidFeedbackPrepareShader));
            prepare.SetInt("feedbackRes", res);
            prepare.SetFloat("feedbackOriginX", oceanFluidFeedbackOriginX);
            prepare.SetFloat("feedbackOriginZ", oceanFluidFeedbackOriginZ);
            prepare.SetFloat("feedbackExtentM", OceanFluidConstants.FeedbackExtentM);
            prepare.SetInt("outerRes", OceanFluidConstants.OuterFieldResolution);
            prepare.SetFloat("outerOriginX", oceanFluidOuterOriginX);
            prepare.SetFloat("outerOriginZ", oceanFluidOuterOriginZ);
            prepare.SetFloat("outerExtentM", OceanFluidConstants.OuterFieldExtentM);
            prepare.SetStructuredBuffer("outerField", oceanFluidOuterField);
            prepare.SetRWStructuredBuffer("feedbackAux", oceanFluidFeedbackAux);
            prepare.SetRWStructuredBuffer("flipHeight", oceanFluidFlipHeight);
            prepare.SetRWStructuredBuffer("foamAccum", oceanFluidFoamAccum);
            prepare.Dispatch(prepare.FindKernel("Prepare"), gridGroups, 1, 1);

            // 2) per-particle column max height + near-surface splash foam.
            DivisionShader scatter = GetShader(typeof(OceanFluidFeedbackScatterShader));
            scatter.SetInt("feedbackRes", res);
            scatter.SetFloat("feedbackOriginX", oceanFluidFeedbackOriginX);
            scatter.SetFloat("feedbackOriginZ", oceanFluidFeedbackOriginZ);
            scatter.SetFloat("feedbackExtentM", OceanFluidConstants.FeedbackExtentM);
            scatter.SetInt("particleCount", oceanFluidParticleCapacity);
            scatter.SetFloat("fixedScale", fixedScale);
            scatter.SetInt("foamEnabled", foamEnabled);
            scatter.SetStructuredBuffer("particlesIn", particles);
            scatter.SetStructuredBuffer("feedbackAux", oceanFluidFeedbackAux);
            scatter.SetRWStructuredBuffer("flipHeight", oceanFluidFlipHeight);
            scatter.SetRWStructuredBuffer("foamAccum", oceanFluidFoamAccum);
            scatter.Dispatch(scatter.FindKernel("Scatter"), particleGroups, 1, 1);

            // 3) target elevation / foam source in the cage footprint.
            DivisionShader drive = GetShader(typeof(OceanFluidFeedbackDriveShader));
            drive.SetInt("feedbackRes", res);
            drive.SetFloat("feedbackOriginX", oceanFluidFeedbackOriginX);
            drive.SetFloat("feedbackOriginZ", oceanFluidFeedbackOriginZ);
            drive.SetFloat("feedbackExtentM", OceanFluidConstants.FeedbackExtentM);
            drive.SetFloat("feedbackMaxEta", OceanFluidConstants.FeedbackMaxEtaM);
            drive.SetFloat("edgeFadeM", OceanFluidConstants.EdgeFadeM);
            drive.SetFloat("cageMinX", oceanFluidCageMin.x);
            drive.SetFloat("cageMinZ", oceanFluidCageMin.z);
            drive.SetFloat("cageSizeM", OceanFluidConstants.CageSizeM);
            drive.SetFloat("particleRadius", oceanFluidParticleRadius);
            drive.SetFloat("couplingGain", OceanFluidConstants.FeedbackCouplingGain);
            drive.SetFloat("fixedScale", fixedScale);
            drive.SetInt("foamEnabled", foamEnabled);
            drive.SetStructuredBuffer("feedbackAux", oceanFluidFeedbackAux);
            drive.SetStructuredBuffer("flipHeight", oceanFluidFlipHeight);
            drive.SetStructuredBuffer("foamAccum", oceanFluidFoamAccum);
            drive.SetRWStructuredBuffer("feedbackDrive", oceanFluidFeedbackDrive);
            drive.Dispatch(drive.FindKernel("Drive"), gridGroups, 1, 1);

            // 4) damped wave update (A -> B).
            DivisionShader wave = GetShader(typeof(OceanFluidFeedbackWaveShader));
            wave.SetInt("feedbackRes", res);
            wave.SetFloat("feedbackExtentM", OceanFluidConstants.FeedbackExtentM);
            wave.SetFloat("feedbackMaxEta", OceanFluidConstants.FeedbackMaxEtaM);
            wave.SetFloat("feedbackWaveSpeed", OceanFluidConstants.FeedbackWaveSpeed);
            wave.SetFloat("feedbackDamping", OceanFluidConstants.FeedbackDamping);
            wave.SetFloat("feedbackSpongeM", OceanFluidConstants.FeedbackSpongeM);
            wave.SetFloat("dt", OceanFluidConstants.FixedDelta);
            wave.SetInt("foamEnabled", foamEnabled);
            wave.SetStructuredBuffer("feedbackStateA", stateRead);
            wave.SetStructuredBuffer("feedbackDrive", oceanFluidFeedbackDrive);
            wave.SetRWStructuredBuffer("feedbackStateB", stateWrite);
            wave.Dispatch(wave.FindKernel("Wave"), gridGroups, 1, 1);

            // 5) publish eta/slope/foam for the ocean and liquid passes.
            DivisionShader surface = GetShader(typeof(OceanFluidFeedbackSurfaceShader));
            surface.SetInt("feedbackRes", res);
            surface.SetFloat("feedbackExtentM", OceanFluidConstants.FeedbackExtentM);
            surface.SetStructuredBuffer("feedbackStateB", stateWrite);
            surface.SetRWTexture2D("feedbackSurface", oceanFluidFeedbackSurface);
            surface.Dispatch(surface.FindKernel("Surface"), gridGroups, 1, 1);

            oceanFluidFeedbackFlip ^= 1;
            if (timedCapture is not null)
                TimedSectionEnd(timedCapture, GpuTimingCapture.SlotOceanFluidFeedback);
        }

        /// <summary>
        /// Entry point called from the ocean surface pass after the spectral field was
        /// generated and before the ocean dispatch. Runs the Ocean Fluid update (or
        /// releases/parks while off) and returns the feedback bounds/origin the ocean shader
        /// and the liquid pass need.
        /// </summary>
        private OceanFluidFrameInfo PrepareOceanFluid(SDFWorldDTO worldData, OceanSettings ocean,
            float oceanTime, int frameIndex, GpuTimingCapture? timedCapture)
        {
            if (!ocean.oceanEnabled || !ocean.oceanFluidEnabled || Context is null)
            {
                if (OceanFluidResourcesExist || oceanFluidActive) ReleaseOceanFluidResources();
                return OceanFluidOff;
            }

            World? world = RenderActiveWorld ?? boundWorld;
            OceanFluidTargetState target = ResolveOceanFluidTarget(world, ocean);
            float centerX = target.Center.x;
            float centerZ = target.Center.z;

            bool consecutive = oceanFluidHasPrevHull && oceanFluidLastFrameIndex == frameIndex - 1 &&
                ReferenceEquals(oceanFluidLastWorld, world);
            float hullStep = 0f;
            float3 hullVelocity = new float3(0f);
            if (consecutive)
            {
                hullStep = math.length(target.Center - oceanFluidPrevHullCenter);
                if (hullStep < 1.5f)
                    hullVelocity = (target.Center - oceanFluidPrevHullCenter) /
                        OceanFluidConstants.FixedDelta;
            }
            target.Velocity = hullVelocity;

            bool qualityChanged = oceanFluidAllocatedQuality != (int)ocean.oceanFluidQuality;
            EnsureOceanFluidResources(ocean, ocean.oceanFluidQuality);
            if (qualityChanged)
            {
                oceanFluidSignatureSet = false;
                oceanFluidFeedbackOriginSet = false;
            }
            if (oceanFluidParticlesA is null || oceanFluidSdfField is null || oceanFluidOuterField is null)
                return OceanFluidOff;

            oceanFluidCageSize = new float3(OceanFluidConstants.CageSizeM);
            oceanFluidCageMin = new float3(centerX - 0.5f * OceanFluidConstants.CageSizeM,
                ocean.oceanLevel - OceanFluidConstants.WaterDepthM,
                centerZ - 0.5f * OceanFluidConstants.CageSizeM);
            oceanFluidHullCenter = target.Center;
            oceanFluidHullAxisX = target.AxisX;
            oceanFluidHullAxisY = target.AxisY;
            oceanFluidHullAxisZ = target.AxisZ;
            oceanFluidHullRadii = target.Radii;
            oceanFluidHullEnabled = target.HullEnabled;
            oceanFluidHullVelocity = target.Velocity;
            oceanFluidOuterOriginX = centerX - 0.5f * OceanFluidConstants.OuterFieldExtentM;
            oceanFluidOuterOriginZ = centerZ - 0.5f * OceanFluidConstants.OuterFieldExtentM;

            // Feedback field is world-anchored at the first hero position so the wake
            // trails behind the moving boat; recentre (and clear) only if it nears an edge.
            bool feedbackRecentered = false;
            if (!oceanFluidFeedbackOriginSet)
            {
                oceanFluidFeedbackOriginX = centerX - 0.5f * OceanFluidConstants.FeedbackExtentM;
                oceanFluidFeedbackOriginZ = centerZ - 0.5f * OceanFluidConstants.FeedbackExtentM;
                oceanFluidFeedbackOriginSet = true;
                oceanFluidFeedbackClearPending = true;
            }
            else
            {
                float margin = OceanFluidConstants.FeedbackSpongeM + 1f;
                if (centerX < oceanFluidFeedbackOriginX + margin ||
                    centerX > oceanFluidFeedbackOriginX + OceanFluidConstants.FeedbackExtentM - margin ||
                    centerZ < oceanFluidFeedbackOriginZ + margin ||
                    centerZ > oceanFluidFeedbackOriginZ + OceanFluidConstants.FeedbackExtentM - margin)
                {
                    oceanFluidFeedbackOriginX = centerX - 0.5f * OceanFluidConstants.FeedbackExtentM;
                    oceanFluidFeedbackOriginZ = centerZ - 0.5f * OceanFluidConstants.FeedbackExtentM;
                    oceanFluidFeedbackClearPending = true;
                    feedbackRecentered = true;
                }
            }
            if (ocean.oceanFluidCoupling && !oceanFluidCouplingWasOn)
                oceanFluidFeedbackClearPending = true;

            int signature = OceanFluidSignatureFor(ocean, target.EntityId, target);
            bool reset = !oceanFluidInitialized || !oceanFluidSignatureSet ||
                oceanFluidSignature != signature ||
                ocean.oceanFluidResetToken != oceanFluidLastResetToken ||
                !ReferenceEquals(oceanFluidLastWorld, world) ||
                (consecutive && hullStep > 1.0f);
            if (reset) oceanFluidFeedbackClearPending = true;
            bool paused = ocean.oceanFluidPaused;

            if (timedCapture is not null)
                TimedSectionBegin(timedCapture, GpuTimingCapture.SlotOceanFluidSim);

            // Outer surface field this frame (needed for init and particle respawn).
            if (reset || !paused)
            {
                DispatchOceanFluidOuterField(ocean, oceanTime);
            }
            if (oceanFluidFeedbackClearPending) ClearOceanFluidFeedbackBuffers();
            if (reset)
            {
                DispatchOceanFluidInitParticles(ocean, frameIndex);
                oceanFluidInitialized = true;
                oceanFluidSignature = signature;
                oceanFluidSignatureSet = true;
                oceanFluidLastResetToken = ocean.oceanFluidResetToken;
                oceanFluidLastSeed = ocean.oceanFluidSeed;
                oceanFluidLastIterations = 0;
                oceanFluidLastResidual = 0f;
            }
            if (!paused)
            {
                oceanFluidSimTime += OceanFluidConstants.FixedDelta;
                RunOceanFluidSubsteps(ocean, frameIndex, timedCapture);
                if (ocean.oceanFluidDebug == OceanFluidDebugView.Pressure)
                    DispatchOceanFluidDebugSlice();
            }
            if (timedCapture is not null)
                TimedSectionEnd(timedCapture, GpuTimingCapture.SlotOceanFluidSim);

            if (oceanFluidInitialized)
            {
                if (timedCapture is not null)
                    TimedSectionBegin(timedCapture, GpuTimingCapture.SlotOceanFluidSdf);
                DispatchOceanFluidSdf(ocean);
                if (timedCapture is not null)
                    TimedSectionEnd(timedCapture, GpuTimingCapture.SlotOceanFluidSdf);
            }

            bool couplingOn = ocean.oceanFluidCoupling && oceanFluidInitialized;
            if (couplingOn && oceanFluidFeedbackSurface is not null)
            {
                if (!paused)
                    DispatchOceanFluidFeedback(ocean, timedCapture);
            }

            oceanFluidCouplingWasOn = ocean.oceanFluidCoupling;
            oceanFluidLastFrameIndex = frameIndex;
            oceanFluidLastWorld = world;
            oceanFluidPrevHullCenter = target.Center;
            oceanFluidHasPrevHull = true;
            oceanFluidActive = oceanFluidInitialized;

            PublishOceanFluidMemoryStats();
            if (!oceanFluidLogged && oceanFluidActive)
            {
                oceanFluidLogged = true;
                OceanFluidMemoryStats mem = ComputeOceanFluidMemoryStats();
                Debug.Info($"Renderer: Ocean Fluid {ocean.oceanFluidQuality} grid={oceanFluidGridN}^3 " +
                    $"particles={oceanFluidParticleCapacity} substeps={oceanFluidSubsteps} " +
                    $"pcgIters={oceanFluidPressureIterations} sdf={oceanFluidSdfN}^3 " +
                    $"cage={OceanFluidConstants.CageSizeM:F0}m coupling={(couplingOn ? "on" : "off")} " +
                    $"foam={(ocean.oceanFluidFoam ? "on" : "off")} total={mem.TotalBytes / (1024.0 * 1024.0):F1} MiB");
            }

            OceanFluidFrameInfo info = new()
            {
                FeedbackActive = couplingOn,
                PressureDebug = oceanFluidActive &&
                    ocean.oceanFluidDebug == OceanFluidDebugView.Pressure,
                DebugView = (int)ocean.oceanFluidDebug,
                Bound = couplingOn ? OceanFluidConstants.FeedbackMaxEtaM : 0f,
                OriginX = oceanFluidFeedbackOriginX,
                OriginZ = oceanFluidFeedbackOriginZ,
                FoamGain = couplingOn && ocean.oceanFluidFoam ? 1f : 0f,
            };
            return info;
        }

        // ---------------------------------------------------------------------------
        // Solver dispatches (Stage-1 FLIP/APIC, collocated mass + MAC face projection)
        // ---------------------------------------------------------------------------

        private static bool OceanFluidHasUniform(DivisionShader shader, string name)
        {
            IReadOnlyList<string> names = shader.UniformNames;
            for (int i = 0; i < names.Count; i++)
                if (names[i] == name) return true;
            return false;
        }

        private static void OFloat(DivisionShader shader, string name, float value)
        {
            if (OceanFluidHasUniform(shader, name)) shader.SetFloat(name, value);
        }

        private static void OInt(DivisionShader shader, string name, int value)
        {
            if (OceanFluidHasUniform(shader, name)) shader.SetInt(name, value);
        }

        private static void OVec3(DivisionShader shader, string name, float3 value)
        {
            if (OceanFluidHasUniform(shader, name)) shader.SetVector(name, value);
        }

        /// <summary>Bind the common grid/cage uniforms that exist on a solver shader.</summary>
        private void BindOceanFluidGrid(DivisionShader shader)
        {
            OInt(shader, "gridN", oceanFluidGridN);
            OFloat(shader, "gridDx", oceanFluidDx);
            OVec3(shader, "boxMin", oceanFluidCageMin);
            OVec3(shader, "boxSize", oceanFluidCageSize);
            OFloat(shader, "fixedScale", OceanFluidConstants.FixedPointScale);
            OFloat(shader, "restParticlesPerCell", oceanFluidRestParticlesPerCell);
            OFloat(shader, "fluidMassThreshold", OceanFluidConstants.FluidMassThreshold);
            OInt(shader, "particleCount", oceanFluidParticleCapacity);
            OFloat(shader, "flipRatio", OceanFluidConstants.FlipRatio);
            OFloat(shader, "maxParticleSpeed", OceanFluidConstants.MaxParticleSpeedMps);
            OFloat(shader, "gravity", OceanFluidConstants.Gravity);
            OFloat(shader, "particleRadius", oceanFluidParticleRadius);
            OInt(shader, "pcgBlockCount", oceanFluidPcgBlockCount);
            OFloat(shader, "outerOriginX", oceanFluidOuterOriginX);
            OFloat(shader, "outerOriginZ", oceanFluidOuterOriginZ);
            OFloat(shader, "outerExtentM", OceanFluidConstants.OuterFieldExtentM);
            OInt(shader, "outerRes", OceanFluidConstants.OuterFieldResolution);
            OVec3(shader, "boundaryVel", new float3(0f));
        }

        /// <summary>Bind the analytic hull collider uniforms that exist on a solver shader.</summary>
        private void BindOceanFluidHull(DivisionShader shader)
        {
            OVec3(shader, "hullCenter", oceanFluidHullCenter);
            OVec3(shader, "hullRadii", oceanFluidHullRadii);
            OVec3(shader, "hullAxisX", oceanFluidHullAxisX);
            OVec3(shader, "hullAxisY", oceanFluidHullAxisY);
            OVec3(shader, "hullAxisZ", oceanFluidHullAxisZ);
            OInt(shader, "hullEnabled", oceanFluidHullEnabled ? 1 : 0);
            OVec3(shader, "hullVelocity", oceanFluidHullVelocity);
        }

        private void BindOceanFluidAccumulators(DivisionShader shader, bool asUav)
        {
            if (asUav)
            {
                shader.SetRWStructuredBuffer("massAccum", oceanFluidMassAccum!);
                shader.SetRWStructuredBuffer("uNum", oceanFluidUNum!);
                shader.SetRWStructuredBuffer("uDen", oceanFluidUDen!);
                shader.SetRWStructuredBuffer("vNum", oceanFluidVNum!);
                shader.SetRWStructuredBuffer("vDen", oceanFluidVDen!);
                shader.SetRWStructuredBuffer("wNum", oceanFluidWNum!);
                shader.SetRWStructuredBuffer("wDen", oceanFluidWDen!);
            }
            else
            {
                shader.SetStructuredBuffer("massAccum", oceanFluidMassAccum!);
                shader.SetStructuredBuffer("uNum", oceanFluidUNum!);
                shader.SetStructuredBuffer("uDen", oceanFluidUDen!);
                shader.SetStructuredBuffer("vNum", oceanFluidVNum!);
                shader.SetStructuredBuffer("vDen", oceanFluidVDen!);
                shader.SetStructuredBuffer("wNum", oceanFluidWNum!);
                shader.SetStructuredBuffer("wDen", oceanFluidWDen!);
            }
        }

        /// <summary>Deterministic reset initializer: seeds particles uniformly below the
        /// sampled outer surface in the cage (GPU, once per reset; no CPU particle loop).</summary>
        private void DispatchOceanFluidInitParticles(OceanSettings ocean, int frameIndex)
        {
            if (oceanFluidParticlesA is null || oceanFluidOuterField is null) return;
            int seed = unchecked(ocean.oceanFluidSeed * 73856093 ^
                ocean.oceanFluidResetToken * 19349663 ^ 0x51ed270b);
            DivisionShader shader = GetShader(typeof(OceanFluidInitParticlesShader));
            BindOceanFluidGrid(shader);
            OInt(shader, "stepSeed", seed);
            OVec3(shader, "boundaryVel", new float3(0f));
            shader.SetStructuredBuffer("outerField", oceanFluidOuterField);
            shader.SetRWStructuredBuffer("particlesOut", oceanFluidParticlesA);
            oceanFluidParticleFlip = 0;
            shader.Dispatch(shader.FindKernel("Init"),
                (uint)((oceanFluidParticleCapacity + 63) / 64), 1, 1);
        }

        private void BindOceanFluidPcg(DivisionShader shader, RWStructuredBuffer<float> scalarA,
            RWStructuredBuffer<float> scalarB)
        {
            OInt(shader, "pcgBlockCount", oceanFluidPcgBlockCount);
            shader.SetStructuredBuffer("rhs", oceanFluidRhs!);
            shader.SetStructuredBuffer("cellType", oceanFluidCellType!);
            shader.SetStructuredBuffer("pcgScalarA", scalarA);
            shader.SetStructuredBuffer("pcgScalarB", scalarB);
            shader.SetRWStructuredBuffer("pressure", oceanFluidPressure!);
            shader.SetRWStructuredBuffer("pcgR", oceanFluidPcgR!);
            shader.SetRWStructuredBuffer("pcgZ", oceanFluidPcgZ!);
            shader.SetRWStructuredBuffer("pcgQ", oceanFluidPcgQ!);
            shader.SetRWStructuredBuffer("pcgD", oceanFluidPcgD!);
            shader.SetRWStructuredBuffer("pcgPartial", oceanFluidPcgPartial!);
        }

        private void BindOceanFluidPcgFinalize(DivisionShader shader, RWStructuredBuffer<float> scalarA,
            RWStructuredBuffer<float> scalarB)
        {
            shader.SetStructuredBuffer("pcgPartial", oceanFluidPcgPartial!);
            shader.SetRWStructuredBuffer("pcgScalarA", scalarA);
            shader.SetRWStructuredBuffer("pcgScalarB", scalarB);
        }

        /// <summary>Runs one frame's FLIP/APIC substeps: P2G, free-surface MAC projection
        /// with a Jacobi-preconditioned conjugate-gradient solve, APIC/FLIP G2P, analytic
        /// hull collision and deterministic open-boundary respawn from the outer field.</summary>
        private void RunOceanFluidSubsteps(OceanSettings ocean, int frameIndex,
            GpuTimingCapture? timedCapture)
        {
            if (oceanFluidParticlesA is null || oceanFluidParticlesB is null ||
                oceanFluidMassAccum is null || oceanFluidCellType is null ||
                oceanFluidRhs is null || oceanFluidPressure is null || oceanFluidUVel is null ||
                oceanFluidOuterField is null) return;

            int n = oceanFluidGridN;
            int cells = n * n * n;
            int uCount = (n + 1) * n * n;
            int vCount = n * (n + 1) * n;
            int wCount = n * n * (n + 1);
            int blockCount = oceanFluidPcgBlockCount;
            uint cellGroups = (uint)((cells + 63) / 64);
            uint uGroups = (uint)((uCount + 63) / 64);
            uint vGroups = (uint)((vCount + 63) / 64);
            uint wGroups = (uint)((wCount + 63) / 64);
            uint particleGroups = (uint)((oceanFluidParticleCapacity + 63) / 64);
            int substeps = System.Math.Max(1, oceanFluidSubsteps);
            float dtSub = OceanFluidConstants.FixedDelta / substeps;

            DivisionShader clear = GetShader(typeof(OceanFluidClearShader));
            DivisionShader p2g = GetShader(typeof(OceanFluidP2GShader));
            DivisionShader analyze = GetShader(typeof(OceanFluidAnalyzeShader));
            DivisionShader div = GetShader(typeof(OceanFluidDivergenceShader));
            DivisionShader pcg = GetShader(typeof(OceanFluidPcgShader));
            DivisionShader pcgFin = GetShader(typeof(OceanFluidPcgFinalizeShader));
            DivisionShader project = GetShader(typeof(OceanFluidProjectShader));
            DivisionShader update = GetShader(typeof(OceanFluidParticleUpdateShader));

            // Static bindings/uniforms that do not change across substeps.
            BindOceanFluidGrid(clear);
            BindOceanFluidGrid(p2g);
            BindOceanFluidGrid(analyze);
            BindOceanFluidHull(analyze);
            BindOceanFluidGrid(div);
            BindOceanFluidHull(div);
            BindOceanFluidGrid(pcg);
            OInt(pcg, "pcgBlockCount", blockCount);
            OInt(pcgFin, "pcgBlockCount", blockCount);
            BindOceanFluidGrid(project);
            BindOceanFluidHull(project);
            BindOceanFluidGrid(update);
            BindOceanFluidHull(update);
            OVec3(update, "boundaryVel", new float3(0f));
            OInt(update, "stepSeed", 0);

            BindOceanFluidAccumulators(clear, asUav: true);
            BindOceanFluidAccumulators(p2g, asUav: true);
            BindOceanFluidAccumulators(div, asUav: false);
            BindOceanFluidAccumulators(project, asUav: false);
            BindOceanFluidAccumulators(update, asUav: false);
            div.SetStructuredBuffer("cellType", oceanFluidCellType);
            div.SetRWStructuredBuffer("rhs", oceanFluidRhs);
            analyze.SetStructuredBuffer("massAccum", oceanFluidMassAccum);
            analyze.SetRWStructuredBuffer("cellType", oceanFluidCellType);
            project.SetStructuredBuffer("cellType", oceanFluidCellType);
            project.SetStructuredBuffer("pressure", oceanFluidPressure);
            project.SetRWStructuredBuffer("uVel", oceanFluidUVel);
            project.SetRWStructuredBuffer("vVel", oceanFluidVVel!);
            project.SetRWStructuredBuffer("wVel", oceanFluidWVel!);
            update.SetStructuredBuffer("uVel", oceanFluidUVel);
            update.SetStructuredBuffer("vVel", oceanFluidVVel!);
            update.SetStructuredBuffer("wVel", oceanFluidWVel!);
            update.SetStructuredBuffer("cellType", oceanFluidCellType);
            update.SetStructuredBuffer("outerField", oceanFluidOuterField);

            for (int sub = 0; sub < substeps; sub++)
            {
                int stepSeed = unchecked(ocean.oceanFluidSeed * 73856093 ^
                    (frameIndex + 1) * 19349663 ^ sub * 83492791 ^ 0x2f6e2b1);
                RWStructuredBuffer<OceanFluidParticle> particlesIn =
                    oceanFluidParticleFlip == 0 ? oceanFluidParticlesA : oceanFluidParticlesB;
                RWStructuredBuffer<OceanFluidParticle> particlesOut =
                    oceanFluidParticleFlip == 0 ? oceanFluidParticlesB : oceanFluidParticlesA;

                // 1) clear accumulators.
                clear.Dispatch(clear.FindKernel("Clear"), (uint)((n * n * (n + 1) + 63) / 64), 1, 1);

                // 2) P2G (fixed-point atomics; mass to cells, APIC affine velocity to faces).
                p2g.SetStructuredBuffer("particlesIn", particlesIn);
                p2g.Dispatch(p2g.FindKernel("P2G"), particleGroups, 1, 1);

                // 3) cell classification (air / fluid / hull solid).
                analyze.Dispatch(analyze.FindKernel("Analyze"), cellGroups, 1, 1);

                // 4) divergence / pressure RHS.
                OFloat(div, "dt", dtSub);
                div.Dispatch(div.FindKernel("Divergence"), cellGroups, 1, 1);

                // 5) PCG pressure solve (Jacobi-preconditioned). Scalar buffers ping-pong
                //    A/B; the finalizer writes B[0]=d·q, B[1]=new r·z; UpdateXRZ reads
                //    A[1] (current r·z) and B[0]; UpdateD reads A[1] and B[1].
                OFloat(pcg, "dt", dtSub);
                OFloat(pcg, "gridDx", oceanFluidDx);
                RWStructuredBuffer<float> scalarCur = oceanFluidPcgScalarA!;
                RWStructuredBuffer<float> scalarNext = oceanFluidPcgScalarB!;
                BindOceanFluidPcg(pcg, scalarCur, scalarNext);
                BindOceanFluidPcgFinalize(pcgFin, scalarCur, scalarNext);
                pcg.Dispatch(pcg.FindKernel("Init"), (uint)blockCount, 1, 1);
                pcgFin.Dispatch(pcgFin.FindKernel("FinalizeRZInit"), 1, 1, 1);
                int iterations = System.Math.Max(0, oceanFluidPressureIterations);
                for (int iter = 0; iter < iterations; iter++)
                {
                    BindOceanFluidPcg(pcg, scalarCur, scalarNext);
                    pcg.Dispatch(pcg.FindKernel("ApplyA"), (uint)blockCount, 1, 1);

                    BindOceanFluidPcgFinalize(pcgFin, scalarCur, scalarNext);
                    pcgFin.Dispatch(pcgFin.FindKernel("FinalizeDQ"), 1, 1, 1);

                    BindOceanFluidPcg(pcg, scalarCur, scalarNext);
                    pcg.Dispatch(pcg.FindKernel("UpdateXRZ"), (uint)blockCount, 1, 1);

                    BindOceanFluidPcgFinalize(pcgFin, scalarCur, scalarNext);
                    pcgFin.Dispatch(pcgFin.FindKernel("FinalizeRZ"), 1, 1, 1);

                    BindOceanFluidPcg(pcg, scalarCur, scalarNext);
                    pcg.Dispatch(pcg.FindKernel("UpdateD"), (uint)blockCount, 1, 1);

                    (scalarCur, scalarNext) = (scalarNext, scalarCur);
                }

                // Residual diagnostics: r·r -> scalarNext[2]. Cheap (two tiny dispatches)
                // and read back only when a caller asks (test / --ocean-fluid-diagnostics).
                BindOceanFluidPcg(pcg, scalarCur, scalarNext);
                pcg.Dispatch(pcg.FindKernel("Residual"), (uint)blockCount, 1, 1);
                BindOceanFluidPcgFinalize(pcgFin, scalarCur, scalarNext);
                pcgFin.Dispatch(pcgFin.FindKernel("FinalizeResidual"), 1, 1, 1);
                oceanFluidDiagnosticScalar = scalarNext;
                oceanFluidLastIterations = iterations;

                // 6) pressure projection of the MAC face velocities.
                OFloat(project, "dt", dtSub);
                project.Dispatch(project.FindKernel("ProjectU"), uGroups, 1, 1);
                project.Dispatch(project.FindKernel("ProjectV"), vGroups, 1, 1);
                project.Dispatch(project.FindKernel("ProjectW"), wGroups, 1, 1);

                // 7) G2P (APIC C + FLIP/PIC), advect, hull collide, open-boundary respawn.
                OFloat(update, "dt", dtSub);
                OInt(update, "stepSeed", stepSeed);
                update.SetStructuredBuffer("particlesIn", particlesIn);
                update.SetRWStructuredBuffer("particlesOut", particlesOut);
                update.Dispatch(update.FindKernel("ParticleUpdate"), particleGroups, 1, 1);
                oceanFluidParticleFlip ^= 1;
            }
        }

        /// <summary>Rebuilds the particle→SDF (union of spheres with a spray-speed field)
        /// from the current particle buffer. Clear + scatter use fixed-point atomics;
        /// finalize converts to metres for the sphere trace.</summary>
        private void DispatchOceanFluidSdf(OceanSettings ocean)
        {
            if (oceanFluidSdfRawMin is null || oceanFluidSdfRawSpeed is null ||
                oceanFluidSdfField is null || oceanFluidSdfSpeedField is null ||
                oceanFluidParticlesA is null || oceanFluidParticlesB is null) return;
            int sdfN = oceanFluidSdfN;
            int cells = sdfN * sdfN * sdfN;
            uint cellGroups = (uint)((cells + 63) / 64);
            uint particleGroups = (uint)((oceanFluidParticleCapacity + 63) / 64);
            RWStructuredBuffer<OceanFluidParticle> particles =
                oceanFluidParticleFlip == 0 ? oceanFluidParticlesA : oceanFluidParticlesB;

            DivisionShader scatter = GetShader(typeof(OceanFluidSdfScatterShader));
            scatter.SetInt("sdfResolution", sdfN);
            scatter.SetFloat("sdfDx", oceanFluidSdfDx);
            scatter.SetVector("boxMin", oceanFluidCageMin);
            scatter.SetVector("boxSize", oceanFluidCageSize);
            scatter.SetInt("particleCount", oceanFluidParticleCapacity);
            scatter.SetFloat("particleRadius", oceanFluidParticleRadius);
            scatter.SetFloat("spraySpeed", OceanFluidConstants.SpraySpeedMps);
            scatter.SetFloat("sprayRadiusScale", OceanFluidConstants.SprayRadiusScale);
            scatter.SetFloat("fixedScale", OceanFluidConstants.FixedPointScale);
            scatter.SetInt("sdfSentinel", 1 << 28);
            scatter.SetStructuredBuffer("particlesIn", particles);
            scatter.SetRWStructuredBuffer("sdfRawMin", oceanFluidSdfRawMin);
            scatter.SetRWStructuredBuffer("sdfRawSpeed", oceanFluidSdfRawSpeed);
            scatter.Dispatch(scatter.FindKernel("Clear"), cellGroups, 1, 1);
            scatter.Dispatch(scatter.FindKernel("Scatter"), particleGroups, 1, 1);

            DivisionShader finalize = GetShader(typeof(OceanFluidSdfFinalizeShader));
            finalize.SetInt("sdfResolution", sdfN);
            finalize.SetFloat("fixedScale", OceanFluidConstants.FixedPointScale);
            finalize.SetInt("sdfSentinel", 1 << 28);
            finalize.SetStructuredBuffer("sdfRawMin", oceanFluidSdfRawMin);
            finalize.SetStructuredBuffer("sdfRawSpeed", oceanFluidSdfRawSpeed);
            finalize.SetRWStructuredBuffer("sdfField", oceanFluidSdfField);
            finalize.SetRWStructuredBuffer("sdfSpeedField", oceanFluidSdfSpeedField);
            finalize.Dispatch(finalize.FindKernel("Finalize"), cellGroups, 1, 1);
        }

        /// <summary>Builds the cage-footprint pressure/divergence/density/speed slice used
        /// by the Pressure debug view; on-demand debug only.</summary>
        private void DispatchOceanFluidDebugSlice()
        {
            if (oceanFluidDebugField is null || oceanFluidPressure is null ||
                oceanFluidCellType is null || oceanFluidUVel is null ||
                oceanFluidVVel is null || oceanFluidWVel is null ||
                oceanFluidMassAccum is null) return;
            DivisionShader shader = GetShader(typeof(OceanFluidDebugSliceShader));
            BindOceanFluidGrid(shader);
            OFloat(shader, "oceanLevel", GetActiveOceanSettings()?.oceanLevel ?? 0f);
            OInt(shader, "debugRes", 64);
            shader.SetStructuredBuffer("pressure", oceanFluidPressure);
            shader.SetStructuredBuffer("cellType", oceanFluidCellType);
            shader.SetStructuredBuffer("uVel", oceanFluidUVel);
            shader.SetStructuredBuffer("vVel", oceanFluidVVel!);
            shader.SetStructuredBuffer("wVel", oceanFluidWVel!);
            shader.SetStructuredBuffer("massAccum", oceanFluidMassAccum);
            shader.SetRWTexture2D("debugField", oceanFluidDebugField);
            shader.Dispatch(shader.FindKernel("DebugSlice"),
                (uint)((64 * 64 + 63) / 64), 1, 1);
        }

        /// <summary>
        /// Builds the periodic feedback transport field the ocean surface shader samples as
        /// oceanSimField: zero-fills the buffer, then a GPU kernel adds the world-anchored
        /// FLIP feedback (eta, slope, foam) at the periodic tile positions over the fixed
        /// 128 m feedback domain. Returns null when feedback is off, in which case the ocean
        /// pass binds the one-element park buffer and oceanSimEnabled == 0.
        /// </summary>
        private RWStructuredBuffer<float4>? InjectOceanFluidFeedbackIntoSimField(
            OceanFluidFrameInfo info, int simResolution)
        {
            if (!info.FeedbackActive || Context is null || oceanFluidFeedbackSurface is null)
                return null;
            int res = System.Math.Max(simResolution, 2);
            int count = res * res;
            if (oceanFluidCombinedSimBuffer is null || oceanFluidCombinedSimBuffer.Length != count)
            {
                SafeDispose(oceanFluidCombinedSimBuffer, nameof(oceanFluidCombinedSimBuffer));
                oceanFluidCombinedSimBuffer = Context.CreateRWStructuredBuffer<float4>(count);
            }
            oceanFluidCombinedSimBuffer.SetData(new float4[count]);
            oceanFluidCombinedSimBytes = (long)count * 16L;

            DivisionShader inject = GetShader(typeof(OceanFluidInjectShader));
            inject.SetInt("simResolution", res);
            inject.SetFloat("simDomainM", OceanFluidConstants.FeedbackFieldDomainM);
            inject.SetFloat("feedbackOriginX", info.OriginX);
            inject.SetFloat("feedbackOriginZ", info.OriginZ);
            inject.SetFloat("feedbackExtentM", OceanFluidConstants.FeedbackExtentM);
            inject.SetFloat("foamGain", OceanFluidConstants.FeedbackFoamInjectionGain);
            inject.SetTexture2D("feedbackSurface", oceanFluidFeedbackSurface);
            inject.SetRWStructuredBuffer("simField", oceanFluidCombinedSimBuffer);
            inject.Dispatch(inject.FindKernel("Inject"), (uint)((count + 63) / 64), 1, 1);
            return oceanFluidCombinedSimBuffer;
        }

        /// <summary>On-demand diagnostic readback of the last pressure residual (scalar
        /// buffer B[2] after the final residual reduction). Never called per frame.</summary>
        public float ReadOceanFluidResidual()
        {
            if (oceanFluidDiagnosticScalar is null)
                return oceanFluidLastResidual;
            float[] values = oceanFluidDiagnosticScalar.GetData();
            if (values.Length > 2 && float.IsFinite(values[2]))
                oceanFluidLastResidual = values[2];
            return oceanFluidLastResidual;
        }

        /// <summary>On-demand probe of particle bounds/speeds and NaN count; used by
        /// <c>--cli oceanfluidtest</c> after a deterministic render.</summary>
        public OceanFluidProbeStats ReadOceanFluidProbe()
        {
            if (oceanFluidParticlesA is null || oceanFluidParticlesB is null ||
                oceanFluidParticleCapacity <= 0)
                return default;
            RWStructuredBuffer<OceanFluidParticle> current =
                oceanFluidParticleFlip == 0 ? oceanFluidParticlesA : oceanFluidParticlesB;
            OceanFluidParticle[] particles = current.GetData();
            int nan = 0;
            float minY = float.MaxValue, maxY = float.MinValue;
            float maxSpeed = 0f;
            double sumSpeed = 0.0;
            int insideHull = 0, nearHull = 0;
            float nearHullMaxSpeed = 0f;
            int aboveSurface = 0;
            float minX = float.MaxValue, maxX = float.MinValue;
            float minZ = float.MaxValue, maxZ = float.MinValue;
            int nearColumn = 0;
            int topNearColumn = 0;
            int aboveMinus1 = 0, aboveMinus2 = 0;
            int topBand28 = 0, topBand42 = 0;
            float maxTopOffset = float.MinValue;
            double sumTopOffset = 0.0;
            float topNearY = float.MinValue;
            int topNearAboveHullBand = 0;
            float4[]? outerRead = oceanFluidOuterField?.GetData();
            for (int i = 0; i < particles.Length; i++)
            {
                float3 p = new float3(particles[i].pos.x, particles[i].pos.y, particles[i].pos.z);
                float3 v = new float3(particles[i].vel.x, particles[i].vel.y, particles[i].vel.z);
                if (!float.IsFinite(p.x) || !float.IsFinite(p.y) || !float.IsFinite(p.z) ||
                    !float.IsFinite(v.x) || !float.IsFinite(v.y) || !float.IsFinite(v.z))
                {
                    nan++;
                    continue;
                }
                minY = MathF.Min(minY, p.y);
                maxY = MathF.Max(maxY, p.y);
                minX = MathF.Min(minX, p.x);
                maxX = MathF.Max(maxX, p.x);
                minZ = MathF.Min(minZ, p.z);
                maxZ = MathF.Max(maxZ, p.z);
                if (p.y > oceanFluidCageMin.y + OceanFluidConstants.WaterDepthM - 0.2f) aboveSurface++;
                if (MathF.Abs(p.x - oceanFluidHullCenter.x) < 2f &&
                    MathF.Abs(p.z - oceanFluidHullCenter.z) < 1.5f) nearColumn++;
                if (p.y > -1.0f && MathF.Abs(p.x - oceanFluidHullCenter.x) < 2f &&
                    MathF.Abs(p.z - oceanFluidHullCenter.z) < 1.5f)
                {
                    topNearColumn++;
                    topNearY = MathF.Max(topNearY, p.y);
                    if (p.y > oceanFluidHullCenter.y - 0.525f) topNearAboveHullBand++;
                }
                if (p.y > -1.0f) aboveMinus1++;
                if (p.y > -2.0f) aboveMinus2++;
                if (outerRead is { Length: > 0 })
                {
                    const int ores = OceanFluidConstants.OuterFieldResolution;
                    float gx = (p.x - oceanFluidOuterOriginX) / OceanFluidConstants.OuterFieldExtentM * ores - 0.5f;
                    float gz = (p.z - oceanFluidOuterOriginZ) / OceanFluidConstants.OuterFieldExtentM * ores - 0.5f;
                    int ix = System.Math.Clamp((int)MathF.Floor(gx), 0, ores - 1);
                    int iz = System.Math.Clamp((int)MathF.Floor(gz), 0, ores - 1);
                    int ix1 = System.Math.Min(ix + 1, ores - 1);
                    int iz1 = System.Math.Min(iz + 1, ores - 1);
                    float txo = gx - MathF.Floor(gx);
                    float tzo = gz - MathF.Floor(gz);
                    float outerY = (1f - tzo) * ((1f - txo) * outerRead[iz * ores + ix].x + txo * outerRead[iz * ores + ix1].x)
                        + tzo * ((1f - txo) * outerRead[iz1 * ores + ix].x + txo * outerRead[iz1 * ores + ix1].x);
                    float topOffset = p.y - outerY;
                    maxTopOffset = MathF.Max(maxTopOffset, topOffset);
                    sumTopOffset += topOffset;
                    if (p.y > outerY - 0.36f && p.y < outerY - 0.26f) topBand28++;
                    if (p.y > outerY - 0.50f && p.y < outerY - 0.40f) topBand42++;
                }
                float speed = MathF.Sqrt(v.x * v.x + v.y * v.y + v.z * v.z);
                maxSpeed = MathF.Max(maxSpeed, speed);
                sumSpeed += speed;
                if (oceanFluidHullEnabled && oceanFluidHullRadii.x > 1e-4f)
                {
                    float3 d = p - oceanFluidHullCenter;
                    float3 local = new float3(
                        d.x * oceanFluidHullAxisX.x + d.y * oceanFluidHullAxisX.y + d.z * oceanFluidHullAxisX.z,
                        d.x * oceanFluidHullAxisY.x + d.y * oceanFluidHullAxisY.y + d.z * oceanFluidHullAxisY.z,
                        d.x * oceanFluidHullAxisZ.x + d.y * oceanFluidHullAxisZ.y + d.z * oceanFluidHullAxisZ.z);
                    float3 q = new float3(local.x / oceanFluidHullRadii.x,
                        local.y / oceanFluidHullRadii.y, local.z / oceanFluidHullRadii.z);
                    float q2 = q.x * q.x + q.y * q.y + q.z * q.z;
                    if (q2 < 1f) insideHull++;
                    // Shell within 1.5x the hull radii: the water that should feel the bow.
                    if (q2 < 1.5f * 1.5f)
                    {
                        nearHull++;
                        nearHullMaxSpeed = MathF.Max(nearHullMaxSpeed, speed);
                    }
                }
            }
            float residual = ReadOceanFluidResidual();
            return new OceanFluidProbeStats(particles.Length, nan,
                nan >= particles.Length ? 0f : minY, nan >= particles.Length ? 0f : maxY,
                maxSpeed, particles.Length > 0 ? (float)(sumSpeed / particles.Length) : 0f,
                residual, oceanFluidPressureIterations, oceanFluidSimTime,
                insideHull, nearHull, nearHullMaxSpeed, aboveSurface,
                nan >= particles.Length ? 0f : minX, nan >= particles.Length ? 0f : maxX,
                nan >= particles.Length ? 0f : minZ, nan >= particles.Length ? 0f : maxZ,
                nearColumn, topNearColumn, aboveMinus1, aboveMinus2, topBand28, topBand42,
                maxTopOffset, particles.Length > 0 ? (float)(sumTopOffset / particles.Length) : 0f,
                topNearY, topNearAboveHullBand);
        }

        /// <summary>Called from CleanupResources; releases every Ocean Fluid target.</summary>
        private void DisposeOceanFluidResources()
        {
            ReleaseOceanFluidResources();
        }

        /// <summary>
        /// Releases Ocean Fluid state when the ocean pass is gated off (ocean checkbox off,
        /// non-procedural sky, debug view, missing camera, ...). The checkbox only acts while
        /// the ocean exists, so this keeps "ocean off" byte-identical and allocation-free.
        /// </summary>
        private void ReleaseOceanFluidIfIdle()
        {
            if (oceanFluidActive || OceanFluidResourcesExist)
            {
                ReleaseOceanFluidResources();
                oceanFluidLogged = false;
            }
        }

        /// <summary>Allocates the per-quality grid, coupling, particle and SDF resources.
        /// Reallocates only when the quality tier changes. The renderer's context is
        /// required; callers guarantee ocean fluid is enabled and the ocean pass runs.</summary>
        private void EnsureOceanFluidResources(OceanSettings ocean, OceanFluidQuality quality)
        {
            if (Context is null) return;
            if (oceanFluidAllocatedQuality == (int)quality && OceanFluidResourcesExist) return;

            ReleaseOceanFluidResources();

            int n = OceanFluidConstants.GridResolution(quality);
            int cells = n * n * n;
            int uCount = (n + 1) * n * n;
            int vCount = n * (n + 1) * n;
            int wCount = n * n * (n + 1);
            int sdfN = OceanFluidConstants.SdfResolution(quality);
            int sdfCells = sdfN * sdfN * sdfN;
            int capacity = OceanFluidConstants.ParticleCapacity(quality);
            int outerCount = OceanFluidConstants.OuterFieldResolution * OceanFluidConstants.OuterFieldResolution;
            int feedbackCount = OceanFluidConstants.FeedbackResolution * OceanFluidConstants.FeedbackResolution;

            DivisionComputeContext context = Context;
            oceanFluidGridN = n;
            oceanFluidSdfN = sdfN;
            oceanFluidParticleCapacity = capacity;
            oceanFluidSubsteps = OceanFluidConstants.Substeps(quality);
            oceanFluidPressureIterations = OceanFluidConstants.PressureIterations(quality);
            oceanFluidDx = OceanFluidConstants.CageSizeM / n;
            oceanFluidSdfDx = OceanFluidConstants.CageSizeM / sdfN;
            oceanFluidRestParticlesPerCell = OceanFluidConstants.RestParticlesPerCell(quality);
            oceanFluidParticleRadius = OceanFluidConstants.ParticleRadiusM(quality);
            oceanFluidPcgBlockCount = OceanFluidConstants.PcgBlockCount(n);

            oceanFluidMassAccum = context.CreateRWStructuredBuffer<int>(cells);
            oceanFluidUNum = context.CreateRWStructuredBuffer<int>(uCount);
            oceanFluidUDen = context.CreateRWStructuredBuffer<int>(uCount);
            oceanFluidVNum = context.CreateRWStructuredBuffer<int>(vCount);
            oceanFluidVDen = context.CreateRWStructuredBuffer<int>(vCount);
            oceanFluidWNum = context.CreateRWStructuredBuffer<int>(wCount);
            oceanFluidWDen = context.CreateRWStructuredBuffer<int>(wCount);
            oceanFluidCellType = context.CreateRWStructuredBuffer<int>(cells);
            oceanFluidRhs = context.CreateRWStructuredBuffer<float>(cells);
            oceanFluidPressure = context.CreateRWStructuredBuffer<float>(cells);
            oceanFluidPcgR = context.CreateRWStructuredBuffer<float>(cells);
            oceanFluidPcgZ = context.CreateRWStructuredBuffer<float>(cells);
            oceanFluidPcgQ = context.CreateRWStructuredBuffer<float>(cells);
            oceanFluidPcgD = context.CreateRWStructuredBuffer<float>(cells);
            oceanFluidPcgPartial = context.CreateRWStructuredBuffer<float>(oceanFluidPcgBlockCount);
            oceanFluidPcgScalarA = context.CreateRWStructuredBuffer<float>(4);
            oceanFluidPcgScalarB = context.CreateRWStructuredBuffer<float>(4);
            oceanFluidUVel = context.CreateRWStructuredBuffer<float>(uCount);
            oceanFluidVVel = context.CreateRWStructuredBuffer<float>(vCount);
            oceanFluidWVel = context.CreateRWStructuredBuffer<float>(wCount);

            oceanFluidOuterField = context.CreateRWStructuredBuffer<float4>(outerCount);
            oceanFluidFeedbackStateA = context.CreateRWStructuredBuffer<float4>(feedbackCount);
            oceanFluidFeedbackStateB = context.CreateRWStructuredBuffer<float4>(feedbackCount);
            oceanFluidFeedbackDrive = context.CreateRWStructuredBuffer<float4>(feedbackCount);
            oceanFluidFeedbackAux = context.CreateRWStructuredBuffer<float4>(feedbackCount);
            oceanFluidFlipHeight = context.CreateRWStructuredBuffer<int>(feedbackCount);
            oceanFluidFoamAccum = context.CreateRWStructuredBuffer<int>(feedbackCount);
            oceanFluidFeedbackSurface = context.CreateRWTexture2D<float4>(
                OceanFluidConstants.FeedbackResolution, OceanFluidConstants.FeedbackResolution);
            // 64x64 pressure/divergence debug slice over the cage XZ footprint.
            oceanFluidDebugField = context.CreateRWTexture2D<float4>(64, 64);

            oceanFluidParticlesA = context.CreateRWStructuredBuffer<OceanFluidParticle>(capacity);
            oceanFluidParticlesB = context.CreateRWStructuredBuffer<OceanFluidParticle>(capacity);
            oceanFluidSdfRawMin = context.CreateRWStructuredBuffer<int>(sdfCells);
            oceanFluidSdfRawSpeed = context.CreateRWStructuredBuffer<int>(sdfCells);
            oceanFluidSdfField = context.CreateRWStructuredBuffer<float>(sdfCells);
            oceanFluidSdfSpeedField = context.CreateRWStructuredBuffer<float>(sdfCells);

            oceanFluidAllocatedQuality = (int)quality;
            oceanFluidInitialized = false;
            oceanFluidParticleFlip = 0;
            oceanFluidFeedbackFlip = 0;
            oceanFluidFeedbackOriginSet = false;
            oceanFluidFeedbackClearPending = true;
            oceanFluidCouplingWasOn = false;
        }

        /// <summary>Read-only accounting snapshot for the Memory window / diagnostics.
        /// Lock-free: the render thread publishes a fresh value once per active frame and
        /// on release, so the UI never reads torn fields or blocks the renderer.</summary>
        public OceanFluidMemoryStats GetOceanFluidMemoryStats()
            => Volatile.Read(ref oceanFluidMemorySnapshot)?.Value ?? default;

        private void PublishOceanFluidMemoryStats()
        {
            Volatile.Write(ref oceanFluidMemorySnapshot, new OceanFluidMemoryHolder
            {
                Value = ComputeOceanFluidMemoryStats(),
            });
        }

        private OceanFluidMemoryStats ComputeOceanFluidMemoryStats()
        {
            if (!OceanFluidResourcesExist || oceanFluidAllocatedQuality < 0)
                return new OceanFluidMemoryStats(false, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

            long n = oceanFluidGridN;
            long cells = n * n * n;
            long uCount = (n + 1) * n * n;
            long vCount = n * (n + 1) * n;
            long wCount = n * n * (n + 1);
            long sdfN = oceanFluidSdfN;
            long sdfCells = sdfN * sdfN * sdfN;
            long capacity = oceanFluidParticleCapacity;
            int outerCount = OceanFluidConstants.OuterFieldResolution * OceanFluidConstants.OuterFieldResolution;
            int feedbackCount = OceanFluidConstants.FeedbackResolution * OceanFluidConstants.FeedbackResolution;

            long particleBytes = capacity * 80L * 2L;
            // 7 int accumulators + cellType + rhs/pressure/R/Z/Q/D float grids, scalar
            // buffers, block partials, and the three projected face velocity grids.
            long gridBytes = 8L * cells * 4L + 6L * cells * 4L + oceanFluidPcgBlockCount * 4L
                + 2L * 4L * 4L + (uCount + vCount + wCount) * 4L;
            long sdfBytes = sdfCells * 16L; // two int raw + two float fields
            long couplingBytes = (outerCount * 16L) + (feedbackCount * (4L * 16L + 2L * 4L))
                + (long)OceanFluidConstants.FeedbackResolution * OceanFluidConstants.FeedbackResolution * 16L
                + 64L * 64L * 16L + oceanFluidCombinedSimBytes;
            long renderBytes = 0L;
            if (oceanFluidDepthBefore is not null)
                renderBytes += (long)oceanFluidDepthBefore.Width * oceanFluidDepthBefore.Height * 16L * 3L;
            long total = particleBytes + gridBytes + sdfBytes + couplingBytes + renderBytes;
            return new OceanFluidMemoryStats(true, oceanFluidAllocatedQuality, oceanFluidGridN,
                oceanFluidParticleCapacity, oceanFluidSdfN, particleBytes, gridBytes, sdfBytes,
                couplingBytes, renderBytes, total, oceanFluidSubsteps,
                oceanFluidPressureIterations);
        }
    }
}
