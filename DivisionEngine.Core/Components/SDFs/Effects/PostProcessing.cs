//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components.FieldAttributes;
using DivisionEngine.MathUtilities;

namespace DivisionEngine.Components.SDFs.Effects
{
    /// <summary>
    /// Component for changing the post-processing effects on a camera.
    /// </summary>
    public class PostProcessing : IComponent
    {
        /// <summary>
        /// How a lens distortion bends the image away from the centre.
        /// </summary>
        public enum LensDistortionMode
        {
            /// <summary>Straight lines bow outward from the centre.</summary>
            Barrel,
            /// <summary>Straight lines bow inward toward the centre.</summary>
            Pincushion,
            /// <summary>Equidistant fisheye projection; the centre is magnified.</summary>
            Fisheye,
            /// <summary>Equal-area spherical projection.</summary>
            Spherical,
            /// <summary>Barrel curvature near the centre with pincushion edges.</summary>
            Mustache,
        }

        /// <summary>
        /// What a lens distortion does with pixels that fall outside the frame.
        /// </summary>
        public enum LensDistortionEdgeMode
        {
            /// <summary>Stretch the nearest edge texel into the frame.</summary>
            Clamp,
            /// <summary>Reflect the image back over the frame edge.</summary>
            Mirror,
            /// <summary>Leave out-of-frame pixels black, like a lens hood.</summary>
            Black,
        }

        /// <summary>
        /// Direction that chromatic aberration pushes the colour channels.
        /// </summary>
        public enum ChromaticAberrationMode
        {
            /// <summary>Push channels away from the centre, like a real lens.</summary>
            Radial,
            /// <summary>Push channels left and right.</summary>
            Horizontal,
            /// <summary>Push channels up and down.</summary>
            Vertical,
        }

        /// <summary>
        /// How the split colour channels are recombined into fringes.
        /// </summary>
        public enum ChromaticAberrationColorMode
        {
            /// <summary>Classic red/green/blue separation.</summary>
            Rgb,
            /// <summary>Red and cyan fringes.</summary>
            RedCyan,
            /// <summary>Blue and yellow fringes.</summary>
            BlueYellow,
            /// <summary>Magenta and green fringes.</summary>
            MagentaGreen,
            /// <summary>Five weighted taps spread across a rainbow ramp.</summary>
            Spectral,
        }

        /// <summary>
        /// How far the hue is shifted from -180 to 180 degrees.
        /// </summary>
        [Foldout("Color Correction", true)]
        [Tooltip("How far the hue is shifted from -180 to 180 degrees")]
        [Range(-180f, 180f)] public float hueShift = 0f;
        /// <summary>
        /// Saturation of the render result, from 0 to 2.
        /// </summary>
        /// <remarks>1 is default saturation</remarks>
        [Range(0f, 2f)] public float saturation = 1f;
        /// <summary>
        /// Lightness of the render result, from 0 to 2.
        /// </summary>
        /// <remarks>1 is default lightness</remarks>
        [Range(0f, 2f)] public float lightness = 1f;
        /// <summary>
        /// Contrast of the render result, from 0 to 2.
        /// </summary>
        /// <remarks>1 is default contrast</remarks>
        [Range(0f, 2f)] public float contrast = 1f;

        /// <summary>
        /// Master tone curve applied to the red, green and blue channels before the
        /// per-channel curves. Sampled with time = colour value in the 0..1 range.
        /// </summary>
        [Header("Color Correction Curves")]
        [Tooltip("Master tone curve applied to every channel before the per-channel curves")]
        public Curve toneCurve = Curve.Linear(0f, 0f, 1f, 1f);
        /// <summary>
        /// Red-channel correction curve, applied after <see cref="toneCurve"/>.
        /// </summary>
        [Tooltip("Red-channel correction curve, applied after the tone curve")]
        public Curve redCurve = Curve.Linear(0f, 0f, 1f, 1f);
        /// <summary>
        /// Green-channel correction curve, applied after <see cref="toneCurve"/>.
        /// </summary>
        [Tooltip("Green-channel correction curve, applied after the tone curve")]
        public Curve greenCurve = Curve.Linear(0f, 0f, 1f, 1f);
        /// <summary>
        /// Blue-channel correction curve, applied after <see cref="toneCurve"/>.
        /// </summary>
        [Tooltip("Blue-channel correction curve, applied after the tone curve")]
        public Curve blueCurve = Curve.Linear(0f, 0f, 1f, 1f);
        /// <summary>
        /// How strongly the curve result replaces the graded colour, from 0 to 1.
        /// </summary>
        [Tooltip("How strongly the curve result replaces the graded colour")]
        [Range(0f, 1f)]
        [EndFoldout] public float colorCurveStrength = 1f;

