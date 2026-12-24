//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System.Runtime.InteropServices;

namespace DivisionEngine.Rendering.Atmosphere
{
    /// <summary>Shape family of one procedural cloud layer.</summary>
    public enum CloudLayerKind
    {
        Cumulus = 0,
        Stratocumulus = 1,
        Stratus = 2,
        Altocumulus = 3,
        Cirrus = 4,
        Cumulonimbus = 5,
    }

    /// <summary>
    /// One spherical altitude shell of clouds. Altitudes and scales are kilometres.
    /// The list is deliberately data-driven so a future orbital layer is just another
    /// shell rather than a second cloud renderer.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CloudLayerDTO
    {
        public int enabled;
        public int kind;
        public float coverage;
        public float density;
        public float baseAltitude;
        public float thickness;
        public float scale;
        public float detailScale;
        public float speed;
        public float seed;
        // Round-3 genera fields: wind-aligned stretch, detail erosion, domain-warp amplitude,
        // lighting softness (0 = hard cumulus, 1 = translucent ice), Medium view steps.
        public float anisotropy;
        public float erosion;
        public float warp;
        public float lighting;
        public int steps;
        public float anvil;
        // Round-4 weather hook: how strongly the global weather coverage map affects this
        // layer (0 = ignore weather, 1 = full). Reuses the reserved slot that used to be
        // `padding`, so the 68-byte layout is unchanged.
        public float weatherInfluence;
    }

    /// <summary>
    /// Default fair-weather layer stack used until the Environment layer editor is wired.
    /// Default active layer: Cumulus. Higher slots stay available but are disabled by default.
    /// </summary>
    public static class CloudLayerDefaults
    {
        public static CloudLayerDTO[] CreateLayerStack()
        {
            return
            [
                FromProfile(CloudLayerKind.Cumulus, enabled: true, seed: 1.7f),
                FromProfile(CloudLayerKind.Altocumulus, enabled: false, seed: 4.3f),
                FromProfile(CloudLayerKind.Cirrus, enabled: false, seed: 8.1f),
                FromProfile(CloudLayerKind.Stratus, enabled: false, seed: 12.4f),
            ];
        }

        /// <summary>
        /// Builds one layer from the shared kind profile. <c>enabled</c> and <c>seed</c> are
        /// deliberately caller-owned (they are not profile fields); anvil comes from the
        /// profile (0 for non-cumulonimbus, 1 for cumulonimbus) and weatherInfluence
        /// defaults to full.
        /// </summary>
        private static CloudLayerDTO FromProfile(CloudLayerKind kind, bool enabled, float seed)
        {
            CloudLayerProfile p = CloudKindProfiles.Get(kind);
            return new CloudLayerDTO
            {
                enabled = enabled ? 1 : 0,
                kind = (int)kind,
                coverage = p.coverage,
                density = p.density,
                baseAltitude = p.baseAltitude,
                thickness = p.thickness,
                scale = p.scale,
                detailScale = p.detailScale,
                speed = p.speed,
                seed = seed,
                anisotropy = p.anisotropy,
                erosion = p.erosion,
                warp = p.warp,
                lighting = p.lighting,
                steps = p.steps,
                anvil = p.anvil,
                weatherInfluence = 1f,
            };
        }
    }
}
