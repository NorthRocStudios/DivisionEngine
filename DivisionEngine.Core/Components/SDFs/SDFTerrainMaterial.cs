//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components.FieldAttributes;
using DivisionEngine.MathLib;
using DivisionEngine.MathUtilities;
using DivisionEngine.Projects.Assets;
using DivisionEngine.Rendering;
using DivisionEngine.Rendering.Terrain;

namespace DivisionEngine.Components.SDFs
{
    /// <summary>
    /// Surface material of an <see cref="SDFTerrain"/>: a ground layer, a cliff layer
    /// and a snow layer, each with its own textures, tint, tiling and roughness, plus
    /// optional procedural grass blades.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Terrains use this component instead of <see cref="SDFMaterial"/>, the same way
    /// Unity terrains use a terrain material instead of a mesh material: a height field
    /// is shaded by blending several layers over its slopes and altitude, which a single
    /// material cannot express.
    /// </para>
    /// <para>
    /// Layer placement is driven by the baked surface itself, so no splat map is
    /// needed: the cliff layer fades in as the terrain normal tilts away from vertical
    /// (<see cref="cliffStart"/>..<see cref="cliffEnd"/>) and the snow layer fades in with
    /// altitude (<see cref="snowStart"/>..<see cref="snowEnd"/>), keeping only a fraction of
    /// itself on steep faces (<see cref="snowOnCliff"/>).
    /// </para>
    /// <para>
    /// A texture that is left unassigned falls back to its layer's <c>Color</c>, so a
    /// terrain without any textures still shades with the three-tone palette.
    /// </para>
    /// <para>
    /// Grass (<see cref="grassEnabled"/>) is a fourth surface contribution: the shader
    /// generates a field of SDF blades over the ground layer, following the same layer
    /// weights, so it thins out on cliffs (<see cref="grassOnCliff"/>) and under snow
    /// (<see cref="grassOnSnow"/>) and fades out with distance
    /// (<see cref="grassRadius"/>). It is off by default because it is the most
    /// expensive terrain feature: every raymarch step that passes through the blade band
    /// evaluates the blade field.
    /// </para>
    /// </remarks>
    public class SDFTerrainMaterial : IComponent
    {
        [Foldout("Ground Layer", true)]
        [Tooltip("Albedo texture of the ground layer (grass, dirt, ...). Tiled in world space from above")]
        public AssetRef<TextureAsset> groundAlbedoMap = default;
        [Tooltip("Normal map of the ground layer")]
        public AssetRef<TextureAsset> groundNormalMap = default;
        [Tooltip("Roughness texture of the ground layer (R channel)")]
        public AssetRef<TextureAsset> groundRoughnessMap = default;
        [Tooltip("Ground color, used where no albedo texture is assigned")]
        [Color(false)] public float4 groundColor = new float4(0.26f, 0.30f, 0.12f, 1f);
        [Tooltip("World units covered by one albedo texture repeat (smaller = more repeats)")]
        [Range(0.1f, 400f)] public float groundTiling = 12f;
        [Tooltip("Strength of the ground normal map")]
        [Range(0f, 2f)] public float groundNormalStrength = 1f;
        [Tooltip("Ground roughness, used where no roughness texture is assigned")]
        [Range(0f, 1f)]
        [EndFoldout] public float groundRoughness = 0.92f;

        [Foldout("Cliff Layer")]
        [Tooltip("Albedo texture of the cliff layer (rock, exposed strata, ...)")]
        public AssetRef<TextureAsset> cliffAlbedoMap = default;
        [Tooltip("Normal map of the cliff layer")]
        public AssetRef<TextureAsset> cliffNormalMap = default;
        [Tooltip("Roughness texture of the cliff layer (R channel)")]
        public AssetRef<TextureAsset> cliffRoughnessMap = default;
        [Tooltip("Cliff color, used where no albedo texture is assigned")]
        [Color(false)] public float4 cliffColor = new float4(0.30f, 0.30f, 0.31f, 1f);
        [Tooltip("World units covered by one albedo texture repeat")]
        [Range(0.1f, 400f)] public float cliffTiling = 9f;
        [Tooltip("Strength of the cliff normal map")]
        [Range(0f, 2f)] public float cliffNormalStrength = 1f;
        [Tooltip("Cliff roughness, used where no roughness texture is assigned")]
        [Range(0f, 1f)] public float cliffRoughness = 0.85f;
        [Tooltip("Vertical scale of the cliff projection: higher makes the strata thinner")]
        [Range(0.1f, 4f)] public float cliffStrataScale = 1f;
        [Tooltip("Steepness where the cliff layer starts to appear (0 = flat, 1 = vertical)")]
        [Range(0f, 1f)] public float cliffStart = 0.15f;
        [Tooltip("Steepness where the cliff layer is fully blended in (0 = flat, 1 = vertical)")]
        [Range(0f, 1f)]
        [EndFoldout] public float cliffEnd = 0.40f;

