//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;

namespace DivisionEngine.Rendering.Atmosphere
{
    /// <summary>
    /// Per-tier quality settings for the procedural cloud stack: LUT sizes, trace
    /// resolution scale, footprint LOD bias, light-cone tap cap and LUT cadence.
    /// One place owns every tier knob; <see cref="RenderPipeline"/> reads it when
    /// choosing LUT sizes, the cloud trace scale and the shader uniforms.
    ///
    /// Medium is the default: trace resolution scale 0.75, per-kind light cone taps
    /// (no cap), footprint LOD bias 1.0, a 512x256 sky-view LUT, a 256x256 cloud shadow
    /// map and a per-frame LUT rebuild.
    ///
    /// Low trades quality for speed: half-res trace (0.5), 2/3 view steps, 1 light cone
    /// tap, +50% footprint LOD bias (detail fades sooner), a 256x128 sky-view LUT, a
    /// 128x128 shadow map and a 2-frame LUT cadence.
    ///
    /// High spends the headroom on full-resolution trace, 1.5x view steps and -25%
    /// footprint LOD bias (detail held further), keeping the Medium LUT sizes and
    /// per-frame cadence. Larger optional LUT sizes were measured at +4.5 ms on a
    /// 1280x720 clear-midday view and are not shipped.
    ///
    /// The temporal count cap stays 16 / 0.90 on every tier: higher caps gave no extra
    /// temporal convergence. No cloud density cache is built.
    ///
    /// Clear-sky safety: the tier applies only when clouds are enabled and at least one
    /// layer is active. Clouds-off or no active layer always uses Medium exactly, so the
    /// clear sky stays byte-identical on every tier.
    /// </summary>
    public readonly record struct CloudQualityBudget(
        int LightTapCap,
        float CloudResolutionScale,
        float LodBias,
        int SkyViewWidth,
        int SkyViewHeight,
        int CloudShadowMapSize,
        int LutCadence)
    {
        /// <summary>The default budget.</summary>
        public static CloudQualityBudget Medium => For(CloudSettings.CloudQuality.Medium);

        /// <summary>Maps the user-facing CloudQuality enum to its budget.</summary>
        public static CloudQualityBudget For(CloudSettings.CloudQuality quality) => quality switch
        {
            CloudSettings.CloudQuality.Low => new(1, 0.5f, 1.5f, 256, 128, 128, 2),
            CloudSettings.CloudQuality.Medium => new(0, 0.75f, 1f, 512, 256, 256, 1),
            CloudSettings.CloudQuality.High => new(0, 1f, 0.75f, 512, 256, 256, 1),
            _ => new(0, 0.75f, 1f, 512, 256, 256, 1),
        };
    }
}
