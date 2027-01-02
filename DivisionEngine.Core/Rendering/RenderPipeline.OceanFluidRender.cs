//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Ocean Fluid liquid surface pass: a bounded sphere trace of the particle→SDF written
// into the same G-buffer the ocean surface pass writes, immediately after the ocean and
// before SkyDetail. The pass snapshots the current depth/colour/material first (the
// G-buffer pattern the ocean uses) so it can depth-test against the ocean/objects and
// blend its soft cage-edge fade into the existing colour. No triangles, no SDFShader3D
// change, no temporal history; the SDF itself is built from the current particle state
// each frame.
//
using DivisionEngine.Components;
using DivisionEngine.Rendering.Ocean;
using DivisionEngine.Systems;

namespace DivisionEngine.Rendering
{
    public partial class RenderPipeline
    {
        /// <summary>
        /// Runs the sphere-traced liquid surface into renderTex/depthNormals/material/etc.
        /// Called immediately after RunOceanSeascapeSurface (the ocean surface pass). Does nothing when Ocean Fluid
        /// is off, or for debug views that deliberately hide the liquid (OceanOnly,
        /// Feedback, Pressure); FlipOnly lets the pass draw over unmodified SDF pixels.
        /// </summary>
        private void RunOceanFluidSurface(SDFWorldDTO worldData, int texWidth, int texHeight,
            float2 cameraJitter, int frameIndex, GpuTimingCapture? timedCapture)
        {
            if (!oceanFluidActive) return;
            OceanSettings? ocean = GetActiveOceanSettings();
            if (ocean is null || !ocean.oceanEnabled || !ocean.oceanFluidEnabled) return;
            if (CurrentDebugMode != DebugMode.None || OceanDebugView != 0) return;
            if (!OceanPassEnabled(worldData)) return;
            if (ocean.oceanFluidDebug == OceanFluidDebugView.OceanOnly) return;
            if (ocean.oceanFluidDebug is OceanFluidDebugView.Feedback or OceanFluidDebugView.Pressure)
            {
                RunOceanFluidDebugOverlay(worldData, texWidth, texHeight, cameraJitter, frameIndex,
                    ocean, timedCapture);
                return;
            }
            if (oceanFluidSdfField is null || oceanFluidSdfSpeedField is null ||
                oceanFluidFeedbackSurface is null || oceanFluidDepthBefore is null && renderTex is null)
                return;
            if (depthNormalsTex is null || renderTex is null || materialTex is null ||
                reflectionTex is null || refractionTex is null || primaryPositionTex is null ||
                objectIdBuffer is null || atmosphereSkyViewLut is null ||
                SDFRenderSystem.WorldDataBuffer is null)
                return;

            // Snapshot the G-buffer the ocean/SDF passes just wrote. The liquid trace reads
            // these as SRVs while the live targets become UAVs (no SRV/UAV alias).
            if (oceanFluidDepthBefore is null || oceanFluidDepthBefore.Width != texWidth ||
                oceanFluidDepthBefore.Height != texHeight)
            {
                SafeDispose(oceanFluidDepthBefore, nameof(oceanFluidDepthBefore));
                SafeDispose(oceanFluidColorBefore, nameof(oceanFluidColorBefore));
                SafeDispose(oceanFluidMaterialBefore, nameof(oceanFluidMaterialBefore));
                oceanFluidDepthBefore = Context!.CreateRWTexture2D<float4>(texWidth, texHeight);
                oceanFluidColorBefore = Context!.CreateRWTexture2D<float4>(texWidth, texHeight);
                oceanFluidMaterialBefore = Context!.CreateRWTexture2D<float4>(texWidth, texHeight);
            }
            depthNormalsTex.CopyTo(oceanFluidDepthBefore);
            renderTex.CopyTo(oceanFluidColorBefore!);
            materialTex.CopyTo(oceanFluidMaterialBefore!);

            DivisionShader shader = GetShader(typeof(OceanFluidRenderShader));
            shader.SetFloat("width", texWidth);
            shader.SetFloat("height", texHeight);
            shader.SetFloat("aspect", texWidth / (float)texHeight);
            shader.SetVector("jitter", cameraJitter);
            shader.SetInt("enableCheckerboard", CheckerboardRenderingEnabled ? 1 : 0);
            shader.SetInt("frameIndex", frameIndex);
            shader.SetInt("sdfResolution", oceanFluidSdfN);
            shader.SetFloat("sdfDx", oceanFluidSdfDx);
            shader.SetVector("boxMin", oceanFluidCageMin);
            shader.SetVector("boxSize", oceanFluidCageSize);
            shader.SetFloat("edgeFadeM", OceanFluidConstants.EdgeFadeM);
            shader.SetInt("traceSteps", OceanFluidConstants.TraceSteps(ocean.oceanFluidQuality));
            shader.SetFloat("traceEpsilon", 0.006f);
            shader.SetFloat("traceStepScale", 0.7f);
            shader.SetFloat("oceanLevel", ocean.oceanLevel);
            float3 fluidDeepScatter = ocean.oceanDeepColorFromIops
                ? OceanGenera.OceanDeepScatterFromIops(ocean.oceanWaterAbsorption, ocean.oceanWaterScattering)
                : ocean.oceanDeepColor.rgb;
            shader.SetVector("oceanDeepColor", new float4(fluidDeepScatter, 1f));
            shader.SetFloat("oceanShallowTint", ocean.oceanShallowTint);
            shader.SetVector("oceanShallowColor", ocean.oceanShallowColor);
            shader.SetInt("oceanReflectionEnabled", ocean.oceanReflectionEnabled ? 1 : 0);
            shader.SetFloat("oceanReflectionGain", ocean.oceanReflectionGain);
            shader.SetFloat("oceanFresnelCap", ocean.oceanFresnelCap);
            shader.SetFloat("oceanSunHighlightStrength", ocean.oceanSunHighlightStrength);
            shader.SetVector("oceanWaterAbsorption", ocean.oceanWaterAbsorption);
            shader.SetVector("oceanWaterScattering", ocean.oceanWaterScattering);
            shader.SetFloat("oceanWaterMaxPathM", ocean.oceanWaterMaxPathM);
            shader.SetFloat("oceanFoam", ocean.oceanFoam);
            shader.SetFloat("oceanFluidFoamEnabled", ocean.oceanFluidFoam ? 1f : 0f);
            shader.SetInt("oceanFluidDebug", (int)ocean.oceanFluidDebug);
            shader.SetFloat("feedbackOriginX", oceanFluidFeedbackOriginX);
            shader.SetFloat("feedbackOriginZ", oceanFluidFeedbackOriginZ);
            shader.SetFloat("feedbackExtentM", OceanFluidConstants.FeedbackExtentM);
            shader.SetStructuredBuffer("worldData", SDFRenderSystem.WorldDataBuffer);
            shader.SetTexture2D("atmosphereSkyView", atmosphereSkyViewLut);
            shader.SetStructuredBuffer("oceanFluidSdf", oceanFluidSdfField);
            shader.SetStructuredBuffer("oceanFluidSpeed", oceanFluidSdfSpeedField);
            shader.SetTexture2D("oceanFluidDepthBefore", oceanFluidDepthBefore);
            shader.SetTexture2D("oceanFluidColorBefore", oceanFluidColorBefore!);
            shader.SetTexture2D("oceanFluidMaterialBefore", oceanFluidMaterialBefore!);
            shader.SetTexture2D("oceanFluidFeedback", oceanFluidFeedbackSurface);
            shader.SetRWTexture2D("outputTexture", renderTex);
            shader.SetRWTexture2D("depthNormals", depthNormalsTex);
            shader.SetRWTexture2D("materialBuffer", materialTex);
            shader.SetRWTexture2D("reflectionTexture", reflectionTex);
            shader.SetRWTexture2D("refractionTexture", refractionTex);
            shader.SetRWTexture2D("primaryPosition", primaryPositionTex);
            shader.SetRWBuffer("entityIdBuffer", objectIdBuffer);

            bool checkerboard = CheckerboardRenderingEnabled;
            int dispatchWidth = checkerboard ? (texWidth + 1) / 2 : texWidth;
            TimedDispatch2D(timedCapture, shader, shader.FindKernel("Execute"), dispatchWidth,
                texHeight, GpuTimingCapture.SlotOceanFluidRender);

            if (OceanFluidDiagnostics)
            {
                OceanFluidProbeStats probe = ReadOceanFluidProbe();
                string outerStats = "";
                if (oceanFluidOuterField is not null)
                {
                    float4[] outer = oceanFluidOuterField.GetData();
                    float lo = float.MaxValue, hi = float.MinValue;
                    double sum = 0.0;
                    for (int i = 0; i < outer.Length; i++)
                    {
                        lo = MathF.Min(lo, outer[i].x);
                        hi = MathF.Max(hi, outer[i].x);
                        sum += outer[i].x;
                    }
                    outerStats = $" outerY=[{lo:F2},{hi:F2}] mean={sum / Math.Max(1, outer.Length):F2}";
                }
                Debug.Info($"OceanFluid: particles={probe.Particles} nan={probe.NanParticles} " +
                    $"y=[{probe.MinY:F2},{probe.MaxY:F2}] maxSpeed={probe.MaxSpeed:F2} " +
                    $"meanSpeed={probe.MeanSpeed:F2} residual={probe.LastResidual:F3} " +
                    $"iters={probe.PressureIterations} simTime={probe.TimeSeconds:F2}s " +
                    $"hullVel=({oceanFluidHullVelocity.x:F2},{oceanFluidHullVelocity.y:F2},{oceanFluidHullVelocity.z:F2}) " +
                    $"hull={oceanFluidHullEnabled} inside={probe.InsideHullParticles} " +
                    $"near={probe.NearHullParticles} nearMaxSpeed={probe.NearHullMaxSpeed:F2} " +
                    $"center=({oceanFluidHullCenter.x:F2},{oceanFluidHullCenter.y:F2},{oceanFluidHullCenter.z:F2}) " +
                    $"cage=({oceanFluidCageMin.x:F2},{oceanFluidCageMin.z:F2}) " +
                    $"boundsX=[{probe.MinX:F1},{probe.MaxX:F1}] boundsZ=[{probe.MinZ:F1},{probe.MaxZ:F1}] " +
                    $"aboveSurface={probe.AboveSurfaceParticles} radii=({oceanFluidHullRadii.x:F2},{oceanFluidHullRadii.y:F2},{oceanFluidHullRadii.z:F2}) " +
                    $"axisX=({oceanFluidHullAxisX.x:F2},{oceanFluidHullAxisX.y:F2},{oceanFluidHullAxisX.z:F2}) " +
                    $"axisY=({oceanFluidHullAxisY.x:F2},{oceanFluidHullAxisY.y:F2},{oceanFluidHullAxisY.z:F2}) " +
                    $"nearColumn={probe.NearColumnParticles} topNearColumn={probe.TopNearColumnParticles} " +
                    $"above-1={probe.AboveMinus1Particles} above-2={probe.AboveMinus2Particles}" +
                    $" topBand28={probe.TopBand28Particles} topBand42={probe.TopBand42Particles}" +
                    $" maxTopOffset={probe.MaxTopOffset:F3} meanTopOffset={probe.MeanTopOffset:F3}" +
                    $" topNearY={probe.TopNearY:F2} topNearAboveHullBand={probe.TopNearAboveHullBand}" +
                    outerStats);
            }
        }

