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
    /// Represents a camera in the world.
    /// </summary>
    public class Camera : IComponent
    {
        /// <summary>
        /// Anti-aliasing method used for this camera.
        /// </summary>
        public enum AntiAliasingMode
        {
            None = 0,
            FXAA = 1,
            CTSS = 2,
            SMAA = 3,
        }

        /// <summary>
        /// Debug visualization for the selected anti-aliasing method.
        /// </summary>
        public enum AntiAliasingDebugMode
        {
            Disabled = 0,
            FxaaThreshold = 1,
            FxaaDirection = 2,
            CtssSamples = 3,
            CtssCoverage = 4,
            SmaaEdges = 5,
            SmaaWeights = 6,
        }

        /// <summary>
        /// Whether this camera is currently active for rendering.
        /// </summary>
        [Foldout("Camera Setup", true)]
        [Tooltip("Whether this camera is currently active for rendering")]
        public bool isActive = true;

        /// <summary>
        /// The viewing angle of the camera.
        /// </summary>
        [Tooltip("The viewing angle of the camera")]
        public float fieldOfView = 75f;
        /// <summary>
        /// Near clip plane that the camera starts rendering at.
        /// </summary>
        [Tooltip("Near clip plane that the camera starts rendering at")]
        public float nearClip = 0.01f;
        /// <summary>
        /// Far clip plane that the camera stops rendering at.
        /// </summary>
        [Tooltip("Far clip plane that the camera stops rendering at")]
        [EndFoldout] public float farClip = 10000f;

        /// <summary>
        /// Max number of trace steps.
        /// </summary>
        [Foldout("SDF Rendering")]
        [Tooltip("Max number of trace steps")]
        public int maxRaySteps = 256;
        /// <summary>
        /// Max trace steps for shadows.
        /// </summary>
        [Tooltip("Max trace steps for shadows")]
        [EndFoldout] public int maxShadowRaySteps = 256;

        /// <summary>
        /// Enable the unified reflection/refraction denoiser.
        /// </summary>
        [Foldout("Denoising")]
        [Tooltip("Enable the unified reflection/refraction denoiser")]
        public bool enableDenoise = true;
        /// <summary>
        /// Overall strength of the denoiser (0 keeps the noisy image).
        /// </summary>
        [Tooltip("Overall denoising strength (0 keeps the noisy image)")]
        [Range(0f, 1f)]
        public float denoiseStrength = 1f;
        /// <summary>
        /// A-trous wavelet passes used to clean rough reflection samples.
        /// </summary>
        [Tooltip("A-trous wavelet passes used to clean rough reflections (higher = smoother)")]
        [Range(1, 6)]
        public int denoisePasses = 4;
        /// <summary>
        /// Wide passes used to frost rough refraction. More passes blur rough glass further.
        /// </summary>
        [Tooltip("Wide passes used to frost rough refraction (more = frostier glass)")]
        [Range(1, 4)]
        public int refractionDenoisePasses = 3;
        /// <summary>
        /// Accumulate denoised reflection/refraction radiance over frames. This is what
        /// keeps reflections stable instead of flickering with the per-frame samples.
        /// </summary>
        [Tooltip("Accumulate denoised reflections/refractions over frames (temporal stability)")]
        public bool enableTemporalDenoise = true;
        /// <summary>
        /// Current-frame weight for temporal accumulation. Lower is more stable but lags motion.
        /// </summary>
        [Tooltip("Temporal current-frame weight: lower = more stable, higher = less lag")]
        [Range(0.02f, 0.5f)]
        [EndFoldout] public float denoiseTemporalWeight = 0.08f;

        /// <summary>
        /// Legacy single-mode selector. The renderer reads the three independent toggles
        /// below, so setting this maps onto them and reading it reports the highest
        /// enabled mode. Kept so existing scripts keep compiling.
        /// </summary>
        public AntiAliasingMode antiAliasing
        {
            get
            {
                if (enableSmaa) return AntiAliasingMode.SMAA;
                if (enableCtss) return AntiAliasingMode.CTSS;
                if (enableFxaa) return AntiAliasingMode.FXAA;
                return AntiAliasingMode.None;
            }
            set
            {
                enableFxaa = value == AntiAliasingMode.FXAA;
                enableCtss = value == AntiAliasingMode.CTSS;
                enableSmaa = value == AntiAliasingMode.SMAA;
            }
        }

        /// <summary>
        /// Whether fast approximate anti-aliasing runs in the post-processing stage.
        /// </summary>
        [Foldout("Anti-Aliasing")]
        [DisplayName("FXAA")]
        [Tooltip("Fast approximate anti-aliasing (post-process edge blur)")]
        public bool enableFxaa;
        /// <summary>
        /// FXAA edge detection luminance threshold.
        /// </summary>
        [Tooltip("FXAA edge detection luminance threshold")]
        public float fxaaThreshold = 0.07f;
        /// <summary>
        /// Strength of the blur in the FXAA filter.
        /// </summary>
        public float fxaaStrength = 0.5f;
        /// <summary>
        /// The size of the area edge blur.
        /// </summary>
        [Tooltip("The size of the area edge blur")]
        public int fxaaKernelSize = 2;

        /// <summary>
        /// Whether SDF-specific cone-traced supersampling runs inside the primary pass.
        /// </summary>
        [Space(10f)]
        [DisplayName("CTSS")]
        [Tooltip("Cone-traced supersampling (runs inside the SDF pass)")]
        public bool enableCtss = true;
        /// <summary>
        /// Radius of the cone in pixels. 1 covers the pixel corners.
        /// </summary>
        [Range(0.25f, 4f)]
        [Tooltip("CTSS cone coverage in pixels (1 = pixel corners)")]
        public float ctssConeCoverage = 1f;

        /// <summary>
        /// Whether subpixel morphological anti-aliasing runs in the post-processing stage.
        /// </summary>
        [Space(10f)]
        [DisplayName("SMAA")]
        [Tooltip("Subpixel morphological anti-aliasing (post-process pattern reconstruction)")]
        public bool enableSmaa;

        /// <summary>
        /// SMAA luminance threshold. Lower values catch more edges at the cost of
        /// antialiasing detail that is not a real silhouette.
        /// </summary>
        [Range(0.02f, 0.5f)]
        [DisplayName("SMAA Threshold")]
        [Tooltip("SMAA edge threshold (lower catches more edges)")]
        public float smaaThreshold = 0.1f;
        /// <summary>
        /// Maximum SMAA search steps along horizontal and vertical lines. Each step
        /// covers two pixels at both ends of the line.
        /// </summary>
        [Range(2, 64)]
        [DisplayName("SMAA H/V Steps")]
        [Tooltip("SMAA search steps along horizontal/vertical lines (2 pixels per step)")]
        public int smaaMaxSearchSteps = 16;
        /// <summary>
        /// Maximum SMAA search steps along diagonal lines, one pixel per step.
        /// </summary>
        [Range(0, 32)]
        [DisplayName("SMAA Diag Steps")]
        [Tooltip("SMAA search steps along diagonals (1 pixel per step)")]
        public int smaaMaxSearchStepsDiag = 8;
        /// <summary>
        /// How much SMAA rounds sharp corners, in percent. 0 preserves corners exactly.
        /// </summary>
        [Range(0, 100)]
        [DisplayName("SMAA Corner %")]
        [Tooltip("SMAA corner rounding strength (0 keeps corners sharp)")]
        public int smaaCornerRounding = 25;
        /// <summary>
        /// Whether SMAA discards edges that a much stronger neighbouring edge masks.
        /// </summary>
        [DisplayName("Local Contrast")]
        [Tooltip("SMAA local contrast adaptation (ignores perceptually hidden edges)")]
        public bool smaaLocalContrast = true;
        /// <summary>
        /// Whether SMAA detects and reconstructs diagonal patterns.
        /// </summary>
        [DisplayName("Diagonals")]
        [Tooltip("SMAA diagonal pattern detection")]
        public bool smaaDiagonalDetection = true;
        /// <summary>
        /// Whether the SDF depth buffer lowers the SMAA threshold across geometry edges.
        /// </summary>
        [DisplayName("Depth Predication")]
        [Tooltip("Lower the SMAA threshold where the SDF depth buffer changes")]
        public bool smaaDepthPredication = true;
        /// <summary>
        /// Relative depth change that depth predication treats as a geometric edge.
        /// </summary>
        [Range(0.001f, 1f)]
        [DisplayName("Pred. Threshold")]
        [Tooltip("Relative depth change that counts as a geometric edge for predication")]
        public float smaaPredicationThreshold = 0.1f;
        /// <summary>
        /// Global SMAA threshold multiplier used while depth predication is enabled.
        /// </summary>
        [Range(1f, 5f)]
        [DisplayName("Pred. Scale")]
        [Tooltip("SMAA predication threshold scale (higher ignores more shading detail)")]
        public float smaaPredicationScale = 1f;
        /// <summary>
        /// How much a depth edge lowers the SMAA threshold, from 0 (no effect) to 1.
        /// </summary>
        [Range(0f, 1f)]
        [DisplayName("Pred. Strength")]
        [Tooltip("How much depth predication lowers the SMAA threshold at geometry edges")]
        public float smaaPredicationStrength = 0.4f;

        /// <summary>
        /// Combined debug view for the selected anti-aliasing method. Shared by FXAA
        /// (threshold/direction), CTSS (samples/coverage) and SMAA (edges/weights), so it
        /// is the last option.
        /// </summary>
        [Space(10f)]
        [DisplayName("AA Debug")]
        [Tooltip("Anti-aliasing debug view (FXAA threshold/direction, CTSS samples/coverage or SMAA edges/weights)")]
        [EndFoldout] public AntiAliasingDebugMode debugCTSS = AntiAliasingDebugMode.Disabled;


        public IComponent Clone() => new Camera
        {
            isActive = isActive,

            fieldOfView = fieldOfView,
            nearClip = nearClip,
            farClip = farClip,

            maxRaySteps = maxRaySteps,
            maxShadowRaySteps = maxShadowRaySteps,

            enableDenoise = enableDenoise,
            denoiseStrength = denoiseStrength,
            denoisePasses = denoisePasses,
            refractionDenoisePasses = refractionDenoisePasses,
            enableTemporalDenoise = enableTemporalDenoise,
            denoiseTemporalWeight = denoiseTemporalWeight,

            enableFxaa = enableFxaa,
            enableCtss = enableCtss,
            enableSmaa = enableSmaa,
            fxaaThreshold = fxaaThreshold,
            fxaaStrength = fxaaStrength,
            fxaaKernelSize = fxaaKernelSize,
            debugCTSS = debugCTSS,

            ctssConeCoverage = ctssConeCoverage,

            smaaThreshold = smaaThreshold,
            smaaMaxSearchSteps = smaaMaxSearchSteps,
            smaaMaxSearchStepsDiag = smaaMaxSearchStepsDiag,
            smaaCornerRounding = smaaCornerRounding,
            smaaLocalContrast = smaaLocalContrast,
            smaaDiagonalDetection = smaaDiagonalDetection,
            smaaDepthPredication = smaaDepthPredication,
            smaaPredicationThreshold = smaaPredicationThreshold,
            smaaPredicationScale = smaaPredicationScale,
            smaaPredicationStrength = smaaPredicationStrength,
        };
    }
}
