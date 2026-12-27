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
    /// Doc 12 — the three quality gear ratios for the procedural cloud stack.
    /// One place owns every tier knob; <see cref="RenderPipeline"/> reads it when
    /// choosing LUT sizes, the cloud trace scale and the shader uniforms.
    ///
    /// Medium is the validated default and reproduces the pre-doc-12 path exactly:
    /// res scale 1.0 (full-res TraceClouds/ResolveClouds), footprint bias 1.0,
    /// per-kind light cone taps (no cap), a 512x256 sky-view LUT, a 256x256 cloud
    /// shadow map and a per-frame LUT rebuild (cadence 1).
    ///
    /// Low trades measurable quality for speed: 2/3 view steps (the existing
    /// cloudQuality path), 1 cone tap, half-res trace, +50% footprint LOD bias
    /// (detail fades sooner), a 256x128 sky-view LUT, a 128x128 shadow map and a
    /// 2-frame LUT cadence.
    ///
    /// High spends the headroom on more view steps (the existing cloudQuality
    /// path) and -25% footprint LOD bias (detail held further). The doc's optional
    /// 1024x512 sky-view LUT and 512x512 shadow map were measured at +4.5 ms on
    /// clear-midday 1280x720 and are NOT shipped (doc: 'if cheap' / 'check cost').
    /// High keeps the Medium LUT sizes.
    ///
    /// The temporal count cap stays 16 / .90 on every tier: doc 08 measured .92/.93
    /// and found no lap gain. No cloud density cache is built (optional in doc 12).
    ///
    /// Clear-sky safety: the tier applies only when clouds are enabled and at least
    /// one layer is active. Clouds-off / no-layer always uses Medium exactly, so the
    /// cleared Hillaire sky stays byte-identical on every tier.
    /// </summary>
    public readonly record struct CloudQualityBudget(
        float ViewStepScale,
        int LightTapCap,
        float CloudResolutionScale,
        float LodBias,
        int SkyViewWidth,
        int SkyViewHeight,
        int CloudShadowMapSize,
        int LutCadence)
    {
        /// <summary>The validated default budget (pre-doc-12 path).</summary>
        public static CloudQualityBudget Medium => For(CloudSettings.CloudQuality.Medium);

        /// <summary>Maps the user-facing CloudQuality enum to its budget.</summary>
        public static CloudQualityBudget For(CloudSettings.CloudQuality quality) => quality switch
        {
            CloudSettings.CloudQuality.Low => new(2f / 3f, 1, 0.5f, 1.5f, 256, 128, 128, 2),
            CloudSettings.CloudQuality.Medium => new(1f, 0, 0.75f, 1f, 512, 256, 256, 1),
            CloudSettings.CloudQuality.High => new(1.5f, 0, 1f, 0.75f, 512, 256, 256, 1),
            _ => new(1f, 0, 0.75f, 1f, 512, 256, 256, 1),
        };
    }
}