        [Foldout("Snow Layer")]
        [Tooltip("Albedo texture of the snow layer")]
        public AssetRef<TextureAsset> snowAlbedoMap = default;
        [Tooltip("Normal map of the snow layer")]
        public AssetRef<TextureAsset> snowNormalMap = default;
        [Tooltip("Roughness texture of the snow layer (R channel)")]
        public AssetRef<TextureAsset> snowRoughnessMap = default;
        [Tooltip("Snow color, used where no albedo texture is assigned")]
        [Color(false)] public float4 snowColor = new float4(0.93f, 0.95f, 0.98f, 1f);
        [Tooltip("World units covered by one albedo texture repeat")]
        [Range(0.1f, 400f)] public float snowTiling = 7f;
        [Tooltip("Strength of the snow normal map")]
        [Range(0f, 2f)] public float snowNormalStrength = 0.8f;
        [Tooltip("Snow roughness, used where no roughness texture is assigned")]
        [Range(0f, 1f)] public float snowRoughness = 0.45f;
        [Tooltip("Altitude where snow starts (0 = terrain origin, 1 = top of the height range)")]
        [Range(0f, 1f)] public float snowStart = 0.45f;
        [Tooltip("Altitude where snow is fully blended in")]
        [Range(0f, 1f)] public float snowEnd = 0.66f;
        [Tooltip("Fraction of snow that still sticks to fully steep faces")]
        [Range(0f, 1f)] public float snowOnCliff = 0.65f;
        [Tooltip("Normal.y at which snow reaches full coverage (higher = snow only sticks to flatter ground)")]
        [Range(0.05f, 0.9f)]
        [EndFoldout] public float snowSlopeStart = 0.25f;

        [Foldout("Detail")]
        [Tooltip("Low frequency albedo variation that breaks up texture repetition")]
        [Range(0f, 1f)] public float macroVariation = 0.3f;
        [Tooltip("World units covered by one macro variation blob")]
        [Range(4f, 4000f)] public float macroScale = 140f;
        [Tooltip("Terrain shading detail filter: Off = legacy depth-only mips and crisp masks; " +
            "Footprint = footprint-correct per-map mips plus normal-map fade; Full = Footprint plus " +
            "noise-warped and footprint-widened cliff/snow masks")]
        [Range(0, 2)] public int terrainDetail = 2;
        [Tooltip("Full mode: strength of the low-frequency noise warp of the cliff and snow transitions")]
        [Range(0f, 1f)] public float maskWarp = 0.6f;
        [Tooltip("Full mode: mask transition widening per world unit of pixel footprint " +
            "(0 = authored thresholds unchanged)")]
        [Range(0f, 0.1f)]
        [EndFoldout] public float maskFootprint = 0.02f;