        /// <summary>
        /// Enables or disables the vignette effect.
        /// </summary>
        [Foldout("Vignette")]
        [Tooltip("Enables or disables the vignette effect")]
        public bool enableVignette = false;
        /// <summary>
        /// Intensity of the vignette effect.
        /// </summary>
        [Tooltip("Intensity of the vignette effect")]
        [Range(0f, 1f)] public float vignetteIntensity = 0.5f;
        /// <summary>
        /// How far the vignette starts from the center of the screen.
        /// </summary>
        [Tooltip("How far the vignette starts from the center of the screen")]
        [Range(0f, 2f)] public float vignetteRadius = 1f;
        /// <summary>
        /// How quick the vignette falls off.
        /// </summary>
        [Tooltip("How quick the vignette falls off")]
        [Range(0f, 1f)] public float vignetteSmoothness = 0.7f;
        /// <summary>
        /// How round vs square the vignette is.
        /// </summary>
        [Tooltip("How round vs square the vignette is")]
        [Range(0f, 1f)] public float vignetteRoundness = 0.8f;
        /// <summary>
        /// Color of the vignette.
        /// </summary>
        [Tooltip("Color of the vignette")]
        [Color]
        [EndFoldout] public float3 vignetteColor = new float3(0f, 0f, 0f);

        /// <summary>
        /// Turns general blur on or off.
        /// </summary>
        [Foldout("Blur")]
        public bool enableBlur = false;
        /// <summary>
        /// Radius of the blur effect.
        /// </summary>
        [Tooltip("Radius of the blur effect")]
        [Range(0f, 50f)]
        [EndFoldout] public float blurRadius = 5f;

        /// <summary>
        /// If bloom is enabled.
        /// </summary>
        [Foldout("Bloom")]
        public bool enableBloom = false;
        /// <summary>
        /// Intensity of bloom pixels.
        /// </summary>
        [Tooltip("Intensity of bloom pixels")]
        [Range(0f, 10f)] public float bloomIntensity = 1f;
        /// <summary>
        /// Threshold for pixels to bloom.
        /// </summary>
        [Tooltip("Threshold for pixels to bloom")]
        [Range(0f, 2f)] public float bloomThreshold = 0.2f;
        /// <summary>
        /// Smoothness of the transition between bloom pixels and pixels that don't bloom.
        /// </summary>
        [Tooltip("Smoothness of the transition between bloom pixels and pixels that don't bloom")]
        [Range(0f, 1f)] public float bloomKnee = 0.2f;
        /// <summary>
        /// Radius of bloom effect.
        /// </summary>
        [Tooltip("Radius of bloom effect")]
        [Range(0f, 20f)] public float bloomRadius = 5f;
        /// <summary>
        /// Number of bloom blur passes.
        /// </summary>
        [Tooltip("Number of bloom blur passes")]
        [EndFoldout] public int bloomPasses = 3;

        /// <summary>
        /// Enable or disable depth of field.
        /// </summary>
        [Foldout("Depth of Field")]
        public bool enableDepthOfField = false;
        /// <summary>
        /// Attempts to calculate focal length and focus distance based on scene content.
        /// </summary>
        [Tooltip("Attempts to calculate focal length and focus distance based on scene content")]
        public bool enableAutofocus = false;
        /// <summary>
        /// Distance at which DOF = 0.
        /// </summary>
        [Tooltip("Distance at which DOF = 0")]
        public float focusDistance = 24f;
        /// <summary>
        /// Falloff distance for DOF.
        /// </summary>
        [Tooltip("Falloff distance for DOF")]
        [EndFoldout] public float focalLength = 26f;

        /// <summary>
        /// Turns the ACES tonemapper on or off.
        /// </summary>
        [Foldout("Tonemapping")]
        [Tooltip("Turns the ACES tonemapper on or off for this camera")]
        [EndFoldout] public bool enableAcesTonemapper = true;

