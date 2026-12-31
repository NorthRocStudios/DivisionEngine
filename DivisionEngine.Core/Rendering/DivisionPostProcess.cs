//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.MathUtilities;
using DivisionEngine.Rendering.AntiAliasing;
using DivisionEngine.Rendering.Effects;
using DivisionEngine.Systems;
using System.Reflection;

namespace DivisionEngine.Rendering
{
    /// <summary>
    /// Runs the post-processing stage on DivisionCompute: temporal anti-aliasing, depth of
    /// field, SMAA, FXAA, the built-in effect chain (blur, colour correction, lens
    /// distortion, bloom, chromatic aberration, vignette) and the camera's custom
    /// post-process effects.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The built-in chain order matches what the ComputeSharp pipeline used - DOF, then the
    /// anti-aliasing stages, then the colour effects - with temporal anti-aliasing moved to
    /// the front because it resolves the jittered frame everything else consumes. Custom
    /// effects run after that chain in their per-camera sort order. Shaders are compiled on
    /// first use and the intermediate textures ping-pong.
    /// </para>
    /// <para>
    /// The stage shares the render pipeline's device and textures, so a frame is
    /// processed GPU-to-GPU: the SDF colour texture is bound as the input of the
    /// first pass and the final texture is returned. Nothing is read back or
    /// re-uploaded.
    /// </para>
    /// </remarks>
    internal sealed class DivisionPostProcess : IDisposable
    {
        private const int ColorCurveLutSize = 256;

        private readonly DivisionComputeContext context;
        private readonly Dictionary<Type, DivisionShader> shaders = [];

        // Custom effects are compiled once per script reload. A failed compile is
        // cached too, so a broken user shader does not spam the log or recompile every
        // frame; the next ScriptsLoaded refresh gives it another chance.
        private readonly Dictionary<string, CompiledCustomEffect> customShaders = new(StringComparer.Ordinal);
        private readonly Dictionary<Type, Dictionary<string, FieldInfo>> customEffectFields = [];
        private readonly HashSet<string> customEffectWarnings = new(StringComparer.Ordinal);
        private int customRegistryVersion = -1;

        private RWTexture2D<float4>? texA;
        private RWTexture2D<float4>? texB;
        private RWTexture2D<float4>? blurTemp;
        private RWTexture2D<float4>? bloomBright;
        private RWTexture2D<float4>? bloomTemp;
        private RWTexture2D<float4>? smaaEdges;
        private RWTexture2D<float4>? smaaWeights;
        private RWTexture2D<float4>? taaHistoryA;
        private RWTexture2D<float4>? taaHistoryB;
        private RWTexture2D<float4>? taaPrevDepthNormals;
        private Texture2D<float4>? colorCurveLut;
        private Texture2D<float4>? smaaAreaTexture;
        private Texture2D<float4>? smaaSearchTexture;
        private Curve? cachedToneCurve;
        private Curve? cachedRedCurve;
        private Curve? cachedGreenCurve;
        private Curve? cachedBlueCurve;
        private bool colorCurveLutValid;
        private int width;
        private int height;

        // Temporal anti-aliasing state. The history textures ping-pong, so the resolve never
        // reads the texture it writes, and the previous camera and frame index are what
        // reprojection and history validity are built from. They are allocated only while the
        // camera has TAA enabled: two full-resolution RGBA32F histories plus a depth copy is
        // 48 bytes per pixel (398 MB at 4K) that a camera without TAA never needs.
        private bool taaActive;
        private bool taaHistoryValid;
        private bool taaHasPreviousView;
        private bool taaFlip;
        private CameraFrame taaPreviousView;
        private int taaPreviousFrameIndex = int.MinValue;

        /// <summary>
        /// One compiled custom post-process shader. <see cref="Shader"/> is null when
        /// compilation failed; the registry holds the diagnostic message.
        /// </summary>
        private sealed class CompiledCustomEffect
        {
            public DivisionShader? Shader;
            public int Kernel;
        }

        /// <summary>
        /// Creates the post-processing stage on an existing device.
        /// </summary>
        /// <param name="context">The pipeline's device; this class does not own it.</param>
        public DivisionPostProcess(DivisionComputeContext context)
        {
            this.context = context;
        }

        /// <summary>
        /// True when the camera and its post-processing settings enable at least one
        /// stage that this class owns.
        /// </summary>
        public static bool HasAnyEffect(PostProcessing settings, Camera camera)
        {
            if (settings is null || camera is null) return false;

            return camera.enableFxaa
                || camera.enableSmaa
                || camera.enableTaa
                || settings.enableDepthOfField
                || settings.enableBlur
                || settings.enableBloom
                || settings.enableLensDistortion
                || settings.enableChromaticAberration
                || settings.enableVignette
                || settings.hueShift != 0f
                || settings.saturation != 1f
                || settings.lightness != 1f
                || settings.contrast != 1f
                || HasColorCurveCorrection(settings);
        }

        /// <summary>
        /// True when the camera's AA debug selector currently shows a debug view owned by
        /// another anti-aliasing stage (CTSS, FXAA or SMAA). TAA must not accumulate over
        /// those views; TAA's own TaaMotion/TaaHistory debug views are not suppressed.
        /// This is the single classification used by the pipeline's TAA activation decision
        /// and by <see cref="Process"/>.
        /// </summary>
        public static bool IsTaaSuppressedByAaDebug(Camera camera)
            => camera.debugCTSS is Camera.AntiAliasingDebugMode.CtssSamples
                or Camera.AntiAliasingDebugMode.CtssCoverage
                or Camera.AntiAliasingDebugMode.FxaaThreshold
                or Camera.AntiAliasingDebugMode.FxaaDirection
                or Camera.AntiAliasingDebugMode.SmaaEdges
                or Camera.AntiAliasingDebugMode.SmaaWeights;

        /// <summary>
        /// True when the curve blend is enabled and at least one colour-correction curve
        /// departs from a straight 0..1 ramp.
        /// </summary>
        private static bool HasColorCurveCorrection(PostProcessing settings)
        {
            if (settings.colorCurveStrength <= 0f) return false;

            return !IsIdentityCurve(settings.toneCurve)
                || !IsIdentityCurve(settings.redCurve)
                || !IsIdentityCurve(settings.greenCurve)
                || !IsIdentityCurve(settings.blueCurve);
        }

