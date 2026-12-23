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

        // Inside a layer, near-tangent rays otherwise cross tens of kilometres of a thin
        // deck with only a handful of steps. Keep the marched span proportional to the
        // layer thickness with a 2 km floor, and fade the final third so there is no
        // hard shell-shaped cutoff. Cameras outside the shell are left unchanged.
        public const float INSIDE_CLOUD_SPAN_THICKNESS_MULTIPLE = 1.5f;
        public const float INSIDE_CLOUD_MIN_SPAN_KM = 2f;
        public const float INSIDE_CLOUD_SPAN_FADE_START = 0.65f;

        public static float InsideCloudMaxSpan(float thickness)
        {
            return math.max(thickness * INSIDE_CLOUD_SPAN_THICKNESS_MULTIPLE, INSIDE_CLOUD_MIN_SPAN_KM);
        }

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
        /// World-anchored weather-map lookup: world XZ plus one wind-drift offset, divided
        /// by the weather tile size in km. The generated map is tileable so the result may
        /// be wrapped (frac) or filtered with integer wrapping. World-anchored, NOT
        /// camera-relative: the same world point reads the same coverage as the camera pans.
        /// </summary>
        public static float2 WeatherUV(float2 xzKm, float scaleKm, float2 windOffsetKm)
        {
            return (xzKm + windOffsetKm) / math.max(scaleKm, 1e-3f);
        }

        /// <summary>
        /// Weather lookup stretched along the wind axis into cumulus streets: the along-wind
        /// coordinate is divided by streetStretch (2-4 reads as long parallel bands). The
        /// stretch happens in the wind frame and rotates back to the world-oriented UV, so
        /// streetStretch = 1 returns exactly WeatherUV.
        /// </summary>
        public static float2 WeatherStreetUV(float2 xzKm, float scaleKm, float2 windOffsetKm,
            float2 wind, float streetStretch)
        {
            float2 uv = WeatherUV(xzKm, scaleKm, windOffsetKm);
            float stretch = math.max(streetStretch, 1f);
            if (stretch <= 1.0001f) return uv;
            float len = math.length(wind);
            float2 wd = len > 1e-5f ? wind / len : new float2(0.8f, 0.2f);
            float2 perp = new float2(-wd.y, wd.x);
            float along = math.dot(uv, wd) / stretch;
            float across = math.dot(uv, perp);
            return wd * along + perp * across;
        }

        /// <summary>
        /// Local coverage multiplier from a 0..1 weather sample: lerp(1 - strength,
        /// 1 + strength, w). Strength 0 returns exactly 1 (the round-3 blanket look);
        /// strength 1 gives a 0..2 sweep. The caller saturates layer.coverage * multiplier
        /// inside the family's Cover().
        /// </summary>
        public static float WeatherCoverageMul(float w, float strength)
        {
            float s = math.saturate(strength);
            return math.lerp(1f - s, 1f + s, math.saturate(w));
        }

        // ---- Weather type species (doc 02) -----------------------------------------
        // Type 0 is the streaky species, .5..1 is the round species (the round-3 deck).
        // The streaky recipe re-samples the same 2D slice with the along-wind coordinate
        // stretched 2.5x and the Worley cell field weakened to 35 %.
        public const float DECK_STREAK_STRETCH = 2.5f;
        public const float DECK_STREAK_CELL_SCALE = 0.35f;
        // Small type-driven shape nudges: streaky regions (type < .5) flatten toward a
        // stratus top and weaken cells; type 1 leans rounder/heaped; .5 is neutral.
        public const float DECK_TYPE_CELL_AMOUNT = 0.30f;
        public const float DECK_TYPE_TOP_SOFT_AMOUNT = 0.30f;

        /// <summary>
        /// Species weights from the 0..1 weather type scalar: type 0 = streaky, .5 = round,
        /// 1 = round. wStreak = saturate((.5 - type) * 2) * strength; wRound = 1 - wStreak.
        /// Strength 0 gives wStreak exactly 0, so the round-3 deck is unchanged.
        /// </summary>
        public static void SpeciesWeights(float type, float strength, out float wStreak, out float wRound)
        {
            wStreak = math.saturate((0.5f - math.saturate(type)) * 2f) * math.saturate(strength);
            wRound = 1f - wStreak;
        }

        /// <summary>Linear blend of the two deck CDF shape fields before Cover().</summary>
        public static float BlendShape(float roundShape, float streakShape, float wStreak)
        {
            return math.lerp(roundShape, streakShape, math.saturate(wStreak));
        }

        /// <summary>
        /// Cheap type modulation of the deck cell mix: type 0 (streaky) lowers it toward a
        /// smoother sheet, type 1 (round) raises it toward cellular heaps, .5 is neutral.
        /// The amount scales with type strength; strength 0 returns DeckCellMix exactly.
        /// </summary>
        public static float DeckTypeCellMix(int kind, float type, float strength)
        {
            float d = (math.saturate(type) - 0.5f) * 2f;
            return DeckCellMix(kind) * (1f + d * math.saturate(strength) * DECK_TYPE_CELL_AMOUNT);
        }

        /// <summary>
        /// Cheap type modulation of the deck top edge: type 0 sharpens it into a flat
        /// streaky top, type 1 softens it into a rounder heap top, .5 is neutral.
        /// </summary>
        public static float DeckTypeTopSoft(int kind, float type, float strength)
        {
            float d = (math.saturate(type) - 0.5f) * 2f;
            return DeckTopSoft(kind) * (1f + d * math.saturate(strength) * DECK_TYPE_TOP_SOFT_AMOUNT);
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

        // ---- Doc 29: multi-scale detail + HZD-style value erosion ----------------
        public const float DETAIL2_TILE_MUL = 0.37f;
        public const float DETAIL2_MIX = 0.5f;
        public const float CURL_FREQ = 0.25f;
        public const float DETAIL_CURL_WARP = 0.20f;
        public const float VALUE_EROSION_GAMMA = 0.8f;
        public const float VALUE_EROSION_GAIN = 2.0f;

        /// <summary>
        /// HZD-style value erosion (doc 29): the detail threshold is subtracted in shape
        /// space and the result sharpened with a sub-1 exponent. Unlike the normalised
        /// Erode(), it still bites where the coverage mask saturates (shape == 1), so the
        /// detail noise carves the dense core too.
        /// </summary>
        public static float ErodeValue(float shape, float hi, float erosion)
        {
            float t = math.saturate(erosion * hi * VALUE_EROSION_GAIN);
            float v = math.saturate(shape - t);
            return math.pow(v, VALUE_EROSION_GAMMA);
        }

        /// <summary>Cumulus-only wisp blend weight (other families use wisp differently).</summary>
        public static float WispMix(int kind)
        {
            return kind == 0 ? 0.38f : 0f;
        }

        /// <summary>Default altocumulus wisp-detail blend weight (doc 28); 0 = old detail path.</summary>
        public const float DECK_WISP_DEFAULT = 0.35f;

        /// <summary>
        /// Wisp-detail blend weight for the shared deck generator (doc 28): altocumulus
        /// (kind 3) blends the finer wisp volume into DetailHi; other deck kinds return 0
        /// so their round-3 detail path is unchanged. weight = CloudSettings.cloudDetailWisp
        /// (0 = off, 1 = replace detail hi with wisp hi).
        /// </summary>
        public static float DeckWispMix(int kind, float weight)
        {
            if (kind == 3) return math.saturate(weight);
            return 0f;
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

        // ---- Light transport (doc 03) ------------------------------------------------
        // The direct sun term is a two-octave multiple-scattering sum. Each octave is a
        // symmetric pair of Henyey-Greenstein lobes (+g / -g), attenuated by exp(-tau*ms^o)
        // and weighted by ms^o. The first octave's eccentricity opens with lighting softness
        // (MS_ECCENTRICITY -> MS_ECCENTRICITY_SOFT) so ice (soft=1) keeps a forward glow.
        // MS_LIGHT_GAIN is the single energy calibration scalar (clear-midday luminance gate).
        public const float MS_FACTOR = 0.5f;
        public const float MS_ECCENTRICITY = 0.70f;
        public const float MS_ECCENTRICITY_SOFT = 0.82f;
        public const float MS_LIGHT_GAIN = 1.0f;
        public const float SOFT_MS_GAIN = 1.50f;
        public const float SOFT_SUN_GAIN = 0.70f;
        public const float SOFT_AMB_GAIN = 1.50f;

        // HDRP-style powder: density term derived from the light optical depth, gated by the
        // view/sun angle (the old 1-exp(-2*tau) darkened thin edges in every direction).
        // Looking away from the sun the gate applies the powder; looking toward the sun it
        // is 1. Softness still fades the whole effect to 1 for ice.
        public const float POWDER_DENSITY_SCALE = 4.0f;
        public const float POWDER_SATURATE = 2.0f;
        public const float POWDER_INTENSITY = 0.25f;

        // Cheap-light erosion compensation (HDRP: base -= erosion * 0.1): the non-detail
        // density used by light taps loses the same fraction the eroded detail would.
        public const float LIGHT_EROSION_COMP = 0.10f;

        // Stretch: the first two cone taps at High quality sample the detail-eroded density
        // inside this view distance; Medium/Low keep the cheap light density.
        public const int DETAIL_LIGHT_TAPS = 2;
        public const float DETAIL_LIGHT_VIEW_KM = 25.0f;

        /// <summary>
        /// Two-octave multiple-scattering sum (no sun transmittance, sunGain or calibration
        /// gain). P_o is the shared +g_o / -g_o phase pair; the powder multiplier applies to
        /// the single-scatter (first) octave only. Pure CPU-callable so it can be inspected
        /// without a GPU.
        /// </summary>
        public static float CloudTwoOctaveMs(float cosSunView, float tau, float soft, float powder)
        {
            float s = math.saturate(soft);
            float ms = MS_FACTOR;
            float g0 = math.lerp(MS_ECCENTRICITY, MS_ECCENTRICITY_SOFT, s);
            float g1 = g0 * ms;
            float p0 = CloudPhase(cosSunView, g0) + CloudPhase(cosSunView, -g0);
            float p1 = CloudPhase(cosSunView, g1) + CloudPhase(cosSunView, -g1);
            float msGain = math.lerp(1f, SOFT_MS_GAIN, s);
            return powder * math.exp(-tau) * p0
                + msGain * ms * math.exp(-tau * ms) * p1;
        }

        /// <summary>HDRP-style view/sun-gated powder multiplier for the single-scatter octave.</summary>
        public static float CloudPowder(float cosSunView, float tau, float soft)
        {
            float s = math.saturate(soft);
            float powder = math.saturate((1f - math.exp(-POWDER_DENSITY_SCALE * tau)) * POWDER_SATURATE);
            float angleGate = math.smoothstep(0.5f, -0.5f, cosSunView);
            float gated = math.lerp(1f, powder, angleGate);
            float withIntensity = math.lerp(1f, gated, POWDER_INTENSITY);
            return math.lerp(withIntensity, 1f, s);
        }

        /// <summary>Sky ambient term (unchanged from round 3): tinted sky + small floor, taller toward the top.</summary>
        public static float3 CloudAmbient(float3 skyRadiance, float soft, float f)
        {
            float s = math.saturate(soft);
            float ambGain = math.lerp(1f, SOFT_AMB_GAIN, s);
            float skyLum = math.dot(skyRadiance, new float3(0.2126f, 0.7152f, 0.0722f));
            float3 ambientTint = math.lerp(skyRadiance, new float3(skyLum), 0.75f);
            return (ambientTint * 1.2f + new float3(0.018f, 0.020f, 0.024f))
                * (0.30f + 0.70f * f) * ambGain;
        }

        // ---- Ambient occlusion (doc 04) --------------------------------------------
        // Cheap sky-visibility shade for the ambient fill only (never direct sun). f = 0 is
        // the layer base and f = 1 the top. The height shape falls from AO_BASE at the base
        // to 1 at the top; local relative density trims it further. The per-kind lighting
        // softness blends it out (cirrus, soft = 1, is unaffected exactly). The result is a
        // multiplier on the existing ambient height weight (0.30 + 0.70 f), clamped to 1 so
        // AO never brightens; AO off or soft = 1 gives exactly the old ambient term.
        public const float AO_BASE = 0.25f;
        public const float AO_HEIGHT_POW = 1.00f;
        public const float AO_DENSITY_STRENGTH = 0.35f;
        // Slight cool shift of the remaining ambient as occlusion grows (the sky light that
        // still reaches an occluded sample is the bluer part). ao = 1 leaves it exactly 1.
        public const float AO_COOL_R = 0.92f;
        public const float AO_COOL_G = 0.98f;
        public const float AO_COOL_B = 1.06f;

        /// <summary>Cheap sky-visibility multiplier for the ambient term (doc 04).</summary>
        public static float AmbientOcclusion(float f, float dens, float layerDensity, float coverage, float soft)
        {
            float s = math.saturate(soft);
            float normalized = math.saturate(dens / math.max(layerDensity, 1e-3f));
            float height01 = math.saturate(f);
            float aoRaw = AO_BASE + (1f - AO_BASE) * math.pow(height01, AO_HEIGHT_POW);
            float aoDensity = math.saturate(aoRaw * (1f - AO_DENSITY_STRENGTH * normalized));
            float oldHeight = 0.30f + 0.70f * height01;
            float aoMult = math.min(aoDensity / oldHeight, 1f);
            // A very sparse layer has more sky gaps: fade the occlusion out below ~30% coverage.
            float covGate = math.smoothstep(0.05f, 0.30f, coverage);
            return math.lerp(1f, aoMult, (1f - s) * covGate);
        }

        /// <summary>Per-sample direct + ambient light source for the two-octave multiple-scattering formula.</summary>
        public static float3 CloudLightSource(float cosSunView, float tau, float soft, float3 sunTrans,
            float3 skyRadiance, float f, float ao)
        {
            float s = math.saturate(soft);
            float sunGain = math.lerp(1f, SOFT_SUN_GAIN, s);
            float powder = CloudPowder(cosSunView, tau, s);
            float direct = MS_LIGHT_GAIN * sunGain * CloudTwoOctaveMs(cosSunView, tau, s, powder);
            float3 ambient = CloudAmbient(skyRadiance, s, f) * ao;
            float3 aoCool = math.lerp(new float3(1f, 1f, 1f),
                new float3(AO_COOL_R, AO_COOL_G, AO_COOL_B), 1f - ao);
            return sunTrans * direct + ambient * aoCool;
        }

        /// <summary>
        /// Pre-doc-03 direct + ambient formula, kept ONLY for the debug A/B switch
        /// (DIVISION_DEBUG_LIGHT_LEGACY=1). Same arithmetic sequence as the old inline block;
        /// GPU instruction ordering leaves ~0.02% of pixels <=4 LSB off the pre-change captures.
        /// </summary>
        public static float3 CloudLightSourceLegacy(float cosSunView, float tau, float soft, float3 sunTrans,
            float3 skyRadiance, float f)
        {
            float s = math.saturate(soft);
            float phaseBroad = 0.55f * CloudPhase(cosSunView, math.lerp(0.80f, 0.86f, s))
                + 0.45f * CloudPhase(cosSunView, 0.25f);
            float phaseMs = CloudPhase(cosSunView, 0.35f);
            float sunT = math.exp(-tau);
            float powder = math.lerp(1f - math.exp(-2f * tau), 1f, s);
            float sunGain = math.lerp(1f, 0.70f, s);
            float msGain = math.lerp(1f, 1.50f, s);
            float ambGain = math.lerp(1f, 1.50f, s);
            float skyLum = math.dot(skyRadiance, new float3(0.2126f, 0.7152f, 0.0722f));
            float3 ambientTint = math.lerp(skyRadiance, new float3(skyLum), 0.75f);
            float3 ambient = (ambientTint * 1.2f + new float3(0.018f, 0.020f, 0.024f))
                * (0.30f + 0.70f * f) * ambGain;
            float3 direct = sunTrans * sunGain * (3.0f * phaseBroad * sunT * powder
                + 0.55f * msGain * phaseMs * math.exp(-0.35f * tau));
            return direct + ambient;
        }

        /// <summary>
        /// Erosion compensation for the cheap (useDetail=false) density path: subtract
        /// 0.1 * erosion from the base shape, i.e. from density. Detail-visible density is
        /// not passed through this helper (the visible shape must not change).
        /// </summary>
        public static float LightErosionComp(float density, float layerDensity, float erosion)
        {
            return math.max(density - LIGHT_EROSION_COMP * erosion * layerDensity, 0f);
        }

        /// <summary>
        /// Per-family horizon fade. The shared smoothstep(.01,.10,rd.y) cut every layer off
        /// below ~6 deg elevation; the single-layer horizontal geometry of altocumulus and
        /// cirrus reaches much closer to the true horizon, so they use a narrower fade.
        /// </summary>
        public static float CloudHorizonFade(int kind, float y)
        {
            if (kind == 4) return math.smoothstep(0.002f, 0.03f, y);
            if (kind == 3) return math.smoothstep(0.004f, 0.05f, y);
            return math.smoothstep(0.01f, 0.10f, y);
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