        [Foldout("Rock & Snow Detail")]
        [Tooltip("Master strength of the procedural rock detail pass: strata, joints, cavities, " +
            "lichen, moss and wet rock. Set to 0 for the legacy flat rock shading")]
        [Range(0f, 1.5f)] public float rockDetail = 1f;
        [Tooltip("Strength of world-space strata beds and laminae on rock faces")]
        [Range(0f, 2f)] public float rockStrata = 0.35f;
        [Tooltip("Strength of joint/fracture cracks, block tilt and cavity darkening on rock")]
        [Range(0f, 2f)] public float rockFracture = 0.35f;
        [Tooltip("Amount of pale lichen crust on exposed rock")]
        [Range(0f, 1f)] public float rockLichen = 0.30f;
        [Tooltip("Amount of moss in rock creases and wet ledges")]
        [Range(0f, 1f)] public float rockMoss = 0.12f;
        [Tooltip("Wet-dark rock streaking and roughness reduction (lower, wetter areas)")]
        [Range(0f, 1f)] public float rockWetness = 0.15f;
        [Tooltip("Rock outcrops breaking through grassy ground (mottled grass/rock boundary)")]
        [Range(0f, 1f)] public float outcropAmount = 0.55f;
        [Tooltip("Patchiness of the snowline: ragged tongues, bare wind-scoured ribs and snow in gullies")]
        [Range(0f, 1f)] public float snowPatchiness = 0.9f;
        [Tooltip("How strongly sun-facing slopes shed snow and lee slopes hold it")]
        [Range(0f, 1f)] public float snowAspect = 0.65f;
        [Tooltip("How much snow fills gullies and creases")]
        [Range(0f, 1f)] public float snowGully = 0.7f;
        [Tooltip("Strength of the fine procedural ground normal and colour breakup")]
        [Range(0f, 1f)] public float groundDetail = 0.7f;
        [Tooltip("How much high-altitude grass shifts toward warm alpine tundra")]
        [Range(0f, 0.5f)]
        [EndFoldout] public float tundraAmount = 0.35f;

        [Foldout("Grass")]
        [Tooltip("Grow procedural grass blades on the ground layer (the most expensive terrain feature)")]
        public bool grassEnabled = false;
        [Tooltip("World distance between grass blades. Smaller is denser and more expensive")]
        [Range(0.02f, 4f)] public float grassSpacing = 0.18f;
        [Tooltip("Grass blade height in world units")]
        [Range(0.02f, 12f)] public float grassHeight = 0.42f;
        [Tooltip("Blade shape. The crescent is a broad curved blade that reads as a leaf up close " +
            "and needs roughly a quarter of its height between blades; the ribbon is a thin " +
            "tapered strip that can be packed denser but reads as a needle at close range")]
        public BladeShape grassBladeShape = BladeShape.Crescent;
        [Tooltip("Ribbon shape only: blade width in world units (the crescent's silhouette is fixed)")]
        [Range(0.002f, 0.5f)] public float grassBladeWidth = 0.05f;
        [Tooltip("Blade thickness in world units: how deep a blade is across its flat side, " +
            "which is what makes it read as 3D instead of as a paper cutout")]
        [Range(0.0005f, 0.5f)] public float grassBladeThickness = 0.005f;
        [Tooltip("Distance from the camera where the grass fades out entirely (0 = no cutoff)")]
        [Range(0f, 4000f)] public float grassRadius = 30f;
        [Tooltip("Fresh grass color")]
        [Color(false)] public float4 grassColorA = new float4(0.09f, 0.18f, 0.045f, 1f);
        [Tooltip("Old / dry grass color, mixed in by low frequency noise")]
        [Color(false)] public float4 grassColorB = new float4(0.20f, 0.21f, 0.075f, 1f);
        [Tooltip("World units covered by one grass color variation blob")]
        [Range(0.5f, 500f)] public float grassColorScale = 24f;
        [Tooltip("Grazing-angle sheen of the field: how much of the grass color is added back where the blades face away from the camera")]
        [Range(0f, 1f)] public float grassSheen = 0.05f;
        [Tooltip("Light at the base of a blade relative to its tip (lower = darker roots). " +
            "A very low value crushes blade bases to black in scenes with little sky light")]
        [Range(0.05f, 1f)] public float grassOcclusion = 0.45f;
        [Tooltip("Light the blades let through at their tips, which is what makes back-lit " +
            "grass glow instead of turning into silhouettes")]
        [Range(0f, 1f)] public float grassTranslucency = 0.45f;
        [Tooltip("How strongly neighbouring blades share an orientation. 0 is fully random (noisy), " +
            "1 makes every clump point the same way")]
        [Range(0f, 1f)] public float grassClumpTurn = 0.6f;
        [Tooltip("Horizontal offset of the blade tips in wind, as a fraction of the blade height")]
        [Range(0f, 1f)] public float grassWindStrength = 0.18f;
        [Tooltip("Gust animation speed of the wind")]
        [Range(0f, 20f)] public float grassWindSpeed = 1.6f;
        [Tooltip("World units between wind gust crests")]
        [Range(0.5f, 500f)] public float grassWindScale = 22f;
        [Tooltip("Normal.y where grass starts thinning out towards the cliffs (1 = flat ground)")]
        [Range(0.3f, 1f)] public float grassSlopeStart = 0.92f;
        [Tooltip("Normal.y where grass has thinned to nothing, i.e. where the bare cliffs take over")]
        [Range(0.1f, 0.95f)] public float grassSlopeEnd = 0.66f;
        [Tooltip("Fraction of grass that still grows on steep cliff faces")]
        [Range(0f, 1f)] public float grassOnCliff = 0.08f;
        [Tooltip("Fraction of grass that still grows through snow")]
        [Range(0f, 1f)] public float grassOnSnow = 0.05f;
        [Tooltip("How much the blade height varies across the field: 0 gives every blade the " +
            "same height, higher values grow taller and shorter patches over the terrain")]
        [Range(0f, 10f)] public float grassHeightVariation = 1.1f;
        [Tooltip("World units covered by one grass height variation blob")]
        [Range(0.5f, 500f)] public float grassHeightScale = 12f;
        [Tooltip("Remaps the grass height variation. The horizontal axis is the normalized patch " +
            "height (0 = shortest allowed, 1 = tallest) and the vertical axis the new normalized " +
            "height: a curve above the diagonal grows more tall patches, below it more short ones. " +
            "Empty or a straight ramp leaves the variation unchanged")]
        [DisplayName("Height Curve")]
        public Curve grassHeightCurve = Curve.Linear(0f, 0f, 1f, 1f);
        [Tooltip("How much distant blades blend into the ground layer's albedo at the field's " +
            "edge. 0 keeps the grass colors all the way to grassRadius; 1 dissolves the outer " +
            "field into the ground texture")]
        [Range(0f, 1f)] [EndFoldout] public float grassDistanceColorBlend = 0.85f;

