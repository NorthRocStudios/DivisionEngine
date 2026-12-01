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
        public const float BladeScaleMin = 0.70f;

        /// <summary>Largest per-cell blade size multiplier.</summary>
        public const float BladeScaleMax = 1.30f;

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
        /// Distance to the nearest grass blade around a point, in world units.
        /// </summary>
        /// <param name="localPos">Sample position in terrain-local space</param>
        /// <param name="groundY">Terrain surface height below the sample (terrain-local Y)</param>
        /// <param name="spacing">World distance between blade cells</param>
        /// <param name="bladeHeight">Blade height in world units (already includes the
        /// density and distance fades)</param>
        /// <param name="bladeWidth">Blade thickness in world units</param>
        /// <param name="wind">Horizontal offset of the blade tips in world units, i.e. the
        /// shear that wind applies to a full-size blade</param>
        /// <remarks>
        /// <para>
        /// The per-cell random size is bounded to [<see cref="BladeScaleMin"/>,
        /// <see cref="BladeScaleMax"/>] instead of the reference's <c>1/sqrt(rand.w)</c>:
        /// an unbounded scale lets a single blade grow many cells wide, which the 3x3
        /// neighbour window cannot see, and the raymarcher then steps through it.
        /// </para>
        /// <para>
        /// The wind shear is applied to the sample point (equivalent to displacing the
        /// blade), which is not distance preserving; the result is scaled by the shear's
        /// worst-case compression so the field stays a lower bound.
        /// </para>
        /// </remarks>
        public static float FieldDistance(float3 localPos, float groundY, float spacing,
            float bladeHeight, float bladeWidth, float2 wind)
        {
            if (bladeHeight < MinBladeHeight) return 1e6f;

            // World -> shape space. A world blade is the shape scaled by this factor.
            float shapeScale = bladeHeight * BladeShapeInvHeight;
            float invShape = 1.0f / shapeScale;

            float2 q = new float2(localPos.x, localPos.z) * invShape;
            float height = (localPos.y - groundY) * invShape;
            float period = math.max(spacing, 1e-4f) * invShape;
            float thickness = math.max(bladeWidth, 1e-5f) * 0.5f * invShape;
            float2 windShape = wind * invShape;

            // Grid cell the sample belongs to, and the sample relative to its centre.
            float2 cellSize = new float2(period, period);
            float2 id = math.floor((q + cellSize * 0.5f) / cellSize);
            float2 cellLocal = q - id * cellSize;

            float best = 1e6f;
            for (int dy = -1; dy <= 1; ++dy)
            {
                for (int dx = -1; dx <= 1; ++dx)
                {
                    float2 cellOffset = new float2((float)dx, (float)dy);
                    float2 neighbourId = id + cellOffset;
                    float2 neighbourLocal = cellLocal - cellOffset * cellSize;

                    float4 random = Hash42(neighbourId);

                    // Rotate the sample into the blade's frame, then apply the cell jitter.
                    float angle = random.z * Tau;
                    float cosAngle = math.cos(angle);
                    float sinAngle = math.sin(angle);
                    float2 rotated = new float2(
                        cosAngle * neighbourLocal.x - sinAngle * neighbourLocal.y,
                        sinAngle * neighbourLocal.x + cosAngle * neighbourLocal.y);
                    rotated = rotated + (new float2(random.x, random.y) - new float2(0.5f, 0.5f)) * period;

                    // Wind bends the blade: the displacement grows with the square of the
                    // height fraction, so the base stays planted. The vertical coordinate is
                    // the point's height above the ground, not its horizontal Z.
                    float heightFraction = math.saturate(height * BladeShapeInvHeight);
                    rotated = rotated + windShape * (heightFraction * heightFraction);

                    float bladeScale = math.lerp(BladeScaleMin, BladeScaleMax, random.w);
                    float invBladeScale = math.rcp(bladeScale);

                    // The blade shape lives in the (X, vertical) plane and is extruded along
                    // the horizontal Z axis, exactly like the reference's sdGrassBlade: X and
                    // Z are its horizontal axes, Y is height above the ground.
                    float3 bladePoint = new float3(rotated.x * invBladeScale, height * invBladeScale,
                        rotated.y * invBladeScale);

                    float distance = BladeShape3D(bladePoint, thickness) * bladeScale;
                    best = math.min(best, distance);
                }
            }

            // A shear maps distances by at most 1/sqrt(1 + slope^2) on the compressed side.
            float shear = 2.0f * math.length(windShape) * BladeShapeInvHeight;
            best = best * math.rsqrt(1.0f + shear * shear);

            return best * shapeScale;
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
        /// <param name="bladeWidth">Blade thickness in world units</param>
        /// <param name="wind">Horizontal offset of the blade tips in world units</param>
        public static float TerrainDistanceWithGrass(float3 localPos, float4 terrainSample,
            float spacing, float bladeHeight, float bladeWidth, float2 wind)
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
                bladeHeight, bladeWidth, wind);
            return math.min(terrainDistance, fieldDistance);
        }

        // ---------------------------------------------------------------------
        // Placement
        // ---------------------------------------------------------------------

        /// <summary>
        /// Fraction of the blades that grow at a surface point. Grass follows the ground
        /// layer and thins out on cliffs and under snow, exactly like the material's layer
        /// weights place the other layers.
        /// </summary>
        /// <param name="layerWeights">(ground, cliff, snow) weights from
        /// <see cref="TerrainRendering.TerrainLayerWeights"/></param>
        /// <param name="onCliff">Fraction of grass that survives on steep faces</param>
        /// <param name="onSnow">Fraction of grass that survives under snow</param>
        public static float Density(float3 layerWeights, float onCliff, float onSnow)
        {
            return math.saturate(layerWeights.x + layerWeights.y * math.saturate(onCliff)
                + layerWeights.z * math.saturate(onSnow));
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
        /// Horizontal wind offset of a full-size blade tip at a position, in world units.
        /// </summary>
        /// <param name="localXZ">Sample position in terrain-local space (XZ)</param>
        /// <param name="time">Scene time</param>
        /// <param name="direction">Wind direction (normalized by the caller)</param>
        /// <param name="strength">Tip offset as a fraction of the blade height</param>
        /// <param name="speed">Gust animation speed</param>
        /// <param name="wavelength">World units between gust crests</param>
        /// <param name="bladeHeight">Blade height in world units</param>
        public static float2 WindOffset(float2 localXZ, float time, float2 direction,
            float strength, float speed, float wavelength, float bladeHeight)
        {
            float amplitude = bladeHeight * math.max(strength, 0f);
            if (amplitude <= 1e-6f) return new float2(0f, 0f);

            float phase = time * speed
                + math.dot(localXZ, direction) * (Tau / math.max(wavelength, 0.5f));

            // A slow gust plus a small faster ripple: a steady sinusoid alone reads as a
            // mechanical sway because every blade reaches its extremes together.
            float gust = 0.55f + 0.45f * math.sin(phase);
            float ripple = 0.15f * math.sin(phase * 2.7f + 1.9f);
            return direction * (amplitude * (gust + ripple));
        }

        // ---------------------------------------------------------------------
        // Shading
        // ---------------------------------------------------------------------

        /// <summary>
        /// Self-occlusion of a point on a blade: dark at the base where the blade is
        /// surrounded by its neighbours, bright at the tip that stands free. This is the
        /// reference's <c>0.3 + 0.7 * sqrt(heightAboveTerrain)</c> term, darkened further at
        /// the base because the engine's ambient light is much stronger than the reference's
        /// (the reference adds the sky at 10%).
        /// </summary>
        /// <param name="heightAboveTerrain">Height of the sample above the terrain surface</param>
        /// <param name="bladeHeight">Blade height in world units</param>
        public static float BladeOcclusion(float heightAboveTerrain, float bladeHeight)
        {
            float tip = math.saturate(heightAboveTerrain / math.max(bladeHeight, MinBladeHeight));
            return 0.18f + 0.82f * math.sqrt(tip);
        }
    }
}
