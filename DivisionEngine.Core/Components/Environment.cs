//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components.FieldAttributes;
using DivisionEngine.MathUtilities;
using DivisionEngine.Projects.Assets;

namespace DivisionEngine.Components
{
    /// <summary>
    /// Represents the world environment.
    /// </summary>
    public class Environment : IComponent
    {
        public enum SkyType
        {
            Solid = 0, Gradient = 1, HDRI = 2, Procedural = 3
        }


        /// <summary>
        /// Strength of the ambient lighting.
        /// </summary>
        [Header("Lighting")]
        [Tooltip("Strength of the ambient lighting (for Procedural sky it scales the sky-irradiance LUT ambient)")]
        [Range(0f, 1f)] public float ambientStrength = 0.15f;
        /// <summary>
        /// Type of sky rendered in the background
        /// </summary>
        [Tooltip("Type of sky rendered in the background")]
        public SkyType skyType = SkyType.Procedural;
        /// <summary>
        /// Intensity of the rendered sky.
        /// </summary>
        /// <remarks>Useful for night skies</remarks>
        [Tooltip("This is useful for night skies")]
        [Min(0f)] public float skyIntensity = 1f;

        /// <summary>
        /// Color of the single color background sky.
        /// </summary>
        [Header("Single Color Sky")]
        [Color(false)] public float4 skyColor = ColorPalette.SkyBlue;

        /// <summary>
        /// Top color for the gradient sky.
        /// </summary>
        /// <remarks>Look Up!</remarks>
        [Header("Gradient Sky")]
        [Tooltip("Look Up!")]
        [Color(false)] public float4 topSkyColor = ColorPalette.DeepSkyBlue;
        /// <summary>
        /// Horizon color.
        /// </summary>
        /// <remarks>Zero Dawn</remarks>
        [Tooltip("Horizon color")]
        [Color(false)] public float4 middleSkyColor = ColorPalette.SkyBlue;
        /// <summary>
        /// Bottom color for the gradient sky.
        /// </summary>
        /// <remarks>Don't Look Up!</remarks>
        [Tooltip("Don't Look Up!")]
        [Color(false)] public float4 bottomSkyColor = ColorPalette.SandyBrown;

        [Header("HDRI Sky")]
        public AssetRef<TextureAsset> hdriMap = default;

        [Header("Procedural Sky")]
        [Tooltip("Planet radius in world units")]
        [Min(1f)] public float planetRadius = 6371000f;
        [Tooltip("Atmosphere shell thickness in world units")]
        [Min(1f)] public float atmosphereHeight = 60000f;
        [Tooltip("Overall atmosphere density")]
        [Range(0f, 5f)] public float atmosphereDensity = 1f;
        [Tooltip("Exposure multiplier for the atmosphere radiance")]
        [Min(0f)] public float atmosphereExposure = 12f;
        [Tooltip("Mie forward-scattering term")]
        [Range(-0.99f, 0.99f)] public float mieAnisotropy = 0.6f;
        [Tooltip("Mie aerosol density multiplier; higher values give a dustier, hazier sky")]
        [Range(0f, 5f)] public float atmosphereAerosol = 1f;
        [Tooltip("Ozone absorber multiplier; raises the blue hour after sunset")]
        [Range(0f, 5f)] public float atmosphereOzone = 1f;
        [Tooltip("Art multiplier for the multiple-scattering LUT contribution")]
        [Range(0f, 3f)] public float atmosphereMultiScatter = 1f;
        [Tooltip("Ground albedo used by the multiple-scattering sky calculation")]
        [Range(0f, 1f)] public float atmosphereGroundAlbedo = 0.3f;
        [Tooltip("Apply the camera-frustum aerial-perspective LUT to opaque surfaces")]
        public bool atmosphereAerialPerspective = true;
        [Tooltip("Art scale for the aerial-perspective amount; 0 = off, 1 = physical")]
        [Range(0f, 2f)] public float atmosphereAerialStrength = 1f;

        [Header("Sun")]
        [Tooltip("Sun angular radius in radians")]
        [Range(0.001f, 0.2f)] public float sunDiscSize = 0.0093f;
        [Tooltip("Soft edge width of the sun disc in radians")]
        [Range(0.001f, 0.2f)] public float sunFalloff = 0.010f;
        [Tooltip("Sun radiance multiplier")]
        [Min(0f)] public float sunIntensity = 8f;
        [Color(false)] public float4 sunColor = new float4(1f, 0.95f, 0.85f, 1f);

        [Header("Sun Shafts")]
        [Tooltip("Screen-space sun shafts through cloud gaps (0 = off, 1 = full artistic strength); on by default, self-gating when the sun is out of view")]
        [Range(0f, 1f)] public float sunShaftStrength = 0.5f;

        [Header("Wind")]
        public float2 windDirection = new float2(0.5f, 0.5f);
        [Range(0f, 1f)] public float windStrength = 0.3f;
        [Range(0f, 10f)] public float windFrequency = 1.6f;

        public IComponent Clone() => new Environment
        {
            ambientStrength = ambientStrength,
            skyType = skyType,
            skyIntensity = skyIntensity,

            skyColor = skyColor,
            bottomSkyColor = bottomSkyColor,
            middleSkyColor = middleSkyColor,
            topSkyColor = topSkyColor,
            hdriMap = hdriMap,

            planetRadius = planetRadius,
            atmosphereHeight = atmosphereHeight,
            atmosphereDensity = atmosphereDensity,
            atmosphereExposure = atmosphereExposure,
            mieAnisotropy = mieAnisotropy,
            atmosphereAerosol = atmosphereAerosol,
            atmosphereOzone = atmosphereOzone,
            atmosphereMultiScatter = atmosphereMultiScatter,
            atmosphereGroundAlbedo = atmosphereGroundAlbedo,
            atmosphereAerialPerspective = atmosphereAerialPerspective,
            atmosphereAerialStrength = atmosphereAerialStrength,
            sunDiscSize = sunDiscSize,
            sunFalloff = sunFalloff,
            sunIntensity = sunIntensity,
            sunColor = sunColor,
            sunShaftStrength = sunShaftStrength,
            windDirection = windDirection,
            windStrength = windStrength,
            windFrequency = windFrequency,
        };
    }
}