        /// <summary>Shape of a single grass blade.</summary>
        public enum BladeShape
        {
            /// <summary>A broad curved blade (the reference Shadertoy shape). Reads as a leaf, and
            /// it is as wide as it is long, so blades need roughly a quarter of their height
            /// between them to stay inside the field's neighbour window.</summary>
            Crescent = 0,
            /// <summary>A thin tapered strip. It fits in a much denser grid, but up close it
            /// reads as a needle rather than as a blade.</summary>
            Ribbon = 1,
        }

        /// <summary>
        /// Default material used when a terrain has no <see cref="SDFTerrainMaterial"/>.
        /// It reproduces the engine's classic three-tone terrain palette, so scenes that
        /// predate terrain materials keep rendering with colors instead of textures.
        /// </summary>
        public static SDFTerrainMaterial Default => new();

        /// <summary>
        /// Resolves a texture reference to its metadata index, or -1 when unassigned.
        /// </summary>
        private static int TexId(AssetRef<TextureAsset> assetRef) =>
            string.IsNullOrEmpty(assetRef.ID) ? -1 : Systems.TextureSystem.GetTextureMetadataIndex(assetRef.ID);

        /// <summary>
        /// Converts a tiling in world units into the texture-space scale the shader uses.
        /// </summary>
        private static float InvTiling(float tiling) => 1f / math.max(tiling, 0.01f);

