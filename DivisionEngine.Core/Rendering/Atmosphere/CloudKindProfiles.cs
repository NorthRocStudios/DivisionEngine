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
    /// Profile-owned field values for one cloud genus: the natural altitude, thickness, scale,
    /// coverage, density and the round-3 generator tuning (wind-aligned anisotropy, detail
    /// erosion, domain-warp amplitude, lighting softness and Medium view-step budget), plus
    /// the cumulonimbus anvil strength.
    /// <c>enabled</c> and <c>seed</c> are deliberately not part of a profile: switching kind
    /// must not skin an existing layer's identity or visibility.
    /// </summary>
    public readonly struct CloudLayerProfile
    {
        public readonly float coverage;
        public readonly float density;
        public readonly float baseAltitude;
        public readonly float thickness;
        public readonly float scale;
        public readonly float detailScale;
        public readonly float speed;
        public readonly float anisotropy;
        public readonly float erosion;
        public readonly float warp;
        public readonly float lighting;
        public readonly int steps;
        public readonly float anvil;

        public CloudLayerProfile(float coverage, float density, float baseAltitude, float thickness,
            float scale, float detailScale, float speed, float anisotropy, float erosion, float warp,
            float lighting, int steps, float anvil)
        {
            this.coverage = coverage;
            this.density = density;
            this.baseAltitude = baseAltitude;
            this.thickness = thickness;
            this.scale = scale;
            this.detailScale = detailScale;
            this.speed = speed;
            this.anisotropy = anisotropy;
            this.erosion = erosion;
            this.warp = warp;
            this.lighting = lighting;
            this.steps = steps;
            this.anvil = anvil;
        }
    }

    /// <summary>
    /// One companion field edit produced by a cloud kind change: the field's value before the
    /// kind switch and the value its profile supplies afterwards. Used by the editor's single
    /// undoable kind-change command.
    /// </summary>
    public readonly struct CloudFieldEdit
    {
        public readonly string name;
        public readonly object? oldValue;
        public readonly object? newValue;

        public CloudFieldEdit(string name, object? oldValue, object? newValue)
        {
            this.name = name;
            this.oldValue = oldValue;
            this.newValue = newValue;
        }
    }

    /// <summary>
    /// Single source of truth for the cloud genera profiles (cloud-genera-design.md §4.1).
    /// Every caller that resets a layer to its kind defaults - the editor kind change, the CLI
    /// kind pre-pass, sky presets and old-world migration - reads this same table.
    /// </summary>
    public static class CloudKindProfiles
    {
        /// <summary>Current <see cref="CloudSettings.cloudProfileVersion"/> after migration.</summary>
        public const int CurrentVersion = 1;

        /// <summary>The default slot kinds: 0 Cumulus, 1 Altocumulus, 2 Cirrus, 3 Stratus.</summary>
        public static readonly CloudLayerKind[] DefaultKinds =
        [
            CloudLayerKind.Cumulus,
            CloudLayerKind.Altocumulus,
            CloudLayerKind.Cirrus,
            CloudLayerKind.Stratus,
        ];

        // The kind profiles. Order matches the CloudLayerProfile constructor:
        // coverage, density, baseAltitude, thickness, scale, detailScale, speed,
        // anisotropy, erosion, warp, lighting, steps, anvil.
        private static readonly CloudLayerProfile CumulusProfile = new(
            0.50f, 0.60f, 1.5f, 2.0f, 12f, 2.0f, 1.00f, 1.0f, 0.65f, 0.17f, 0.00f, 36, 0f);
        // Stratocumulus defaults: user editor tweak (2026-12-24 14:56): coverage .92, density .95,
        // base 3.7 km, thickness 1.0, scale 15, detail 1.26, speed 2.80, aniso 1.0, erosion .32,
        // warp .18, lighting .40, steps 20, anvil 0.
        private static readonly CloudLayerProfile StratocumulusProfile = new(
            0.92f, 0.95f, 3.7f, 1.0f, 15f, 1.26f, 2.80f, 1.0f, 0.32f, 0.18f, 0.40f, 20, 0f);
        private static readonly CloudLayerProfile StratusProfile = new(
            0.69f, 0.75f, 0.6f, 0.45f, 40f, 4.0f, 0.60f, 1.0f, 0.15f, 0.08f, 0.60f, 12, 0f);
        // Altocumulus defaults: user editor tweak (2026-12-24 14:39): coverage .60, density .65,
        // base 3.61 km, thickness .55, scale 6, detail 1, speed .55, aniso 1.6, erosion .30,
        // warp .05, lighting .28, steps 14, anvil 0.
        private static readonly CloudLayerProfile AltocumulusProfile = new(
            0.60f, 0.65f, 3.61f, 0.55f, 6f, 1.0f, 0.55f, 1.6f, 0.30f, 0.05f, 0.28f, 14, 0f);
        // Cirrus defaults: user editor tweak (2026-12-24 16:00): coverage .64, density .05,
        // base 8 km, thickness .5, scale 90, detail 8, speed .30, aniso 6, erosion .30,
        // warp .80, lighting 1.0, steps 6, anvil 0.
        private static readonly CloudLayerProfile CirrusProfile = new(
            0.64f, 0.05f, 8.0f, 0.5f, 90f, 8.0f, 0.30f, 6.0f, 0.30f, 0.80f, 1.00f, 6, 0f);
        // Doc 13: a thunderstorm tower. Profile values are the user's editor tweak (2026-12-24):
        // 6 km deep (base 1.0 km), 44.48 km base scale, detail 5, erosion .62, warp .10,
        // wind stretch 1 (round towers), lighting .05, 44 Medium steps, full-strength anvil (1.0),
        // coverage .36, density .55.
        private static readonly CloudLayerProfile CumulonimbusProfile = new(
            0.36f, 0.55f, 1.0f, 6.0f, 44.48f, 5.0f, 0.75f, 1.0f, 0.62f, 0.10f, 0.05f, 44, 1.0f);

        /// <summary>Returns the profile for <paramref name="kind"/>; unknown values fall back to Cumulus.</summary>
        public static CloudLayerProfile Get(CloudLayerKind kind) => kind switch
        {
            CloudLayerKind.Cumulus => CumulusProfile,
            CloudLayerKind.Stratocumulus => StratocumulusProfile,
            CloudLayerKind.Stratus => StratusProfile,
            CloudLayerKind.Altocumulus => AltocumulusProfile,
            CloudLayerKind.Cirrus => CirrusProfile,
            CloudLayerKind.Cumulonimbus => CumulonimbusProfile,
            _ => CumulusProfile,
        };

        /// <summary>Reads the kind currently selected in slot <paramref name="layer"/> (0..3).</summary>
        public static CloudLayerKind GetKind(CloudSettings clouds, int layer) => layer switch
        {
            0 => clouds.cloud0Kind,
            1 => clouds.cloud1Kind,
            2 => clouds.cloud2Kind,
            3 => clouds.cloud3Kind,
            _ => throw new ArgumentOutOfRangeException(nameof(layer)),
        };

        /// <summary>Applies the profile of the kind already stored in slot <paramref name="layer"/>.</summary>
        public static void Apply(CloudSettings clouds, int layer)
            => Apply(clouds, layer, GetKind(clouds, layer));

        /// <summary>
        /// Sets slot <paramref name="layer"/> to <paramref name="kind"/> and writes all thirteen
        /// profile-owned fields (including the anvil strength). Never touches enabled or seed.
        /// </summary>
        public static void Apply(CloudSettings clouds, int layer, CloudLayerKind kind)
        {
            ArgumentNullException.ThrowIfNull(clouds);
            CloudLayerProfile p = Get(kind);
            switch (layer)
            {
                case 0:
                    clouds.cloud0Kind = kind;
                    clouds.cloud0Coverage = p.coverage;
                    clouds.cloud0Density = p.density;
                    clouds.cloud0BaseAltitude = p.baseAltitude;
                    clouds.cloud0Thickness = p.thickness;
                    clouds.cloud0Scale = p.scale;
                    clouds.cloud0DetailScale = p.detailScale;
                    clouds.cloud0Speed = p.speed;
                    clouds.cloud0Anisotropy = p.anisotropy;
                    clouds.cloud0Erosion = p.erosion;
                    clouds.cloud0Warp = p.warp;
                    clouds.cloud0Lighting = p.lighting;
                    clouds.cloud0Steps = p.steps;
                    clouds.cloud0Anvil = p.anvil;
                    break;
                case 1:
                    clouds.cloud1Kind = kind;
                    clouds.cloud1Coverage = p.coverage;
                    clouds.cloud1Density = p.density;
                    clouds.cloud1BaseAltitude = p.baseAltitude;
                    clouds.cloud1Thickness = p.thickness;
                    clouds.cloud1Scale = p.scale;
                    clouds.cloud1DetailScale = p.detailScale;
                    clouds.cloud1Speed = p.speed;
                    clouds.cloud1Anisotropy = p.anisotropy;
                    clouds.cloud1Erosion = p.erosion;
                    clouds.cloud1Warp = p.warp;
                    clouds.cloud1Lighting = p.lighting;
                    clouds.cloud1Steps = p.steps;
                    clouds.cloud1Anvil = p.anvil;
                    break;
                case 2:
                    clouds.cloud2Kind = kind;
                    clouds.cloud2Coverage = p.coverage;
                    clouds.cloud2Density = p.density;
                    clouds.cloud2BaseAltitude = p.baseAltitude;
                    clouds.cloud2Thickness = p.thickness;
                    clouds.cloud2Scale = p.scale;
                    clouds.cloud2DetailScale = p.detailScale;
                    clouds.cloud2Speed = p.speed;
                    clouds.cloud2Anisotropy = p.anisotropy;
                    clouds.cloud2Erosion = p.erosion;
                    clouds.cloud2Warp = p.warp;
                    clouds.cloud2Lighting = p.lighting;
                    clouds.cloud2Steps = p.steps;
                    clouds.cloud2Anvil = p.anvil;
                    break;
                case 3:
                    clouds.cloud3Kind = kind;
                    clouds.cloud3Coverage = p.coverage;
                    clouds.cloud3Density = p.density;
                    clouds.cloud3BaseAltitude = p.baseAltitude;
                    clouds.cloud3Thickness = p.thickness;
                    clouds.cloud3Scale = p.scale;
                    clouds.cloud3DetailScale = p.detailScale;
                    clouds.cloud3Speed = p.speed;
                    clouds.cloud3Anisotropy = p.anisotropy;
                    clouds.cloud3Erosion = p.erosion;
                    clouds.cloud3Warp = p.warp;
                    clouds.cloud3Lighting = p.lighting;
                    clouds.cloud3Steps = p.steps;
                    clouds.cloud3Anvil = p.anvil;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(layer));
            }
        }

        /// <summary>
        /// Computes the companion edits for an editor kind change. <paramref name="fieldName"/>
        /// must be cloud0Kind..cloud3Kind and <paramref name="oldValue"/> / <paramref name="newValue"/>
        /// the old and new <see cref="CloudLayerKind"/> (the main field has already been written
        /// to <paramref name="clouds"/> when this is called, so the current values are the old
        /// ones). Returns false when this is not a kind change. The returned edits contain only
        /// fields whose value actually changes; an empty list is returned (with true) when the
        /// new profile equals the current values.
        /// </summary>
        public static bool TryGetKindChangeEdits(CloudSettings clouds, string fieldName,
            object? oldValue, object? newValue, out List<CloudFieldEdit> edits)
        {
            edits = [];
            if (clouds == null || !TryGetKindFieldLayer(fieldName, out int layer)) return false;
            if (oldValue is not CloudLayerKind oldKind || newValue is not CloudLayerKind newKind) return false;
            if (oldKind == newKind) return false;

            CloudLayerProfile p = Get(newKind);
            List<CloudFieldEdit> result = [];
            switch (layer)
            {
                case 0:
                    AddEdit(result, "cloud0", "Coverage", clouds.cloud0Coverage, p.coverage);
                    AddEdit(result, "cloud0", "Density", clouds.cloud0Density, p.density);
                    AddEdit(result, "cloud0", "BaseAltitude", clouds.cloud0BaseAltitude, p.baseAltitude);
                    AddEdit(result, "cloud0", "Thickness", clouds.cloud0Thickness, p.thickness);
                    AddEdit(result, "cloud0", "Scale", clouds.cloud0Scale, p.scale);
                    AddEdit(result, "cloud0", "DetailScale", clouds.cloud0DetailScale, p.detailScale);
                    AddEdit(result, "cloud0", "Speed", clouds.cloud0Speed, p.speed);
                    AddEdit(result, "cloud0", "Anisotropy", clouds.cloud0Anisotropy, p.anisotropy);
                    AddEdit(result, "cloud0", "Erosion", clouds.cloud0Erosion, p.erosion);
                    AddEdit(result, "cloud0", "Warp", clouds.cloud0Warp, p.warp);
                    AddEdit(result, "cloud0", "Lighting", clouds.cloud0Lighting, p.lighting);
                    AddEdit(result, "cloud0", "Steps", clouds.cloud0Steps, p.steps);
                    AddEdit(result, "cloud0", "Anvil", clouds.cloud0Anvil, p.anvil);
                    break;
                case 1:
                    AddEdit(result, "cloud1", "Coverage", clouds.cloud1Coverage, p.coverage);
                    AddEdit(result, "cloud1", "Density", clouds.cloud1Density, p.density);
                    AddEdit(result, "cloud1", "BaseAltitude", clouds.cloud1BaseAltitude, p.baseAltitude);
                    AddEdit(result, "cloud1", "Thickness", clouds.cloud1Thickness, p.thickness);
                    AddEdit(result, "cloud1", "Scale", clouds.cloud1Scale, p.scale);
                    AddEdit(result, "cloud1", "DetailScale", clouds.cloud1DetailScale, p.detailScale);
                    AddEdit(result, "cloud1", "Speed", clouds.cloud1Speed, p.speed);
                    AddEdit(result, "cloud1", "Anisotropy", clouds.cloud1Anisotropy, p.anisotropy);
                    AddEdit(result, "cloud1", "Erosion", clouds.cloud1Erosion, p.erosion);
                    AddEdit(result, "cloud1", "Warp", clouds.cloud1Warp, p.warp);
                    AddEdit(result, "cloud1", "Lighting", clouds.cloud1Lighting, p.lighting);
                    AddEdit(result, "cloud1", "Steps", clouds.cloud1Steps, p.steps);
                    AddEdit(result, "cloud1", "Anvil", clouds.cloud1Anvil, p.anvil);
                    break;
                case 2:
                    AddEdit(result, "cloud2", "Coverage", clouds.cloud2Coverage, p.coverage);
                    AddEdit(result, "cloud2", "Density", clouds.cloud2Density, p.density);
                    AddEdit(result, "cloud2", "BaseAltitude", clouds.cloud2BaseAltitude, p.baseAltitude);
                    AddEdit(result, "cloud2", "Thickness", clouds.cloud2Thickness, p.thickness);
                    AddEdit(result, "cloud2", "Scale", clouds.cloud2Scale, p.scale);
                    AddEdit(result, "cloud2", "DetailScale", clouds.cloud2DetailScale, p.detailScale);
                    AddEdit(result, "cloud2", "Speed", clouds.cloud2Speed, p.speed);
                    AddEdit(result, "cloud2", "Anisotropy", clouds.cloud2Anisotropy, p.anisotropy);
                    AddEdit(result, "cloud2", "Erosion", clouds.cloud2Erosion, p.erosion);
                    AddEdit(result, "cloud2", "Warp", clouds.cloud2Warp, p.warp);
                    AddEdit(result, "cloud2", "Lighting", clouds.cloud2Lighting, p.lighting);
                    AddEdit(result, "cloud2", "Steps", clouds.cloud2Steps, p.steps);
                    AddEdit(result, "cloud2", "Anvil", clouds.cloud2Anvil, p.anvil);
                    break;
                case 3:
                    AddEdit(result, "cloud3", "Coverage", clouds.cloud3Coverage, p.coverage);
                    AddEdit(result, "cloud3", "Density", clouds.cloud3Density, p.density);
                    AddEdit(result, "cloud3", "BaseAltitude", clouds.cloud3BaseAltitude, p.baseAltitude);
                    AddEdit(result, "cloud3", "Thickness", clouds.cloud3Thickness, p.thickness);
                    AddEdit(result, "cloud3", "Scale", clouds.cloud3Scale, p.scale);
                    AddEdit(result, "cloud3", "DetailScale", clouds.cloud3DetailScale, p.detailScale);
                    AddEdit(result, "cloud3", "Speed", clouds.cloud3Speed, p.speed);
                    AddEdit(result, "cloud3", "Anisotropy", clouds.cloud3Anisotropy, p.anisotropy);
                    AddEdit(result, "cloud3", "Erosion", clouds.cloud3Erosion, p.erosion);
                    AddEdit(result, "cloud3", "Warp", clouds.cloud3Warp, p.warp);
                    AddEdit(result, "cloud3", "Lighting", clouds.cloud3Lighting, p.lighting);
                    AddEdit(result, "cloud3", "Steps", clouds.cloud3Steps, p.steps);
                    AddEdit(result, "cloud3", "Anvil", clouds.cloud3Anvil, p.anvil);
                    break;
            }
            edits = result;
            return true;
        }

        /// <summary>
        /// One-time migration for worlds saved before kind profiles existed (profile version 0).
        /// Writes only the five new round-3 fields from the layer's current kind so a deliberately
        /// tuned altitude/thickness/scale/coverage/density is not thrown away; then marks the
        /// stack version 1. Called before the DTO is built and from the CLI option pass.
        /// </summary>
        public static void EnsureMigrated(CloudSettings clouds)
        {
            if (clouds == null || clouds.cloudProfileVersion >= CurrentVersion) return;

            CloudLayerProfile p0 = Get(clouds.cloud0Kind);
            clouds.cloud0Anisotropy = p0.anisotropy;
            clouds.cloud0Erosion = p0.erosion;
            clouds.cloud0Warp = p0.warp;
            clouds.cloud0Lighting = p0.lighting;
            clouds.cloud0Steps = p0.steps;

            CloudLayerProfile p1 = Get(clouds.cloud1Kind);
            clouds.cloud1Anisotropy = p1.anisotropy;
            clouds.cloud1Erosion = p1.erosion;
            clouds.cloud1Warp = p1.warp;
            clouds.cloud1Lighting = p1.lighting;
            clouds.cloud1Steps = p1.steps;

            CloudLayerProfile p2 = Get(clouds.cloud2Kind);
            clouds.cloud2Anisotropy = p2.anisotropy;
            clouds.cloud2Erosion = p2.erosion;
            clouds.cloud2Warp = p2.warp;
            clouds.cloud2Lighting = p2.lighting;
            clouds.cloud2Steps = p2.steps;

            CloudLayerProfile p3 = Get(clouds.cloud3Kind);
            clouds.cloud3Anisotropy = p3.anisotropy;
            clouds.cloud3Erosion = p3.erosion;
            clouds.cloud3Warp = p3.warp;
            clouds.cloud3Lighting = p3.lighting;
            clouds.cloud3Steps = p3.steps;

            clouds.cloudProfileVersion = CurrentVersion;
        }

        private static void AddEdit(List<CloudFieldEdit> edits, string prefix, string suffix,
            object? oldValue, object? newValue)
        {
            if (!Equals(oldValue, newValue))
                edits.Add(new CloudFieldEdit(prefix + suffix, oldValue, newValue));
        }

        private static bool TryGetKindFieldLayer(string fieldName, out int layer)
        {
            layer = -1;
            if (string.IsNullOrEmpty(fieldName) || fieldName.Length != 10) return false;
            if (!fieldName.StartsWith("cloud", StringComparison.Ordinal) ||
                !fieldName.EndsWith("Kind", StringComparison.Ordinal)) return false;
            char digit = fieldName[5];
            if (digit < '0' || digit > '3') return false;
            layer = digit - '0';
            return true;
        }
    }
}
