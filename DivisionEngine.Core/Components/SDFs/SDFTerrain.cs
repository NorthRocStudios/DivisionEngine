//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components.FieldAttributes;
using DivisionEngine.MathUtilities;

namespace DivisionEngine.Components.SDFs
{
    /// <summary>
    /// Used for building SDF terrains.
    /// </summary>
    /// <remarks>
    /// The landscape is a fractal gradient-noise height field with an optional erosion filter.
    /// Its shape is controlled by <see cref="height"/> (vertical scale),
    /// <see cref="terrainScale"/> (horizontal scale), <see cref="heightOctaves"/>,
    /// <see cref="heightLacunarity"/> and <see cref="heightGain"/>, and
    /// <see cref="seed"/> shifts all of the noise maps so every seed generates a different
    /// landscape.
    /// </remarks>
    public class SDFTerrain : IComponent
    {
        [Foldout("Terrain Settings", true)]
        [Tooltip("Generate an endless terrain that follows the camera using a quadtree of heightmap chunks")]
        public bool infinite = false;

        [Tooltip("Half extent of a fixed terrain in world units (ignored when infinite)")]
        [Range(16f, 8192f)] public float size = 500f;

        [Tooltip("Height scale: world height of the base terrain noise. Raise it together with " +
            "Terrain Scale to make the mountains bigger without changing their proportions")]
        [DisplayName("Height Scale")]
        [Range(1f, 4000f)] public float height = 70f;

        [Tooltip("Horizontal world scale of the terrain: larger values stretch every feature " +
            "across more ground. This is the size of the mountains, not their height")]
        [DisplayName("Terrain Scale")]
        [Range(0.1f, 50f)] public float terrainScale = 1f;

        [Tooltip("Random seed of the terrain. Every value shifts all of the terrain's noise maps " +
            "(base height, erosion gullies and ridges), so each seed generates a different landscape. " +
            "0 is the unshifted, original terrain")]
        [Min(0f)]
        [Max(100000f)]
        [EndFoldout] public int seed = 0;

        // Base frequency of the pre-generated terrain shape. Kept for scenes authored before
        // Terrain Scale existed: it is the world -> height-function domain scale that
        // terrainScale multiplies, so old projects keep their exact terrain.
        [HideInEditor] public float frequency = 0.0015f;

        [Foldout("Base Noise")]
        [Tooltip("Octaves of the base gradient noise: more octaves add finer, smaller detail")]
        [DisplayName("Octaves")]
        [Range(1, 10)] public int heightOctaves = 3;

        [Tooltip("Lacunarity: how much smaller (and denser) each following octave is. 2 doubles " +
            "the frequency per octave")]
        [DisplayName("Lacunarity")]
        [Range(1.1f, 4f)] public float heightLacunarity = 2f;

        [Tooltip("Persistence: how much weaker each following octave is. Higher values make a " +
            "rougher, more jagged landscape, lower values keep it smooth")]
        [DisplayName("Persistence")]
        [Range(0.02f, 0.9f)] public float heightGain = 0.1f;

        [Tooltip("Remaps the generated terrain height. The horizontal axis is the normalized " +
            "height (0 = lowest point, 1 = highest) and the vertical axis the new normalized " +
            "height: a curve above the diagonal lifts valleys and plateaus, one below it " +
            "deepens them. Empty or a straight ramp leaves the terrain unchanged")]
        [DisplayName("Height Curve")]
        [EndFoldout] public Curve heightCurve = Curve.Linear(0f, 0f, 1f, 1f);

        [Foldout("Heightmap")]
        [Tooltip("Use a bounded quadtree of streamed heightmap chunks for fixed terrain so " +
            "sub-metre detail follows the camera across the whole square. Disable for the legacy " +
            "single heightmap (texels per side = Heightmap Size)")]
        public bool fixedQuadtree = true;

        [Tooltip("Texels per side of the legacy single fixed-terrain heightmap (only used when " +
            "Fixed Quadtree is off; the quadtree uses Chunk Resolution instead)")]
        [Range(32, 4096)]
        [EndFoldout] public int heightmapSize = 1024;

        [Foldout("Micro Relief")]
        [Tooltip("Add fine crags, ledges and rock detail to the baked heightfield on top of the " +
            "base noise and erosion filter. This is the detail that makes close and mid-range rock " +
            "read as fractured stone instead of smooth eroded ridges")]
        public bool microRelief = true;

        [Tooltip("Height of the largest micro-relief features in world units at full strength. " +
            "Steep rock faces receive the full amount; flatter ground receives a smaller share")]
        [Range(0f, 12f)] public float microReliefStrength = 2f;