        /// <summary>
        /// Writes this material into the GPU-facing terrain metadata.
        /// </summary>
        /// <param name="meta">Terrain metadata to fill in</param>
        public void ApplyTo(ref TerrainDTO meta)
        {
            meta.hasTerrainMaterial = 1;

            meta.groundAlbedoTex = TexId(groundAlbedoMap);
            meta.groundNormalTex = TexId(groundNormalMap);
            meta.groundRoughTex = TexId(groundRoughnessMap);
            meta.groundColor = groundColor;
            meta.groundParams = new float4(InvTiling(groundTiling), groundNormalStrength, groundRoughness, 0f);

            meta.cliffAlbedoTex = TexId(cliffAlbedoMap);
            meta.cliffNormalTex = TexId(cliffNormalMap);
            meta.cliffRoughTex = TexId(cliffRoughnessMap);
            meta.cliffColor = cliffColor;
            meta.cliffParams = new float4(InvTiling(cliffTiling), cliffNormalStrength, cliffRoughness, 0f);

            meta.snowAlbedoTex = TexId(snowAlbedoMap);
            meta.snowNormalTex = TexId(snowNormalMap);
            meta.snowRoughTex = TexId(snowRoughnessMap);
            meta.snowColor = snowColor;
            meta.snowParams = new float4(InvTiling(snowTiling), snowNormalStrength, snowRoughness, 0f);

            meta.cliffMask = new float4(cliffStart, cliffEnd, 0f, 0f);
            meta.snowMask = new float4(snowStart, snowEnd, snowSlopeStart, snowOnCliff);
            meta.detailParams = new float4(macroVariation, 1f / math.max(macroScale, 0.01f),
                math.max(cliffStrataScale, 0.01f), 0f);
            // Appended detail block: mode 0 keeps the legacy shader path; the warp and
            // footprint fields only take effect in mode 2.
            meta.detailParams2 = new float4(
                math.clamp((float)terrainDetail, 0f, 2f),
                math.clamp(maskWarp, 0f, 1f),
                math.clamp(maskFootprint, 0f, 0.1f),
                0f);
            meta.detailParams3 = new float4(
                math.clamp(rockDetail, 0f, 1.5f),
                math.clamp(rockStrata, 0f, 2f),
                math.clamp(rockFracture, 0f, 2f),
                math.saturate(rockLichen));
            meta.detailParams4 = new float4(
                math.saturate(rockMoss),
                math.saturate(rockWetness),
                math.saturate(outcropAmount),
                math.saturate(snowPatchiness));
            meta.detailParams5 = new float4(
                math.saturate(snowAspect),
                math.saturate(snowGully),
                math.saturate(groundDetail),
                math.clamp(tundraAmount, 0f, 0.5f));

            // A blade cannot be thicker than it is wide, and a cell has to be at least as wide
            // as a blade: values saved by an older material (where the width field meant the
            // extrusion thickness) would otherwise describe a rod in a cell too small for it.
            float bladeWidth = math.max(grassBladeWidth, 0.001f);
            float bladeThickness = math.clamp(grassBladeThickness, 0.0005f, bladeWidth * 0.5f);
            float spacing = math.max(grassSpacing, bladeWidth * 1.5f);

            meta.grassEnabled = grassEnabled ? 1 : 0;
            meta.grassParams = new float4(
                spacing,
                math.max(grassHeight, 0.01f),
                bladeWidth,
                math.max(grassRadius, 0f));
            meta.grassWind = new float4(
                math.clamp(grassWindStrength, 0f, 1f),
                math.max(grassWindSpeed, 0f),
                math.max(grassWindScale, 0.5f),
                math.max(grassColorScale, 0.5f));
            meta.grassColorA = grassColorA;
            meta.grassColorB = grassColorB;
            meta.grassMask = new float4(math.saturate(grassOnCliff), math.saturate(grassOnSnow),
                math.saturate(grassSheen), math.clamp(grassOcclusion, 0.05f, 1f));
            meta.grassParams2 = new float4(math.saturate(grassTranslucency),
                math.saturate(grassClumpTurn), bladeThickness, (int)grassBladeShape);
            meta.grassShape = new float4(math.clamp(grassSlopeStart, 0.3f, 1f),
                math.clamp(grassSlopeEnd, 0.1f, 0.95f), 0f, 0f);
            TerrainCurves.Bake(grassHeightCurve,
                out float4 curve0, out float4 curve1, out float4 curve2, out float4 curve3,
                out int curveEnabled);
            meta.grassCurveEnabled = curveEnabled;
            meta.grassCurve0 = curve0;
            meta.grassCurve1 = curve1;
            meta.grassCurve2 = curve2;
            meta.grassCurve3 = curve3;
            meta.grassParams3 = new float4(
                math.clamp(grassHeightVariation, 0f, TerrainGrass.HeightVariationMax),
                math.max(grassHeightScale, 0.5f),
                math.saturate(grassDistanceColorBlend),
                0f);
        }