        /// <summary>
        /// Enables or disables the lens distortion effect.
        /// </summary>
        [Foldout("Lens Distortion")]
        [Tooltip("Enables or disables the lens distortion effect")]
        public bool enableLensDistortion = false;
        /// <summary>
        /// Lens profile that bends the image.
        /// </summary>
        [Tooltip("Lens profile that bends the image")]
        public LensDistortionMode lensDistortionMode = LensDistortionMode.Barrel;
        /// <summary>
        /// Strength of the chosen lens profile, from 0 (identity) to 1.
        /// </summary>
        [Tooltip("Strength of the chosen lens profile, 0 leaves the image unchanged")]
        [Range(0f, 1f)] public float lensDistortionIntensity = 0.3f;
        /// <summary>
        /// Zooms the distorted image, which crops or reveals the frame edges.
        /// </summary>
        [Tooltip("Zooms the distorted image to crop or reveal the frame edges")]
        [Range(0.5f, 2f)] public float lensDistortionScale = 1f;
        /// <summary>
        /// Field of view used by the fisheye and spherical profiles.
        /// </summary>
        [Tooltip("Field of view used by the fisheye and spherical profiles")]
        [Range(30f, 180f)] public float lensDistortionFieldOfView = 100f;
        /// <summary>
        /// Screen-space centre of the distortion, in 0..1 UV coordinates.
        /// </summary>
        [Tooltip("Screen-space centre of the distortion, in 0..1 UV coordinates")]
        public float2 lensDistortionCenter = new float2(0.5f, 0.5f);
        /// <summary>
        /// How out-of-frame pixels are filled.
        /// </summary>
        [Tooltip("How out-of-frame pixels are filled")]
        [EndFoldout] public LensDistortionEdgeMode lensDistortionEdgeMode = LensDistortionEdgeMode.Clamp;

        /// <summary>
        /// Enables or disables chromatic aberration.
        /// </summary>
        [Foldout("Chromatic Aberration")]
        [Tooltip("Enables or disables chromatic aberration")]
        public bool enableChromaticAberration = false;
        /// <summary>
        /// Direction the colour channels are pushed.
        /// </summary>
        [Tooltip("Direction the colour channels are pushed")]
        public ChromaticAberrationMode chromaticAberrationMode = ChromaticAberrationMode.Radial;
        /// <summary>
        /// How the split channels are recombined into colour fringes.
        /// </summary>
        [Tooltip("How the split channels are recombined into colour fringes")]
        public ChromaticAberrationColorMode chromaticAberrationColorMode =
            ChromaticAberrationColorMode.Rgb;
        /// <summary>
        /// Maximum channel separation, as a fraction of the frame.
        /// </summary>
        [Tooltip("Maximum channel separation, as a fraction of the frame")]
        [Range(0f, 0.05f)] public float chromaticIntensity = 0.003f;
        /// <summary>
        /// Radial falloff of the separation; higher values keep the centre cleaner.
        /// </summary>
        [Tooltip("Radial falloff of the separation; higher values keep the centre cleaner")]
        [Range(0f, 2f)] public float chromaticFalloff = 1f;
        /// <summary>
        /// Screen-space centre of the separation, in 0..1 UV coordinates.
        /// </summary>
        [Tooltip("Screen-space centre of the separation, in 0..1 UV coordinates")]
        [EndFoldout] public float2 chromaticCenter = new float2(0.5f, 0.5f);

        /// <summary>
        /// Creates a copy of this component, including deep copies of its curves.
        /// </summary>
        public IComponent Clone() => new PostProcessing
        {
            hueShift = hueShift,
            saturation = saturation,
            lightness = lightness,
            contrast = contrast,

            toneCurve = toneCurve.Clone(),
            redCurve = redCurve.Clone(),
            greenCurve = greenCurve.Clone(),
            blueCurve = blueCurve.Clone(),
            colorCurveStrength = colorCurveStrength,

            enableVignette = enableVignette,
            vignetteIntensity = vignetteIntensity,
            vignetteSmoothness = vignetteSmoothness,
            vignetteRoundness = vignetteRoundness,
            vignetteRadius = vignetteRadius,
            vignetteColor = vignetteColor,

            enableBlur = enableBlur,
            blurRadius = blurRadius,

            enableBloom = enableBloom,
            bloomIntensity = bloomIntensity,
            bloomThreshold = bloomThreshold,
            bloomKnee = bloomKnee,
            bloomRadius = bloomRadius,
            bloomPasses = bloomPasses,

            enableDepthOfField = enableDepthOfField,
            enableAutofocus = enableAutofocus,
            focusDistance = focusDistance,
            focalLength = focalLength,

            enableAcesTonemapper = enableAcesTonemapper,

            enableLensDistortion = enableLensDistortion,
            lensDistortionMode = lensDistortionMode,
            lensDistortionIntensity = lensDistortionIntensity,
            lensDistortionScale = lensDistortionScale,
            lensDistortionFieldOfView = lensDistortionFieldOfView,
            lensDistortionCenter = lensDistortionCenter,
            lensDistortionEdgeMode = lensDistortionEdgeMode,

            enableChromaticAberration = enableChromaticAberration,
            chromaticAberrationMode = chromaticAberrationMode,
            chromaticAberrationColorMode = chromaticAberrationColorMode,
            chromaticIntensity = chromaticIntensity,
            chromaticFalloff = chromaticFalloff,
            chromaticCenter = chromaticCenter,
        };
    }
}
