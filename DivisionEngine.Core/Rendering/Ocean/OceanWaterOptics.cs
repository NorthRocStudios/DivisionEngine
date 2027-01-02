//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Shared, texture-free water optics and light-transport helpers for the ocean
// surface, Snell-window/refraction paths and crest scattering. Pure static
// functions only so the DivisionCompute shader translator can inline them:
// block-bodied methods, math.* intrinsics, no arrays, tuples, lambdas or
// mutable state. All vectors are linear RGB radiance/irradiance in the engine's
// existing sun/sky units.
//
// Conventions (F5, PHYSICS-BRIEF section 6)
// ------------------------------------------
// - absorption a and scattering b are per-channel 1/m coefficients.
// - extinction c = a + b (beam attenuation); transmittance is exp(-c * path).
// - backscatter b_b = 0.5 * b: the Morel-Prieur molecular closure. It is the
//   closure used for the asymptotic reflectance and diffuse attenuation only;
//   the direct-sun single-scatter phase uses an effective forward-peaked
//   Henyey-Greenstein g (derived from particles) - a deliberately mixed QSS
//   closure, documented at the single-scatter helper.
// - deep-water reflectance R_inf = 0.33 * b_b / (a + b_b) is the Morel-Prieur
//   irradiance-reflectance approximation (just below the surface), used as the
//   multiple-scattering asymptotic limit. Upwelling radiance is
//   L_deep = R_inf * E_down / pi (Lambertian/Q = pi approximation).
// - E_down is the downwelling plane irradiance just below the surface:
//     E_sun_h = sunRadiance * mu_air * (1 - R_sun) * sunVis
//     E_sky   = skyIrradiance * (1 - R_sky_avg) * skyVis
//   sunRadiance = sunColor * sunIntensity (irradiance perpendicular to the
//   sun); skyIrradiance is the cloud-inclusive cosine-weighted LUT; sunVis /
//   skyVis are the F3 cloud+wave visibilities. Sun depth attenuation uses the
//   REFRACTED cosine mu_w = sqrt(1 - (1 - mu_air^2) / n^2): the beam is
//   compressed at entry. Diffuse K_d = a + b_b (closure: absorption plus
//   backscatter; 0.33 empirical reflectance coefficient, Q = pi).
// - Path composition (in-water radiance, no exit n^2 / Fresnel):
//     L(d) = (1 - exp(-K_d d)) * L_deep(z_start)
//          + single-scatter direct-sun path term
//          + exp(-c d) * L_bg
//   The in-water asymptotic deep is converted to in-air radiance by the
//   caller's n_air^2/n_w^2 * (1 - F_eff) surface split exactly once.
// - One global calibration scalar (TransportCalibration) multiplies ALL
//   physical in-water in-scatter terms (asymptotic deep, its depth buildup and
//   the direct-sun single scatter). It is not a per-channel tint and does not
//   touch the background transmittance. SingleScatterQssWeight is a documented
//   model weight (not an exposure calibration): the asymptotic R_inf field
//   already contains direct sun through E_down, so the direct single-scatter
//   term is added as a QSS directional correction at half weight to limit
//   double counting of first-order direct-sun energy.
// - Snell/fresnel helpers orient the normal against the incident ray, so the
//   same functions work from air and from inside the water.
//
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// Shared water optics and physical transport helpers (F5): exact dielectric
    /// Fresnel/Snell, Henyey-Greenstein phase, IOP-derived deep reflectance,
    /// downwelling sun/sky irradiance with depth attenuation, asymptotic deep
    /// radiance, single-scatter direct-sun path term, and path radiance composition.
    /// </summary>
    public static class OceanWaterOptics
    {
        /// <summary>Refractive index of sea water relative to air.</summary>
        public const float WaterIor = 1.333f;

        /// <summary>pi.</summary>
        private const float Pi = 3.14159265f;

        /// <summary>Morel-Prieur irradiance-reflectance coefficient (0.33 * b_b / (a + b_b)).</summary>
        private const float RemoteSensingCoeff = 0.33f;

        /// <summary>Molecular backscattering fraction b_b / b.</summary>
        private const float BackscatterFraction = 0.5f;

        /// <summary>
        /// The ONE global F5 calibration scalar on the physical in-water transport.
        /// It multiplies uniformly the asymptotic deep radiance, its depth buildup
        /// and the direct-sun single-scatter term (never a per-channel tint, never
        /// the background transmittance). 1.0 = raw physical units; 4.0 is the original
        /// calibration for the default golden water IOPs (a 0.30/0.07/0.02, b 0.010/0.014/0.018).
        /// F5 physical transport is OPT-IN after the user's keep/remove review (default is the
        /// legacy calibrated deepColor body, which does not use this scalar); the R_inf spectral
        /// shape and IOP response stay physical and no per-channel tint is applied.
        /// </summary>
        public const float TransportCalibration = 4f;

        /// <summary>
        /// QSS directional-correction weight on the direct-sun single-scatter term.
        /// The asymptotic field already carries direct sun through E_down (R_inf is
        /// a total irradiance reflectance); adding first-order single scatter on top
        /// double-counts part of it, so the directional term is added at half weight.
        /// This is a model weight, not an exposure calibration.
        /// </summary>
        public const float SingleScatterQssWeight = 0.5f;

        /// <summary>
        /// Effective Henyey-Greenstein asymmetry for the direct-sun single-scatter
        /// term (forward-peaked particle scattering; matches F4's g = 0.82). The
        /// b_b = 0.5 b molecular closure above is used only for R_inf/K_d, so the
        /// two closures are explicitly mixed in this QSS approximation.
        /// </summary>
        public const float SingleScatterPhaseG = 0.82f;

        /// <summary>Eta for an air-to-water refraction (n_air / n_water).</summary>
        public static float AirToWaterEta()
        {
            return 1f / WaterIor;
        }

        /// <summary>Eta for a water-to-air refraction (n_water / n_air).</summary>
        public static float WaterToAirEta()
        {
            return WaterIor;
        }

        /// <summary>Beam extinction c = a + b, floored per channel at 1e-5 so exp stays finite.</summary>
        public static float3 Extinction(float3 absorption, float3 scattering)
        {
            float3 a = math.max(absorption, new float3(0f));
            float3 b = math.max(scattering, new float3(0f));
            return math.max(a + b, new float3(1e-5f));
        }

        /// <summary>Backscattering coefficient b_b = 0.5 b, floored at 0.</summary>
        public static float3 Backscatter(float3 scattering)
        {
            return BackscatterFraction * math.max(scattering, new float3(0f));
        }

        /// <summary>Beer-Lambert transmittance exp(-c * path) for a water path in metres.</summary>
        public static float3 Transmittance(float3 absorption, float3 scattering, float pathM)
        {
            float3 c = Extinction(absorption, scattering);
            return math.exp(-c * math.max(pathM, 0f));
        }

        /// <summary>Beer-Lambert transmittance from an explicit extinction vector.</summary>
        public static float3 TransmittanceFromExtinction(float3 extinction, float pathM)
        {
            float3 c = math.max(extinction, new float3(1e-5f));
            return math.exp(-c * math.max(pathM, 0f));
        }

        /// <summary>
        /// Exact unpolarized dielectric Fresnel reflectance for incidence cosine cosI in
        /// the incident medium and eta = n_incident / n_transmitted. Returns 1 for
        /// total internal reflection (sinT2 >= 1). NaN-safe: ordered guards fall back to 1.
        /// </summary>
        public static float FresnelDielectric(float cosI, float eta)
        {
            float c = math.saturate(cosI);
            if (!(eta > 0f)) return 1f;
            float sinT2 = eta * eta * (1f - c * c);
            if (!(sinT2 < 1f)) return 1f;
            float cosT = math.sqrt(math.max(1f - sinT2, 0f));
            float rsDen = math.max(eta * c + cosT, 1e-5f);
            float rpDen = math.max(c + eta * cosT, 1e-5f);
            float rs = (eta * c - cosT) / rsDen;
            float rp = (c - eta * cosT) / rpDen;
            return math.saturate(0.5f * (rs * rs + rp * rp));
        }

        /// <summary>
        /// Snell refraction. incident points along the ray toward the interface; normal
        /// is the surface normal on either side (it is reoriented internally so
        /// cosI = -dot(incident, orientedNormal) >= 0). eta = n_incident / n_transmitted.
        /// Returns (transmitted direction xyz, w) where w = 1 when transmitted and 0 for
        /// total internal reflection (xyz then equals the normalized incident direction).
        /// </summary>
        public static float4 SnellRefract(float3 incident, float3 normal, float eta)
        {
            float3 i = math.normalize(incident + new float3(1e-7f, 0f, 0f));
            float3 n = math.normalize(normal + new float3(0f, 1e-7f, 0f));
            if (math.dot(i, n) > 0f) n = -n;
            float cosI = math.saturate(-math.dot(i, n));
            if (!(eta > 0f)) return new float4(i, 0f);
            float sinT2 = eta * eta * (1f - cosI * cosI);
            if (!(sinT2 < 1f)) return new float4(i, 0f);
            float cosT = math.sqrt(math.max(1f - sinT2, 0f));
            float3 t = eta * i + (eta * cosI - cosT) * n;
            return new float4(math.normalize(t + new float3(1e-7f, 0f, 0f)), 1f);
        }

        /// <summary>Air-to-water Snell refraction; w=0 on TIR (which cannot occur entering water).</summary>
        public static float4 SnellAirToWater(float3 incident, float3 normalUp)
        {
            return SnellRefract(incident, normalUp, 1f / WaterIor);
        }

        /// <summary>Water-to-air Snell refraction; w=0 on total internal reflection.</summary>
        public static float4 SnellWaterToAir(float3 incident, float3 normalUp)
        {
            return SnellRefract(incident, normalUp, WaterIor);
        }

        /// <summary>Normalized Henyey-Greenstein phase function (integrates to 1 over 4*pi).</summary>
        public static float HenyeyGreenstein(float cosTheta, float g)
        {
            float gg = math.clamp(g, -0.99f, 0.99f);
            float g2 = gg * gg;
            float denom = math.max(1f + g2 - 2f * gg * math.clamp(cosTheta, -1f, 1f), 1e-4f);
            return (1f / (4f * Pi)) * (1f - g2) / (denom * math.sqrt(denom));
        }

        /// <summary>Morel-Prieur asymptotic deep-water irradiance reflectance R_inf = 0.33 b_b / (a + b_b).</summary>
        public static float3 DeepReflectance(float3 absorption, float3 scattering)
        {
            float3 a = math.max(absorption, new float3(0f));
            float3 bBack = Backscatter(scattering);
            return RemoteSensingCoeff * bBack / math.max(a + bBack, new float3(1e-5f));
        }

        /// <summary>
        /// Diffuse downwelling attenuation K_d = a + b_b (PHYSICS-BRIEF section 6.1:
        /// a &lt; K_d &lt; c; a + b_b is the two-stream/QSS closure, with the same
        /// b_b = 0.5 b and 0.33 R_inf closure). No empirical mu_d divisor: the old
        /// /0.75 heuristic was replaced by the brief's K_d = a + b_b.
        /// </summary>
        public static float3 DiffuseKd(float3 absorption, float3 scattering)
        {
            float3 a = math.max(absorption, new float3(0f));
            float3 bBack = Backscatter(scattering);
            return math.max(a + bBack, new float3(1e-5f));
        }

        /// <summary>Cosine-averaged Fresnel transmission of the diffuse sky through the surface.</summary>
        public static float SkyDiffuseTransmission()
        {
            return 1f - FresnelDielectric(0.6f, 1f / WaterIor);
        }

        /// <summary>Direct-sun Fresnel transmission through a flat water surface for sunDir pointing toward the sun.</summary>
        public static float SunTransmission(float3 sunDir)
        {
            float mu = math.saturate(sunDir.y);
            if (mu <= 0f) return 0f;
            return 1f - FresnelDielectric(mu, 1f / WaterIor);
        }

        /// <summary>
        /// Cosine of the refracted sun direction inside the water for a flat surface:
        /// mu_w = sqrt(1 - (1 - mu_air^2) / n^2). 0 for a sun at/below the horizon.
        /// </summary>
        public static float SunRefractedCosine(float3 sunDir)
        {
            float mu = math.saturate(sunDir.y);
            if (!(mu > 0f)) return 0f;
            float sin2Air = math.max(1f - mu * mu, 0f);
            return math.sqrt(math.max(1f - sin2Air / (WaterIor * WaterIor), 0f));
        }

        /// <summary>
        /// Beam-compression factor at the air-&gt;water entry for direct sun:
        /// cos(theta_air) / cos(theta_water) = mu_air / mu_w. Irradiance on a
        /// horizontal plane is conserved with (1 - R); the factor appears in the
        /// single-scatter radiance source (energy per perpendicular beam area).
        /// </summary>
        public static float SunBeamCompression(float3 sunDir)
        {
            float mu = math.saturate(sunDir.y);
            if (!(mu > 0f)) return 0f;
            float muW = SunRefractedCosine(sunDir);
            return mu / math.max(muW, 0.05f);
        }

        /// <summary>
        /// Downwelling plane irradiance just below the surface (depth 0-):
        /// E_d0- = E_sun_h + E_sky = sunRadiance * mu_air * (1 - R_sun) * sunVis
        ///         + skyIrradiance * (1 - R_sky_avg) * skyVis.
        /// sunRadiance = sunColor * sunIntensity (perpendicular to the sun);
        /// skyIrradiance is the cloud-inclusive cosine-weighted LUT; visibilities are
        /// supplied by the caller (F3 cloud+wave visibility). Both R values are exact
        /// dielectric Fresnel (sun) / cosine-averaged Fresnel (sky).
        /// </summary>
        public static float3 DownwellingIrradianceAtSurface(float3 absorption, float3 scattering,
            float3 sunRadiance, float3 sunDir, float3 skyIrradiance,
            float sunVis, float skyVis)
        {
            float3 E = new float3(0f);
            float mu = math.saturate(sunDir.y);
            if (mu > 0f)
            {
                E += math.max(sunRadiance, new float3(0f)) *
                    (mu * SunTransmission(sunDir) * math.saturate(sunVis));
            }
            E += math.max(skyIrradiance, new float3(0f)) *
                (SkyDiffuseTransmission() * math.saturate(skyVis));
            return math.max(E, new float3(0f));
        }

        /// <summary>
        /// Downwelling plane irradiance at depth depthM below the water surface:
        ///   E_sun(z) = sunRadiance * mu_air * (1 - R_sun) * sunVis * exp(-c * z / mu_w)
        ///   E_sky(z) = skyIrradiance * (1 - R_sky) * skyVis * exp(-K_d * z)
        /// with the REFRACTED sun cosine mu_w (not the air cosine) for the beam and
        /// K_d = a + b_b for the diffuse sky. sunRadiance = sunColor * sunIntensity.
        /// </summary>
        public static float3 DownwellingIrradiance(float3 absorption, float3 scattering,
            float3 sunRadiance, float3 sunDir, float3 skyIrradiance,
            float sunVis, float skyVis, float depthM)
        {
            float depth = math.max(depthM, 0f);
            float mu = math.saturate(sunDir.y);
            float3 E = new float3(0f);
            if (mu > 0f)
            {
                float3 c = Extinction(absorption, scattering);
                float muW = math.max(SunRefractedCosine(sunDir), 0.05f);
                float3 TSun = math.exp(-c * (depth / muW));
                E += math.max(sunRadiance, new float3(0f)) *
                    (mu * SunTransmission(sunDir) * math.saturate(sunVis)) * TSun;
            }
            float3 Kd = DiffuseKd(absorption, scattering);
            float3 TSky = math.exp(-Kd * depth);
            E += math.max(skyIrradiance, new float3(0f)) *
                (SkyDiffuseTransmission() * math.saturate(skyVis)) * TSky;
            return math.max(E, new float3(0f));
        }

        /// <summary>
        /// Asymptotic (optically deep) upwelling radiance from downwelling irradiance:
        /// L_inf = R_inf * E_down / pi. Raw physical (no calibration scalar); the
        /// calibrated wrappers below apply TransportCalibration once.
        /// </summary>
        public static float3 DeepRadiance(float3 absorption, float3 scattering, float3 downwellingIrradiance)
        {
            return DeepReflectance(absorption, scattering) *
                math.max(downwellingIrradiance, new float3(0f)) / Pi;
        }

        /// <summary>
        /// Physical (calibrated) asymptotic deep in-water upwelling radiance at the
        /// surface (z = 0): TransportCalibration * R_inf * E_d0- / pi. This is the
        /// in-water radiance just below the surface (no n^2 / exit Fresnel; the
        /// caller applies those once). E_d0- carries the F3 sun/sky visibilities.
        /// </summary>
        public static float3 PhysicalDeepRadianceAtSurface(float3 absorption, float3 scattering,
            float3 sunRadiance, float3 sunDir, float3 skyIrradiance,
            float sunVis, float skyVis)
        {
            float3 E = DownwellingIrradianceAtSurface(absorption, scattering,
                sunRadiance, sunDir, skyIrradiance, sunVis, skyVis);
            return TransportCalibration * DeepRadiance(absorption, scattering, E);
        }

        /// <summary>
        /// Physical (calibrated) asymptotic deep in-water upwelling radiance at depth
        /// depthM (used for underwater cameras): TransportCalibration * R_inf *
        /// E_d(depthM) / pi, with the same sun/sky attenuation as DownwellingIrradiance.
        /// </summary>
        public static float3 PhysicalDeepRadianceAtDepth(float3 absorption, float3 scattering,
            float3 sunRadiance, float3 sunDir, float3 skyIrradiance,
            float sunVis, float skyVis, float depthM)
        {
            float3 E = DownwellingIrradiance(absorption, scattering, sunRadiance, sunDir,
                skyIrradiance, sunVis, skyVis, depthM);
            return TransportCalibration * DeepRadiance(absorption, scattering, E);
        }

        /// <summary>
        /// Raw asymptotic deep upwelling radiance at a given depth below the surface:
        /// R_inf * E_d(depth) / pi (uncalibrated); callers that need the calibrated
        /// physical deep radiance use PhysicalDeepRadianceAtDepth.
        /// </summary>
        public static float3 DeepRadianceAtDepth(float3 absorption, float3 scattering,
            float3 sunRadiance, float3 sunDir, float3 skyIrradiance,
            float sunVis, float skyVis, float depthM)
        {
            return DeepRadiance(absorption, scattering,
                DownwellingIrradiance(absorption, scattering, sunRadiance, sunDir, skyIrradiance,
                    sunVis, skyVis, depthM));
        }

        /// <summary>
        /// Legacy Beer-Lambert path composition used only by the art/legacy fallback
        /// (oceanDeepColor override, refraction-off legacy bottom, FLIP): background
        /// exp(-c d) + deep * (1 - exp(-c d)). The physical path model is
        /// WaterPathRadiance below.
        /// </summary>
        public static float3 MediumPathRadiance(float3 absorption, float3 scattering, float pathM,
            float3 backgroundRadiance, float3 asymptoticDeepRadiance)
        {
            float3 T = Transmittance(absorption, scattering, pathM);
            return math.max(asymptoticDeepRadiance, new float3(0f)) * (new float3(1f) - T)
                + math.max(backgroundRadiance, new float3(0f)) * T;
        }

        /// <summary>
        /// Direct-sun single-scattering radiance along a straight homogeneous view path
        /// of length pathM starting at depth depthStartM (positive down). viewDirInWater
        /// is the camera ray direction inside the water (toward the scene; for an
        /// above-water camera this is the Snell-refracted view ray, for an underwater
        /// camera the primary ray). Photon toward camera = -viewDirInWater, so the phase
        /// angle is dot(L_w, -viewDirInWater), with L_w the refracted sun photon direction.
        /// Analytic for a homogeneous medium with an exponentially attenuated direct beam:
        ///   J(s) = b * p_HG(cos) * E_sun,h * beam * exp(-c * z(s) / mu_w)
        ///   L_ss = integral_0^d exp(-c s) J(s) ds
        ///       = b * p_HG * E_sun,h * beam * exp(-c z0 / mu_w) * (1 - exp(-k d)) / k
        ///   k = c * (1 + depthRate / mu_w), depthRate = -viewDirInWater.y.
        /// Upward paths are clipped at the surface (z >= 0) so the integral is bounded.
        /// Returns the raw physical term (no QSS weight / calibration); WaterPathRadiance
        /// applies SingleScatterQssWeight * TransportCalibration once.
        /// </summary>
        public static float3 SingleScatterSun(float3 absorption, float3 scattering,
            float3 sunRadiance, float3 sunDir, float3 viewDirInWater,
            float depthStartM, float pathM, float sunVis, float phaseG)
        {
            float mu = math.saturate(sunDir.y);
            float L = math.max(pathM, 0f);
            float3 zero = new float3(0f);
            if (!(mu > 0f) || !(L > 0f)) return zero;
            float3 viewDir = math.normalize(viewDirInWater + new float3(0f, -1e-7f, 0f));
            float depthRate = -viewDir.y;
            float z0 = math.max(depthStartM, 0f);
            // An upward path cannot continue past the surface (depth < 0); clip at z = 0.
            if (depthRate < 0f) L = math.min(L, z0 / math.max(-depthRate, 1e-4f));
            if (!(L > 0f)) return zero;
            float3 c = Extinction(absorption, scattering);
            float3 b = math.max(scattering, new float3(0f));
            float muW = math.max(SunRefractedCosine(sunDir), 0.05f);
            float beam = SunBeamCompression(sunDir);
            // E_sun,h = sunRadiance * mu_air * (1 - R_sun) * sunVis (irradiance on a
            // horizontal plane just below the surface; beam compression applied below).
            float3 E0 = math.max(sunRadiance, new float3(0f)) *
                (mu * SunTransmission(sunDir) * math.saturate(sunVis));
            float3 kExt = c * (new float3(1f) + new float3(depthRate / muW));
            float3 absK = math.max(math.max(kExt, -kExt), new float3(1e-5f));
            float3 signK = new float3(math.sign(kExt.x), math.sign(kExt.y), math.sign(kExt.z));
            float3 attStart = math.exp(-c * (z0 / muW));
            // attStart * (1 - exp(-k L)) / k, written so both exponentials are <= 0
            // (attEnd = attStart * exp(-k L); for k < 0 an upward path clipped at the
            // surface keeps the combined exponent bounded). Near k = 0 use the limit
            // attStart * L to avoid 0/0 cancellation.
            float3 attEnd = math.exp(-c * (z0 / muW) - kExt * L);
            float3 genIntegral = signK * (attStart - attEnd) / absK;
            float3 smallIntegral = attStart * L;
            float3 kL = absK * L;
            float3 blendK = math.clamp(kL / 0.01f, new float3(0f), new float3(1f));
            float3 integral = math.lerp(smallIntegral, genIntegral, blendK);
            float4 lw4 = SnellAirToWater(-sunDir, new float3(0f, 1f, 0f));
            float3 lw = lw4.w > 0.5f ? lw4.xyz : -sunDir;
            float cosTheta = math.clamp(math.dot(lw, -viewDir), -1f, 1f);
            float phase = HenyeyGreenstein(cosTheta, phaseG);
            float3 ss = b * (phase * E0) * beam * integral;
            if (!(math.abs(ss.x) < 1e30f) || !(math.abs(ss.y) < 1e30f) || !(math.abs(ss.z) < 1e30f))
                return zero;
            return math.max(ss, new float3(0f));
        }

        /// <summary>
        /// F5 physical in-water path radiance (in-water units, no n^2 / exit Fresnel):
        ///   L(d) = (1 - exp(-K_d d)) * L_deep(z_start)
        ///        + TransportCalibration * SingleScatterQssWeight * SS_direct_sun(z_start, viewDir, d)
        ///        + exp(-c d) * L_bg
        /// with K_d = a + b_b, L_deep(z_start) = TransportCalibration * R_inf *
        /// E_d(z_start) / pi, and the direct-sun term from SingleScatterSun (refracted
        /// sun cosine + beam compression + HG phase). d = 0 returns the background
        /// exactly; d -&gt; infinity returns the calibrated asymptotic deep plus the
        /// (weighted) single scatter. The background transmittance is physical and is
        /// never multiplied by the calibration scalar. viewDirInWater is the camera
        /// ray direction inside the water; startDepthM is the depth of the path start
        /// (0 at the surface for above-water/refracted/TIR paths, camera depth for
        /// underwater camera paths). skyIrradiance is the raw cloud-inclusive LUT;
        /// sunVis/skyVis are the F3 visibilities. NaN-safe: non-finite input is clamped.
        /// </summary>
        public static float3 WaterPathRadiance(float3 absorption, float3 scattering,
            float3 sunRadiance, float3 sunDir, float3 skyIrradiance,
            float sunVis, float skyVis, float depthStartM, float3 viewDirInWater,
            float pathM, float3 backgroundRadiance)
        {
            float L = math.max(pathM, 0f);
            float3 T = Transmittance(absorption, scattering, L);
            float3 bg = math.max(backgroundRadiance, new float3(0f)) * T;
            if (!(L > 0f)) return bg;
            float z0 = math.max(depthStartM, 0f);
            float3 deep = PhysicalDeepRadianceAtDepth(absorption, scattering,
                sunRadiance, sunDir, skyIrradiance, sunVis, skyVis, z0);
            float3 Kd = DiffuseKd(absorption, scattering);
            float3 asym = deep * (new float3(1f) - math.exp(-Kd * L));
            float3 ss = TransportCalibration * SingleScatterQssWeight *
                SingleScatterSun(absorption, scattering, sunRadiance, sunDir,
                    viewDirInWater, z0, L, sunVis, SingleScatterPhaseG);
            float3 result = asym + ss + bg;
            if (!(math.abs(result.x) < 1e30f) || !(math.abs(result.y) < 1e30f) ||
                !(math.abs(result.z) < 1e30f))
                return bg;
            return math.max(result, new float3(0f));
        }

        /// <summary>
        /// Ratio of underwater downwelling irradiance at an object's depth to the
        /// air-side downwelling irradiance. Multiplies an air-shaded pre-water object
        /// colour to approximate its underwater illumination (sun and sky are both
        /// attenuated by the overlying water column with the refracted sun cosine and
        /// K_d = a + b_b). skyIrradiance is the raw cloud-inclusive cosine-weighted LUT
        /// irradiance; sunRadiance is sunColor * sunIntensity. The air-side denominator
        /// is unoccluded (cloud/wave visibility is deliberately not applied twice to
        /// the air-shaded pre-water colour); callers pass sunVis=skyVis=1 for that
        /// reason. F2a may pass the surface wave visibilities to darken refracted
        /// objects under shadowed waves.
        /// </summary>
        public static float3 ObjectIlluminationRatio(float3 absorption, float3 scattering,
            float3 sunRadiance, float3 sunDir, float3 skyIrradiance,
            float sunVis, float skyVis, float depthM)
        {
            float mu = math.saturate(sunDir.y);
            float3 airDown = math.max(sunRadiance, new float3(0f)) * mu
                + math.max(skyIrradiance, new float3(0f));
            float3 waterDown = DownwellingIrradiance(absorption, scattering,
                sunRadiance, sunDir, skyIrradiance, sunVis, skyVis, depthM);
            return math.clamp(waterDown / math.max(airDown, new float3(1e-5f)),
                new float3(0f), new float3(1.5f));
        }

        /// <summary>
        /// Underwater-lit, path-attenuated radiance of a pre-water (air-shaded) object:
        /// preColor * illuminationRatio(depth) * exp(-c * cameraPath). In-scatter is
        /// added by the caller through WaterPathRadiance/MediumPathRadiance.
        /// </summary>
        public static float3 UnderwaterObjectRadiance(float3 preColor, float3 absorption, float3 scattering,
            float3 sunRadiance, float3 sunDir, float3 skyIrradiance,
            float sunVis, float skyVis, float depthM, float cameraPathM)
        {
            float3 ratio = ObjectIlluminationRatio(absorption, scattering,
                sunRadiance, sunDir, skyIrradiance, sunVis, skyVis, depthM);
            float3 T = Transmittance(absorption, scattering, cameraPathM);
            return math.max(preColor, new float3(0f)) * ratio * T;
        }
    }
}