        /// <summary>
        /// Writes the legacy single-color palette into the GPU-facing terrain metadata.
        /// Used for terrains that have an <see cref="SDFMaterial"/> (or nothing) instead of
        /// a terrain material, so old scenes keep their look.
        /// </summary>
        /// <param name="meta">Terrain metadata to fill in</param>
        /// <param name="albedoColor">The material's albedo color, blended toward the mossy
        /// olive the classic terrain palette used</param>
        /// <param name="roughness">The material's roughness</param>
        public static void ApplyLegacy(ref TerrainDTO meta, float4 albedoColor, float roughness)
        {
            Default.ApplyTo(ref meta);
            meta.hasTerrainMaterial = 0;
            // Grass is a feature of an authored terrain material: the classic palette and
            // every scene that predates terrain materials stay bare.
            meta.grassEnabled = 0;
            meta.groundColor = new float4(
                math.lerp(albedoColor.x, 0.26f, 0.55f),
                math.lerp(albedoColor.y, 0.30f, 0.55f),
                math.lerp(albedoColor.z, 0.12f, 0.55f), 1f);
            meta.groundParams.z = math.clamp(roughness, 0f, 1f);
        }

        public IComponent Clone() => new SDFTerrainMaterial
        {
            groundAlbedoMap = groundAlbedoMap,
            groundNormalMap = groundNormalMap,
            groundRoughnessMap = groundRoughnessMap,
            groundColor = groundColor,
            groundTiling = groundTiling,
            groundNormalStrength = groundNormalStrength,
            groundRoughness = groundRoughness,

            cliffAlbedoMap = cliffAlbedoMap,
            cliffNormalMap = cliffNormalMap,
            cliffRoughnessMap = cliffRoughnessMap,
            cliffColor = cliffColor,
            cliffTiling = cliffTiling,
            cliffNormalStrength = cliffNormalStrength,
            cliffRoughness = cliffRoughness,
            cliffStrataScale = cliffStrataScale,
            cliffStart = cliffStart,
            cliffEnd = cliffEnd,

            snowAlbedoMap = snowAlbedoMap,
            snowNormalMap = snowNormalMap,
            snowRoughnessMap = snowRoughnessMap,
            snowColor = snowColor,
            snowTiling = snowTiling,
            snowNormalStrength = snowNormalStrength,
            snowRoughness = snowRoughness,
            snowStart = snowStart,
            snowEnd = snowEnd,
            snowOnCliff = snowOnCliff,
            snowSlopeStart = snowSlopeStart,

            macroVariation = macroVariation,
            macroScale = macroScale,
            terrainDetail = terrainDetail,
            maskWarp = maskWarp,
            maskFootprint = maskFootprint,
            rockDetail = rockDetail,
            rockStrata = rockStrata,
            rockFracture = rockFracture,
            rockLichen = rockLichen,
            rockMoss = rockMoss,
            rockWetness = rockWetness,
            outcropAmount = outcropAmount,
            snowPatchiness = snowPatchiness,
            snowAspect = snowAspect,
            snowGully = snowGully,
            groundDetail = groundDetail,
            tundraAmount = tundraAmount,

            grassEnabled = grassEnabled,
            grassSpacing = grassSpacing,
            grassHeight = grassHeight,
            grassBladeWidth = grassBladeWidth,
            grassBladeShape = grassBladeShape,
            grassBladeThickness = grassBladeThickness,
            grassRadius = grassRadius,
            grassColorA = grassColorA,
            grassColorB = grassColorB,
            grassColorScale = grassColorScale,
            grassSheen = grassSheen,
            grassOcclusion = grassOcclusion,
            grassTranslucency = grassTranslucency,
            grassClumpTurn = grassClumpTurn,
            grassWindStrength = grassWindStrength,
            grassWindSpeed = grassWindSpeed,
            grassWindScale = grassWindScale,
            grassSlopeStart = grassSlopeStart,
            grassSlopeEnd = grassSlopeEnd,
            grassHeightVariation = grassHeightVariation,
            grassHeightScale = grassHeightScale,
            grassHeightCurve = new Curve(grassHeightCurve),
            grassDistanceColorBlend = grassDistanceColorBlend,
            grassOnCliff = grassOnCliff,
            grassOnSnow = grassOnSnow,
        };
    }
}
