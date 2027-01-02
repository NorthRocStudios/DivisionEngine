//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Rendering
{
    /// <summary>
    /// Transfers SDF world data to GPU for rendering.
    /// </summary>
    public struct SDFWorldDTO
    {
        // Camera Properties
        public float3 cameraOrigin; // 12b
        public float3 camForward; // 12b
        public float3 camRight; // 12b
        public float3 camUp; // 12b
        public float nearPlane; // 4b
        public float farPlane; // 4b
        public float camScreenDist; // 4b

        // Environment Properties
        public float4 skyColor; // 16b
        public float4 bottomSkyColor; // 16b
        public float4 middleSkyColor; // 16b
        public float4 topSkyColor; // 16b
        public int hdriTexMetaID; // 4b
        public int skyType; // 4b
        public float skyIntensity; // 4b
        public float ambientStrength; // 4b
        public int maxRaySteps; // 4b
        public int maxShadowRaySteps; // 4b
        public float3 mainLightDir; // 12b - precalculate main light direction

        // Procedural (physically based) sky
        public float planetRadius; // 4b
        public float atmosphereHeight; // 4b
        public float atmosphereDensity; // 4b
        public float atmosphereExposure; // 4b
        public float mieAnisotropy; // 4b
        public float sunDiscSize; // 4b
        public float sunFalloff; // 4b
        public float sunIntensity; // 4b
        public float4 sunColor; // 16b

        // Misc Properties
        public float time; // 4b
        public int enableAces; // 4b

        // Wind Properties
        public float2 windDirection; // 8b
        public float windStrength; // 4b

        // Water Properties
        /// <summary>Water surface height (world Y) used to skip entirely submerged grass when the
        /// ocean pass will overwrite its pixels; 0 when ocean is absent or culling is disabled.</summary>
        public float waterLevel; // 4b
        public int waterEnabled; // 4b
    }

    /// <summary>
    /// Transfers SDF object data to GPU for rendering.
    /// </summary>
    public struct SDFObjectDTO
    {
        // Base Properties
        public uint entityID; // 4b
        public int type; // 4b
        public float3 position; // 12b
        public float4 rotation; // 16b
        public float3 scaling; // 12b
        public float4 parameters; // 16b
        /// <summary>
        /// Bounding sphere used for early rejection during ray marching.
        /// xyz is the world-space center, w is the radius. Infinite objects
        /// (planes, terrain) use a huge radius so they are never skipped. This is the
        /// runtime culling bound only; the editor's wireframe boxes are separately derived
        /// AABBs (see HandlesShader3D.LocalBounds/WorldBounds), not these spheres.
        /// </summary>
        public float4 bounds; // 16b
        public float stepBias; // 4b
        public int terrainDataIndex; // 4b

        // Material Properties
        public int albedoTexMetaID; // 4b
        public int normalTexMetaID; // 4b
        public float normalStrength; // 4b
        public int roughTexMetaID; // 4b
        public int metalTexMetaID; // 4b
        public int emissionTexMetaID; // 4b
        /// <summary>
        /// UV transform for the triplanar texture maps: x is the uniform tiling scale
        /// (scale = 1/x is applied to every projection), y is reserved, zw is the UV offset
        /// added in texture space to albedo, normal, roughness, metallic and emissive samples.
        /// </summary>
        public float4 texTilingOffset; // 16b
        public float triplanarBlend; // 4b
        public float4 color; // 16b
        public float metallic; // 4b
        public float roughness; // 4b
        public float specular; // 4b
        public float ior; // 4b
        public float3 aoValues; // 12b - stores AO, AO Range, and AO Falloff respectively
        public float reflectance; // 4b

        // Precalculated Material Properties
        public float3 f0_reflectance; // 12b
        public float f0_dielectric; // 4b

        // Effect Properties
        public int shadowType; // 4b
        public float3 shadowDistances; // 12b
        public int2 shadowEffects; // 8b - (x = caster, y = receiver), 0/1 values
                                   // bool2 was 2 bytes in C# but 8 in HLSL, so DivisionCompute
                                   // rejects it as a structured-buffer element.
        public float4 absorptionColor; // 16b
        /// <summary>
        /// World-space distance at which <see cref="absorptionColor"/> is the transmitted
        /// color. Beer-Lambert optical depth is <c>thickness * absorptionColor.a / distance</c>.
        /// </summary>
        public float absorptionDistance; // 4b
        public int hasReflection; // 4b - must use integer type when in DTO
        public int hasRefraction; // 4b
        public int reflectionShadows; // 4b
        public float reflectRayStepFalloff; // 4b
        public int reflectionMaxBounces; // 4b
        public int refractionMaxSteps; // 4b

        // Denoising / reflection budget
        /// <summary>
        /// Per-pixel roughness above which reflection rays are replaced by a cheap
        /// environment approximation. Because it is evaluated from the roughness
        /// texture at every pixel, a textured material only traces reflections in
        /// the smoother parts of its roughness map.
        /// </summary>
        public float reflectionCutoff; // 4b

        // DSDF-instanced geometry. Only meaningful when type == 16; a DSDF object
        // evaluates the flattened instruction stream in <see cref="dsdfNodes"/> starting
        // at dsdfInstructionOffset. Its transform chains and material table are addressed
        // through dsdfChainOffset and dsdfMaterialOffset.
        public int dsdfInstructionOffset;
        public int dsdfInstructionCount;
        public int dsdfChainOffset;
        public int dsdfMaterialOffset;
        public int dsdfMaterialCount;

        // Per-ray leaf mask metadata (type 16 only).
        /// <summary>
        /// Which 32-bit word of the per-ray leaf mask holds this instance's leaf bits
        /// (0..3, assigned per frame by the render pipeline). -1 = no leaf mask for this
        /// instance (uncertified / too many instances / too many leaves).
        /// </summary>
        public int dsdfLeafWord;
        /// <summary>
        /// First leaf-bound lobe record for this instance in <c>sdfLeafBounds</c>.
        /// The renderer fills this with the program-local offset while building the DTO,
        /// then replaces it with the per-frame world-space record offset at upload time.
        /// </summary>
        public int dsdfLeafBoundOffset;
        /// <summary>Number of leaf-bound lobe records for this instance's program.</summary>
        public int dsdfLeafBoundCount;
        /// <summary>First leaf-only instruction in the compact certified-union evaluator (0 = none).</summary>
        public int dsdfUnionOffset;
        /// <summary>Number of leaf-only instructions; 0 when the program is not a certified union.</summary>
        public int dsdfUnionCount;
        /// <summary>
        /// First instruction of the material-free distance-only stream in <c>dsdfNodes</c>.
        /// The stream is the full postfix program minus its set_material instructions.
        /// Used for DSDF graphs without a certified-union leaf stream.
        /// </summary>
        public int dsdfDistanceOffset;
        /// <summary>Number of distance-only instructions; 0 = fall back to the full stream.</summary>
        public int dsdfDistanceCount;
        /// <summary>
        /// First record of the smooth-union spine stage/operand table in <c>dsdfUnionNodes</c>
        /// (see DsdfSpineBuilder). Used only by uncertified union/smooth-union roots.
        /// </summary>
        public int dsdfSpineOffset;
        /// <summary>Number of spine stages; 0 = no spine table (use the distance stream).</summary>
        public int dsdfSpineStageCount;

        /// <summary>
        /// 1 / max(scaling): the world-space distance multiplier for the ObjectSDF scale
        /// conversion, precomputed so the shader does not run a 3-way max + divide per
        /// field evaluation. 0 = unset (hand-built DTO); the shader derives it from scaling.
        /// </summary>
        public float distanceScale;

        // Conservative object-level sub-bounds for uncertified DSDF programs (see
        // DsdfSubBoundsBuilder). These are separate from the certified leaf-mask fields
        // above: off = program-local cell offset, count = cell count (0 = none). The
        // renderer replaces offset with the per-frame world-space record offset when it
        // expands the cells, mirroring dsdfLeafBoundOffset; the shader reads sdfSubMeta.
        public int dsdfSubBoundOffset;
        public int dsdfSubBoundCount;

        // Generic domain repetition components (SDFBoxRepeat / SDFRotationalRepeat).
        // Appended after every pre-existing field so the layout of old DTOs and shaders is
        // unchanged. The shader applies this to the world -> local point before evaluating
        // the object's field.
        /// <summary>
        /// Repetition mode and parameters. <c>w = 0</c>: none. <c>w = 1</c>: box
        /// repetition, <c>xyz</c> is the cell spacing. <c>w = 2</c>: rotational repetition,
        /// <c>x</c> is the copy count, <c>y</c> the ring radius and <c>z</c> the axis
        /// (0 = X, 1 = Y, 2 = Z).
        /// </summary>
        public float4 repetitionParams;

        /// <summary>
        /// Box repetition limits on <c>x</c>/<c>y</c>/<c>z</c>: total copies per axis, centred
        /// on the entity, with 0 meaning unlimited. <c>w</c> holds the pre-repetition world
        /// culling radius, which the refraction interior step still needs because
        /// <c>bounds.w</c> is widened to cover every copy. Unused for rotational repetition
        /// apart from that radius.
        /// </summary>
        public float4 repetitionLimits;

        // Self-emission. Appended after every pre-existing field so old layouts and shaders
        // stay put. DSDF materials set emissionColor from their material row; regular
        // materials leave it black and use emissionTexMetaID instead. In both cases the
        // final emitted radiance is emission * emissionStrength (0 disables emission).
        /// <summary>Emitted colour (RGB) for DSDF materials; black for regular materials.</summary>
        public float3 emissionColor;
        /// <summary>Multiplier on emission (DSDF colour and/or sampled emissive map); 0 disables.</summary>
        public float emissionStrength;
    }

    /// <summary>
    /// One two-level candidate group (B1): a conservative world sphere enclosing every
    /// member's already-inflated sdfBounds test sphere, plus the global object-index bits
    /// of its members (bit i = object i, same 128-bit layout as RayCandidateMask).
    /// sphere.w &gt; 1e7 means always include (the infinite-bound group).
    /// </summary>
    public struct SDFGroupBound
    {
        public float4 sphere;      // xyz centre, w radius
        public uint4 objectMask;   // global object-index bits, only indices < 128
    }

    /// <summary>
    /// One DSDF material row for the scene renderer. Field order and count match the
    /// HLSL struct in SDFShader3D; the three trailing floats keep the element 16-byte
    /// aligned so the CPU and GPU layouts agree.
    /// </summary>
    public struct DSDFMaterialDTO
    {
        public float4 BaseColor;
        public float4 AbsorptionColor;
        public float4 Emission;
        public float Metallic;
        public float Roughness;
        public float Specular;
        public float Ior;
        public float Transmission;
        public float AbsorptionDistance;
        public float EmissionStrength;
        public float Occlusion;
        public float NormalStrength;
        public float Pad0;
        public float Pad1;
        public float Pad2;
    }

    /// <summary>
    /// Transfers SDF light data to GPU for rendering.
    /// </summary>
    /// <remarks>
    /// Structured buffers use natural (packed) alignment, so these fields are laid out
    /// by the same rules on the CPU and in HLSL. The area-light fields are appended, so
    /// the point and directional layout is byte-identical to what it was before area
    /// lights existed. <c>--cli compute selftest</c> verifies the layout with a GPU probe.
    /// </remarks>
    public struct SDFLightDTO
    {
        /// <summary>0 = directional, 1 = point, 2 = spherical area, 3 = rectangular area.</summary>
        public int type; // 4b
        public float3 position; // 12b
        public float4 rotation; // 16b
        public float4 color; // 16b
        public float intensity; // 4b

        // Point light / spherical area light
        /// <summary>
        /// Point light reach (attenuation cutoff) or the radius of a spherical area
        /// emitter, depending on <see cref="type"/>.
        /// </summary>
        public float radius; // 4b

        // Area lights
        /// <summary>Rectangle emitter half extents (x = width/2, y = height/2).</summary>
        public float2 size; // 8b
        /// <summary>Area light attenuation cutoff distance; 0 = no cutoff.</summary>
        public float range; // 4b
        /// <summary>Minimal tangent cone accuracy (the paper's epsilon).</summary>
        public float epsilon; // 4b
        /// <summary>Samples used by the rectangle light's numerical integration.</summary>
        public int samples; // 4b
    }

    /// <summary>
    /// Metadata for a precomputed terrain heightfield.
    /// </summary>
    public struct TerrainDTO
    {
        public float3 worldMin;
        public float3 worldMax;
        public int2 resolution;   // Texels per chunk (R), excluding the 1-texel apron
        public int bufferOffset;  // Starting index of this terrain's chunk block in the height buffer
        public float heightScale; // World height of the base terrain amplitude
        public float heightOffset; // Vertical offset applied to sampled heights (world units)
        public int worldSpace;    // 1 = infinite LOD clipmap, 0 = fixed bounds
        public int terrainIndex;  // Which terrain this is
        public float size;        // Fixed terrain half extent in world units

        // --- Placement and sampling -------------------------------------------
        public float3 position;      // Terrain entity world position
        public float2 lodCenter;     // XZ anchor of the LOD clipmap (camera), relative to position
        public int levels;           // LOD level count (1 for fixed terrain)
        public int gridSize;         // Chunks per level side (1 for fixed terrain)
        public float chunkSize;      // World size of a level-0 chunk
        public int chunkStride;      // (resolution + 2): stored texels per row including apron
        public int chunkInfoOffset;  // First chunk identity record in the chunk-info buffer
        public float lodBaseRadius;  // World radius covered by level 0
        public int hasErosion;       // 0 = base noise only, 1 = erosion filter enabled
        public float normalStrength; // Terrain shading normal scale (1 = geometric)

        // --- Base height function (Rune Skovbo Johansen erosion demo values) ---
        public float frequency;         // World -> height-function domain scale
        public float heightFrequency;   // Noise cells per domain unit (3)
        public float heightAmp;         // Noise amplitude in domain space (0.125)
        public int heightOctaves;       // Base noise octaves (3)
        public float heightLacunarity;  // 2
        public float heightGain;        // 0.1
        public float erosionStrength;   // 0.22
        public float erosionGullyWeight;// 0.5
        public float erosionDetail;     // 1.5
        public float erosionScale;      // 0.15
        public int erosionOctaves;      // 5
        public float erosionLacunarity; // 2
        public float erosionGain;       // 0.5
        public float erosionCellScale;  // 0.7
        public float erosionNormalization; // 0.5
        public float4 erosionRounding;   // (ridgeRounding, creaseRounding, inputMul, octaveMul)
        public float4 erosionOnset;      // (input onset, octave onset, ridge onset, ridge octave onset)
        public float2 erosionAssumedSlope;// (assumed slope, blend)
        public float2 terrainHeightOffset;// (offset, fade-target overrides offset)

        // --- Terrain material (SDFTerrainMaterial) ----------------------------
        // The layers' textures and parameters are carried here instead of in a
        // separate buffer: there is exactly one material per terrain, and the
        // height field and its shading are always read together.

        /// <summary>1 when an authored <c>SDFTerrainMaterial</c> supplied these values,
        /// 0 when they came from the classic color palette.</summary>
        public int hasTerrainMaterial;
        public int groundAlbedoTex;   // Texture metadata indices, -1 = unassigned
        public int groundNormalTex;
        public int groundRoughTex;
        public int cliffAlbedoTex;
        public int cliffNormalTex;
        public int cliffRoughTex;
        public int snowAlbedoTex;
        public int snowNormalTex;
        public int snowRoughTex;
        public float4 groundColor;    // Tint, also the albedo fallback when the map is unassigned
        public float4 cliffColor;
        public float4 snowColor;
        /// <summary>(texture repeats per world unit, normal strength, roughness, unused)</summary>
        public float4 groundParams;
        public float4 cliffParams;
        public float4 snowParams;
        /// <summary>(steepness where cliffs start, steepness where cliffs are full, 0, 0)</summary>
        public float4 cliffMask;
        /// <summary>(altitude where snow starts, altitude where snow is full, snow slope start, snow on cliffs)</summary>
        public float4 snowMask;
        /// <summary>(macro variation amount, 1 / macro scale, cliff strata scale, 0)</summary>
        public float4 detailParams;

        // --- Terrain grass (SDFTerrainMaterial.grass*) -------------------------
        // Grass blades are generated procedurally by the shader, so only their settings
        // travel in the metadata: the blade grid and shape, the colors, the wind and the
        // placement masks.

        /// <summary>1 when the terrain grows SDF grass blades, 0 when the terrain surface is bare.</summary>
        public int grassEnabled;
        /// <summary>World units: (blade cell spacing, blade height, blade thickness, grass radius)</summary>
        public float4 grassParams;
        /// <summary>(wind tip offset as a fraction of the blade height, gust speed,
        /// world units between gusts, world units per colour variation blob)</summary>
        public float4 grassWind;
        /// <summary>Young / fresh grass color.</summary>
        public float4 grassColorA;
        /// <summary>Old / dry grass color.</summary>
        public float4 grassColorB;
        /// <summary>(fraction of grass that survives on cliffs, fraction that survives
        /// under snow, grazing-angle sheen, light at the base of a blade relative to its tip)</summary>
        public float4 grassMask;
        /// <summary>(blade translucency, clump direction share, blade thickness, blade shape:
        /// 0 = crescent, 1 = ribbon)</summary>
        public float4 grassParams2;
        /// <summary>(normal.y where grass starts thinning towards cliffs, normal.y where it is
        /// gone, 0, 0)</summary>
        public float4 grassShape;
        /// <summary>(fraction the blade height varies by over the field, world units per height
        /// variation blob, how much distant blades blend into the ground colour, 0)</summary>
        public float4 grassParams3;

        // --- Terrain generation seed ------------------------------------------
        // A seed shifts the noise domain instead of changing the noise function, so every
        // seed samples a different part of the same infinite noise field. The base height map
        // and the erosion map get independent offsets, so two seeds differ in both the
        // landscape and the drainage pattern carved into it.

        /// <summary>2D offset added to the base height noise (0,0 for seed 0).</summary>
        public float2 seedOffset;
        /// <summary>2D offset added to the erosion noise (0,0 for seed 0).</summary>
        public float2 erosionOffset;

        /// <summary>Distance from the LOD anchor where an infinite terrain starts smoothing
        /// into sea level at its outer edge. 0 never smooths.</summary>
        public float smoothStartDistance;

        // --- Height remap curves ----------------------------------------------
        // Authored 0..1 -> 0..1 curves, baked into 16-sample lookup tables (see
        // TerrainRendering.CurveLut). `enabled` is 0 for the identity ramp, so a scene
        // without curves does not even sample the tables.

        /// <summary>1 when <see cref="terrainCurve0"/>..3 remap the terrain height.</summary>
        public int terrainCurveEnabled;
        /// <summary>Terrain height curve samples 0-3 (each 1/15 apart).</summary>
        public float4 terrainCurve0;
        /// <summary>Terrain height curve samples 4-7.</summary>
        public float4 terrainCurve1;
        /// <summary>Terrain height curve samples 8-11.</summary>
        public float4 terrainCurve2;
        /// <summary>Terrain height curve samples 12-15.</summary>
        public float4 terrainCurve3;
        /// <summary>1 when <see cref="grassCurve0"/>..3 remap the grass height factor.</summary>
        public int grassCurveEnabled;
        /// <summary>Grass height curve samples 0-3.</summary>
        public float4 grassCurve0;
        /// <summary>Grass height curve samples 4-7.</summary>
        public float4 grassCurve1;
        /// <summary>Grass height curve samples 8-11.</summary>
        public float4 grassCurve2;
        /// <summary>Grass height curve samples 12-15.</summary>
        public float4 grassCurve3;

        /// <summary>Lowest terrain height in world units. A bounded terrain uses it as the
        /// bottom of its solid block, so a height curve that pushes the surface down still
        /// leaves a closed shape to march inside.</summary>
        public float heightFloor;

        // --- Terrain detail filtering (X1 footprint mips / X2 mask warp) ------
        // Appended after every existing field so all previous offsets stay put.
        // A zeroed/default struct (and every pre-existing world or test) keeps the
        // legacy path: mode 0 below means the old depth-only mip selection and the
        // unwarped, unwidened layer masks.

        /// <summary>(mode: 0 = legacy, 1 = footprint-correct per-map mips + normal fade,
        /// 2 = mode 1 + warped/widened masks; mask warp strength 0..1; mask edge widening
        /// per world unit of pixel footprint; reserved 0). Mode 0 is the default.</summary>
        public float4 detailParams2;

        // --- Runtime terrain bounds (filled by TerrainSystem each frame) ------
        // Appended so existing layouts stay put. Conservative bounds for the currently
        // resident surface, used to reject terrain early in visibility and auxiliary
        // queries. x = max surface height (local Y; includes the flat infinite fallback),
        // y = 1 when the fixed-terrain local AABB is valid, z = 1 when the height ceiling
        // is valid (bilinear, surface loaded), w = 1 when grass is enabled (disable bounds).
        public float4 boundsParams;

        // Terrain traversal bounds: x = offset into the traversal grid buffer,
        // y = grid resolution (0 = traversal unavailable), z = local cell size,
        // w = conservative height margin added to each cell maximum.
        public float4 traversalParams;

        // Terrain traversal grid footprint in local XZ (xy = minimum corner, zw reserved).
        // Fixed streamed terrain uses (-size, -size); infinite terrain uses the current
        // camera-following window or clipmap footprint. The shader adds this to the
        // terrain position and scales it like any other local coordinate.
        public float4 traversalGridOrigin;

        // --- Baked micro relief (SDFTerrain.microRelief*) ----------------------
        // Appended after every existing field so previous offsets stay put. The detail
        // is evaluated inside the bake only; the raymarcher samples it from the baked
        // heightmap exactly like the base terrain and erosion.

        /// <summary>1 when the bake adds micro relief, 0 for the legacy heightfield.</summary>
        public int microReliefEnabled;
        /// <summary>Number of micro-relief octaves (1-6).</summary>
        public int microReliefOctaves;
        /// <summary>Height of the largest micro-relief features in world units at full strength.</summary>
        public float microReliefStrength;
        /// <summary>World size of the largest micro-relief features in world units.</summary>
        public float microReliefScale;

        // --- Procedural rock / snow / ground detail (SDFTerrainMaterial.rock*) -----
        // Appended after every existing field so earlier offsets stay put. All of these
        // are per-hit shading terms; none of them affect the marched terrain field.

        /// <summary>(rock detail master, strata, fracture, lichen).</summary>
        public float4 detailParams3;
        /// <summary>(moss, wetness, outcrop amount, snow patchiness).</summary>
        public float4 detailParams4;
        /// <summary>(snow aspect, snow gully fill, ground detail, tundra amount).</summary>
        public float4 detailParams5;
    }
}