        [Tooltip("World size of the largest micro-relief features (metres per crag). Each " +
            "following octave halves the size and weakens the contribution")]
        [Range(2f, 100f)] public float microReliefScale = 11f;

        [Tooltip("Number of micro-relief octaves. More octaves add progressively finer crags; " +
            "the bake drops octaves that would be finer than a baked texel")]
        [Range(1, 6)]
        [EndFoldout] public int microReliefOctaves = 4;

        [Foldout("Terrain Quadtree")]
        [Tooltip("Number of LOD levels in the quadtree")]
        [Range(2, 10)] public int levels = 9;

        [Tooltip("Chunks per side of each LOD level. Fewer, higher resolution chunks stream " +
            "faster than many small ones")]
        [Range(3, 9)] public int chunksPerLevel = 3;

        [Tooltip("Texels per side of a streamed chunk (excluding the 1-texel apron)")]
        [Range(16, 256)] public int chunkResolution = 128;

        [Tooltip("World size of a level-0 chunk in metres")]
        [Range(4f, 256f)] public float chunkSize = 40f;

        [Tooltip("Maximum number of background chunk bake jobs that can run at once. Only used " +
            "when there is no GPU to stream the chunks on")]
        [Range(1, 16)] public int bakeThreads = 4;

        [Tooltip("Maximum number of streamed chunks baked and uploaded per frame")]
        [Range(1, 32)] public int chunksPerFrame = 6;

        [Tooltip("Distance from the camera where an infinite terrain starts smoothing into sea " +
            "level at the outer edge of its streamed rings. 0 never smooths, so mountains stay " +
            "at full height all the way out")]
        [DisplayName("Smooth Start")]
        [Range(0f, 40000f)]
        [EndFoldout] public float smoothStartDistance = 0f;

        [Foldout("Erosion Filter")]
        [Tooltip("Apply the procedural erosion filter while baking the heightmap")]
        public bool erosion = true;

        [Tooltip("Erosion strength, scaling all gully octaves")]
        [Range(0f, 1f)] public float erosionStrength = 0.22f;

        [Tooltip("Gully weight: 0 sharpens peaks, 1 produces full gullies")]
        [Range(0f, 1f)] public float erosionGullyWeight = 0.5f;

        [Tooltip("Overall detail of the erosion (higher restricts detail to steeper slopes)")]
        [Range(0.1f, 6f)] public float erosionDetail = 1.5f;

        [Tooltip("Horizontal scale of the erosion in height-function units")]
        [Range(0.02f, 1f)] public float erosionScale = 0.15f;

        [Tooltip("Number of erosion octaves")]
        [Range(1, 10)] public int erosionOctaves = 5;

        [Tooltip("Frequency multiplier between erosion octaves")]
        [Range(1.1f, 4f)] public float erosionLacunarity = 2f;

        [Tooltip("Amplitude multiplier between erosion octaves")]
        [Range(0.1f, 0.9f)] public float erosionGain = 0.5f;

        [Tooltip("Size of the Phacelle noise cells relative to the gully width")]
        [Range(0.2f, 2f)] public float erosionCellScale = 0.7f;

        [Tooltip("How aggressively the stripe magnitude is normalized")]
        [Range(0f, 1f)]
        [EndFoldout] public float erosionNormalization = 0.5f;

        public IComponent Clone() => new SDFTerrain
        {
            infinite = infinite,
            size = size,
            height = height,
            terrainScale = terrainScale,
            seed = seed,
            frequency = frequency,
            heightOctaves = heightOctaves,
            heightLacunarity = heightLacunarity,
            heightGain = heightGain,
            heightCurve = new Curve(heightCurve),
            fixedQuadtree = fixedQuadtree,
            heightmapSize = heightmapSize,
            microRelief = microRelief,
            microReliefStrength = microReliefStrength,
            microReliefScale = microReliefScale,
            microReliefOctaves = microReliefOctaves,
            levels = levels,
            chunksPerLevel = chunksPerLevel,
            chunkResolution = chunkResolution,
            chunkSize = chunkSize,
            bakeThreads = bakeThreads,
            chunksPerFrame = chunksPerFrame,
            smoothStartDistance = smoothStartDistance,
            erosion = erosion,
            erosionStrength = erosionStrength,
            erosionGullyWeight = erosionGullyWeight,
            erosionDetail = erosionDetail,
            erosionScale = erosionScale,
            erosionOctaves = erosionOctaves,
            erosionLacunarity = erosionLacunarity,
            erosionGain = erosionGain,
            erosionCellScale = erosionCellScale,
            erosionNormalization = erosionNormalization,
        };
    }
}