        /// <summary>
        /// Checks a curve against the identity ramp on a fixed sample grid. Curves are plain
        /// data, so there is no dirty flag to rely on; this is what decides whether the
        /// colour-correction pass runs and whether the LUT needs re-uploading.
        /// </summary>
        private static bool IsIdentityCurve(Curve? curve)
        {
            if (curve is null) return true;

            for (int i = 0; i <= 32; i++)
            {
                float time = i / 32f;
                if (MathF.Abs(curve.Evaluate(time) - time) > 0.0005f)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Runs the enabled stages over <paramref name="source"/> and returns the
        /// texture holding the result.
        /// </summary>
        /// <param name="source">The rendered frame.</param>
        /// <param name="depthNormals">
        /// Depth (r) and world normals (gba), or null when no depth buffer is available.
        /// </param>
        /// <param name="hasDepth">False when depth of field must be skipped.</param>
        /// <param name="frameWidth">Frame width in pixels.</param>
        /// <param name="frameHeight">Frame height in pixels.</param>
        /// <param name="settings">The camera's post-processing settings.</param>
        /// <param name="camera">The camera being rendered.</param>
        /// <param name="resolveTaa">
        /// The pipeline's single TAA activation decision for this frame: true only when the
        /// camera enables TAA, the post stage runs for the normal view (no debug mode or post
        /// failure) and no CTSS/FXAA/SMAA debug view owns the image. When false the TAA
        /// resolve is skipped, its history is released and the caller applied no jitter.
        /// </param>
        /// <param name="customEffects">
        /// Enabled custom post-process components on the camera, already sorted in
        /// chain order. Null or empty when the camera has none.
        /// </param>
        /// <param name="view">
        /// The camera basis the frame was rendered with. Temporal anti-aliasing reprojects
        /// through it; the other stages ignore it.
        /// </param>
        /// <param name="frameJitter">
        /// Subpixel offset the SDF pass applied to this frame's primary rays, in pixels.
        /// </param>
        /// <param name="frameIndex">
        /// The frame counter the jitter sequence is indexed by. A gap means a frame was
        /// rendered without this stage running, so the history no longer describes the image.
        /// </param>
        public RWTexture2D<float4> Process(
            RWTexture2D<float4> source,
            RWTexture2D<float4>? depthNormals,
            bool hasDepth,
            int frameWidth,
            int frameHeight,
            PostProcessing settings,
            Camera camera,
            bool resolveTaa,
            IReadOnlyList<CustomPostProcessComponent>? customEffects = null,
            CameraFrame view = default,
            float2 frameJitter = default,
            int frameIndex = 0)
        {
            if (width != frameWidth || height != frameHeight)
            {
                DisposeTextures();
                width = frameWidth;
                height = frameHeight;
            }

            EnsureTexture(ref texA);
            EnsureTexture(ref texB);

            // The input is the pipeline's own texture; every pass alternates between
            // the two scratch targets so a pass never reads the texture it writes.
            RWTexture2D<float4> current = source;
            RWTexture2D<float4> Target() => ReferenceEquals(current, texA) ? texB! : texA!;

            // Temporal anti-aliasing runs first. It is the stage that turns the jittered
            // frame into a resolved one, so every later stage (depth of field included)
            // has to see its output: accumulating a depth-of-field blurred frame would
            // smear a focus pull across the history. SMAA and FXAA still run after it and
            // only clean up what TAA left behind.
            bool taaDebug = camera.enableTaa &&
                camera.debugCTSS is Camera.AntiAliasingDebugMode.TaaMotion
                    or Camera.AntiAliasingDebugMode.TaaHistory;
            bool taaRequested = resolveTaa && camera.enableTaa;
            if (taaRequested && depthNormals is not null)
            {
                RWTexture2D<float4> target = Target();
                RWTexture2D<float4> spare = ReferenceEquals(target, texA) ? texB! : texA!;
                current = RunTaa(current, target, spare, depthNormals, frameWidth, frameHeight,
                    camera, view, frameJitter, frameIndex);
            }
            else if (taaActive || taaHistoryA is not null || taaHistoryB is not null ||
                taaPrevDepthNormals is not null)
            {
                // TAA did not resolve this frame (disabled, an AA debug view owns the image,
                // the depth buffer went away, or the post stage was skipped), so the history
                // no longer describes this image and the full-resolution history targets are
                // released rather than retained while TAA is off.
                ReleaseTaaResources();
            }

            if (settings.enableDepthOfField && hasDepth && depthNormals != null)
            {
                RWTexture2D<float4> target = Target();
                DivisionShader shader = GetShader(typeof(FastDepthOfFieldShader));
                shader.SetFloat("width", frameWidth);
                shader.SetFloat("height", frameHeight);
                shader.SetFloat("nearPlane", camera.nearClip);
                shader.SetFloat("farPlane", camera.farClip);
                shader.SetFloat("focusDistance", settings.focusDistance);
                shader.SetFloat("focalLength", settings.focalLength);
                shader.SetRWTexture2D("inputTexture", current);
                shader.SetRWTexture2D("outputTexture", target);
                shader.SetRWTexture2D("depthNormals", depthNormals);
                shader.Dispatch2D(shader.FindKernel("Execute"), frameWidth, frameHeight);
                current = target;
            }

            // With independent toggles several anti-aliasing stages can run in one
            // frame. A debug view belongs to exactly one stage, so it suppresses the
            // other post-process AA stage and leaves that stage's own output visible.
            bool ctssDebug = camera.enableCtss &&
                camera.debugCTSS is Camera.AntiAliasingDebugMode.CtssSamples
                    or Camera.AntiAliasingDebugMode.CtssCoverage;
            bool fxaaDebug = camera.enableFxaa &&
                camera.debugCTSS is Camera.AntiAliasingDebugMode.FxaaThreshold
                    or Camera.AntiAliasingDebugMode.FxaaDirection;
            bool smaaDebug = camera.enableSmaa &&
                camera.debugCTSS is Camera.AntiAliasingDebugMode.SmaaEdges
                    or Camera.AntiAliasingDebugMode.SmaaWeights;

            // SMAA runs before FXAA when both are enabled: FXAA then only sees the
            // aliasing SMAA left behind instead of blurring SMAA's coverage.
            if (camera.enableSmaa && !ctssDebug && !fxaaDebug && !taaDebug)
            {
                EnsureTexture(ref smaaEdges);
                EnsureTexture(ref smaaWeights);
                EnsureSmaaTables();

                // Pass 1: mark the top/left boundary edges.
                DivisionShader edgeShader = GetShader(typeof(SMAAEdgeDetectShader));
                edgeShader.SetInt("width", frameWidth);
                edgeShader.SetInt("height", frameHeight);
                edgeShader.SetFloat("edgeThreshold", camera.smaaThreshold);
                bool predication = camera.smaaDepthPredication && depthNormals != null;
                edgeShader.SetInt("depthPredication", predication ? 1 : 0);
                edgeShader.SetFloat("predicationThreshold", camera.smaaPredicationThreshold);
                edgeShader.SetFloat("predicationScale", camera.smaaPredicationScale);
                edgeShader.SetFloat("predicationStrength", camera.smaaPredicationStrength);
                edgeShader.SetInt("localContrast", camera.smaaLocalContrast ? 1 : 0);
                edgeShader.SetTexture2D("colorTexture", current);
                // The shader only reads depth when predication is on; bind the colour
                // buffer as a harmless placeholder so the slot is never left unbound.
                edgeShader.SetTexture2D("depthTexture", predication ? depthNormals! : current);
                edgeShader.SetRWTexture2D("edgeTexture", smaaEdges!);
                edgeShader.Dispatch2D(edgeShader.FindKernel("Execute"), frameWidth, frameHeight);

                // Pass 2: classify each pattern and fetch its coverage areas.
                DivisionShader weightShader = GetShader(typeof(SMAAWeightShader));
                weightShader.SetInt("width", frameWidth);
                weightShader.SetInt("height", frameHeight);
                weightShader.SetInt("maxSearchSteps", camera.smaaMaxSearchSteps);
                weightShader.SetInt("maxSearchStepsDiag", camera.smaaMaxSearchStepsDiag);
                weightShader.SetInt("cornerRounding", camera.smaaCornerRounding);
                weightShader.SetInt("diagonalDetection", camera.smaaDiagonalDetection ? 1 : 0);
                weightShader.SetTexture2D("edgeTexture", smaaEdges!);
                weightShader.SetTexture2D("areaTexture", smaaAreaTexture!);
                weightShader.SetTexture2D("searchTexture", smaaSearchTexture!);
                weightShader.SetRWTexture2D("blendTexture", smaaWeights!);
                weightShader.Dispatch2D(weightShader.FindKernel("Execute"), frameWidth, frameHeight);

                // Pass 3: blend the coverage-weighted neighbour (or draw a debug view).
                RWTexture2D<float4> target = Target();
                DivisionShader blendShader = GetShader(typeof(SMAABlendShader));
                blendShader.SetInt("width", frameWidth);
                blendShader.SetInt("height", frameHeight);
                blendShader.SetInt("debug", camera.debugCTSS switch
                {
                    Camera.AntiAliasingDebugMode.SmaaEdges => 1,
                    Camera.AntiAliasingDebugMode.SmaaWeights => 2,
                    _ => 0,
                });
                blendShader.SetTexture2D("colorTexture", current);
                blendShader.SetTexture2D("edgeTexture", smaaEdges!);
                blendShader.SetTexture2D("blendTexture", smaaWeights!);
                blendShader.SetRWTexture2D("outputTexture", target);
                blendShader.Dispatch2D(blendShader.FindKernel("Execute"), frameWidth, frameHeight);
                current = target;
            }

            if (camera.enableFxaa && !ctssDebug && !smaaDebug && !taaDebug)
            {
                RWTexture2D<float4> target = Target();
                DivisionShader shader = GetShader(typeof(FXAAShader));
                shader.SetInt("width", frameWidth);
                shader.SetInt("height", frameHeight);
                shader.SetFloat("edgeThreshold", camera.fxaaThreshold);
                shader.SetFloat("strength", camera.fxaaStrength);
                shader.SetInt("area", camera.fxaaKernelSize);
                shader.SetInt("debug", camera.debugCTSS switch
                {
                    Camera.AntiAliasingDebugMode.FxaaThreshold => 1,
                    Camera.AntiAliasingDebugMode.FxaaDirection => 2,
                    _ => 0,
                });
                shader.SetRWTexture2D("inputTexture", current);
                shader.SetRWTexture2D("outputTexture", target);
                shader.Dispatch2D(shader.FindKernel("Execute"), frameWidth, frameHeight);
                current = target;
            }

            if (settings.enableBlur)
            {
                EnsureTexture(ref blurTemp);
                RWTexture2D<float4> target = Target();
                DivisionShader shader = GetShader(typeof(TwoPassBlurShader));
                shader.SetFloat("width", frameWidth);
                shader.SetFloat("height", frameHeight);
                shader.SetFloat("blurRadius", settings.blurRadius);
                int kernel = shader.FindKernel("Execute");

                shader.SetInt("passIndex", 0);
                shader.SetRWTexture2D("inputTexture", current);
                shader.SetRWTexture2D("outputTexture", blurTemp!);
                shader.Dispatch2D(kernel, frameWidth, frameHeight);

                shader.SetInt("passIndex", 1);
                shader.SetRWTexture2D("inputTexture", blurTemp!);
                shader.SetRWTexture2D("outputTexture", target);
                shader.Dispatch2D(kernel, frameWidth, frameHeight);

                current = target;
            }

            if (settings.hueShift != 0f || settings.saturation != 1f ||
                settings.lightness != 1f || settings.contrast != 1f ||
                HasColorCurveCorrection(settings))
            {
                EnsureColorCurveLut(settings);

                RWTexture2D<float4> target = Target();
                DivisionShader shader = GetShader(typeof(HSLShader));
                shader.SetFloat("width", frameWidth);
                shader.SetFloat("height", frameHeight);
                shader.SetFloat("hueShift", settings.hueShift);
                shader.SetFloat("saturation", settings.saturation);
                shader.SetFloat("lightness", settings.lightness);
                shader.SetFloat("contrast", settings.contrast);
                shader.SetFloat("colorCurveStrength",
                    HasColorCurveCorrection(settings) ? settings.colorCurveStrength : 0f);
                shader.SetTexture2D("colorCurveLut", colorCurveLut!);
                shader.SetRWTexture2D("inputTexture", current);
                shader.SetRWTexture2D("outputTexture", target);
                shader.Dispatch2D(shader.FindKernel("Execute"), frameWidth, frameHeight);
                current = target;
            }

            if (settings.enableLensDistortion)
            {
                RWTexture2D<float4> target = Target();
                DivisionShader shader = GetShader(typeof(LensDistortionShader));
                shader.SetFloat("width", frameWidth);
                shader.SetFloat("height", frameHeight);
                shader.SetInt("mode", (int)settings.lensDistortionMode);
                shader.SetFloat("intensity", settings.lensDistortionIntensity);
                shader.SetFloat("scale", settings.lensDistortionScale);
                shader.SetFloat("fieldOfView", settings.lensDistortionFieldOfView);
                shader.SetVector("center", settings.lensDistortionCenter);
                shader.SetInt("edgeMode", (int)settings.lensDistortionEdgeMode);
                shader.SetRWTexture2D("inputTexture", current);
                shader.SetRWTexture2D("outputTexture", target);
                shader.Dispatch2D(shader.FindKernel("Execute"), frameWidth, frameHeight);
                current = target;
            }

            if (settings.enableBloom)
            {
                EnsureTexture(ref bloomBright);
                EnsureTexture(ref bloomTemp);
                RWTexture2D<float4> target = Target();
                DivisionShader shader = GetShader(typeof(BloomShader));
                shader.SetFloat("width", frameWidth);
                shader.SetFloat("height", frameHeight);
                shader.SetFloat("threshold", settings.bloomThreshold);
                shader.SetFloat("knee", settings.bloomKnee);
                shader.SetFloat("intensity", settings.bloomIntensity);
                shader.SetFloat("blurRadius", settings.bloomRadius);
                shader.SetRWTexture2D("inputTexture", current);
                shader.SetRWTexture2D("outputTexture", target);
                shader.SetRWTexture2D("brightTexture", bloomBright!);
                shader.SetRWTexture2D("blurTempTexture", bloomTemp!);
                int brightKernel = shader.FindKernel("ExecuteBright");
                int horizontalKernel = shader.FindKernel("ExecuteBlurHorizontal");
                int verticalKernel = shader.FindKernel("ExecuteBlurVertical");
                shader.Dispatch2D(brightKernel, frameWidth, frameHeight);
                int blurPasses = math.max(1, settings.bloomPasses);
                for (int blurPass = 0; blurPass < blurPasses; blurPass++)
                {
                    shader.Dispatch2D(horizontalKernel, frameWidth, frameHeight);
                    shader.Dispatch2D(verticalKernel, frameWidth, frameHeight);
                }
                shader.Dispatch2D(shader.FindKernel("ExecuteCombine"), frameWidth, frameHeight);
                current = target;
            }

            if (settings.enableChromaticAberration)
            {
                RWTexture2D<float4> target = Target();
                DivisionShader shader = GetShader(typeof(ChromaticAberrationShader));
                shader.SetFloat("width", frameWidth);
                shader.SetFloat("height", frameHeight);
                shader.SetInt("mode", (int)settings.chromaticAberrationMode);
                shader.SetInt("colorMode", (int)settings.chromaticAberrationColorMode);
                shader.SetFloat("intensity", settings.chromaticIntensity);
                shader.SetFloat("falloff", settings.chromaticFalloff);
                shader.SetVector("center", settings.chromaticCenter);
                shader.SetRWTexture2D("inputTexture", current);
                shader.SetRWTexture2D("outputTexture", target);
                shader.Dispatch2D(shader.FindKernel("Execute"), frameWidth, frameHeight);
                current = target;
            }

            if (settings.enableVignette)
            {
                RWTexture2D<float4> target = Target();
                DivisionShader shader = GetShader(typeof(VignetteShader));
                shader.SetFloat("width", frameWidth);
                shader.SetFloat("height", frameHeight);
                shader.SetFloat("vignetteIntensity", settings.vignetteIntensity);
                shader.SetFloat("vignetteSmoothness", settings.vignetteSmoothness);
                shader.SetFloat("vignetteRoundness", settings.vignetteRoundness);
                shader.SetFloat("vignetteRadius", settings.vignetteRadius);
                shader.SetVector("vignetteColor", settings.vignetteColor);
                shader.SetRWTexture2D("inputTexture", current);
                shader.SetRWTexture2D("outputTexture", target);
                shader.Dispatch2D(shader.FindKernel("Execute"), frameWidth, frameHeight);
                current = target;
            }

            // Custom effects deliberately run after every built-in stage: the user's
            // shader sees the finished image, matching the usual custom post-process
            // expectation and keeping built-in output unchanged.
            if (customEffects is { Count: > 0 })
                current = ProcessCustomEffects(current, depthNormals, frameWidth, frameHeight, customEffects);

            return current;
        }

        /// <summary>
        /// Drops the temporal anti-aliasing history. Call after a camera teleport, a render
        /// size change or a render-path switch so pixels from an unrelated frame are never
        /// accumulated into the current one.
        /// </summary>
        public void ResetTaaHistory()
        {
            taaHistoryValid = false;
            taaHasPreviousView = false;
            taaPreviousFrameIndex = int.MinValue;
            taaActive = false;
        }

        /// <summary>
        /// Drops the temporal anti-aliasing history and frees the full-resolution history
        /// targets (two RGBA32F histories plus the previous-depth copy). The pipeline calls
        /// this whenever TAA will not resolve the frame, so a disabled, debug-view or
        /// post-failed frame does not keep those targets resident.
        /// </summary>
        public void ReleaseTaaResources()
        {
            taaHistoryA?.Dispose();
            taaHistoryA = null;
            taaHistoryB?.Dispose();
            taaHistoryB = null;
            taaPrevDepthNormals?.Dispose();
            taaPrevDepthNormals = null;
            ResetTaaHistory();
        }

        /// <summary>
        /// Resolves the frame against the accumulated history: reprojection, surface
        /// validation, neighbourhood clipping, the history blend and the optional sharpen
        /// that recovers the detail the blend softens.
        /// </summary>
        /// <param name="current">This frame's colour, as the SDF pass and its resolve left it.</param>
        /// <param name="target">Scratch target for the resolve; must not be <paramref name="current"/>.</param>
        /// <param name="spare">The other scratch target, used only when sharpening.</param>
        /// <param name="depthNormals">Depth (r) and world normals (gba) of this frame.</param>
        /// <param name="frameWidth">Frame width in pixels.</param>
        /// <param name="frameHeight">Frame height in pixels.</param>
        /// <param name="camera">The camera whose TAA settings drive the pass.</param>
        /// <param name="view">The camera basis this frame was rendered with.</param>
        /// <param name="frameJitter">Subpixel offset applied to this frame's primary rays.</param>
        /// <param name="frameIndex">Frame counter, used to detect a dropped frame.</param>
        /// <returns>The texture holding the resolved frame.</returns>
        private RWTexture2D<float4> RunTaa(
            RWTexture2D<float4> current,
            RWTexture2D<float4> target,
            RWTexture2D<float4> spare,
            RWTexture2D<float4> depthNormals,
            int frameWidth,
            int frameHeight,
            Camera camera,
            CameraFrame view,
            float2 frameJitter,
            int frameIndex)
        {
            EnsureTexture(ref taaHistoryA);
            EnsureTexture(ref taaHistoryB);
            EnsureTexture(ref taaPrevDepthNormals);

            // The history is only reusable when it was accumulated with the same camera and
            // the same resolution, and when the frame before this one actually went through
            // this stage. A debug view, a shader compile stall or the editor's embedded loop
            // skipping a frame all show up as a gap in the frame counter.
            bool cameraJump = taaHasPreviousView &&
                (math.length(view.position - taaPreviousView.position) > 1f ||
                 math.dot(view.forward, taaPreviousView.forward) < 0.98f ||
                 math.abs(view.screenDist - taaPreviousView.screenDist) > 0.01f ||
                 math.abs(view.aspect - taaPreviousView.aspect) > 1e-4f);
            bool sequential = frameIndex == taaPreviousFrameIndex + 1;
            bool historyValid = taaHistoryValid && taaHasPreviousView && !cameraJump && sequential;

            RWTexture2D<float4> historyRead = taaFlip ? taaHistoryB! : taaHistoryA!;
            RWTexture2D<float4> historyWrite = taaFlip ? taaHistoryA! : taaHistoryB!;
            CameraFrame previous = historyValid ? taaPreviousView : view;

            DivisionShader resolve = GetShader(typeof(TaaResolveShader));
            resolve.SetFloat("width", frameWidth);
            resolve.SetFloat("height", frameHeight);
            resolve.SetFloat("aspect", view.aspect);
            resolve.SetFloat("camScreenDist", view.screenDist);
            resolve.SetFloat("nearPlane", view.nearPlane);
            resolve.SetFloat("farPlane", view.farPlane);
            resolve.SetVector("cameraPosition", view.position);
            resolve.SetVector("cameraForward", view.forward);
            resolve.SetVector("cameraRight", view.right);
            resolve.SetVector("cameraUp", view.up);
            resolve.SetFloat("prevAspect", previous.aspect);
            resolve.SetFloat("prevCamScreenDist", previous.screenDist);
            resolve.SetFloat("prevNearPlane", previous.nearPlane);
            resolve.SetFloat("prevFarPlane", previous.farPlane);
            resolve.SetVector("prevCameraPosition", previous.position);
            resolve.SetVector("prevCameraForward", previous.forward);
            resolve.SetVector("prevCameraRight", previous.right);
            resolve.SetVector("prevCameraUp", previous.up);
            resolve.SetVector("jitter", frameJitter);
            resolve.SetInt("historyValid", historyValid ? 1 : 0);
            resolve.SetInt("checkerboard", RenderPipeline.CheckerboardRenderingEnabled ? 1 : 0);
            resolve.SetInt("framePass", frameIndex & 1);
            resolve.SetFloat("historyWeight", math.clamp(camera.taaHistoryWeight, 0.5f, 0.99f));
            resolve.SetFloat("clampScale", camera.taaClampScale);
            resolve.SetFloat("depthTolerance", math.clamp(camera.taaDepthTolerance, 0.001f, 0.5f));
            resolve.SetFloat("normalTolerance", math.clamp(camera.taaNormalTolerance, 0f, 1f));
            resolve.SetFloat("motionAdaptation", math.clamp(camera.taaMotionAdaptation, 0f, 1f));
            resolve.SetInt("debug", camera.debugCTSS switch
            {
                Camera.AntiAliasingDebugMode.TaaMotion => 1,
                Camera.AntiAliasingDebugMode.TaaHistory => 2,
                _ => 0,
            });
            resolve.SetTexture2D("colorTexture", current);
            resolve.SetTexture2D("historyTexture", historyRead);
            resolve.SetTexture2D("depthNormals", depthNormals);
            // The shader only reads the previous depth when the history is valid; binding
            // this frame's buffer otherwise keeps the slot from being left unbound.
            resolve.SetTexture2D("prevDepthNormals", historyValid ? taaPrevDepthNormals! : depthNormals);
            resolve.SetRWTexture2D("outputTexture", target);
            resolve.SetRWTexture2D("historyOutput", historyWrite);
            resolve.Dispatch2D(resolve.FindKernel("Execute"), frameWidth, frameHeight);

            // The resolve read the old previous-depth; now record this frame's for the next.
            depthNormals.CopyTo(taaPrevDepthNormals!);
            taaPreviousView = view;
            taaPreviousFrameIndex = frameIndex;
            taaHasPreviousView = true;
            taaHistoryValid = true;
            taaActive = true;
            taaFlip = !taaFlip;

            // The debug views are intermediate buffers; sharpening them would smear the codes
            // they encode and tell the reader less than the raw buffer does.
            bool debugView = camera.debugCTSS is Camera.AntiAliasingDebugMode.TaaMotion
                or Camera.AntiAliasingDebugMode.TaaHistory;
            if (camera.taaSharpness <= 0f || debugView) return target;

            DivisionShader sharpen = GetShader(typeof(TaaSharpenShader));
            sharpen.SetInt("width", frameWidth);
            sharpen.SetInt("height", frameHeight);
            sharpen.SetFloat("sharpness", math.clamp(camera.taaSharpness, 0f, 1f));
            sharpen.SetTexture2D("inputTexture", target);
            sharpen.SetRWTexture2D("outputTexture", spare);
            sharpen.Dispatch2D(sharpen.FindKernel("Execute"), frameWidth, frameHeight);
            return spare;
        }

        #region customEffects

        /// <summary>
        /// Runs the sorted custom effect chain. Each effect reads the previous result
        /// and writes into the other scratch target, so a pass never aliases its input.
        /// </summary>
        private RWTexture2D<float4> ProcessCustomEffects(
            RWTexture2D<float4> current,
            RWTexture2D<float4>? depthNormals,
            int frameWidth,
            int frameHeight,
            IReadOnlyList<CustomPostProcessComponent> customEffects)
        {
            EnsureTexture(ref texA);
            EnsureTexture(ref texB);

            foreach (CustomPostProcessComponent effect in customEffects)
            {
                if (!effect.enabled) continue;

                CustomPostProcessEffectInfo? info =
                    CustomPostProcessRegistry.GetEffectInfo(effect.GetType());
                if (info is null)
                {
                    WarnCustomEffectOnce(
                        $"missing:{effect.GetType().FullName}",
                        $"Custom post-process component '{effect.GetType().FullName}' has no registered " +
                        "shader. Recompile project scripts to refresh the effect registry.");
                    continue;
                }

                CompiledCustomEffect compiled = GetCustomEffect(info);
                if (compiled.Shader is null) continue;

                RWTexture2D<float4> target = ReferenceEquals(current, texA) ? texB! : texA!;

                try
                {
                    BindCustomEffect(compiled, info, effect, current, target, depthNormals,
                        frameWidth, frameHeight);
                    compiled.Shader.Dispatch2D(compiled.Kernel, frameWidth, frameHeight);
                    current = target;
                    CustomPostProcessRegistry.ClearShaderError(info.ShaderTypeName);
                }
                catch (Exception ex)
                {
                    // A broken effect must not take the whole post stage down: drop the
                    // shader and leave the frame at the previous effect's output.
                    string message = $"{ex.GetType().Name}: {ex.Message}";
                    CustomPostProcessRegistry.ReportShaderError(info.ShaderTypeName, message);
                    Debug.Error(
                        $"Custom post-process '{info.DisplayName}' failed; it is disabled until scripts reload",
                        ex);

                    compiled.Shader?.Dispose();
                    compiled.Shader = null;
                }
            }

            return current;
        }

        /// <summary>
        /// Resolves, compiles and validates one custom shader. The result is cached for
        /// the current script revision; <see cref="CompiledCustomEffect.Error"/> carries
        /// a diagnostic when compilation fails.
        /// </summary>
        private CompiledCustomEffect GetCustomEffect(CustomPostProcessEffectInfo info)
        {
            SyncCustomShaders();

            if (customShaders.TryGetValue(info.ShaderTypeName, out CompiledCustomEffect? cached))
                return cached;

            var compiled = new CompiledCustomEffect();
            customShaders[info.ShaderTypeName] = compiled;

            DivisionShader? shader = null;
            try
            {
                shader = context.CompileShader(info.ShaderType);
                ValidateCustomShader(shader, info);

                int kernel = shader.FindKernel("Execute");
                if (kernel < 0)
                    throw new InvalidOperationException(
                        $"Shader '{info.ShaderType.Name}' has no [Kernel] method named 'Execute'.");

                compiled.Shader = shader;
                compiled.Kernel = kernel;
                shader = null;

                CustomPostProcessRegistry.ClearShaderError(info.ShaderTypeName);
                Debug.Info(
                    $"Custom post-process: compiled '{info.DisplayName}' shader " +
                    $"({info.ShaderTypeName}) for the current script revision");
            }
            catch (Exception ex)
            {
                string message = $"{ex.GetType().Name}: {ex.Message}";
                CustomPostProcessRegistry.ReportShaderError(info.ShaderTypeName, message);
                Debug.Error(
                    $"Custom post-process: shader compilation failed for '{info.DisplayName}' " +
                    $"({info.ShaderTypeName})", ex);
            }
            finally
            {
                shader?.Dispose();
            }

            return compiled;
        }

        /// <summary>
        /// Enforces the small, documented custom post-process shader contract so a
        /// mistake is reported as a clear error instead of a D3D12 device-removed event.
        /// </summary>
        private static void ValidateCustomShader(DivisionShader shader, CustomPostProcessEffectInfo info)
        {
            bool hasInput = false;
            bool hasOutput = false;
            string? outputKind = null;

            foreach ((string name, uint _, string kind) in shader.ResourceLayout)
            {
                if (name == DivisionShader.UniformBufferName) continue;

                switch (name)
                {
                    case "inputTexture":
                        hasInput = true;
                        continue;
                    case "outputTexture":
                        hasOutput = true;
                        outputKind = kind;
                        continue;
                    case "depthNormals":
                        continue;
                    default:
                        throw new InvalidOperationException(
                            $"Shader '{info.ShaderType.Name}' declares unsupported resource '{name}'. " +
                            "Custom post-process shaders may only declare inputTexture, outputTexture " +
                            "and the optional depthNormals texture.");
                }
            }

            if (!hasInput)
                throw new InvalidOperationException(
                    $"Shader '{info.ShaderType.Name}' is missing the required " +
                    "'[ShaderResource] RWTexture2D<float4> inputTexture' field.");

            if (!hasOutput)
                throw new InvalidOperationException(
                    $"Shader '{info.ShaderType.Name}' is missing the required " +
                    "'[ShaderResource] RWTexture2D<float4> outputTexture' field.");

            if (!string.Equals(outputKind, "UAV", StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"Shader '{info.ShaderType.Name}' must declare outputTexture as a writable " +
                    "RWTexture2D<float4>, not a read-only Texture2D<float4>.");
        }

        /// <summary>
        /// Binds the two chain textures, the optional depth/normal buffer, the built-in
        /// uniforms and every shader uniform that has a same-named component field.
        /// </summary>
        private void BindCustomEffect(
            CompiledCustomEffect compiled,
            CustomPostProcessEffectInfo info,
            CustomPostProcessComponent effect,
            RWTexture2D<float4> input,
            RWTexture2D<float4> output,
            RWTexture2D<float4>? depthNormals,
            int frameWidth,
            int frameHeight)
        {
            DivisionShader shader = compiled.Shader!;

            foreach (string uniform in shader.UniformNames)
            {
                switch (uniform)
                {
                    case "width":
                        shader.SetFloat("width", frameWidth);
                        continue;
                    case "height":
                        shader.SetFloat("height", frameHeight);
                        continue;
                    case "aspect":
                        shader.SetFloat("aspect", frameWidth / (float)frameHeight);
                        continue;
                    case "time":
                        // Visual clock: custom post-process animations keep running while the
                        // simulation clock is stopped or paused (editor editing view, pause).
                        shader.SetFloat("time", (float)RenderPipeline.Time);
                        continue;
                    case "deltaTime":
                        shader.SetFloat("deltaTime", (float)RenderPipeline.DeltaTime);
                        continue;
                    case "frameCount":
                        shader.SetInt("frameCount", TimeSystem.FrameCount);
                        continue;
                }

                FieldInfo? field = GetComponentField(effect.GetType(), uniform);
                if (field is null)
                {
                    WarnCustomEffectOnce(
                        $"{info.ComponentTypeName}:{uniform}",
                        $"Custom post-process '{info.DisplayName}' has a shader uniform '{uniform}' " +
                        "with no same-named component field; it is not updated by this effect.");
                    continue;
                }

                SetUniformFromField(shader, info, field, effect);
            }

            BindCustomTexture(shader, "inputTexture", input);
            BindCustomTexture(shader, "outputTexture", output);
            if (depthNormals is not null)
                BindCustomTexture(shader, "depthNormals", depthNormals);
        }

        private void SetUniformFromField(
            DivisionShader shader,
            CustomPostProcessEffectInfo info,
            FieldInfo field,
            CustomPostProcessComponent effect)
        {
            object? value = field.GetValue(effect);
            if (value is null) return;

            try
            {
                switch (value)
                {
                    case float floatValue:
                        shader.SetFloat(field.Name, floatValue);
                        break;
                    case int intValue:
                        shader.SetInt(field.Name, intValue);
                        break;
                    case uint uintValue:
                        shader.SetUInt(field.Name, uintValue);
                        break;
                    case bool boolValue:
                        shader.SetBool(field.Name, boolValue);
                        break;
                    case float2 float2Value:
                        shader.SetVector(field.Name, float2Value);
                        break;
                    case float3 float3Value:
                        shader.SetVector(field.Name, float3Value);
                        break;
                    case float4 float4Value:
                        shader.SetVector(field.Name, float4Value);
                        break;
                    case int2 int2Value:
                        shader.SetVector(field.Name, int2Value);
                        break;
                    case int3 int3Value:
                        shader.SetVector(field.Name, int3Value);
                        break;
                    case int4 int4Value:
                        shader.SetVector(field.Name, int4Value);
                        break;
                    case uint2 uint2Value:
                        shader.SetVector(field.Name, uint2Value);
                        break;
                    case uint3 uint3Value:
                        shader.SetVector(field.Name, uint3Value);
                        break;
                    case uint4 uint4Value:
                        shader.SetVector(field.Name, uint4Value);
                        break;
                    case Enum enumValue:
                        Type underlying = Enum.GetUnderlyingType(enumValue.GetType());
                        if (underlying == typeof(uint))
                            shader.SetUInt(field.Name, Convert.ToUInt32(enumValue));
                        else
                            shader.SetInt(field.Name, Convert.ToInt32(enumValue));
                        break;
                    default:
                        throw new NotSupportedException(
                            $"field type '{field.FieldType.Name}' is not a supported shader uniform type");
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
            {
                throw new InvalidOperationException(
                    $"Component field '{info.ComponentType.Name}.{field.Name}' " +
                    $"({field.FieldType.Name}) cannot drive shader uniform '{field.Name}': {ex.Message}", ex);
            }
        }

        private Dictionary<string, FieldInfo> GetComponentFieldMap(Type componentType)
        {
            if (customEffectFields.TryGetValue(componentType, out Dictionary<string, FieldInfo>? cached))
                return cached;

            Dictionary<string, FieldInfo> map = new(StringComparer.Ordinal);
            foreach (FieldInfo field in componentType.GetFields(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (field.IsStatic || field.IsLiteral || field.IsInitOnly) continue;
                if (field.Name == nameof(CustomPostProcessComponent.enabled) ||
                    field.Name == nameof(CustomPostProcessComponent.sortOrder))
                    continue;

                map.TryAdd(field.Name, field);
            }

            customEffectFields[componentType] = map;
            return map;
        }

        private FieldInfo? GetComponentField(Type componentType, string uniformName)
            => GetComponentFieldMap(componentType).GetValueOrDefault(uniformName);

        private static void BindCustomTexture(DivisionShader shader, string fieldName, RWTexture2D<float4> texture)
        {
            foreach ((string name, uint _, string kind) in shader.ResourceLayout)
            {
                if (name != fieldName) continue;

                if (string.Equals(kind, "UAV", StringComparison.Ordinal))
                    shader.SetRWTexture2D(fieldName, texture);
                else
                    shader.SetTexture2D(fieldName, texture);
                return;
            }
        }

        /// <summary>
        /// Disposes every compiled custom shader when the script revision changes, so
        /// edited HLSL is translated and compiled again.
        /// </summary>
        private void SyncCustomShaders()
        {
            CustomPostProcessRegistry.EnsureInitialized();
            int version = CustomPostProcessRegistry.Version;
            if (version == customRegistryVersion) return;

            DisposeCustomShaders();
            customRegistryVersion = version;
        }

        private void WarnCustomEffectOnce(string key, string message)
        {
            if (customEffectWarnings.Add(key))
                Debug.Warning(message);
        }

        private void DisposeCustomShaders()
        {
            foreach (CompiledCustomEffect compiled in customShaders.Values)
            {
                compiled.Shader?.Dispose();
                compiled.Shader = null;
            }

            customShaders.Clear();
            customEffectFields.Clear();
            customEffectWarnings.Clear();
        }

        #endregion customEffects

        private DivisionShader GetShader(Type shaderType)
        {
            if (shaders.TryGetValue(shaderType, out DivisionShader? shader))
                return shader;

            shader = context.CompileShader(shaderType);
            shaders[shaderType] = shader;
            return shader;
        }

        /// <summary>
        /// Drops every compiled shader owned by the stage (built-in and custom post shaders)
        /// while keeping render targets and TAA history. Called on the render thread before
        /// the next post-process invocation after the pipeline's ReloadShaders, so the stage
        /// recompiles the new bytecode on first use.
        /// </summary>
        public void ClearShaderCache()
        {
            foreach (DivisionShader shader in shaders.Values)
                shader.Dispose();
            shaders.Clear();

            DisposeCustomShaders();
            customRegistryVersion = -1;
        }

        /// <summary>
        /// Bakes the four colour-correction curves into a 256x1 RGBA LUT, where each texel
        /// holds the final red/green/blue value for one input level. The master curve is
        /// composed into each channel on the CPU so the shader only needs one lookup per
        /// channel. The upload is skipped while the curve snapshots are unchanged.
        /// </summary>
        private void EnsureColorCurveLut(PostProcessing settings)
        {
            colorCurveLut ??= context.CreateTexture2D<float4>(ColorCurveLutSize, 1);

            if (colorCurveLutValid &&
                CurvesEqual(cachedToneCurve, settings.toneCurve) &&
                CurvesEqual(cachedRedCurve, settings.redCurve) &&
                CurvesEqual(cachedGreenCurve, settings.greenCurve) &&
                CurvesEqual(cachedBlueCurve, settings.blueCurve))
            {
                return;
            }

            float4[] lut = new float4[ColorCurveLutSize];
            for (int i = 0; i < ColorCurveLutSize; i++)
            {
                float input = i / (float)(ColorCurveLutSize - 1);
                float tone = settings.toneCurve?.Evaluate(input) ?? input;
                float red = settings.redCurve?.Evaluate(tone) ?? tone;
                float green = settings.greenCurve?.Evaluate(tone) ?? tone;
                float blue = settings.blueCurve?.Evaluate(tone) ?? tone;
                lut[i] = new float4(red, green, blue, 1f);
            }

            colorCurveLut.SetData(lut);
            cachedToneCurve = settings.toneCurve?.Clone();
            cachedRedCurve = settings.redCurve?.Clone();
            cachedGreenCurve = settings.greenCurve?.Clone();
            cachedBlueCurve = settings.blueCurve?.Clone();
            colorCurveLutValid = true;
        }

        private static bool CurvesEqual(Curve? left, Curve? right)
            => ReferenceEquals(left, right) || (left is not null && left.Equals(right));

        /// <summary>
        /// Uploads the SMAA area and search tables on first use. The tables are generated
        /// once per process and do not depend on the frame size, so they survive resizes.
        /// </summary>
        private void EnsureSmaaTables()
        {
            if (smaaAreaTexture is not null && smaaSearchTexture is not null) return;

            System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
            SMAALut.Data tables = SMAALut.Instance;
            stopwatch.Stop();
            Debug.Info(
                $"SMAA: generated the area/search lookup tables in {stopwatch.ElapsedMilliseconds} ms " +
                $"({SMAALut.AreaWidth}x{SMAALut.AreaHeight} area, {SMAALut.SearchWidth}x{SMAALut.SearchHeight} search)");

            smaaAreaTexture ??= context.CreateTexture2D<float4>(SMAALut.AreaWidth, SMAALut.AreaHeight);
            smaaAreaTexture.SetData(tables.Area);
            smaaSearchTexture ??= context.CreateTexture2D<float4>(SMAALut.SearchWidth, SMAALut.SearchHeight);
            smaaSearchTexture.SetData(tables.Search);
        }

        private void DisposeColorCurveLut()
        {
            colorCurveLut?.Dispose();
            colorCurveLut = null;
            cachedToneCurve = null;
            cachedRedCurve = null;
            cachedGreenCurve = null;
            cachedBlueCurve = null;
            colorCurveLutValid = false;
        }

        private void EnsureTexture(ref RWTexture2D<float4>? texture)
        {
            texture ??= context.CreateRWTexture2D<float4>(width, height);
        }

        private void DisposeTextures()
        {
            texA?.Dispose();
            texA = null;
            texB?.Dispose();
            texB = null;
            blurTemp?.Dispose();
            blurTemp = null;
            bloomBright?.Dispose();
            bloomBright = null;
            bloomTemp?.Dispose();
            bloomTemp = null;
            smaaEdges?.Dispose();
            smaaEdges = null;
            smaaWeights?.Dispose();
            smaaWeights = null;
            ReleaseTaaResources();
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            foreach (DivisionShader shader in shaders.Values)
                shader.Dispose();
            shaders.Clear();

            DisposeCustomShaders();
            DisposeTextures();
            DisposeColorCurveLut();

            smaaAreaTexture?.Dispose();
            smaaAreaTexture = null;
            smaaSearchTexture?.Dispose();
            smaaSearchTexture = null;

            // The context is owned by the render pipeline, not by this stage.
        }
    }
}
