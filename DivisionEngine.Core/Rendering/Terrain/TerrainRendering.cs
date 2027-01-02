//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine.
//
// MPL-2.0 NOTICE: the Phacelle Noise and erosion filter portions of this file
// are derived from Rune Skovbo Johansen's "Advanced Terrain Erosion Filter"
// (https://www.shadertoy.com/view/wXcfWn), copyright (c) 2025 Rune Skovbo
// Johansen, and remain licensed under the Mozilla Public License, v. 2.0
// (https://mozilla.org/MPL/2.0/). All other code in this file is MIT.
// See THIRD_PARTY_NOTICES.md for details.
//
// The remainder of Division Engine is licensed under the MIT License. See the
// LICENSE file in the project root for full license terms.
//
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Terrain
{
    /// <summary>
    /// Terrain height-field math shared by the CPU and the GPU.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The base terrain is the height function from Rune Skovbo Johansen's
    /// "Advanced Terrain Erosion Filter" Shadertoy (https://www.shadertoy.com/view/wXcfWn).
    /// The erosion filter is a port of that shader:
    /// </para>
    /// <para>
    /// Phacelle Noise and the erosion filter are copyright (c) 2025 Rune Skovbo
    /// Johansen and are used under the Mozilla Public License 2.0; those
    /// portions remain MPL-2.0 while all other code in this file is MIT. The
    /// original technique derives from Clay John (https://www.shadertoy.com/view/MtGcWh)
    /// and Fewes (https://www.shadertoy.com/view/7ljcRW).
    /// </para>
    /// <para>
    /// Everything here is written in the subset of C# that DivisionCompute can
    /// translate to HLSL, so the same code generates the heightmap on the GPU when
    /// a terrain is baked and on the CPU when LOD chunks stream in on worker
    /// threads.
    /// </para>
    /// </remarks>
    public static class TerrainRendering
    {
        /// <summary>Two pi.</summary>
        public const float TAU = 6.28318530717959f;

        /// <summary>Reference amplitude of the demo height function. The demo's
        /// heights live in [0,1] with a base amplitude of <c>heightAmp</c>; this
        /// constant converts that unit height into world units.</summary>
        public const float BASE_UNIT_AMPLITUDE = 0.5f;

        // ---------------------------------------------------------------------
        // Hashing and noise
        // ---------------------------------------------------------------------

        // Hash required by Phacelle noise (and gradient noise).
        //
        // Note for the FBM controls: this is a float32 function whose fractional part is taken
        // from x*x*y*(x+y), so it loses precision as the cell coordinate grows. The height
        // function stays well inside its useful range at the default octave settings, and the
        // seed offsets are kept small for the same reason. Raising both the octave count and the
        // persistence evaluates the finest octaves at large cell coordinates, where the GPU and
        // CPU bakers round differently: the landscape is the same, but the finest detail can
        // differ slightly between the GPU-baked fixed terrain and the CPU-baked streamed chunks.
        public static float2 Hash(float2 x)
        {
            float2 k = new float2(0.3183099f, 0.3678794f);
            x = x * k + new float2(k.y, k.x);
            return -1.0f + 2.0f * math.frac(16.0f * k * math.frac(x.x * x.y * (x.x + x.y)));
        }

        // Returns gradient noise (x) and its derivatives (yz), quintic interpolation.
        public static float3 Noised(float2 p)
        {
            float2 i = math.floor(p);
            float2 f = math.frac(p);

            float2 u = f * f * f * (f * (f * 6.0f - 15.0f) + 10.0f);
            float2 du = 30.0f * f * f * (f * (f - 2.0f) + 1.0f);

            float2 ga = Hash(i);
            float2 gb = Hash(i + new float2(1.0f, 0.0f));
            float2 gc = Hash(i + new float2(0.0f, 1.0f));
            float2 gd = Hash(i + new float2(1.0f, 1.0f));

            float va = math.dot(ga, f);
            float vb = math.dot(gb, f - new float2(1.0f, 0.0f));
            float vc = math.dot(gc, f - new float2(0.0f, 1.0f));
            float vd = math.dot(gd, f - new float2(1.0f, 1.0f));

            float value = va + u.x * (vb - va) + u.y * (vc - va) + u.x * u.y * (va - vb - vc + vd);
            float2 derivative = ga + u.x * (gb - ga) + u.y * (gc - ga) + u.x * u.y * (ga - gb - gc + gd)
                + du * (new float2(u.y, u.x) * (va - vb - vc + vd) + new float2(vb, vc) - va);

            return new float3(value, derivative.x, derivative.y);
        }

        // Fractal noise returning (height, dHeight/dx, dHeight/dy). The derivatives
        // are scaled by each octave's frequency so they remain correct in p-space.
        public static float3 FractalNoise(float2 p, float freq, int octaves, float lacunarity, float gain)
        {
            float3 n = new float3(0f);
            float nf = freq;
            float na = 1.0f;

            for (int i = 0; i < octaves; i++)
            {
                n += Noised(p * nf) * na * new float3(1.0f, nf, nf);
                na *= gain;
                nf *= lacunarity;
            }
            return n;
        }

        // ---------------------------------------------------------------------
        // Precision-safe micro-relief noise
        // ---------------------------------------------------------------------

        // The base and erosion noises evaluate their hash in a tiny domain (the erosion
        // map is multiplied by about ten) and stay inside float32's precise range. Crags
        // need cells hundreds of units from the origin, where Hash's x*x*y*(x+y) term
        // quantizes into visible blocks. These helpers therefore use the grass field's
        // hash42 (fractional multiplications, no large polynomial) so the detail stays
        // stable across the whole terrain and agrees between the CPU and GPU bakers.

        private static float2 DetailGradient(float2 cell)
        {
            // Integer lattice hash: unlike the float hashes used for the broad terrain and
            // grass, this is bit-identical on the CPU and GPU. Float hashes mix rounding
            // noise into the high bits of the cell value, so a few texels per chunk picked
            // different gradients on the two bakers and showed up as parity mismatches.
            int2 c = new int2((int)math.floor(cell.x) + 4096, (int)math.floor(cell.y) + 4096);
            uint h = (uint)c.x * 374761393u + (uint)c.y * 668265263u + 2246822519u;
            h = (h ^ (h >> 13)) * 1274126177u;
            h ^= h >> 16;
            float x = (float)(h & 0xFFFFFFu) / 16777215.0f;
            h = h * 1664525u + 1013904223u;
            h ^= h >> 15;
            float y = (float)(h & 0xFFFFFFu) / 16777215.0f;
            return new float2(x, y) * 2.0f - new float2(1.0f, 1.0f);
        }

        /// <summary>
        /// Gradient noise with its derivatives, using the precision-safe detail hash.
        /// Same shape as <see cref="Noised"/>; returns (value, d/dx, d/dy).
        /// </summary>
        private static float3 DetailNoised(float2 p)
        {
            float2 i = math.floor(p);
            float2 f = math.frac(p);

            float2 u = f * f * f * (f * (f * 6.0f - 15.0f) + 10.0f);
            float2 du = 30.0f * f * f * (f * (f - 2.0f) + 1.0f);

            float2 ga = DetailGradient(i);
            float2 gb = DetailGradient(i + new float2(1.0f, 0.0f));
            float2 gc = DetailGradient(i + new float2(0.0f, 1.0f));
            float2 gd = DetailGradient(i + new float2(1.0f, 1.0f));

            float va = math.dot(ga, f);
            float vb = math.dot(gb, f - new float2(1.0f, 0.0f));
            float vc = math.dot(gc, f - new float2(0.0f, 1.0f));
            float vd = math.dot(gd, f - new float2(1.0f, 1.0f));

            float value = va + u.x * (vb - va) + u.y * (vc - va) + u.x * u.y * (va - vb - vc + vd);
            float2 derivative = ga + u.x * (gb - ga) + u.y * (gc - ga) + u.x * u.y * (ga - gb - gc + gd)
                + du * (new float2(u.y, u.x) * (va - vb - vc + vd) + new float2(vb, vc) - va);

            return new float3(value, derivative.x, derivative.y);
        }

        /// <summary>
        /// Micro-relief displacement and its world-space slope at a world XZ position.
        /// Returns (height in world units, dHeight/dx, dHeight/dz).
        /// </summary>
        /// <remarks>
        /// The function is ridged: each octave turns the zero crossings of gradient noise
        /// into sharp crests (r = 0.35 - |noise|), so the detail reads as fractured crags
        /// and ledges instead of the rounded blobs ordinary fBm produces. Octaves whose
        /// wavelength falls below a few baked texels fade out smoothly; this is the same
        /// footprint band-limit IQ uses for fBm SDFs, and it keeps the coarse LOD chunks
        /// from aliasing the fine octaves.
        /// </remarks>
        /// <param name="worldXZ">World XZ position</param>
        /// <param name="meta">Terrain metadata</param>
        /// <param name="texelWorldSize">World size of one baked texel; 0 disables the LOD fade</param>
        public static float3 MicroRelief(float2 worldXZ, TerrainDTO meta, float texelWorldSize)
        {
            float scale = math.max(meta.microReliefScale, 0.5f);
            int octaves = meta.microReliefOctaves;
            if (octaves < 1) octaves = 1;
            if (octaves > 6) octaves = 6;

            // Shift the detail domain per seed and per octave. The offsets are in noise
            // cells, so neighbouring octaves and seeds never share the same lattice.
            float2 p = worldXZ / scale + new float2(
                meta.seedOffset.x * 2.37f + meta.erosionOffset.x * 11.3f + 5.17f,
                meta.seedOffset.y * 3.71f + meta.erosionOffset.y * 7.9f + 9.43f);

            float amplitude = meta.microReliefStrength;
            float freq = 1.0f;
            float height = 0.0f;
            float2 slope = new float2(0.0f);

            for (int i = 0; i < octaves; i++)
            {
                float wavelength = scale / freq;
                float fade = 1.0f;
                if (texelWorldSize > 1e-5f)
                    fade = math.saturate((wavelength / texelWorldSize - 2.0f) * 0.5f);
                if (fade <= 0.001f) break;

                float3 n = DetailNoised(p * freq + new float2(i * 3.17f, i * 5.31f));
                float ridge = 0.35f - math.abs(n.x);
                float ridgeSlope = -math.sign(n.x);
                float weight = amplitude * fade;

                height += weight * ridge;
                // n's derivative is with respect to p*freq, so scale by the world
                // frequency of this octave (freq / scale).
                slope += weight * ridgeSlope * new float2(n.y, n.z) * (freq / scale);

                amplitude *= 0.55f;
                freq *= 2.0f;
            }

            return new float3(height, slope.x, slope.y);
        }

        // ---------------------------------------------------------------------
        // Utility functions used by the erosion filter
        // ---------------------------------------------------------------------

        public static float PowInv(float t, float power)
        {
            // Flip, raise to the specified power, and flip back.
            return 1.0f - math.pow(1.0f - math.saturate(t), power);
        }

        public static float EaseOut(float t)
        {
            float v = 1.0f - math.saturate(t);
            return 1.0f - v * v;
        }

        public static float SmoothStart(float t, float smoothing)
        {
            if (t >= smoothing)
                return t - 0.5f * smoothing;
            return 0.5f * t * t / math.max(smoothing, 1e-6f);
        }

        public static float2 SafeNormalize(float2 n)
        {
            float l = math.length(n);
            return (math.abs(l) > 1e-10f) ? (n / l) : n;
        }

        // ---------------------------------------------------------------------
        // Phacelle noise
        // ---------------------------------------------------------------------

        /// <summary>
        /// Directional stripe noise. <paramref name="p"/> is the evaluation point,
        /// <paramref name="normDir"/> the (normalized) stripe direction,
        /// <paramref name="freq"/> the stripes per cell, <paramref name="offset"/>
        /// the phase offset in cycles and <paramref name="normalization"/> how
        /// aggressively the blended magnitude is restored to one. Returns
        /// (cosine, sine, derivative direction * freq * TAU).
        /// </summary>
        public static float4 PhacelleNoise(float2 p, float2 normDir, float freq, float offset, float normalization)
        {
            float2 sideDir = new float2(-normDir.y, normDir.x) * freq * TAU;
            offset *= TAU;

            float2 pInt = math.floor(p);
            float2 pFrac = math.frac(p);
            float2 phaseDir = new float2(0f);
            float weightSum = 0.0f;

            for (int i = -1; i <= 2; i++)
            {
                for (int j = -1; j <= 2; j++)
                {
                    float2 gridOffset = new float2(i, j);
                    float2 gridPoint = pInt + gridOffset;
                    float2 randomOffset = Hash(gridPoint) * 0.5f;

                    float2 vectorFromCellPoint = pFrac - gridOffset - randomOffset;

                    float sqrDist = math.dot(vectorFromCellPoint, vectorFromCellPoint);
                    float weight = math.max(0.0f, math.exp(-sqrDist * 2.0f) - 0.01111f);
                    weightSum += weight;

                    float waveInput = math.dot(vectorFromCellPoint, sideDir) + offset;
                    phaseDir += new float2(math.cos(waveInput), math.sin(waveInput)) * weight;
                }
            }

            float2 interpolated = phaseDir / math.max(weightSum, 1e-10f);
            float magnitude = math.sqrt(math.dot(interpolated, interpolated));
            magnitude = math.max(1.0f - normalization, magnitude);
            return new float4(interpolated / magnitude, sideDir);
        }

        // ---------------------------------------------------------------------
        // Erosion filter
        // ---------------------------------------------------------------------

        /// <summary>
        /// Applies stacked faded gullies to a height-and-slope triple. Returns
        /// (height delta, slope delta x, slope delta y, total magnitude) and writes
        /// the ridge map (-1 at creases, 1 at ridges) plus a debug value.
        /// </summary>
        public static float4 ErosionFilter(
            float2 p, float3 heightAndSlope, float fadeTarget,
            float strength, float gullyWeight, float detail,
            float4 rounding, float4 onset, float2 assumedSlope,
            float scale, int octaves, float lacunarity,
            float gain, float cellScale, float normalization,
            out float ridgeMap, out float debug)
        {
            strength *= scale;
            fadeTarget = math.clamp(fadeTarget, -1.0f, 1.0f);

            float3 inputHeightAndSlope = heightAndSlope;
            float freq = 1.0f / math.max(scale * cellScale, 1e-6f);
            float slopeLength = math.max(math.length(new float2(heightAndSlope.y, heightAndSlope.z)), 1e-10f);
            float magnitude = 0.0f;
            float roundingMult = 1.0f;

            float roundingForInput = math.lerp(rounding.y, rounding.x, math.saturate(fadeTarget + 0.5f)) * rounding.z;
            float combiMask = EaseOut(SmoothStart(slopeLength * onset.x, roundingForInput * onset.x));

            float ridgeMapCombiMask = EaseOut(slopeLength * onset.z);
            float ridgeMapFadeTarget = fadeTarget;

            float2 gullySlope = math.lerp(new float2(heightAndSlope.y, heightAndSlope.z),
                new float2(heightAndSlope.y, heightAndSlope.z) / slopeLength * assumedSlope.x,
                assumedSlope.y);

            for (int i = 0; i < octaves; i++)
            {
                float4 phacelle = PhacelleNoise(p * freq, SafeNormalize(gullySlope), cellScale, 0.25f, normalization);

                // p was scaled by freq and slope directions point down, so the
                // derivative carries a -freq factor.
                float2 phacelleDeriv = new float2(phacelle.z, phacelle.w) * -freq;
                float sloping = math.abs(phacelle.y);

                gullySlope += math.sign(phacelle.y) * phacelleDeriv * strength * gullyWeight;

                float2 gulliesDerivative = phacelle.y * phacelleDeriv;
                float3 gullies = new float3(phacelle.x, gulliesDerivative.x, gulliesDerivative.y);

                float3 fadedGullies = math.lerp(new float3(fadeTarget, 0.0f, 0.0f), gullies * gullyWeight, combiMask);

                heightAndSlope += fadedGullies * strength;
                magnitude += strength;

                fadeTarget = fadedGullies.x;

                float roundingForOctave = math.lerp(rounding.y, rounding.x, math.saturate(phacelle.x + 0.5f)) * roundingMult;
                float newMask = EaseOut(SmoothStart(sloping * onset.y, roundingForOctave * onset.y));
                combiMask = PowInv(combiMask, detail) * newMask;

                ridgeMapFadeTarget = math.lerp(ridgeMapFadeTarget, gullies.x, ridgeMapCombiMask);
                float newRidgeMapMask = EaseOut(sloping * onset.w);
                ridgeMapCombiMask *= newRidgeMapMask;

                strength *= gain;
                freq *= lacunarity;
                roundingMult *= rounding.w;
            }

            ridgeMap = ridgeMapFadeTarget * (1.0f - ridgeMapCombiMask);
            debug = fadeTarget;

            float3 delta = heightAndSlope - inputHeightAndSlope;
            return new float4(delta, magnitude);
        }

        // ---------------------------------------------------------------------
        // Height function
        // ---------------------------------------------------------------------

        /// <summary>
        /// Constant vertical offset that the reference erosion filter applies to the
        /// whole terrain (its "height offset" term). The engine adds the inverse so
        /// the terrain sits around its transform position instead of sinking below
        /// it; the surface shape is unchanged.
        /// </summary>
        public static float ErosionCenterOffset(TerrainDTO meta)
        {
            if (meta.hasErosion == 0) return 0.0f;

            float strength = meta.erosionStrength * meta.erosionScale;
            float total = 0.0f;
            for (int i = 0; i < meta.erosionOctaves; i++)
            {
                total += strength;
                strength *= meta.erosionGain;
            }

            float unitToWorld = meta.heightScale / (meta.heightAmp * BASE_UNIT_AMPLITUDE);
            return -meta.terrainHeightOffset.x * total * unitToWorld;
        }

        /// <summary>
        /// Applies a terrain's height curve to a normalized unit height and its slope.
        /// </summary>
        /// <remarks>
        /// The curve remaps the normalized 0..1 height, so its own slope (the segment's finite
        /// difference) has to scale the height field's gradient as well - otherwise the
        /// shading normals would keep describing the un-remapped surface.
        /// </remarks>
        /// <param name="meta">Terrain metadata (carries the baked curve table)</param>
        /// <param name="unitHeight">Height in unit space (0..1 is the normal range)</param>
        /// <param name="unitSlope">d(unitHeight)/dp</param>
        /// <returns>(remapped height, remapped slope x, remapped slope y)</returns>
        public static float3 ApplyHeightCurve(TerrainDTO meta, float unitHeight, float2 unitSlope)
        {
            if (meta.terrainCurveEnabled == 0)
                return new float3(unitHeight, unitSlope.x, unitSlope.y);

            float2 remapped = CurveLut(meta.terrainCurve0, meta.terrainCurve1,
                meta.terrainCurve2, meta.terrainCurve3, math.saturate(unitHeight));
            return new float3(remapped.x, unitSlope.x * remapped.y, unitSlope.y * remapped.y);
        }

        /// <summary>
        /// Base (un-eroded) terrain height and slope at a world XZ position. The
        /// returned height is relative to the terrain origin; y and z hold the
        /// world-space slope d(height)/dx and d(height)/dz.
        /// </summary>
        public static float3 BaseHeight(float2 worldXZ, TerrainDTO meta)
        {
            // The seed shifts the noise domain rather than changing the noise function, so
            // every seed samples another part of the same infinite field.
            float2 p = worldXZ * meta.frequency + meta.seedOffset;
            float3 n = FractalNoise(p, meta.heightFrequency, meta.heightOctaves,
                meta.heightLacunarity, meta.heightGain) * meta.heightAmp;

            float unitToWorld = meta.heightScale / (meta.heightAmp * BASE_UNIT_AMPLITUDE);
            if (meta.terrainCurveEnabled == 0)
            {
                float plainHeight = n.x * BASE_UNIT_AMPLITUDE * unitToWorld + meta.heightOffset
                    + ErosionCenterOffset(meta);
                float2 plainSlope = new float2(n.y, n.z) * BASE_UNIT_AMPLITUDE * unitToWorld * meta.frequency;
                return new float3(plainHeight, plainSlope.x, plainSlope.y);
            }

            float3 curved = ApplyHeightCurve(meta,
                n.x * BASE_UNIT_AMPLITUDE + 0.5f,
                new float2(n.y, n.z) * BASE_UNIT_AMPLITUDE);
            float height = (curved.x - 0.5f) * unitToWorld + meta.heightOffset
                + ErosionCenterOffset(meta);
            float2 slope = new float2(curved.y, curved.z) * unitToWorld * meta.frequency;
            return new float3(height, slope.x, slope.y);
        }

        /// <summary>
        /// Full terrain sample at a world XZ position: (height, dHeight/dx,
        /// dHeight/dz, ridge01). The height and slopes are relative to the terrain
        /// origin. The ridge map is a normalized 0..1 value (1 on ridges, 0 in
        /// creases), and <paramref name="erosionAmount"/> is a 0..1 measure of how
        /// much the erosion raised (above 0.5) or lowered (below 0.5) the surface.
        /// </summary>
        public static float4 Heightmap(float2 worldXZ, TerrainDTO meta, out float ridgeMap, out float erosionAmount)
        {
            return HeightmapLod(worldXZ, meta, 0f, out ridgeMap, out erosionAmount);
        }

        /// <summary>
        /// Full terrain sample at a world XZ position, band-limited for one baked texel.
        /// Same as <see cref="Heightmap"/> but drops micro-relief octaves that would be
        /// finer than <paramref name="texelWorldSize"/>; the GPU and CPU chunk bakers pass
        /// the texel footprint so distant LOD chunks do not alias high-frequency crags.
        /// </summary>
        /// <param name="worldXZ">World XZ position</param>
        /// <param name="meta">Terrain metadata</param>
        /// <param name="texelWorldSize">World size of one baked texel; 0 keeps every octave</param>
        /// <param name="ridgeMap">Normalized 0..1 ridge map (1 on ridges, 0 in creases)</param>
        /// <param name="erosionAmount">0..1 measure of how much the erosion raised or lowered the surface</param>
        public static float4 HeightmapLod(float2 worldXZ, TerrainDTO meta, float texelWorldSize,
            out float ridgeMap, out float erosionAmount)
        {
            float2 domain = worldXZ * meta.frequency;
            float2 p = domain + meta.seedOffset;
            float3 n = FractalNoise(p, meta.heightFrequency, meta.heightOctaves,
                meta.heightLacunarity, meta.heightGain) * meta.heightAmp;

            float unitToWorld = meta.heightScale / (meta.heightAmp * BASE_UNIT_AMPLITUDE);

            float fadeTarget = math.clamp(n.x / math.max(meta.heightAmp * 0.6f, 1e-6f), -1.0f, 1.0f);
            float3 n01 = new float3(n.x * BASE_UNIT_AMPLITUDE + 0.5f,
                n.y * BASE_UNIT_AMPLITUDE, n.z * BASE_UNIT_AMPLITUDE);

            float ridge = 1.0f;
            float unitHeight = n01.x;
            float2 unitSlope = new float2(n01.y, n01.z);

            if (meta.hasErosion == 1)
            {
                float debug;
                // The erosion filter has its own seed phase: the gullies are drawn from a
                // Phacelle noise field, and offsetting it independently of the height map keeps
                // two seeds from producing the same drainage pattern over similar terrain.
                float4 h = ErosionFilter(domain + meta.erosionOffset, n01, fadeTarget,
                    meta.erosionStrength, meta.erosionGullyWeight, meta.erosionDetail,
                    meta.erosionRounding, meta.erosionOnset, meta.erosionAssumedSlope,
                    meta.erosionScale, meta.erosionOctaves, meta.erosionLacunarity,
                    meta.erosionGain, meta.erosionCellScale, meta.erosionNormalization,
                    out ridge, out debug);

                float offset = math.lerp(meta.terrainHeightOffset.x, -fadeTarget,
                    meta.terrainHeightOffset.y) * h.w;

                unitHeight = n01.x + h.x + offset;
                unitSlope += new float2(h.y, h.z);

                erosionAmount = h.w > 1e-6f ? math.saturate(h.x / h.w * 0.5f + 0.5f) : 0.5f;
            }
            else
            {
                erosionAmount = 0.5f;
            }

            // Micro relief is applied before the height curve, so the curve shapes the
            // crags with the rest of the surface and the slope math stays consistent. The
            // mask gives steep rock faces the full displacement and leaves flatter ground
            // with a smaller amount of undulation.
            if (meta.microReliefEnabled == 1 && meta.microReliefStrength > 1e-5f)
            {
                float2 worldSlope = unitSlope * unitToWorld * meta.frequency;
                float steepness = math.length(worldSlope);
                float cragMask = 0.25f + 0.75f * math.smoothstep(0.18f, 0.70f, steepness);
                float3 micro = MicroRelief(worldXZ, meta, texelWorldSize);
                unitHeight += micro.x * cragMask / unitToWorld;
                unitSlope += new float2(micro.y, micro.z)
                    * (cragMask / math.max(unitToWorld * meta.frequency, 1e-6f));
            }

            // The terrain's height curve remaps the normalized height at the very end, so it
            // also shapes erosion (the filter works on the noise before the remap).
            if (meta.terrainCurveEnabled == 1)
            {
                float3 curved = ApplyHeightCurve(meta, unitHeight, unitSlope);
                unitHeight = curved.x;
                unitSlope = new float2(curved.y, curved.z);
            }

            float height = (unitHeight - 0.5f) * unitToWorld + meta.heightOffset
                + ErosionCenterOffset(meta);
            float2 slope = unitSlope * unitToWorld * meta.frequency;

            ridgeMap = ridge * 0.5f + 0.5f;
            return new float4(height, slope.x, slope.y, ridgeMap);
        }

        // ---------------------------------------------------------------------
        // Height curves
        // ---------------------------------------------------------------------

        /// <summary>
        /// Number of samples in a height remap curve lookup table.
        /// </summary>
        /// <remarks>
        /// The curves are authored as <see cref="MathUtilities.Curve"/> keys, which a shader
        /// cannot evaluate. They are baked on the CPU into this many evenly spaced samples and
        /// interpolated linearly, which is enough resolution for a height remap and keeps the
        /// bake shader and the raymarcher free of curve-evaluation code.
        /// </remarks>
        public const int CurveSampleCount = 16;

        /// <summary>
        /// Samples a 16-entry curve lookup table at a normalized position.
        /// </summary>
        /// <remarks>
        /// The table is evaluated as a sum of tent weights
        /// (<c>sum(value[i] * max(0, 1 - |x - i|))</c>), which is exactly piecewise-linear
        /// interpolation but written entirely as vector arithmetic - no conditionals. That
        /// matters because these helpers are inlined into the raymarcher once per grass sample
        /// site, and a chain of nested ternaries at that size overwhelms the shader compiler.
        /// </remarks>
        /// <param name="c0">Samples 0-3</param>
        /// <param name="c1">Samples 4-7</param>
        /// <param name="c2">Samples 8-11</param>
        /// <param name="c3">Samples 12-15</param>
        /// <param name="t">Curve position in [0, 1]</param>
        public static float CurveLutValue(float4 c0, float4 c1, float4 c2, float4 c3, float t)
        {
            float x = math.saturate(t) * (CurveSampleCount - 1);
            float4 w0 = math.saturate(new float4(
                1.0f - math.abs(x - 0.0f), 1.0f - math.abs(x - 1.0f),
                1.0f - math.abs(x - 2.0f), 1.0f - math.abs(x - 3.0f)));
            float4 w1 = math.saturate(new float4(
                1.0f - math.abs(x - 4.0f), 1.0f - math.abs(x - 5.0f),
                1.0f - math.abs(x - 6.0f), 1.0f - math.abs(x - 7.0f)));
            float4 w2 = math.saturate(new float4(
                1.0f - math.abs(x - 8.0f), 1.0f - math.abs(x - 9.0f),
                1.0f - math.abs(x - 10.0f), 1.0f - math.abs(x - 11.0f)));
            float4 w3 = math.saturate(new float4(
                1.0f - math.abs(x - 12.0f), 1.0f - math.abs(x - 13.0f),
                1.0f - math.abs(x - 14.0f), 1.0f - math.abs(x - 15.0f)));
            return math.dot(c0, w0) + math.dot(c1, w1) + math.dot(c2, w2) + math.dot(c3, w3);
        }

        /// <summary>
        /// Slope of a 16-entry curve lookup table at a normalized position.
        /// </summary>
        /// <remarks>
        /// The interpolation is piecewise linear, so its slope is the current segment's finite
        /// difference. It is measured with a tiny central difference of the tent filter instead
        /// of a conditional segment lookup.
        /// </remarks>
        /// <param name="c0">Samples 0-3</param>
        /// <param name="c1">Samples 4-7</param>
        /// <param name="c2">Samples 8-11</param>
        /// <param name="c3">Samples 12-15</param>
        /// <param name="t">Curve position in [0, 1]</param>
        public static float CurveLutSlope(float4 c0, float4 c1, float4 c2, float4 c3, float t)
        {
            // Two percent of a sample on either side: far enough to stay inside float
            // precision, close enough that the difference quotient only averages two segments
            // right at a sample boundary.
            float delta = 0.02f / (CurveSampleCount - 1);
            float high = CurveLutValue(c0, c1, c2, c3, t + delta);
            float low = CurveLutValue(c0, c1, c2, c3, t - delta);
            return (high - low) / (2.0f * delta);
        }

        /// <summary>
        /// Samples a 16-entry curve lookup table: value and slope in one call.
        /// </summary>
        /// <param name="c0">Samples 0-3</param>
        /// <param name="c1">Samples 4-7</param>
        /// <param name="c2">Samples 8-11</param>
        /// <param name="c3">Samples 12-15</param>
        /// <param name="t">Curve position in [0, 1]</param>
        /// <returns>(value at t, slope at t)</returns>
        public static float2 CurveLut(float4 c0, float4 c1, float4 c2, float4 c3, float t)
        {
            return new float2(CurveLutValue(c0, c1, c2, c3, t),
                CurveLutSlope(c0, c1, c2, c3, t));
        }

        // ---------------------------------------------------------------------
        // Height-field surface helpers
        // ---------------------------------------------------------------------

        /// <summary>
        /// Signed distance to the height-field surface for a point at
        /// <paramref name="localY"/> above the terrain origin. Uses the slope to
        /// turn the vertical separation into a conservative Euclidean estimate
        /// (the distance to the local tangent plane).
        /// </summary>
        public static float HeightfieldDistance(float localY, float4 terrainSample)
        {
            float2 slope = new float2(terrainSample.y, terrainSample.z);
            float k = 1.0f / math.sqrt(1.0f + math.dot(slope, slope));
            return (localY - terrainSample.x) * math.max(k, 0.2f);
        }

        /// <summary>
        /// Terrain surface normal from a height-field sample, in terrain local space.
        /// </summary>
        public static float3 HeightfieldNormal(float4 terrainSample)
        {
            return math.normalize(new float3(-terrainSample.y, 1.0f, -terrainSample.z));
        }

        /// <summary>
        /// Blend weights for the two horizontal cliff projections.
        /// </summary>
        /// <remarks>
        /// The cliff layer samples two vertical projections and blends them: the X-facing
        /// projection (<see cref="TerrainCliffUvX"/>, U along +Z) and the Z-facing projection
        /// (<see cref="TerrainCliffUvZ"/>, U along +X). Both keep V on world height so strata
        /// stay horizontal. Weighting by |normal.x| and |normal.z| gives a wall facing X only
        /// the first projection, a wall facing Z only the second, and a 45 degree face both at
        /// one half; unlike the old averaged U, neither projection's U collapses along the
        /// slope.
        /// </remarks>
        /// <param name="localNormal">Terrain-local surface normal</param>
        /// <returns>(wX, wZ), finite, non-negative and summing to one; a flat or zero normal
        /// falls back to equal weights.</returns>
        public static float2 TerrainCliffWeights(float3 localNormal)
        {
            float ax = math.abs(localNormal.x);
            float az = math.abs(localNormal.z);
            float sum = ax + az;
            if (sum < 1e-5f)
                return new float2(0.5f, 0.5f);
            return new float2(ax / sum, az / sum);
        }

        /// <summary>
        /// Cliff-layer texture coordinates for the X-facing projection: U runs along world
        /// +Z and V follows world height.
        /// </summary>
        /// <param name="localPos">Hit position in terrain-local space</param>
        /// <param name="scale">Texture repeats per world unit</param>
        /// <param name="strataScale">Vertical frequency multiplier; higher = thinner strata</param>
        public static float2 TerrainCliffUvX(float3 localPos, float scale, float strataScale)
        {
            return new float2(localPos.z * scale, localPos.y * scale * math.max(strataScale, 1e-3f));
        }

        /// <summary>
        /// Cliff-layer texture coordinates for the Z-facing projection: U runs along world
        /// +X and V follows world height.
        /// </summary>
        /// <param name="localPos">Hit position in terrain-local space</param>
        /// <param name="scale">Texture repeats per world unit</param>
        /// <param name="strataScale">Vertical frequency multiplier; higher = thinner strata</param>
        public static float2 TerrainCliffUvZ(float3 localPos, float scale, float strataScale)
        {
            return new float2(localPos.x * scale, localPos.y * scale * math.max(strataScale, 1e-3f));
        }

        /// <summary>
        /// Cliff-layer texture coordinates chosen from the dominant horizontal projection.
        /// </summary>
        /// <remarks>
        /// The terrain shader blends both projections separately (see <see cref="TerrainCliffUvX"/>
        /// and <see cref="TerrainCliffUvZ"/>) so a 45 degree face never collapses. This helper is
        /// for dominant-axis callers that can sample only one UV: it picks the X-facing projection
        /// when wX &gt;= wZ and the Z-facing projection otherwise, instead of averaging the two
        /// coordinates along the slope.
        /// </remarks>
        /// <param name="localPos">Hit position in terrain-local space</param>
        /// <param name="localNormal">Terrain-local surface normal</param>
        /// <param name="scale">Texture repeats per world unit</param>
        /// <param name="strataScale">Vertical frequency multiplier; higher = thinner strata</param>
        public static float2 TerrainCliffUv(float3 localPos, float3 localNormal, float scale, float strataScale)
        {
            float2 weights = TerrainCliffWeights(localNormal);
            return weights.x >= weights.y
                ? TerrainCliffUvX(localPos, scale, strataScale)
                : TerrainCliffUvZ(localPos, scale, strataScale);
        }

        /// <summary>
        /// Applies a tangent-space normal map sampled with the top-down (ground/snow)
        /// projection. The tangent frame is the world XZ plane projected onto the surface,
        /// so the map's U axis points along +X and its V axis along +Z.
        /// </summary>
        public static float3 TerrainPlanarNormal(float3 normal, float4 map, float strength)
        {
            float3 tangent = new float3(1f, 0f, 0f) - normal * normal.x;
            float3 bitangent = new float3(0f, 0f, 1f) - normal * normal.z;
            float tangentLength = math.length(tangent);
            float bitangentLength = math.length(bitangent);
            tangent = tangentLength > 1e-4f ? tangent / tangentLength : new float3(1f, 0f, 0f);
            bitangent = bitangentLength > 1e-4f ? bitangent / bitangentLength : new float3(0f, 0f, 1f);

            float3 tangentNormal = new float3(
                (map.x * 2f - 1f) * strength,
                (map.y * 2f - 1f) * strength,
                map.z);
            return math.normalize(tangent * tangentNormal.x + bitangent * tangentNormal.y + normal * tangentNormal.z);
        }

        /// <summary>
        /// Applies a tangent-space cliff normal map sampled with the X-facing projection.
        /// The tangent follows +U projected from world +Z and the bitangent follows +V
        /// projected from world +Y, so a positive green channel always tilts towards world up.
        /// </summary>
        /// <param name="normal">Terrain-local surface normal</param>
        /// <param name="map">Tangent-space normal map sample; (0.5, 0.5, 1) is neutral</param>
        /// <param name="strength">Tangent-space XY strength</param>
        public static float3 TerrainCliffNormalX(float3 normal, float4 map, float strength)
        {
            return TerrainCliffNormalProjection(normal, map, strength,
                new float3(0f, 0f, 1f), new float3(0f, 1f, 0f));
        }

        /// <summary>
        /// Applies a tangent-space cliff normal map sampled with the Z-facing projection.
        /// The tangent follows +U projected from world +X and the bitangent follows +V
        /// projected from world +Y, so a positive green channel always tilts towards world up.
        /// </summary>
        /// <param name="normal">Terrain-local surface normal</param>
        /// <param name="map">Tangent-space normal map sample; (0.5, 0.5, 1) is neutral</param>
        /// <param name="strength">Tangent-space XY strength</param>
        public static float3 TerrainCliffNormalZ(float3 normal, float4 map, float strength)
        {
            return TerrainCliffNormalProjection(normal, map, strength,
                new float3(1f, 0f, 0f), new float3(0f, 1f, 0f));
        }

        /// <summary>
        /// Applies a tangent-space cliff normal map using the dominant horizontal projection.
        /// </summary>
        /// <remarks>
        /// The terrain shader blends <see cref="TerrainCliffNormalX"/> and
        /// <see cref="TerrainCliffNormalZ"/> for the two projections separately. This helper is
        /// for dominant-axis callers: it picks the X-facing projection when wX &gt;= wZ and the
        /// Z-facing projection otherwise, so its basis stays orthonormal and its bitangent keeps
        /// following +V (world up) on both walls and diagonal faces.
        /// </remarks>
        public static float3 TerrainCliffNormal(float3 normal, float4 map, float strength)
        {
            float2 weights = TerrainCliffWeights(normal);
            return weights.x >= weights.y
                ? TerrainCliffNormalX(normal, map, strength)
                : TerrainCliffNormalZ(normal, map, strength);
        }

        // Normal mapping for one cliff projection. uAxis and vAxis are the projection's +U
        // and +V directions in terrain-local space; both are projected onto the surface so
        // the bitangent follows +V instead of cross(tangent, normal), whose sign flipped with
        // the face. Degenerate or parallel projections fall back to a perpendicular axis so
        // the result stays finite and unit length.
        private static float3 TerrainCliffNormalProjection(float3 normal, float4 map, float strength,
            float3 uAxis, float3 vAxis)
        {
            float normalLength = math.length(normal);
            float3 n = normalLength > 1e-5f ? normal / normalLength : new float3(0f, 1f, 0f);

            float3 projectedU = uAxis - n * math.dot(n, uAxis);
            float3 projectedV = vAxis - n * math.dot(n, vAxis);
            float uLength = math.length(projectedU);
            float vLength = math.length(projectedV);

            float3 tangent;
            float3 bitangent;
            if (uLength > 1e-4f && vLength > 1e-4f)
            {
                tangent = projectedU / uLength;
                // Gram-Schmidt against the U tangent: the +V axis still sets the sign, and a
                // projected pair that came out parallel still spans the tangent plane.
                bitangent = projectedV - tangent * math.dot(tangent, projectedV);
                float bitangentLength = math.length(bitangent);
                bitangent = bitangentLength > 1e-4f ? bitangent / bitangentLength : math.cross(n, tangent);
            }
            else if (uLength > 1e-4f)
            {
                tangent = projectedU / uLength;
                bitangent = math.cross(n, tangent);
            }
            else if (vLength > 1e-4f)
            {
                bitangent = projectedV / vLength;
                tangent = math.cross(bitangent, n);
            }
            else
            {
                float3 axis = math.abs(n.y) < 0.9f ? new float3(0f, 1f, 0f) : new float3(1f, 0f, 0f);
                tangent = math.normalize(math.cross(axis, n));
                bitangent = math.cross(n, tangent);
            }

            float3 tangentNormal = new float3(
                (map.x * 2f - 1f) * strength,
                (map.y * 2f - 1f) * strength,
                map.z);
            float3 mapped = tangent * tangentNormal.x + bitangent * tangentNormal.y + n * tangentNormal.z;
            float mappedLength = math.length(mapped);
            return mappedLength > 1e-5f ? mapped / mappedLength : n;
        }

        // ---------------------------------------------------------------------
        // Material layering
        // ---------------------------------------------------------------------

        /// <summary>
        /// Smoothstep between two edges that is safe when they are equal or reversed
        /// (HLSL's smoothstep divides by zero otherwise).
        /// </summary>
        public static float SmoothRange(float edge0, float edge1, float x)
        {
            float lo = math.min(edge0, edge1);
            float hi = math.max(edge0, edge1);
            return math.smoothstep(lo, hi + 1e-4f, x);
        }

        /// <summary>
        /// Normalized altitude of a terrain sample: 0 at the bottom of the height range,
        /// 1 near the top. Drives the snow line.
        /// </summary>
        public static float TerrainAltitude(float height, float heightScale)
        {
            return math.saturate(height / math.max(heightScale * 1.6f, 1e-3f) * 0.5f + 0.5f);
        }

        /// <summary>
        /// Terrain layer blend weights for a surface normal and altitude.
        /// </summary>
        /// <param name="normalY">Y component of the unit surface normal (1 = flat, 0 = vertical)</param>
        /// <param name="altitude">Normalized altitude from <see cref="TerrainAltitude"/></param>
        /// <param name="cliffMask">(steepness where cliffs start, steepness where cliffs are full)</param>
        /// <param name="snowMask">(snow start altitude, snow full altitude, snow slope start, snow on cliffs)</param>
        /// <returns>(ground, cliff, snow) weights that always sum to one</returns>
        /// <remarks>
        /// This is shared by the GPU shaders and the CPU-side tools/tests, so the masks can
        /// be verified without rendering.
        /// </remarks>
        public static float3 TerrainLayerWeights(float normalY, float altitude, float4 cliffMask, float4 snowMask)
        {
            float y = math.saturate(normalY);

            // Cliffs: the steeper the surface, the more rock shows through.
            float steepness = 1.0f - y;
            float cliff = SmoothRange(cliffMask.x, cliffMask.y, steepness);

            // Snow: accumulates with altitude, but steep faces shed most of it. The
            // slope start is what decides how flat ground has to be for the snow to
            // reach full coverage; on cliff faces only snowOnCliff of it survives.
            float slopeStart = math.clamp(snowMask.z, 0.0f, 0.95f);
            float snowSlope = SmoothRange(slopeStart, 0.95f, y);
            snowSlope = math.lerp(math.saturate(snowMask.w), 1.0f, snowSlope);
            float snow = SmoothRange(snowMask.x, snowMask.y, math.saturate(altitude)) * snowSlope;

            // Snow and cliffs can both be full on the same peak; splitting the
            // overlap keeps the weights normalized instead of letting them clip.
            float total = cliff + snow;
            if (total > 1.0f)
            {
                cliff /= total;
                snow /= total;
            }

            return new float3(1.0f - cliff - snow, cliff, snow);
        }

        // ---------------------------------------------------------------------
        // Interpolation
        // ---------------------------------------------------------------------

        /// <summary>
        /// Uniform Catmull-Rom sample of four values at <paramref name="t"/> in [0,1].
        /// C1-continuous and interpolating, which is what removes the polygonal
        /// "pixelated" look of bilinear heightmap sampling.
        /// </summary>
        public static float CatmullRom(float p0, float p1, float p2, float p3, float t)
        {
            float t2 = t * t;
            float t3 = t2 * t;
            return 0.5f * ((-t3 + 2.0f * t2 - t) * p0
                + (3.0f * t3 - 5.0f * t2 + 2.0f) * p1
                + (-3.0f * t3 + 4.0f * t2 + t) * p2
                + (t3 - t2) * p3);
        }

        /// <summary>
        /// Catmull-Rom sample of a float4 (used for the packed terrain data).
        /// </summary>
        public static float4 CatmullRom4(float4 p0, float4 p1, float4 p2, float4 p3, float t)
        {
            float t2 = t * t;
            float t3 = t2 * t;
            float w0 = 0.5f * (-t3 + 2.0f * t2 - t);
            float w1 = 0.5f * (3.0f * t3 - 5.0f * t2 + 2.0f);
            float w2 = 0.5f * (-3.0f * t3 + 4.0f * t2 + t);
            float w3 = 0.5f * (t3 - t2);
            return p0 * w0 + p1 * w1 + p2 * w2 + p3 * w3;
        }

        /// <summary>
        /// Bilinear sample of a float4 (all four channels). Terrain sampling uses
        /// <see cref="BilinearTerrain4"/> instead so the returned slopes match the
        /// bilinear height field rather than the stored source slopes.
        /// </summary>
        public static float4 Bilinear4(float4 p00, float4 p10, float4 p01, float4 p11, float tx, float ty)
        {
            float4 a = math.lerp(p00, p10, tx);
            float4 b = math.lerp(p01, p11, tx);
            return math.lerp(a, b, ty);
        }

        /// <summary>
        /// Bilinear terrain sample: bilinear height and ridge, but with the <b>exact</b>
        /// gradient of that bilinear height field. The stored slopes describe the
        /// pre-filtered source surface, not the bilinear reconstruction, so reusing them
        /// for shading makes a deliberately faceted bilinear terrain look incorrectly
        /// smooth (and produces shading that does not match the geometry).
        /// </summary>
        public static float4 BilinearTerrain4(float4 p00, float4 p10, float4 p01, float4 p11,
            float tx, float tz, float dx, float dz)
        {
            float4 a = math.lerp(p00, p10, tx);
            float4 b = math.lerp(p01, p11, tx);
            float4 value = math.lerp(a, b, tz);

            // d/dx of the bilinear height = lerp of the two row finite differences.
            value.y = ((p10.x - p00.x) * (1.0f - tz) + (p11.x - p01.x) * tz)
                / math.max(dx, 1e-6f);
            // d/dz of the bilinear height = lerp of the two column finite differences.
            value.z = ((p01.x - p00.x) * (1.0f - tx) + (p11.x - p10.x) * tx)
                / math.max(dz, 1e-6f);
            return value;
        }

        /// <summary>
        /// Maps a distance from the camera to a LOD level. Level 0 covers
        /// <paramref name="baseRadius"/>; every subsequent level doubles the radius.
        /// </summary>
        public static int LodLevel(float distance, float baseRadius, int levels)
        {
            float r = math.max(baseRadius, 1e-3f);
            float level = math.log2(math.max(distance / r, 1.0f));
            int l = (int)math.floor(level);
            return math.clamp(l, 0, levels - 1);
        }
    }
}
