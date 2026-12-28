//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Terrain
{
    /// <summary>
    /// Grass blade field for SDF terrains.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is a reimplementation of the SDF-blade technique from MonterMan's
    /// "grass field with blades" (https://www.shadertoy.com/view/dd2cWh, forked as
    /// https://www.shadertoy.com/view/NfjyDD and used here as the visual reference),
    /// written in this engine's shader dialect and reparameterized in world units.
    /// Only the technique is taken from the reference - no code is copied.
    /// </para>
    /// <para>
    /// A blade is the reference's 2D crescent (two circles subtracted from each other,
    /// clipped to a half plane) thickened in Z with a round extrusion, so a blade is a
    /// thin vertical ribbon. The field repeats that blade over a square grid, with a
    /// per-cell random rotation, jitter and size, and evaluates the 3x3 neighbourhood
    /// of cells around the sample. The 3x3 window is what keeps the distance estimate a
    /// lower bound on the distance to the nearest blade: a blade is a little wider than
    /// its cell, so a single cell lookup would make the raymarcher step through blades.
    /// </para>
    /// <para>
    /// Everything below is written in the subset of C# that DivisionCompute translates
    /// to HLSL, so the same field drives the GPU shader and the CPU tools/tests (like
    /// <see cref="TerrainRendering.TerrainLayerWeights"/>). Shape-space constants follow
    /// the reference exactly: the shape is defined with the blade base at y = 0 and the
    /// tip at y = <see cref="BladeShapeHeight"/>, and a world blade is that shape scaled
    /// uniformly by <c>bladeHeight / BladeShapeHeight</c>.
    /// </para>
    /// </remarks>
    public static class TerrainGrass
    {
        /// <summary>Height of a blade in shape units, i.e. the reference's crescent tip
        /// after its <c>p.y -= 1.0</c> base shift.</summary>
        public const float BladeShapeHeight = 1.1166667f;

        /// <summary>One divided by <see cref="BladeShapeHeight"/>: shape units per world unit.</summary>
        public const float BladeShapeInvHeight = 0.8955224f;

        /// <summary>Two pi.</summary>
        public const float Tau = 6.2831853f;

        /// <summary>Shape-space width of a blade: its crescent spans x in [-0.2766, 0.2883].</summary>
        public const float BladeShapeWidth = 0.5649f;

        /// <summary>Smallest per-cell blade size multiplier (relative to the nominal blade).</summary>
        public const float BladeScaleMin = 0.55f;

        /// <summary>Largest per-cell blade size multiplier.</summary>
        public const float BladeScaleMax = 1.35f;

        /// <summary>
        /// Top of the grass band as a fraction of the blade height. The band is where
        /// blades have to be evaluated at all; it has to cover the tallest blade so no
        /// blade pokes out of it (the crescent tip plus the thickness offset of a blade at
        /// <see cref="BladeScaleMax"/> reaches about 1.38x the nominal blade height).
        /// </summary>
        public const float BandTopScale = 1.50f;

        /// <summary>
        /// How far above <see cref="BandTopScale"/> the exact field is still evaluated
        /// instead of taking the cheap "distance to the band" step. Must be large enough
        /// that the cheap step never falls under the raymarcher's hit epsilon near the
        /// band boundary, which would report a hit in mid air.
        /// </summary>
        public const float BandMarginScale = 0.65f;

        /// <summary>Blade fields below this height (in world units) are treated as off.</summary>
        public const float MinBladeHeight = 1e-3f;

        /// <summary>How strongly a blade's orientation leans towards its clump's direction.</summary>
        public const float ClumpTurn = 0.45f;

        /// <summary>Ribbon half width at the tip, as a fraction of the half width at the base.</summary>
        public const float BladeTipWidth = 0.92f;

        /// <summary>Smallest per-blade width multiplier.</summary>
        public const float BladeWidthMin = 0.7f;

        /// <summary>Largest per-blade width multiplier.</summary>
        public const float BladeWidthMax = 1.35f;

        /// <summary>Blade lean (tip offset from the base) as a fraction of the blade height.</summary>
        public const float BladeBendMin = 0.10f;

        /// <summary>Largest blade lean as a fraction of the blade height.</summary>
        public const float BladeBendMax = 0.30f;

        /// <summary>Cell jitter as a fraction of the cell size.</summary>
        public const float BladeJitter = 0.5f;

        /// <summary>Clump size in blade cells (larger = broader patches of shared direction).</summary>
        public const float ClumpCells = 7.0f;

        /// <summary>Largest blade height variation a material can ask for (a multiple of the
        /// nominal blade height).</summary>
        public const float HeightVariationMax = 10.0f;

        /// <summary>Smallest height multiplier the field can return, so a very strong variation
        /// can shrink a patch to almost nothing but never mirror the blades.</summary>
        public const float MinHeightFactor = 0.05f;


        // ---------------------------------------------------------------------
        // Hashing
        // ---------------------------------------------------------------------

        /// <summary>
        /// The reference's hash42: four pseudo-random values in [0,1) from a 2D cell id.
        /// </summary>
        /// <param name="p">Cell id</param>
        public static float4 Hash42(float2 p)
        {
            float4 p4 = math.frac(new float4(p.x, p.y, p.x, p.y)
                * new float4(0.1031f, 0.1030f, 0.0973f, 0.1099f));
            float offset = math.dot(p4, new float4(p4.w, p4.z, p4.x, p4.y) + new float4(33.33f, 33.33f, 33.33f, 33.33f));
            p4 = p4 + new float4(offset, offset, offset, offset);
            return math.frac(new float4(p4.x + p4.y, p4.x + p4.z, p4.y + p4.z, p4.z + p4.w)
                * new float4(p4.z, p4.y, p4.w, p4.x));
        }

        // ---------------------------------------------------------------------
        // Blade shape
        // ---------------------------------------------------------------------

        /// <summary>
        /// The reference's <c>sdGrassBlade2d</c>: a crescent (outer circle minus an inner
        /// circle) clipped by two half planes, so it reads as a blade that is wide at the
        /// base and pointed at the tip. <paramref name="p"/> is in shape space, with
        /// y measured up from the blade base.
        /// </summary>
        /// <param name="p">Sample point in shape space</param>
        public static float BladeShape2D(float2 p)
        {
            // The reference evaluates the crescent with its base clamped at y = -1.
            float2 s = new float2(p.x, p.y - 1.0f);

            float2 outerOffset = s - new float2(1.7f, -1.3f);
            float distance = math.sqrt(math.dot(outerOffset, outerOffset)) - 2.0f;

            float2 innerOffset = s - new float2(1.7f, -1.0f);
            float inner = math.sqrt(math.dot(innerOffset, innerOffset)) - 1.8f;
            distance = math.max(distance, -inner);          // opSubtraction: outer - inner
            distance = math.max(distance, -(s.y + 1.0f));   // clip the base
            distance = math.max(distance, s.x - 1.7f);      // clip the far side of the crescent

            return distance;
        }

        /// <summary>
        /// Round extrusion of <see cref="BladeShape2D"/> along Z: the blade is the set of
        /// points within <paramref name="thickness"/> of the 2D crescent.
        /// </summary>
        /// <param name="p">Sample point in shape space</param>
        /// <param name="thickness">Half thickness in shape units</param>
        public static float BladeShape3D(float3 p, float thickness)
        {
            float flat = math.max(0f, BladeShape2D(new float2(p.x, p.y)));
            return math.sqrt(flat * flat + p.z * p.z) - thickness;
        }

        // ---------------------------------------------------------------------
        // Field
        // ---------------------------------------------------------------------

        /// <summary>
        /// Ribbon blade: a thin tapered strip. <paramref name="p"/> is in blade units, where
        /// y is the height up the blade (0 = base, 1 = tip) and x is the horizontal offset
        /// from the blade's axis, both in world units divided by the blade height.
        /// </summary>
        /// <param name="p">Sample point in blade units</param>
        /// <param name="halfWidth">Half width at the base, in blade units</param>
        /// <remarks>
        /// The blade tapers to a quarter of its base width at the tip. The distance is the
        /// distance to the blade's vertical axis minus the local half width, which
        /// underestimates the true distance wherever the width changes (the surface leans
        /// inwards), so the field stays conservative and the raymarcher cannot tunnel.
        /// </remarks>
        public static float BladeRibbon2D(float2 p, float halfWidth)
        {
            float height = math.clamp(p.y, 0.0f, 1.0f);
            float offset = p.y - height;
            float axisDistance = math.sqrt(p.x * p.x + offset * offset);
            float widthHere = halfWidth * (1.0f - BladeTipWidth * height);
            return axisDistance - widthHere;
        }

        /// <summary>
        /// Round extrusion of <see cref="BladeRibbon2D"/> along Z: the blade is the set of
        /// points within <paramref name="halfThickness"/> of the ribbon.
        /// </summary>
        /// <param name="p">Sample point in blade units</param>
        /// <param name="halfWidth">Half width at the base, in blade units</param>
        /// <param name="halfThickness">Half thickness, in blade units</param>
        public static float BladeRibbon3D(float3 p, float halfWidth, float halfThickness)
        {
            float flat = math.max(0f, BladeRibbon2D(new float2(p.x, p.y), halfWidth));
            return math.sqrt(flat * flat + p.z * p.z) - halfThickness;
        }

        // ---------------------------------------------------------------------
        // Field
        // ---------------------------------------------------------------------

        /// <summary>
        /// Distance to the nearest grass blade around a point, and that blade's face normal.
        /// </summary>
        /// <param name="localPos">Sample position in terrain-local space</param>
        /// <param name="groundY">Terrain surface height below the sample (terrain-local Y)</param>
        /// <param name="spacing">World distance between blade cells</param>
        /// <param name="bladeHeight">Blade height in world units (already includes the
        /// density and distance fades)</param>
        /// <param name="bladeWidth">Blade silhouette width in world units (ribbon shape)</param>
        /// <param name="bladeThickness">Blade thickness in world units</param>
        /// <param name="clumpTurn">How strongly a blade leans towards its clump's direction</param>
        /// <param name="bladeKind">0 = the reference crescent (default), 1 = thin tapered ribbon</param>
        /// <param name="wind">(x, z) horizontal offset of the blade tips in world units, i.e.
        /// the shear that wind applies to a full-size blade; z is the flutter phase</param>
        /// <returns>(distance, faceNormal.x, faceNormal.z, 0). The face normal is the
        /// horizontal normal of the nearest blade; the caller orients it towards the viewer.</returns>
        /// <remarks>
        /// <para>
        /// Two shapes share one grid. The default ribbon is a thin tapered strip whose width
        /// is a world-space setting independent of its height: that is what lets the grid be
        /// dense. The reference crescent is as wide as its height, so a dense grid cannot
        /// resolve it with a 3x3 neighbour check (the reference has the same limitation and
        /// hides it behind a quarter-pixel hit test); it is kept for the fidelity test.
        /// </para>
        /// <para>
        /// The per-cell random size is bounded to [<see cref="BladeScaleMin"/>,
        /// <see cref="BladeScaleMax"/>] instead of the reference's <c>1/sqrt(rand.w)</c>:
        /// an unbounded scale lets a single blade grow many cells wide, which the 3x3
        /// neighbour window cannot see, and the raymarcher then steps through it.
        /// </para>
        /// <para>
        /// The wind shear and the per-cell lean are applied to the sample point (equivalent to
        /// displacing the blade), neither is distance preserving; the result is scaled by the
        /// shear's worst-case compression so the field stays a lower bound.
        /// </para>
        /// </remarks>
        public static float4 FieldInfo(float3 localPos, float groundY, float spacing,
            float bladeHeight, float bladeWidth, float bladeThickness, float clumpTurn,
            int bladeKind, float3 wind)
        {
            if (bladeHeight < MinBladeHeight) return new float4(1e6f, 0f, 0f, 0f);

            // World -> shape space: the ribbon is exactly one unit tall, the crescent is
            // BladeShapeHeight units tall (the reference's own proportions).
            float shapeScale = bladeKind == 0 ? bladeHeight * BladeShapeInvHeight : bladeHeight;
            float invShape = 1.0f / shapeScale;

            float2 q = new float2(localPos.x, localPos.z) * invShape;
            float height = (localPos.y - groundY) * invShape;
            float period = math.max(spacing, 1e-4f) * invShape;
            float2 windShape = new float2(wind.x, wind.y) * invShape;

            // Ribbon dimensions in shape units (height 1) or the crescent's extrusion
            // thickness (shape units of BladeShapeHeight).
            float halfWidth = math.max(bladeWidth, 1e-4f) * 0.5f * invShape;
            float halfThickness = math.max(bladeThickness, 1e-4f) * 0.5f * invShape;

            // Clump: a coarse cell whose direction every blade in it leans towards. A field of
            // independent random blades reads as noise; sharing a direction per clump is what
            // makes it read as a natural field (the clumping idea from the Ghost of Tsushima
            // talk, which uses a jittered Voronoi for it).
            float clumpSize = math.max(spacing * ClumpCells, spacing * 1.01f);
            float4 clumpRandom = Hash42(math.floor(new float2(localPos.x, localPos.z) / clumpSize));
            float clumpAngle = clumpRandom.z * Tau;
            float clumpTurnAmount = math.saturate(clumpTurn);

            // Grid cell the sample belongs to, and the sample relative to its centre.
            float2 cellSize = new float2(period, period);
            float2 id = math.floor((q + cellSize * 0.5f) / cellSize);
            float2 cellLocal = q - id * cellSize;

            // The crescent and ribbon blades share the cell grid but not the per-cell work:
            // the crescent has no lean, no ribbon width and a simpler SDF, while the ribbon
            // has all three. Keeping the two loops separate lets the compiler drop the
            // unused path entirely instead of evaluating both ternary arms for every one of
            // the nine candidate cells. The arithmetic and the returned field are unchanged.
            float best = 1e6f;
            float2 bestFacing = new float2(0f, 1f);

            if (bladeKind == 0)
            {
                // The reference crescent: full cell jitter, no lean, a fixed wind shear.
                float heightFraction = math.saturate(height * BladeShapeInvHeight);
                float bendProfile = heightFraction * heightFraction;
                float maxShear = 2.0f * math.length(windShape);

                for (int dy = -1; dy <= 1; ++dy)
                {
                    for (int dx = -1; dx <= 1; ++dx)
                    {
                        float2 cellOffset = new float2(dx, dy);
                        float2 neighbourId = id + cellOffset;
                        float2 neighbourLocal = cellLocal - cellOffset * cellSize;

                        float4 random = Hash42(neighbourId);

                        // A per-blade phase offset (from the cell hash) makes the blades flutter
                        // independently instead of every blade reaching its extremes together.
                        float flutter = 0.72f
                            + 0.28f * math.sin(random.x * Tau + wind.z + random.w * 3.1f);
                        float2 windOffset = windShape * (bendProfile * flutter);

                        float2 local = neighbourLocal - windOffset;

                        // Rotate into the blade's frame. The per-cell angle leans towards the
                        // clump direction so neighbouring blades share an orientation.
                        float angle = math.lerp(random.z * Tau, clumpAngle, clumpTurnAmount);
                        float cosAngle = math.cos(angle);
                        float sinAngle = math.sin(angle);
                        float2 rotated = new float2(
                            cosAngle * local.x - sinAngle * local.y,
                            sinAngle * local.x + cosAngle * local.y);
                        rotated = rotated + (new float2(random.x, random.y) - new float2(0.5f, 0.5f))
                            * period;

                        float2 facing = new float2(sinAngle, cosAngle);
                        float bladeScale = math.lerp(BladeScaleMin, BladeScaleMax, random.w);
                        float invBladeScale = math.rcp(bladeScale);
                        float3 bladePoint = new float3(rotated.x * invBladeScale,
                            height * invBladeScale, rotated.y * invBladeScale);

                        float distance = BladeShape3D(bladePoint, halfThickness) * bladeScale;

                        if (distance < best)
                        {
                            best = distance;
                            bestFacing = facing;
                        }
                    }
                }

                // A shear maps distances by at most 1/sqrt(1 + slope^2) on the compressed side.
                best = best * math.rsqrt(1.0f + maxShear * maxShear);
                return new float4(best * shapeScale, bestFacing.x, bestFacing.y, 0f);
            }
            else
            {
                // Ribbon: tapered strip blades with per-blade lean and width variation.
                float heightFraction = math.saturate(height);
                float bendProfile = heightFraction * heightFraction;
                float maxShear = 0f;

                for (int dy = -1; dy <= 1; ++dy)
                {
                    for (int dx = -1; dx <= 1; ++dx)
                    {
                        float2 cellOffset = new float2(dx, dy);
                        float2 neighbourId = id + cellOffset;
                        float2 neighbourLocal = cellLocal - cellOffset * cellSize;

                        float4 random = Hash42(neighbourId);

                        // Per-blade lean (a curve towards the blade's own +x) and the wind shear.
                        // The wind is a world-space displacement, so it is applied before the
                        // sample is rotated into the blade's frame; the lean is applied after,
                        // because it belongs to the blade.
                        float bend = (BladeBendMin + (BladeBendMax - BladeBendMin) * random.y)
                            * bladeHeight * invShape;

                        // A per-blade phase offset (from the cell hash) makes the blades flutter
                        // independently instead of every blade reaching its extremes together.
                        float flutter = 0.72f
                            + 0.28f * math.sin(random.x * Tau + wind.z + random.w * 3.1f);
                        float2 windOffset = windShape * (bendProfile * flutter);

                        float2 local = neighbourLocal - windOffset;

                        // Rotate into the blade's frame. The per-cell angle leans towards the
                        // clump direction so neighbouring blades share an orientation.
                        float angle = math.lerp(random.z * Tau, clumpAngle, clumpTurnAmount);
                        float cosAngle = math.cos(angle);
                        float sinAngle = math.sin(angle);
                        float2 rotated = new float2(
                            cosAngle * local.x - sinAngle * local.y,
                            sinAngle * local.x + cosAngle * local.y);
                        rotated = rotated + (new float2(random.x, random.y) - new float2(0.5f, 0.5f))
                            * (period * BladeJitter);
                        rotated.x = rotated.x + bend * bendProfile;

                        maxShear = math.max(maxShear, 2.0f * (bend + math.length(windShape)));

                        float2 facing = new float2(sinAngle, cosAngle);
                        float bladeScale = math.lerp(BladeScaleMin, BladeScaleMax, random.w);
                        float invBladeScale = math.rcp(bladeScale);
                        float3 bladePoint = new float3(rotated.x * invBladeScale,
                            height * invBladeScale, rotated.y * invBladeScale);

                        // A little per-blade width variation keeps the field from looking stamped.
                        float widthHash = math.frac(random.z * 5.7f + random.w * 3.1f);
                        float widthHere = halfWidth * (BladeWidthMin + (BladeWidthMax - BladeWidthMin) * widthHash);
                        float distance = BladeRibbon3D(bladePoint, widthHere, halfThickness) * bladeScale;

                        if (distance < best)
                        {
                            best = distance;
                            bestFacing = facing;
                        }
                    }
                }

                best = best * math.rsqrt(1.0f + maxShear * maxShear);
                return new float4(best * shapeScale, bestFacing.x, bestFacing.y, 0f);
            }
        }

        /// <summary>
        /// Distance to the nearest grass blade around a point, in world units.
        /// </summary>
        /// <param name="localPos">Sample position in terrain-local space</param>
        /// <param name="groundY">Terrain surface height below the sample (terrain-local Y)</param>
        /// <param name="spacing">World distance between blade cells</param>
        /// <param name="bladeHeight">Blade height in world units (already includes the
        /// density and distance fades)</param>
        /// <param name="bladeWidth">Blade silhouette width in world units</param>
        /// <param name="bladeThickness">Blade thickness in world units</param>
        /// <param name="clumpTurn">How strongly a blade leans towards its clump's direction</param>
        /// <param name="bladeKind">0 = reference crescent, 1 = thin tapered ribbon</param>
        /// <param name="wind">(x, z) tip offset in world units; z is the flutter phase</param>
        public static float FieldDistance(float3 localPos, float groundY, float spacing,
            float bladeHeight, float bladeWidth, float bladeThickness, float clumpTurn,
            int bladeKind, float3 wind)
        {
            return FieldInfo(localPos, groundY, spacing, bladeHeight, bladeWidth,
                bladeThickness, clumpTurn, bladeKind, wind).x;
        }
        /// <summary>
        /// Distance from a point to the terrain surface, including the grass blades that
        /// grow on it. Above the grass band only the cheap distance to the band is
        /// returned, so open terrain and sky never pay for the blade field.
        /// </summary>
        /// <param name="localPos">Sample position in terrain-local space</param>
        /// <param name="terrainSample">Height-field sample at the position's XZ
        /// (height, dHeight/dx, dHeight/dz, ridge)</param>
        /// <param name="spacing">World distance between blade cells</param>
        /// <param name="bladeHeight">Blade height including the density and distance fades</param>
        /// <param name="bladeWidth">Blade silhouette width in world units</param>
        /// <param name="bladeThickness">Blade thickness in world units</param>
        /// <param name="clumpTurn">How strongly a blade leans towards its clump's direction</param>
        /// <param name="bladeKind">0 = reference crescent, 1 = thin tapered ribbon</param>
        /// <param name="wind">(x, z) horizontal offset of the blade tips in world units; z is
        /// the flutter phase</param>
        public static float TerrainDistanceWithGrass(float3 localPos, float4 terrainSample,
            float spacing, float bladeHeight, float bladeWidth, float bladeThickness,
            float clumpTurn, int bladeKind, float3 wind)
        {
            float terrainDistance = TerrainRendering.HeightfieldDistance(localPos.y, terrainSample);
            if (bladeHeight < MinBladeHeight) return terrainDistance;

            float heightAbove = localPos.y - terrainSample.x;

            // Below the surface the blades cannot be closer than the terrain itself, so
            // there is nothing to add (and the raymarcher is about to bisect anyway).
            if (heightAbove < -bladeHeight) return terrainDistance;

            float bandTop = bladeHeight * BandTopScale;
            if (heightAbove > bandTop + bladeHeight * BandMarginScale)
                return math.min(terrainDistance, heightAbove - bandTop);

            float fieldDistance = FieldDistance(localPos, terrainSample.x, spacing,
                bladeHeight, bladeWidth, bladeThickness, clumpTurn, bladeKind, wind);
            return math.min(terrainDistance, fieldDistance);
        }

        // ---------------------------------------------------------------------
        // Placement
        // ---------------------------------------------------------------------

        /// <summary>
        /// Blade height multiplier at a terrain position, from the same low frequency gradient
        /// noise that breaks the grass colors into patches.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A field where every blade reaches the same height reads as a lawn; stretching the
        /// height along the noise makes the field grow in taller and shorter stretches that
        /// follow the terrain. The variation is smooth over <paramref name="scale"/> world
        /// units, so it is effectively constant within one blade cell, which is what lets the
        /// guard band use the value at the sample point and still cover every blade the field
        /// can evaluate there.
        /// </para>
        /// <para>
        /// The returned multiplier is in [1 - variation, 1 + variation] (clamped to at least
        /// <see cref="MinHeightFactor"/> so a very strong variation cannot mirror a blade), and
        /// the material's blade height stays the nominal height.
        /// </para>
        /// </remarks>
        /// <param name="localXZ">Sample position in terrain-local space</param>
        /// <param name="scale">World units covered by one height variation blob</param>
        /// <param name="variation">How much the height may vary, as a fraction of the nominal
        /// height (0 = every blade the same height)</param>
        public static float HeightFactor(float2 localXZ, float scale, float variation)
        {
            return HeightFactorCurved(localXZ, scale, variation,
                new float4(0f, 0f, 0f, 0f), new float4(0f, 0f, 0f, 0f),
                new float4(0f, 0f, 0f, 0f), new float4(0f, 0f, 0f, 0f), 0);
        }

        /// <summary>
        /// <see cref="HeightFactor"/> with an authored height curve applied to the normalized
        /// patch value.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The noise is normalized to 0..1, remapped by the curve and mapped back to
        /// <c>[1 - variation, 1 + variation]</c>, so the curve reshapes the distribution of
        /// heights (more tall patches, more short ones, a plateau, ...) without changing the
        /// range the guard band has to cover.
        /// </para>
        /// <para>
        /// The curve flag is a parameter instead of a second function so the raymarcher
        /// inlines this helper once per call site: two copies of the noise graph would make the
        /// shader's compile time (and code size) jump for a feature that is usually off.
        /// </para>
        /// </remarks>
        /// <param name="localXZ">Sample position in terrain-local space</param>
        /// <param name="scale">World units covered by one height variation blob</param>
        /// <param name="variation">How much the height may vary</param>
        /// <param name="c0">Curve table samples 0-3</param>
        /// <param name="c1">Curve table samples 4-7</param>
        /// <param name="c2">Curve table samples 8-11</param>
        /// <param name="c3">Curve table samples 12-15</param>
        /// <param name="curveEnabled">1 to remap the normalized patch value through the curve</param>
        public static float HeightFactorCurved(float2 localXZ, float scale, float variation,
            float4 c0, float4 c1, float4 c2, float4 c3, int curveEnabled)
        {
            float amount = math.clamp(variation, 0.0f, HeightVariationMax);
            if (amount <= 1e-4f) return 1.0f;

            float noise = math.clamp(TerrainRendering.Noised(localXZ / math.max(scale, 0.5f)).x, -1.0f, 1.0f);
            float normalized = math.saturate(0.5f + 0.5f * noise);
            if (curveEnabled == 1)
                normalized = TerrainRendering.CurveLutValue(c0, c1, c2, c3, normalized);
            return math.max(1.0f + amount * (normalized * 2.0f - 1.0f), MinHeightFactor);
        }

        /// <summary>
        /// Fraction of the blades that grow at a surface point. Grass follows the ground
        /// layer and thins out on cliffs and under snow, exactly like the material's layer
        /// weights place the other layers.
        /// </summary>
        /// <param name="layerWeights">(ground, cliff, snow) weights from
        /// <see cref="TerrainRendering.TerrainLayerWeights"/></param>
        /// <param name="normalY">Surface normal.y (1 = flat, 0 = vertical)</param>
        /// <param name="onCliff">Fraction of grass that survives on steep faces</param>
        /// <param name="onSnow">Fraction of grass that survives under snow</param>
        /// <param name="slopeStart">normal.y where grass starts thinning out</param>
        /// <param name="slopeEnd">normal.y where grass has thinned to nothing</param>
        public static float Density(float3 layerWeights, float normalY, float onCliff, float onSnow,
            float slopeStart, float slopeEnd)
        {
            // The slope fade thins the ground grass out before the bare cliffs take over, so a
            // hillside turns into rock across several metres instead of ending on a hard line:
            // this is the grass equivalent of the cliff layer's own start/end range. The cliff
            // and snow allowances are floors on top of that, so a material that wants some grass
            // on the rock gets it regardless of the slope.
            float slopeFade = math.smoothstep(math.min(slopeEnd, slopeStart),
                math.max(slopeEnd, slopeStart) + 1e-3f, math.saturate(normalY));

            float density = layerWeights.x * slopeFade
                + layerWeights.y * math.saturate(onCliff)
                + layerWeights.z * math.saturate(onSnow);

            return math.saturate(density);
        }

        /// <summary>
        /// Fade that removes the blades at the configured distance from the camera. The
        /// fade starts at 75% of the radius, so the field is fully gone at the radius
        /// instead of ending in a hard circle.
        /// </summary>
        /// <param name="distance">Distance from the camera to the sample</param>
        /// <param name="radius">Grass radius in world units; 0 or less disables the cutoff</param>
        public static float RadiusFade(float distance, float radius)
        {
            if (radius <= 0f) return 1.0f;
            float start = radius * 0.75f;
            return 1.0f - math.smoothstep(start, radius, distance);
        }

        /// <summary>
        /// Wind shear that a full-size blade receives at a position.
        /// </summary>
        /// <param name="localXZ">Sample position in terrain-local space (XZ)</param>
        /// <param name="time">Scene time</param>
        /// <param name="direction">Wind direction (normalized by the caller)</param>
        /// <param name="strength">Tip offset as a fraction of the blade height</param>
        /// <param name="speed">Gust animation speed</param>
        /// <param name="wavelength">World units between gust crests</param>
        /// <param name="bladeHeight">Blade height in world units</param>
        /// <returns>(offset x, offset z, flutter phase). The flutter phase drives the
        /// per-blade bob so the blades in a gust do not move in lockstep.</returns>
        public static float3 WindOffset(float2 localXZ, float time, float2 direction,
            float strength, float speed, float wavelength, float bladeHeight)
        {
            float amplitude = bladeHeight * math.max(strength, 0f);
            if (amplitude <= 1e-6f) return new float3(0f, 0f, 0f);

            float phase = time * speed
                + math.dot(localXZ, direction) * (Tau / math.max(wavelength, 0.5f));

            // A slow gust plus a small faster ripple: a steady sinusoid alone reads as a
            // mechanical sway because every blade reaches its extremes together.
            float gust = 0.55f + 0.45f * math.sin(phase);
            float ripple = 0.15f * math.sin(phase * 2.7f + 1.9f);
            float2 offset = direction * (amplitude * (gust + ripple));

            // The flutter phase advances faster than the gust so a field never looks frozen
            // between gust crests.
            return new float3(offset.x, offset.y, phase * 2.3f);
        }

        // ---------------------------------------------------------------------
        // Shading
        // ---------------------------------------------------------------------

        /// <summary>
        /// Self-occlusion of a point on a blade: darker at the base where the blade is
        /// surrounded by its neighbours, brighter at the tip that stands free.
        /// </summary>
        /// <remarks>
        /// This is the reference's <c>0.3 + 0.7 * sqrt(heightAboveTerrain)</c> shape with the
        /// base level exposed as a material setting. The reference can afford a dark base
        /// because almost all of its grass light is a hand-tuned direct term; the engine also
        /// multiplies *ambient* light by this value, so in a scene with little sky light a low
        /// base turns the lower half of every blade black. The default keeps a third of the
        /// tip's light at the base.
        /// </remarks>
        /// <param name="heightAboveTerrain">Height of the sample above the terrain surface</param>
        /// <param name="bladeHeight">Blade height in world units</param>
        /// <param name="baseOcclusion">Occlusion at the blade base (1 = no darkening)</param>
        public static float BladeOcclusion(float heightAboveTerrain, float bladeHeight, float baseOcclusion)
        {
            float tip = math.saturate(heightAboveTerrain / math.max(bladeHeight, MinBladeHeight));
            float baseLevel = math.clamp(baseOcclusion, 0.05f, 1.0f);
            return baseLevel + (1.0f - baseLevel) * math.sqrt(tip);
        }
    }
}