        /// <summary>
        /// Feedback/Pressure AOV overlay: a light full-screen pass that intersects the camera
        /// ray with the sea-level plane and paints the world-space feedback field or the
        /// cage-footprint pressure/divergence/density slice over the ocean. The ocean surface
        /// shader is untouched; SkyDetail/gas are skipped for these AOV frames.
        /// </summary>
        private void RunOceanFluidDebugOverlay(SDFWorldDTO worldData, int texWidth, int texHeight,
            float2 cameraJitter, int frameIndex, OceanSettings ocean, GpuTimingCapture? timedCapture)
        {
            if (renderTex is null || oceanFluidFeedbackSurface is null ||
                oceanFluidDebugField is null || SDFRenderSystem.WorldDataBuffer is null) return;
            DivisionShader shader = GetShader(typeof(OceanFluidDebugOverlayShader));
            shader.SetFloat("width", texWidth);
            shader.SetFloat("height", texHeight);
            shader.SetFloat("aspect", texWidth / (float)texHeight);
            shader.SetVector("jitter", cameraJitter);
            shader.SetInt("enableCheckerboard", CheckerboardRenderingEnabled ? 1 : 0);
            shader.SetInt("frameIndex", frameIndex);
            shader.SetFloat("oceanLevel", ocean.oceanLevel);
            shader.SetInt("debugMode", (int)ocean.oceanFluidDebug);
            shader.SetFloat("feedbackOriginX", oceanFluidFeedbackOriginX);
            shader.SetFloat("feedbackOriginZ", oceanFluidFeedbackOriginZ);
            shader.SetFloat("feedbackExtentM", OceanFluidConstants.FeedbackExtentM);
            shader.SetFloat("feedbackMaxEta", OceanFluidConstants.FeedbackMaxEtaM);
            shader.SetFloat("cageMinX", oceanFluidCageMin.x);
            shader.SetFloat("cageMinZ", oceanFluidCageMin.z);
            shader.SetFloat("cageSizeM", OceanFluidConstants.CageSizeM);
            shader.SetStructuredBuffer("worldData", SDFRenderSystem.WorldDataBuffer);
            shader.SetTexture2D("feedbackSurface", oceanFluidFeedbackSurface);
            shader.SetTexture2D("debugField", oceanFluidDebugField);
            shader.SetRWTexture2D("outputTexture", renderTex);
            bool checkerboard = CheckerboardRenderingEnabled;
            int dispatchWidth = checkerboard ? (texWidth + 1) / 2 : texWidth;
            TimedDispatch2D(timedCapture, shader, shader.FindKernel("Execute"), dispatchWidth,
                texHeight, GpuTimingCapture.SlotOceanFluidRender);
        }
    }
}
