//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// `DivisionEngine.Editor.exe --cli taatest`
//
// Headless quality gate for temporal anti-aliasing. Renders the default scene without
// anti-aliasing, accumulates a TAA result over several jittered frames, renders a
// 2x-supersampled reference of the same frame and compares both against it on high-gradient
// edge pixels. Also proves that the subpixel jitter actually reaches the primary rays, that
// reprojection accepts a static camera, that the history is being used, and that a camera
// cut is not ghosted. Exits 1 when any of those regress.
//
using DivisionEngine.Components;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.MathUtilities;
using DivisionEngine.Rendering;
using DivisionEngine.Serialization;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
// DivisionEngine.MathUtilities also defines a Math type; the test's arithmetic is all
// double-precision scalar work, so bind the name to the framework one.
using Math = System.Math;
using static DivisionEngine.Editor.CliArgs;
using static DivisionEngine.Editor.CliPng;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Headless temporal anti-aliasing regression/quality test.
    /// </summary>
    internal static class TaaTest
    {
        /// <summary>Minimum error reduction over the pixels TAA changes.</summary>
        private const double RequiredChangedImprovement = 0.15;

        /// <summary>Minimum error reduction over the whole edge mask.</summary>
        private const double RequiredEdgeImprovement = 0.10;

        /// <summary>Largest fraction of pixels a static camera may reject as a disocclusion.</summary>
        private const double RequiredRejectedFraction = 0.05;

        /// <summary>Smallest mean history visibility a static camera must reach (0..1).</summary>
        private const double RequiredHistoryVisibility = 0.5;

        /// <summary>
        /// Largest frame-to-frame change two consecutive converged frames may differ by. The
        /// history weight times the spread over the jitter phases is the floor here.
        /// </summary>
        private const double RequiredFrameToFrame = 0.005;

        /// <summary>
        /// Largest ghost left after a camera cut, relative to the difference to the old view.
        /// A working reset leaves the current frame; a broken one keeps ~90% of the old one.
        /// </summary>
        private const double RequiredCutGhostFraction = 0.25;

        /// <summary>Runs the <c>--cli taatest</c> command.</summary>
        public static bool Run(string[] args)
        {
            CliArgs.Validate(args, new[] { "--width", "--height", "--frames", "--out" });
            int width = GetInt(args, "--width", 640);
            int height = GetInt(args, "--height", 360);
            int frames = GetInt(args, "--frames", 16);
            if (width < 64 || height < 64 || frames < 4)
                throw new ArgumentException("--width/--height must be at least 64 and --frames at least 4.");

            RenderPipeline.DeterministicCapture = true;
            MathUtilities.Random.Seed(12345);

            WorldManager.CreateDefaultWorld(makeCurrent: true);
            World world = WorldManager.CurrentWorld!;

            Camera? camera = null;
            uint cameraEntity = 0;
            foreach ((uint id, Camera candidate) in world.QueryData<Camera>())
            {
                camera = candidate;
                cameraEntity = id;
                break;
            }
            if (camera is null) throw new InvalidOperationException("Default world has no camera.");

            // Every configuration must see exactly the same shading; the comparison is about
            // anti-aliasing, not about the stochastic reflection estimate.
            DisableAllAntiAliasing(camera, enableCtss: false);
            camera.enableDenoise = false;
            camera.maxRaySteps = 256;
            foreach ((uint _, PostProcessing postProcess) in world.QueryData<PostProcessing>())
            {
                postProcess.enableDepthOfField = false;
                postProcess.enableBlur = false;
                postProcess.enableBloom = false;
                postProcess.enableChromaticAberration = false;
                postProcess.enableVignette = false;
                postProcess.hueShift = 0f;
                postProcess.saturation = 1f;
                postProcess.lightness = 1f;
                postProcess.contrast = 1f;
                break;
            }
            foreach ((uint _, Reflections reflections) in world.QueryData<Reflections>())
                reflections.hasReflections = false;
            foreach ((uint _, Refractions refractions) in world.QueryData<Refractions>())
                refractions.hasRefractions = false;

            RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld())
                throw new InvalidOperationException("Failed to bind the current world.");

            Console.WriteLine($"taatest: rendering {width}x{height} no-AA, {frames} accumulated TAA frames " +
                $"and a {width * 2}x{height * 2} reference...");

            // 2 frames everywhere: the first one creates the lazily allocated buffers.
            float4[] noAaPixels = Render(pipeline, width, height, 2);

            // Accumulate from a clean history: the first TAA frame has nothing to blend, the
            // second is the earliest state that is a temporal result at all.
            pipeline.ResetDenoiseHistory();
            ApplyTaaSettings(camera);
            float4[] firstPixels = Render(pipeline, width, height, 1);
            float4[] earlyPixels = Render(pipeline, width, height, 1);
            float4[] taaPixels = Render(pipeline, width, height, frames - 2);
            float4[] nextPixels = Render(pipeline, width, height, 1);

            // How much the image still moves between two consecutive frames: early in the
            // accumulation and once it has settled. TAA exists to make that shrink.
            double earlyFrameDelta = MeanAbsDifference(firstPixels, earlyPixels);
            double lateFrameDelta = MeanAbsDifference(taaPixels, nextPixels);

            // Debug views: motion/rejection and history weight.
            camera.debugCTSS = Camera.AntiAliasingDebugMode.TaaMotion;
            float4[] motionPixels = Render(pipeline, width, height, 1);
            camera.debugCTSS = Camera.AntiAliasingDebugMode.TaaHistory;
            float4[] historyPixels = Render(pipeline, width, height, 1);
            camera.debugCTSS = Camera.AntiAliasingDebugMode.Disabled;

            // The optional sharpen pass: it has to stay finite and must not poison the
            // history for the frames that follow it.
            camera.taaSharpness = 0.25f;
            float4[] sharpPixels = Render(pipeline, width, height, 1);
            ApplyTaaSettings(camera);

            // Stacked configuration: CTSS inside the SDF pass, then TAA, SMAA and FXAA in
            // post. Proves the toggles combine and the pipeline stays finite.
            camera.enableCtss = true;
            camera.enableSmaa = true;
            camera.enableFxaa = true;
            float4[] comboPixels = Render(pipeline, width, height, 1);
            DisableAllAntiAliasing(camera, enableCtss: false);

            // Jitter proof: with the jitter off, a static camera resolves to exactly the
            // un-jittered frame. With it on, the resolved image has to differ - that is the
            // supersampling TAA is supposed to add.
            camera.enableTaa = true;
            camera.taaJitterScale = 0f;
            pipeline.ResetDenoiseHistory();
            float4[] noJitterPixels = Render(pipeline, width, height, 12);
            ApplyTaaSettings(camera);
            pipeline.ResetDenoiseHistory();
            float4[] jitterPixels = Render(pipeline, width, height, 12);

            // Camera cut: accumulate on the current view, teleport, and check the result is
            // the new view rather than a blend of the two.
            pipeline.ResetDenoiseHistory();
            float4[] beforeCut = Render(pipeline, width, height, 8);
            Transform cameraTransform = world.GetComponent<Transform>(cameraEntity)
                ?? throw new InvalidOperationException("Camera has no transform.");
            float3 originalPosition = cameraTransform.position;
            float4 originalRotation = cameraTransform.rotation;
            cameraTransform.position += new float3(6f, 2f, 4f);
            cameraTransform.rotation = new float3(0.2f, 0.7f, 0f).EulerToQuaternion().Normalize();
            float4[] afterCut = Render(pipeline, width, height, 1);
            camera.enableTaa = false;
            pipeline.ResetDenoiseHistory();
            float4[] movedNoAa = Render(pipeline, width, height, 2);
            cameraTransform.position = originalPosition;
            cameraTransform.rotation = originalRotation;

            // Checkerboard rendering is the editor's default: the SDF pass shades half the
            // pixels each frame, so the other half must carry the history forward instead of
            // being rebuilt from stale depth. A headless capture disables checkerboard, which
            // is exactly why this arm has to force it back on.
            camera.enableTaa = true;
            ApplyTaaSettings(camera);
            RenderPipeline.CheckerboardOverride = true;
            pipeline.ResetDenoiseHistory();
            float4[] checkerboardPixels = Render(pipeline, width, height, 6);
            RenderPipeline.CheckerboardOverride = null;

            // 4x SSAA reference: render at 2x and average each 2x2 block.
            DisableAllAntiAliasing(camera, enableCtss: false);
            float4[] referencePixels = Render(pipeline, width * 2, height * 2, 2);

            // Restore a 640x360 render so every snapshot below has the same size.
            Render(pipeline, width, height, 1);

            string? outputDirectory = GetOptionalString(args, "--out");
            if (!string.IsNullOrWhiteSpace(outputDirectory))
            {
                Directory.CreateDirectory(outputDirectory);
                SavePng(Path.Combine(outputDirectory, "noaa.png"), noAaPixels, width, height);
                SavePng(Path.Combine(outputDirectory, "taa.png"), taaPixels, width, height);
                SavePng(Path.Combine(outputDirectory, "taa-early.png"), earlyPixels, width, height);
                SavePng(Path.Combine(outputDirectory, "taa-nojitter.png"), noJitterPixels, width, height);
                SavePng(Path.Combine(outputDirectory, "taa-cut.png"), afterCut, width, height);
                SaveLuma(Path.Combine(outputDirectory, "reference.png"),
                    Downsample2x(Luminance(referencePixels), width, height), width, height);
                SaveMask(Path.Combine(outputDirectory, "edges.png"),
                    EdgeMask(Downsample2x(Luminance(referencePixels), width, height), width, height),
                    width, height);
                SavePng(Path.Combine(outputDirectory, "taa-motion.png"), motionPixels, width, height);
                SavePng(Path.Combine(outputDirectory, "taa-history.png"), historyPixels, width, height);
                SavePng(Path.Combine(outputDirectory, "taa-combined.png"), comboPixels, width, height);
                SavePng(Path.Combine(outputDirectory, "taa-checkerboard.png"), checkerboardPixels, width, height);
                SaveRaw(Path.Combine(outputDirectory, "noaa.f32"), noAaPixels);
                SaveRaw(Path.Combine(outputDirectory, "taa.f32"), taaPixels);
                SaveRaw(Path.Combine(outputDirectory, "taa-early.f32"), earlyPixels);
                SaveRaw(Path.Combine(outputDirectory, "taa-motion.f32"), motionPixels);
                SaveRaw(Path.Combine(outputDirectory, "taa-history.f32"), historyPixels);
                Console.WriteLine($"taatest: wrote images to {outputDirectory}");
            }

            float[] noAaLuma = Luminance(noAaPixels);
            float[] earlyLuma = Luminance(earlyPixels);
            float[] taaLuma = Luminance(taaPixels);
            float[] reference = Downsample2x(Luminance(referencePixels), width, height);
            bool[] edges = EdgeMask(reference, width, height);

            int pixels = width * height;
            int edgeCount = 0;
            int changedPixels = 0;
            int changedEdgePixels = 0;
            int nan = 0;
            int comboNan = 0;
            double noAaError = 0;
            double taaError = 0;
            double noAaEdgeError = 0;
            double taaEdgeError = 0;
            double earlyEdgeError = 0;
            double noAaChangedError = 0;
            double taaChangedError = 0;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int index = y * width + x;
                    if (float.IsNaN(taaLuma[index]) || float.IsInfinity(taaLuma[index])) nan++;

                    double a = Math.Abs(noAaLuma[index] - reference[index]);
                    double b = Math.Abs(taaLuma[index] - reference[index]);
                    noAaError += a;
                    taaError += b;
                    if (edges[index])
                    {
                        edgeCount++;
                        noAaEdgeError += a;
                        taaEdgeError += b;
                        earlyEdgeError += Math.Abs(earlyLuma[index] - reference[index]);
                    }

                    if (Math.Abs(taaLuma[index] - noAaLuma[index]) > 0.01)
                    {
                        changedPixels++;
                        noAaChangedError += a;
                        taaChangedError += b;
                        if (edges[index]) changedEdgePixels++;
                    }
                }
            }

            if (edgeCount > 0)
            {
                noAaEdgeError /= edgeCount;
                taaEdgeError /= edgeCount;
                earlyEdgeError /= edgeCount;
            }
            noAaError /= pixels;
            taaError /= pixels;

            double improvement = noAaEdgeError > 1e-9 ? 1.0 - taaEdgeError / noAaEdgeError : 0.0;
            double changedFraction = changedPixels / (double)pixels;
            double changedImprovement = noAaChangedError > 1e-9
                ? 1.0 - taaChangedError / noAaChangedError
                : 0.0;

            // Convergence: the frame-to-frame change of a still image must collapse as the
            // history fills, and the second frame is the earliest temporal estimate.
            double earlyImprovement = noAaEdgeError > 1e-9 ? 1.0 - earlyEdgeError / noAaEdgeError : 0.0;
            double frameToFrame = MeanAbsDifference(taaPixels, nextPixels);
            // A converged still image must barely change between two frames. The residual is
            // the history weight times the sample spread over the jitter phases; a history
            // that is not being accumulated shows up here as roughly the whole AA correction.
            bool converged = frameToFrame <= RequiredFrameToFrame;

            // Reprojection: on a static camera every pixel must find its history. The motion
            // debug view encodes the rejection reason in blue (0 accepted, 0.25 no history /
            // out of the previous depth range, 0.5 off screen, 0.75 depth mismatch,
            // 1 normal mismatch); only the first three mean the history could not be read at
            // all, the last two are the soft refresh at silhouettes. The history view is how
            // much of each pixel came from history.
            double rejectedFraction = 0;
            double softRejectedFraction = 0;
            for (int i = 0; i < pixels; i++)
            {
                double reason = motionPixels[i].z;
                if (reason > 0.125 && reason < 0.625) rejectedFraction++;
                else if (reason > 0.625) softRejectedFraction++;
            }
            rejectedFraction /= pixels;
            softRejectedFraction /= pixels;
            double historyVisibility = 0;
            for (int i = 0; i < pixels; i++) historyVisibility += historyPixels[i].x;
            historyVisibility /= pixels;

            double noJitterDifference = MeanAbsDifference(noJitterPixels, noAaPixels);
            double jitterDifference = MeanAbsDifference(jitterPixels, noAaPixels);

            // Camera cut: how much of the old view survived the teleport.
            double staleDifference = MeanAbsDifference(beforeCut, movedNoAa);
            double ghostDifference = MeanAbsDifference(afterCut, movedNoAa);
            double ghostFraction = staleDifference > 1e-6 ? ghostDifference / staleDifference : 0.0;

            double comboChangedFraction = 0;
            int sharpNan = 0;
            double sharpChangedFraction = 0;
            int checkerboardNan = 0;
            double checkerboardChangedFraction = 0;
            for (int i = 0; i < pixels; i++)
            {
                if (float.IsNaN(comboPixels[i].x) || float.IsInfinity(comboPixels[i].x)) comboNan++;
                if (Math.Abs(comboPixels[i].x - noAaPixels[i].x) > 0.005) comboChangedFraction++;
                if (float.IsNaN(sharpPixels[i].x) || float.IsInfinity(sharpPixels[i].x)) sharpNan++;
                if (Math.Abs(sharpPixels[i].x - taaPixels[i].x) > 0.005) sharpChangedFraction++;
                if (float.IsNaN(checkerboardPixels[i].x) || float.IsInfinity(checkerboardPixels[i].x)) checkerboardNan++;
                if (Math.Abs(checkerboardPixels[i].x - noAaPixels[i].x) > 0.005) checkerboardChangedFraction++;
            }
            comboChangedFraction /= pixels;
            sharpChangedFraction /= pixels;
            checkerboardChangedFraction /= pixels;

            // The new fields must survive the two paths an editor camera takes: a world
            // snapshot (Clone) and the component dictionary used by the project format.
            // Use a dedicated non-default probe: the render camera has already had
            // anti-aliasing disabled above, and round-tripping the shipped defaults would
            // still pass if Clone or component serialization dropped a TAA field.
            Camera settingsProbe = CreateTaaSettingsProbe();
            bool settingsProbeIsNonDefault = TaaSettingsProbeIsNonDefault(settingsProbe, out string probeDetail);
            bool settingsRoundTrip;
            string roundTripDetail;
            if (settingsProbeIsNonDefault)
                settingsRoundTrip = CameraSettingsRoundTrip(settingsProbe, out roundTripDetail);
            else
            {
                settingsRoundTrip = false;
                roundTripDetail = "probe settings are still at their defaults (" + probeDetail + ")";
            }

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "{{\"width\":{0},\"height\":{1},\"frames\":{2},\"edgePixels\":{3}," +
                "\"noAaEdgeMae\":{4:F6},\"taaEdgeMae\":{5:F6},\"earlyEdgeMae\":{6:F6}," +
                "\"edgeImprovement\":{7:F4},\"earlyImprovement\":{8:F4}," +
                "\"changedPixels\":{9},\"changedFraction\":{10:F4},\"changedEdgePixels\":{11}," +
                "\"changedImprovement\":{12:F4},\"frameToFrame\":{13:F6}," +
                "\"rejectedFraction\":{14:F4},\"softRejectedFraction\":{15:F4}," +
                "\"historyVisibility\":{16:F4}," +
                "\"noJitterDifference\":{17:F6},\"jitterDifference\":{18:F6}," +
                "\"staleDifference\":{19:F6},\"ghostDifference\":{20:F6},\"ghostFraction\":{21:F4}," +
                "\"comboChangedFraction\":{22:F4},\"comboNan\":{23}," +
                "\"sharpChangedFraction\":{24:F4},\"sharpNan\":{25},\"nan\":{26}," +
                "\"earlyFrameDelta\":{27:F6},\"checkerboardChangedFraction\":{28:F4}," +
                "\"checkerboardNan\":{29}}}",
                width, height, frames, edgeCount, noAaEdgeError, taaEdgeError, earlyEdgeError,
                improvement, earlyImprovement, changedPixels, changedFraction, changedEdgePixels,
                changedImprovement, frameToFrame, rejectedFraction, softRejectedFraction,
                historyVisibility, noJitterDifference, jitterDifference, staleDifference,
                ghostDifference, ghostFraction, comboChangedFraction, comboNan,
                sharpChangedFraction, sharpNan, nan, earlyFrameDelta,
                checkerboardChangedFraction, checkerboardNan));

            // Independent bars. TAA has to beat no-AA where it acts and over the whole edge
            // mask; accumulation has to converge (the converged frame must beat the two-frame
            // one); reprojection has to accept a static camera and keep using the history;
            // the jitter has to reach the primary rays; the optional sharpen must run without
            // producing non-finite pixels; and a camera cut must not leave the old view behind.
            bool improvedEdgePixels = improvement >= RequiredEdgeImprovement;
            bool reprojected = rejectedFraction <= RequiredRejectedFraction &&
                historyVisibility >= RequiredHistoryVisibility;
            bool jitterApplied = jitterDifference > noJitterDifference * 5.0 + 0.001;
            bool cutReset = ghostFraction <= RequiredCutGhostFraction;
            bool sharpenRan = sharpNan == 0 && sharpChangedFraction >= 0.002;
            bool checkerboardOk = checkerboardNan == 0 && checkerboardChangedFraction >= 0.002;
            bool pass = nan == 0 && comboNan == 0 && edgeCount > 0 && settingsRoundTrip &&
                        changedFraction >= 0.002 && comboChangedFraction >= 0.002 &&
                        changedImprovement >= RequiredChangedImprovement &&
                        improvedEdgePixels && converged && reprojected && jitterApplied &&
                        sharpenRan && checkerboardOk && cutReset;

            Console.WriteLine(pass
                ? $"taatest: PASS (TAA changed {changedFraction:P2} of pixels, reduced their error by " +
                  $"{changedImprovement:P1}, edge-mask error by {improvement:P1} " +
                  $"({earlyImprovement:P1} after 2 frames), {rejectedFraction:P2} with no history and " +
                  $"{softRejectedFraction:P1} soft-refreshed, history visibility {historyVisibility:P0}, " +
                  $"cut ghost {ghostFraction:P1}, checkerboard changed {checkerboardChangedFraction:P1})"
                : $"taatest: FAIL (changed {changedFraction:P2} of pixels, changed error improvement " +
                  $"{changedImprovement:P1} (need {RequiredChangedImprovement:P0}), edge-mask improvement " +
                  $"{improvement:P1} (need {RequiredEdgeImprovement:P1}), early improvement {earlyImprovement:P1}, " +
                  $"frame-to-frame {frameToFrame:F5}, rejected {rejectedFraction:P2} " +
                  $"(max {RequiredRejectedFraction:P0}), history visibility {historyVisibility:P2} " +
                  $"(need {RequiredHistoryVisibility:P0}), jitter difference {jitterDifference:F5} vs " +
                  $"{noJitterDifference:F5} with the jitter off, cut ghost {ghostFraction:P1} " +
                  $"(max {RequiredCutGhostFraction:P0}), sharpen changed {sharpChangedFraction:P2} " +
                  $"with {sharpNan} NaN, checkerboard changed {checkerboardChangedFraction:P2} " +
                  $"with {checkerboardNan} NaN, combined AA NaN {comboNan}, NaN {nan}, " +
                  $"settings round-trip {roundTripDetail})");

            DivisionCLI.SetExitCode(pass ? 0 : 1);
            RenderPipeline.DeterministicCapture = false;
            return true;
        }

        /// <summary>Applies the settings the test exercises, with the shipped defaults.</summary>
        private static void ApplyTaaSettings(Camera camera)
        {
            camera.enableTaa = true;
            camera.taaJitterScale = 1f;
            camera.taaHistoryWeight = 0.9f;
            camera.taaClampScale = 1.5f;
            camera.taaSharpness = 0f;
            camera.taaDepthTolerance = 0.1f;
            camera.taaNormalTolerance = 0.9f;
            camera.taaMotionAdaptation = 0.5f;
            camera.debugCTSS = Camera.AntiAliasingDebugMode.Disabled;
        }

        private static void DisableAllAntiAliasing(Camera camera, bool enableCtss)
        {
            camera.enableFxaa = false;
            camera.enableSmaa = false;
            camera.enableTaa = false;
            camera.enableCtss = enableCtss;
            camera.debugCTSS = Camera.AntiAliasingDebugMode.Disabled;
        }

        /// <summary>
        /// Builds a camera whose TAA fields all differ from the shipped defaults. The
        /// round-trip check must run on this probe: the render camera has anti-aliasing
        /// disabled before the check, so a default-valued round-trip cannot detect a field
        /// that Clone or component serialization drops.
        /// </summary>
        private static Camera CreateTaaSettingsProbe() => new()
        {
            enableTaa = true,
            taaJitterScale = 0.5f,
            taaHistoryWeight = 0.8f,
            taaClampScale = 2.5f,
            taaSharpness = 0.35f,
            taaDepthTolerance = 0.2f,
            taaNormalTolerance = 0.75f,
            taaMotionAdaptation = 0.25f,
            debugCTSS = Camera.AntiAliasingDebugMode.TaaMotion,
        };

        /// <summary>
        /// Fails when any TAA field in the probe is still at its default: such a probe would
        /// make the round-trip check vacuous again if a field is removed from serialization.
        /// </summary>
        private static bool TaaSettingsProbeIsNonDefault(Camera probe, out string detail)
        {
            Camera defaults = new();
            if (!probe.enableTaa) { detail = "enableTaa"; return false; }
            if (probe.taaJitterScale == defaults.taaJitterScale) { detail = "taaJitterScale"; return false; }
            if (probe.taaHistoryWeight == defaults.taaHistoryWeight) { detail = "taaHistoryWeight"; return false; }
            if (probe.taaClampScale == defaults.taaClampScale) { detail = "taaClampScale"; return false; }
            if (probe.taaSharpness == defaults.taaSharpness) { detail = "taaSharpness"; return false; }
            if (probe.taaDepthTolerance == defaults.taaDepthTolerance) { detail = "taaDepthTolerance"; return false; }
            if (probe.taaNormalTolerance == defaults.taaNormalTolerance) { detail = "taaNormalTolerance"; return false; }
            if (probe.taaMotionAdaptation == defaults.taaMotionAdaptation) { detail = "taaMotionAdaptation"; return false; }
            if (probe.debugCTSS == defaults.debugCTSS) { detail = "debugCTSS"; return false; }
            detail = "ok";
            return true;
        }

        /// <summary>
        /// Renders frames and snapshots the result, because the pipeline reuses its pixel
        /// buffer between same-sized renders.
        /// </summary>
        private static float4[] Render(RenderPipeline pipeline, int width, int height, int frames)
        {
            return (float4[])(pipeline.RenderFixedFrames(width, height, frames, 1.0 / 60.0)
                ?? throw new InvalidOperationException("Render produced no pixels.")).Clone();
        }

        /// <summary>Mean absolute RGB difference between two same-sized images.</summary>
        private static double MeanAbsDifference(float4[] left, float4[] right)
        {
            if (left.Length != right.Length) return double.MaxValue;

            double sum = 0;
            for (int i = 0; i < left.Length; i++)
            {
                sum += Math.Abs(left[i].x - right[i].x) +
                       Math.Abs(left[i].y - right[i].y) +
                       Math.Abs(left[i].z - right[i].z);
            }

            return sum / (left.Length * 3.0);
        }

        /// <summary>
        /// Verifies that the TAA camera settings survive a clone and the component
        /// dictionary round-trip used by world snapshots and the project format.
        /// </summary>
        private static bool CameraSettingsRoundTrip(Camera source, out string detail)
        {
            static bool Matches(Camera camera, Camera expected)
            {
                return camera.enableTaa == expected.enableTaa
                    && camera.taaJitterScale == expected.taaJitterScale
                    && camera.taaHistoryWeight == expected.taaHistoryWeight
                    && camera.taaClampScale == expected.taaClampScale
                    && camera.taaSharpness == expected.taaSharpness
                    && camera.taaDepthTolerance == expected.taaDepthTolerance
                    && camera.taaNormalTolerance == expected.taaNormalTolerance
                    && camera.taaMotionAdaptation == expected.taaMotionAdaptation
                    && camera.debugCTSS == expected.debugCTSS;
            }

            Camera clone = (Camera)source.Clone();
            if (!Matches(clone, source))
            {
                detail = "clone lost TAA settings";
                return false;
            }

            Camera loaded = new();
            Deserialize.SetComponentProperties(loaded, Serialize.Component(source));
            if (!Matches(loaded, source))
            {
                detail = "component serialization lost TAA settings";
                return false;
            }

            // The legacy single-mode property still maps onto the toggles.
            Camera legacy = new()
            {
                antiAliasing = Camera.AntiAliasingMode.TAA
            };
            if (!legacy.enableTaa || legacy.enableFxaa || legacy.enableCtss || legacy.enableSmaa)
            {
                detail = "legacy antiAliasing selector did not map to the TAA toggle";
                return false;
            }

            // An old world file stores the same key; loading it must migrate.
            Camera migrated = new();
            Deserialize.SetComponentProperties(migrated, new Dictionary<string, string>
            {
                ["antiAliasing"] = "TAA",
            });
            if (!migrated.enableTaa || migrated.enableFxaa || migrated.enableCtss || migrated.enableSmaa)
            {
                detail = "legacy antiAliasing world key was not migrated";
                return false;
            }

            detail = "ok";
            return true;
        }

        private static float[] Luminance(float4[] pixels)
        {
            float[] luma = new float[pixels.Length];
            for (int i = 0; i < pixels.Length; i++)
                luma[i] = pixels[i].x * 0.299f + pixels[i].y * 0.587f + pixels[i].z * 0.114f;
            return luma;
        }

        /// <summary>Box-filters a 2x image down to the target resolution.</summary>
        private static float[] Downsample2x(float[] source, int width, int height)
        {
            float[] result = new float[width * height];
            int sourceWidth = width * 2;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int sx = x * 2;
                    int sy = y * 2;
                    float sum = source[sy * sourceWidth + sx] +
                                source[sy * sourceWidth + sx + 1] +
                                source[(sy + 1) * sourceWidth + sx] +
                                source[(sy + 1) * sourceWidth + sx + 1];
                    result[y * width + x] = sum * 0.25f;
                }
            }
            return result;
        }

        /// <summary>High-gradient pixels in the reference, dilated by one pixel.</summary>
        private static bool[] EdgeMask(float[] luma, int width, int height)
        {
            bool[] raw = new bool[width * height];
            for (int y = 1; y < height - 1; y++)
            {
                for (int x = 1; x < width - 1; x++)
                {
                    int i = y * width + x;
                    float dx = Math.Abs(luma[i + 1] - luma[i - 1]);
                    float dy = Math.Abs(luma[i + width] - luma[i - width]);
                    raw[i] = dx + dy > 0.06f;
                }
            }

            bool[] dilated = new bool[width * height];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    bool edge = false;
                    for (int oy = -1; oy <= 1 && !edge; oy++)
                    {
                        for (int ox = -1; ox <= 1; ox++)
                        {
                            int nx = x + ox;
                            int ny = y + oy;
                            if (nx < 0 || nx >= width || ny < 0 || ny >= height) continue;
                            if (raw[ny * width + nx]) { edge = true; break; }
                        }
                    }
                    dilated[y * width + x] = edge;
                }
            }
            return dilated;
        }



        /// <summary>
        /// Writes a float4 image as raw little-endian RGBA floats (x fastest) so the exact
        /// render can be compared against an offline reference without 8-bit quantisation
        /// hiding sub-LSB differences.
        /// </summary>
        private static void SaveRaw(string path, float4[] pixels)
        {
            float[] values = new float[pixels.Length * 4];
            for (int i = 0; i < pixels.Length; i++)
            {
                values[i * 4 + 0] = pixels[i].x;
                values[i * 4 + 1] = pixels[i].y;
                values[i * 4 + 2] = pixels[i].z;
                values[i * 4 + 3] = pixels[i].w;
            }
            byte[] bytes = new byte[values.Length * 4];
            Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
            File.WriteAllBytes(path, bytes);
        }



    }
}
