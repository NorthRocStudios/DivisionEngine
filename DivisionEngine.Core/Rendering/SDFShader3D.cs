//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering;
using DivisionEngine.Rendering.ShaderUtilities;
using DivisionEngine.Rendering.Terrain;

namespace DivisionEngine
{
    [Shader]
    public struct SDFShader3D
    {
        // Uniforms: plain fields are packed into the b0 constant buffer.

        /// <summary>Render width in pixels.</summary>
        public float width;

        /// <summary>Render height in pixels.</summary>
        public float height;

        /// <summary>Width / height.</summary>
        public float aspect;

        /// <summary>Frame counter used to decorrelate the reflection samples.</summary>
        public int frameCount;

        /// <summary>Debug visualization mode.</summary>
        public int debugMode;

        /// <summary>1 when the checkerboard half-resolution path is active.</summary>
        public int enableCheckerboard;


        /// <summary>1 when cone-traced supersampling replaces the single-sample primary trace.</summary>
        public int enableCtss;

        /// <summary>CTSS cone coverage in pixels; 1 traces a cone through the pixel corners.</summary>
        public float ctssConeCoverage;

        /// <summary>CTSS debug visualization (0 = off, 1 = samples, 2 = coverage).</summary>
        public int ctssDebug;

        /// <summary>1 to run the sub-pixel edge reconstruction pass on CTSS pixels.</summary>
        public int enableSer;

        /// <summary>
        /// Primary samples per pixel when CTSS is off. The default is the engine's
        /// normal 2x sampling; reference renders raise it to converge the stochastic
        /// reflection estimate that the denoiser is measured against.
        /// </summary>
        public int samplesPerPixel;

        /// <summary>
        /// Self-ambient-occlusion estimator: 0 = off, 1 = SDF normal samples,
        /// 2 = hemisphere ray marching. Inter-object AO is independent of this.
        /// </summary>
        public int selfAoMode;

        /// <summary>
        /// Subpixel offset applied to every primary ray this frame, in pixels. This is the
        /// temporal anti-aliasing jitter: it is (0,0) unless the camera has TAA enabled,
        /// in which case the post-process resolve undoes it when it reprojects.
        /// </summary>
        public float2 jitter;

        /// <summary>
        /// 1 when any DTO can trace a reflection ray (hasReflection != 0 and
        /// reflectionMaxBounces > 1). When 0 the CPU skipped ExecuteReflection and Execute
        /// writes the (0,0,0,1) channel value the kernel's early-out would have written.
        /// </summary>
        public int anyReflection;

        /// <summary>1 when any DTO has hasRefraction != 0; 0 means ExecuteRefraction was skipped.</summary>
        public int anyRefraction;

        /// <summary>1 when the projected cloud light-depth map has been built this frame.</summary>
        public int cloudShadowEnabled;

        /// <summary>0..1 blend of cloud-shadow transmittance applied to directional sunlight.</summary>
        public float cloudShadowStrength;

        /// <summary>Art gain on the sky-irradiance ambient (calibrated against the legacy path).</summary>
        public float skyAmbientGain;

        /// <summary>Number of two-level candidate groups; 0 = flat per-object mask scan.</summary>
        public int sdfGroupCount;

        /// <summary>Number of objects with conservative uncertified sub-bounds; 0 = skip the filter.</summary>
        public int sdfSubBoundsCount;

        /// <summary>1 when the prototype fixed-terrain hierarchical traversal is enabled.</summary>
        public int terrainTraversal;

        /// <summary>Maximum contact-search radius in metres for the ocean proximity query.</summary>
        public float oceanProximityReach;

        /// <summary>Maximum SDF search radius in metres for the ocean coastline wave field.</summary>
        public float oceanCoastReach;

        /// <summary>World-space side length in metres of the camera-following ocean coast field.</summary>
        public float oceanCoastFieldDomainM;

        /// <summary>World-space XZ minimum corner in metres of the ocean coast field.</summary>
        public float2 oceanCoastFieldOrigin;

        /// <summary>Per-axis texel resolution of the ocean coast field texture.</summary>
        public int oceanCoastFieldResolution;

       /// <summary>World/scene uniforms.</summary>
       [ShaderResource] public StructuredBuffer<SDFWorldDTO> worldData;

        /// <summary>Transmittance LUT built by AtmosphereLutsShader (RGB transmittance).</summary>
        [ShaderResource] public Texture2D<float4> atmosphereTransmittance;

        /// <summary>Multiple-scattering LUT built by AtmosphereLutsShader.</summary>
        [ShaderResource] public Texture2D<float4> atmosphereMultiScatter;

        /// <summary>Sky-view LUT built by AtmosphereLutsShader for the active camera altitude.</summary>
        [ShaderResource] public Texture2D<float4> atmosphereSkyView;

        /// <summary>32x16 diffuse sky irradiance LUT integrated from the final cloud-inclusive sky.</summary>
        [ShaderResource] public Texture2D<float4> atmosphereSkyIrradiance;

        /// <summary>256x256 top-down cloud light-depth map (R = sun transmittance).</summary>
        [ShaderResource] public Texture2D<float4> atmosphereCloudShadow;

        /// <summary>Camera-frustum aerial-perspective volume (RGB in-scatter, A opacity).</summary>
        [ShaderResource] public Texture3D<float4> atmosphereAerialPerspective;

        /// <summary>Colour target. Named outputTexture because 'texture' is reserved in HLSL.</summary>
        [ShaderResource] public RWTexture2D<float4> outputTexture;

        /// <summary>
        /// Per-pixel CTSS cone-edge coverage written by ExecuteEdge (x = 1 fully covered).
        /// Execute and ExecuteSer read it back as a UAV: DivisionCompute barriers every
        /// dispatch's used UAVs, so the SRV copy of the mask is no longer needed. Execute
        /// also writes the captured foreground's base radiance into gba for CTSS partial
        /// pixels; the ocean pass reads it as an SRV to separate the foreground coverage
        /// from the background share it replaces with water (full pixels keep gba zero).
        /// </summary>
        [ShaderResource] public RWTexture2D<float4> edgeMaskWrite;

        /// <summary>Depth (r) and world normals (gba) target.</summary>
        [ShaderResource] public RWTexture2D<float4> depthNormals;

        /// <summary>Per-pixel object ID (x = index into <see cref="sdfObjects"/>, y = entity id).</summary>
        [ShaderResource] public RWBuffer<uint2> entityIdBuffer;

        /// <summary>
        /// Per-pixel primary-surface data for the denoiser:
        /// x = roughness, y = metallic (full pixels) or the nearest non-captured geometry
        /// distance / (far-near) for CTSS partial pixels (0 = no other geometry),
        /// z = flags and ocean material bits: bit 0 reflection, bit 1 refraction, bit 2
        /// exact-path split channels, bit 3 reflection ray traced, bit 4 surface is
        /// underwater (set by the ocean pass), bits 8..23 = CTSS sky fraction encoded
        /// as 0..65535 for partial-coverage pixels, w = CTSS captured-surface fraction.
        /// </summary>
        [ShaderResource] public RWTexture2D<float4> materialBuffer;

        /// <summary>
        /// First-surface reflection radiance, separated from the base shading so the
        /// denoiser filters only the stochastic part and leaves albedo/texture detail alone.
        /// </summary>
        [ShaderResource] public RWTexture2D<float4> reflectionTexture;

        /// <summary>
        /// First-surface refracted radiance. Rough glass blurs this channel in screen
        /// space, which is what gives frosted glass without extra refraction rays.
        /// </summary>
        [ShaderResource] public RWTexture2D<float4> refractionTexture;

        /// <summary>
        /// Primary hit position (xyz, averaged over the pixel's samples) and the number of
        /// raymarch steps spent on the pixel so far (w).
        /// </summary>
        /// <remarks>
        /// The reflection and refraction kernels trace from the stored position instead of
        /// rebuilding it from the depth, which keeps their rays on the surface the primary
        /// ray actually hit. The step count in w is the budget debug mode 4 reports; it is
        /// accumulated here rather than in a separate buffer because a compute shader can
        /// only bind eight UAVs (D3D12_PS_CS_UAV_REGISTER_COUNT).
        /// </remarks>
        [ShaderResource] public RWTexture2D<float4> primaryPosition;

        /// <summary>All SDF objects in the scene.</summary>
        [ShaderResource] public StructuredBuffer<SDFObjectDTO> sdfObjects;

        /// <summary>
        /// Compact per-object bounding spheres (centre.xyz, radius), parallel to
        /// <see cref="sdfObjects"/> and in the same order. The per-ray candidate mask reads
        /// this 16-byte record instead of the full object DTO at its padded stride.
        /// </summary>
        [ShaderResource] public StructuredBuffer<float4> sdfBounds;

        /// <summary>
        /// World-space AABB lobes of the certified DSDF programs' leaves for the per-ray
        /// leaf mask (see DsdfLeafBoundsBuilder): xyz min/max and the leaf ordinal bit.
        /// </summary>
        [ShaderResource] public StructuredBuffer<DsdfLeafBound> sdfLeafBounds;

        /// <summary>
        /// Compact per-object leaf-mask metadata (parallel to <see cref="sdfObjects"/>):
        /// x = first leaf bound record, y = record count (0 = object has no leaf mask),
        /// z = leaf-mask word index (0..3), w = leaf count.
        /// </summary>
        [ShaderResource] public StructuredBuffer<int4> sdfLeafMeta;

        /// <summary>
        /// Per-object conservative sub-bounds metadata for uncertified DSDFs, parallel to
        /// <see cref="sdfObjects"/>: x = world-space offset into sdfLeafBounds, y = cell
        /// count (0 = none), z = program flags at upload, w = unused. Sub-bounds consume no
        /// leaf-mask word and never contribute leaf bits.
        /// </summary>
        [ShaderResource] public StructuredBuffer<int4> sdfSubMeta;

        /// <summary>All lights in the scene.</summary>
        [ShaderResource] public StructuredBuffer<SDFLightDTO> lights;

        /// <summary>Packed RGBA8 texture data.</summary>
        [ShaderResource] public Buffer<uint> textureData;

        /// <summary>Metadata for each texture.</summary>
        [ShaderResource] public StructuredBuffer<TextureMetadata> textureMetadata;

        /// <summary>All baked terrain heightmaps, packed (height, dHdX, dHdZ, ridge01).</summary>
        [ShaderResource] public Buffer<float4> terrainHeightData;

        /// <summary>Toroidal chunk identity records for streamed terrain quadtrees.</summary>
        [ShaderResource] public Buffer<int4> terrainChunkInfo;

        /// <summary>Max-height grid for the prototype fixed-terrain ray traversal (terrain 0).</summary>
        [ShaderResource] public Buffer<float> terrainTraversalGrid;

        /// <summary>Metadata for each terrain.</summary>
        [ShaderResource] public StructuredBuffer<TerrainDTO> terrainMetadata;

        /// <summary>Flattened DSDF postfix instructions for every instanced model.</summary>
        [ShaderResource] public StructuredBuffer<DsdfPreviewNode> dsdfNodes;

        /// <summary>DSDF domain-transform chains referenced by the instruction stream.</summary>
        [ShaderResource] public StructuredBuffer<DsdfPreviewChainOp> dsdfChains;

        /// <summary>DSDF surface materials referenced by set_material instructions.</summary>
        [ShaderResource] public StructuredBuffer<DSDFMaterialDTO> dsdfMaterials;

        /// <summary>
        /// Compact leaf-only instruction list for certified exact-union programs (see
        /// DsdfScenePrograms.Build). Used by the distance-only union evaluator.
        /// </summary>
        [ShaderResource] public StructuredBuffer<DsdfPreviewNode> dsdfUnionNodes;

        /// <summary>Two-level candidate groups read by RayCandidateMask (see SDFGroupBound).</summary>
        [ShaderResource] public StructuredBuffer<SDFGroupBound> sdfGroups;

        /// <summary>
        /// Per-pixel ocean contact query written by ExecuteOceanProximity for the shoreline
        /// composite: x = nearest unsigned SDF distance (capped at oceanProximityReach),
        /// y = closest object type, z = closest object index, w = 1 when the pixel is an
        /// adopted ocean surface (0 elsewhere). RGBA32F; allocated by the host.
        /// </summary>
        [ShaderResource] public RWTexture2D<float4> oceanProximity;

        /// <summary>
        /// World-space ocean coastline distance field written by ExecuteOceanCoastProximity:
        /// x = nearest unsigned SDF distance at the mean sea plane (capped at oceanCoastReach),
        /// y = closest object type, z = closest object index, w = 1 on evaluated texels.
        /// RGBA32F, camera-following and world anchored; sampled by the ocean wave field.
        /// </summary>
        [ShaderResource] public RWTexture2D<float4> oceanCoastField;

        // Main constants
        const float EPSILON = 0.0001f;
        const float PI = 3.141592654f;
        const float RECIPROCAL_PI = 1f / PI;
        const float MIN_TRAVERSE_DIST = 100000000.0f;

        // Hit refinement: after a ray is accepted as a hit, bisect the last step until the
        // surface crossing is pinned to this absolute tolerance (see RefineHit). Crossings
        // inside a step get the full budget; near hits only need a fraction of it.
        const float REFINE_EPSILON = 0.002f;
        const int REFINE_CROSS_STEPS = 8;
        const int REFINE_HIT_STEPS = 6;

        // Reflection constants
        const float MIN_REFLECTION_CHANCE = 0.01f;
        const float MIN_THROUGHPUT = 0.01f;
        const float REFLECTION_BIAS = 2f; // Multiplier for normal offset

        // Self-ambient-occlusion budgets. The SDF mode is a cheap normal-direction
        // probe; the ray mode spends a few short marches against the hit object only.
        const int SELF_AO_MODE_SDF = 1;
        const int SELF_AO_MODE_RAYMARCH = 2;
        const int SELF_AO_SDF_SAMPLES = 5;
        const int SELF_AO_RAY_COUNT = 6;
        const int SELF_AO_RAY_STEPS = 8;
        // Certified exact DSDF self-AO calibration: the raw SDF-sample estimator over-darkens
        // crevices on the Torii (CPU Monte-Carlo fit: occlusion gain 0.45 minimises MAE).
        const float DSDF_SELF_AO_GAIN = 0.45f;

        // Certification bits stored in SDFObjectDTO.parameters.x for type 16 (see
        // DsdfCertification on the CPU side): a hard union of exact primitive leaves
        // under isometric transforms, whose field is an exact signed distance.
        const int DSDF_FLAG_EXACT_UNION = 1;
        // The document's declared AABB is an advisory hint in the format spec; this bit is
        // only set when the CPU proved it contains the analytic union of the leaf bounds.
        const int DSDF_FLAG_BOUNDS_VERIFIED = 2;
        // Self-AO probe-safe bit (see DsdfCertification.IsSelfAoProbeSafe): a
        // conservative field whose magnitude may drive the calibrated 5-probe SDF self-AO.
        // It never licenses cone reconstruction, bounds culls or fixed-epsilon normals.
        const int DSDF_FLAG_SELF_AO_PROBE = 4;
        // Conservative object-level sub-bounds for uncertified programs. This is only a
        // visibility-cull aid; it never licenses exactness, auxiliary culls or leaf masks.
        const int DSDF_FLAG_SUB_BOUNDS = 8;

        /// <summary>
        /// materialBuffer.z bit 6: the ocean surface adopted this pixel. Used by the
        /// proximity query to skip geometry/sky and by the shore composite to identify
        /// water pixels; the SDF and SkyDetail flag masks use bits 0..5 only.
        /// </summary>
        const int OCEAN_SURFACE_FLAG = 0x40;

        /// <summary>True when the object is a certified exact-union DSDF program and its
        /// instance-level preconditions (unit step bias, uniform scale) hold too.</summary>
        private static bool DsdfIsCertified(SDFObjectDTO obj)
        {
            if (obj.type != 16 || ((int)obj.parameters.x & DSDF_FLAG_EXACT_UNION) == 0) return false;
            if (math.abs(obj.stepBias - 1f) > 0.001f) return false;
            float3 s = obj.scaling;
            float smallest = math.min(s.x, math.min(s.y, s.z));
            float largest = math.max(s.x, math.max(s.y, s.z));
            return largest <= smallest * 1.02f;
        }

        /// <summary>True when a conservative DSDF field is flagged safe for the calibrated
        /// SDF-sample self-AO probe (the same instance preconditions as DsdfIsCertified).</summary>
        private static bool DsdfIsSelfAoProbeSafe(SDFObjectDTO obj)
        {
            if (obj.type != 16 || ((int)obj.parameters.x & DSDF_FLAG_SELF_AO_PROBE) == 0) return false;
            if (math.abs(obj.stepBias - 1f) > 0.001f) return false;
            float3 s = obj.scaling;
            float smallest = math.min(s.x, math.min(s.y, s.z));
            float largest = math.max(s.x, math.max(s.y, s.z));
            return largest <= smallest * 1.02f;
        }

        /// <summary>True when a certified DSDF's declared bound also passed the containment proof.</summary>
        private static bool DsdfBoundsVerified(SDFObjectDTO obj)
        {
            return obj.type == 16 && ((int)obj.parameters.x & DSDF_FLAG_BOUNDS_VERIFIED) != 0;
        }

        /// <summary>Number of set bits in a 32-bit leaf mask word.</summary>
        private static int PopCount(uint bits)
        {
            int count = 0;
            while (bits != 0u)
            {
                bits &= bits - 1u;
                count++;
            }
            return count;
        }

        /// <summary>
        /// True when a value is neither NaN nor Inf. `value != value` is used because it
        /// survives optimisation better than a NaN-specific intrinsic.
        /// </summary>
        private static bool IsFinite(float value)
        {
            return math.abs(value) < 1e30f;
        }

        private static bool IsFinite(float3 value)
        {
            return IsFinite(value.x) && IsFinite(value.y) && IsFinite(value.z);
        }

        /// <summary>Replaces non-finite radiance with zero so it cannot poison the denoiser.</summary>
        private static float3 Sanitize(float3 value)
        {
            if (!IsFinite(value)) return new float3(0f);
            return value;
        }

        /// <summary>
        /// Sanitises and softly caps a radiance value. A single extremely bright HDRI or
        /// close point-light sample is otherwise stored as a black/white block by the
        /// firefly clamp and can spill into neighbouring pixels for several frames.
        /// </summary>
        private static float3 ClampRadiance(float3 value, float maximumLuminance)
        {
            value = Sanitize(value);
            float luminance = 0.2126f * value.x + 0.7152f * value.y + 0.0722f * value.z;
            if (luminance > maximumLuminance && luminance > 0f)
                value *= maximumLuminance / luminance;
            return value;
        }
        /// <summary>
        /// Maximum shadow-ray length passed for directional lights. Point lights pass the
        /// distance to the light instead, so their shadow rays stop at the light and do not
        /// get occluded by geometry behind it.
        /// </summary>
        const float SHADOW_RAY_UNLIMITED = 1e30f;

        #region textures

        public float4 SampleTextureBilinear(int textureId, float2 uv, float4 fallbackColor)
        {
            if (textureId < 0 || textureId >= textureMetadata.Length) return fallbackColor;
            float2 newUV = new float2(math.abs(uv.x % 1), math.abs(uv.y % 1));

            TextureMetadata meta = textureMetadata[textureId];
            float u = newUV.x * (meta.resolution.x - 1);
            float v = newUV.y * (meta.resolution.y - 1);

            int x0 = (int)u;
            int y0 = (int)v;
            int x1 = math.min(x0 + 1, meta.resolution.x - 1);
            int y1 = math.min(y0 + 1, meta.resolution.y - 1);

            float u_frac = u - x0;
            float v_frac = v - y0;

            int idx00 = meta.bufferOffset + y0 * meta.resolution.x + x0;
            int idx10 = meta.bufferOffset + y0 * meta.resolution.x + x1;
            int idx01 = meta.bufferOffset + y1 * meta.resolution.x + x0;
            int idx11 = meta.bufferOffset + y1 * meta.resolution.x + x1;

            float4 c00 = ShaderMath.UnpackRGBA(textureData[idx00]);
            float4 c10 = ShaderMath.UnpackRGBA(textureData[idx10]);
            float4 c01 = ShaderMath.UnpackRGBA(textureData[idx01]);
            float4 c11 = ShaderMath.UnpackRGBA(textureData[idx11]);

            float4 c0 = math.lerp(c00, c10, u_frac);
            float4 c1 = math.lerp(c01, c11, u_frac);
            return math.lerp(c0, c1, v_frac);
        }

        private static void GetMipInfo(TextureMetadata meta, int level, out int offset, out int2 res)
        {
            level = math.clamp(level, 0, meta.mipCount - 1);
            offset = meta.bufferOffset;
            res = meta.resolution;
            for (int i = 0; i < level; i++)
            {
                offset += res.x * res.y;
                res = new int2(math.max(1, res.x / 2), math.max(1, res.y / 2));
            }
        }

        private float4 SampleTextureBilinearMip(int textureId, float2 uv, int mipLevel, float4 fallbackColor)
        {
            if (textureId < 0 || textureId >= textureMetadata.Length) return fallbackColor;
            if (!IsFinite(uv.x) || !IsFinite(uv.y)) return fallbackColor;
            uv = new float2(math.clamp(uv.x, -1e6f, 1e6f), math.clamp(uv.y, -1e6f, 1e6f));
            TextureMetadata meta = textureMetadata[textureId];
            GetMipInfo(meta, mipLevel, out int offset, out int2 res);

            float2 newUV = new float2(math.abs(uv.x % 1), math.abs(uv.y % 1));
            float u = newUV.x * (res.x - 1);
            float v = newUV.y * (res.y - 1);

            int x0 = (int)u; int y0 = (int)v;
            int x1 = math.min(x0 + 1, res.x - 1);
            int y1 = math.min(y0 + 1, res.y - 1);
            float u_frac = u - x0; float v_frac = v - y0;

            float4 c00 = ShaderMath.UnpackRGBA(textureData[offset + y0 * res.x + x0]);
            float4 c10 = ShaderMath.UnpackRGBA(textureData[offset + y0 * res.x + x1]);
            float4 c01 = ShaderMath.UnpackRGBA(textureData[offset + y1 * res.x + x0]);
            float4 c11 = ShaderMath.UnpackRGBA(textureData[offset + y1 * res.x + x1]);

            float4 c0 = math.lerp(c00, c10, u_frac);
            float4 c1 = math.lerp(c01, c11, u_frac);
            return math.lerp(c0, c1, v_frac);
        }

        private float4 SampleTextureTrilinear(int textureId, float2 uv, float mipLevel, float4 fallbackColor)
        {
            if (textureId < 0 || textureId >= textureMetadata.Length) return fallbackColor;
            int mipCount = textureMetadata[textureId].mipCount;
            float clampedLevel = math.clamp(mipLevel, 0f, mipCount - 1);
            int level0 = (int)clampedLevel;
            int level1 = math.min(level0 + 1, mipCount - 1);
            float frac = clampedLevel - level0;

            float4 c0 = SampleTextureBilinearMip(textureId, uv, level0, fallbackColor);
            float4 c1 = SampleTextureBilinearMip(textureId, uv, level1, fallbackColor);
            return math.lerp(c0, c1, frac);
        }

        private float EstimateMipLevel(float depth, float scale, int2 textureResolution)
        {
            float texelWorldSize = math.rcp(math.max(scale, EPSILON)) / math.max(textureResolution.x, 1f);
            float pixelWorldSize = math.max(depth * worldData[0].camScreenDist / height, depth * worldData[0].camScreenDist / width);
            return math.max(0f, math.log2(math.max(pixelWorldSize / math.max(texelWorldSize, EPSILON), 1f)));
        }

        /// <summary>
        /// World-space footprint of one rendered pixel on a terrain surface: the full
        /// depth-scaled screen size (2 * depth * camScreenDist is the view height in world
        /// units), doubled horizontally while the checkerboard path renders two screen
        /// columns per dispatch column, and stretched by the grazing angle. Only evaluated
        /// when the terrain detail mode is on; mode 0 leaves the old depth-only path.
        /// </summary>
        private float TerrainFootprint(float depth, float3 geoNormal, float3 viewDir)
        {
            // One screen pixel is square in world units at this depth: the full view height
            // is 2 * depth * camScreenDist, so the footprint is that divided by height (the
            // width and aspect terms cancel). Checkerboard dispatches half the columns, so
            // one dispatch column spans two screen pixels: width * 0.5 in the horizontal
            // term, which is 2x the vertical footprint.
            float footprint = 2f * depth * worldData[0].camScreenDist / math.max(height, 1f);
            if (enableCheckerboard == 1)
                footprint *= 2f;
            float grazing = math.max(math.abs(math.dot(geoNormal, viewDir)), 0.25f);
            return footprint / grazing;
        }

        /// <summary>
        /// Fade a procedural detail of <paramref name="wavelength"/> metres as the pixel
        /// footprint grows: full detail at two texels per wavelength or finer, gone by
        /// half a texel. Keeps the per-hit strata, joints and grain from shimmering.
        /// </summary>
        private static float TerrainDetailFade(float footprint, float wavelength)
        {
            return math.saturate(1.5f - 2.0f * footprint / math.max(wavelength, 1e-3f));
        }


        /// <summary>
        /// Mip level for one terrain map, from the pixel footprint and that map's own
        /// resolution. When the detail mode is off (footprint &lt;= 0) it returns the legacy
        /// layer mip unchanged, so mode 0 is arithmetically identical to the old path.
        /// </summary>
        private float TerrainMapMip(int tex, float legacyMip, float footprint, float scale, out float texelSpan)
        {
            if (footprint <= 0f || tex < 0 || tex >= textureMetadata.Length)
            {
                texelSpan = 1f;
                return legacyMip;
            }
            texelSpan = footprint * scale * math.max(textureMetadata[tex].resolution.x, 1f);
            return math.max(0f, math.log2(math.max(texelSpan, 1f)));
        }

        /// <summary>
        /// Samples one terrain map through the terrain-detail mip path with the legacy
        /// trilinear fetch. <paramref name="texelSpan"/> is the footprint in texels used
        /// by the normal-map fade; it stays 1 when terrain detail is off.
        /// </summary>
        private float4 SampleTerrainMap(int tex, float2 uv, float legacyMip, float footprint, float scale,
            float4 fallback, out float texelSpan)
        {
            float lod = TerrainMapMip(tex, legacyMip, footprint, scale, out texelSpan);
            return SampleTextureTrilinear(tex, uv, lod, fallback);
        }

        /// <summary>
        /// Normal-map strength fade: full strength up to one texel per pixel, zero from two
        /// texels per pixel, so distant and grazing normal maps stop aliasing.
        /// </summary>
        private static float TerrainNormalFade(float texelSpan)
        {
            return math.saturate(2f - texelSpan);
        }

        /// <summary>
        /// X2 mask warp: one low-frequency noise value bends the cliff and snow transitions,
        /// and the authored smoothstep spans widen symmetrically with the pixel footprint
        /// (keeping each span's midpoint). Zero strengths leave the caller's inputs untouched,
        /// so the old weights are reproduced exactly.
        /// </summary>
        private static void TerrainWarpMasks(float warpStrength, float widenPerPixel,
            float noise, float footprint, ref float normalY, ref float altitude,
            ref float4 cliffMask, ref float4 snowMask)
        {
            float warp = noise * warpStrength;
            normalY = math.saturate(normalY + warp * 0.08f);
            altitude = math.saturate(altitude + warp * 0.10f);
            float widen = widenPerPixel * footprint;
            float cliffWiden = math.min(widen, math.max(0f, 0.5f * (cliffMask.y - cliffMask.x)));
            float snowWiden = math.min(widen, math.max(0f, 0.5f * (snowMask.y - snowMask.x)));
            cliffMask.x -= cliffWiden;
            cliffMask.y += cliffWiden;
            snowMask.x -= snowWiden;
            snowMask.y += snowWiden;
        }

        #endregion textures
        #region triplanar

        // DXC O2 lowers pow(x, constant) to log2/exp2 for most exponents instead of
        // folding it to multiplies. These small integral powers are common in the hot
        // Fresnel/sky path, and a squared-and-multiply chain is both shorter and
        // independent of the SFU. Values here are non-negative and bounded, so the
        // identity is exact up to floating-point rounding.
        private static float Square(float x) { return x * x; }
        private static float Cube(float x) { float x2 = x * x; return x2 * x; }
        private static float Fourth(float x) { float x2 = x * x; return x2 * x2; }
        private static float Fifth(float x) { float x2 = x * x; return x2 * x2 * x; }
        private static float Sixteenth(float x)
        {
            float x2 = x * x;
            float x4 = x2 * x2;
            float x8 = x4 * x4;
            return x8 * x8;
        }

        /// <summary>
        /// Blend weights for triplanar projection based on a local-space surface normal.
        /// Higher sharpness = narrower blend seams, more distinct axis-aligned faces.
        /// </summary>
        private static float3 TriplanarWeights(float3 localNormal, float sharpness)
        {
            float3 blend = math.pow(math.abs(localNormal), sharpness);
            return blend / math.max(blend.x + blend.y + blend.z, EPSILON);
        }

        private float4 SampleTriplanarMip(int textureId, float3 localPos, float3 blend, float scale,
            float2 uvOffset, float mipLevel, float4 fallback)
        {
            float4 colX = SampleTextureTrilinear(textureId, localPos.yz * scale + uvOffset, mipLevel, fallback);
            float4 colY = SampleTextureTrilinear(textureId, localPos.xz * scale + uvOffset, mipLevel, fallback);
            float4 colZ = SampleTextureTrilinear(textureId, localPos.xy * scale + uvOffset, mipLevel, fallback);
            return colX * blend.x + colY * blend.y + colZ * blend.z;
        }

        private float SampleTriplanarScalarMip(int textureId, float3 localPos, float3 blend, float scale,
            float2 uvOffset, float mipLevel, float fallback)
        {
            return SampleTriplanarMip(textureId, localPos, blend, scale, uvOffset, mipLevel, fallback * new float4(1f)).r;
        }

        /// <summary>
        /// Triplanar normal map sample with mipmapping.
        /// </summary>
        private float3 SampleNormalTriplanarMip(int textureId, float3 localPos, float3 localNormal, float3 blend,
            float scale, float2 uvOffset, float strength, float mipLevel)
        {
            if (textureId < 0) return localNormal;

            float4 flat = new float4(0.5f, 0.5f, 1f, 1f);

            // Use trilinear/mipmapped sampling for each axis
            float4 mapX = SampleTextureTrilinear(textureId, localPos.yz * scale + uvOffset, mipLevel, flat);
            float4 mapY = SampleTextureTrilinear(textureId, localPos.xz * scale + uvOffset, mipLevel, flat);
            float4 mapZ = SampleTextureTrilinear(textureId, localPos.xy * scale + uvOffset, mipLevel, flat);

            float3 tX = new float3((mapX.r * 2f - 1f) * strength, (mapX.g * 2f - 1f) * strength, mapX.b);
            float3 tY = new float3((mapY.r * 2f - 1f) * strength, (mapY.g * 2f - 1f) * strength, mapY.b);
            float3 tZ = new float3((mapZ.r * 2f - 1f) * strength, (mapZ.g * 2f - 1f) * strength, mapZ.b);

            // Keep the map's "outward" axis pointing the same way as the geometric normal
            float sx = math.sign(localNormal.x);
            float sy = math.sign(localNormal.y);
            float sz = math.sign(localNormal.z);

            // X-projection: U=localY, V=localZ, tangent-Z = localX
            float3 nX = new float3(tX.z * sx, tX.x, tX.y);
            // Y-projection: U=localX, V=localZ, tangent-Z = localY
            float3 nY = new float3(tY.x, tY.z * sy, tY.y);
            // Z-projection: U=localX, V=localY, tangent-Z = localZ
            float3 nZ = new float3(tZ.x, tZ.y, tZ.z * sz);

            return math.normalize(nX * blend.x + nY * blend.y + nZ * blend.z);
        }

        #endregion triplanar
        #region sdf_sampling

        // Positive modulo, used by the toroidal chunk addressing.
        private static int TerrainMod(int value, int modulus)
        {
            int r = value % modulus;
            return r < 0 ? r + modulus : r;
        }

        /// <summary>
        /// Reconstructs one terrain chunk's surface from its texel patch with bilinear
        /// height and exact bilinear-patch slopes. Shared by the fixed-terrain fast path
        /// and the streamed LOD loop, so both perform exactly the same arithmetic in the
        /// same order.
        /// </summary>
        private float4 SampleTerrainInterp(TerrainDTO meta, float2 texel, int texelBase,
            float texelWorldSize, float fade, int stride, int resolution, out int found)
        {
            found = 1;
            int x0 = (int)math.floor(texel.x);
            int z0 = (int)math.floor(texel.y);
            if (x0 < 0) x0 = 0;
            if (z0 < 0) z0 = 0;
            if (x0 > stride - 2) x0 = stride - 2;
            if (z0 > stride - 2) z0 = stride - 2;
            int x1 = x0 + 1;
            int z1 = z0 + 1;
            float fx = texel.x - x0;
            float fz = texel.y - z0;

            float4 c00 = terrainHeightData[texelBase + z0 * stride + x0];
            float4 c10 = terrainHeightData[texelBase + z0 * stride + x1];
            float4 c01 = terrainHeightData[texelBase + z1 * stride + x0];
            float4 c11 = terrainHeightData[texelBase + z1 * stride + x1];
            float4 bilinear = TerrainRendering.BilinearTerrain4(c00, c10, c01, c11, fx, fz,
                texelWorldSize, texelWorldSize);
            bilinear.x *= fade;
            bilinear.y *= fade;
            bilinear.z *= fade;
            return bilinear;
        }

        /// <summary>
        /// Samples the terrain at a position relative to the terrain origin. Walks
        /// the quadtree from the camera-distance LOD down to coarser levels until a
        /// streamed chunk is found, then reconstructs the surface with bilinear
        /// filtering. Outside every loaded chunk an infinite terrain
        /// falls back to the cheap procedural base height, so it is never empty.
        /// </summary>
        /// <returns>(height, dHdX, dHdZ, ridge01); <paramref name="found"/> is 0 when
        /// a bounded terrain has no surface at this position.</returns>
        private float4 SampleTerrainData(TerrainDTO meta, float2 localXZ, out int found)
        {
            found = 0;
            int stride = meta.chunkStride;
            int resolution = meta.resolution.x;

            // Fixed terrains have one chunk at slot 0 (anchor at -size, the only grid cell
            // is (0,0)) and a single LOD level, so the quadtree walk is dead work: go
            // straight to the same texel reconstruction the loop would use. The metadata
            // shape is guarded so a hand-built or future fixed-terrain variant still takes
            // the general loop.
            if (meta.worldSpace == 0 && meta.levels == 1 && meta.gridSize == 1)
            {
                float size = meta.size;
                if (localXZ.x < -size || localXZ.x >= size ||
                    localXZ.y < -size || localXZ.y >= size)
                    return new float4(0f, 0f, 0f, 0f);
                int4 fixedInfo = terrainChunkInfo[meta.chunkInfoOffset];
                if (fixedInfo.z == 0 || fixedInfo.x != 0 || fixedInfo.y != 0)
                    return new float4(0f, 0f, 0f, 0f);
                float2 fixedTexel = (localXZ + new float2(size, size)) / meta.chunkSize
                    * (resolution - 1) + 1.0f;
                float fixedTexelWorldSize = meta.chunkSize / math.max(resolution - 1, 1.0f);
                return SampleTerrainInterp(meta, fixedTexel, meta.bufferOffset,
                    fixedTexelWorldSize, 1f, stride, resolution, out found);
            }
            int gridSize = meta.gridSize;
            int gridArea = gridSize * gridSize;
            int gridHalf = gridSize / 2;
            float2 anchor = meta.worldSpace == 1
                ? new float2(0f, 0f)
                : new float2(-meta.size, -meta.size);
            // Bias the LOD by the camera's height above the terrain: an aerial
            // camera views the ground at a distance far larger than its XZ offset.
            float cameraDistance = math.length(localXZ - meta.lodCenter)
                + math.max(meta.worldMin.x, 0f) * 0.7f;

            // Both the infinite clipmap and a bounded quadtree terrain use several LOD
            // levels; only the legacy single-heightmap fixed terrain (levels == 1) starts
            // directly at level 0.
            int startLevel = meta.levels > 1
                ? TerrainRendering.LodLevel(cameraDistance, meta.lodBaseRadius, meta.levels)
                : 0;

            for (int level = startLevel; level < meta.levels; level++)
            {
                float levelSize = meta.chunkSize * (1 << level);
                int chunkX = (int)math.floor((localXZ.x - anchor.x) / levelSize);
                int chunkZ = (int)math.floor((localXZ.y - anchor.y) / levelSize);
                int cameraChunkX = (int)math.floor((meta.lodCenter.x - anchor.x) / levelSize);
                int cameraChunkZ = (int)math.floor((meta.lodCenter.y - anchor.y) / levelSize);

                if (chunkX < cameraChunkX - gridHalf || chunkX > cameraChunkX + gridHalf) continue;
                if (chunkZ < cameraChunkZ - gridHalf || chunkZ > cameraChunkZ + gridHalf) continue;

                int slot = level * gridArea + TerrainMod(chunkZ, gridSize) * gridSize + TerrainMod(chunkX, gridSize);
                int4 info = terrainChunkInfo[meta.chunkInfoOffset + slot];
                if (info.z == 0 || info.x != chunkX || info.y != chunkZ) continue;

                float2 chunkOrigin = anchor + new float2(chunkX, chunkZ) * levelSize;
                float2 texel = (localXZ - chunkOrigin) / levelSize * (resolution - 1) + 1.0f;
                int texelBase = meta.bufferOffset + slot * stride * stride;
                float texelWorldSize = levelSize / math.max(resolution - 1, 1.0f);

                // Fade the outermost ring to sea level so the clipmap does not end
                // in a visible cliff. This is deliberately cheap: adding the
                // procedural base height here would duplicate the whole FBM (three
                // noise octaves) at every terrain sample in the raymarcher. Without it
                // the loaded clipmap would end at a raw height-map cliff.
                //
                // Where the fade starts is a material setting (0 = never): with large
                // mountains the default outer-ring fade flattens them too close to the
                // camera, so the terrain can keep its full silhouette all the way to the
                // streamed edge.
                float fade = 1.0f;
                if (meta.worldSpace == 1 && meta.smoothStartDistance > 0f)
                {
                    float maxRadius = meta.lodBaseRadius * (1 << (meta.levels - 1));
                    float fadeStart = math.min(meta.smoothStartDistance, maxRadius);
                    fade = math.saturate((maxRadius - cameraDistance) / math.max(maxRadius - fadeStart, 1e-3f));
                }

                return SampleTerrainInterp(meta, texel, texelBase, texelWorldSize,
                    fade, stride, resolution, out found);
            }

            // No streamed chunk: bounded terrains end here.
            if (meta.worldSpace == 0)
            {
                found = 0;
                return new float4(0f, 0f, 0f, 0f);
            }

            // Infinite terrain without a loaded chunk: a flat sea-level plane keeps
            // the world solid while the quadtree streams in. (Evaluating the base
            // FBM here would inline the whole noise function into every terrain
            // sample of the raymarcher and dominate shader compile time.)
            found = 1;
            return new float4(0f, 0f, 0f, 0.5f);
        }

        /// <summary>
        /// Distance from a point to one object's surface.
        /// </summary>
        /// <param name="pt">World position to evaluate</param>
        /// <param name="obj">Object to evaluate</param>
        /// <remarks>
        /// Domain repetition is applied to the local point before the shape is evaluated:
        /// the point is wrapped into the nearest repetition cell (box) or angular sector
        /// (rotational), so the field is still evaluated once per sample. The fold is a
        /// rigid transform of the query point, so the distance stays exact while the shape
        /// fits inside its cell/sector.
        /// </remarks>
        /// <param name="grass">1 to include the terrain's grass blades. Only the raymarched
        /// paths pass 1: shadow, AO and normal sampling keep the bare terrain, which is both
        /// correct (a blade should not occlude itself in the AO probe) and much cheaper,
        /// because the blade field is then inlined into one march loop instead of every
        /// sampling site.</param>
        private float ObjectSDF(float3 pt, SDFObjectDTO obj, int grass, uint leafMask)
        {
            float3 curPoint = pt - obj.position;
            // obj.rotation is local->world, so the world->local transform is its inverse.
            curPoint = ShaderMath.InverseRotateVector(curPoint, obj.rotation);
            curPoint *= obj.scaling;
            curPoint = ApplyDomainRepetition(curPoint, obj);

            // 1 / max(scaling) is precomputed in the DTO (distanceScale). 0 = unset
            // (hand-built DTO), so derive it once here and keep the old arithmetic.
            float distanceScale = obj.distanceScale;
            if (distanceScale <= 0f)
                distanceScale = 1f / math.max(math.max(obj.scaling.x,
                    math.max(obj.scaling.y, obj.scaling.z)), EPSILON);

            if (obj.type == 9) // Terrain heightfield
            {
                if (obj.terrainDataIndex < 0 || obj.terrainDataIndex >= terrainMetadata.Length)
                    return 1e8f;

                TerrainDTO meta = terrainMetadata[obj.terrainDataIndex];

                // Fixed terrains are a heightfield clipped to a square prism. Outside
                // the square the heightfield lookup would miss the chunk entirely, so
                // the sample point is clamped to the edge and the XZ rectangle
                // distance supplies the solid's exterior distance.
                float2 sampleXZ = curPoint.xz;
                float2 outside = new float2(0f, 0f);
                if (meta.worldSpace == 0)
                {
                    float limit = math.max(meta.size - 0.01f, 0f);
                    sampleXZ = new float2(math.clamp(curPoint.x, -limit, limit),
                        math.clamp(curPoint.z, -limit, limit));
                    outside = math.abs(curPoint.xz) - new float2(meta.size, meta.size);
                }

                float4 terrainSample = SampleTerrainData(meta, sampleXZ, out int found);
                if (found == 0) return 1e8f;

                float distance = TerrainRendering.HeightfieldDistance(curPoint.y, terrainSample);

                // Grass blades only exist on the height field itself: a bounded terrain
                // must not grow them over the air beside its cut walls.
                bool overSurface = meta.worldSpace == 1 || (outside.x < -0.5f && outside.y < -0.5f);
                // Only the raymarched paths (grass == 1) include the blade field; shadow,
                // AO and normal probes keep the bare terrain.
                if (grass == 1 && meta.grassEnabled == 1 && overSurface)
                {
                    // World height of the height-field surface below this sample and the
                    // largest world scale of the terrain, so the grass band can be culled
                    // when the ocean pass will overwrite the blades anyway.
                    float3 terrainSurfaceWorld = obj.position + ShaderMath.RotateVector(
                        new float3(0f, terrainSample.x, 0f) / obj.scaling, obj.rotation);
                    float bladeWorldScale = math.max(obj.scaling.x,
                        math.max(obj.scaling.y, obj.scaling.z));
                    distance = math.min(distance, TerrainGrassDistance(meta, pt, curPoint,
                        terrainSample, terrainSurfaceWorld.y, bladeWorldScale));
                }

                if (meta.worldSpace == 0)
                {
                    distance = math.max(distance, math.max(outside.x, outside.y));
                    // Close the slab at the bottom so a bounded terrain reads as a
                    // floating block instead of an infinitely deep curtain.
                    distance = math.max(distance, meta.heightFloor - curPoint.y);
                }

                // curPoint was scaled into local space, so convert the local distance
                // back to world units conservatively before the raymarch can step with it.
                return distance * distanceScale;
            }
            else if (obj.type == 16) // DSDF graph
            {
                float dist;
                if (obj.dsdfUnionCount > 0)
                {
                    // Certified exact-union program: its distance is the minimum of the
                    // leaf distances, so skip the stack machine / union ops / materials.
                    dist = DsdfUnionField(curPoint.x, curPoint.y, curPoint.z,
                        obj.dsdfUnionOffset, obj.dsdfUnionCount, obj.dsdfChainOffset, leafMask);
                }
                else if (obj.dsdfSpineStageCount > 0 && leafMask == 0xFFFFFFFFu)
                {
                    // Uncertified union / smooth-union root: evaluate its compiled stage table
                    // (see DsdfSpineBuilder). Materials still resolve via ResolveDsdfMaterial.
                    dist = DsdfSpineField(curPoint.x, curPoint.y, curPoint.z,
                        obj.dsdfSpineOffset, obj.dsdfSpineStageCount, obj.dsdfChainOffset);
                }
                else
                {
                    // Uncertified graph: run its material-free postfix stream. Every generated
                    // program builds one, so the full interpreter is only needed for material
                    // resolution at hit shading (ResolveDsdfMaterial).
                    dist = DsdfDistanceField(curPoint.x, curPoint.y, curPoint.z,
                        obj.dsdfDistanceOffset, obj.dsdfDistanceCount,
                        obj.dsdfChainOffset, leafMask);
                }
                return dist * distanceScale * obj.stepBias;
            }
            else
            {
                // curPoint is in local space. The true world distance is the local
                // distance divided by the applied local scale, not multiplied by it:
                // multiplying made scaled-down objects return distances that were too
                // large and let the ray march step through their surfaces.
                float dist = EvaluatePrimitiveDistanceFast(obj.type, obj.parameters, curPoint)
                    * distanceScale;
                return dist * obj.stepBias;
            }
        }

        /// <summary>
        /// Applies the entity's domain repetition to one local-space point. Box mode
        /// wraps each axis into a centred cell (or the nearest cell of a centred limited
        /// grid); rotational mode rotates the point into the nearest angular sector around
        /// the chosen axis and applies the ring offset. Outlined so the trig-heavy fold
        /// exists once in the DXIL instead of at every inlined ObjectSDF call site.
        /// </summary>
        private float3 ApplyDomainRepetition(float3 p, SDFObjectDTO obj)
        {
            if (obj.repetitionParams.w < 0.5f) return p;
            float ox;
            float oy;
            float oz;
            FoldDomainRepetition(p.x, p.y, p.z, obj.repetitionParams.w,
                obj.repetitionParams.x, obj.repetitionParams.y, obj.repetitionParams.z,
                obj.repetitionLimits.x, obj.repetitionLimits.y, obj.repetitionLimits.z,
                out ox, out oy, out oz);
            return new float3(ox, oy, oz);
        }

        /// <summary>
        /// Scalar-ABI domain repetition fold (see <see cref="ApplyDomainRepetition"/>).
        /// Box mode: params = (spacing.xyz, 1), limits = (total copies.xyz, unused).
        /// Rotational mode: params = (count, radius, axis, 2), axis 0 = X, 1 = Y, 2 = Z.
        /// </summary>
        [NoInline]
        private void FoldDomainRepetition(float px, float py, float pz,
            float mode, float a0, float a1, float a2,
            float b0, float b1, float b2,
            out float ox, out float oy, out float oz)
        {
            float3 p = new float3(px, py, pz);
            if (mode < 1.5f)
            {
                // Box / uniform repetition: centred cells. A count N > 0 places N copies
                // symmetrically around the origin (odd N keeps one at the origin, even N
                // straddles it by half a cell). Count 0 is unlimited.
                if (a0 > 0f)
                {
                    float t = p.x / a0;
                    float k;
                    if (b0 > 0.5f)
                    {
                        float offset = (b0 - 1f) * 0.5f;
                        k = math.clamp(math.floor(t + offset + 0.5f), 0f, b0 - 1f) - offset;
                    }
                    else k = math.floor(t + 0.5f);
                    p.x -= a0 * k;
                }
                if (a1 > 0f)
                {
                    float t = p.y / a1;
                    float k;
                    if (b1 > 0.5f)
                    {
                        float offset = (b1 - 1f) * 0.5f;
                        k = math.clamp(math.floor(t + offset + 0.5f), 0f, b1 - 1f) - offset;
                    }
                    else k = math.floor(t + 0.5f);
                    p.y -= a1 * k;
                }
                if (a2 > 0f)
                {
                    float t = p.z / a2;
                    float k;
                    if (b2 > 0.5f)
                    {
                        float offset = (b2 - 1f) * 0.5f;
                        k = math.clamp(math.floor(t + offset + 0.5f), 0f, b2 - 1f) - offset;
                    }
                    else k = math.floor(t + 0.5f);
                    p.z -= a2 * k;
                }
            }
            else
            {
                float count = math.max(a0, 1f);
                float radius = math.max(a1, 0f);
                float step = 6.28318530718f / count;
                if ((int)a2 == 0)
                {
                    float ang = math.floor(math.atan2(p.z, p.y) / step + 0.5f) * step;
                    float c = math.cos(ang);
                    float s = math.sin(ang);
                    p = new float3(p.x, c * p.y + s * p.z, -s * p.y + c * p.z);
                    p.y -= radius;
                }
                else if ((int)a2 == 2)
                {
                    float ang = math.floor(math.atan2(p.y, p.x) / step + 0.5f) * step;
                    float c = math.cos(ang);
                    float s = math.sin(ang);
                    p = new float3(c * p.x + s * p.y, -s * p.x + c * p.y, p.z);
                    p.x -= radius;
                }
                else
                {
                    float ang = math.floor(math.atan2(p.z, p.x) / step + 0.5f) * step;
                    float c = math.cos(ang);
                    float s = math.sin(ang);
                    p = new float3(c * p.x + s * p.z, p.y, -s * p.x + c * p.z);
                    p.x -= radius;
                }
            }
            ox = p.x;
            oy = p.y;
            oz = p.z;
        }

        /// <summary>
        /// Distance from a point near a terrain to that terrain's grass blades.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The reference shader's guard band is what makes this affordable: above the band
        /// the function returns the distance to the top of the band (a lower bound on the
        /// distance to any blade), so open terrain and sky never evaluate the field. Below
        /// the surface it returns a huge value, because the terrain's own (negative)
        /// distance already dominates there.
        /// </para>
        /// <para>
        /// Inside the band the blades are placed from the local height sample, which is the
        /// reference's "assume all neighbours share the same terrain height" hack: it saves
        /// one height-field sample per blade cell, and the terrain's height varies far less
        /// than the blade cell size.
        /// </para>
        /// </remarks>
        /// <param name="meta">Terrain metadata (grass settings and masks)</param>
        /// <param name="worldPos">Sample position in world space (for the distance fade)</param>
        /// <param name="localPos">Sample position in terrain-local space</param>
        /// <param name="terrainSample">The terrain height-field sample at that position</param>
        private float TerrainGrassDistance(TerrainDTO meta, float3 worldPos, float3 localPos,
            float4 terrainSample, float surfaceWorldY, float bladeWorldScale)
        {
            // The radius fade is the cheapest and most general cull: beyond grassRadius the
            // blade height is zero, so no blade exists at any height and every sample can skip
            // the density, height-variation noise and band math below. This matters because the
            // raymarcher evaluates this helper for every sample above a grass-enabled terrain,
            // including distant shots where no blade is visible at all.
            float distanceFade = GrassDistanceFade(meta, worldPos);
            if (distanceFade <= 0f) return 1e6f;

            float heightAbove = localPos.y - terrainSample.x;

            // Conservative height bounds: HeightFactorCurved never exceeds 1 + variation (the
            // curve only remaps a 0..1 input, so its LUT range bounds the multiplier). Using the
            // maximum keeps the band guard below valid before the height noise is evaluated.
            float heightVariation = meta.grassParams3.x;
            float maxHeightFactor = 1f + heightVariation;
            if (meta.grassCurveEnabled == 1)
            {
                float maxCurve = math.max(math.max(meta.grassCurve0.x, meta.grassCurve0.y),
                    math.max(meta.grassCurve0.z, meta.grassCurve0.w));
                maxCurve = math.max(maxCurve, math.max(math.max(meta.grassCurve1.x, meta.grassCurve1.y),
                    math.max(meta.grassCurve1.z, meta.grassCurve1.w)));
                maxCurve = math.max(maxCurve, math.max(math.max(meta.grassCurve2.x, meta.grassCurve2.y),
                    math.max(meta.grassCurve2.z, meta.grassCurve2.w)));
                maxCurve = math.max(maxCurve, math.max(math.max(meta.grassCurve3.x, meta.grassCurve3.y),
                    math.max(meta.grassCurve3.z, meta.grassCurve3.w)));
                maxHeightFactor = math.max(1f + heightVariation * (maxCurve * 2f - 1f),
                    TerrainGrass.MinHeightFactor);
            }
            float maxMaterialHeight = meta.grassParams.y * maxHeightFactor;
            if (heightAbove < -maxMaterialHeight) return 1e6f;

            // No blades here at all (bare layer): return "nothing" before touching the band so
            // terrain that has no grass marches exactly as it did before the feature existed.
            float density = GrassDensity(meta, terrainSample);
            if (density <= 0.001f) return 1e6f;

            float maxBladeTop = maxMaterialHeight * TerrainGrass.BandTopScale;
            if (heightAbove > maxBladeTop + maxMaterialHeight * TerrainGrass.BandMarginScale)
                return heightAbove - maxBladeTop;

            // The noise height variation scales the guard band exactly like it scales the
            // blades. The multiplier is constant over a blade cell, so the band still covers
            // every blade the field can find from this sample.
            float2 localXZ = new float2(localPos.x, localPos.z);
            float heightFactor = GrassHeightFactor(meta, localXZ);
            float materialHeight = meta.grassParams.y * heightFactor;
            float bladeTop = materialHeight * TerrainGrass.BandTopScale;

            // When the ocean pass will overwrite these pixels, skip blades that cannot break
            // the water surface: they cannot contribute to the final image, and the ocean
            // snapshots only need the water depth, not the submerged grass colour.
            if (worldData[0].waterEnabled != 0 &&
                surfaceWorldY + bladeTop * bladeWorldScale <= worldData[0].waterLevel)
                return 1e6f;

            // Above the band: the nearest blade is at least this far away, so stepping by it
            // can never tunnel through a blade.
            if (heightAbove > bladeTop + materialHeight * TerrainGrass.BandMarginScale)
                return heightAbove - bladeTop;

            // Below the surface no blade is within one blade height of the sample.
            if (heightAbove < -materialHeight) return 1e6f;

            float bladeHeight = GrassBladeHeight(meta, density, distanceFade, heightFactor);
            if (bladeHeight < TerrainGrass.MinBladeHeight) return 1e6f;

            float3 wind = GrassWind(meta, localPos, bladeHeight);
            return GrassFieldDistance(localPos.x, localPos.y, localPos.z, terrainSample.x,
                meta.grassParams.x, bladeHeight, meta.grassParams.z, meta.grassParams2.z,
                meta.grassParams2.y, (int)meta.grassParams2.w, wind.x, wind.y, wind.z);
        }

        /// <summary>
        /// Scalar-ABI wrapper around <see cref="TerrainGrass.FieldDistance"/>. The blade field
        /// is large and sits inside the inlined ObjectSDF closure at 29-32 call sites per big
        /// kernel; outlining it keeps one copy per kernel and is only entered inside the grass
        /// band (the band/water/density guards live in the caller).
        /// </summary>
        [NoInline]
        private static float GrassFieldDistance(float px, float py, float pz, float groundY,
            float spacing, float bladeHeight, float bladeWidth, float bladeThickness,
            float clumpTurn, int bladeKind, float wx, float wy, float wz)
        {
            return TerrainGrass.FieldDistance(new float3(px, py, pz), groundY, spacing,
                bladeHeight, bladeWidth, bladeThickness, clumpTurn, bladeKind,
                new float3(wx, wy, wz));
        }

        /// <summary>
        /// Scalar-ABI wrapper around <see cref="TerrainGrass.FieldInfo"/> for grass shading.
        /// Returns (distance, facing x, facing y, unused) through scalar outs; called only when
        /// a shaded terrain sample is inside the grass band.
        /// </summary>
        [NoInline]
        private static void GrassFieldInfo(float px, float py, float pz, float groundY,
            float spacing, float bladeHeight, float bladeWidth, float bladeThickness,
            float clumpTurn, int bladeKind, float wx, float wy, float wz,
            out float ox, out float oy, out float oz, out float ow)
        {
            float4 info = TerrainGrass.FieldInfo(new float3(px, py, pz), groundY, spacing,
                bladeHeight, bladeWidth, bladeThickness, clumpTurn, bladeKind,
                new float3(wx, wy, wz));
            ox = info.x;
            oy = info.y;
            oz = info.z;
            ow = info.w;
        }

        /// <summary>
        /// Fraction of the ground that grows grass at a terrain sample: the material's
        /// grass placement weight after the layer masks and the camera-distance fade.
        /// </summary>
        /// <param name="meta">Terrain metadata</param>
        /// <param name="terrainSample">The terrain height-field sample</param>
        private static float GrassDensity(TerrainDTO meta, float4 terrainSample)
        {
            float2 slope = new float2(terrainSample.y, terrainSample.z);
            float normalY = 1.0f / math.sqrt(1.0f + math.dot(slope, slope));
            float altitude = TerrainRendering.TerrainAltitude(terrainSample.x, meta.heightScale);
            float3 weights = TerrainRendering.TerrainLayerWeights(
                normalY, altitude, meta.cliffMask, meta.snowMask);
            return TerrainGrass.Density(weights, normalY, meta.grassMask.x, meta.grassMask.y,
                meta.grassShape.x, meta.grassShape.y);
        }

        /// <summary>
        /// Noise height multiplier of the blade field at a terrain-local position: 1 is the
        /// material's blade height, lower/higher in the shorter/taller stretches of the field.
        /// </summary>
        /// <param name="meta">Terrain metadata</param>
        /// <param name="localXZ">Sample position in terrain-local space</param>
        private static float GrassHeightFactor(TerrainDTO meta, float2 localXZ)
        {
            return TerrainGrass.HeightFactorCurved(localXZ, meta.grassParams3.y,
                meta.grassParams3.x, meta.grassCurve0, meta.grassCurve1,
                meta.grassCurve2, meta.grassCurve3, meta.grassCurveEnabled);
        }

        /// <summary>
        /// Distance fade of the field at a world position: 1 inside the radius, 0 at
        /// <c>grassRadius</c> and beyond.
        /// </summary>
        /// <param name="meta">Terrain metadata</param>
        /// <param name="worldPos">Sample position in world space</param>
        private float GrassDistanceFade(TerrainDTO meta, float3 worldPos)
        {
            float radius = meta.grassParams.w;
            if (radius <= 0f) return 1f;
            return TerrainGrass.RadiusFade(math.length(worldPos - worldData[0].cameraOrigin), radius);
        }

        /// <summary>
        /// Blade height at a terrain sample, in world units: the material's blade height scaled
        /// by the grass density, the distance fade and the noise height variation.
        /// </summary>
        /// <param name="meta">Terrain metadata</param>
        /// <param name="density">Grass density at the sample, before the distance fade</param>
        /// <param name="distanceFade">Distance fade at the sample</param>
        /// <param name="heightFactor">Noise height variation at the sample</param>
        private static float GrassBladeHeight(TerrainDTO meta, float density, float distanceFade,
            float heightFactor)
        {
            return meta.grassParams.y * density * distanceFade * heightFactor;
        }

        /// <summary>
        /// Horizontal wind offset of the blade tips at a terrain-local position. The world
        /// environment supplies the direction (so grass and clouds agree) and the material
        /// supplies the amplitude, speed and gust size.
        /// </summary>
        /// <param name="meta">Terrain metadata</param>
        /// <param name="localPos">Sample position in terrain-local space</param>
        /// <param name="bladeHeight">Blade height at the sample, in world units</param>
        private float3 GrassWind(TerrainDTO meta, float3 localPos, float bladeHeight)
        {
            if (meta.grassWind.x <= 0f) return new float3(0f, 0f, 0f);

            float2 direction = worldData[0].windDirection;
            float directionLength = math.length(direction);
            direction = directionLength > 1e-4f ? direction / directionLength : new float2(0.8f, 0.6f);

            return TerrainGrass.WindOffset(localPos.xz, worldData[0].time, direction,
                meta.grassWind.x, meta.grassWind.y, meta.grassWind.z, bladeHeight);
        }

        /// <summary>
        /// Single dispatch for a primitive's own local-space distance, excluding terrain.
        /// Takes only what it needs (type + one float4), not the full DTO, to keep
        /// per-call codegen light - this gets called multiple times per normal.
        /// </summary>
        private static float EvaluatePrimitiveDistanceFast(int type, float4 parameters, float3 localPt)
        {
            if (type == 0) return SDFPrimitives.Sphere(localPt, parameters.x);
            else if (type == 1) return SDFPrimitives.Box(localPt, parameters.xyz);
            else if (type == 2) return SDFPrimitives.RoundedBox(localPt, parameters.xyz, parameters.w);
            else if (type == 3) return SDFPrimitives.Torus(localPt, parameters.xy);
            else if (type == 4) return SDFPrimitives.Pyramid(localPt, parameters.x);
            else if (type == 5) return SDFPrimitives.Plane(localPt, parameters.xyz, parameters.w);
            else if (type == 6) return SDFPrimitives.Cylinder(localPt, parameters.x, parameters.y);
            else if (type == 7) return SDFPrimitives.Capsule(localPt, parameters.x, parameters.y);
            else if (type == 8) return SDFPrimitives.Cone(localPt, parameters.xy, parameters.z);
            // The fractal branch is large and inlined into every ObjectSDF copy. Keep it
            // behind one outlined call; non-fractal scenes never execute it.
            else if (type >= 10 && type <= 12) return EvaluateFractalDistance(type,
                localPt.x, localPt.y, localPt.z,
                parameters.x, parameters.y, parameters.z, parameters.w);
            else if (type == 13) return SDFPrimitives.Ellipsoid(localPt, parameters.xyz);
            else if (type == 14) return SDFPrimitives.HexPrism(localPt, parameters.x, parameters.y);
            else if (type == 15) return SDFPrimitives.Link(localPt, parameters.x, parameters.y, parameters.z);
            else return SDFPrimitives.Sphere(localPt, parameters.x);
        }

        /// <summary>
        /// Outlined fractal primitive branch (Mandelbulb, Menger sponge, Mandelbox). Scalar
        /// ABI for [NoInline]; called only when a fractal object is evaluated, so the large
        /// iteration code exists once per kernel instead of at every inlined ObjectSDF site.
        /// </summary>
        [NoInline]
        private static float EvaluateFractalDistance(int type, float px, float py, float pz,
            float p0, float p1, float p2, float p3)
        {
            float3 localPt = new float3(px, py, pz);
            if (type == 10) return SDFPrimitives.Mandelbulb(localPt,
                math.clamp(p0, 2f, 16f), (int)math.clamp(p1, 1f, 12f), math.max(p2, 1.1f));
            if (type == 11) return SDFPrimitives.MengerSponge(localPt,
                math.max(p0, 0.05f), math.max(p1, 2f), (int)math.clamp(p2, 0f, 6f));
            return SDFPrimitives.Mandelbox(localPt,
                p0, p1, p2, (int)math.clamp(p3, 1f, 16f));
        }

        /// <summary>
        /// Applies one flattened DSDF domain chain to a point. The chain holds the
        /// transform and repetition operators between the document root and one leaf.
        /// </summary>
        private float3 DsdfApplyChain(float3 source, int start, int count)
        {
            float3 p = source;
            for (int i = 0; i < count; i++)
            {
                DsdfPreviewChainOp op = dsdfChains[start + i];
                p = DsdfShader.ChainPoint(p, op.Op, op.Parameters);
            }
            return p;
        }

        /// <summary>
        /// Evaluates a flattened DSDF program at a local-space point and returns the
        /// signed distance together with the material chosen by the graph's combine rules.
        /// The stack lives in sixteen scalar register slots split over four float4s; HLSL
        /// allows reading a dynamically indexed vector but not writing one, so pushes and
        /// pops go through the explicit slot branches below.
        /// </summary>
        /// <remarks>
        /// Deliberately <c>[noinline]</c> with a scalar parameter list. Inlining this
        /// interpreter into every WorldSDF/ObjectSDF call site duplicated its stack arrays
        /// hundreds of times in the generated DXIL; the driver then compiled them into a
        /// very slow shader (the default scene pays the cost even though it has no DSDF
        /// objects). A real call with scalar parameters keeps one copy of the interpreter
        /// and DXC validation rejects vector/struct parameters on <c>[noinline]</c>
        /// functions, hence the flattened arguments.
        /// </remarks>
        [NoInline]
        private float DsdfField(float px, float py, float pz, int start, int count,
            int chainOffset, int materialOffset, uint leafMask, out int materialOut)
        {
            float3 localPoint = new float3(px, py, pz);
            float4 d0 = new float4(0f, 0f, 0f, 0f);
            float4 d1 = new float4(0f, 0f, 0f, 0f);
            float4 d2 = new float4(0f, 0f, 0f, 0f);
            float4 d3 = new float4(0f, 0f, 0f, 0f);
            float4 m0 = new float4(0f, 0f, 0f, 0f);
            float4 m1 = new float4(0f, 0f, 0f, 0f);
            float4 m2 = new float4(0f, 0f, 0f, 0f);
            float4 m3 = new float4(0f, 0f, 0f, 0f);
            int sp = 0;
            int leafOrdinal = 0;

            for (int n = 0; n < count; n++)
            {
                DsdfPreviewNode node = dsdfNodes[start + n];
                int op = node.Op;
                if ((op >= 0x0001 && op <= 0x000C) || (op >= 0x0501 && op <= 0x0503))
                {
                    int leafIndex = leafOrdinal++;
                    bool leafActive = leafMask == 0xFFFFFFFFu || leafIndex >= 32;
                    if (!leafActive) leafActive = ((leafMask >> leafIndex) & 1u) != 0u;
                    float distance;
                    if (leafActive)
                    {
                        float3 local = DsdfApplyChain(localPoint,
                            chainOffset + node.ChainStart, node.ChainCount);
                        distance = op <= 0x000C
                            ? DsdfShader.Primitive(op, local, node.Parameters)
                            : DsdfShader.Fractal(op, local, node.Parameters);
                    }
                    else
                    {
                        // Per-ray leaf mask: a leaf whose bound the ray misses cannot be
                        // part of a hard union, so its neutral contribution is +INF.
                        distance = 1e30f;
                    }
                    DsdfWriteStack(ref d0, ref d1, ref d2, ref d3,
                        ref m0, ref m1, ref m2, ref m3, sp, distance, -1f);
                    sp++;
                }
                else if (op == 0x0201 || op == 0x0202)
                {
                    sp--;
                    float b = DsdfReadDistance(d0, d1, d2, d3, sp);
                    float mb = DsdfReadMaterial(m0, m1, m2, m3, sp);
                    float a = DsdfReadDistance(d0, d1, d2, d3, sp - 1);
                    float ma = DsdfReadMaterial(m0, m1, m2, m3, sp - 1);
                    float distance = op == 0x0201 ? math.min(a, b)
                        : DsdfShader.Smin(a, b, node.Parameters.x);
                    float material = a <= b ? ma : mb;
                    DsdfWriteStack(ref d0, ref d1, ref d2, ref d3,
                        ref m0, ref m1, ref m2, ref m3, sp - 1, distance, material);
                }
                else if (op == 0x0203 || op == 0x0204)
                {
                    sp--;
                    float b = DsdfReadDistance(d0, d1, d2, d3, sp);
                    float a = DsdfReadDistance(d0, d1, d2, d3, sp - 1);
                    float ma = DsdfReadMaterial(m0, m1, m2, m3, sp - 1);
                    float distance = op == 0x0203 ? math.max(a, -b)
                        : DsdfShader.Smax(a, -b, node.Parameters.x);
                    DsdfWriteStack(ref d0, ref d1, ref d2, ref d3,
                        ref m0, ref m1, ref m2, ref m3, sp - 1, distance, ma);
                }
                else if (op == 0x0205 || op == 0x0206)
                {
                    sp--;
                    float b = DsdfReadDistance(d0, d1, d2, d3, sp);
                    float mb = DsdfReadMaterial(m0, m1, m2, m3, sp);
                    float a = DsdfReadDistance(d0, d1, d2, d3, sp - 1);
                    float ma = DsdfReadMaterial(m0, m1, m2, m3, sp - 1);
                    float distance = op == 0x0205 ? math.max(a, b)
                        : DsdfShader.Smax(a, b, node.Parameters.x);
                    float material = b > a ? mb : ma;
                    DsdfWriteStack(ref d0, ref d1, ref d2, ref d3,
                        ref m0, ref m1, ref m2, ref m3, sp - 1, distance, material);
                }
                else if (op == 0x0301 || op == 0x0302 || op == 0x0306)
                {
                    float a = DsdfReadDistance(d0, d1, d2, d3, sp - 1);
                    float ma = DsdfReadMaterial(m0, m1, m2, m3, sp - 1);
                    float distance = a;
                    if (op == 0x0301) distance = a - node.Parameters.x;
                    else if (op == 0x0302) distance = math.abs(a) - node.Parameters.x;
                    else distance = DsdfShader.Onion(a, node.Parameters);
                    DsdfWriteStack(ref d0, ref d1, ref d2, ref d3,
                        ref m0, ref m1, ref m2, ref m3, sp - 1, distance, ma);
                }
                else if (op == 0x0303)
                {
                    float a = DsdfReadDistance(d0, d1, d2, d3, sp - 1);
                    float ma = DsdfReadMaterial(m0, m1, m2, m3, sp - 1);
                    float3 local = DsdfApplyChain(localPoint,
                        chainOffset + node.ChainStart, node.ChainCount);
                    float noise = DsdfShader.Noise3(local * node.Parameters.y, (int)node.Parameters.w);
                    DsdfWriteStack(ref d0, ref d1, ref d2, ref d3,
                        ref m0, ref m1, ref m2, ref m3, sp - 1,
                        a + node.Parameters.x * noise, ma);
                }
                else if (op == 0x0307)
                {
                    float a = DsdfReadDistance(d0, d1, d2, d3, sp - 1);
                    float ma = DsdfReadMaterial(m0, m1, m2, m3, sp - 1);
                    float3 local = DsdfApplyChain(localPoint,
                        chainOffset + node.ChainStart, node.ChainCount);
                    DsdfWriteStack(ref d0, ref d1, ref d2, ref d3,
                        ref m0, ref m1, ref m2, ref m3, sp - 1,
                        DsdfShader.Slice(a, local, node.Parameters), ma);
                }
                else if (op == 0x0601)
                {
                    float a = DsdfReadDistance(d0, d1, d2, d3, sp - 1);
                    int index = (int)node.Parameters.x;
                    float material = index < 0 ? -1f : (float)(index + materialOffset);
                    DsdfWriteStack(ref d0, ref d1, ref d2, ref d3,
                        ref m0, ref m1, ref m2, ref m3, sp - 1, a, material);
                }
            }

            if (sp <= 0)
            {
                materialOut = -1;
                return 1e6f;
            }
            materialOut = (int)DsdfReadMaterial(m0, m1, m2, m3, 0);
            return DsdfReadDistance(d0, d1, d2, d3, 0);
        }

        /// <summary>
        /// Distance-only evaluator for a certified exact-union DSDF program: the hard union
        /// of exact leaf distances is simply their minimum, so the postfix stack machine,
        /// the union instructions and all set_material bookkeeping can be skipped here.
        /// Material lookup at the hit still uses the full program via ResolveDsdfMaterial.
        /// </summary>
        [NoInline]
        private float DsdfUnionField(float px, float py, float pz, int start, int count,
            int chainOffset, uint leafMask)
        {
            float3 localPoint = new float3(px, py, pz);
            float best = 1e30f;
            int leafIndex = 0;
            for (int n = 0; n < count; n++)
            {
                DsdfPreviewNode node = dsdfUnionNodes[start + n];
                bool leafActive = leafMask == 0xFFFFFFFFu || leafIndex >= 32;
                if (!leafActive) leafActive = ((leafMask >> leafIndex) & 1u) != 0u;
                leafIndex++;
                if (!leafActive) continue;
                float3 local = DsdfApplyChain(localPoint,
                    chainOffset + node.ChainStart, node.ChainCount);
                float distance = DsdfShader.Primitive(node.Op, local, node.Parameters);
                best = math.min(best, distance);
            }
            return best;
        }

        /// <summary>
        /// Distance-only evaluator for DSDF graphs without a certified-union leaf stream.
        /// It runs the material-free copy of the postfix program (see
        /// <see cref="DsdfPreviewProgram.DistanceNodes"/>): every set_material instruction is
        /// gone, so the material slots and their reads/writes disappear while the distance
        /// operations are identical to <see cref="DsdfField"/>. Material lookup at the hit
        /// still uses the full program via ResolveDsdfMaterial.
        /// </summary>
        [NoInline]
        private float DsdfDistanceField(float px, float py, float pz, int start, int count,
            int chainOffset, uint leafMask)
        {
            float3 localPoint = new float3(px, py, pz);
            float4 d0 = new float4(0f, 0f, 0f, 0f);
            float4 d1 = new float4(0f, 0f, 0f, 0f);
            float4 d2 = new float4(0f, 0f, 0f, 0f);
            float4 d3 = new float4(0f, 0f, 0f, 0f);
            int sp = 0;
            int leafOrdinal = 0;

            for (int n = 0; n < count; n++)
            {
                DsdfPreviewNode node = dsdfNodes[start + n];
                int op = node.Op;
                if ((op >= 0x0001 && op <= 0x000C) || (op >= 0x0501 && op <= 0x0503))
                {
                    int leafIndex = leafOrdinal++;
                    bool leafActive = leafMask == 0xFFFFFFFFu || leafIndex >= 32;
                    if (!leafActive) leafActive = ((leafMask >> leafIndex) & 1u) != 0u;
                    float distance;
                    if (leafActive)
                    {
                        float3 local = DsdfApplyChain(localPoint,
                            chainOffset + node.ChainStart, node.ChainCount);
                        distance = op <= 0x000C
                            ? DsdfShader.Primitive(op, local, node.Parameters)
                            : DsdfShader.Fractal(op, local, node.Parameters);
                    }
                    else
                    {
                        distance = 1e30f;
                    }
                    DsdfWriteDistance(ref d0, ref d1, ref d2, ref d3, sp, distance);
                    sp++;
                }
                else if (op == 0x0201 || op == 0x0202)
                {
                    sp--;
                    float b = DsdfReadDistance(d0, d1, d2, d3, sp);
                    float a = DsdfReadDistance(d0, d1, d2, d3, sp - 1);
                    float distance = op == 0x0201 ? math.min(a, b)
                        : DsdfShader.Smin(a, b, node.Parameters.x);
                    DsdfWriteDistance(ref d0, ref d1, ref d2, ref d3, sp - 1, distance);
                }
                else if (op == 0x0203 || op == 0x0204)
                {
                    sp--;
                    float b = DsdfReadDistance(d0, d1, d2, d3, sp);
                    float a = DsdfReadDistance(d0, d1, d2, d3, sp - 1);
                    float distance = op == 0x0203 ? math.max(a, -b)
                        : DsdfShader.Smax(a, -b, node.Parameters.x);
                    DsdfWriteDistance(ref d0, ref d1, ref d2, ref d3, sp - 1, distance);
                }
                else if (op == 0x0205 || op == 0x0206)
                {
                    sp--;
                    float b = DsdfReadDistance(d0, d1, d2, d3, sp);
                    float a = DsdfReadDistance(d0, d1, d2, d3, sp - 1);
                    float distance = op == 0x0205 ? math.max(a, b)
                        : DsdfShader.Smax(a, b, node.Parameters.x);
                    DsdfWriteDistance(ref d0, ref d1, ref d2, ref d3, sp - 1, distance);
                }
                else if (op == 0x0301 || op == 0x0302 || op == 0x0306)
                {
                    float a = DsdfReadDistance(d0, d1, d2, d3, sp - 1);
                    float distance = a;
                    if (op == 0x0301) distance = a - node.Parameters.x;
                    else if (op == 0x0302) distance = math.abs(a) - node.Parameters.x;
                    else distance = DsdfShader.Onion(a, node.Parameters);
                    DsdfWriteDistance(ref d0, ref d1, ref d2, ref d3, sp - 1, distance);
                }
                else if (op == 0x0303)
                {
                    float a = DsdfReadDistance(d0, d1, d2, d3, sp - 1);
                    float3 local = DsdfApplyChain(localPoint,
                        chainOffset + node.ChainStart, node.ChainCount);
                    float noise = DsdfShader.Noise3(local * node.Parameters.y, (int)node.Parameters.w);
                    DsdfWriteDistance(ref d0, ref d1, ref d2, ref d3, sp - 1,
                        a + node.Parameters.x * noise);
                }
                else if (op == 0x0307)
                {
                    float a = DsdfReadDistance(d0, d1, d2, d3, sp - 1);
                    float3 local = DsdfApplyChain(localPoint,
                        chainOffset + node.ChainStart, node.ChainCount);
                    DsdfWriteDistance(ref d0, ref d1, ref d2, ref d3, sp - 1,
                        DsdfShader.Slice(a, local, node.Parameters));
                }
            }

            if (sp <= 0) return 1e6f;
            return DsdfReadDistance(d0, d1, d2, d3, 0);
        }

        /// <summary>
        /// Stage/operand evaluator for uncertified union and smooth-union DSDF roots (see
        /// DsdfSpineBuilder): a stage is a min group of operands folded into the running
        /// accumulator with Smin(acc, group, k). Stage 0 has k=0 (hard min), and the smooth
        /// chain keeps the interpreter's exact left-operand order. Operands are direct leaves
        /// or a residual subtree evaluated over its distance-only stream slice (Op = -1).
        /// Material selection is untouched: ResolveDsdfMaterial still runs the full program.
        /// </summary>
        [NoInline]
        private float DsdfSpineField(float px, float py, float pz, int start, int stageCount,
            int chainOffset)
        {
            float3 localPoint = new float3(px, py, pz);
            float acc = 1e30f;
            int p = start;
            for (int s = 0; s < stageCount; s++)
            {
                DsdfPreviewNode stage = dsdfUnionNodes[p++];
                float group = 1e30f;
                int operandCount = stage.ChainCount;
                for (int j = 0; j < operandCount; j++)
                {
                    DsdfPreviewNode o = dsdfUnionNodes[p++];
                    float d;
                    if (o.Op >= 0)
                    {
                        float3 local = DsdfApplyChain(localPoint,
                            chainOffset + o.ChainStart, o.ChainCount);
                        d = o.Op <= 0x000C
                            ? DsdfShader.Primitive(o.Op, local, o.Parameters)
                            : DsdfShader.Fractal(o.Op, local, o.Parameters);
                    }
                    else
                    {
                        d = DsdfDistanceField(localPoint.x, localPoint.y, localPoint.z,
                            o.ChainStart, o.ChainCount, chainOffset, 0xFFFFFFFFu);
                    }
                    group = math.min(group, d);
                }
                acc = DsdfShader.Smin(acc, group, stage.Parameters.x);
            }
            return acc;
        }

        private static float DsdfReadDistance(float4 d0, float4 d1, float4 d2, float4 d3, int index)
        {
            if (index < 0) return 0f;
            // Read a component through explicit branches instead of d0[index]. A dynamic
            // vector index forces the compiler to spill the value to a stack array (an
            // alloca in every inlined copy of DsdfField), which made the driver compile the
            // SDF shader into very slow code even in scenes with no DSDF objects.
            float4 v;
            int local;
            if (index < 4) { v = d0; local = index; }
            else if (index < 8) { v = d1; local = index - 4; }
            else if (index < 12) { v = d2; local = index - 8; }
            else { v = d3; local = index - 12; }
            if (local == 0) return v.x;
            if (local == 1) return v.y;
            if (local == 2) return v.z;
            return v.w;
        }

        private static float DsdfReadMaterial(float4 m0, float4 m1, float4 m2, float4 m3, int index)
        {
            if (index < 0) return -1f;
            // Explicit component selection; see DsdfReadDistance.
            float4 v;
            int local;
            if (index < 4) { v = m0; local = index; }
            else if (index < 8) { v = m1; local = index - 4; }
            else if (index < 12) { v = m2; local = index - 8; }
            else { v = m3; local = index - 12; }
            if (local == 0) return v.x;
            if (local == 1) return v.y;
            if (local == 2) return v.z;
            return v.w;
        }

        private static void DsdfWriteStack(ref float4 d0, ref float4 d1, ref float4 d2, ref float4 d3,
            ref float4 m0, ref float4 m1, ref float4 m2, ref float4 m3,
            int index, float distance, float material)
        {
            if (index < 0 || index >= 16) return;
            if (index < 4)
            {
                if (index == 0) { d0.x = distance; m0.x = material; }
                else if (index == 1) { d0.y = distance; m0.y = material; }
                else if (index == 2) { d0.z = distance; m0.z = material; }
                else { d0.w = distance; m0.w = material; }
            }
            else if (index < 8)
            {
                int local = index - 4;
                if (local == 0) { d1.x = distance; m1.x = material; }
                else if (local == 1) { d1.y = distance; m1.y = material; }
                else if (local == 2) { d1.z = distance; m1.z = material; }
                else { d1.w = distance; m1.w = material; }
            }
            else if (index < 12)
            {
                int local = index - 8;
                if (local == 0) { d2.x = distance; m2.x = material; }
                else if (local == 1) { d2.y = distance; m2.y = material; }
                else if (local == 2) { d2.z = distance; m2.z = material; }
                else { d2.w = distance; m2.w = material; }
            }
            else
            {
                int local = index - 12;
                if (local == 0) { d3.x = distance; m3.x = material; }
                else if (local == 1) { d3.y = distance; m3.y = material; }
                else if (local == 2) { d3.z = distance; m3.z = material; }
                else { d3.w = distance; m3.w = material; }
            }
        }

        /// <summary>Slot write for the distance-only stack (see DsdfWriteStack).</summary>
        private static void DsdfWriteDistance(ref float4 d0, ref float4 d1, ref float4 d2,
            ref float4 d3, int index, float distance)
        {
            if (index < 0 || index >= 16) return;
            if (index < 4)
            {
                if (index == 0) d0.x = distance;
                else if (index == 1) d0.y = distance;
                else if (index == 2) d0.z = distance;
                else d0.w = distance;
            }
            else if (index < 8)
            {
                int local = index - 4;
                if (local == 0) d1.x = distance;
                else if (local == 1) d1.y = distance;
                else if (local == 2) d1.z = distance;
                else d1.w = distance;
            }
            else if (index < 12)
            {
                int local = index - 8;
                if (local == 0) d2.x = distance;
                else if (local == 1) d2.y = distance;
                else if (local == 2) d2.z = distance;
                else d2.w = distance;
            }
            else
            {
                int local = index - 12;
                if (local == 0) d3.x = distance;
                else if (local == 1) d3.y = distance;
                else if (local == 2) d3.z = distance;
                else d3.w = distance;
            }
        }

        /// <summary>
        /// Resolves the DSDF material at a hit point and returns a copy of the object with
        /// that material's surface properties. Unbound or out-of-range materials keep the
        /// entity's SDFMaterial fallback.
        /// </summary>
        private SDFObjectDTO ResolveDsdfMaterial(SDFObjectDTO sdf, float3 hitPoint)
        {
            if (sdf.type != 16) return sdf;

            float3 local = ShaderMath.WorldToLocalPoint(hitPoint, sdf.position, sdf.rotation, sdf.scaling);
            local = ApplyDomainRepetition(local, sdf);
            int materialIndex;
            DsdfField(local.x, local.y, local.z, sdf.dsdfInstructionOffset,
                sdf.dsdfInstructionCount, sdf.dsdfChainOffset, sdf.dsdfMaterialOffset,
                 0xFFFFFFFFu, out materialIndex);
            if (materialIndex < sdf.dsdfMaterialOffset ||
                materialIndex >= sdf.dsdfMaterialOffset + sdf.dsdfMaterialCount)
                return sdf;

            DSDFMaterialDTO material = dsdfMaterials[materialIndex];
            SDFObjectDTO result = sdf;
            result.color = material.BaseColor;
            result.metallic = math.clamp(material.Metallic, 0f, 1f);
            result.roughness = math.clamp(material.Roughness, 0.045f, 1f);
            float ior = math.clamp(material.Ior, 1f, 3f);
            float specular = math.clamp(material.Specular, 0f, 1f);
            float dielectric = math.min(Square((ior - 1f) / (ior + 1f)), 1f) * specular;
            result.ior = ior;
            result.specular = math.sqrt(math.max(dielectric, 0f) / 0.16f);
            result.f0_dielectric = dielectric;
            result.f0_reflectance = math.lerp(
                new float3(dielectric, dielectric, dielectric), material.BaseColor.rgb,
                new float3(result.metallic, result.metallic, result.metallic));
            result.aoValues = new float3(
                sdf.aoValues.x * math.clamp(material.Occlusion, 0f, 1f),
                sdf.aoValues.y, sdf.aoValues.z);
            // DSDF emission is carried in the DTO colour/strength pair (matching the preview's
            // Emission.rgb * EmissionStrength). The bound DSDF material replaces any fallback
            // SDFMaterial emissive map, so clear the texture id to keep the two from stacking.
            result.emissionColor = material.Emission.rgb;
            result.emissionStrength = material.EmissionStrength;
            result.emissionTexMetaID = -1;
            if (result.hasRefraction == 1 && material.Transmission > 0.001f)
            {
                result.absorptionColor = material.AbsorptionColor;
                result.absorptionDistance = math.max(material.AbsorptionDistance, 0.001f);
            }
            else
            {
                result.hasRefraction = 0;
            }
            return result;
        }

        /// <summary>
        /// Evaluates one object candidate for a masked WorldSDF scan and folds it into the
        /// running (minDistance, cullDistance, closestIndex) state. Mirrors the original
        /// WorldSDF loop body exactly (same tests, same order).
        /// </summary>
        private void EvalMaskedCandidate(int i, float3 pt, int grass,
            ref float4 state, bool transmission, uint4 leafMask)
        {
            SDFObjectDTO obj = sdfObjects[i];
            if (transmission && obj.hasRefraction == 1) return;
            float4 bounds = sdfBounds[i];
            // Terrain is the one object whose compact bound is the 1e9 sentinel. When a
            // valid fixed AABB / height ceiling exists, prove it cannot beat the current
            // closest distance and skip the whole quadtree lookup. The 0.2 slope factor in
            // TerrainLowerBound keeps this safe for the heightfield's conservative field.
            if (bounds.w > 1e7f && obj.type == 9
                && TerrainLowerBound(obj, pt, grass, out float terrainLower)
                && terrainLower > state.y) return;
            float3 offset = pt - bounds.xyz;
            float reach = bounds.w + state.y;
            bool rejected = math.dot(offset, offset) > reach * reach;
            if (rejected) return;
            float dist;
            if (obj.type == 16 && obj.dsdfLeafWord >= 0)
            {
                // Per-ray leaf mask: only the leaves whose world AABB the ray intersects.
                uint leafWord = obj.dsdfLeafWord == 0 ? leafMask.x :
                    obj.dsdfLeafWord == 1 ? leafMask.y :
                    obj.dsdfLeafWord == 2 ? leafMask.z : leafMask.w;
                // No leaf bound is hit by the whole ray segment: a hard union of those
                // leaves cannot contribute to this ray at all - skip the interpreter.
                if (leafWord == 0u) return;
                dist = ObjectSDF(pt, obj, grass, leafWord);
            }
            else
            {
                dist = ObjectSDF(pt, obj, grass, 0xFFFFFFFFu);
            }
            float absDist = math.abs(dist);
            if (absDist < state.y) state.y = absDist;
            if (absDist < state.x)
            {
                state.x = dist;
                state.z = (float)i;
            }
        }

        /// <summary>Iterates the candidates set in one 32-bit word of a per-ray mask.</summary>
        private void EvalMaskedWord(uint bits, int baseIndex, float3 pt, int grass, ref float4 state, bool transmission, uint4 leafMask)
        {
            while (bits != 0u)
            {
                int bit = (int)math.firstbitlow(bits);
                bits &= bits - 1u;
                EvalMaskedCandidate(baseIndex + bit, pt, grass, ref state,
                    transmission, leafMask);
            }
        }

        /// <summary>
        /// World-space AABB of a fixed, bilinear, unrotated, positive-uniformly scaled
        /// terrain. Returns false for every case the shader cannot bound safely (infinite
        /// terrain, grass, rotation, non-uniform scaling, missing surface).
        /// </summary>
        private bool TerrainWorldAabb(SDFObjectDTO sdf, out float3 mn, out float3 mx)
        {
            mn = new float3(0f);
            mx = new float3(0f);
            if (sdf.type != 9 || sdf.terrainDataIndex < 0 || sdf.terrainDataIndex >= terrainMetadata.Length) return false;
            TerrainDTO meta = terrainMetadata[sdf.terrainDataIndex];
            if (meta.worldSpace != 0 || meta.boundsParams.y < 0.5f || meta.boundsParams.w > 0.5f) return false;
            if (math.abs(sdf.rotation.x) + math.abs(sdf.rotation.y) + math.abs(sdf.rotation.z) > 1e-4f) return false;
            float3 s = sdf.scaling;
            if (s.x <= 0f || s.y <= 0f || s.z <= 0f) return false;
            float smallest = math.min(s.x, math.min(s.y, s.z));
            float largest = math.max(s.x, math.max(s.y, s.z));
            if (largest > smallest * 1.02f) return false;
            float3 localMin = new float3(-meta.size, meta.heightFloor, -meta.size);
            float3 localMax = new float3(meta.size, meta.boundsParams.x, meta.size);
            mn = sdf.position + localMin * s;
            mx = sdf.position + localMax * s;
            return true;
        }

        /// <summary>
        /// Conservative lower bound on a terrain object's field magnitude at <paramref name="pt"/>.
        /// The slope-scaled heightfield field can be as small as 0.2x the vertical gap above
        /// its surface, so the ceiling term carries that factor; fixed-terrain outside and
        /// bottom clearances are not slope-scaled. Returns false when the bound cannot be
        /// proven (grass in the raymarch field, rotation, non-uniform scaling).
        /// </summary>
        private bool TerrainLowerBound(SDFObjectDTO sdf, float3 pt, int grass, out float lower)
        {
            lower = 0f;
            if (sdf.type != 9 || sdf.terrainDataIndex < 0 || sdf.terrainDataIndex >= terrainMetadata.Length) return false;
            TerrainDTO meta = terrainMetadata[sdf.terrainDataIndex];
            if (meta.boundsParams.z < 0.5f || meta.boundsParams.w > 0.5f) return false;
            if (grass == 1 && meta.grassEnabled == 1) return false;
            if (math.abs(sdf.rotation.x) + math.abs(sdf.rotation.y) + math.abs(sdf.rotation.z) > 1e-4f) return false;
            float3 s = sdf.scaling;
            if (s.x <= 0f || s.y <= 0f || s.z <= 0f) return false;
            float smallest = math.min(s.x, math.min(s.y, s.z));
            float largest = math.max(s.x, math.max(s.y, s.z));
            if (largest > smallest * 1.02f) return false;
            float3 local = (pt - sdf.position) / s;
            float lb = 0f;
            float gap = local.y - meta.boundsParams.x;
            if (gap > 0f) lb = gap * 0.2f;
            if (meta.worldSpace == 0)
            {
                float2 outside = math.abs(local.xz) - new float2(meta.size, meta.size);
                lb = math.max(lb, math.max(outside.x, outside.y));
                lb = math.max(lb, meta.heightFloor - local.y);
            }
            if (lb <= 0f) return false;
            float distanceScale = sdf.distanceScale > 0f ? sdf.distanceScale
                : 1f / math.max(largest, EPSILON);
            lower = lb * distanceScale;
            return true;
        }

        /// <summary>
        /// Builds the per-ray candidate mask: bit i is set when object i can possibly contribute
        /// to the field along the ray. A finite object whose bounding sphere the ray segment
        /// [0, farT] misses can never be hit; dropping its positive distance leaves a valid
        /// smaller union for sphere tracing (the remaining field is still a conservative lower
        /// bound). Infinite objects (terrain/planes with the 1e9 sentinel bound) are always
        /// included. The tiny radial and segment padding makes the test conservative against
        /// floating-point rounding; the bounds already carry the 5% + 0.01 inflation.
        /// </summary>
        private static bool RayTouchesBoundSphere(float3 rayOrigin, float3 rayDir, float4 b, float limitT)
        {
            if (b.w > 1e7f) return true; // infinite/uncullable bound
            float radius = b.w * 1.001f + 0.01f;
            float3 oc = rayOrigin - b.xyz;
            float bdot = math.dot(oc, rayDir);
            float c = math.dot(oc, oc) - radius * radius;
            float disc = bdot * bdot - c;
            if (disc < 0f) return false;
            float root = math.sqrt(disc);
            return -bdot + root >= -0.01f && -bdot - root <= limitT;
        }

        /// <summary>Retests one 32-bit member word of a group against the object spheres.</summary>
        private uint FilterObjectWord(uint bits, int baseIndex, float3 rayOrigin, float3 rayDir, float limitT,
            bool useTerrainBounds)
        {
            uint kept = 0u;
            while (bits != 0u)
            {
                int bit = (int)math.firstbitlow(bits);
                bits &= bits - 1u;
                if (RayTouchesObjectBound(baseIndex + bit, rayOrigin, rayDir, limitT, useTerrainBounds))
                    kept |= 1u << bit;
            }
            return kept;
        }

        /// <summary>
        /// One object's visibility bound: the compact sphere for normal objects, or a
        /// conservative terrain AABB when the terrain has valid fixed bounds. A terrain that
        /// the ray segment misses can be dropped from the candidate mask exactly like any
        /// finite primitive.
        /// </summary>
        private bool RayTouchesObjectBound(int index, float3 rayOrigin, float3 rayDir, float limitT,
            bool useTerrainBounds)
        {
            if (useTerrainBounds && sdfBounds[index].w > 1e7f)
            {
                SDFObjectDTO sdf = sdfObjects[index];
                if (sdf.type == 9 && TerrainWorldAabb(sdf, out float3 mn, out float3 mx))
                    return RayTouchesAabb(rayOrigin, rayDir, mn, mx, 0.02f, -0.02f, limitT);
            }
            return RayTouchesBoundSphere(rayOrigin, rayDir, sdfBounds[index], limitT);
        }

        /// <summary>Applies the per-object leaf-AABB filter to one 32-bit candidate word.</summary>
        private uint FilterLeafWord(uint bits, int baseIndex, float3 rayOrigin, float3 rayDir,
            float limitT, ref uint4 leafMask)
        {
            uint kept = 0u;
            while (bits != 0u)
            {
                int bit = (int)math.firstbitlow(bits);
                bits &= bits - 1u;
                int i = baseIndex + bit;
                int4 meta = sdfLeafMeta[i];
                if (meta.y > 0)
                {
                    uint leafBits = 0u;
                    for (int j = 0; j < meta.y; j++)
                    {
                        DsdfLeafBound leaf = sdfLeafBounds[meta.x + j];
                        if (RayTouchesAabb(rayOrigin, rayDir, leaf.Min.xyz, leaf.Max.xyz,
                                0.01f, -0.01f, limitT))
                            leafBits |= 1u << leaf.LeafIndex;
                    }
                    if (leafBits == 0u) continue;
                    if (meta.z == 0) leafMask.x |= leafBits;
                    else if (meta.z == 1) leafMask.y |= leafBits;
                    else if (meta.z == 2) leafMask.z |= leafBits;
                    else leafMask.w |= leafBits;
                }
                kept |= 1u << bit;
            }
            return kept;
        }

        /// <summary>
        /// Builds the per-ray candidate mask. When the CPU supplied two-level groups, their
        /// conservative spheres are tested first, then each surviving group's members are
        /// retested with the same object-sphere test as before, so the final object mask and
        /// leaf mask stay bit-identical to the flat scan. With sdfGroupCount == 0 (below the
        /// CPU threshold) the original flat loop runs unchanged.
        /// </summary>
        private uint4 RayCandidateMask(float3 rayOrigin, float3 rayDir, float farT, out uint4 leafMask,
            bool filterSubBounds, bool useTerrainBounds)
        {
            uint m0 = 0u, m1 = 0u, m2 = 0u, m3 = 0u;
            int count = sdfObjects.Length;
            float limitT = farT + 0.01f;

            if (sdfGroupCount > 0)
            {
                for (int g = 0; g < sdfGroupCount; g++)
                {
                    SDFGroupBound group = sdfGroups[g];
                    if (!RayTouchesBoundSphere(rayOrigin, rayDir, group.sphere, limitT)) continue;
                    // A group hit only selects work: retest every member with the unchanged
                    // object-level test so a group sphere never adds or drops a candidate.
                    m0 |= FilterObjectWord(group.objectMask.x, 0, rayOrigin, rayDir, limitT, useTerrainBounds);
                    m1 |= FilterObjectWord(group.objectMask.y, 32, rayOrigin, rayDir, limitT, useTerrainBounds);
                    m2 |= FilterObjectWord(group.objectMask.z, 64, rayOrigin, rayDir, limitT, useTerrainBounds);
                    m3 |= FilterObjectWord(group.objectMask.w, 96, rayOrigin, rayDir, limitT, useTerrainBounds);
                }
            }
            else
            {
                for (int i = 0; i < count && i < 128; i++)
                {
                    if (!RayTouchesObjectBound(i, rayOrigin, rayDir, limitT, useTerrainBounds)) continue;
                    if (i < 32) m0 |= 1u << i;
                    else if (i < 64) m1 |= 1u << (i - 32);
                    else if (i < 96) m2 |= 1u << (i - 64);
                    else m3 |= 1u << (i - 96);
                }
            }

            // Per-ray leaf mask for certified DSDF instances: a ray that misses every leaf
            // bound of the hard union cannot see the object at all. Only object-test
            // survivors are leaf-filtered; same metadata, same AABB test as the old loop.
            // Uncertified programs with conservative object-level sub-bounds are filtered
            // first: a ray that misses every cell of the whole-object grid cannot reach any
            // final surface. The grid uses no leaf-mask word and never sets leaf bits.
            if (filterSubBounds && sdfSubBoundsCount > 0)
            {
                m0 = FilterSubBoundsWord(m0, 0, rayOrigin, rayDir, limitT);
                m1 = FilterSubBoundsWord(m1, 32, rayOrigin, rayDir, limitT);
                m2 = FilterSubBoundsWord(m2, 64, rayOrigin, rayDir, limitT);
                m3 = FilterSubBoundsWord(m3, 96, rayOrigin, rayDir, limitT);
            }
            uint4 lm = new uint4(0u, 0u, 0u, 0u);
            m0 = FilterLeafWord(m0, 0, rayOrigin, rayDir, limitT, ref lm);
            m1 = FilterLeafWord(m1, 32, rayOrigin, rayDir, limitT, ref lm);
            m2 = FilterLeafWord(m2, 64, rayOrigin, rayDir, limitT, ref lm);
            m3 = FilterLeafWord(m3, 96, rayOrigin, rayDir, limitT, ref lm);
            leafMask = lm;
            return new uint4(m0, m1, m2, m3);
        }

        /// <summary>
        /// Conservative ray-versus-AABB segment test (slab method, padded in world units).
        /// Used by the per-ray leaf mask; the ray direction is the unit view direction and
        /// the segment is the same one the object candidate sphere was tested against.
        /// </summary>
        private static bool RayTouchesAabb(float3 origin, float3 dir, float3 mn, float3 mx,
            float padding, float minT, float maxT)
        {
            float3 inv = new float3(
                math.abs(dir.x) < 1e-8f ? 1e8f : 1f / dir.x,
                math.abs(dir.y) < 1e-8f ? 1e8f : 1f / dir.y,
                math.abs(dir.z) < 1e-8f ? 1e8f : 1f / dir.z);
            float3 t0 = (mn - padding - origin) * inv;
            float3 t1 = (mx + padding - origin) * inv;
            float3 tmin = math.min(t0, t1);
            float3 tmax = math.max(t0, t1);
            float tEnter = math.max(math.max(tmin.x, tmin.y), tmin.z);
            float tExit = math.min(math.min(tmax.x, tmax.y), tmax.z);
            return tEnter <= tExit && tExit >= minT && tEnter <= maxT;
        }

        /// <summary>Conservative ray-versus-sub-bounds test for one uncertified DSDF object.
        /// Returns true when the object has no sub-bounds (fallback to the old path) or the
        /// ray segment touches at least one whole-object cell. The 0.02 world-unit pad and
        /// near-plane extension make this no tighter than the existing object-sphere test;
        /// the old sphere is still tested first in RayCandidateMask.</summary>
        private bool RayTouchesSubBounds(int objectIndex, float3 rayOrigin, float3 rayDir, float limitT)
        {
            int4 meta = sdfSubMeta[objectIndex];
            if (meta.y <= 0) return true;
            const float pad = 0.02f;
            for (int j = 0; j < meta.y; j++)
            {
                DsdfLeafBound cell = sdfLeafBounds[meta.x + j];
                if (RayTouchesAabb(rayOrigin, rayDir, cell.Min.xyz, cell.Max.xyz, pad, -pad, limitT))
                    return true;
            }
            return false;
        }

        /// <summary>Applies the object-level sub-bounds filter to one 32-bit candidate word.</summary>
        private uint FilterSubBoundsWord(uint bits, int baseIndex, float3 rayOrigin, float3 rayDir,
            float limitT)
        {
            uint kept = 0u;
            while (bits != 0u)
            {
                int bit = (int)math.firstbitlow(bits);
                bits &= bits - 1u;
                int i = baseIndex + bit;
                if (RayTouchesSubBounds(i, rayOrigin, rayDir, limitT))
                    kept |= 1u << bit;
            }
            return kept;
        }

        /// <summary>
        /// Leaf mask for one DSDF object along a ray segment: bits set for the leaf bound
        /// lobes the segment touches. Returns all ones for objects without a leaf mask.
        /// <paramref name="padding"/> lets soft shadows reuse the penumbra reach so a
        /// near-miss leaf still contributes its distance to the penumbra estimate.
        /// </summary>
        private uint LeafMaskForObject(SDFObjectDTO obj, float3 origin, float3 dir,
            float minT, float maxT, float padding)
        {
            if (obj.type != 16 || obj.dsdfLeafWord < 0) return 0xFFFFFFFFu;
            int offset = obj.dsdfLeafBoundOffset;
            int count = obj.dsdfLeafBoundCount;
            uint bits = 0u;
            for (int j = 0; j < count; j++)
            {
                DsdfLeafBound leaf = sdfLeafBounds[offset + j];
                if (RayTouchesAabb(origin, dir, leaf.Min.xyz, leaf.Max.xyz, padding, minT, maxT))
                    bits |= 1u << leaf.LeafIndex;
            }
            return bits;
        }

        /// <summary>Leaf mask with every bit set: equivalent to evaluating every leaf.</summary>
        private static uint4 AllLeavesMask()
        {
            return new uint4(0xFFFFFFFFu, 0xFFFFFFFFu, 0xFFFFFFFFu, 0xFFFFFFFFu);
        }

        /// <summary>Mask with every object bit set: equivalent to the original full scan.</summary>
        private static uint4 AllObjectsMask()
        {
            return new uint4(0xFFFFFFFFu, 0xFFFFFFFFu, 0xFFFFFFFFu, 0xFFFFFFFFu);
        }

        /// <summary>
        /// Calculates the SDF distance for the world at a point, visiting only the candidates
        /// set in <paramref name="mask"/>. Objects past the 128-bit mask are always visited, so
        /// the mask is a pure filter for any object count.
        /// </summary>
        /// <param name="point">World position to evaluate</param>
        /// <param name="closest">Index of the closest object</param>
        /// <param name="grass">1 to include terrain grass blades (raymarched paths only)</param>
        /// <returns>Float2 representing the min distance, and closest object</returns>
        private float WorldSDF(float3 pt, out int closest, int grass,
            uint4 mask, uint4 leafMask)
        {
            float4 state = new float4(MIN_TRAVERSE_DIST, 1e9f, -1f, 0f);
            EvalMaskedWord(mask.x, 0, pt, grass, ref state, false, leafMask);
            EvalMaskedWord(mask.y, 32, pt, grass, ref state, false, leafMask);
            EvalMaskedWord(mask.z, 64, pt, grass, ref state, false, leafMask);
            EvalMaskedWord(mask.w, 96, pt, grass, ref state, false, leafMask);
            for (int i = 128; i < sdfObjects.Length; i++)
                EvalMaskedCandidate(i, pt, grass, ref state, false, leafMask);
            closest = (int)state.z;
            return state.x;
        }

        /// <summary>
        /// Conservative ray-versus-bounding-sphere test for finite shadow segments.
        /// The ray direction must be normalized and <paramref name="maxT"/> must not be
        /// less than <paramref name="minT"/>.
        /// </summary>
        private static bool RayTouchesShadowBounds(float3 origin, float3 dir, float4 bounds,
            float padding, float minT, float maxT)
        {
            float3 oc = origin - bounds.xyz;
            float b = math.dot(oc, dir);
            float radius = bounds.w + padding;
            float c = math.dot(oc, oc) - radius * radius;
            float discriminant = b * b - c;
            if (discriminant < 0f) return false;
            float root = math.sqrt(discriminant);
            return -b + root >= minT && -b - root <= maxT;
        }

        /// <summary>
        /// Whether the pre-existing skipping-sphere bound is safe to use as an early-out
        /// for the newly culled AO and shadow scans. The original AO/shadow loops evaluated
        /// every object regardless of bounds. Exact, uniformly scaled primitives and the
        /// heightfield have conservative bounds; fractals, DSDF graphs, ellipsoids, cones
        /// and step-biased fields are approximate distance estimators, so they keep the
        /// historical full scan rather than changing appearance.
        /// </summary>
        private static bool CanUseBoundsForAuxiliaryCull(SDFObjectDTO sdf)
        {
            // Repeated objects use a widened cull sphere for the per-ray candidate mask,
            // but the shadow/AO scans are kept on their historical full scan so a
            // conservative field's reach is never assumed from a single-copy bound.
            if (sdf.repetitionParams.w > 0.5f) return false;
            if (sdf.type == 8 || (sdf.type >= 10 && sdf.type <= 13)) return false;
            // A certified DSDF program is a hard union of exact primitives, so it has a
            // proper distance field and a declared bounding volume just like the exact
            // primitives. Uncertified graphs keep the historical full scan.
            if (sdf.type == 16 && (!DsdfIsCertified(sdf) || !DsdfBoundsVerified(sdf))) return false;
            if (math.abs(sdf.stepBias - 1f) > 0.001f) return false;
            float3 s = sdf.scaling;
            float smallest = math.min(s.x, math.min(s.y, s.z));
            float largest = math.max(s.x, math.max(s.y, s.z));
            return largest <= smallest * 1.02f;
        }

        #endregion sdf_sampling
        #region normals

        // --------------------
        // Normals and Tangents
        // --------------------

        /// <summary>
        /// World-space normal from the full scene field. Used only when a CTSS hit has no
        /// valid object index; known hits use the cheaper single-object gradient.
        /// </summary>
        private float3 FastNormal(float3 pos)
        {
            float h = EPSILON * 50f;
            float3 k0 = new float3(1f, -1f, -1f);
            float3 k1 = new float3(-1f, -1f, 1f);
            float3 k2 = new float3(-1f, 1f, -1f);
            float3 k3 = new float3(1f, 1f, 1f);
            uint4 fullMask = AllObjectsMask();
            uint4 leafMask = AllLeavesMask();
            return math.normalize(k0 * WorldSDF(pos + k0 * h, out _, 0, fullMask, leafMask) +
                              k1 * WorldSDF(pos + k1 * h, out _, 0, fullMask, leafMask) +
                              k2 * WorldSDF(pos + k2 * h, out _, 0, fullMask, leafMask) +
                              k3 * WorldSDF(pos + k3 * h, out _, 0, fullMask, leafMask));
        }

        /// <summary>
        /// Analytic world-space normal for the exact primitives with a closed-form gradient
        /// (sphere, rounded box), when their scale is uniform within the 2 % tolerance used
        /// elsewhere. Returns false so the caller falls back to the four-tap gradient.
        /// </summary>
        private static bool TryAnalyticPrimitiveNormal(float3 pos, SDFObjectDTO sdf, out float3 normal)
        {
            normal = new float3(0f);
            // Analytic gradients are evaluated in the unfolded local frame, so they
            // would point from the wrong copy centre. Repeated objects use the
            // finite-difference gradient through ObjectSDF, which folds correctly.
            if (sdf.repetitionParams.w > 0.5f) return false;
            float3 s = sdf.scaling;
            float smallest = math.min(s.x, math.min(s.y, s.z));
            float largest = math.max(s.x, math.max(s.y, s.z));
            if (largest > smallest * 1.02f) return false;

            float3 local = ShaderMath.WorldToLocalPoint(pos, sdf.position, sdf.rotation, sdf.scaling);
            if (sdf.type == 0)
            {
                normal = LocalNormalToWorld(math.normalize(local), sdf);
                return true;
            }
            if (sdf.type == 2)
            {
                float r = sdf.parameters.w;
                float3 q = math.abs(local) - sdf.parameters.xyz + new float3(r);
                float3 g = math.max(q, new float3(0f));
                if (g.x + g.y + g.z <= 0f)
                {
                    if (q.x >= q.y && q.x >= q.z) g = new float3(math.sign(local.x), 0f, 0f);
                    else if (q.y >= q.z) g = new float3(0f, math.sign(local.y), 0f);
                    else g = new float3(0f, 0f, math.sign(local.z));
                }
                else
                {
                    g *= math.sign(local);
                }
                normal = LocalNormalToWorld(math.normalize(g), sdf);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Computes a surface normal using only the known hit object's own primitive
        /// field, instead of the full multi-object WorldSDF. Cuts normal calculation
        /// from O(4 * totalObjectCount) world samples down to O(4) - since WorldSDF is
        /// a hard-min union (no smooth blending), the gradient at a given hit point is
        /// exactly this object's own gradient there, so this isn't an approximation
        /// except at the measure-zero seam where two objects are exactly tied.
        /// Not used for terrain (type 9) - see ComputeSurfaceNormal below.
        /// </summary>
        private float3 FastNormalSingleObject(float3 pos, SDFObjectDTO sdf)
        {
            if (TryAnalyticPrimitiveNormal(pos, sdf, out float3 analyticNormal)) return analyticNormal;
            float h = EPSILON * 50;
            float3 k0 = new float3(1f, -1f, -1f);
            float3 k1 = new float3(-1f, -1f, 1f);
            float3 k2 = new float3(-1f, 1f, -1f);
            float3 k3 = new float3(1f, 1f, 1f);
            return math.normalize(k0 * ObjectSDF(pos + k0 * h, sdf, 0, 0xFFFFFFFFu) +
                              k1 * ObjectSDF(pos + k1 * h, sdf, 0, 0xFFFFFFFFu) +
                              k2 * ObjectSDF(pos + k2 * h, sdf, 0, 0xFFFFFFFFu) +
                              k3 * ObjectSDF(pos + k3 * h, sdf, 0, 0xFFFFFFFFu));
        }

        /// <summary>
        /// Normal-difference step for shading a conservative field (fractal / DSDF). The
        /// fixed raymarch-epsilon step is far below a pixel and turns the estimator's
        /// discontinuities into speckled normals; two pixel footprints gives smooth
        /// shaded detail at the scale actually visible.
        /// </summary>
        private float ShadingNormalEpsilon(float depth)
        {
            float pixelFootprint = depth * worldData[0].camScreenDist / math.max(height, 1f);
            return math.max(pixelFootprint * 2f, EPSILON * 50f);
        }

        /// <summary>Converts a local-space normal to world space, including object scale.</summary>
        private static float3 LocalNormalToWorld(float3 localNormal, SDFObjectDTO sdf)
        {
            // scaling = 1 / worldScale. A normal transforms with the inverse transpose
            // of the point transform, which multiplies by scaling before the rotation.
            return math.normalize(ShaderMath.RotateVector(localNormal * sdf.scaling, sdf.rotation));
        }

        /// <summary>Converts a world-space normal to local space, including object scale.</summary>
        private static float3 WorldNormalToLocal(float3 worldNormal, SDFObjectDTO sdf)
        {
            float3 unrotated = ShaderMath.InverseRotateVector(worldNormal, sdf.rotation);
            return math.normalize(unrotated / math.max(sdf.scaling, new float3(EPSILON)));
        }

        /// <summary>
        /// Priority of a hit when choosing which of a CTSS edge pixel's samples the G-buffer
        /// should describe.
        /// </summary>
        /// <remarks>
        /// A refractive surface's light lives in the refraction channel and a reflective
        /// surface's in the reflection channel, while the colour target only holds the base
        /// shading. If the captured sample is the opaque background behind a glass edge, the
        /// glass samples contribute their (dark) base only and their transmitted light is
        /// never traced, which is what darkens the rim. Glass outranks metal, metal outranks
        /// everything else.
        /// </remarks>
        private int SamplePriority(int objectIndex)
        {
            // Sky has no surface for the G-buffer to describe: any geometry sample outranks
            // it. Otherwise an opaque silhouette pixel whose first CTSS sample hit sky kept
            // the sky as its captured surface and lost the geometry distance/normal the
            // ocean depth test needs for partial-coverage pixels.
            if (objectIndex < 0) return -1;
            if (objectIndex >= sdfObjects.Length) return 0;
            SDFObjectDTO sdf = sdfObjects[objectIndex];
            if (sdf.hasRefraction == 1) return 2;
            if (sdf.hasReflection == 1) return 1;
            return 0;
        }

        /// <summary>
        /// Surface normal of a single object at an arbitrary scale.
        /// </summary>
        /// <remarks>
        /// Sub-pixel edge reconstruction needs normals measured over the pixel footprint.
        /// Sampling the scene's minimum SDF instead mixes in neighbours: at the glass
        /// sphere's lower edge the scene gradient jumps between the sphere and the terrain
        /// behind it, which reads as a crease and made SER darken the rim. The object's own
        /// field is smooth there.
        /// </remarks>
        private float3 ObjectNormal(float3 pos, SDFObjectDTO sdf, float epsilon)
        {
            // The sphere's analytic gradient is smooth everywhere, so it is valid at the
            // pixel-scale epsilon SER uses. The rounded box is left on the finite-difference
            // path here: its gradient is discontinuous at the bevel, and that jump is exactly
            // what SER's small-vs-large normal test looks for.
            if (sdf.type == 0 && TryAnalyticPrimitiveNormal(pos, sdf, out float3 analyticNormal))
                return analyticNormal;
            float3 k0 = new float3(1f, -1f, -1f);
            float3 k1 = new float3(-1f, -1f, 1f);
            float3 k2 = new float3(-1f, 1f, -1f);
            float3 k3 = new float3(1f, 1f, 1f);
            return math.normalize(k0 * ObjectSDF(pos + k0 * epsilon, sdf, 0, 0xFFFFFFFFu) +
                                  k1 * ObjectSDF(pos + k1 * epsilon, sdf, 0, 0xFFFFFFFFu) +
                                  k2 * ObjectSDF(pos + k2 * epsilon, sdf, 0, 0xFFFFFFFFu) +
                                  k3 * ObjectSDF(pos + k3 * epsilon, sdf, 0, 0xFFFFFFFFu));
        }

        /// <summary>
        /// Mip level for a terrain layer, derived from whichever of its textures is
        /// assigned (their resolutions may differ).
        /// </summary>
        private float TerrainLayerMip(int primaryTex, float depth, float scale)
        {
            if (primaryTex < 0 || primaryTex >= textureMetadata.Length) return 0f;
            return EstimateMipLevel(depth, scale, textureMetadata[primaryTex].resolution);
        }


        /// <summary>
        /// Terrain surface sample used for both shading and the analytic normal. It
        /// reads the height field exactly once per hit, which keeps the inlined
        /// shader graph (and its compile time) under control.
        /// </summary>
        /// <param name="sdf">Terrain object</param>
        /// <param name="meta">Terrain metadata (height field + material)</param>
        /// <param name="localPos">Hit position in terrain-local space</param>
        /// <param name="depth">Ray distance to the hit, used for texture mip selection</param>
        /// <param name="viewDir">Direction from the hit towards the camera (world space).
        /// Grass uses it for the grazing-angle sheen; the layers do not need it.</param>
        /// <param name="albedo">Surface albedo</param>
        /// <param name="normal">Geometric normal (world space)</param>
        /// <param name="shadeNormal">Normal after normal mapping (world space)</param>
        /// <param name="roughness">Surface roughness</param>
        /// <param name="ambientOcclusion">Terrain self-occlusion</param>
        private void TerrainSurface(SDFObjectDTO sdf, TerrainDTO meta, float3 localPos, float depth,
            float3 viewDir, out float3 albedo, out float3 normal, out float3 shadeNormal, out float roughness,
            out float ambientOcclusion)
        {
            // The clipped sides of a bounded terrain are a layered rock section.
            if (meta.worldSpace == 0)
            {
                float sideX = math.abs(localPos.x) - meta.size;
                float sideZ = math.abs(localPos.z) - meta.size;
                if (sideX > -0.05f || sideZ > -0.05f)
                {
                    float3 wallNormal = math.abs(sideX) < math.abs(sideZ)
                        ? new float3(math.sign(localPos.x), 0f, 0f)
                        : new float3(0f, 0f, math.sign(localPos.z));
                    normal = LocalNormalToWorld(wallNormal, sdf);
                    shadeNormal = normal;

                    // Wavy sedimentary bands: a slow horizontal warp on the layer
                    // frequency reads as tilted strata instead of ruler stripes.
                    float warp = math.sin(localPos.x * 0.011f + 1.3f) * 0.9f
                        + math.sin(localPos.z * 0.017f + 0.4f) * 0.7f;
                    float band = 0.5f + 0.5f * math.sin(localPos.y * 0.22f + warp);

                    // The cut face is solid rock, so it uses the cliff layer with the
                    // same strata-aligned projection the cliffs themselves use.
                    float wallMip = TerrainLayerMip(meta.cliffAlbedoTex, depth, meta.cliffParams.x);
                    float wallFootprint = 0f;
                    if (meta.detailParams2.x > 0.5f)
                        wallFootprint = TerrainFootprint(depth, normal, viewDir);
                    float2 wallUV = TerrainRendering.TerrainCliffUv(localPos, wallNormal, meta.cliffParams.x, meta.detailParams.z);
                    float3 wallBase = SampleTextureTrilinear(meta.cliffAlbedoTex, wallUV,
                        TerrainMapMip(meta.cliffAlbedoTex, wallMip, wallFootprint,
                            meta.cliffParams.x, out _),
                        meta.cliffColor).rgb;
                    albedo = wallBase * math.lerp(0.62f, 1.32f, band);
                    float wallDepth = math.saturate((localPos.y + meta.heightScale * 3f) / (meta.heightScale * 6f));
                    albedo *= 0.7f + 0.3f * wallDepth;

                    // The cut face is the cliff layer, so it uses the cliff layer's
                    // roughness too (a roughness map would otherwise only affect the
                    // natural cliffs and leave the walls flat).
                    roughness = meta.cliffParams.z;
                    if (meta.cliffRoughTex >= 0)
                    {
                        roughness = SampleTextureTrilinear(meta.cliffRoughTex, wallUV,
                            TerrainMapMip(meta.cliffRoughTex, wallMip, wallFootprint,
                                meta.cliffParams.x, out _),
                            new float4(meta.cliffParams.z, meta.cliffParams.z, meta.cliffParams.z, 1f)).r;
                    }

                    if (meta.cliffNormalTex >= 0)
                    {
                        float wallNormalSpan;
                        float wallNormalMip = TerrainMapMip(meta.cliffNormalTex, wallMip, wallFootprint,
                            meta.cliffParams.x, out wallNormalSpan);
                        float4 wallNormalMap = SampleTextureTrilinear(meta.cliffNormalTex, wallUV, wallNormalMip,
                            new float4(0.5f, 0.5f, 1f, 1f));
                        float3 mappedWall = TerrainRendering.TerrainCliffNormal(wallNormal, wallNormalMap,
                            meta.cliffParams.y * TerrainNormalFade(wallNormalSpan));
                        shadeNormal = LocalNormalToWorld(mappedWall, sdf);
                    }

                    ambientOcclusion = 0.8f;
                    return;
                }
            }

            float4 terrainSample = SampleTerrainData(meta, localPos.xz, out int found);
            if (found == 0)
            {
                albedo = meta.groundColor.rgb;
                normal = new float3(0f, 1f, 0f);
                shadeNormal = normal;
                roughness = 1f;
                ambientOcclusion = 1f;
                return;
            }

            float3 localGeoNormal = TerrainRendering.HeightfieldNormal(terrainSample);
            normal = LocalNormalToWorld(localGeoNormal, sdf);
            shadeNormal = normal;

            float2 slope = new float2(terrainSample.y, terrainSample.z);
            float normalY = 1.0f / math.sqrt(1.0f + math.dot(slope, slope));
            float altitude = TerrainRendering.TerrainAltitude(terrainSample.x, meta.heightScale);

            // X1: world-space footprint of this pixel on the surface, only when the
            // terrain detail toggle is on (mode 0 keeps footprint 0 = legacy mips).
            float footprint = 0f;
            float detailFootprint = TerrainFootprint(depth, normal, viewDir);
            if (meta.detailParams2.x > 0.5f)
                footprint = detailFootprint;

            // The ridge map doubles as an occlusion/provenance term: ridges are
            // exposed, creases collect detritus. Using it instead of re-evaluating
            // the un-eroded base keeps the shader small.
            float ridge = terrainSample.w;
            float erosion = (ridge - 0.5f) * 2.0f;
            float occlusion = math.saturate(ridge * 1.2f);

            // --- grass blades ---------------------------------------------------
            // Blades are real geometry in the terrain's SDF, so a hit can land on a blade
            // instead of the height field. A blade stands above the surface, and at that
            // point its own field is closer than the terrain's: comparing the two is the
            // classification. (On the ground both are ~0 and the terrain wins, which shades
            // the blade bases as ground and hides any seam between the two.)
            if (meta.grassEnabled == 1 && localPos.y > terrainSample.x)
            {
                float3 worldPos = sdf.position + ShaderMath.RotateVector(localPos / sdf.scaling, sdf.rotation);
                float density = GrassDensity(meta, terrainSample);
                float distanceFade = GrassDistanceFade(meta, worldPos);
                float heightFactor = GrassHeightFactor(meta, new float2(localPos.x, localPos.z));
                float bladeHeight = GrassBladeHeight(meta, density, distanceFade, heightFactor);
                if (bladeHeight >= TerrainGrass.MinBladeHeight)
                {
                    float3 wind = GrassWind(meta, localPos, bladeHeight);
                    GrassFieldInfo(localPos.x, localPos.y, localPos.z, terrainSample.x,
                        meta.grassParams.x, bladeHeight, meta.grassParams.z, meta.grassParams2.z,
                        meta.grassParams2.y, (int)meta.grassParams2.w, wind.x, wind.y, wind.z,
                        out float infoX, out float infoY, out float infoZ, out float infoW);
                    float4 bladeInfo = new float4(infoX, infoY, infoZ, infoW);
                    float terrainDistance = TerrainRendering.HeightfieldDistance(localPos.y, terrainSample);

                    if (bladeInfo.x < terrainDistance)
                    {
                        float heightAbove = localPos.y - terrainSample.x;

                        // Fresh / dry mix. The same low frequency gradient noise the ground
                        // layer uses breaks the field into patches instead of one flat tone,
                        // with a small clump-scale nudge. Kept subtle on purpose: a steep mix
                        // reads as blotches once the blades are dense.
                        float noiseScale = 1.0f / math.max(meta.grassWind.w, 0.5f);
                        float colourNoise = TerrainRendering.Noised(localPos.xz * noiseScale).x;
                        float clumpScale = meta.grassParams.x * TerrainGrass.ClumpCells;
                        float4 clumpRandom = TerrainGrass.Hash42(
                            math.floor(new float2(localPos.x, localPos.z) / clumpScale));
                        float blend = math.smoothstep(0.38f, 0.62f,
                            colourNoise * 0.5f + 0.5f + (clumpRandom.x - 0.5f) * 0.12f);
                        float3 grass = math.lerp(meta.grassColorA.rgb, meta.grassColorB.rgb, blend);

                        // Blades are darker at the base where the neighbouring blades shade
                        // them and brighter at the free-standing tip (the reference's AO term,
                        // with the base level as a material setting so a dim scene does not
                        // crush the roots to black). At the far end of the field the blades are
                        // shrunk to nothing by the distance fade; there the occlusion is faded
                        // back to no darkening, otherwise a one-pixel blade stub at the edge of
                        // the field reads as a black speck against the terrain behind it.
                        float fade = distanceFade;
                        float baseOcclusion = math.lerp(1.0f,
                            math.clamp(meta.grassMask.w, 0.05f, 1.0f), fade);
                        float bladeOcclusion = TerrainGrass.BladeOcclusion(heightAbove, bladeHeight,
                            baseOcclusion);
                        float tip = math.saturate(heightAbove / math.max(bladeHeight,
                            TerrainGrass.MinBladeHeight));

                        // The blade's own colour runs from a dark, saturated base to a pale tip:
                        // the length gradient stands in for the vein/colour texture the
                        // Ghost of Tsushima blades sample, and it is most of what makes a field
                        // of simple strips read as grass.
                        grass *= math.lerp(0.62f, 1.18f, math.sqrt(tip));

                        // Per-blade normal. The blade is a ribbon, so its own normal is the
                        // horizontal axis across the ribbon, oriented towards the viewer and
                        // tilted outwards/upwards: a grass field needs each blade to catch light
                        // on its own, but the field as a whole still has to read as a surface
                        // facing up (this is the "tilt the normals outward" trick from the
                        // Ghost of Tsushima talk). Further out, the normal is pulled back
                        // towards the surface normal, which is also what keeps distant grass
                        // from turning into specular noise.
                        float3 bladeFacing = new float3(bladeInfo.y, 0f, bladeInfo.z);
                        if (math.dot(bladeFacing, viewDir) < 0f) bladeFacing = -bladeFacing;
                        float3 bladeNormal = math.normalize(
                            bladeFacing * 0.75f + new float3(0f, 0.85f, 0f));
                        bladeNormal = math.normalize(math.lerp(localGeoNormal, bladeNormal,
                            math.lerp(0.35f, 0.85f, fade)));

                        // Translucency. A blade is thin enough to let light through, so a blade
                        // facing away from the sun is not a black silhouette: it transmits. The
                        // renderer's only additive channel for a surface is its ambient term (the
                        // direct term needs a positive NoL, which a back-facing blade cannot have
                        // without flipping the normal into the viewer's hemisphere), so
                        // transmission is expressed as an ambient gain plus a colour tint, weighted
                        // by how much the viewer is looking into the light. That weight is what
                        // makes a field glow when it is back lit and flatten out when it is front
                        // lit.
                        //
                        // The normal is also tilted towards the sun, but only slightly and always
                        // by adding a positive multiple of the sun direction: lerping a normal
                        // towards the sun passes through zero when the blade faces away from it,
                        // and normalising that degenerate vector is what used to turn blades black
                        // as the setting crossed 0.5.
                        float3 sunDir = worldData[0].mainLightDir;
                        if (math.length(sunDir) < 1e-4f) sunDir = new float3(0f, 1f, 0f);
                        sunDir = math.normalize(sunDir);

                        float translucency = math.saturate(meta.grassParams2.x);
                        // Thin at the base, strongest at the free tip.
                        float tipTransmission = translucency * (0.35f + 0.65f * tip);
                        // 1 when the camera looks into the sun, 0 when the sun is behind us.
                        float backGlow = math.saturate(math.dot(viewDir, -sunDir));
                        float transmission = tipTransmission * (0.4f + 0.6f * backGlow);

                        bladeNormal = math.normalize(bladeNormal
                            + sunDir * (tipTransmission * 0.5f)
                            + bladeNormal * 1e-3f);

                        float3 localViewDir = ShaderMath.InverseRotateVector(viewDir, sdf.rotation);
                        float rim = Cube(math.saturate(1.0f - math.dot(bladeNormal, localViewDir)));
                        float3 sheen = math.lerp(meta.grassColorB.rgb, new float3(1f, 1f, 1f), 0.15f);

                        albedo = grass * (0.62f + 0.38f * bladeOcclusion)
                            + sheen * (rim * math.saturate(meta.grassMask.z))
                            + grass * (transmission * 0.8f);
                        normal = LocalNormalToWorld(bladeNormal, sdf);
                        shadeNormal = normal;
                        roughness = math.saturate(meta.groundParams.z * 1.05f);
                        // The occlusion channel is also the transmission gain: values above 1
                        // brighten the ambient, which is exactly what light passing through a
                        // blade does to it.
                        ambientOcclusion = bladeOcclusion * (1f + transmission * 0.7f);

                        // LOD blend: two things make a blade stop being a blade. At the field's
                        // distance cutoff the radius fade shrinks it to nothing, and long before
                        // that the blades are closer together than a pixel and turn into moire.
                        // Both cases blend the blade's shading into the ground layer it grows on
                        // (occlusion, roughness), so the field dissolves into the terrain instead
                        // of turning into noise.
                        //
                        // The colour is only blended when the material asks for it
                        // (grassDistanceColorBlend): the default keeps the grass's own colour all
                        // the way to grassRadius. Blending it into the ground albedo used to
                        // recolour the outer field with the ground texture, which is what made
                        // distant grass turn into a flat green band.
                        float pixelWorld = depth * worldData[0].camScreenDist / math.max(height, 1f);
                        float spacing = meta.grassParams.x;
                        float subPixel = math.saturate((pixelWorld * 2f - spacing) / math.max(spacing, 1e-3f));
                        float groundBlend = math.saturate(math.max(1f - fade, subPixel));
                        float colorBlend = groundBlend * math.saturate(meta.grassParams3.z);

                        if (groundBlend > 0.01f)
                        {
                            float lodScale = meta.groundParams.x;
                            float2 lodUv = localPos.xz * lodScale;
                            float lodMip = TerrainLayerMip(meta.groundAlbedoTex, depth, lodScale);
                            float lodRoughness = meta.groundParams.z;
                            if (meta.groundRoughTex >= 0)
                            {
                                lodRoughness = SampleTerrainMap(meta.groundRoughTex, lodUv,
                                    lodMip, footprint, lodScale,
                                    new float4(meta.groundParams.z, meta.groundParams.z,
                                        meta.groundParams.z, 1f), out _).r;
                            }
                            float lodOcclusion = math.saturate(0.40f + 0.78f * ridge)
                                * (0.78f + 0.22f * altitude);

                            if (colorBlend > 0.01f)
                            {
                                float3 lodAlbedo = SampleTerrainMap(meta.groundAlbedoTex, lodUv,
                                    lodMip, footprint, lodScale,
                                    meta.groundColor, out _).rgb;
                                albedo = math.lerp(lodAlbedo, albedo, 1f - colorBlend);
                            }
                            ambientOcclusion = math.lerp(lodOcclusion, ambientOcclusion, 1f - groundBlend);
                            roughness = math.lerp(lodRoughness, roughness, 1f - groundBlend);
                        }
                        return;
                    }
                }
            }

            float groundScale = meta.groundParams.x;
            float cliffScale = meta.cliffParams.x;
            float snowScale = meta.snowParams.x;

            // Procedural rock / snow / ground detail parameters. These are per-hit shading
            // terms only; they never feed the marched terrain field.
            float rockDetail = meta.detailParams3.x;
            float rockStrata = meta.detailParams3.y;
            float rockFracture = meta.detailParams3.z;
            float rockLichenAmount = meta.detailParams3.w;
            float rockMossAmount = meta.detailParams4.x;
            float rockWetness = meta.detailParams4.y;
            float outcropAmount = meta.detailParams4.z;
            float snowPatchiness = meta.detailParams4.w;
            float snowAspect = meta.detailParams5.x;
            float snowGully = meta.detailParams5.y;
            float groundDetailAmount = meta.detailParams5.z;
            float tundraAmount = meta.detailParams5.w;
            bool newSurfaceDetail = rockDetail > 0.001f || groundDetailAmount > 0.001f || snowPatchiness > 0.001f;

            // X2: mode 2 reuses the macro noise, so evaluate that single Noised call
            // here. Mode 0/1 keep the old condition. Zero X2 strengths skip the warp.
            float macroNoise = 0f;
            bool warpMasks = meta.detailParams2.x > 1.5f &&
                (meta.detailParams2.y > 0f || meta.detailParams2.z > 0f);
            if (meta.detailParams.x > 0.001f || warpMasks || newSurfaceDetail)
                macroNoise = TerrainRendering.Noised(localPos.xz * meta.detailParams.y).x;

            // Shared breakup noises for masks, lichen/moss and ground detail. The 10 m
            // scale breaks the layer boundaries and licenses patches; the 2.4 m scale
            // provides rock grain and the smaller snow edges. Both fade with footprint.
            float3 midDetail = new float3(0f);
            float3 fineDetail = new float3(0f);
            float snowDetail = 0f;
            if (newSurfaceDetail)
            {
                midDetail = TerrainRendering.Noised(localPos.xz * 0.10f + new float2(-5.0f, 1.2f));
                fineDetail = TerrainRendering.Noised(localPos.xz * 0.42f);
            }
            if (snowPatchiness > 0.001f)
                snowDetail = TerrainRendering.Noised(localPos.xz * 0.034f + new float2(9.1f, 2.3f)).x;

            // Ground / cliff / snow placement. With the procedural detail pass on, the
            // layer boundaries are mottled by multi-scale noise, rock outcrops break
            // through grass, and the snowline becomes patchy (gullies hold snow, ridges
            // scour, sun-facing slopes shed it). Terrains with all new detail at zero
            // fall through to the exact legacy path.
            float3 weights;
            if (newSurfaceDetail)
            {
                float fineFade = TerrainDetailFade(detailFootprint, 2.5f);
                float warp = macroNoise * 0.060f + midDetail.x * 0.032f + fineDetail.x * 0.018f * fineFade;
                float steep = (1.0f - normalY) + warp + (ridge - 0.5f) * 0.09f;
                float cliffW = TerrainRendering.SmoothRange(meta.cliffMask.x, meta.cliffMask.y, steep);
                float outcrop = math.smoothstep(0.64f, 0.78f,
                    midDetail.x * 0.5f + 0.5f + 0.22f * ridge - 0.15f * altitude)
                    * outcropAmount * (1.0f - cliffW);
                cliffW = math.saturate(cliffW + outcrop);

                float altW = altitude
                    + snowDetail * 0.060f * snowPatchiness
                    + midDetail.x * 0.032f * snowPatchiness
                    + fineDetail.x * 0.014f * snowPatchiness * fineFade
                    + 0.055f * (1.0f - math.smoothstep(0.30f, 0.55f, ridge)) * snowGully
                    - 0.045f * ridge * snowPatchiness;
                float2 sunXZ = worldData[0].mainLightDir.xz;
                float sunLength = math.length(sunXZ);
                float2 hN = normal.xz;
                float hNLength = math.length(hN);
                float aspect = (hNLength > 1e-3f && sunLength > 1e-4f)
                    ? math.dot(hN / hNLength, sunXZ / sunLength) : 0f;
                altW -= 0.050f * aspect * snowAspect * math.saturate((1.0f - normalY) * 2.0f);
                float snowStart = meta.snowMask.x;
                float snowEnd = meta.snowMask.y;
                float slopeStart = math.clamp(meta.snowMask.z, 0.0f, 0.95f);
                float snowSlope = TerrainRendering.SmoothRange(slopeStart, 0.95f, math.saturate(normalY));
                snowSlope = math.lerp(math.saturate(meta.snowMask.w), 1.0f, snowSlope);
                float snowW = TerrainRendering.SmoothRange(snowStart, snowEnd, math.saturate(altW)) * snowSlope;
                float layerTotal = cliffW + snowW;
                if (layerTotal > 1.0f)
                {
                    cliffW /= layerTotal;
                    snowW /= layerTotal;
                }
                weights = new float3(1.0f - cliffW - snowW, cliffW, snowW);
            }
            else if (warpMasks)
            {
                float wNormalY = normalY;
                float wAltitude = altitude;
                float4 wCliffMask = meta.cliffMask;
                float4 wSnowMask = meta.snowMask;
                TerrainWarpMasks(meta.detailParams2.y, meta.detailParams2.z, macroNoise, footprint,
                    ref wNormalY, ref wAltitude, ref wCliffMask, ref wSnowMask);
                weights = TerrainRendering.TerrainLayerWeights(wNormalY, wAltitude, wCliffMask, wSnowMask);
            }
            else
            {
                weights = TerrainRendering.TerrainLayerWeights(normalY, altitude, meta.cliffMask, meta.snowMask);
            }

            float groundMip = TerrainLayerMip(meta.groundAlbedoTex, depth, groundScale);
            float cliffMip = TerrainLayerMip(meta.cliffAlbedoTex, depth, cliffScale);
            float snowMip = TerrainLayerMip(meta.snowAlbedoTex, depth, snowScale);

            float2 groundUV = localPos.xz * groundScale;
            float2 snowUV = localPos.xz * snowScale;
            float2 cliffUV = TerrainRendering.TerrainCliffUv(localPos, localGeoNormal, cliffScale, meta.detailParams.z);

            // --- ground layer -------------------------------------------------
            float3 ground = meta.groundColor.rgb;
            float groundRoughness = meta.groundParams.z;
            if (meta.groundAlbedoTex >= 0)
            {
                ground = SampleTextureTrilinear(meta.groundAlbedoTex, groundUV,
                    TerrainMapMip(meta.groundAlbedoTex, groundMip, footprint, groundScale, out _),
                    meta.groundColor).rgb;
            }
            if (meta.groundRoughTex >= 0)
            {
                groundRoughness = SampleTextureTrilinear(meta.groundRoughTex, groundUV,
                    TerrainMapMip(meta.groundRoughTex, groundMip, footprint, groundScale, out _),
                    new float4(meta.groundParams.z, meta.groundParams.z, meta.groundParams.z, 1f)).r;
            }

            // Grass/dirt mix from the erosion output: creases are darker and damper,
            // ridges drier and lighter.
            float grassMix = math.saturate((1.0f - ridge) * 1.4f + (0.5f - erosion) * 0.6f + occlusion * 0.2f);
            ground *= math.lerp(0.55f, 1.25f, grassMix);

            // --- cliff layer --------------------------------------------------
            float3 cliff = meta.cliffColor.rgb;
            float cliffRoughness = meta.cliffParams.z;
            if (weights.y > 0.002f)
            {
                if (meta.cliffAlbedoTex >= 0)
                {
                    cliff = SampleTextureTrilinear(meta.cliffAlbedoTex, cliffUV,
                        TerrainMapMip(meta.cliffAlbedoTex, cliffMip, footprint, cliffScale, out _),
                        meta.cliffColor).rgb;
                }
                if (meta.cliffRoughTex >= 0)
                {
                    cliffRoughness = SampleTextureTrilinear(meta.cliffRoughTex, cliffUV,
                        TerrainMapMip(meta.cliffRoughTex, cliffMip, footprint, cliffScale, out _),
                        new float4(meta.cliffParams.z, meta.cliffParams.z, meta.cliffParams.z, 1f)).r;
                }
                // Exposed rock on ridges, darker in the creases.
                cliff *= math.lerp(0.50f, 1.18f, math.saturate(ridge * 1.3f - 0.15f));
            }

            // --- snow layer ---------------------------------------------------
            float3 snow = meta.snowColor.rgb;
            float snowRoughness = meta.snowParams.z;
            if (weights.z > 0.002f)
            {
                if (meta.snowAlbedoTex >= 0)
                {
                    snow = SampleTextureTrilinear(meta.snowAlbedoTex, snowUV,
                        TerrainMapMip(meta.snowAlbedoTex, snowMip, footprint, snowScale, out _),
                        meta.snowColor).rgb;
                }
                if (meta.snowRoughTex >= 0)
                {
                    snowRoughness = SampleTextureTrilinear(meta.snowRoughTex, snowUV,
                        TerrainMapMip(meta.snowRoughTex, snowMip, footprint, snowScale, out _),
                        new float4(meta.snowParams.z, meta.snowParams.z, meta.snowParams.z, 1f)).r;
                }
                // Snow is brightest on exposed ridges, slightly grey in hollows.
                snow *= math.lerp(0.88f, 1.06f, math.saturate(ridge * 1.1f - 0.05f));
            }

            // --- procedural rock / ground detail -------------------------------
            // Everything below is per-hit shading: strata beds and laminae, joints and
            // block tilt, cavity occlusion, lichen/moss/wet streaks, and fine ground grain.
            // None of it changes the marched heightfield or its conservative step bound.
            float rockOcclusion = 1.0f;
            float3 rockGrad = new float3(0f);
            float3 groundGrad = new float3(0f);
            float rockDetailWeight = weights.y * rockDetail;

            if (rockDetailWeight > 0.001f)
            {
                float rock = weights.y;
                float bedFade = TerrainDetailFade(detailFootprint, 9.0f);
                float lamFade = TerrainDetailFade(detailFootprint, 1.2f);
                float fineFade = TerrainDetailFade(detailFootprint, 2.5f);
                float strataStrength = rockStrata * rockDetail * rock;

                // World-space sedimentary bedding: low-frequency folds plus a gentle dip.
                // The two wavelengths (9 m beds, 1.2 m laminae) and the fold warp keep
                // this from reading as ruler stripes and break the texture-map tiling.
                float3 foldA = TerrainRendering.Noised(localPos.xz * 0.011f + new float2(7.3f, -2.1f));
                float3 foldB = TerrainRendering.Noised(localPos.xz * 0.045f + new float2(-3.0f, 5.5f));
                float2 foldGrad = new float2(foldA.y, foldA.z) * (0.011f * 4.5f)
                    + new float2(foldB.y, foldB.z) * (0.045f * 1.2f);
                float s = localPos.y + foldA.x * 4.5f + foldB.x * 1.2f
                    + localPos.x * 0.16f + localPos.z * 0.07f;
                float bed = s / 9.0f;
                float lam = s / 1.2f + foldB.x * 0.35f;
                float2 phase = new float2(bed, lam) * 6.2831853f;
                float bedBand = 0.5f + 0.5f * math.sin(phase.x);
                float lamBand = 0.5f + 0.5f * math.sin(phase.y);
                float seam = math.saturate(1.0f - math.min(math.frac(bed), 1.0f - math.frac(bed)) * 6.0f);
                float strataMix = 0.65f * bedBand + 0.35f * lamBand;

                cliff *= 1.0f + (math.lerp(0.80f, 1.18f, strataMix) - 1.0f)
                    * (0.55f + 0.45f * bedFade) * strataStrength;
                cliff *= 1.0f - 0.30f * seam * bedFade * strataStrength;
                // Altitude/wetness rock mix: pale buff limestone high and dry, cooler,
                // darker stone in lower and wetter ground. The noise breaks the bands.
                float warmMix = math.saturate(0.30f + 0.50f * altitude + 0.20f * foldA.x
                    + 0.15f * (0.5f - ridge));
                float3 rockTint = math.lerp(new float3(0.80f, 0.82f, 0.88f),
                    new float3(1.12f, 1.02f, 0.90f), warmMix);
                cliff *= math.lerp(new float3(1f), rockTint, math.saturate(rockDetail));
                cliffRoughness = math.saturate(cliffRoughness
                    + 0.06f * (1.0f - bedBand) * bedFade - 0.04f * seam * bedFade);

                // Gradient of the strata relief for the normal tilt (beds + laminae).
                float2 dS = new float2(0.16f, 0.07f) + foldGrad;
                float bedDeriv = (6.2831853f / 9.0f) * 0.22f * math.cos(phase.x) * bedFade;
                float lamDeriv = (6.2831853f / 1.2f) * 0.055f * math.cos(phase.y) * lamFade;
                rockGrad += new float3(dS.x, 1.0f, dS.y) * (bedDeriv + lamDeriv) * strataStrength;

                // Joints: two crossing families of vertical cracks. The zero crossings of
                // gradient noise make long curving fissures instead of noisy blobs.
                float crackFade1 = TerrainDetailFade(detailFootprint, 5.0f);
                float crackFade2 = TerrainDetailFade(detailFootprint, 1.3f);
                float3 j1 = TerrainRendering.Noised(localPos.xz * 0.20f + new float2(11.0f, 3.0f));
                float crack1 = math.saturate(1.0f - math.abs(j1.x) * 9.0f) * crackFade1;
                float crack2 = 0f;
                if (crackFade2 > 0.001f)
                {
                    float3 j2 = TerrainRendering.Noised(localPos.xz * 0.75f + new float2(-4.0f, 9.0f));
                    crack2 = math.saturate(1.0f - math.abs(j2.x) * 11.0f) * crackFade2;
                }
                float crackAmt = math.saturate(crack1 * 0.85f + crack2 * 0.45f)
                    * math.saturate(rockFracture) * rockDetail * rock;
                cliff *= 1.0f - 0.45f * crackAmt;
                cliff = math.lerp(cliff, new float3(0.10f, 0.11f, 0.13f), crackAmt * 0.25f);
                cliffRoughness = math.saturate(cliffRoughness + 0.08f * crackAmt);
                rockGrad += new float3(j1.y, 0f, j1.z)
                    * (0.20f * 0.30f * math.saturate(rockFracture) * rock);

                // Lichen on exposed ridges, moss in creases and wet ledges.
                float lichen = math.smoothstep(0.58f, 0.72f, fineDetail.x * 0.5f + 0.5f + 0.15f * ridge)
                    * rockLichenAmount * rock * fineFade;
                float moss = math.smoothstep(0.55f, 0.75f,
                    midDetail.x * 0.5f + 0.5f + 0.35f * (1.0f - ridge) + 0.10f * (1.0f - altitude))
                    * rockMossAmount * rock * fineFade;
                float wet = math.saturate(1.0f - ridge * 1.8f + 0.30f * fineDetail.x)
                    * rockWetness * rock;
                cliff = math.lerp(cliff, new float3(0.52f, 0.53f, 0.48f),
                    math.saturate(lichen * (1.0f - moss)));
                cliff = math.lerp(cliff, new float3(0.09f, 0.15f, 0.05f), math.saturate(moss));
                cliff *= 1.0f - 0.24f * wet * (1.0f - moss);
                cliffRoughness = math.saturate(cliffRoughness + 0.07f * lichen - 0.20f * wet - 0.05f * moss);
                rockOcclusion = 1.0f - 0.28f * crackAmt - 0.10f * seam * bedFade * strataStrength;
            }

            if (groundDetailAmount > 0.001f && weights.x > 0.002f)
            {
                float gFade = TerrainDetailFade(detailFootprint, 2.5f);
                float gStrength = weights.x * groundDetailAmount;
                ground *= 1.0f + (0.16f * midDetail.x + 0.11f * fineDetail.x * gFade) * gStrength;
                float tundra = math.smoothstep(0.50f, 0.72f, altitude) * tundraAmount
                    * (0.65f + 0.35f * midDetail.x);
                ground = math.lerp(ground, new float3(0.33f, 0.31f, 0.16f),
                    math.saturate(tundra) * 0.55f * gStrength);
                float gLum = math.dot(ground, new float3(0.2126f, 0.7152f, 0.0722f));
                ground = math.lerp(new float3(gLum, gLum, gLum), ground, 0.86f);
                groundRoughness = math.saturate(groundRoughness + (0.07f * midDetail.x - 0.03f) * gStrength);
                float2 gg = new float2(fineDetail.y, fineDetail.z) * (0.42f * 0.60f) * gFade
                    + new float2(midDetail.y, midDetail.z) * (0.10f * 0.35f);
                groundGrad = new float3(gg.x, 0f, gg.y) * gStrength;
            }

            // Ripples and dirt at snow-patch edges keep the snowline from looking painted on.
            if (snowPatchiness > 0.001f && weights.z > 0.002f)
            {
                float edge = math.smoothstep(0.02f, 0.35f, weights.z)
                    * (1.0f - math.smoothstep(0.45f, 0.85f, weights.z));
                snow = math.lerp(snow, new float3(0.55f, 0.54f, 0.50f),
                    edge * 0.35f * math.saturate(0.5f - 0.5f * midDetail.x));
                snow *= 0.94f + 0.10f * midDetail.x;
            }

            // --- blend --------------------------------------------------------
            // Low frequency variation breaks up obvious texture repetition without
            // washing out the layer detail.
            float macro = 1.0f;
            if (meta.detailParams.x > 0.001f)
                macro = 1.0f + meta.detailParams.x * macroNoise;

            float3 color = ground * (weights.x * macro) + cliff * (weights.y * macro) + snow * weights.z;

            float drainage = math.saturate((1.0f - math.saturate(ridge / 0.34f)) * 1.5f);
            color = math.lerp(color, new float3(0.045f, 0.07f, 0.06f), drainage * 0.55f);
            color *= 0.62f + 0.38f * occlusion;

            albedo = color;
            roughness = math.saturate(
                groundRoughness * weights.x + cliffRoughness * weights.y + snowRoughness * weights.z);

            // --- normal mapping ----------------------------------------------
            // Each layer's normal map perturbs the geometric normal in its own
            // projection; blending the perturbed normals by the same layer weights
            // keeps the seams between layers smooth.
            float3 mappedNormal = localGeoNormal;
            if (weights.x > 0.002f && meta.groundNormalTex >= 0)
            {
                float groundNormalSpan;
                float groundNormalMip = TerrainMapMip(meta.groundNormalTex, groundMip,
                    footprint, groundScale, out groundNormalSpan);
                float4 map = SampleTextureTrilinear(meta.groundNormalTex, groundUV, groundNormalMip,
                    new float4(0.5f, 0.5f, 1f, 1f));
                mappedNormal = math.lerp(mappedNormal,
                    TerrainRendering.TerrainPlanarNormal(localGeoNormal, map,
                        meta.groundParams.y * TerrainNormalFade(groundNormalSpan)), weights.x);
            }
            if (weights.y > 0.002f && meta.cliffNormalTex >= 0)
            {
                float cliffNormalSpan;
                float cliffNormalMip = TerrainMapMip(meta.cliffNormalTex, cliffMip,
                    footprint, cliffScale, out cliffNormalSpan);
                float4 map = SampleTextureTrilinear(meta.cliffNormalTex, cliffUV, cliffNormalMip,
                    new float4(0.5f, 0.5f, 1f, 1f));
                mappedNormal = math.lerp(mappedNormal,
                    TerrainRendering.TerrainCliffNormal(localGeoNormal, map,
                        meta.cliffParams.y * TerrainNormalFade(cliffNormalSpan)), weights.y);
            }
            if (weights.z > 0.002f && meta.snowNormalTex >= 0)
            {
                float snowNormalSpan;
                float snowNormalMip = TerrainMapMip(meta.snowNormalTex, snowMip,
                    footprint, snowScale, out snowNormalSpan);
                float4 map = SampleTextureTrilinear(meta.snowNormalTex, snowUV, snowNormalMip,
                    new float4(0.5f, 0.5f, 1f, 1f));
                mappedNormal = math.lerp(mappedNormal,
                    TerrainRendering.TerrainPlanarNormal(localGeoNormal, map,
                        meta.snowParams.y * TerrainNormalFade(snowNormalSpan)), weights.z);
            }

            // Beds, joints and grain bend the shading normal after the map normals. The
            // gradient is projected onto the local tangent plane so it tilts the surface
            // without changing its facing.
            if (rockDetailWeight > 0.001f)
            {
                rockGrad -= localGeoNormal * math.dot(rockGrad, localGeoNormal);
                mappedNormal = math.normalize(mappedNormal - rockGrad * 0.9f);
            }
            if (groundDetailAmount > 0.001f && weights.x > 0.002f)
            {
                groundGrad -= localGeoNormal * math.dot(groundGrad, localGeoNormal);
                mappedNormal = math.normalize(mappedNormal - groundGrad);
            }

            shadeNormal = LocalNormalToWorld(math.normalize(mappedNormal), sdf);

            // Terrain self-occlusion. The engine's screen-space AO estimates the
            // second-closest object and therefore cannot occlude an object with
            // itself; the baked ridge map is exactly the missing terrain
            // self-occlusion term (creases shadowed, ridges exposed).
            ambientOcclusion = math.saturate((0.40f + 0.78f * ridge)
                * (0.78f + 0.22f * altitude) * rockOcclusion);
        }

        /// <summary>
        /// Reports the terrain layer weights plus the raw placement masks for the primary
        /// hit of a pixel. Used by the terrain debug views, which also verify the masks
        /// without relying on the shaded image.
        /// </summary>
        /// <remarks>
        /// The values come from the stored hit normal and hit height, not from a second
        /// height-field sample: that keeps the debug views cheap and makes them show the
        /// exact inputs the shading used. With terrain detail mode 2 they report the
        /// warped/widened masks the shading used; modes 0 and 1 are the raw values.
        /// </remarks>
        /// <param name="pixel">Pixel coordinate</param>
        /// <param name="rayOrigin">Primary ray origin</param>
        /// <param name="rayDir">Primary ray direction</param>
        /// <param name="weights">(ground, cliff, snow) layer weights</param>
        /// <param name="masks">(steepness, altitude, normal.y)</param>
        private void TerrainDebugInfo(int2 pixel, float3 rayOrigin, float3 rayDir,
            out float3 weights, out float3 masks)
        {
            weights = new float3(0f);
            masks = new float3(0f);

            uint2 idData = entityIdBuffer[pixel.x + pixel.y * (int)width];
            if (idData.x == uint.MaxValue || (int)idData.x >= sdfObjects.Length) return;

            SDFObjectDTO sdf = sdfObjects[(int)idData.x];
            if (sdf.type != 9 || sdf.terrainDataIndex < 0 || sdf.terrainDataIndex >= terrainMetadata.Length) return;

            TerrainDTO meta = terrainMetadata[sdf.terrainDataIndex];
            float3 localNormal = WorldNormalToLocal(depthNormals[pixel].gba, sdf);
            float normalY = math.saturate(math.abs(localNormal.y));

            float depth = depthNormals[pixel].r * (worldData[0].farPlane - worldData[0].nearPlane);
            float3 hitPoint = rayOrigin + rayDir * depth;
            float3 localPos = ShaderMath.WorldToLocalPoint(
                hitPoint, sdf.position, sdf.rotation, sdf.scaling);
            float altitude = TerrainRendering.TerrainAltitude(localPos.y, meta.heightScale);

            // Report the masks the shading actually used: mode 2 warps/widens them, and
            // the warp only depends on the hit position and the noise scale, so it can be
            // reproduced exactly here. Modes 0 and 1 are byte-for-byte the old values.
            float maskNormalY = normalY;
            float maskAltitude = altitude;
            float4 cliffMask = meta.cliffMask;
            float4 snowMask = meta.snowMask;
            if (meta.detailParams2.x > 1.5f &&
                (meta.detailParams2.y > 0f || meta.detailParams2.z > 0f))
            {
                float noise = 0f;
                if (meta.detailParams2.y > 0f)
                    noise = TerrainRendering.Noised(localPos.xz * meta.detailParams.y).x;
                float debugFootprint = TerrainFootprint(depth, depthNormals[pixel].gba, -rayDir);
                TerrainWarpMasks(meta.detailParams2.y, meta.detailParams2.z, noise, debugFootprint,
                    ref maskNormalY, ref maskAltitude, ref cliffMask, ref snowMask);
            }

            masks = new float3(1.0f - maskNormalY, maskAltitude, maskNormalY);
            weights = TerrainRendering.TerrainLayerWeights(maskNormalY, maskAltitude, cliffMask, snowMask);
        }

        /// <summary>
        /// Reports what the grass contributed to a pixel's primary hit: whether the ray landed
        /// on a blade, how dense the grass is there and how high up the blade it hit. The
        /// terrain grass debug views read this, which lets the CLI compare a rendered grass
        /// mask against the reference implementation without decoding colours.
        /// </summary>
        /// <param name="pixel">Pixel coordinate</param>
        /// <param name="info">(1 = blade / 0.5 = terrain / 0 = sky, grass density,
        /// height up the blade, blade height in world units)</param>
        private void TerrainGrassInfo(int2 pixel, out float4 info)
        {
            info = new float4(0f);

            uint2 idData = entityIdBuffer[pixel.x + pixel.y * (int)width];
            if (idData.x == uint.MaxValue || (int)idData.x >= sdfObjects.Length) return;

            SDFObjectDTO sdf = sdfObjects[(int)idData.x];
            if (sdf.type != 9 || sdf.terrainDataIndex < 0 || sdf.terrainDataIndex >= terrainMetadata.Length) return;

            TerrainDTO meta = terrainMetadata[sdf.terrainDataIndex];
            float3 hitPoint = primaryPosition[pixel].xyz;
            float3 localPos = ShaderMath.WorldToLocalPoint(
                hitPoint, sdf.position, sdf.rotation, sdf.scaling);
            float4 terrainSample = SampleTerrainData(meta, localPos.xz, out int found);
            if (found == 0) return;

            float density = GrassDensity(meta, terrainSample);
            info = new float4(0.5f, density, 0f, 0f);
            if (meta.grassEnabled != 1) return;

            float distanceFade = GrassDistanceFade(meta, hitPoint);
            float heightFactor = GrassHeightFactor(meta, localPos.xz);
            float bladeHeight = GrassBladeHeight(meta, density, distanceFade, heightFactor);
            if (bladeHeight < TerrainGrass.MinBladeHeight) return;

            float3 wind = GrassWind(meta, localPos, bladeHeight);
            float bladeField = GrassFieldDistance(localPos.x, localPos.y, localPos.z, terrainSample.x,
                meta.grassParams.x, bladeHeight, meta.grassParams.z, meta.grassParams2.z,
                meta.grassParams2.y, (int)meta.grassParams2.w, wind.x, wind.y, wind.z);
            float terrainDistance = TerrainRendering.HeightfieldDistance(localPos.y, terrainSample);
            float heightAbove = localPos.y - terrainSample.x;

            float isBlade = localPos.y > terrainSample.x && bladeField < terrainDistance ? 1f : 0f;
            info = new float4(isBlade > 0f ? 1f : 0.5f, density,
                math.saturate(heightAbove / math.max(bladeHeight, TerrainGrass.MinBladeHeight)), bladeHeight);
        }

        #endregion normals
        #region lighting

        // --------------------
        // Lighting Calculation
        // --------------------

        // New soft-shadow technique:
        // Reference: https://iquilezles.org/articles/rmshadows/
        // New Version: https://www.shadertoy.com/view/tscSRS
        // New soft-shadow technique:
        // Reference: https://iquilezles.org/articles/rmshadows/
        // New Version: https://www.shadertoy.com/view/tscSRS
        //
        // Ported 1:1 from the original ComputeSharp implementation (Hlsl.* -> math.*,
        // .X/.Y/.Z -> .x/.y/.z). Do not "correct" the smoothstep(-1, 0, ...) mapping: the
        // penumbra shape is defined by it, together with the local-space step sizes produced by
        // ObjectSDF. Only additions are the receiver's own entity being skipped (self-shadow)
        // and the DivisionCompute spelling.
        private float3 SoftShadow(float3 pt, float3 dir, uint excludeID, float maxDistance)
        {
            float depth, dist, shadow = 1;
            int maxShadowRaySteps = worldData[0].maxShadowRaySteps;
            bool limited = maxDistance < SHADOW_RAY_UNLIMITED;
            for (int k = 0; k < sdfObjects.Length; k++)
            {
                SDFObjectDTO sdf = sdfObjects[k];
                if (sdf.shadowEffects.x == 0) continue;
                if (sdf.entityID == excludeID && sdf.type != 9) continue;

                float rayEnd = limited
                    ? math.min(sdf.shadowDistances.y, maxDistance)
                    : sdf.shadowDistances.y;
                depth = sdf.shadowDistances.x;
                // A soft-shadow caster contributes when penumbraDistance * dist / depth
                // drops below one, so a near miss can still darken the receiver. Only an
                // object farther from the whole shadow segment than testEnd /
                // penumbraDistance is mathematically unable to contribute. This expands
                // the exact bounding-sphere rejection (used by hard shadows) by the
                // maximum penumbra reach and rejects the many distant casters before
                // their per-object march starts.
                float testEnd = limited ? rayEnd : math.max(rayEnd + 100f, depth);
                if (testEnd < depth) continue;
                float padding = sdf.shadowDistances.z > EPSILON ? testEnd / sdf.shadowDistances.z : 0f;
                bool boundTested = sdf.shadowDistances.z > EPSILON && CanUseBoundsForAuxiliaryCull(sdf);
                bool boundRejected = boundTested &&
                    !RayTouchesShadowBounds(pt, dir, sdf.bounds, padding, depth, testEnd);
                if (boundRejected) continue;
                uint leafWord = LeafMaskForObject(sdf, pt, dir, depth, testEnd, padding + 0.01f);
                if (leafWord == 0u) continue;
                for (int i = 0; i < maxShadowRaySteps; ++i)
                {
                    // Point lights stop at the light itself. The extra check keeps the
                    // directional path bit-for-bit identical (it still samples at the
                    // far boundary, as it always did).
                    if (limited && depth > rayEnd) break;
                    dist = ObjectSDF(pt + depth * dir, sdf, 0, leafWord);
                    if (depth > rayEnd) break;
                    shadow = math.min(shadow, sdf.shadowDistances.z * dist / depth);
                    if (shadow <= -1f) return new float3(0f);
                    depth += math.clamp(dist, 0.025f, 100f); // Larger minimum step than 0.01
                }
            }
            shadow = math.max(shadow, -1f);
            return math.saturate(math.smoothstep(-1f, 0f, shadow)) * new float3(1f);
        }

        private float3 SoftShadowColored(float3 pt, float3 dir, uint excludeID, float maxDistance)
        {
            float shadow = 1f;
            float3 tint = new float3(1f);
            int maxShadowRaySteps = worldData[0].maxShadowRaySteps;
            bool limited = maxDistance < SHADOW_RAY_UNLIMITED;
            for (int k = 0; k < sdfObjects.Length; k++)
            {
                SDFObjectDTO sdf = sdfObjects[k];
                if (sdf.shadowEffects.x == 0) continue;
                if (sdf.entityID == excludeID && sdf.type != 9) continue;

                bool isGlass = sdf.hasRefraction == 1;
                float depth = sdf.shadowDistances.x;
                float rayEnd = limited
                    ? math.min(sdf.shadowDistances.y, maxDistance)
                    : sdf.shadowDistances.y;
                // Same conservative penumbra-reach rejection as SoftShadow; the glass
                // absorption branch also contributes only when the caster is within
                // 0.5 / penumbraDistance, a stricter bound than this one.
                float testEnd = limited ? rayEnd : math.max(rayEnd + 100f, depth);
                if (testEnd < depth) continue;
                float padding = sdf.shadowDistances.z > EPSILON ? testEnd / sdf.shadowDistances.z : 0f;
                // The glass tint branch still contributes out to dist = 0.5 / z, which
                // can exceed testEnd / z when the shadow segment is very short. With
                // penumbraDistance == 0 it evaluates at every distance, so no finite
                // bounds gate is valid at all.
                if (isGlass && sdf.shadowDistances.z > EPSILON)
                    padding = math.max(padding, 0.5f / sdf.shadowDistances.z);
                bool boundTested = sdf.shadowDistances.z > EPSILON && CanUseBoundsForAuxiliaryCull(sdf);
                bool boundRejected = boundTested &&
                    !RayTouchesShadowBounds(pt, dir, sdf.bounds, padding, depth, testEnd);
                if (boundRejected) continue;
                uint leafWord = LeafMaskForObject(sdf, pt, dir, depth, testEnd, padding + 0.01f);
                if (leafWord == 0u) continue;
                for (int i = 0; i < maxShadowRaySteps; ++i)
                {
                    if (depth > rayEnd) break;
                    float dist = ObjectSDF(pt + depth * dir, sdf, 0, leafWord);
                    if (isGlass)
                    {
                        // Inside glass dist is negative. The opaque march clamps it to the
                        // 0.025 minimum, which means a shadow ray crawls through a solid
                        // glass body at 0.025 units per step and never traverses enough of
                        // it to pick up a visible tint. March by |dist|: it grows towards the
                        // middle of the body and reaches the far face within the step budget,
                        // so the transmitted color is integrated over the real glass path.
                        // Only the glass tint uses this; the opaque penumbra march below is
                        // untouched, so the soft-shadow shape stays exactly as it was.
                        float glassStep = math.clamp(math.abs(dist), 0.025f, 100f);
                        float coverage = math.saturate(0.5f - dist * sdf.shadowDistances.z);
                        tint *= AbsorptionTransmittance(sdf.absorptionColor, sdf.absorptionDistance,
                            glassStep * coverage);
                        depth += glassStep;
                    }
                    else
                    {
                        float stepSize = math.clamp(dist, 0.025f, 100f);
                        shadow = math.min(shadow, sdf.shadowDistances.z * dist / depth);
                        if (shadow <= -1f) return new float3(0f);
                        depth += stepSize;
                    }
                }
            }

            shadow = math.max(shadow, -1f);
            float occlusion = math.saturate(math.smoothstep(-1f, 0f, shadow));
            // The old code blended the tint back towards white using a second penumbra
            // estimate. That estimate is near zero just inside the glass surface, so a
            // thin body lost most of its color before the light ever reached the receiver.
            // `tint` is already the integrated transmittance; applying it as-is is both
            // physically consistent and what makes the colored shadow read.
            return occlusion * tint;
        }

        /// <summary>
        /// Hard shadow - returns 1.0 for fully lit, 0.0 for fully shadowed.
        /// Fast and sharp, no penumbra.
        /// </summary>
        private float3 HardShadow(float3 pt, float3 dir, uint excludeID, float maxDistance)
        {
            float depth, dist;
            int maxShadowRaySteps = worldData[0].maxShadowRaySteps;
            bool limited = maxDistance < SHADOW_RAY_UNLIMITED;
            for (int k = 0; k < sdfObjects.Length; k++)
            {
                SDFObjectDTO sdf = sdfObjects[k];
                depth = sdf.shadowDistances.x;
                if (sdf.shadowEffects.x == 0) continue;
                if (sdf.entityID == excludeID && sdf.type != 9) continue;
                float rayEnd = limited
                    ? math.min(sdf.shadowDistances.y, maxDistance)
                    : sdf.shadowDistances.y;
                if (limited && CanUseBoundsForAuxiliaryCull(sdf))
                {
                    // The point-light march is bounded, so a caster whose bounding sphere
                    // misses the whole segment cannot produce a hit. Directional hard
                    // shadows deliberately keep their historical one-sample overshoot,
                    // so they are left untouched.
                    if (depth >= rayEnd) continue;
                    if (!RayTouchesShadowBounds(pt, dir, sdf.bounds, 0f, depth, rayEnd)) continue;
                }
                float hardLeafEnd = math.max(rayEnd + 100f, depth);
                uint hardLeafWord = LeafMaskForObject(sdf, pt, dir, depth, hardLeafEnd, 0.01f);
                if (hardLeafWord == 0u) continue;
                for (int i = 0; i < maxShadowRaySteps; ++i)
                {
                    // See SoftShadow: point lights stop before sampling past the light,
                    // directional lights keep the original far-boundary behaviour.
                    if (limited && depth >= rayEnd) break;
                    dist = ObjectSDF(pt + depth * dir, sdf, 0, hardLeafWord);
                    if (dist < EPSILON) return 0f;
                    if (depth >= rayEnd) break;
                    depth += dist;
                }
            }
            return 1f; // Max iterations reached, assume no shadow
        }

        /// <summary>
        /// Unified shadow function that selects the appropriate shadow type.
        /// </summary>
        private float3 CalculateShadow(float3 hitPoint, float3 normal, float3 lightDir, int shadowType,
            uint excludeID, float shadowBias, float maxDistance)
        {
            // Terrain passes a larger bias: its height field can shadow itself, and
            // a sub-millimetre offset would produce self-intersection acne.
            float3 shadowOrigin = hitPoint + normal * shadowBias;
            switch (shadowType)
            {
                case 0: // Hard shadows
                    return HardShadow(shadowOrigin, lightDir, excludeID, maxDistance);
                case 1: // Soft shadows
                    return SoftShadow(shadowOrigin, lightDir, excludeID, maxDistance);
                case 2: // Colored shadows
                    return SoftShadowColored(shadowOrigin, lightDir, excludeID, maxDistance);
                default:
                    return SoftShadow(shadowOrigin, lightDir, excludeID, maxDistance);
            }
        }

        /// <summary>
        /// Calculate lighting contribution from all lights
        /// </summary>
        private float3 CalculateLighting(float3 hitPoint, float3 geoNormal, float3 finalNormal, float3 viewDir,
            int2 shadowEffects, int shadowType, float specular, float reflectance,
            float3 baseCol, float metallic, float roughAlpha, uint excludeID, float shadowBias,
            int2 pixel)
        {
            float3 totalLight = new float3(0f);

            for (int i = 0; i < lights.Length; i++)
            {
                // Reset per light: a light that does not trace a shadow must not inherit the
                // previous light's shadow factor.
                float3 lightShadow = 1f;
                SDFLightDTO light = lights[i];
                if (light.type == 0) // Directional
                {
                    float3 lightDir = math.normalize(ShaderMath.RotateVector(new float3(0, 0, -1), light.rotation));
                    float3 lightColor = light.color.rgb * light.intensity;

                    float NoL = math.max(math.dot(finalNormal, lightDir), 0f);
                    if (NoL <= 0f) continue;

                    // Shadows
                    if (shadowEffects.y != 0) lightShadow = CalculateShadow(hitPoint, geoNormal, lightDir, shadowType, excludeID, shadowBias, SHADOW_RAY_UNLIMITED);
                    if (cloudShadowEnabled != 0)
                        lightShadow *= SampleAtmosphereCloudShadow(hitPoint, lightDir);
                    float3 brdf = PBR.BRDFMicrofacetFunction(lightDir, viewDir,
                        finalNormal, baseCol, metallic, roughAlpha, specular, reflectance, RECIPROCAL_PI, EPSILON);

                    // Apply shadow to the entire lighting contribution
                    totalLight += brdf * lightColor * NoL * lightShadow;
                }
                else if (light.type == 1) // Point
                {
                    float3 lightVec = light.position - hitPoint;
                    // A point light sitting on (or inside) a surface would otherwise divide
                    // by zero and produce NaN/Inf radiance and black blocks after denoising.
                    float distanceSq = math.max(math.dot(lightVec, lightVec), 0.0025f);
                    float distance = math.sqrt(distanceSq);
                    float3 lightDir = lightVec * math.rsqrt(distanceSq);
                    if (!IsFinite(lightDir)) lightDir = geoNormal;
                    float attenuation = math.min(math.rcp(distanceSq), 1000f);
                    float radiusFactor = math.saturate(1f - (distance / light.radius));
                    attenuation *= radiusFactor;

                    float NoL = math.max(math.dot(finalNormal, lightDir), 0f);
                    if (NoL <= 0f || attenuation <= 0f) continue;
                    float3 lightColor = light.color.rgb * light.intensity * attenuation;
                    lightColor = ClampRadiance(lightColor, 512f);

                    // Calculate shadow for point light. The ray must stop at the light:
                    // without this, any object behind the light is marched into and
                    // darkens the surface, which looks like the point light casting
                    // directional shadows from the far side of the scene.
                    if (shadowEffects.y != 0 && distance < light.radius * 2f)
                        lightShadow = CalculateShadow(hitPoint, geoNormal, lightDir, shadowType, excludeID, shadowBias, distance);

                    // Apply shadow to the entire BRDF result
                    float3 brdf = PBR.BRDFMicrofacetFunction(lightDir, viewDir,
                        finalNormal, baseCol, metallic, roughAlpha, specular, reflectance, RECIPROCAL_PI, EPSILON);
                    totalLight += brdf * lightColor * NoL * lightShadow;
                }
                else if (light.type == 2 || light.type == 3) // Area light (spherical / rectangular)
                {
                    totalLight += AreaLightContribution(light, hitPoint, viewDir, finalNormal, baseCol,
                        metallic, roughAlpha, specular, reflectance, shadowEffects.y != 0, shadowBias,
                        excludeID, i, pixel);
                }
            }

            return totalLight;
        }

        #endregion lighting

        #region ambient_occlusion

        // Ambient occlusion is the product of two independent estimates:
        //
        //   inter-object: the existing distance-to-the-second-closest-object approximation.
        //                 It has to scan the scene because the nearest surface may belong
        //                 to any other object.
        //   self:         the hit object's own SDF only. Because the hit object is already
        //                 known, this never scans the scene; it can afford a few probes or
        //                 hemisphere rays against that one field.
        //
        // Keeping the two separate is what makes self-occlusion affordable. Both use the
        // material's AO strength, range and falloff, so there are no extra material fields.

        /// <summary>
        /// Applies the material's ambient-occlusion falloff exponent. The default is 2,
        /// which DXC would otherwise lower to a log2/exp2 pair; a multiply is cheaper and
        /// agrees within rounding for the bounded [0,1] inputs used by AO.
        /// </summary>
        private static float AoFalloff(float value, float falloff)
        {
            if (falloff == 2f) return value * value;
            if (falloff == 1f) return value;
            return math.pow(value, falloff);
        }

        /// <summary>
        /// Distance-to-the-second-closest-object ambient occlusion. The hit object is
        /// excluded so its own field cannot occlude itself here.
        /// </summary>
        private float CalculateInterObjectAO(float3 hitPoint, float3 normal, uint excludeID, float3 aoValues)
        {
            float3 samplePoint = hitPoint + normal * EPSILON;
            float occlusionRadius = math.max(aoValues.y, EPSILON);
            // Keep the original signed-distance accumulation (a large negative value means
            // the sample is deep inside another object and is fully occluded). cullDist is
            // only the positive radius beyond which an object cannot affect the result, so
            // it starts at the AO range and tightens as closer objects are found.
            float worldDist = MIN_TRAVERSE_DIST;
            float cullDist = occlusionRadius;
            for (int i = 0; i < sdfObjects.Length; i++)
            {
                SDFObjectDTO curSDF = sdfObjects[i];
                if (curSDF.entityID == excludeID) continue;

                if (CanUseBoundsForAuxiliaryCull(curSDF))
                {
                    float4 bounds = curSDF.bounds;
                    float3 offset = samplePoint - bounds.xyz;
                    float reach = bounds.w + cullDist;
                    if (math.dot(offset, offset) > reach * reach) continue;
                }
                // Terrain's compact bound is the 1e9 sentinel. Its ceiling/outside lower
                // bound already carries the heightfield's 0.2 slope factor, so a point
                // farther than the current AO radius can skip the quadtree lookup.
                if (curSDF.type == 9 && TerrainLowerBound(curSDF, samplePoint, 0, out float terrainAO)
                    && terrainAO > cullDist) continue;

                float dist = ObjectSDF(samplePoint, curSDF, 0, 0xFFFFFFFFu);
                float absDist = math.abs(dist);
                if (absDist < worldDist)
                {
                    worldDist = dist;
                    // A negative result is already fully occluded and the original loop
                    // could never update it again (abs(dist) < negative is always false).
                    if (worldDist < 0f) break;
                    if (absDist < cullDist) cullDist = absDist;
                }
            }

            if (worldDist >= occlusionRadius) return 1f; // No object found within radius
            float occlusion = 1f - math.saturate(worldDist / occlusionRadius);
            occlusion = AoFalloff(occlusion, aoValues.z);
            return 1f - occlusion;
        }

        /// <summary>
        /// Cheap self-occlusion from the hit object's field along the shading normal:
        /// probes that see a surface above the tangent plane are in a crease or cavity.
        /// </summary>
        private float CalculateSelfAOFromSdf(float3 hitPoint, float3 normal, SDFObjectDTO sdf, float3 aoValues)
        {
            float range = math.max(aoValues.y, EPSILON);
            float falloff = math.max(aoValues.z, 0.0001f);
            float3 origin = hitPoint + normal * (EPSILON * REFLECTION_BIAS);

            float occlusion = 0f;
            float weightSum = 0f;
            for (int i = 0; i < SELF_AO_SDF_SAMPLES; i++)
            {
                float t = (i + 1f) / SELF_AO_SDF_SAMPLES;
                float h = range * t;
                float dist = ObjectSDF(origin + normal * h, sdf, 0, 0xFFFFFFFFu);
                // On a flat or convex surface the probe is at least h from the object.
                // Anything closer means geometry crosses the tangent plane above the hit.
                float localOcclusion = math.saturate((h - dist) / h);
                float weight = AoFalloff(math.saturate(1f - t), falloff);
                occlusion += localOcclusion * weight;
                weightSum += weight;
            }

            occlusion /= math.max(weightSum, 0.0001f);
            if (DsdfIsCertified(sdf) || DsdfIsSelfAoProbeSafe(sdf)) occlusion *= DSDF_SELF_AO_GAIN;
            return 1f - math.saturate(occlusion);
        }

        /// <summary>
        /// Directional self-occlusion: a small fixed set of cosine-weighted rays, each
        /// marched against the hit object's field up to the AO range.
        /// </summary>
        /// <remarks>
        /// The rays use only the known hit object, so the cost is <c>RAY_COUNT *
        /// RAY_STEPS</c> field evaluations of one object rather than a scene scan. The
        /// sample cone stays away from the horizon: grazing rays skim along a convex
        /// surface and would read their own field as a blocker before it curves away.
        /// </remarks>
        private float CalculateSelfAOFromRays(float3 hitPoint, float3 normal, SDFObjectDTO sdf, float3 aoValues)
        {
            float range = math.max(aoValues.y, EPSILON);
            float falloff = math.max(aoValues.z, 0.0001f);
            float3 origin = hitPoint + normal * (EPSILON * REFLECTION_BIAS);

            float3 up = math.abs(normal.y) < 0.999f ? new float3(0f, 1f, 0f) : new float3(1f, 0f, 0f);
            float3 tangent = math.normalize(math.cross(up, normal));
            float3 bitangent = math.cross(normal, tangent);

            float occlusion = 0f;
            for (int i = 0; i < SELF_AO_RAY_COUNT; i++)
            {
                // Stratified over the upper cone (z in about [0.5, 0.96]) with the golden
                // angle around it. A cosine-weighted hemisphere's lateral directions carry
                // little ambient energy, and keeping them out avoids tangent self-hits.
                float u = (i + 0.5f) / SELF_AO_RAY_COUNT;
                float z = math.sqrt(math.max(1f - u * 0.82f, 0f));
                float radial = math.sqrt(math.max(1f - z * z, 0f));
                float azimuth = i * 2.39996323f + 0.5f;
                float3 localDir = new float3(
                    radial * math.cos(azimuth),
                    radial * math.sin(azimuth),
                    z);
                float3 dir = tangent * localDir.x + bitangent * localDir.y + normal * localDir.z;

                // Start half a stratum in, then take at least one stratum per step. The
                // eight samples therefore span the full range even when the field says it
                // is safe to advance much faster; a field-safe advance is still used when
                // it is larger, so sphere tracing avoids marching through geometry.
                float stepSize = range / SELF_AO_RAY_STEPS;
                float t = math.max(stepSize * 0.5f, EPSILON * 4f);
                float hitDistance = range;
                bool occluded = false;
                for (int step = 0; step < SELF_AO_RAY_STEPS; step++)
                {
                    if (t >= range) break;
                    float dist = ObjectSDF(origin + dir * t, sdf, 0, 0xFFFFFFFFu);
                    if (dist < EPSILON * 2f)
                    {
                        hitDistance = t;
                        occluded = true;
                        break;
                    }
                    t += math.max(dist, stepSize);
                }

                if (occluded)
                    occlusion += AoFalloff(math.saturate(1f - hitDistance / range), falloff);
            }

            occlusion /= SELF_AO_RAY_COUNT;
            return 1f - math.saturate(occlusion);
        }

        /// <summary>
        /// Full AO for one surface point: inter-object and self occlusion multiplied,
        /// then scaled by the material's AO strength. Terrains already compute their own
        /// heightfield AO in <see cref="TerrainSurface"/>, so they skip the self probe and
        /// keep the previous min() with the terrain result.
        /// </summary>
        private float CalculateAmbientOcclusion(SDFObjectDTO sdf, float3 hitPoint, float3 normal, float terrainAO)
        {
            float aoValue = 1f;
            float strength = math.saturate(sdf.aoValues.x);
            if (strength > 0f)
            {
                float inter = CalculateInterObjectAO(hitPoint, normal, sdf.entityID, sdf.aoValues);
                float self = 1f;
            if (sdf.type != 9 && (selfAoMode == SELF_AO_MODE_SDF || selfAoMode == SELF_AO_MODE_RAYMARCH))
            {
                // The shading normal is flipped to face the ray. At an exactly tangent
                // silhouette that flip can put it on the inside of the object, making
                // both self estimators see the object's own surface. The SDF gradient
                // is the outward geometric normal and is the correct hemisphere for
                // occlusion, independent of which side the ray approaches from.
                // Conservative fields (fractals and DSDF graphs) do not return a true
                // Euclidean distance, so the SDF-sample AO would interpret their
                // underestimate as surface and draw contour bands. Trace the six short
                // AO rays instead; they depend on actual surface hits, not field magnitude.
                bool conservative = IsApproximateDistance(sdf);
                // Probe-safe conservative DSDF fields (smooth unions/subtract with a
                // small smoothing radius) also use the calibrated 5-probe SDF estimator; see
                // DsdfCertification.IsSelfAoProbeSafe. It is a quality heuristic for this
                // estimator only - it never enables cone tests, bounds culls or normal fast paths.
                bool probeSafe = conservative && DsdfIsSelfAoProbeSafe(sdf);
                // Certified exact DSDF fields support the cheap 5-sample SDF estimator in
                // both modes: for them the ray estimator's quantised 6-ray cone is both
                // slower and worse. It is calibrated by
                // DSDF_SELF_AO_GAIN. Other exact primitives keep the user-selected mode.
                bool useSdfSamples = (!conservative && (selfAoMode == SELF_AO_MODE_SDF || DsdfIsCertified(sdf)))
                    || probeSafe;
                float3 selfNormal = normal;
                if (!conservative || probeSafe)
                {
                    selfNormal = FastNormalSingleObject(hitPoint, sdf);
                    if (!IsFinite(selfNormal)) selfNormal = normal;
                }
                if (useSdfSamples)
                    self = CalculateSelfAOFromSdf(hitPoint, selfNormal, sdf, sdf.aoValues);
                else if (selfAoMode == SELF_AO_MODE_RAYMARCH || conservative)
                    self = CalculateSelfAOFromRays(hitPoint, selfNormal, sdf, sdf.aoValues);
            }
                aoValue = math.lerp(1f, inter * self, strength);
            }
            if (sdf.type == 9) aoValue = math.min(aoValue, terrainAO);
            return aoValue;
        }

        #endregion ambient_occlusion

        #region area_lights

        // -----------------------------------------------------------------------------
        // Area lights
        //
        // Reference: R. Ban, Cs. Balint and G. Valasek, "Area Lights in Signed Distance
        // Function Scenes", Eurographics 2019 short paper.
        //
        // Algorithm 2 of the paper (the minimal tangent cone search) is implemented 1:1 in
        // MinimalTangentCone below: a cone is built from the shaded point towards the
        // light's bounding sphere, and sphere tracing along its axis shrinks the cone
        // around the closest surface until the relative cone radius m stops decreasing.
        // m = 1 means nothing occludes the cone; m <= 0 means the surface crosses the axis.
        //
        // Spherical lights then use the paper's closed form (Section 4.1), which maps m
        // through smoothstep(0, 1, m/2 + 1/2) == ((m/2 + 1/2)^2 * (2 - m)). Rectangular
        // lights use the paper's numerical integration (Section 4.2): the largest occluder
        // found by the cone search becomes a planar proxy, so every light sample can be
        // tested with one dot product instead of a second shadow trace.
        //
        // Nothing here is shared with CalculateShadow: the penumbra and coloured shadow
        // styles of the point and directional lights keep their own code path untouched.
        // -----------------------------------------------------------------------------

        /// <summary>
        /// Distance to the closest shadow-casting surface, i.e. the paper's f. Objects that
        /// do not cast shadows are skipped, and so is the receiving object (except terrain,
        /// which has to be able to shadow itself).
        /// </summary>
        private float ShadowCasterSDF(float3 pt, uint excludeID, out int closest)
        {
            float minDist = MIN_TRAVERSE_DIST;
            float cullDist = MIN_TRAVERSE_DIST;
            closest = -1;
            for (int k = 0; k < sdfObjects.Length; k++)
            {
                SDFObjectDTO sdf = sdfObjects[k];
                if (sdf.shadowEffects.x == 0) continue;
                if (sdf.entityID == excludeID && sdf.type != 9) continue;

                bool canCull = CanUseBoundsForAuxiliaryCull(sdf);
                if (canCull)
                {
                    float4 bounds = sdf.bounds;
                    float3 offset = pt - bounds.xyz;
                    float reach = bounds.w + cullDist;
                    if (math.dot(offset, offset) > reach * reach) continue;
                }

                float dist = ObjectSDF(pt, sdf, 0, 0xFFFFFFFFu);
                if (dist < minDist)
                {
                    minDist = dist;
                    if (canCull) cullDist = math.abs(dist);
                    closest = k;
                }
            }
            return minDist;
        }

        /// <summary>
        /// Algorithm 2 of the paper: the minimal relative cone radius seen along a shadow
        /// cone's axis. The cone is shrunk every time a surface enters it, so the march
        /// skips the parts of the scene the shrunken cone no longer covers.
        /// </summary>
        /// <param name="origin">Cone apex (the offset shaded point).</param>
        /// <param name="dir">Unit direction of the cone axis, towards the light.</param>
        /// <param name="tanAlpha0">Tangent of the cone's original half opening angle.</param>
        /// <param name="tMax">Axis length to march, where the cone reaches the light.</param>
        /// <param name="epsilon">The paper's accuracy parameter.</param>
        /// <param name="excludeID">Receiving object, excluded from the caster set.</param>
        /// <param name="occluderObject">Index of the largest occluder found, -1 when none.</param>
        /// <param name="occluderT">Axis parameter of the closest point on that occluder.</param>
        /// <returns>m clamped to [-1, 1]; 1 = unobstructed, 0 = the surface touches the axis.</returns>
        private float MinimalTangentCone(float3 origin, float3 dir, float tanAlpha0, float tMax,
            float epsilon, uint excludeID, out int occluderObject, out float occluderT)
        {
            occluderObject = -1;
            occluderT = 0f;

            float m = 1f;
            float r0 = 0f;              // cone radius at the apex: the cone starts as a point
            float tanAlpha = tanAlpha0; // current (shrunken) cone half angle
            int maxSteps = worldData[0].maxShadowRaySteps;
            float minStep = math.max(tMax * 1e-4f, EPSILON * 10f);
            // Never sample the apex itself: the surface passes through it and a zero distance
            // there would read as a fully occluded cone.
            float t = minStep;
            // The paper's epsilon budgets how far the march may skip past a local minimum, so
            // it doubles as the over-relaxation of the accelerated sphere tracing step below.
            float relaxation = 1f + math.max(epsilon, 0f);
            for (int i = 0; i < maxSteps; i++)
            {
                if (t >= tMax) break;

                float f = ShadowCasterSDF(origin + dir * t, excludeID, out int closest);
                float coneRadius = t * tanAlpha0;

                // The occluder proxy is the first place the cone touches a surface: the plane
                // through that contact blocks exactly the radiance behind it, which is the
                // paper's edge-like assumption. (The deepest point would sit inside the
                // occluder once the cone is fully blocked.)
                if (occluderObject < 0 && f < coneRadius && closest >= 0)
                {
                    occluderObject = closest;
                    occluderT = t;
                }

                // m(t) = f / (r0 + t*tan(a0)): the relative cone radius. The paper's search is
                // the minimum of m along the axis, so every sample is a candidate.
                float mNew = math.clamp(f / math.max(coneRadius, EPSILON), -1f, 1f);
                if (mNew < m)
                {
                    m = mNew;
                    // The surface fully crosses the cone: no shading term can recover from it.
                    if (m <= -1f) break;
                }

                // Pocket the current minimum: shrinking the cone so it no longer intersects
                // the surface here bounds how much of a later minimum the march can skip.
                float coneDist = f - r0 - t * tanAlpha;
                if (coneDist < epsilon * coneRadius)
                {
                    float shrink = math.max(m - epsilon, 0f);
                    tanAlpha = shrink * tanAlpha0;
                }

                // Accelerating Sphere Tracing (Balint & Valasek 2018) steps by the cone
                // condition divided by its Lipschitz constant; plain sphere tracing (|f|)
                // keeps narrow cones from crawling, and |f| penetrates an occluder once the
                // cone is blocked, which is what lets m go negative (a fully hidden light).
                float surfaceStep = f >= 0f ? f : -f;
                float stepSize = math.max(coneDist / (1f + tanAlpha), surfaceStep) * relaxation;
                t += math.max(stepSize, minStep);
            }

            return m;
        }

        /// <summary>
        /// Direct illumination from an area light: one minimal tangent cone search plus the
        /// paper's shading for the light's shape. Section 4.1 for spherical emitters (closed
        /// form visibility), Section 4.2 for rectangular ones (numerical integration of
        /// Equation 1 against a planar proxy of the largest occluder).
        /// </summary>
        /// <remarks>
        /// Both shapes share this single entry point on purpose: the cone search contains the
        /// inlined scene SDF, so giving each shape its own copy of it roughly doubles the
        /// front-end cost of the already very large raymarch shader.
        /// The paper samples directions inside the cone towards the bounding sphere and tests
        /// whether they hit the rectangle; sampling the rectangle's area instead integrates
        /// the same estimate with far less variance, which is what keeps the penumbra clean at
        /// the low sample counts an editor frame can afford.
        /// </remarks>
        private float3 AreaLightContribution(SDFLightDTO light, float3 hitPoint, float3 viewDir,
            float3 finalNormal, float3 baseCol, float metallic, float roughAlpha, float specular,
            float reflectance, bool traceShadows, float shadowBias, uint excludeID, int lightIndex,
            int2 pixel)
        {
            float3 forward = math.normalize(ShaderMath.RotateVector(new float3(0f, 0f, -1f), light.rotation));
            float3 lightNormal = -forward; // emission direction: away from the lit side, into the scene
            float3 axisX = ShaderMath.RotateVector(new float3(1f, 0f, 0f), light.rotation);
            float3 axisY = ShaderMath.RotateVector(new float3(0f, 1f, 0f), light.rotation);

            bool isRect = light.type == 3;
            float2 halfExtent = new float2(math.max(light.size.x, 1e-4f), math.max(light.size.y, 1e-4f));
            float3 toCenter = light.position - hitPoint;
            float centerDistance = math.length(toCenter);
            if (centerDistance <= 1e-4f) return new float3(0f);
            float3 axisDir = toCenter / centerDistance;

            // Cone tangent to the emitter's bounding sphere: the sphere's radius for a
            // spherical light, the rectangle's half diagonal for a rectangular one.
            // tMax is the distance from the receiver to the tangent point on that sphere.
            float emitterRadius = isRect ? math.length(halfExtent) : math.max(light.radius, EPSILON);
            float3 origin = hitPoint + finalNormal * shadowBias;
            float tMax = math.sqrt(math.max(centerDistance * centerDistance - emitterRadius * emitterRadius, EPSILON));

            float m = 1f;
            int occluderObject = -1;
            float occluderT = 0f;
            if (traceShadows)
            {
                if (centerDistance > emitterRadius * 1.01f)
                {
                    m = MinimalTangentCone(origin, axisDir, emitterRadius / tMax, tMax, light.epsilon,
                        excludeID, out occluderObject, out occluderT);
                }
                else
                {
                    // The receiver is inside the emitter's bounding sphere, so no tangent cone
                    // exists. A rectangular emitter can still be shadowed here: a receiver may
                    // be outside the rectangle but inside its half-diagonal bounding sphere.
                    // March a zero-width cone (a shadow ray) to the light centre instead. With
                    // tanAlpha0 = 0 the relative radius is f / EPSILON, so a caster on the axis
                    // drives m to -1 and the light is blocked; the rectangle path then tests
                    // its samples against that occluder's plane proxy as usual.
                    m = MinimalTangentCone(origin, axisDir, 0f, centerDistance, light.epsilon,
                        excludeID, out occluderObject, out occluderT);
                }
            }

            if (!isRect)
            {
                // Section 4.1: smoothstep(0, 1, m/2 + 1/2) is identically
                // ((m/2 + 1/2)^2 * (2 - m)), the closed form the paper uses in place of the
                // exact circular integral of the visibility.
                float visibility = traceShadows ? math.smoothstep(0f, 1f, 0.5f + 0.5f * m) : 1f;
                float attenuation = math.rcp(math.max(centerDistance * centerDistance, EPSILON));
                if (light.range > 0f) attenuation *= math.saturate(1f - centerDistance / light.range);
                float NoL = math.max(math.dot(finalNormal, axisDir), 0f);
                if (NoL <= 0f || attenuation <= 0f) return new float3(0f);
                float3 brdf = PBR.BRDFMicrofacetFunction(axisDir, viewDir, finalNormal, baseCol,
                    metallic, roughAlpha, specular, reflectance, RECIPROCAL_PI, EPSILON);
                return brdf * (light.color.rgb * (light.intensity * attenuation * NoL * visibility));
            }

            // Section 4.2: the largest occluder found by the cone search becomes a plane, so
            // each light sample costs one dot product instead of another shadow trace.
            bool hasOccluder = occluderObject >= 0 && m < 1f;
            float3 occluderPoint = origin;
            float3 occluderNormal = new float3(0f, 1f, 0f);
            if (hasOccluder)
            {
                occluderPoint = origin + axisDir * occluderT;
                occluderNormal = FastNormalSingleObject(occluderPoint, sdfObjects[occluderObject]);
            }

            int samples = (int)math.clamp(light.samples, 1f, 64f);
            float3 sum = new float3(0f);
            for (int s = 0; s < samples; s++)
            {
                // Low-discrepancy sample over the rectangle, offset per pixel and per light
                // so neighbouring pixels do not use the same set of points.
                int sampleIndex = pixel.x * 73 + pixel.y * 9277 + lightIndex * 3571 + s * 1237 + 17;
                float2 u = PBR.Halton2D(sampleIndex);
                float3 samplePoint = light.position
                    + axisX * ((u.x * 2f - 1f) * halfExtent.x)
                    + axisY * ((u.y * 2f - 1f) * halfExtent.y);

                float3 toSample = samplePoint - hitPoint;
                float distanceSquared = math.dot(toSample, toSample);
                if (distanceSquared <= 1e-8f) continue;
                float3 lightDir = toSample / math.sqrt(distanceSquared);

                float cosLight = -math.dot(lightNormal, lightDir);
                if (cosLight <= 0f) continue;
                float NoL = math.dot(finalNormal, lightDir);
                if (NoL <= 0f) continue;

                float visibility = 1f;
                if (hasOccluder)
                {
                    // Planar/edge proxy of the largest occluder: a light sample is hidden
                    // when it sits behind the plane through the closest approach point.
                    visibility = math.dot(samplePoint - occluderPoint, occluderNormal) > 0f ? 1f : 0f;
                }

                float falloff = distanceSquared;
                if (light.range > 0f)
                {
                    float rangeFactor = math.saturate(1f - math.sqrt(distanceSquared) / light.range);
                    if (rangeFactor <= 0f) continue;
                    falloff = distanceSquared / rangeFactor;
                }

                float3 brdf = PBR.BRDFMicrofacetFunction(lightDir, viewDir, finalNormal, baseCol,
                    metallic, roughAlpha, specular, reflectance, RECIPROCAL_PI, EPSILON);
                sum += brdf * (visibility * cosLight * NoL / falloff);
            }

            // intensity is a power-like scale (see AreaLight), so it replaces the emitter
            // radiance times its area: the light keeps the brightness of a point light of
            // the same intensity while its extent only softens the shadow.
            return sum * (light.color.rgb * (light.intensity / samples));
        }

        #endregion area_lights

        #region pbr_workflow

        private void SampleSurfaceMaterial(
            float3 hitPoint, float3 geoNormal, SDFObjectDTO sdf, float depth,
            out float3 localPos, out float3 blend, out float3 albedo,
            out float metallic, out float roughness, out float3 finalNormal, out float3 emission)
        {
            localPos = ShaderMath.WorldToLocalPoint(hitPoint, sdf.position, sdf.rotation, sdf.scaling);
            float3 localGeoNormal = WorldNormalToLocal(geoNormal, sdf);
            // DSDF materials carry their emission colour/strength in the DTO; regular
            // materials have a black emissionColor and sample the emissive map below.
            float3 materialEmission = sdf.emissionColor * sdf.emissionStrength;
            // Most objects, including all three objects in the default world, have no
            // texture maps. Triplanar weights are expensive (three vector powers) and
            // every sample helper would immediately return its fallback, so take the
            // untextured material straight from the DTO. The normal round-trip is kept
            // identical to the untextured normal-map path.
            if (sdf.albedoTexMetaID < 0 && sdf.normalTexMetaID < 0 &&
                sdf.roughTexMetaID < 0 && sdf.metalTexMetaID < 0 && sdf.emissionTexMetaID < 0)
            {
                blend = new float3(0f);
                albedo = sdf.color.rgb;
                metallic = sdf.metallic;
                roughness = math.max(sdf.roughness, 0.045f);
                finalNormal = LocalNormalToWorld(localGeoNormal, sdf);
                emission = materialEmission;
                return;
            }
            blend = TriplanarWeights(localGeoNormal, sdf.triplanarBlend);
            float scale = math.rcp(math.max(sdf.texTilingOffset.x, EPSILON));
            float2 uvOffset = sdf.texTilingOffset.zw;

            float mipLevel = 0f;
            // Mip selection follows the albedo map when present; an emission-only material
            // falls back to the emissive map so it does not sample at full resolution forever.
            int primaryTex = sdf.albedoTexMetaID >= 0 ? sdf.albedoTexMetaID : sdf.emissionTexMetaID;
            if (primaryTex >= 0)
                mipLevel = EstimateMipLevel(depth, scale, textureMetadata[primaryTex].resolution);

            albedo = SampleTriplanarMip(sdf.albedoTexMetaID, localPos, blend, scale, uvOffset, mipLevel, sdf.color).rgb;
            metallic = SampleTriplanarScalarMip(sdf.metalTexMetaID, localPos, blend, scale, uvOffset, mipLevel, sdf.metallic);
            roughness = math.max(SampleTriplanarScalarMip(sdf.roughTexMetaID, localPos, blend, scale, uvOffset, mipLevel, sdf.roughness), 0.045f);

            // Same emission semantics as the DSDF previews: rgb * strength, and a zero
            // strength or black colour contributes nothing. A regular material's emission
            // comes from its emissive map; DSDF materials use materialEmission above.
            emission = materialEmission;
            if (sdf.emissionTexMetaID >= 0)
            {
                float4 emissive = SampleTriplanarMip(sdf.emissionTexMetaID, localPos, blend, scale, uvOffset,
                    mipLevel, new float4(0f, 0f, 0f, 1f));
                emission += emissive.rgb * sdf.emissionStrength;
            }

            float3 localFinalNormal = SampleNormalTriplanarMip(sdf.normalTexMetaID, localPos, localGeoNormal, blend, scale, uvOffset, sdf.normalStrength, mipLevel);
            finalNormal = LocalNormalToWorld(localFinalNormal, sdf);
        }

        #endregion pbr_workflow
        #region sky

        private const float AtmosphereSkyCalibration = 0.12f;

        /// <summary>
        /// Samples the prebuilt equirectangular procedural sky environment for <paramref name="viewDir"/>.
        /// The atmosphere LUT builder writes rows compressed toward the horizon (v=0 is zenith,
        /// v=0.5 the horizon, v=1 nadir); x wraps around world +Y. The map's alpha is the
        /// scalar sun transmittance, used for the per-pixel sun disc (which would alias badly
        /// in a 192x108 map).
        /// </summary>
        private float3 GetProceduralAtmosphereSky(float3 viewDir)
        {
            SDFWorldDTO world = worldData[0];
            float3 dir = math.normalize(viewDir + new float3(1e-7f, 1e-7f, 1e-7f));
            float3 sunDir = math.normalize(world.mainLightDir + new float3(1e-6f, 1e-6f, 1e-6f));
            float y = math.clamp(dir.y, -1f, 1f);
            float signY = y >= 0f ? 1f : -1f;
            float v = 0.5f - 0.5f * signY * math.sqrt(math.abs(y));
            float u = math.atan2(dir.x, dir.z) / 6.28318530718f + 0.5f;
            float4 skySample = atmosphereSkyView.SampleLevel(new float2(u, v), 0f);
            float3 sky = skySample.rgb * (world.sunColor.rgb * (world.sunIntensity * world.atmosphereExposure * AtmosphereSkyCalibration));

            float disc = AtmosphereMath.LimbDarkenedSun(dir, sunDir, world.sunDiscSize, world.sunFalloff);
            if (disc > 0f)
            {
                sky += world.sunColor.rgb * (world.sunIntensity * world.atmosphereExposure * 25f * disc * skySample.a);
            }
            return sky;
        }

        /// <summary>
        /// Gets the sky color based on the configured sky mode.
        /// </summary>
        private float3 GetSkyColor(float3 viewDir)
        {
            SDFWorldDTO world = worldData[0];
            if (world.skyType == 3)
                return GetProceduralAtmosphereSky(viewDir);

            float3 sky;
            if (world.skyType == 0) sky = AddAtmosphericScattering(viewDir, world.skyColor.rgb * world.skyIntensity, world.mainLightDir);
            else if (world.skyType == 1) sky = AddAtmosphericScattering(viewDir, GetGradientSkyColor(viewDir, world), world.mainLightDir);
            else if (world.skyType == 2) sky = GetHDRISkyColor(viewDir, world);
            else sky = world.skyColor.rgb * world.skyIntensity;

            return AddSun(sky, viewDir, world);
        }

        /// <summary>
        /// Adds a limb-darkened sun disc plus a soft halo on top of any sky type.
        /// </summary>
        private static float3 AddSun(float3 sky, float3 viewDir, SDFWorldDTO world)
        {
            float3 sunDir = math.normalize(world.mainLightDir + new float3(1e-5f, 1e-5f, 1e-5f));
            float3 sunColor = world.sunColor.rgb * world.sunIntensity;

            float disc = AtmosphereMath.LimbDarkenedSun(viewDir, sunDir, world.sunDiscSize, world.sunFalloff);
            float sunAmount = math.saturate(math.dot(viewDir, sunDir));

            // Disc plus a broad glow so the sun reads on bright HDRI skies too
            sky += sunColor * disc * 40f;
            sky += sunColor * Sixteenth(sunAmount) * 0.08f;
            return sky;
        }

        /// <summary>
        /// Computes gradient sky color based on view direction.
        /// </summary>
        private static float3 GetGradientSkyColor(float3 viewDir, SDFWorldDTO world)
        {
            float3 dir = math.normalize(viewDir);
            float y = dir.y;

            // Map to 0-1 range
            float t = y * 0.5f + 0.5f;
            t = math.saturate(t);

            // Sample the gradient
            float3 bottom = world.bottomSkyColor.rgb;
            float3 middle = world.middleSkyColor.rgb;
            float3 top = world.topSkyColor.rgb;

            float3 color;
            if (t < 0.5f)
            {
                // Bottom to middle
                float u = t / 0.5f;
                color = math.lerp(bottom, middle, u);
            }
            else
            {
                // Middle to top
                float u = (t - 0.5f) / 0.5f;
                color = math.lerp(middle, top, u);
            }

            // Optional: Add horizon glow
            float horizonGlow = 1f - Fourth(math.abs(y));
            float3 horizonColor = new float3(1f, 0.8f, 0.5f) * 0.3f;
            color += horizonColor * horizonGlow * 0.2f;

            // Apply intensity
            return color * world.skyIntensity;
        }

        /// <summary>
        /// Gets HDRI sky color (placeholder for now).
        /// </summary>
        private float3 GetHDRISkyColor(float3 viewDir, SDFWorldDTO world)
        {
            int texId = world.hdriTexMetaID;
            if (texId < 0 || texId >= textureMetadata.Length)
                return world.skyColor.rgb * world.skyIntensity; // fallback

            float3 fallback = world.skyColor.rgb * world.skyIntensity;
            if (!IsFinite(viewDir))
                return fallback;

            int layout = textureMetadata[texId].cubemapLayout;
            float3 sampled = SampleCubemap(texId, viewDir, layout);
            if (!IsFinite(sampled))
                return fallback;
            return sampled * world.skyIntensity;
        }

        private float3 SampleCubemap(int texId, float3 direction, int layout)
        {
            // Normalise defensively. A degenerate HDR lookup direction (or one produced by
            // a bad normal) used to turn into a NaN UV, an out-of-bounds texel fetch and a
            // black square that the denoiser then smeared over its 5x5 kernel.
            float directionLength = math.length(direction);
            if (!IsFinite(directionLength) || directionLength < 1e-6f)
                return new float3(0f);
            direction = direction / directionLength;

            if (layout == 1) // For Equirectangular (panorama)
            {
                // acos(1.0000001) is NaN; clamp the pole so a straight-up reflection does
                // not produce a NaN texel.
                float poleY = math.clamp(direction.y, -0.99999f, 0.99999f);
                float theta = math.atan2(direction.z, direction.x); // -PI to PI
                float phi = math.acos(poleY); // 0 to PI
                float u = (theta + PI) / (2f * PI);
                float v = phi / PI;
                return SampleTextureBilinear(texId, new float2(u, v), new float4(0f)).rgb;
            }
            else if (layout == 2) // Horizontal cross (4 wide x 3 tall grid)
            {
                float3 absDir = math.abs(direction);
                float maxComp = math.max(absDir.x, math.max(absDir.y, absDir.z));

                int faceCol, faceRow;
                float2 faceUV;

                if (maxComp == absDir.x && direction.x > 0) { faceUV = new float2(-direction.z, -direction.y) / absDir.x; faceCol = 2; faceRow = 1; } // +X
                else if (maxComp == absDir.x) { faceUV = new float2(direction.z, -direction.y) / absDir.x; faceCol = 0; faceRow = 1; } // -X
                else if (maxComp == absDir.y && direction.y > 0) { faceUV = new float2(direction.x, direction.z) / absDir.y; faceCol = 1; faceRow = 0; } // +Y
                else if (maxComp == absDir.y) { faceUV = new float2(direction.x, -direction.z) / absDir.y; faceCol = 1; faceRow = 2; } // -Y
                else if (direction.z > 0) { faceUV = new float2(direction.x, -direction.y) / absDir.z; faceCol = 1; faceRow = 1; } // +Z
                else { faceUV = new float2(-direction.x, -direction.y) / absDir.z; faceCol = 3; faceRow = 1; } // -Z

                faceUV = faceUV * 0.5f + 0.5f;
                float2 globalUV = new float2((faceCol + faceUV.x) / 4f, (faceRow + faceUV.y) / 3f);
                return SampleTextureBilinear(texId, globalUV, new float4(0f)).rgb;
            }
            else if (layout == 3) // Vertical cross (3 wide x 4 tall grid)
            {
                float3 absDir = math.abs(direction);
                float maxComp = math.max(absDir.x, math.max(absDir.y, absDir.z));

                int faceCol, faceRow;
                float2 faceUV;

                if (maxComp == absDir.x && direction.x > 0) { faceUV = new float2(-direction.z, -direction.y) / absDir.x; faceCol = 2; faceRow = 1; } // +X
                else if (maxComp == absDir.x) { faceUV = new float2(direction.z, -direction.y) / absDir.x; faceCol = 0; faceRow = 1; } // -X
                else if (maxComp == absDir.y && direction.y > 0) { faceUV = new float2(direction.x, direction.z) / absDir.y; faceCol = 1; faceRow = 0; } // +Y
                else if (maxComp == absDir.y) { faceUV = new float2(direction.x, -direction.z) / absDir.y; faceCol = 1; faceRow = 2; } // -Y
                else if (direction.z > 0) { faceUV = new float2(direction.x, -direction.y) / absDir.z; faceCol = 1; faceRow = 1; } // +Z
                else { faceUV = new float2(-direction.x, direction.y) / absDir.z; faceCol = 1; faceRow = 3; } // -Z, bottom cell

                faceUV = faceUV * 0.5f + 0.5f;
                float2 globalUV = new float2((faceCol + faceUV.x) / 3f, (faceRow + faceUV.y) / 4f);
                return SampleTextureBilinear(texId, globalUV, new float4(0f)).rgb;
            }
            else return SampleTextureBilinear(texId, new float2(0.5f, 0.5f), new float4(0f)).rgb; // Fallback
        }

        /// <summary>
        /// Adds atmospheric scattering to the sky (optional enhancement).
        /// </summary>
        private static float3 AddAtmosphericScattering(float3 viewDir, float3 skyColor, float3 sunDir)
        {
            // Simple Rayleigh scattering approximation
            float sunDot = math.max(math.dot(viewDir, sunDir), 0.0f);
            float scattering = Cube(sunDot) * 0.5f;

            // Add warm sun color to scattering
            float3 sunColor = new float3(1.0f, 0.7f, 0.3f);
            return skyColor + sunColor * scattering * 0.3f;
        }

        #endregion sky
        #region raymarching

        // --------------------
        // Prototype fixed-terrain hierarchical traversal
        // --------------------

        /// <summary>Ray-versus-AABB interval (no padding; caller clamps to the clipped range).</summary>
        private static bool RayHitsAabbInterval(float3 origin, float3 dir, float3 mn, float3 mx,
            out float tEnter, out float tExit)
        {
            float3 inv = new float3(
                math.abs(dir.x) < 1e-8f ? 1e8f : 1f / dir.x,
                math.abs(dir.y) < 1e-8f ? 1e8f : 1f / dir.y,
                math.abs(dir.z) < 1e-8f ? 1e8f : 1f / dir.z);
            float3 t0 = (mn - origin) * inv;
            float3 t1 = (mx - origin) * inv;
            float3 tmin = math.min(t0, t1);
            float3 tmax = math.max(t0, t1);
            tEnter = math.max(math.max(tmin.x, tmin.y), tmin.z);
            tExit = math.min(math.min(tmax.x, tmax.y), tmax.z);
            return tEnter <= tExit;
        }

        /// <summary>
        /// Finds the one terrain object (index 0) whose max-height grid and layout are
        /// usable for this ray: a fixed streamed quadtree with valid bounds or an infinite
        /// clipmap with a placed traversal grid. Other terrains, legacy single-heightmap
        /// terrains and non-bilinear/grass terrains stay in the generic field unchanged.
        /// </summary>
        private bool FindTraversalTerrain(uint4 mask, out int index, out SDFObjectDTO sdf, out TerrainDTO meta)
        {
            index = -1;
            sdf = default(SDFObjectDTO);
            meta = default(TerrainDTO);
            if (terrainTraversal == 0) return false;
            int count = sdfObjects.Length;
            for (int i = 0; i < count && i < 128; i++)
            {
                bool inMask;
                if (i < 32) inMask = (mask.x & (1u << i)) != 0u;
                else if (i < 64) inMask = (mask.y & (1u << (i - 32))) != 0u;
                else if (i < 96) inMask = (mask.z & (1u << (i - 64))) != 0u;
                else inMask = (mask.w & (1u << (i - 96))) != 0u;
                if (!inMask) continue;

                SDFObjectDTO candidate = sdfObjects[i];
                if (candidate.type != 9 || candidate.terrainDataIndex < 0
                    || candidate.terrainDataIndex >= terrainMetadata.Length) continue;
                TerrainDTO m = terrainMetadata[candidate.terrainDataIndex];
                bool layoutValid = m.worldSpace == 0
                    ? m.boundsParams.y > 0.5f
                    : m.worldSpace == 1 && m.boundsParams.z > 0.5f;
                if (m.levels <= 1 || m.terrainIndex != 0 || m.traversalParams.y < 2f
                    || !layoutValid || m.boundsParams.w > 0.5f) continue;
                // The grid is world-axis aligned in local XZ; rotation, negative or
                // non-uniform scaling would invalidate it.
                if (math.abs(candidate.rotation.x) + math.abs(candidate.rotation.y)
                    + math.abs(candidate.rotation.z) > 1e-4f) continue;
                float3 s = candidate.scaling;
                if (s.x <= 0f || s.y <= 0f || s.z <= 0f) continue;
                float smallest = math.min(s.x, math.min(s.y, s.z));
                float largest = math.max(s.x, math.max(s.y, s.z));
                if (largest > smallest * 1.02f) continue;
                index = i;
                sdf = candidate;
                meta = m;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Terrain-only sphere trace of the shared field over one grid-cell interval. Keeps
        /// the existing terrain LOD/sampling arithmetic and only narrows the marched range.
        /// </summary>
        private float TraceTerrainFieldRange(SDFObjectDTO sdf, float3 origin, float3 dir,
            float t0, float t1, out int steps)
        {
            steps = 0;
            float camScreenDist = worldData[0].camScreenDist;
            float3 p = origin + dir * t0;
            float d = ObjectSDF(p, sdf, 0, 0xFFFFFFFFu);
            steps++;
            if (d <= 0f) return t0;

            float t = t0;
            // Budget the whole remaining AABB span, not just one grid cell: restarting the
            // trace at cell boundaries could hit the step cap inside a cell and then report
            // a false hit at the boundary (wrong normal/shadow).
            for (int i = 0; i < 256; i++)
            {
                float hitEps = (t < 10f) ? EPSILON
                    : ShaderMath.AdaptiveEpsilon(t, width, height, camScreenDist, EPSILON);
                if (d < hitEps)
                {
                    // Small refinement so the returned point sits on the same side of the
                    // surface as the generic RefineHit path.
                    for (int r = 0; r < 6 && d > REFINE_EPSILON; r++)
                    {
                        float nt = t + d;
                        if (nt > t1) break;
                        float nd = ObjectSDF(origin + dir * nt, sdf, 0, 0xFFFFFFFFu);
                        steps++;
                        if (nd <= 0f)
                        {
                            float lo = t;
                            float hi = nt;
                            for (int b = 0; b < 8; b++)
                            {
                                float mid = (lo + hi) * 0.5f;
                                float dm = ObjectSDF(origin + dir * mid, sdf, 0, 0xFFFFFFFFu);
                                steps++;
                                if (dm > 0f) lo = mid; else hi = mid;
                            }
                            return lo;
                        }
                        t = nt;
                        d = nd;
                    }
                    return t;
                }

                float next = t + d;
                if (next >= t1)
                {
                    float dEnd = ObjectSDF(origin + dir * t1, sdf, 0, 0xFFFFFFFFu);
                    steps++;
                    if (dEnd <= 0f)
                    {
                        float lo = t;
                        float hi = t1;
                        for (int b = 0; b < 8; b++)
                        {
                            float mid = (lo + hi) * 0.5f;
                            float dm = ObjectSDF(origin + dir * mid, sdf, 0, 0xFFFFFFFFu);
                            steps++;
                            if (dm > 0f) lo = mid; else hi = mid;
                        }
                        return lo;
                    }
                    return -1f;
                }

                float lastSafe = t;
                t = next;
                d = ObjectSDF(origin + dir * t, sdf, 0, 0xFFFFFFFFu);
                steps++;
                if (d <= 0f)
                {
                    float lo = lastSafe;
                    float hi = t;
                    for (int b = 0; b < 8; b++)
                    {
                        float mid = (lo + hi) * 0.5f;
                        float dm = ObjectSDF(origin + dir * mid, sdf, 0, 0xFFFFFFFFu);
                        steps++;
                        if (dm > 0f) lo = mid; else hi = mid;
                    }
                    return lo;
                }
            }
            return -1f;
        }

        /// <summary>
        /// Dedicated terrain raycast: 2D grid DDA against the CPU-built cell maxima, then a
        /// terrain-only trace from the first cell whose maximum the ray can reach. Fixed
        /// terrain is clipped to its AABB. Infinite terrain has no AABB: the ray starts
        /// inside the camera-following grid, and a ray that leaves the grid without finding
        /// a candidate continues with the ordinary terrain field, which also covers the flat
        /// sea-level fallback outside the loaded clipmap. Sets <paramref name="terrainIndex"/>
        /// to the accelerated object even on a miss so the caller can remove it from the
        /// generic candidate mask.
        /// </summary>
        private bool TraceTerrainRay(float3 origin, float3 dir, float farT, uint4 mask,
            out int terrainIndex, out float hitT, out int steps)
        {
            terrainIndex = -1;
            hitT = 0f;
            steps = 0;
            if (!FindTraversalTerrain(mask, out int index, out SDFObjectDTO sdf, out TerrainDTO meta))
                return false;
            terrainIndex = index;
            bool infinite = meta.worldSpace == 1;
            float tStart;
            float tEnd;
            if (!infinite)
            {
                if (!TerrainWorldAabb(sdf, out float3 mn, out float3 mx)) { terrainIndex = -1; return false; }
                if (!RayHitsAabbInterval(origin, dir, mn, mx, out float tEnter, out float tExit)) return false;
                tStart = math.max(tEnter, worldData[0].nearPlane);
                tEnd = math.min(tExit, farT);
            }
            else
            {
                tStart = math.max(worldData[0].nearPlane, 0f);
                tEnd = farT;
            }
            if (tStart > tEnd) return false;

            int gridRes = (int)meta.traversalParams.y;
            float scale = sdf.scaling.x;
            float cell = meta.traversalParams.z * scale;
            float2 gridMin = new float2(
                sdf.position.x + meta.traversalGridOrigin.x * scale,
                sdf.position.z + meta.traversalGridOrigin.y * scale);
            float2 dirXZ = new float2(dir.x, dir.z);
            float2 originXZ = new float2(origin.x, origin.z);
            float2 g = (originXZ + dirXZ * tStart - gridMin) / cell;
            if (infinite && (g.x < 0f || g.y < 0f || g.x >= gridRes || g.y >= gridRes))
            {
                // The infinite grid is a camera-following window, not an AABB. A ray that
                // starts outside it (for example a reflection from a distant hit) still has
                // to see the whole terrain field, including the flat fallback plane.
                float tHit = TraceTerrainFieldRange(sdf, origin, dir, tStart, tEnd, out int localSteps);
                steps = localSteps;
                if (tHit >= 0f) { hitT = tHit; return true; }
                return false;
            }
            int2 ci = new int2((int)math.floor(g.x), (int)math.floor(g.y));
            if (!infinite)
            {
                if (ci.x < 0) ci.x = 0; else if (ci.x >= gridRes) ci.x = gridRes - 1;
                if (ci.y < 0) ci.y = 0; else if (ci.y >= gridRes) ci.y = gridRes - 1;
            }

            int2 step2 = new int2(dir.x >= 0f ? 1 : -1, dir.z >= 0f ? 1 : -1);
            // Next cell boundary measured from tStart rather than from the world origin; this
            // keeps the DDA intersection stable when the traversal window is far from origin.
            float tMaxX = math.abs(dir.x) < 1e-8f ? 1e30f
                : tStart + ((dir.x > 0f ? ci.x + 1 : ci.x) - g.x) * cell / dir.x;
            float tMaxZ = math.abs(dir.z) < 1e-8f ? 1e30f
                : tStart + ((dir.z > 0f ? ci.y + 1 : ci.y) - g.y) * cell / dir.z;
            float tDeltaX = math.abs(dir.x) < 1e-8f ? 1e30f : cell / math.abs(dir.x);
            float tDeltaZ = math.abs(dir.z) < 1e-8f ? 1e30f : cell / math.abs(dir.z);

            int gridOffset = (int)meta.traversalParams.x;
            float margin = meta.traversalParams.w;
            float tCur = tStart;
            for (int n = 0; n < 192 && tCur < tEnd; n++)
            {
                float tNext = math.min(math.min(tMaxX, tMaxZ), tEnd);
                float y0 = origin.y + dir.y * tCur;
                float y1 = origin.y + dir.y * tNext;
                float minY = math.min(y0, y1);
                float cellMax = terrainTraversalGrid[gridOffset + ci.y * gridRes + ci.x];
                if (cellMax > -1e20f)
                {
                    float maxWorldY = sdf.position.y + (cellMax + margin) * scale;
                    if (minY <= maxWorldY + 0.02f)
                    {
                        // A reachable cell gates a terrain-only trace for the rest of the
                        // ray. Once the grid has found the first possible cell, the shared
                        // terrain field decides the exact hit; no further cells can matter.
                        float tHit = TraceTerrainFieldRange(sdf, origin, dir, tCur, tEnd, out int localSteps);
                        steps += localSteps;
                        if (tHit >= 0f) { hitT = tHit; return true; }
                        return false;
                    }
                }
                tCur = tNext;
                if (tCur >= tEnd) break;
                if (tMaxX < tMaxZ)
                {
                    ci.x += step2.x;
                    tMaxX += tDeltaX;
                }
                else
                {
                    ci.y += step2.y;
                    tMaxZ += tDeltaZ;
                }
                if (ci.x < 0 || ci.x >= gridRes || ci.y < 0 || ci.y >= gridRes)
                {
                    if (!infinite) return false;
                    // Left the camera-following window: the remaining span is outside this
                    // grid's acceleration but still has a valid terrain field (the flat
                    // sea-level fallback, plus any distant loaded chunks).
                    float tHit = TraceTerrainFieldRange(sdf, origin, dir, tCur, tEnd, out int localSteps);
                    steps += localSteps;
                    if (tHit >= 0f) { hitT = tHit; return true; }
                    return false;
                }
            }
            // A step-cap exit while still inside the grid. The fixed grid's AABB already
            // bounds the span; the infinite field still needs the remaining ray.
            if (infinite && tCur < tEnd)
            {
                float tHit = TraceTerrainFieldRange(sdf, origin, dir, tCur, tEnd, out int localSteps);
                steps += localSteps;
                if (tHit >= 0f) { hitT = tHit; return true; }
            }
            return false;
        }

        private float3 Raymarch(float3 rayOrigin, float3 rayDir, int maxSteps,
            float farClipPlane, out int closestObj, out float depth, out int steps)
        {
            depth = worldData[0].nearPlane;
            closestObj = -1;
            float3 hitPoint = rayOrigin;
            float lastSafeDepth = depth;
            int lastSafeObj = -1;
            float camScreenDist = worldData[0].camScreenDist;
            uint4 rayMask = RayCandidateMask(rayOrigin, rayDir, farClipPlane, out uint4 leafMask, true, true);

            // Prototype fixed-terrain traversal: find the terrain hit separately, remove
            // terrain 0 from the generic field, and trace only the remaining objects up to
            // that distance. A non-terrain hit before the terrain still wins.
            int terrainIndex = -1;
            float terrainT = 0f;
            int terrainSteps = 0;
            bool terrainHit = terrainTraversal != 0
                && TraceTerrainRay(rayOrigin, rayDir, farClipPlane, rayMask,
                    out terrainIndex, out terrainT, out terrainSteps);
            if (terrainIndex >= 0)
            {
                if (terrainIndex < 32) rayMask.x &= ~(1u << terrainIndex);
                else if (terrainIndex < 64) rayMask.y &= ~(1u << (terrainIndex - 32));
                else if (terrainIndex < 96) rayMask.z &= ~(1u << (terrainIndex - 64));
                else rayMask.w &= ~(1u << (terrainIndex - 96));
            }
            float traceFar = terrainHit ? terrainT : farClipPlane;

            for (steps = 0; steps < maxSteps && depth < traceFar; steps++)
            {
                hitPoint = rayOrigin + rayDir * depth;
                float worldDist = WorldSDF(hitPoint, out closestObj, 1, rayMask, leafMask);

                if (worldDist < 0f)
                {
                    // Crossed the surface: hone in between the last outside sample and this
                    // inside one, and return the outside end so the hit stays visible. A ray
                    // that starts inside has no outside sample yet; keep its object instead.
                    int outsideObj = lastSafeDepth == depth ? closestObj : lastSafeObj;
                    depth = RefineCross(rayOrigin, rayDir, lastSafeDepth, depth, outsideObj,
                        REFINE_CROSS_STEPS, false, out closestObj, rayMask, leafMask);
                    return rayOrigin + rayDir * depth;
                }

                // Use fixed epsilon near surface, adaptive only for early termination
                float hitEps = (depth < 10f) ? EPSILON : ShaderMath.AdaptiveEpsilon(depth, width, height, camScreenDist, EPSILON);
                if (worldDist < hitEps)
                {
                    // The field says a surface is within worldDist, but the accepted point can
                    // still sit up to hitEps away from it. Keep stepping by the field's own
                    // distance until the surface is within a tenth of that epsilon, so the hit
                    // point (and the normal sampled around it) does not drift with the pixel
                    // footprint.
                    depth = RefineHit(rayOrigin, rayDir, depth, worldDist, closestObj,
                        REFINE_HIT_STEPS, false, out closestObj, rayMask, leafMask);
                    return rayOrigin + rayDir * depth;
                }

                lastSafeDepth = depth;
                lastSafeObj = closestObj;
                depth += worldDist;
            }
            if (terrainHit)
            {
                closestObj = terrainIndex;
                depth = terrainT;
                steps += terrainSteps;
                return rayOrigin + rayDir * terrainT;
            }
            return hitPoint;
        }

        /// <summary>
        /// Hones in on a surface that is already close: keeps stepping along the ray by the
        /// field's own distance until the surface is within <see cref="REFINE_EPSILON"/>.
        /// </summary>
        /// <remarks>
        /// The march terminates on its adaptive epsilon - the size of a pixel at that depth -
        /// which at distance can leave the hit point a pixel away from the surface. Shading that
        /// point (its normal, its AO, its self-shadow bias) makes surfaces shimmer as sub-pixel
        /// jitter changes the recorded depth. A distance-like field needs one or two of these
        /// steps to land on the surface; the step cap bounds grazing and fractal fields where
        /// the estimate is much shorter than the real distance.
        /// </remarks>
        /// <param name="rayOrigin">Ray start</param>
        /// <param name="rayDir">Unit ray direction</param>
        /// <param name="t">Distance of a sample verified outside the surface</param>
        /// <param name="distance">Field value at <paramref name="t"/> (the distance to the surface)</param>
        /// <param name="sampleObj">Object reported at <paramref name="t"/></param>
        /// <param name="maxSteps">Step budget for the refinement</param>
        /// <param name="transmission">Use the transmission field (refraction rays)</param>
        /// <param name="closestObj">Object the refined hit belongs to</param>
        /// <returns>Distance of the last outside sample along the ray.</returns>
        private float RefineHit(float3 rayOrigin, float3 rayDir, float t, float distance,
            int sampleObj, int maxSteps, bool transmission, out int closestObj,
            uint4 rayMask, uint4 leafMask)
        {
            closestObj = sampleObj;

            for (int i = 0; i < maxSteps && distance > REFINE_EPSILON; i++)
            {
                float next = t + distance;
                float3 nextPoint = rayOrigin + rayDir * next;

                int nextObj;
                float nextDist;
                if (transmission) nextDist = WorldSDFTransmission(nextPoint, out nextObj, 1, rayMask, leafMask);
                else nextDist = WorldSDF(nextPoint, out nextObj, 1, rayMask, leafMask);

                if (nextDist <= 0f)
                {
                    // Stepped past the surface (an overestimated field): bisect back.
                    return RefineCross(rayOrigin, rayDir, t, next, closestObj,
                        REFINE_CROSS_STEPS, transmission, out closestObj, rayMask, leafMask);
                }

                t = next;
                distance = nextDist;
                closestObj = nextObj;
            }
            return t;
        }

        /// <summary>
        /// Hones in on a surface crossing: bisects between a ray distance known to be outside
        /// the surface and one known to be inside until the interval is under
        /// <see cref="REFINE_EPSILON"/>, or a bounded number of steps ran. Returns the last outside sample so the
        /// hit stays on the visible side of the surface.
        /// </summary>
        /// <param name="rayOrigin">Ray start</param>
        /// <param name="rayDir">Unit ray direction</param>
        /// <param name="tOutside">Distance of a sample verified outside the surface</param>
        /// <param name="tInside">Distance of a sample verified inside the surface</param>
        /// <param name="outsideObj">Object reported at <paramref name="tOutside"/></param>
        /// <param name="maxRefine">Bisection budget</param>
        /// <param name="transmission">Use the transmission field (refraction rays)</param>
        /// <param name="closestObj">Object the refined hit belongs to</param>
        private float RefineCross(float3 rayOrigin, float3 rayDir, float tOutside, float tInside,
            int outsideObj, int maxRefine, bool transmission, out int closestObj,
            uint4 rayMask, uint4 leafMask)
        {
            float tMin = tOutside;
            float tMax = tInside;
            closestObj = outsideObj;

            for (int i = 0; i < maxRefine && (tMax - tMin) > REFINE_EPSILON; i++)
            {
                float tMid = (tMin + tMax) * 0.5f;
                float3 midPoint = rayOrigin + rayDir * tMid;

                int midObj;
                float midDist;
                if (transmission) midDist = WorldSDFTransmission(midPoint, out midObj, 1, rayMask, leafMask);
                else midDist = WorldSDF(midPoint, out midObj, 1, rayMask, leafMask);

                if (midDist > 0f)
                {
                    tMin = tMid;
                    closestObj = midObj;
                }
                else tMax = tMid;
            }
            return tMin;
        }

        private static bool Refract(float3 incident, float3 normal, float eta, out float3 refracted)
        {
            float NdotI = math.dot(normal, incident);
            float k = 1.0f - eta * eta * (1.0f - NdotI * NdotI);
            if (k < 0f)
            {
                refracted = new float3(0f);
                return false; // Total internal reflection
            }
            refracted = eta * incident - (eta * NdotI + math.sqrt(k)) * normal;
            refracted = math.normalize(refracted);
            return true;
        }

        /// <summary>
        /// Like <see cref="WorldSDF"/> but ignores refractive bodies. Uses the same per-ray
        /// candidate mask; refraction builders are filtered out in the candidate test.
        /// </summary>
        /// <remarks>
        /// Used by refraction rays: a ray inside glass has to reach the scene behind the glass,
        /// and the glass itself would otherwise be the closest surface along it.
        /// </remarks>
        private float WorldSDFTransmission(float3 pt, out int closest, int grass,
            uint4 mask, uint4 leafMask)
        {
            float4 state = new float4(MIN_TRAVERSE_DIST, 1e9f, -1f, 0f);
            EvalMaskedWord(mask.x, 0, pt, grass, ref state, true, leafMask);
            EvalMaskedWord(mask.y, 32, pt, grass, ref state, true, leafMask);
            EvalMaskedWord(mask.z, 64, pt, grass, ref state, true, leafMask);
            EvalMaskedWord(mask.w, 96, pt, grass, ref state, true, leafMask);
            for (int i = 128; i < sdfObjects.Length; i++)
                EvalMaskedCandidate(i, pt, grass, ref state, true, leafMask);
            closest = (int)state.z;
            return state.x;
        }

        /// <summary>
        /// March used by refraction rays: identical to <see cref="Raymarch"/> but the distance
        /// field leaves refractive bodies out, so the ray travels through glass and lands on
        /// the surface behind it.
        /// </summary>
        private float3 RaymarchTransmission(float3 rayOrigin, float3 rayDir, int maxSteps, float farClipPlane,
            out int closestObj, out float depth, out int steps)
        {
            depth = worldData[0].nearPlane;
            closestObj = -1;
            float3 hitPoint = rayOrigin;
            float lastSafeDepth = depth;
            int lastSafeObj = -1;
            float camScreenDist = worldData[0].camScreenDist;
            uint4 rayMask = RayCandidateMask(rayOrigin, rayDir, farClipPlane, out uint4 leafMask, true, true);

            for (steps = 0; steps < maxSteps && depth < farClipPlane; steps++)
            {
                hitPoint = rayOrigin + rayDir * depth;
                float worldDist = WorldSDFTransmission(hitPoint, out closestObj, 1, rayMask, leafMask);

                if (worldDist < 0f)
                {
                    int outsideObj = lastSafeDepth == depth ? closestObj : lastSafeObj;
                    depth = RefineCross(rayOrigin, rayDir, lastSafeDepth, depth, outsideObj,
                        REFINE_CROSS_STEPS, true, out closestObj, rayMask, leafMask);
                    return rayOrigin + rayDir * depth;
                }

                float hitEps = (depth < 10f) ? EPSILON : ShaderMath.AdaptiveEpsilon(depth, width, height, camScreenDist, EPSILON);
                if (worldDist < hitEps)
                {
                    depth = RefineHit(rayOrigin, rayDir, depth, worldDist, closestObj,
                        REFINE_HIT_STEPS, true, out closestObj, rayMask, leafMask);
                    return rayOrigin + rayDir * depth;
                }

                lastSafeDepth = depth;
                lastSafeObj = closestObj;
                depth += worldDist;
            }
            return hitPoint;
        }

        /// <summary>
        /// Radiance carried by a ray that entered a refractive body.
        /// </summary>
        /// <remarks>
        /// One refraction at the entry face, then the ray travels through glass (refractive
        /// bodies are left out of the distance field) until it reaches the surface behind it.
        /// That surface is shaded with the same code the primary ray uses, including the full
        /// layered terrain shading, so what is seen through glass is the scene as it renders
        /// normally, not a flat approximation. Absorption is integrated over the path length
        /// inside the entered body.
        /// </remarks>
        private float3 TraceRefractionRay(float3 startDir, float3 startOrigin,
            float3 normal, SDFObjectDTO startMat, bool entering, out int steps, out float travelOut)
        {
            steps = 0;
            travelOut = 0f;
            float ior = math.max(startMat.ior, EPSILON);
            // Entry or exit face comes from the caller (outward normal vs ray direction): a
            // camera inside a large glass body hits the *exit* face first. Treating that as an
            // entry refracts the wrong way and then marches the whole step budget inside the
            // body, so the absorption path length varies per pixel.
            float eta = entering ? 1.0f / ior : ior;
            if (!Refract(startDir, normal, eta, out float3 refracted))
                return GetSkyColor(startDir); // Total internal reflection at this face.

            float3 exitPoint = startOrigin;
            float3 exitDir = refracted;
            float travel = 0f;

            if (!entering)
            {
                // The camera is inside this body: the whole camera-to-surface path is glass.
                travel = math.length(startOrigin - worldData[0].cameraOrigin);
            }
            else
            {
                // The primary raymarcher stops when the field falls under its *adaptive*
                // epsilon, which grows with distance: at 30 units the hit point can sit
                // ~0.2 units outside the surface, and at the scale of the terrain tests it
                // can sit several units outside. A fixed 0.032-unit inset therefore never
                // reached the interior, the exit march saw d >= 0 immediately, and the
                // absorption path length was zero. Use the field's own distance to step
                // from the hit point onto (and just past) the surface.
                float entryDistance = ObjectSDF(startOrigin, startMat, 0, 0xFFFFFFFFu);
                float3 p = startOrigin;
                if (entryDistance >= 0f)
                    p -= normal * (entryDistance + EPSILON * 40f);

                // If the hit point was already inside (or the normal estimate was poor),
                // walk along the refracted direction until the field turns negative.
                float entryProbe = ObjectSDF(p, startMat, 0, 0xFFFFFFFFu);
                if (entryProbe >= 0f)
                {
                    for (int s = 0; s < 64 && ObjectSDF(p, startMat, 0, 0xFFFFFFFFu) >= 0f; s++)
                    {
                        p += refracted * math.max(ObjectSDF(p, startMat, 0, 0xFFFFFFFFu), EPSILON * 4f);
                    }
                }

                // March to the exit face, integrating the path length exactly. Summing whole
                // march steps overshoots the exit by up to one step, so neighbouring pixels
                // got different path lengths: with absorption that turns into hard tinted
                // bands across the transmitted image (the reported "rings").
                //
                // Inside a body |d| is the distance to the *nearest* surface, which for a
                // point just inside the entry face is the entry face behind the ray. Stepping
                // by only that value crawls forward quadratically and never reaches the exit
                // within any sane budget (the old adaptive-epsilon floor hid this). Budget the
                // known diameter over the step count instead, so a large sphere exits in a few
                // dozen steps and a thin slab still crosses in one.
                float innerStep = math.max(
                    2f * (startMat.repetitionParams.w > 0.5f ? startMat.repetitionLimits.w : startMat.bounds.w) / math.max(startMat.refractionMaxSteps, 1f),
                    EPSILON * 4f);
                float3 previous = p;
                bool foundExit = false;
                float lastStep = 0f;
                for (int i = 0; i < startMat.refractionMaxSteps; i++)
                {
                    float d = ObjectSDF(p, startMat, 0, 0xFFFFFFFFu);
                    if (d >= 0f)
                    {
                        // Bisect onto the surface between the last inside point and this one.
                        float3 inside = previous;
                        float3 outside = p;
                        for (int b = 0; b < 10; b++)
                        {
                            float3 mid = (inside + outside) * 0.5f;
                            if (ObjectSDF(mid, startMat, 0, 0xFFFFFFFFu) < 0f) inside = mid;
                            else outside = mid;
                        }
                        exitPoint = inside;
                        // The last march step overshot the exit; replace its full length with
                        // the partial distance to the bisected surface.
                        travel += math.length(exitPoint - previous) - lastStep;
                        foundExit = true;
                        break;
                    }

                    lastStep = math.max(math.abs(d), innerStep);
                    travel += lastStep;
                    previous = p;
                    p += refracted * lastStep;
                }

                if (foundExit)
                {
                    float3 exitNormal = FastNormalSingleObject(exitPoint, startMat);
                    if (math.dot(exitNormal, refracted) > 0f) exitNormal = -exitNormal;
                    if (!Refract(refracted, exitNormal, ior, out exitDir))
                        exitDir = math.reflect(refracted, exitNormal);
                }
                else
                {
                    // Step budget exhausted while still inside: continue along the interior
                    // direction and keep the exact path length accumulated so far. Grazing
                    // rays through very large glass volumes land here, and by then the
                    // absorption has saturated anyway.
                    exitPoint = p;
                    exitDir = refracted;
                }
            }

            float3 transmittance = AbsorptionTransmittance(startMat.absorptionColor,
                startMat.absorptionDistance, travel);
            travelOut = travel;

            // Continue through the glass to the scene behind it.
            float3 rayStart = exitPoint + exitDir * (EPSILON * 8f);
            float farPlane = worldData[0].farPlane;
            float3 hitPoint = RaymarchTransmission(rayStart, exitDir, worldData[0].maxRaySteps, farPlane,
                out int hitObjIndex, out float hitDepth, out int tracedSteps);
            steps = tracedSteps;

            // What the transmitted ray sees. On a miss the sky is sampled along the *refracted*
            // direction, not the primary one: a glass ball inverts the image, so its lower half
            // looks upward at the sky while the primary ray looks down at the ground. Reusing the
            // primary ray's sky painted those pixels with the bottom of the gradient (a flat
            // white band) instead of sky blue.
            float3 color = GetSkyColor(exitDir);
            if (hitObjIndex >= 0 && hitObjIndex < sdfObjects.Length && hitDepth <= farPlane)
                color = ShadeOpaqueHit(hitPoint, hitDepth, sdfObjects[hitObjIndex], exitDir);

            return color * transmittance;
        }

        /// <summary>
        /// Shades an opaque surface seen behind a refractive object. Terrains use their
        /// layered material; every other object uses its material. The shading is identical to
        /// the primary hit path, including the ambient term, which has to be derived from the
        /// surface that was hit rather than from the glass in front of it, otherwise everything
        /// seen through glass is tinted by the glass's colour.
        /// </summary>
        private float3 ShadeOpaqueHit(float3 hitPoint, float depth, SDFObjectDTO sdf, float3 rayDir)
        {
            sdf = ResolveDsdfMaterial(sdf, hitPoint);
            // Distance from the camera, not from where the transmission ray started: mip
            // selection (and anything else distance driven) has to match the primary view,
            // otherwise a large glass surface samples the far terrain at full texture
            // resolution, which aliases into Moire rings through the glass.
            float viewDistance = math.length(hitPoint - worldData[0].cameraOrigin);

            float3 normal;
            float3 finalNormal;
            float3 albedo;
            float metallic;
            float roughness;
            float terrainAO = 1f;
            float3 emission = new float3(0f);

            if (sdf.type == 9 && sdf.terrainDataIndex >= 0 && sdf.terrainDataIndex < terrainMetadata.Length)
            {
                TerrainDTO meta = terrainMetadata[sdf.terrainDataIndex];
                float3 localPoint = ShaderMath.WorldToLocalPoint(
                    hitPoint, sdf.position, sdf.rotation, sdf.scaling);
                TerrainSurface(sdf, meta, localPoint, viewDistance, -rayDir, out albedo,
                    out float3 geoNormal, out finalNormal, out roughness, out terrainAO);
                normal = geoNormal;
                if (math.dot(normal, rayDir) > 0f) normal = -normal;
                if (math.dot(finalNormal, rayDir) > 0f) finalNormal = -finalNormal;
                metallic = 0f;
            }
            else
            {
                normal = IsApproximateDistance(sdf)
                    ? ObjectNormal(hitPoint, sdf, ShadingNormalEpsilon(viewDistance))
                    : FastNormalSingleObject(hitPoint, sdf);
                if (math.dot(normal, rayDir) > 0f) normal = -normal;
                SampleSurfaceMaterial(hitPoint, normal, sdf, viewDistance,
                    out _, out _, out albedo, out metallic, out roughness, out finalNormal, out emission);
            }

            float aoValue = CalculateAmbientOcclusion(sdf, hitPoint, normal, terrainAO);

            float roughAlpha = roughness * roughness;

            // Same sky-irradiance ambient the primary path builds for this surface.
            float3 ambientBase = AmbientBase(albedo, finalNormal);

            // Terrains need the larger bias the primary path uses, otherwise the
            // self-shadow march produces acne (a speckled, much darker surface) when the
            // terrain is seen through glass.
            float shadowBias = sdf.type == 9 ? 0.15f : EPSILON * REFLECTION_BIAS;

            // Refracted pixels receive no shadows from other objects here, so the area light
            // sample pattern is deliberately pixel independent: one coherent set of rectangle
            // samples behind glass instead of per-pixel noise.
            float3 directLight = CalculateLighting(hitPoint, normal, finalNormal, -rayDir,
                new int2(sdf.shadowEffects.x, 0), sdf.shadowType, sdf.specular, sdf.reflectance, albedo, metallic, roughAlpha,
                sdf.entityID, shadowBias, new int2(0, 0));
            // Emission is self-issued radiance, so it bypasses AO, shadows and Fresnel.
            return ambientBase * aoValue + directLight + emission;
        }

        /// <summary>
        /// Evaluates the material at a hit point. The primary, reflection and refraction
        /// passes all call this, so a surface looks identical whichever ray found it.
        /// </summary>
        /// <param name="sdf">Hit object.</param>
        /// <param name="hitPoint">World-space hit position.</param>
        /// <param name="rayDir">Direction of the ray that hit the surface.</param>
        /// <param name="depth">Ray distance to the hit, used for mip selection.</param>
        /// <param name="normal">Geometric normal facing the ray.</param>
        /// <param name="finalNormal">Normal after normal mapping.</param>
        /// <param name="albedo">Surface albedo.</param>
        /// <param name="metallic">Surface metallic.</param>
        /// <param name="roughness">Surface roughness.</param>
        /// <param name="terrainAO">Terrain self-occlusion (1 for non-terrain).</param>
        /// <param name="emission">Self-emitted radiance (DSDF emission colour * strength and/or sampled emissive map).</param>
        private void ShadeHit(SDFObjectDTO sdf, float3 hitPoint, float3 rayDir, float depth,
            out float3 normal, out float3 finalNormal, out float3 albedo, out float metallic,
            out float roughness, out float terrainAO, out float3 emission)
        {
            terrainAO = 1f;
            emission = new float3(0f);
            if (sdf.type == 9 && sdf.terrainDataIndex >= 0 && sdf.terrainDataIndex < terrainMetadata.Length)
            {
                // Terrain reads its height field once and derives both the normal
                // and the material from that sample.
                TerrainDTO terrainMeta = terrainMetadata[sdf.terrainDataIndex];
                float3 localPoint = ShaderMath.WorldToLocalPoint(
                    hitPoint, sdf.position, sdf.rotation, sdf.scaling);
                TerrainSurface(sdf, terrainMeta, localPoint, depth, -rayDir, out albedo,
                    out float3 geoNormal, out finalNormal, out roughness, out terrainAO);
                metallic = 0f;
                normal = geoNormal;
                if (math.dot(normal, rayDir) > 0f) normal = -normal;
                if (math.dot(finalNormal, rayDir) > 0f) finalNormal = -finalNormal;
            }
            else
            {
                normal = IsApproximateDistance(sdf)
                    ? ObjectNormal(hitPoint, sdf, ShadingNormalEpsilon(depth))
                    : FastNormalSingleObject(hitPoint, sdf);
                if (math.dot(normal, rayDir) > 0f) normal = -normal;
                SampleSurfaceMaterial(hitPoint, normal, sdf, depth,
                    out _, out _, out albedo, out metallic, out roughness, out finalNormal, out emission);
            }
        }

        /// <summary>
        /// Beer-Lambert transmittance of a distance through a refractive material.
        /// </summary>
        /// <param name="absorption">Material absorption color (RGB) and density (A).</param>
        /// <param name="attenuationDistance">
        /// Distance at which the absorption color is the transmitted color. This is a
        /// per-material physical parameter (the glTF/KHR_materials_volume equivalent), not a
        /// hard-coded constant: dense colored glass can use a short distance, a large clear
        /// block a long one, without changing the exposure of every other material.
        /// </param>
        /// <param name="thickness">Distance travelled inside the material, in world units.</param>
        private static float3 AbsorptionTransmittance(float4 absorption, float attenuationDistance, float thickness)
        {
            float distance = math.max(attenuationDistance, EPSILON);
            float opticalDepth = math.max(thickness, 0f) * math.max(absorption.a, 0f) / distance;
            float3 coefficient = math.log(math.max(absorption.rgb, 0.001f));
            return math.exp(coefficient * opticalDepth);
        }

        /// <summary>
        /// Ambient term for a shaded surface. The procedural sky now samples the diffuse sky
        /// irradiance LUT for this surface normal instead of using the old flat sky-colour
        /// ambient path. The LUT is integrated from the final cloud-inclusive sky view, so
        /// overcast weather dims the ambient and sunsets colour it warm. Other sky modes keep
        /// the legacy ambient formula.
        /// </summary>
        private float3 AmbientBase(float3 albedo, float3 normal)
        {
            SDFWorldDTO world = worldData[0];
            if (world.skyType == 3)
            {
                float3 n = math.normalize(normal + new float3(1e-7f, 1e-7f, 1e-7f));
                float y = math.clamp(n.y, -1f, 1f);
                float signY = y >= 0f ? 1f : -1f;
                float v = 0.5f - 0.5f * signY * math.sqrt(math.abs(y));
                float u = math.atan2(n.x, n.z) / 6.28318530718f + 0.5f;
                float3 irradiance = atmosphereSkyIrradiance.SampleLevel(new float2(u, v), 0f).rgb;
                float3 scale = world.sunColor.rgb * (world.sunIntensity * world.atmosphereExposure *
                    AtmosphereSkyCalibration) * world.ambientStrength * skyAmbientGain * RECIPROCAL_PI;
                return albedo * irradiance * scale;
            }
            return math.lerp(albedo, world.skyColor.rgb, world.ambientStrength)
                * world.ambientStrength;
        }

        /// <summary>
        /// Samples the sun-projected cloud light-depth map at a world-space surface point. The
        /// map is built for the reference plane world y=0 and centred on the camera xz, so the
        /// hit point is first projected along the sun direction onto that plane.
        /// </summary>
        private float SampleAtmosphereCloudShadow(float3 worldPos, float3 lightDir)
        {
            SDFWorldDTO world = worldData[0];
            if (lightDir.y <= 0.005f) return 1f;
            float3 projected = worldPos + lightDir * ((0f - worldPos.y) / lightDir.y);
            float2 center = new float2(world.cameraOrigin.x, world.cameraOrigin.z);
            float2 uv = (new float2(projected.x, projected.z) - center) / 16000f + new float2(0.5f);
            if (uv.x < 0f || uv.x > 1f || uv.y < 0f || uv.y > 1f) return 1f;
            float transmittance = atmosphereCloudShadow.SampleLevel(uv, 0f).r;
            return math.lerp(1f, transmittance, math.saturate(cloudShadowStrength));
        }

        /// <summary>
        /// Maps a dispatch thread to the pixel it shades (checkerboard aware). Returns
        /// false when the thread has no pixel.
        /// </summary>
        private bool ResolvePixel(uint3 id, out int2 pixel)
        {
            int2 localPixel = new int2((int)id.x, (int)id.y);
            if (enableCheckerboard == 1)
            {
                int framePass = frameCount & 1;
                pixel = new int2(localPixel.x * 2 + (framePass ^ (localPixel.y & 1)), localPixel.y);
            }
            else pixel = localPixel;
            return pixel.x < width && pixel.y < height;
        }

        /// <summary>
        /// Number of primary samples this pixel takes. Cone tracing only classifies the
        /// pixel: partially covered pixels get the 2x2 supersampling grid, everything
        /// else keeps a single sample.
        /// </summary>
        private int ResolveSampleCount()
        {
            if (enableCtss == 1) return 1;
            return math.max(samplesPerPixel, 1);
        }

        /// <summary>
        /// Un-offset ray parameter for a pixel. Cone-traced pixels sample through the
        /// pixel centre so the 2x2 subpixel grid is aligned with the pixel footprint.
        /// </summary>
        private float2 BaseSampleUv(int2 pixel)
        {
            // Every mode samples the pixel centre. The renderer used to sample pixel
            // corners, which shifted every non-CTSS render half a pixel relative to CTSS
            // and to any supersampled reference.
            //
            // The temporal jitter is added here, in pixel units, so the CTSS classification
            // ray, the 2x2 grid and the single-sample path all move together: a CTSS pixel
            // must keep a jittered 4x supersample, not a jittered classification followed by
            // an un-jittered grid. The offset is exactly zero when TAA is off, so the
            // arithmetic is unchanged for every other configuration.
            return ((new float2(pixel.x + 0.5f, pixel.y + 0.5f) + jitter)
                / new float2(width, height)) * 2f - 1f;
        }

        /// <summary>
        /// Camera ray for one sample of a pixel. The reflection and refraction passes
        /// rebuild the same per-sample ray the primary pass used, so the stochastic
        /// sequence is unchanged by the split.
        /// </summary>
        private float3 SampleDirection(int2 pixel)
        {
            return ShaderMath.GetCameraRayDirNew(aspect, BaseSampleUv(pixel),
                worldData[0].camScreenDist, worldData[0].camForward, worldData[0].camRight, worldData[0].camUp);
        }

        /// <summary>
        /// One sample of the 2x2 grid used on pixels a reconstructed silhouette crosses:
        /// the four quadrant centres of the pixel, which is exactly the 4x-SSAA pattern.
        /// </summary>
        private float3 GridSampleDirection(int2 pixel, int sampleIndex)
        {
            int sx = sampleIndex & 1;
            int sy = sampleIndex >> 1;
            float2 uv = BaseSampleUv(pixel)
                + new float2((sx - 0.5f) / width, (sy - 0.5f) / height);
            return ShaderMath.GetCameraRayDirNew(aspect, uv,
                worldData[0].camScreenDist, worldData[0].camForward, worldData[0].camRight, worldData[0].camUp);
        }

        /// <summary>
        /// Tangent of the CTSS cone's half angle at the image plane: one pixel of width
        /// scaled by the configured cone coverage.
        /// </summary>
        private float ConeTangent()
        {
            return math.max(ctssConeCoverage, 0.05f) * 1.41421356f
                * worldData[0].camScreenDist / math.max(height, 1f);
        }

        /// <summary>
        /// Fraction of one pixel's footprint on the covered side of a reconstructed
        /// silhouette. The paper's 6x6 mask, here evaluated over the pixel square rather
        /// than the cone cross-section so the result is the pixel's coverage (the blend
        /// weight), quantised in 1/36 steps.
        /// </summary>
        private static float HalfPlaneCoverage(float2 normal, float planeOffset)
        {
            int covered = 0;
            for (int y = 0; y < 6; y++)
            {
                for (int x = 0; x < 6; x++)
                {
                    float u = (x + 0.5f) / 6f - 0.5f;
                    float v = (y + 0.5f) / 6f - 0.5f;
                    if (normal.x * u + normal.y * v < planeOffset) covered++;
                }
            }
            return covered / 36f;
        }

        /// <summary>
        /// Traces a primary ray and returns the base shading plus everything the
        /// secondary passes need to reconstruct this hit. Reflection and refraction are
        /// traced by their own kernels from the G-buffer this writes.
        /// </summary>
        private float3 TracePrimary(int2 pixel, float3 rayOrigin, float3 rayDir, int sampleIndexInPixel,
            out float3 outputNormal, out float totalDist, out int steps,
            out float3 baseColor, out float primaryRoughness, out float primaryMetallic,
            out int primaryFlags, out float reflectionWeight, out float3 hitPosition,
            out int hitObjectIndex, out uint hitEntityId)
        {
            float3 viewDir = -rayDir;
            outputNormal = new float3(0f);
            totalDist = 0f;
            baseColor = new float3(0f);
            primaryRoughness = 0f;
            primaryMetallic = 0f;
            primaryFlags = 0;
            reflectionWeight = 0f;
            hitPosition = new float3(0f);
            hitObjectIndex = -1;
            hitEntityId = uint.MaxValue;
            steps = 0;
            float farPlane = worldData[0].farPlane;
            int maxRaySteps = worldData[0].maxRaySteps;

            float3 hitPoint = Raymarch(rayOrigin, rayDir, maxRaySteps, farPlane,
                out int closestObjIndex, out float depth, out int tracedSteps);
            steps += tracedSteps;

            if (closestObjIndex == -1 || depth > farPlane)
            {
                // Primary ray escaped: the whole pixel is sky.
                totalDist = depth;
                baseColor = GetSkyColor(rayDir);
                return baseColor;
            }

            SDFObjectDTO sdf = sdfObjects[closestObjIndex];
            sdf = ResolveDsdfMaterial(sdf, hitPoint);
            ShadeHit(sdf, hitPoint, rayDir, depth, out float3 normal, out float3 finalNormal,
                out float3 albedo, out float metallic, out float roughness, out float terrainAO,
                out float3 emission);
            float roughAlpha = roughness * roughness;
            float cosTheta = math.max(math.dot(normal, viewDir), 0f);

            outputNormal = normal;
            totalDist = depth;
            hitPosition = hitPoint;
            hitObjectIndex = closestObjIndex;
            hitEntityId = sdf.entityID;

            // Per-pixel material data for the denoiser. Roughness comes from the
            // roughness texture, so filtering tracks the smooth areas of a textured
            // material instead of a single value for the whole object.
            primaryRoughness = roughness;
            primaryMetallic = metallic;
            primaryFlags = (sdf.hasReflection == 1 ? 1 : 0)
                | (sdf.hasRefraction == 1 ? 2 : 0)
                | 4; // exact path: reflection/refraction channels are valid

            // AO
            float3 ambientBase = AmbientBase(albedo, finalNormal);
            float aoValue = CalculateAmbientOcclusion(sdf, hitPoint, normal, terrainAO);

            bool isRefractive = sdf.hasRefraction == 1;
            float fresnel = 0f;
            if (isRefractive)
                fresnel = PBR.FresnelSchlick(cosTheta, new float3(1f) * sdf.f0_dielectric, sdf.reflectance, 1f).x;

            float shadowBias = sdf.type == 9 ? 0.15f : EPSILON * REFLECTION_BIAS;
            float3 directLight = CalculateLighting(hitPoint, normal, finalNormal, viewDir,
                sdf.shadowEffects, sdf.shadowType, sdf.specular, sdf.reflectance, albedo, metallic, roughAlpha,
                sdf.entityID, shadowBias, pixel);
            // Ambient is scaled by AO only. The previous line overwrote aoValue with the
            // *direct* light magnitude whenever it exceeded 0.5, which made ambient jump back
            // up exactly where the shadow term pulled directLight down: a bright band hugging
            // the penumbra (a lighter area outside the shadow). It also let ambient exceed 1.
            float3 ambientLight = ambientBase * aoValue;

            // Direct light is added exactly once here. Glass/refractive surfaces scale the
            // same ambient + direct total by Fresnel below; the reflection and refraction
            // kernels add their own light from the G-buffer.
            float3 firstHitLighting = ambientLight + directLight;

            // Reflection bookkeeping. The reflection kernel re-derives the lobe from the
            // G-buffer, so this only records the weight the denoiser uses and whether a
            // reflection ray will actually be traced (flags bit 8). It evaluates exactly
            // the conditions the bounce loop used to evaluate before generating the ray.
            if (sdf.hasReflection != 0 && sdf.reflectionMaxBounces > 1)
            {
                float3 f0Refl = math.lerp(sdf.f0_reflectance, albedo, new float3(metallic, metallic, metallic));
                float3 F = PBR.FresnelSchlick(math.max(math.dot(finalNormal, viewDir), 0f), f0Refl, sdf.reflectance, 1f);
                float reflectionChance = math.lerp(F.x, 1f, metallic);
                if (isRefractive) reflectionChance = fresnel;
                if (reflectionChance >= MIN_REFLECTION_CHANCE)
                {
                    reflectionWeight = math.max(F.x, math.max(F.y, F.z)) * (1f - roughness * 0.5f);
                    float3 throughput = math.min(F * (1f - roughness * 0.5f), 10f);
                    if (throughput.x + throughput.y + throughput.z >= MIN_THROUGHPUT &&
                        roughness <= sdf.reflectionCutoff)
                    {
                        // The reflection kernel re-derives this lobe from the same inputs and
                        // rejects the rare grazing direction itself (TraceReflection), so the
                        // bookkeeping does not need to sample the lobe again: bit 8 only marks
                        // "a reflection ray will be tried".
                        primaryFlags |= 8; // reflection will be ray traced
                    }
                }
            }

            if (isRefractive) baseColor = firstHitLighting * fresnel;
            else baseColor = firstHitLighting;
            // Emission is added once on every primary hit, unscaled by AO or Fresnel: it is
            // radiance the surface emits, not light it receives. The reflection/refraction
            // kernels handle emission of the surfaces they hit.
            baseColor += emission;


            return baseColor;
        }

        /// <summary>
        /// Reads the primary hit's object, position, distance and geometric normal back from
        /// the G-buffer. Cheap enough for the refraction kernel, which needs nothing else.
        /// </summary>
        /// <returns>False when the pixel saw the sky or the id buffer is empty.</returns>
        private bool LoadPrimarySurface(int2 pixel, out int objectIndex,
            out float3 hitPoint, out float depth, out float3 normal)
        {
            objectIndex = -1;
            hitPoint = new float3(0f);
            depth = 0f;
            normal = new float3(0f);

            uint2 idData = entityIdBuffer[pixel.x + pixel.y * (int)width];
            if (idData.x == uint.MaxValue) return false;

            objectIndex = (int)idData.x;
            if (objectIndex < 0 || objectIndex >= sdfObjects.Length) return false;

            float maxPossibleDistance = worldData[0].farPlane - worldData[0].nearPlane;
            depth = depthNormals[pixel].r * maxPossibleDistance;
            // The position comes from the primary kernel, not from depth * ray: the
            // raymarcher returns points offset by its bisection epsilon, and rebuilding
            // them moved the normal-mapped texture coordinates enough to shift every
            // reflection.
            hitPoint = primaryPosition[pixel].xyz;
            normal = depthNormals[pixel].gba;
            return true;
        }

        /// <summary>
        /// Re-evaluates the primary hit's material from the G-buffer hit, exactly as the
        /// primary pass did. The refraction kernel does not need any of this.
        /// </summary>
        private bool LoadPrimaryHit(int2 pixel, float3 rayDir, out int objectIndex,
            out float3 hitPoint, out float depth, out float3 normal, out float3 finalNormal,
            out float3 albedo, out float metallic, out float roughness, out float terrainAO,
            out SDFObjectDTO resolvedSdf)
        {
            resolvedSdf = default(SDFObjectDTO);
            finalNormal = new float3(0f);
            albedo = new float3(0f);
            metallic = 0f;
            roughness = 0f;
            terrainAO = 1f;

            bool loaded = LoadPrimarySurface(pixel, out objectIndex, out hitPoint, out depth, out normal);
            if (!loaded) return false;

            SDFObjectDTO sdf = sdfObjects[objectIndex];
            sdf = ResolveDsdfMaterial(sdf, hitPoint);
            // Return the already-resolved DTO: reflection used to call ResolveDsdfMaterial a
            // second time on the same hit (a full extra DSDF material program on Warden).
            resolvedSdf = sdf;
            if (sdf.type == 9 && sdf.terrainDataIndex >= 0 && sdf.terrainDataIndex < terrainMetadata.Length)
            {
                TerrainDTO terrainMeta = terrainMetadata[sdf.terrainDataIndex];
                float3 localPoint = ShaderMath.WorldToLocalPoint(
                    hitPoint, sdf.position, sdf.rotation, sdf.scaling);
                TerrainSurface(sdf, terrainMeta, localPoint, depth, -rayDir, out albedo,
                    out float3 terrainNormal, out finalNormal, out roughness, out terrainAO);
                metallic = 0f;
            }
            else
            {
                SampleSurfaceMaterial(hitPoint, normal, sdf, depth,
                    out _, out _, out albedo, out metallic, out roughness, out finalNormal, out _);
            }

            if (math.dot(normal, rayDir) > 0f) normal = -normal;
            if (math.dot(finalNormal, rayDir) > 0f) finalNormal = -finalNormal;
            return true;
        }

        /// <summary>
        /// One temporally stable GGX sample for a pixel.
        /// </summary>
        /// <remarks>
        /// A Halton sequence alone is only low-discrepancy when its indices advance by one.
        /// The old code gave every pixel a distant index (x*73 + y*9277) and jumped it by
        /// 1973 per frame, which is decorrelated noise rather than a sequence: neighbouring
        /// pixels used unrelated points and a given pixel's points could clump, so the
        /// temporal denoiser had to average out a residual that changed every frame. This
        /// uses a shared low-discrepancy sequence advanced once per frame (plus the sample
        /// index) and rotates it per pixel with a hash. Cranley-Patterson rotation keeps the
        /// stratification, gives every pixel a different phase (screen-space noise) and makes
        /// the per-pixel sequence converge over time instead of shimmering.
        /// </remarks>
        private float2 ReflectionSample(int2 pixel, int sampleIndexInPixel, int bounce)
        {
            uint seed = PBR.HaltonHash((uint)(pixel.x * 73856093) ^ (uint)(pixel.y * 19349663) ^ 0x9e3779b9u);
            float2 rotation = new float2(
                (seed & 0xFFFFu) / 65535f,
                ((seed >> 16) & 0xFFFFu) / 65535f);

            // Advance the shared sequence by the number of samples a frame actually takes,
            // so an N-sample reference render is simply the first N points of the sequence
            // (a stride of four would only visit every fourth Halton point, which is a much
            // worse 2D distribution).
            int samplesThisFrame = math.max(samplesPerPixel, 1);
            int frame = frameCount & 0xFFFF;
            int index = frame * samplesThisFrame + sampleIndexInPixel + bounce * 997 + 1;
            float2 samplePoint = PBR.Halton2D(index);
            samplePoint.x += rotation.x;
            samplePoint.y += rotation.y;
            return new float2(samplePoint.x - math.floor(samplePoint.x),
                samplePoint.y - math.floor(samplePoint.y));
        }

        /// <summary>
        /// Reflection bounces for one primary sample, traced from the G-buffer hit. The
        /// return value is the stochastic secondary radiance, already multiplied by the
        /// glass Fresnel term when the primary surface is refractive.
        /// </summary>
        private float3 TraceReflection(int2 pixel, float3 rayDir, int sampleIndexInPixel, out int steps)
        {
            steps = 0;

            int flags = (int)materialBuffer[pixel].z;
            if ((flags & 1) == 0 || (flags & 8) == 0) return new float3(0f);

            // Declared before the call: the translator emits out-argument declarations
            // reliably as statements, and not as expressions inside an if condition.
            int objectIndex;
            float3 hitPoint;
            float depth;
            float3 normal;
            float3 finalNormal;
            float3 albedo;
            float metallic;
            float roughness;
            float terrainAO;
            bool loaded = LoadPrimaryHit(pixel, rayDir, out objectIndex, out hitPoint, out depth,
                out normal, out finalNormal, out albedo, out metallic, out roughness, out terrainAO,
                out SDFObjectDTO sdf);
            if (!loaded) return new float3(0f);

            float3 viewDir = -rayDir;
            float roughAlpha = roughness * roughness;
            float cosTheta = math.max(math.dot(normal, viewDir), 0f);
            bool isRefractive = sdf.hasRefraction == 1;

            // Ambient is computed once at the primary hit and reused by every bounce, which
            // is what the single-kernel version always did.
            float aoValue = CalculateAmbientOcclusion(sdf, hitPoint, normal, terrainAO);
            float3 ambientLight = AmbientBase(albedo, finalNormal) * aoValue;

            float3 f0Refl = math.lerp(sdf.f0_reflectance, albedo, new float3(metallic, metallic, metallic));
            float3 F = PBR.FresnelSchlick(math.max(math.dot(finalNormal, viewDir), 0f), f0Refl, sdf.reflectance, 1f);
            float reflectionChance = math.lerp(F.x, 1f, metallic);
            float glassFresnel = 0f;
            if (isRefractive)
            {
                glassFresnel = PBR.FresnelWithReflectance(cosTheta, sdf.f0_dielectric, sdf.reflectance, 1f);
                reflectionChance = glassFresnel;
            }
            if (reflectionChance < MIN_REFLECTION_CHANCE) return new float3(0f);

            float3 contribution = math.min(F * (1f - roughness * 0.5f), 10f);
            if (contribution.x + contribution.y + contribution.z < MIN_THROUGHPUT) return new float3(0f);
            if (roughness > sdf.reflectionCutoff) return new float3(0f);

            float farPlane = worldData[0].farPlane;
            int maxRaySteps = (int)(worldData[0].maxRaySteps / sdf.reflectRayStepFalloff);

            // The first reflection ray is the bounce-0 sample of the original loop.
            float3 halfVector = PBR.ImportanceSampleGGX(
                ReflectionSample(pixel, sampleIndexInPixel, 0), finalNormal, roughAlpha, PI);
            float3 reflectDir = math.normalize(math.reflect(rayDir, halfVector));
            if (math.dot(reflectDir, normal) < 0.01f) return new float3(0f); // test vs geometric normal, avoids self-intersection

            float3 rayOrigin = hitPoint + normal * EPSILON * REFLECTION_BIAS;
            rayDir = reflectDir;

            float3 secondaryLighting = new float3(0f);
            for (int bounce = 1; bounce < 32; bounce++) // Max 32 bounces for reflections
            {
                float3 bounceHit = Raymarch(rayOrigin, rayDir, maxRaySteps, farPlane,
                    out int closestObjIndex, out float bounceDepth, out int tracedSteps);
                steps += tracedSteps;

                float3 sky = GetSkyColor(rayDir);
                if (closestObjIndex == -1 || bounceDepth > farPlane)
                {
                    secondaryLighting += contribution * sky;
                    break;
                }

                SDFObjectDTO hitSdf = sdfObjects[closestObjIndex];
                hitSdf = ResolveDsdfMaterial(hitSdf, bounceHit);
                ShadeHit(hitSdf, bounceHit, rayDir, bounceDepth, out float3 hitNormal, out float3 hitFinalNormal,
                    out float3 hitAlbedo, out float hitMetallic, out float hitRoughness, out float hitTerrainAO,
                    out float3 hitEmission);
                float hitRoughAlpha = hitRoughness * hitRoughness;
                float hitShadowBias = hitSdf.type == 9 ? 0.15f : EPSILON * REFLECTION_BIAS;
                // Reflections.reflectionShadows controls shadow rays for the surfaces seen in
                // the reflection. When the reflecting object has it off, keep the hit
                // surface's caster state (x) but clear its receiver bit (y) so reflected
                // surfaces are shaded without shadow rays; direct lighting is unaffected.
                int2 reflectionShadowEffects = sdf.reflectionShadows != 0
                    ? hitSdf.shadowEffects
                    : new int2(hitSdf.shadowEffects.x, 0);
                float3 directLight = CalculateLighting(bounceHit, hitNormal, hitFinalNormal, -rayDir,
                    reflectionShadowEffects, hitSdf.shadowType, hitSdf.specular, hitSdf.reflectance,
                    hitAlbedo, hitMetallic, hitRoughAlpha, hitSdf.entityID, hitShadowBias, pixel);

                secondaryLighting += contribution * (ambientLight + directLight + hitEmission);

                if (hitSdf.hasReflection == 0) break;
                if (bounce == hitSdf.reflectionMaxBounces - 1) break;

                maxRaySteps = (int)(maxRaySteps / hitSdf.reflectRayStepFalloff);

                float3 f0Hit = math.lerp(hitSdf.f0_reflectance, hitAlbedo, new float3(hitMetallic, hitMetallic, hitMetallic));
                float3 FHit = PBR.FresnelSchlick(math.max(math.dot(hitFinalNormal, -rayDir), 0f), f0Hit, hitSdf.reflectance, 1f);
                float hitChance = math.lerp(FHit.x, 1f, hitMetallic);
                if (hitChance < MIN_REFLECTION_CHANCE) break;

                contribution *= FHit * (1f - hitRoughness * 0.5f);
                contribution = math.min(contribution, 10f);
                if (contribution.x + contribution.y + contribution.z < MIN_THROUGHPUT) break;

                // Reflection budget: above this material's cutoff the lobe is too wide for
                // one ray to sample usefully, so spend no raymarch steps and add nothing.
                if (hitRoughness > hitSdf.reflectionCutoff) break;

                float3 halfDir = PBR.ImportanceSampleGGX(
                    ReflectionSample(pixel, sampleIndexInPixel, bounce), hitFinalNormal, hitRoughAlpha, PI);
                float3 nextDir = math.normalize(math.reflect(rayDir, halfDir));
                if (math.dot(nextDir, hitNormal) < 0.01f) break;

                rayOrigin = bounceHit + hitNormal * EPSILON * REFLECTION_BIAS;
                rayDir = nextDir;
            }

            return secondaryLighting * (isRefractive ? glassFresnel : 1f);
        }

        /// <summary>
        /// Refracted radiance for one primary sample. The trace runs through the glass to
        /// the surface behind it; the result carries the (1 - Fresnel) share of the glass
        /// split, while TraceReflection carries the Fresnel share.
        /// </summary>
        private float3 TraceRefraction(int2 pixel, float3 rayDir, out int steps, out float travelOut)
        {
            steps = 0;
            travelOut = 0f;

            int flags = (int)materialBuffer[pixel].z;
            if ((flags & 2) == 0) return new float3(0f);

            int objectIndex;
            float3 hitPoint;
            float depth;
            float3 normal;
            bool loaded = LoadPrimarySurface(pixel, out objectIndex, out hitPoint, out depth, out normal);
            if (!loaded) return new float3(0f);

            SDFObjectDTO sdf = sdfObjects[objectIndex];
            sdf = ResolveDsdfMaterial(sdf, hitPoint);
            float cosTheta = math.max(math.dot(normal, -rayDir), 0f);
            // Proper Fresnel using Schlick on the primary hit's angle: the split must not
            // depend on the stochastic reflection direction.
            float fresnel = PBR.FresnelSchlick(cosTheta, new float3(1f) * sdf.f0_dielectric, sdf.reflectance, 1f).x;

            // Entry or exit face from the outward geometric normal against the ray. This is
            // stable at any distance; probing a small epsilon past the hit is not, because
            // the raymarcher's hit point can sit well outside the surface when the camera is
            // far away, which misclassified the face and put a bright sky band across distant
            // glass.
            float3 geometricNormal = FastNormalSingleObject(hitPoint, sdf);
            bool enteringGlass = math.dot(geometricNormal, rayDir) < 0f;
            float3 refractedLight = TraceRefractionRay(rayDir, hitPoint, normal, sdf, enteringGlass,
                out int tracedSteps, out travelOut);
            steps = tracedSteps;
            return refractedLight * (1f - fresnel);
        }

        // --------------------
        // Cone-traced supersampling (CTSS)
        // --------------------

        /// <summary>
        /// True when an object's field is a conservative distance estimate rather than an
        /// exact signed distance (fractals, DSDF graphs, non-uniform scaling). Such fields
        /// cannot drive cone silhouette reconstruction, and their distance magnitude cannot
        /// drive the cheap SDF-sample AO or fixed-epsilon shading normals.
        /// </summary>
        private bool IsApproximateDistance(SDFObjectDTO obj)
        {
            // External domain repetition has no certified cell-fit proof yet, so treat
            // the folded field like a conservative estimator (pixel-footprint normals,
            // ray-marched self AO and the CTSS supersampling fallback).
            if (obj.repetitionParams.w > 0.5f) return true;
            if (obj.type == 10 || obj.type == 11 || obj.type == 12) return true;
            // A certified exact-union DSDF program is a true signed distance too. Any
            // other graph remains a conservative estimator.
            if (obj.type == 16) return !DsdfIsCertified(obj);

            // Non-uniform object scaling turns the local distance into a conservative
            // estimate too. Uniform scaling (including the terrain's unit scale) is exact.
            float3 s = obj.scaling;
            float smallest = math.min(s.x, math.min(s.y, s.z));
            float largest = math.max(s.x, math.max(s.y, s.z));
            return largest > smallest * 1.02f;
        }

        private bool IsApproximateObject(int objectIndex)
        {
            if (objectIndex < 0 || objectIndex >= sdfObjects.Length) return true;
            return IsApproximateDistance(sdfObjects[objectIndex]);
        }

        /// <summary>
        /// Cone-traces one pixel and reconstructs the sub-pixel silhouette crossing it.
        /// </summary>
        /// <remarks>
        /// The front-most hit group is followed until it leaves the cone or fully occludes
        /// it. Its deepest point gives the local surface plane: the plane sits that far from
        /// the cone axis, so the fraction of the cone cross-section on the surface side is
        /// the pixel's sub-pixel coverage. Full occlusion with a hard hit means an interior
        /// pixel and coverage 1. Objects whose distance estimators are not Eikonal are not
        /// reconstructed from the cone; instead their pixels are marked below the partial
        /// threshold so Execute takes the 2x2 supersampling grid for them. That is the
        /// anti-aliased fallback which does not rely on a false cone-plane intersection.
        /// </remarks>
        /// <returns>
        /// (coverage, edgeDirection.x, edgeDirection.y, depth). Coverage is 1 when the pixel
        /// needs no antialiasing. Otherwise the direction is the surface normal projected to
        /// the screen, pointing from the covered side towards the uncovered one, and depth is
        /// where the front surface was found.
        /// </returns>
        private float4 ConeEdgeInfo(float3 rayOrigin, float3 rayDir)
        {
            float tanTheta = ConeTangent();
            float farPlane = worldData[0].farPlane;
            // A cone is not a zero-width ray: the tight object/sub-bound mask can drop a
            // near-silhouette object that still contributes inside `t * tanTheta`. Keep the
            // legacy sphere-only mask here until a cone-padded test is validated.
            uint4 rayMask = RayCandidateMask(rayOrigin, rayDir, farPlane, out uint4 leafMask, false, false);
            int maxSteps = worldData[0].maxRaySteps;
            float t = math.max(worldData[0].nearPlane, EPSILON);
            bool inGroup = false;
            bool groupHasHard = false;
            float entryT = 0f;
            float minDistance = 1e30f;
            float minT = 0f;
            int minObject = -1;

            for (int step = 0; step < maxSteps && t < farPlane; step++)
            {
                float d = WorldSDF(rayOrigin + rayDir * t, out int obj, 0, rayMask, leafMask);
                float coneRadius = math.max(t * tanTheta, 1e-6f);
                float omega = (1f - d / coneRadius) * 0.5f;
                bool softHit = omega > 0f;
                bool fullOcclusion = omega >= 1f - 1e-4f;

                if (softHit && !inGroup)
                {
                    inGroup = true;
                    groupHasHard = false;
                    entryT = t;
                    minDistance = d;
                    minT = t;
                    minObject = obj;
                    if (IsApproximateObject(obj))
                    {
                        // 0.997 is below Execute's 0.998 partial-pixel threshold. Request
                        // the same 2x2 supersample grid as a reconstructed silhouette without
                        // assigning a made-up coverage value to the cone.
                        return new float4(0.997f, 0f, 0f, t);
                    }
                }
                if (omega > 0.5f) groupHasHard = true;
                if (inGroup && d < minDistance)
                {
                    minDistance = d;
                    minT = t;
                    minObject = obj;
                }

                if (inGroup && (!softHit || fullOcclusion))
                {
                    // A hard hit that fully occludes the cone is an interior pixel: no later
                    // surface in this cone can be visible.
                    if (groupHasHard && fullOcclusion) return new float4(1f, 0f, 0f, entryT);
                    return ReconstructSilhouette(rayOrigin, rayDir, minT, minDistance, minObject, tanTheta);
                }

                // The paper's adaptive minimum step, so a hard hit cannot stall tracing.
                float advance = math.max(d, coneRadius * 0.5f);
                if (advance < EPSILON) advance = EPSILON;
                t += advance;
            }

            return new float4(1f, 0f, 0f, t);
        }

        /// <summary>
        /// Turns the deepest point of a hit group into a sub-pixel edge: the local surface
        /// plane cuts the cone cross-section, and the covered fraction of the cross-section
        /// becomes the pixel's coverage.
        /// </summary>
        private float4 ReconstructSilhouette(float3 rayOrigin, float3 rayDir, float depth,
            float surfaceDistance, int objectIndex, float tanTheta)
        {
            float coneRadius = math.max(depth * tanTheta, 1e-6f);
            float3 surfacePoint = rayOrigin + rayDir * depth;

            float3 normal;
            if (objectIndex >= 0 && objectIndex < sdfObjects.Length)
                normal = FastNormalSingleObject(surfacePoint, sdfObjects[objectIndex]);
            else
                normal = FastNormal(surfacePoint);
            if (!IsFinite(normal)) return new float4(1f, 0f, 0f, depth);
            if (math.dot(normal, rayDir) > 0f) normal = -normal;

            // Project the normal onto the pixel footprint (the camera's screen axes).
            float nx = math.dot(normal, worldData[0].camRight);
            float ny = math.dot(normal, worldData[0].camUp);
            float projectedLength = math.sqrt(nx * nx + ny * ny);
            if (!IsFinite(projectedLength) || projectedLength < 1e-3f)
                return new float4(1f, 0f, 0f, depth);

            nx /= projectedLength;
            ny /= projectedLength;

            // One pixel of world space at this depth; the plane offset is expressed in
            // pixels so the coverage is the pixel's footprint coverage.
            float pixelWorld = math.max(2f * depth * worldData[0].camScreenDist / math.max(height, 1f), 1e-6f);
            float planeOffset = math.clamp(-surfaceDistance / pixelWorld, -0.75f, 0.75f);
            float coverage = HalfPlaneCoverage(new float2(nx, ny), planeOffset);
            return new float4(math.saturate(coverage), nx, ny, depth);
        }

        /// <summary>
        /// Sub-pixel edge reconstruction for internal edges (the paper's second stage).
        /// </summary>
        /// <remarks>
        /// A fully covered pixel can still straddle a crease or the edge of a hole that never
        /// leaves the cone, so the cone test cannot see it. The surface normal measured over
        /// the pixel footprint (eps = cone radius) is compared with the small-scale normal:
        /// on a locally planar surface they agree, at a crease they do not. The secondary
        /// side of the edge is shaded one cone radius away along the difference of the two
        /// normals and the two samples are averaged, which is what antialiases the crease.
        /// </remarks>
        private void SerInternalEdge(int2 pixel, float3 rayDir, out float3 color, out float weight)
        {
            color = new float3(0f);
            weight = 0f;

            int objectIndex;
            float3 hitPoint;
            float depth;
            float3 normal;
            bool loaded = LoadPrimarySurface(pixel, out objectIndex, out hitPoint, out depth, out normal);
            if (!loaded) return;

            SDFObjectDTO sdf = sdfObjects[objectIndex];
            sdf = ResolveDsdfMaterial(sdf, hitPoint);
            // Repeated fields can change copy at cell/sector seams, so the multi-scale
            // normal test would report false creases there. Keep the base sample only.
            if (sdf.repetitionParams.w > 0.5f) return;
            // The base colour of a refractive surface is not what the pixel shows: the
            // transmitted light comes from the refraction channel, traced once from the
            // G-buffer. Blending a second base sample there only darkens the limb.
            if (sdf.hasRefraction == 1) return;
            // Same for surfaces whose light is traced by the reflection kernel: SER blends
            // base shading only, so on them it reads as a smeared reflection. Metalness alone
            // is not the test (the default material is metallic 0.8); what matters is whether
            // this object has a reflection path at all.
            if (sdf.hasReflection != 0 && sdf.reflectionMaxBounces > 1) return;

            float coneRadius = math.max(depth * ConeTangent(), 1e-4f);

            // Both normals are measured on the hit object at pixel scale (a quarter cone
            // radius and the full cone radius). The small-scale normal must not come from
            // the raymarcher's epsilon: on fractal and terrain geometry that is far below
            // the pixel footprint and its noise trips the test on every pixel.
            float3 smallNormal = ObjectNormal(hitPoint, sdf, coneRadius * 0.25f);
            float3 largeNormal = ObjectNormal(hitPoint, sdf, coneRadius);
            if (!IsFinite(smallNormal) || !IsFinite(largeNormal)) return;

            float similarity = math.dot(largeNormal, smallNormal);
            // The normal has to swing by more than about 25 degrees across the pixel
            // footprint. Curvature and fractal detail stay well under that; a crease does not.
            if (similarity > 0.9f) return;

            float3 search = largeNormal - smallNormal;
            float searchLength = math.length(search);
            if (!IsFinite(searchLength) || searchLength < 1e-5f) return;
            search = search / searchLength;

            // Step one cone radius across the crease, then project back onto the surface with
            // Newton steps along the SDF gradient. Projecting along the search direction
            // instead can walk off the surface near a silhouette, which shaded a point in
            // empty space and drew a dark rim around close-up objects.
            float3 secondaryPoint = hitPoint + search * coneRadius;
            for (int iteration = 0; iteration < 4; iteration++)
            {
                float projection = ObjectSDF(secondaryPoint, sdf, 0, 0xFFFFFFFFu);
                float3 gradient = ObjectNormal(secondaryPoint, sdf, coneRadius * 0.25f);
                secondaryPoint -= gradient * projection;
            }

            // Not on this surface any more: this was curvature or a neighbour object, not a
            // crease. Blending in a sample from empty space is what darkened silhouettes.
            float residual = ObjectSDF(secondaryPoint, sdf, 0, 0xFFFFFFFFu);
            if (!IsFinite(residual) || math.abs(residual) > coneRadius * 0.5f) return;
            if (math.dot(secondaryPoint - worldData[0].cameraOrigin, rayDir) <= 0f) return;
            SDFObjectDTO secondarySdf = sdf;
            float secondaryDistance = math.max(depth, 1e-4f);

            float3 secondaryNormal;
            float3 finalNormal;
            float3 albedo;
            float metallic;
            float roughness;
            float terrainAO;
            float3 emission;
            ShadeHit(secondarySdf, secondaryPoint, rayDir, secondaryDistance,
                out secondaryNormal, out finalNormal, out albedo, out metallic, out roughness, out terrainAO,
                out emission);

            float aoValue = CalculateAmbientOcclusion(secondarySdf, secondaryPoint, secondaryNormal, terrainAO);

            float shadowBias = secondarySdf.type == 9 ? 0.15f : EPSILON * REFLECTION_BIAS;
            float3 directLight = CalculateLighting(secondaryPoint, secondaryNormal, finalNormal, -rayDir,
                secondarySdf.shadowEffects, secondarySdf.shadowType, secondarySdf.specular, secondarySdf.reflectance,
                albedo, metallic, roughness * roughness, secondarySdf.entityID, shadowBias, pixel);

            float3 ambientLight = AmbientBase(albedo, finalNormal) * aoValue;
            // Half of the pixel is taken to lie on each side of the reconstructed edge. The
            // paper refines this with visibility masks; a 50/50 split already reproduces the
            // 4x-SSAA behaviour SER is documented to match.
            color = ambientLight + directLight + emission;
            weight = 0.5f;
        }

        #endregion raymarching
        #region debug

        /// <summary>
        /// Combined direct-light response for the main directional light: the full PBR
        /// BRDF (diffuse + specular) multiplied by the light's colour/intensity and N.L.
        /// This replaces the old separate BRDF, Specular and Diffuse debug views.
        /// </summary>
        private float3 DebugLightContribution(int2 pixel, float3 rayDir, float3 hitPoint, float depth)
        {
            float3 outputVec = new float3(0f);
            uint2 idData = entityIdBuffer[pixel.x + pixel.y * (int)width];
            if (idData.x != uint.MaxValue)
            {
                SDFObjectDTO sdf = sdfObjects[(int)idData.x];
                sdf = ResolveDsdfMaterial(sdf, hitPoint);
                float3 normal = depthNormals[pixel].gba;
                float3 viewDir = -rayDir;

                if (math.length(worldData[0].mainLightDir) > 0f)
                {
                    SampleSurfaceMaterial(hitPoint, normal, sdf, depth,
                        out _, out _, out float3 albedo, out float metallic, out float roughness, out float3 finalNormal, out _);
                    float roughAlpha = roughness * roughness;

                    float NoL = math.max(math.dot(finalNormal, worldData[0].mainLightDir), 0f);
                    if (NoL > 0f)
                    {
                        float3 brdf = PBR.BRDFMicrofacetFunction(worldData[0].mainLightDir, viewDir,
                            finalNormal, albedo, metallic, roughAlpha, sdf.specular, sdf.reflectance, RECIPROCAL_PI, EPSILON);
                        float3 lightColor = new float3(0f);
                        for (int i = 0; i < lights.Length; i++)
                        {
                            if (lights[i].type == 0)
                            {
                                lightColor = lights[i].color.rgb * lights[i].intensity;
                                break;
                            }
                        }
                        outputVec = brdf * lightColor * NoL;
                    }
                }
            }
            return outputVec;
        }

        /// <summary>
        /// Finds the streamed terrain chunk level the hit would sample. Mirrors the
        /// quadtree lookup in <see cref="SampleTerrainData"/> and returns -1 when the
        /// hit fell through to the procedural sea-level fallback or is not terrain.
        /// </summary>
        private int TerrainLodLevel(TerrainDTO meta, float2 localXZ)
        {
            int gridSize = meta.gridSize;
            int gridArea = gridSize * gridSize;
            int gridHalf = gridSize / 2;
            float2 anchor = meta.worldSpace == 1
                ? new float2(0f, 0f)
                : new float2(-meta.size, -meta.size);
            float cameraDistance = math.length(localXZ - meta.lodCenter)
                + math.max(meta.worldMin.x, 0f) * 0.7f;
            // Both the infinite clipmap and a bounded quadtree terrain use several LOD
            // levels; only the legacy single-heightmap fixed terrain (levels == 1) starts
            // directly at level 0.
            int startLevel = meta.levels > 1
                ? TerrainRendering.LodLevel(cameraDistance, meta.lodBaseRadius, meta.levels)
                : 0;

            for (int level = startLevel; level < meta.levels; level++)
            {
                float levelSize = meta.chunkSize * (1 << level);
                int chunkX = (int)math.floor((localXZ.x - anchor.x) / levelSize);
                int chunkZ = (int)math.floor((localXZ.y - anchor.y) / levelSize);
                int cameraChunkX = (int)math.floor((meta.lodCenter.x - anchor.x) / levelSize);
                int cameraChunkZ = (int)math.floor((meta.lodCenter.y - anchor.y) / levelSize);
                if (chunkX < cameraChunkX - gridHalf || chunkX > cameraChunkX + gridHalf) continue;
                if (chunkZ < cameraChunkZ - gridHalf || chunkZ > cameraChunkZ + gridHalf) continue;

                int slot = level * gridArea
                    + TerrainMod(chunkZ, gridSize) * gridSize
                    + TerrainMod(chunkX, gridSize);
                int4 info = terrainChunkInfo[meta.chunkInfoOffset + slot];
                if (info.z == 0 || info.x != chunkX || info.y != chunkZ) continue;
                return level;
            }
            return -1;
        }

        /// <summary>
        /// Terrain LOD debug view: discrete level colour for the streamed chunk used by
        /// the hit, magenta for the unloaded procedural fallback, black for non-terrain.
        /// </summary>
        private float3 DebugTerrainLod(int2 pixel)
        {
            uint2 idData = entityIdBuffer[pixel.x + pixel.y * (int)width];
            if (idData.x == uint.MaxValue || (int)idData.x >= sdfObjects.Length) return new float3(0f);

            SDFObjectDTO sdf = sdfObjects[(int)idData.x];
            if (sdf.type != 9 || sdf.terrainDataIndex < 0 || sdf.terrainDataIndex >= terrainMetadata.Length)
                return new float3(0f);

            TerrainDTO meta = terrainMetadata[sdf.terrainDataIndex];
            float3 hitPoint = primaryPosition[pixel].xyz;
            float3 localPos = ShaderMath.WorldToLocalPoint(
                hitPoint, sdf.position, sdf.rotation, sdf.scaling);
            int level = TerrainLodLevel(meta, localPos.xz);
            if (level < 0) return new float3(0.28f, 0.05f, 0.28f);
            return MipLevelColor((float)level);
        }

        /// <summary>
        /// Terrain traversal debug view: on terrain hits, tints each DDA grid cell by its
        /// conservative max-height value (blue = low, cyan = mid, yellow = high), draws the
        /// cell borders from the pixel footprint, and marks cells outside the grid (or a
        /// terrain without a usable traversal grid) in dark red. Non-terrain pixels stay black.
        /// The grid itself, not the shading, is what this view visualizes.
        /// </summary>
        private float3 DebugTerrainTraversal(int2 pixel, float3 rayDir)
        {
            uint2 idData = entityIdBuffer[pixel.x + pixel.y * (int)width];
            if (idData.x == uint.MaxValue || (int)idData.x >= sdfObjects.Length) return new float3(0f);
            SDFObjectDTO sdf = sdfObjects[(int)idData.x];
            if (sdf.type != 9 || sdf.terrainDataIndex < 0 || sdf.terrainDataIndex >= terrainMetadata.Length)
                return new float3(0f);
            TerrainDTO meta = terrainMetadata[sdf.terrainDataIndex];
            if (meta.traversalParams.y < 2f) return new float3(0.18f, 0.05f, 0.05f);

            float3 hitPoint = primaryPosition[pixel].xyz;
            float3 localPos = ShaderMath.WorldToLocalPoint(
                hitPoint, sdf.position, sdf.rotation, sdf.scaling);
            float R = meta.traversalParams.y;
            float cellLocal = math.max(meta.traversalParams.z, 1e-4f);
            float2 g = (localPos.xz - meta.traversalGridOrigin.xy) / cellLocal;
            if (g.x < 0f || g.y < 0f || g.x >= R || g.y >= R) return new float3(0.22f, 0.04f, 0.04f);

            int2 ci = new int2((int)math.floor(g.x), (int)math.floor(g.y));
            float cellMax = terrainTraversalGrid[(int)meta.traversalParams.x + ci.y * (int)R + ci.x];
            if (cellMax < -1e20f) return new float3(0.65f, 0f, 0.9f);

            float margin = meta.traversalParams.w;
            float minHeight = meta.worldSpace == 0 ? meta.heightFloor : 0f;
            float maxHeight = math.max(meta.boundsParams.x + margin, minHeight + 1e-3f);
            float t = math.saturate((cellMax + margin - minHeight) / math.max(maxHeight - minHeight, 1e-3f));
            float3 cold = new float3(0.08f, 0.14f, 0.45f);
            float3 mid = new float3(0.05f, 0.75f, 0.95f);
            float3 hot = new float3(1f, 0.85f, 0.15f);
            float3 heat = t < 0.5f
                ? math.lerp(cold, mid, t * 2f)
                : math.lerp(mid, hot, (t - 0.5f) * 2f);

            float depth = depthNormals[pixel].r * (worldData[0].farPlane - worldData[0].nearPlane);
            float footprint = TerrainFootprint(depth, depthNormals[pixel].gba, -rayDir)
                / math.max(sdf.scaling.x, 1e-5f);
            float2 f = g - math.floor(g);
            float2 edge = math.min(f, new float2(1f, 1f) - f) * cellLocal;
            float lineWidth = math.max(footprint * 0.75f, cellLocal * 0.0005f);
            float border = 1f - math.saturate(math.min(edge.x, edge.y) / lineWidth);
            return math.lerp(heat, new float3(1f, 1f, 1f), border * 0.85f);
        }

        /// <summary>
        /// Maps a continuous mip level to a distinct discrete color band for debug visualization.
        /// White = mip 0 (full res), progressing through the spectrum as mip level rises,
        /// dark gray for anything past what's realistically expected.
        /// </summary>
        private static float3 MipLevelColor(float mipLevel)
        {
            int level = (int)math.floor(mipLevel + 0.5f); // round to nearest whole mip for clean bands
            if (level <= 0) return new float3(1.0f, 1.0f, 1.0f);       // mip 0: white
            else if (level == 1) return new float3(0.0f, 1.0f, 0.0f);  // mip 1: green
            else if (level == 2) return new float3(0.0f, 1.0f, 1.0f);  // mip 2: cyan
            else if (level == 3) return new float3(0.0f, 0.0f, 1.0f);  // mip 3: blue
            else if (level == 4) return new float3(1.0f, 0.0f, 1.0f);  // mip 4: magenta
            else if (level == 5) return new float3(1.0f, 0.0f, 0.0f);  // mip 5: red
            else if (level == 6) return new float3(1.0f, 0.5f, 0.0f);  // mip 6: orange
            else if (level == 7) return new float3(1.0f, 1.0f, 0.0f);  // mip 7: yellow
            else return new float3(0.3f, 0.3f, 0.3f);                  // mip 8+: dark gray
        }

        #endregion debug
        #region main

        /// <summary>
        /// Writes the per-pixel cone-edge mask. This is a separate kernel so the large
        /// shading kernel below does not pay its register cost when CTSS is off.
        /// </summary>
        [Kernel(8, 8, 1)]
        public void ExecuteEdge(uint3 id)
        {
            int2 localPixel = new int2((int)id.x, (int)id.y);
            int2 pixel;
            if (enableCheckerboard == 1)
            {
                int framePass = frameCount & 1;
                pixel = new int2(localPixel.x * 2 + (framePass ^ (localPixel.y & 1)), localPixel.y);
            }
            else pixel = localPixel;
            if (pixel.x >= width || pixel.y >= height) return;

            float3 rayDir = SampleDirection(pixel);
            edgeMaskWrite[pixel] = new float4(ConeEdgeInfo(worldData[0].cameraOrigin, rayDir).x, 0f, 0f, 0f);
        }

        /// <summary>
        /// Executes the raymarching sequence.
        /// </summary>
        /// <summary>Raymarches one pixel per thread.</summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int2 localPixel = new int2((int)id.x, (int)id.y);
            int2 pixel;
            if (enableCheckerboard == 1) // Checkerboard pattern
            {
                int framePass = frameCount & 1;
                pixel = new int2(
                    localPixel.x * 2 + (framePass ^ (localPixel.y & 1)),
                    localPixel.y
                );
            }
            else pixel = localPixel; // Full resolution rendering
            if (pixel.x >= width || pixel.y >= height) return;

            outputTexture[pixel] = new float4(0, 0, 0, 0);
            depthNormals[pixel] = new float4(0, 0, 0, 0);
            entityIdBuffer[pixel.x + pixel.y * (int)width] = new uint2(uint.MaxValue, uint.MaxValue);

            float3 rayOrigin = worldData[0].cameraOrigin;

            float3 accumulatedBase = new float3(0f);
            float accumulatedRoughness = 0f;
            float accumulatedMetallic = 0f;
            float accumulatedReflectionWeight = 0f;
            int accumulatedFlags = 0;
            float3 accumulatedNormal = new float3(0f);
            float3 accumulatedPosition = new float3(0f);
            float3 rayDir = SampleDirection(pixel);
            float accumulatedDistance = 0f;
            int steps = 0;
        int ctssSamples = 0;
        float ctssCoverage = 1f;
        int validSamples = 0;
        int skySamples = 0;

            // The G-buffer has to describe one surface, not an average across a silhouette:
            // the reflection and refraction kernels start their rays from it. Keep the first
            // valid sample's hit for it while the colour stays the average of all samples.
            bool captured = false;
            int gbufferObject = -1;
            int gbufferMatches = 0;
            uint gbufferEntity = uint.MaxValue;
            float3 gbufferNormal = new float3(0f);
            float3 gbufferPosition = new float3(0f);
        float gbufferDistance = 0f;
            float gbufferRoughness = 0f;
            float gbufferMetallic = 0f;
            float3 gbufferBaseColor = new float3(0f);
            // Per-sample geometry distance/object for CTSS partial pixels (at most 4).
            // Used to pack the nearest non-captured geometry distance in materialBuffer.y
            // so the ocean can decide whether the other coverage share is in front of water.
            float4 sampleDists = new float4(1e30f, 1e30f, 1e30f, 1e30f);
            int4 sampleObjs = new int4(-1, -1, -1, -1);

            // A pixel the reconstructed silhouette crosses gets the 2x2 grid; everything
            // else takes a single centre sample. Both use the same trace call site, so this
            // kernel keeps one inlined shading graph (extra call sites here pushed its
            // compile time from ~100 s to over 12 minutes).
            float silhouette = edgeMaskWrite[pixel].x;
            bool partial = enableCtss == 1 && silhouette < 0.998f;
            if (enableCtss == 1) ctssCoverage = math.saturate(silhouette);

            int sampleCount = enableCtss == 1 ? (partial ? 4 : 1) : math.max(samplesPerPixel, 1);
            ctssSamples = enableCtss == 1 ? sampleCount : 0;

            for (int sampleIndex = 0; sampleIndex < sampleCount; sampleIndex++)
            {
                // Primary trace only. Reflection and refraction are separate kernels that
                // read this pass's G-buffer, so neither one is inlined here.
                float3 sampleDir = partial ? GridSampleDirection(pixel, sampleIndex) : rayDir;
                TracePrimary(pixel, rayOrigin, sampleDir, sampleIndex,
                    out float3 outputNormal, out float dist, out int tracedSteps,
                    out float3 baseColor, out float roughness, out float metallic,
                    out int flags, out float reflectionWeight, out float3 hitPosition,
                    out int hitObject, out uint hitEntity);
                steps += tracedSteps;

                // Never let one bad sample (zero-distance light, degenerate HDRI lookup,
                // non-finite normal) poison the pixel average and then the 5x5 denoiser
                // kernel. Invalid samples are dropped and the average is renormalised.
                if (!IsFinite(baseColor) || !IsFinite(outputNormal) || !IsFinite(dist) ||
                    !IsFinite(roughness) || !IsFinite(metallic) || !IsFinite(reflectionWeight))
                    continue;
                if (hitObject < 0) skySamples++;
                if (sampleIndex == 0) { sampleDists.x = dist; sampleObjs.x = hitObject; }
                else if (sampleIndex == 1) { sampleDists.y = dist; sampleObjs.y = hitObject; }
                else if (sampleIndex == 2) { sampleDists.z = dist; sampleObjs.z = hitObject; }
                else if (sampleIndex == 3) { sampleDists.w = dist; sampleObjs.w = hitObject; }

                if (!captured || SamplePriority(hitObject) > SamplePriority(gbufferObject))
                {
                    captured = true;
                    gbufferObject = hitObject;
                    gbufferEntity = hitEntity;
                    gbufferNormal = outputNormal;
                    gbufferPosition = hitPosition;
                    gbufferDistance = dist;
                    gbufferRoughness = roughness;
                    gbufferMetallic = metallic;
                    gbufferBaseColor = Sanitize(baseColor);
                    gbufferMatches = 1;
                }
                else if (hitObject == gbufferObject)
                {
                    gbufferMatches++;
                }

                accumulatedBase += Sanitize(baseColor);
                accumulatedRoughness += roughness;
                accumulatedMetallic += metallic;
                accumulatedReflectionWeight += reflectionWeight;
                accumulatedFlags |= flags;
                accumulatedNormal += outputNormal;
                accumulatedPosition += hitPosition;
                accumulatedDistance += dist;
                validSamples++;
            }

            float maxPossibleDistance = worldData[0].farPlane - worldData[0].nearPlane;
            float invSamples = validSamples > 0 ? 1f / validSamples : 0f;
            float3 baseRadiance = ClampRadiance(accumulatedBase * invSamples, 2048f);
            float3 finalNormal = Sanitize(accumulatedNormal * invSamples);
            if (math.dot(finalNormal, finalNormal) < 1e-8f)
                finalNormal = -rayDir;
            float finalDist = IsFinite(accumulatedDistance * invSamples) ? accumulatedDistance * invSamples : 0f;

            // The colour target holds only the stable base shading; the resolve pass adds
            // the denoised reflection/refraction channels back and applies the tonemapper.
            // Reflection and refraction are traced by their own kernels from this G-buffer.
            // Multi-sample (CTSS edge) pixels write the first sample's hit into the G-buffer
            // so the secondary passes see one surface; single-sample pixels are unaffected.
            bool useCaptured = captured;
            float3 gbufferNormalOut = useCaptured ? gbufferNormal : finalNormal;
            float gbufferDistOut = useCaptured ? gbufferDistance : finalDist;

            if (useCaptured && gbufferObject >= 0)
                entityIdBuffer[pixel.x + pixel.y * (int)width] = new uint2((uint)gbufferObject, gbufferEntity);

            outputTexture[pixel] = new float4(baseRadiance, 1f);
            depthNormals[pixel] = new float4(gbufferDistOut / maxPossibleDistance, gbufferNormalOut);
            primaryPosition[pixel] = new float4(
                Sanitize(useCaptured ? gbufferPosition : accumulatedPosition * invSamples), steps);

            // Denoiser inputs. Roughness comes from the roughness texture at this pixel.
            // w is the fraction of this pixel the captured surface covers: the reflection and
            // refraction channels are traced for that surface only, so they have to be scaled
            // by it (a coverage-blended colour with full-strength secondary light drew a rim
            // along silhouettes).
            // A sky-only pixel has no captured surface to describe: report full coverage so
            // it stays a plain sky pixel rather than a partial blend with a zero normal.
            float surfaceFraction = validSamples > 0 && gbufferObject >= 0
                ? math.saturate(gbufferMatches / (float)validSamples)
                : 1f;
            // The ocean pass blends water into the sky share of a CTSS partial-coverage
            // silhouette. Pack that share above the low flag bits so it can tell a
            // silhouette against sky from a silhouette against another object.
            int skyFraction16 = validSamples > 0 && surfaceFraction < 0.999f
                ? (int)(math.saturate(skySamples / (float)validSamples) * 65535f + 0.5f)
                : 0;
            // Nearest geometry sample that is not the captured surface. For CTSS partial
            // pixels the ocean uses it (packed in materialBuffer.y) to decide whether the
            // other coverage share is in front of the water or hidden behind it. Full pixels
            // keep the metallic value in y.
            float otherDistance = 1e30f;
            if (sampleObjs.x >= 0 && sampleObjs.x != gbufferObject) otherDistance = math.min(otherDistance, sampleDists.x);
            if (sampleObjs.y >= 0 && sampleObjs.y != gbufferObject) otherDistance = math.min(otherDistance, sampleDists.y);
            if (sampleObjs.z >= 0 && sampleObjs.z != gbufferObject) otherDistance = math.min(otherDistance, sampleDists.z);
            if (sampleObjs.w >= 0 && sampleObjs.w != gbufferObject) otherDistance = math.min(otherDistance, sampleDists.w);
            float otherFraction = validSamples > 0
                ? math.saturate((validSamples - gbufferMatches - skySamples) / (float)validSamples)
                : 0f;
            float otherDistNorm = 0f;
            if (partial && otherFraction > 0.001f && otherDistance < 1e29f)
                otherDistNorm = math.saturate(otherDistance / maxPossibleDistance);
            materialBuffer[pixel] = new float4(
                useCaptured ? gbufferRoughness : accumulatedRoughness * invSamples,
                partial && otherFraction > 0.001f
                    ? otherDistNorm
                    : (useCaptured ? gbufferMetallic : accumulatedMetallic * invSamples),
                // Flags are a union, not a per-sample value: bit 8 records that a reflection
                // ray will be traced, and which sample's stochastic lobe passes that test is
                // random. Taking only the captured sample's flags dropped reflections.
                accumulatedFlags | (skyFraction16 << 8),
                surfaceFraction);

            // CTSS partial pixels publish the captured foreground's base shading in gba so
            // the ocean can keep that coverage share while replacing the background share
            // with water. x remains the silhouette coverage ExecuteSer reads.
            float3 capturedBaseOut = partial && useCaptured && gbufferObject >= 0
                ? gbufferBaseColor
                : new float3(0f);
            edgeMaskWrite[pixel] = new float4(silhouette, capturedBaseOut);

            // A1 dispatch gating: the CPU skipped the trace kernel for this channel because
            // no DTO can produce a ray. Write exactly the zero sample the kernel's early-out
            // writes (alpha 1 for the denoiser) so no consumer sees last frame's/world's data.
            if (anyReflection == 0)
                reflectionTexture[pixel] = new float4(0f, 0f, 0f, 1f);
            if (anyRefraction == 0)
                refractionTexture[pixel] = new float4(0f, 0f, 0f, 1f);

            // CTSS debug views are shown linearly, so they replace the base shading and the
            // resolve pass is skipped for them.
            if (enableCtss == 1 && ctssDebug == 1)
                outputTexture[pixel] = new float4(math.saturate(ctssSamples / 8f), math.saturate(ctssCoverage), 0f, 1f);
            else if (enableCtss == 1 && ctssDebug == 2)
                outputTexture[pixel] = new float4(ctssCoverage, ctssCoverage, ctssCoverage, 1f);

            // Debug views are rendered by the separate ExecuteDebug kernel after the
            // trace passes. Keeping them out of this kernel removes the shadow probe,
            // BRDF debug path and terrain debug sampling from its compile graph.
        }

        /// <summary>
        /// Traces the reflection bounces of every pixel from the primary G-buffer and
        /// writes the reflection radiance channel. Runs after Execute.
        /// </summary>
        [Kernel(8, 8, 1)]
        public void ExecuteReflection(uint3 id)
        {
            int2 pixel;
            bool valid = ResolvePixel(id, out pixel);
            if (!valid) return;

            int sampleCount = ResolveSampleCount();
            float3 accumulated = new float3(0f);
            int validSamples = 0;
            int steps = 0;
            float3 sampleDir = SampleDirection(pixel);
            for (int sampleIndex = 0; sampleIndex < sampleCount; sampleIndex++)
            {
                float3 radiance = TraceReflection(pixel, sampleDir, sampleIndex, out int tracedSteps);
                steps += tracedSteps;
                if (!IsFinite(radiance)) continue;
                accumulated += ClampRadiance(radiance, 64f);
                validSamples++;
            }

            if (steps > 0)
            {
                float4 position = primaryPosition[pixel];
                primaryPosition[pixel] = new float4(position.xyz, position.w + steps);
            }

            float invSamples = validSamples > 0 ? 1f / validSamples : 0f;
            float3 channel = accumulated * invSamples;
            // A CTSS edge pixel's base colour is a blend of the surfaces its samples hit, and
            // this channel was traced for the captured one only. Scale it by the fraction of
            // the pixel that surface covers, or the edge gets full-strength secondary light
            // over a half-background colour (a bright or dark rim).
            if (enableCtss == 1) channel *= math.saturate(materialBuffer[pixel].w);
            // The alpha channel normally holds the validity/luma marker the denoiser reads.
            // Debug views bypass the denoiser, so Secondary-ray Diagnostics borrows it to
            // carry the reflection step count until ExecuteDebug consumes it.
            float alpha = 1f;
            if (debugMode == 21) alpha = steps;
            reflectionTexture[pixel] = new float4(ClampRadiance(channel, 64f), alpha);
        }

        /// <summary>
        /// Traces the refracted radiance of every pixel from the primary G-buffer and
        /// writes the refraction channel. Runs after the reflection kernel.
        /// </summary>
        [Kernel(8, 8, 1)]
        public void ExecuteRefraction(uint3 id)
        {
            int2 pixel;
            bool valid = ResolvePixel(id, out pixel);
            if (!valid) return;

            int sampleCount = ResolveSampleCount();
            float3 accumulated = new float3(0f);
            int validSamples = 0;
            int steps = 0;
            float travelTotal = 0f;
            float3 sampleDir = SampleDirection(pixel);
            for (int sampleIndex = 0; sampleIndex < sampleCount; sampleIndex++)
            {
                float3 radiance = TraceRefraction(pixel, sampleDir, out int tracedSteps, out float travel);
                steps += tracedSteps;
                travelTotal += travel;
                if (!IsFinite(radiance)) continue;
                accumulated += ClampRadiance(radiance, 64f);
                validSamples++;
            }

            // Preserve the trace cost so the debug kernel can report primary + reflection +
            // refraction without re-tracing. Only debug mode 4 reads this channel.
            if (steps > 0)
            {
                float4 position = primaryPosition[pixel];
                primaryPosition[pixel] = new float4(position.xyz, position.w + steps);
            }

            float invSamples = validSamples > 0 ? 1f / validSamples : 0f;
            float3 channel = accumulated * invSamples;
            // Same rule as the reflection channel: only the fraction of the pixel covered by
            // the captured surface shows transmitted light.
            if (enableCtss == 1) channel *= math.saturate(materialBuffer[pixel].w);
            float alpha = 1f;
            if (debugMode == 21) alpha = steps;
            refractionTexture[pixel] = new float4(ClampRadiance(channel, 64f), alpha);

            // Refraction diagnostics: R = path length inside glass (10 units per unit),
            // G = transmitted luminance, B = valid sample fraction. Shows whether an
            // absorption tint is receiving a non-zero path length at all.
            if (debugMode == 16)
            {
                float inv = validSamples > 0 ? 1f / validSamples : 0f;
                float traveled = travelTotal * inv;
                outputTexture[pixel] = new float4(
                    math.saturate(traveled / 10f),
                    math.saturate(math.dot(channel, new float3(0.2126f, 0.7152f, 0.0722f))),
                    (float)validSamples / math.max(sampleCount, 1),
                    1f);
            }
        }

        /// <summary>
        /// Debug views, read back from the G-buffer after all trace passes. Keeping these
        /// out of Execute/ExecuteReflection/ExecuteRefraction means their debug-only shadow
        /// probes, BRDF evaluation and terrain sampling do not sit in the hot compile graph.
        /// </summary>
        [Kernel(8, 8, 1)]
        public void ExecuteDebug(uint3 id)
        {
            // Mode 16 is produced by ExecuteRefraction, which still owns the absorption
            // path-length numbers it measures.
            if (debugMode == 0 || debugMode == 16) return;

            int2 pixel;
            if (!ResolvePixel(id, out pixel)) return;
            float3 rayOrigin = worldData[0].cameraOrigin;
            float3 rayDir = SampleDirection(pixel);
            float maxPossibleDistance = worldData[0].farPlane - worldData[0].nearPlane;

            if (debugMode == 1) // Depth buffer
            {
                float depth = depthNormals[pixel].r;
                outputTexture[pixel] = new float4(depth, depth, depth, 1);
            }
            else if (debugMode == 2) // World normal buffer
                outputTexture[pixel] = new float4(depthNormals[pixel].gba, 1);
            else if (debugMode == 3) // Object ID buffer
            {
                float3 objColor = ShaderMath.IntToColor(entityIdBuffer[pixel.x + pixel.y * (int)width].x);
                outputTexture[pixel] = new float4(objColor, 1);
            }
            else if (debugMode == 4) // Ray steps: R = 0..max, G = max..2*max, B = 2*max..3*max
            {
                int total = (int)primaryPosition[pixel].w;
                int maxSteps = worldData[0].maxRaySteps;
                float stepValue1 = math.saturate((float)total / maxSteps);
                float stepValue2 = math.saturate((float)(total - maxSteps) / maxSteps);
                float stepValue3 = math.saturate((float)(total - maxSteps * 2) / maxSteps);
                outputTexture[pixel] = new float4(stepValue1, stepValue2, stepValue3, 1);
            }
            else if (debugMode == 5) // Shadows
            {
                float3 shadowColor = new float3(1, 0, 0);
                uint2 idData = entityIdBuffer[pixel.x + pixel.y * (int)width];
                if (idData.x != uint.MaxValue)
                {
                    float3 hitPoint = rayOrigin + rayDir * depthNormals[pixel].r * maxPossibleDistance;
                    float3 normal = depthNormals[pixel].gba;
                    if (math.length(worldData[0].mainLightDir) > 0f)
                    {
                        float3 shadowOrigin = hitPoint + normal * EPSILON * REFLECTION_BIAS;
                        shadowColor = SoftShadow(shadowOrigin, worldData[0].mainLightDir, uint.MaxValue, SHADOW_RAY_UNLIMITED);
                    }
                }
                outputTexture[pixel] = new float4(shadowColor, 1);
            }
            else if (debugMode == 6 || debugMode == 7 || debugMode == 8) // Light Contribution; 7/8 are legacy aliases
            {
                float3 objColor = new float3(1, 0, 1);
                uint2 idData = entityIdBuffer[pixel.x + pixel.y * (int)width];
                if (idData.x != uint.MaxValue)
                {
                    float depth = depthNormals[pixel].r;
                    float3 hitPoint = rayOrigin + rayDir * depth * maxPossibleDistance;
                    objColor = DebugLightContribution(pixel, rayDir, hitPoint, depth);
                }
                outputTexture[pixel] = new float4(objColor, 1);
            }
            else if (debugMode == 9) // Mip cascades
            {
                float3 objColor = new float3(0, 0, 0);
                uint2 idData = entityIdBuffer[pixel.x + pixel.y * (int)width];
                if (idData.x != uint.MaxValue)
                {
                    SDFObjectDTO sdf = sdfObjects[(int)idData.x];
                    if (sdf.albedoTexMetaID >= 0)
                    {
                        float depth = depthNormals[pixel].r * maxPossibleDistance;
                        float scale = math.rcp(math.max(sdf.texTilingOffset.x, EPSILON));
                        float mipLevel = EstimateMipLevel(depth, scale, textureMetadata[sdf.albedoTexMetaID].resolution);
                        objColor = MipLevelColor(mipLevel);
                    }
                }
                outputTexture[pixel] = new float4(objColor, 1);
            }
            else if (debugMode == 11) // Per-pixel roughness (from the material's roughness texture)
            {
                float roughness = materialBuffer[pixel].x;
                outputTexture[pixel] = new float4(roughness, roughness, roughness, 1);
            }
            else if (debugMode == 12) // Material flags: R = reflection, G = refraction, B = reflection was traced
            {
                int flags = (int)materialBuffer[pixel].z;
                outputTexture[pixel] = new float4(
                    (flags & 1) != 0 ? 1f : 0f,
                    (flags & 2) != 0 ? 1f : 0f,
                    (flags & 8) != 0 ? 1f : 0f,
                    1f);
            }
            else if (debugMode == 13) // Reflection cutoff mask: white = approximated, green = ray traced
            {
                float3 objColor = new float3(0f);
                uint2 idData = entityIdBuffer[pixel.x + pixel.y * (int)width];
                if (idData.x != uint.MaxValue && (int)idData.x < sdfObjects.Length)
                {
                    SDFObjectDTO sdf = sdfObjects[(int)idData.x];
                    float roughness = materialBuffer[pixel].x;
                    int flags = (int)materialBuffer[pixel].z;
                    if ((flags & 1) != 0)
                    {
                        objColor = roughness > sdf.reflectionCutoff
                            ? new float3(1f)                    // approximated: no reflection rays
                            : new float3(0f, 0.35f, 0f);        // traced
                    }
                }
                outputTexture[pixel] = new float4(objColor, 1);
            }
            else if (debugMode == 14) // Terrain layer weights: R = ground, G = cliff, B = snow
            {
                TerrainDebugInfo(pixel, rayOrigin, rayDir, out float3 weights, out _);
                outputTexture[pixel] = new float4(weights, 1);
            }
            else if (debugMode == 15) // Terrain masks: R = steepness, G = altitude, B = normal.y
            {
                TerrainDebugInfo(pixel, rayOrigin, rayDir, out _, out float3 masks);
                outputTexture[pixel] = new float4(masks, 1);
            }
            else if (debugMode == 17) // Grass mask: R = 1 blade, 0.5 terrain, 0 sky
            {
                TerrainGrassInfo(pixel, out float4 grassInfo);
                outputTexture[pixel] = new float4(grassInfo.x, grassInfo.x, grassInfo.x, 1);
            }
            else if (debugMode == 18) // Grass placement: R = density, G = blade height fraction
            {
                TerrainGrassInfo(pixel, out float4 grassInfo);
                outputTexture[pixel] = new float4(grassInfo.y, grassInfo.z,
                    math.saturate(grassInfo.w / 2f), 1);
            }
            else if (debugMode == 19) // Terrain LOD of the streamed chunk sampled by the hit
            {
                outputTexture[pixel] = new float4(DebugTerrainLod(pixel), 1f);
            }
            else if (debugMode == 20 || debugMode == 23) // AO breakdown or normal-map influence
            {
                // Both views need the shaded material the primary pass actually used.
                // Load it once here instead of putting a second terrain/normal-map path in
                // the hot Execute kernel. LoadPrimaryHit mirrors the primary evaluation.
                bool loaded = LoadPrimaryHit(pixel, rayDir, out int shadeObjectIndex,
                    out float3 shadeHitPoint, out float shadeDepth, out float3 shadeNormal,
                    out float3 shadeFinalNormal, out float3 shadeAlbedo, out float shadeMetallic,
                    out float shadeRoughness, out float terrainAO, out SDFObjectDTO shadeSdf);
                if (!loaded)
                {
                    outputTexture[pixel] = new float4(0f, 0f, 0f, 1f);
                }
                else if (debugMode == 20) // AO breakdown: R = inter-object, G = self, B = terrain AO, A = combined
                {
                    SDFObjectDTO sdf = shadeSdf;
                    float strength = math.saturate(sdf.aoValues.x);
                    float inter = 1f;
                    float self = 1f;
                    float combined = 1f;
                    if (strength > 0f)
                    {
                        inter = CalculateInterObjectAO(shadeHitPoint, shadeNormal, sdf.entityID, sdf.aoValues);
                        if (sdf.type != 9 && (selfAoMode == SELF_AO_MODE_SDF || selfAoMode == SELF_AO_MODE_RAYMARCH))
                        {
                            // Same outward-normal hemisphere and estimator choice as
                            // CalculateAmbientOcclusion.
                            bool conservative = IsApproximateDistance(sdf);
                            bool probeSafe = conservative && DsdfIsSelfAoProbeSafe(sdf);
                            bool useSdfSamples = (!conservative && (selfAoMode == SELF_AO_MODE_SDF || DsdfIsCertified(sdf)))
                                || probeSafe;
                            float3 selfNormal = shadeNormal;
                            if (!conservative || probeSafe)
                            {
                                selfNormal = FastNormalSingleObject(shadeHitPoint, sdf);
                                if (!IsFinite(selfNormal)) selfNormal = shadeNormal;
                            }
                            if (useSdfSamples)
                                self = CalculateSelfAOFromSdf(shadeHitPoint, selfNormal, sdf, sdf.aoValues);
                            else if (selfAoMode == SELF_AO_MODE_RAYMARCH || conservative)
                                self = CalculateSelfAOFromRays(shadeHitPoint, selfNormal, sdf, sdf.aoValues);
                        }
                        combined = math.lerp(1f, inter * self, strength);
                    }
                    if (sdf.type == 9) combined = math.min(combined, terrainAO);
                    outputTexture[pixel] = new float4(inter, self, terrainAO, combined);
                }
                else // Normal-map influence: |shaded normal - geometric normal| per world axis
                {
                    float3 delta = shadeFinalNormal - shadeNormal;
                    outputTexture[pixel] = new float4(
                        math.saturate(math.abs(delta.x) * 8f),
                        math.saturate(math.abs(delta.y) * 8f),
                        math.saturate(math.abs(delta.z) * 8f),
                        math.saturate(1f - math.dot(shadeNormal, shadeFinalNormal)));
                }
            }
            else if (debugMode == 21) // Secondary-ray diagnostics: R = reflection steps, G = refraction, B = primary
            {
                float reflectionSteps = reflectionTexture[pixel].a;
                float refractionSteps = refractionTexture[pixel].a;
                float totalSteps = primaryPosition[pixel].w;
                float primarySteps = math.max(0f, totalSteps - reflectionSteps - refractionSteps);
                float stepBudget = math.max((float)worldData[0].maxRaySteps, 1f);
                outputTexture[pixel] = new float4(
                    math.saturate(reflectionSteps / stepBudget),
                    math.saturate(refractionSteps / stepBudget),
                    math.saturate(primarySteps / stepBudget),
                    1f);
            }
            else if (debugMode == 22) // Triplanar UV weights: R/G/B = X/Y/Z projection blend
            {
                float3 weights = new float3(0f);
                uint2 idData = entityIdBuffer[pixel.x + pixel.y * (int)width];
                if (idData.x != uint.MaxValue && (int)idData.x < sdfObjects.Length)
                {
                    int objectIndex = (int)idData.x;
                    float3 hitPoint = primaryPosition[pixel].xyz;
                    SDFObjectDTO sdf = sdfObjects[objectIndex];
                    sdf = ResolveDsdfMaterial(sdf, hitPoint);
                    if (sdf.type != 9)
                    {
                        float3 localGeoNormal = WorldNormalToLocal(depthNormals[pixel].gba, sdf);
                        weights = TriplanarWeights(localGeoNormal, sdf.triplanarBlend);
                    }
                }
                outputTexture[pixel] = new float4(weights, 1f);
            }
            else if (debugMode == 33) // DSDF certification: R=exact union, G=bounds verified, B=leaf mask present
            {
                uint2 idData = entityIdBuffer[pixel.x + pixel.y * (int)width];
                float3 color = new float3(0.04f, 0.04f, 0.05f);
                if (idData.x != uint.MaxValue && (int)idData.x < sdfObjects.Length)
                {
                    SDFObjectDTO sdf = sdfObjects[(int)idData.x];
                    if (sdf.type == 16)
                    {
                        int flags = (int)sdf.parameters.x;
                        color = new float3(
                            (flags & DSDF_FLAG_EXACT_UNION) != 0 ? 1f : 0f,
                            (flags & DSDF_FLAG_BOUNDS_VERIFIED) != 0 ? 1f : 0f,
                            sdf.dsdfLeafWord >= 0 ? 1f : 0f);
                        // Uncertified DSDF stays dark red instead of indistinguishable black.
                        if ((flags & DSDF_FLAG_EXACT_UNION) == 0) color = new float3(0.4f, 0.06f, 0.06f);
                    }
                    else color = new float3(0.12f, 0.12f, 0.12f);
                }
                outputTexture[pixel] = new float4(color, 1f);
            }
            else if (debugMode == 34) // DSDF leaf mask for the primary ray of the hit DSDF
            {
                uint2 idData = entityIdBuffer[pixel.x + pixel.y * (int)width];
                float4 color = new float4(0f, 0f, 0f, 1f);
                if (idData.x != uint.MaxValue && (int)idData.x < sdfObjects.Length)
                {
                    int objectIndex = (int)idData.x;
                    SDFObjectDTO sdf = sdfObjects[objectIndex];
                    if (sdf.type == 16 && sdf.dsdfLeafWord >= 0)
                    {
                        uint4 rayMask = RayCandidateMask(rayOrigin, rayDir, worldData[0].farPlane, out uint4 leafMask, true, true);
                        uint word = sdf.dsdfLeafWord == 0 ? leafMask.x :
                            sdf.dsdfLeafWord == 1 ? leafMask.y :
                            sdf.dsdfLeafWord == 2 ? leafMask.z : leafMask.w;
                        int active = PopCount(word);
                        int leafCount = sdfLeafMeta[objectIndex].w;
                        color = new float4(
                            math.saturate((float)active / math.max((float)leafCount, 1f)),
                            math.saturate((float)active / 8f),
                            1f,
                            1f);
                    }
                    else if (sdf.type == 16)
                    {
                        color = new float4(0.4f, 0.06f, 0.06f, 1f); // uncertified DSDF: no leaf mask
                    }
                }
                outputTexture[pixel] = color;
            }
            else if (debugMode == 35) // Bound candidate counts for the primary ray
            {
                uint4 rayMask = RayCandidateMask(rayOrigin, rayDir, worldData[0].farPlane, out uint4 leafMask, true, true);
                int objectCandidates = PopCount(rayMask.x) + PopCount(rayMask.y) + PopCount(rayMask.z) + PopCount(rayMask.w);
                int leafCandidates = PopCount(leafMask.x) + PopCount(leafMask.y) + PopCount(leafMask.z) + PopCount(leafMask.w);
                uint2 idData = entityIdBuffer[pixel.x + pixel.y * (int)width];
                float hit = idData.x != uint.MaxValue ? 1f : 0f;
                outputTexture[pixel] = new float4(
                    math.saturate((float)objectCandidates / 8f),
                    math.saturate((float)leafCandidates / 8f),
                    hit,
                    1f);
            }
            else if (debugMode == 36) // DSDF sub-bounds: R=has grid, G=ray touches cells, B=DSDF hit
            {
                uint2 idData = entityIdBuffer[pixel.x + pixel.y * (int)width];
                float4 color = new float4(0f, 0f, 0f, 1f);
                if (idData.x != uint.MaxValue && (int)idData.x < sdfObjects.Length)
                {
                    int objectIndex = (int)idData.x;
                    SDFObjectDTO sdf = sdfObjects[objectIndex];
                    if (sdf.type == 16)
                    {
                        bool has = ((int)sdf.parameters.x & DSDF_FLAG_SUB_BOUNDS) != 0;
                        bool touches = has && RayTouchesSubBounds(objectIndex, rayOrigin, rayDir,
                            worldData[0].farPlane + 0.01f);
                        color = new float4(has ? 1f : 0f, touches ? 1f : 0f, 1f, 1f);
                    }
                }
                outputTexture[pixel] = color;
            }
            else if (debugMode == 37) // Terrain traversal grid and conservative cell maxima
            {
                outputTexture[pixel] = new float4(DebugTerrainTraversal(pixel, rayDir), 1f);
            }
        }

        /// <summary>
        /// Sub-pixel edge reconstruction for internal edges, as a second stage over the
        /// primary result.
        /// </summary>
        /// <remarks>
        /// Runs only on fully covered CTSS pixels. Those are exactly the pixels whose hit
        /// group the cone could not split, so an internal crease inside them is invisible to
        /// the edge pass and is found from the multi-scale surface normal instead.
        /// </remarks>
        [Kernel(8, 8, 1)]
        public void ExecuteSer(uint3 id)
        {
            if (enableCtss == 0 || enableSer == 0) return;
            if (debugMode > 0 || ctssDebug > 0) return;

            int2 pixel;
            bool valid = ResolvePixel(id, out pixel);
            if (!valid) return;

            float silhouette = edgeMaskWrite[pixel].x;
            if (math.saturate(silhouette) < 0.998f) return;

            float3 rayDir = SampleDirection(pixel);
            float3 serColor;
            float serWeight;
            SerInternalEdge(pixel, rayDir, out serColor, out serWeight);
            if (serWeight <= 0f || !IsFinite(serColor)) return;

            float3 baseColor = outputTexture[pixel].rgb;
            if (!IsFinite(baseColor)) return;
            outputTexture[pixel] = new float4(
                math.lerp(Sanitize(baseColor), Sanitize(serColor), serWeight), 1f);
        }

        /// <summary>
        /// Ocean contact proximity: for each adopted water pixel, evaluate every SDF object's
        /// field once at the ocean hit point and keep the minimum distance and closest object.
        /// This is the same one-sample-per-object loop as CalculateInterObjectAO (no ray march,
        /// no tracing); it reuses ObjectSDF/terrain/DSDF sampling directly so primitive, terrain
        /// and DSDF results match the SDF renderer exactly. Runs after the ocean surface pass
        /// has written primaryPosition and the ocean-surface material flag.
        /// </summary>
        [Kernel(8, 8, 1)]
        public void ExecuteOceanProximity(uint3 id)
        {
            int2 pixel;
            if (!ResolvePixel(id, out pixel)) return;

            float reach = math.max(oceanProximityReach, 0.1f);
            float4 invalid = new float4(reach, -1f, -1f, 0f);
            float4 material = materialBuffer[pixel];
            int flags = (int)material.z;
            if (material.w < 0.999f || (flags & OCEAN_SURFACE_FLAG) == 0)
            {
                oceanProximity[pixel] = invalid;
                return;
            }

            float3 pos = primaryPosition[pixel].xyz;
            float best = reach;
            float bestType = -1f;
            float bestIndex = -1f;
            for (int i = 0; i < sdfObjects.Length; i++)
            {
                SDFObjectDTO sdf = sdfObjects[i];
                // Same bounds filter as the AO scan. Conservative/repeated fields bypass it
                // and are evaluated directly, preserving exact parity for every object kind.
                if (CanUseBoundsForAuxiliaryCull(sdf))
                {
                    float3 offset = pos - sdf.bounds.xyz;
                    float radius = sdf.bounds.w + best;
                    if (math.dot(offset, offset) > radius * radius) continue;
                }
                if (sdf.type == 9 && TerrainLowerBound(sdf, pos, 0, out float terrainReach)
                    && terrainReach > best) continue;
                float dist = math.max(math.abs(ObjectSDF(pos, sdf, 0, 0xFFFFFFFFu)), 0f);
                if (dist < best)
                {
                    best = dist;
                    bestType = (float)sdf.type;
                    bestIndex = (float)i;
                }
            }
            oceanProximity[pixel] = new float4(best, bestType, bestIndex, 1f);
        }

        /// <summary>
        /// Ocean coastline wave field: evaluates the SDF world test once per texel over a
        /// camera-following world-space grid at mean sea level and writes the nearest unsigned
        /// distance (capped at oceanCoastReach), closest object type, closest index and a valid
        /// bit. The ocean surface pass samples the field by world XZ to lower wave heights
        /// through the editable coast curve; while active that curve replaces the legacy
        /// terrain-depth shoaling. The loop mirrors ExecuteOceanProximity (same ObjectSDF /
        /// terrain / DSDF evaluator and bounds cull) so every SDF surface contributes its exact
        /// renderer distance. The grid is independent of checkerboard parity and camera jitter,
        /// which keeps the wave attenuation world-stable across views and frames.
        /// </summary>
        [Kernel(8, 8, 1)]
        public void ExecuteOceanCoastProximity(uint3 id)
        {
            int resolution = math.max(oceanCoastFieldResolution, 2);
            int2 texel = new int2((int)id.x, (int)id.y);
            if (texel.x >= resolution || texel.y >= resolution) return;

            float reach = math.max(oceanCoastReach, 0.1f);
            SDFWorldDTO world = worldData[0];
            float2 worldXZ = oceanCoastFieldOrigin +
                (new float2(texel.x + 0.5f, texel.y + 0.5f) / (float)resolution) *
                oceanCoastFieldDomainM;
            float3 pos = new float3(worldXZ.x, world.waterLevel, worldXZ.y);

            float best = reach;
            float bestType = -1f;
            float bestIndex = -1f;
            for (int i = 0; i < sdfObjects.Length; i++)
            {
                SDFObjectDTO sdf = sdfObjects[i];
                if (CanUseBoundsForAuxiliaryCull(sdf))
                {
                    float3 offset = pos - sdf.bounds.xyz;
                    float radius = sdf.bounds.w + best;
                    if (math.dot(offset, offset) > radius * radius) continue;
                }
                if (sdf.type == 9 && TerrainLowerBound(sdf, pos, 0, out float terrainReach)
                    && terrainReach > best) continue;
                float dist = math.max(math.abs(ObjectSDF(pos, sdf, 0, 0xFFFFFFFFu)), 0f);
                if (dist < best)
                {
                    best = dist;
                    bestType = (float)sdf.type;
                    bestIndex = (float)i;
                }
            }
            oceanCoastField[texel] = new float4(best, bestType, bestIndex, 1f);
        }

        #endregion main
    }
}
