//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Atmosphere
{
    /// <summary>
    /// Shared policy and math for the three round-3 cloud generator families: volumetric
    /// cumulus (kind 0), the shared 2.5D deck (kinds 1-3) and anisotropic 2.5D cirrus (kind 4).
    /// Both cloud shaders call these functions, so a formula exists once and the compiler
    /// enforces that the two density paths agree.
    /// </summary>
    /// <remarks>
    /// Kept in the DivisionCompute C#-shader dialect: block-bodied static methods only,
    /// no tuples/arrays/switch expressions/local functions, const fields only. It takes no
    /// resources - the three trilinear samplers and the single warp lookup stay in the
    /// shader structs. Everything here is also ordinary CPU-callable C# (unit tests /
    /// profile code can call it directly).
    /// </remarks>
    public static class CloudGenera
    {
        // Channel means measured for the generated noise volumes. A footprint filter fades
        // a channel's deviation towards its mean (never towards zero) to preserve density.
        public const float WORLEY_MEAN = 0.531f;
        public const float PERLIN_MEAN = 0.50f;
        public const float WISP_MEAN = 0.55f * WORLEY_MEAN + 0.30f * WORLEY_MEAN + 0.15f * PERLIN_MEAN;

        // Analytic footprint LOD (design section 5.1). LOD_SIGMA is the Gaussian kernel
        // width in cell units; STEP_FOOTPRINT is the view-step floor; WISP_TILE is the
        // existing wisp tile relative to detailScale.
        public const float LOD_SIGMA = 0.70f;
        public const float STEP_FOOTPRINT = 0.35f;
        public const float WISP_TILE = 0.36f;
        public const float LOD_VISIBLE = 0.01f;

        // Cumulus shape-domain vertical stretch: f is normalised thickness, so a 3.5 km
        // layer only spans 0.22 of a 16 km tile. 2.5x puts real 3D structure in f.
        public const float CUMULUS_VERT_STRETCH = 2.5f;

        /// <summary>
        /// Empirical CDF of the left-skewed Perlin-Worley field: CDF(x) = 1 - (1 - saturate((x-.45)/.45))^3.2
        /// matches the measured quantiles (q10 .466, q50 .538, q80 .641, q95 .741) so coverage is a real sky fraction.
        /// </summary>
        public static float Cdf(float raw)
        {
            float t = math.saturate((raw - 0.45f) / 0.45f);
            return 1f - math.pow(1f - t, 3.2f);
        }

        /// <summary>Normalised 0..1 column occupancy after coverage thresholding (no extra *cov).</summary>
        public static float Cover(float cdf01, float cov)
        {
            float c = math.saturate(cov);
            return math.saturate((cdf01 - (1f - c)) / math.max(c, 1e-3f));
        }

        /// <summary>Projects a world-space XZ point into the (along-wind, across-wind) frame.</summary>
        public static float2 WindFrame(float2 p, float2 wind)
        {
            float len = math.length(wind);
            float2 wd = len > 1e-5f ? wind / len : new float2(0.8f, 0.2f);
            return new float2(math.dot(p, wd), math.dot(p, new float2(-wd.y, wd.x)));
        }

        /// <summary>
        /// World size of one cloud sample at distance tKm: the pixel footprint, floored by
        /// a fraction of the view step so the march does not alias between consecutive steps.
        /// screenDist is tan(fov / 2); resY is the consuming pass's effective vertical resolution.
        /// </summary>
        public static float Footprint(float tKm, float stepLenKm, float screenDist, float resY)
        {
            float pixel = 2f * tKm * screenDist / math.max(resY, 1f);
            return math.max(pixel, STEP_FOOTPRINT * stepLenKm);
        }

        /// <summary>Gaussian reconstruction weight for a channel of the given cell count.</summary>
        public static float LodWeight(float cells, float footKm, float tileKm)
        {
            float x = (cells * footKm) / (math.max(tileKm, 1e-3f) * LOD_SIGMA);
            return math.exp(-x * x);
        }

        /// <summary>
        /// True while the 8-cell channel still carries signal. When false every detail / wisp
        /// channel is at its mean, so the shader may skip the 24-load sample and use the mean
        /// (exactly what DetailHi / WispHi converge to).
        /// </summary>
        public static bool LodVisible(float footKm, float tileKm)
        {
            return LodWeight(8f, footKm, tileKm) >= LOD_VISIBLE;
        }

        /// <summary>Footprint-filtered detail hi: channel deviations fade to the noise means.</summary>
        public static float DetailHi(float4 d, float footKm, float tileKm)
        {
            float r = math.lerp(WORLEY_MEAN, d.r, LodWeight(8f, footKm, tileKm));
            float g = math.lerp(WORLEY_MEAN, d.g, LodWeight(16f, footKm, tileKm));
            float b = math.lerp(WORLEY_MEAN, d.b, LodWeight(32f, footKm, tileKm));
            return 0.625f * r + 0.25f * g + 0.125f * b;
        }

        /// <summary>Footprint-filtered wisp hi (R=16 cells, G=32, B=Perlin 8; all over detailScale*WISP_TILE).</summary>
        public static float WispHi(float4 w, float footKm, float tileKm)
        {
            float r = math.lerp(WORLEY_MEAN, w.r, LodWeight(16f, footKm, tileKm));
            float g = math.lerp(WORLEY_MEAN, w.g, LodWeight(32f, footKm, tileKm));
            float b = math.lerp(PERLIN_MEAN, w.b, LodWeight(8f, footKm, tileKm));
            return 0.55f * r + 0.30f * g + 0.15f * b;
        }

        /// <summary>Shape-aware erosion with the existing denominator guard.</summary>
        public static float Erode(float shape, float hi, float erosion)
        {
            float e = erosion * hi;
            return math.saturate((shape - e) / math.max(1f - e, 1e-3f));
        }

        /// <summary>Cumulus-only wisp blend weight (other families use wisp differently).</summary>
        public static float WispMix(int kind)
        {
            return kind == 0 ? 0.38f : 0f;
        }

        /// <summary>Share of the high-frequency Worley cell field mixed into the deck shape.</summary>
        public static float DeckCellMix(int kind)
        {
            if (kind == 1) return 0.50f;
            if (kind == 3) return 0.72f;
            return 0f;
        }

        /// <summary>Deck flat-base ramp width in fraction of layer thickness.</summary>
        public static float DeckBaseSoft(int kind)
        {
            if (kind == 1) return 0.03f;
            if (kind == 2) return 0.015f;
            return 0.05f;
        }

        /// <summary>Deck soft top edge width in fraction of layer thickness (top-heightfield slab).</summary>
        public static float DeckTopSoft(int kind)
        {
            if (kind == 1) return 0.22f;
            if (kind == 2) return 0.10f;
            return 0.35f;
        }

        /// <summary>Self-shadow cone taps per kind: 3 / 2 / 1 / 2 / 0 (cumulus / sc / stratus / ac / cirrus); the far tap is added on top when this is nonzero.</summary>
        public static int LightConeTaps(int kind)
        {
            if (kind == 1) return 2;
            if (kind == 2) return 1;
            if (kind == 3) return 2;
            if (kind == 4) return 0;
            return 3;
        }

        /// <summary>Medium-quality view step budget per kind: 30 / 20 / 12 / 14 / 6. Used when layer.steps is 0.</summary>
        public static int DefaultSteps(int kind)
        {
            if (kind == 1) return 20;
            if (kind == 2) return 12;
            if (kind == 3) return 14;
            if (kind == 4) return 6;
            return 30;
        }

        /// <summary>Normalised Henyey-Greenstein phase function for cloud scattering.</summary>
        public static float CloudPhase(float cosTheta, float g)
        {
            float g2 = g * g;
            float denom = math.max(1f + g2 - 2f * g * cosTheta, 1e-4f);
            return (1f / (4f * 3.14159265358979f)) * (1f - g2) / (denom * math.sqrt(denom));
        }

        /// <summary>Ray/sphere intersection range; (-1,-1) when the ray misses.</summary>
        public static float2 CloudSphereRange(float3 origin, float3 dir, float radius)
        {
            float b = math.dot(origin, dir);
            float c = math.dot(origin, origin) - radius * radius;
            float disc = b * b - c;
            if (disc < 0f) return new float2(-1f, -1f);
            float root = math.sqrt(disc);
            return new float2(-b - root, -b + root);
        }
    }
}
