//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.Components.SDFs;
using DivisionEngine.MathUtilities;
using DivisionEngine.Projects.Assets;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace DivisionEngine.Serialization
{
    /// <summary>
    /// Handles deserialization for Division Engine objects.
    /// </summary>
    public static class Deserialize
    {
        /// <summary>
        /// Default serialization settings.
        /// </summary>
        private static JsonSerializerOptions DefaultDeserializationSettings => new JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new CurveJsonConverter() },
        };

        /// <summary>
        /// Deserializes json text to an object using default settings.
        /// </summary>
        /// <typeparam name="T">Type of object to return</typeparam>
        /// <param name="text">Text to deserialize</param>
        /// <returns>Deserialized object of type <typeparamref name="T"/></returns>
        public static T? Default<T>(string text) => JsonSerializer.Deserialize<T>(text, DefaultDeserializationSettings);

        /// <summary>
        /// OceanSettings fields that were removed when the Seascape generator, Gerstner sets,
        /// Detail Normals, foam advection, dispersive/Airy layer, Subsurface Scattering,
        /// Horizon Blend, the 2D wave-shadow march, the legacy water-optics toggle/second
/// deep colour, the separate opt-in foam state / foam distance cutoff and the
/// optional shore-depth switch were
        /// retired. Old worlds still contain these keys; ignore them silently instead of
        /// warning that the field is missing (the old state fade/drift values are migrated
        /// onto the unified Crest Foam fields below).
        /// </summary>
        private static readonly HashSet<string> RetiredOceanSettingsFields = new(StringComparer.Ordinal)
        {
            "oceanChop", "oceanWaveSource",
            "oceanGerstnerEnabled",
            "oceanGerstner0Amplitude", "oceanGerstner0WavelengthM", "oceanGerstner0DirectionDeg", "oceanGerstner0Steepness",
            "oceanGerstner0CenterX", "oceanGerstner0CenterZ", "oceanGerstner0RadiusM", "oceanGerstner0FeatherM",
            "oceanGerstner1Amplitude", "oceanGerstner1WavelengthM", "oceanGerstner1DirectionDeg", "oceanGerstner1Steepness",
            "oceanGerstner1CenterX", "oceanGerstner1CenterZ", "oceanGerstner1RadiusM", "oceanGerstner1FeatherM",
            "oceanGerstner2Amplitude", "oceanGerstner2WavelengthM", "oceanGerstner2DirectionDeg", "oceanGerstner2Steepness",
            "oceanGerstner2CenterX", "oceanGerstner2CenterZ", "oceanGerstner2RadiusM", "oceanGerstner2FeatherM",
            "oceanDetailStrength", "oceanDetailScale", "oceanDetailOctaves",
            "oceanFoamAdvectEnabled", "oceanFoamDecaySeconds", "oceanFoamDiffusion", "oceanFoamWindDrift",
            "oceanFoamOrbital", "oceanFoamDomainM", "oceanFoamInject",
            "oceanSimEnabled", "oceanSimDomainM", "oceanSimDepthM", "oceanSimAmplitudeM",
            "oceanSpectrumWaveShadow", "oceanSpectrumWaveAo",
            "oceanWaterOptics", "oceanWaterDeepColor",
            "oceanSss", "oceanSssCrestStartM", "oceanSssCrestSpanM", "oceanSssThicknessM", "oceanSssViewPower", "oceanSssGain",
            "oceanHorizonBlend", "oceanHorizonBlendStartM", "oceanHorizonBlendEndM",
            "oceanFoamState", "oceanFoamStateCoverage", "oceanFoamStateFadePerS",
            "oceanFoamStateStrength", "oceanFoamStateFlow", "oceanFoamMaxDistanceM",
            "oceanShoreDepth",
        };

        /// <summary>
        /// Old base-body water was oldDeep + (0, 0.045, 0.09) plus a blend toward the old
        /// optics deep colour. When a pre-unification world is loaded, map that body to the
        /// light-driven scatter colour once (the current body multiplies scatter by sun/sky
        /// light, so the old small values would otherwise read as near-black water).
        /// </summary>
        private const float LegacyWaterDeepScale = 3.5f;
        private const float LegacyBaseWaterLiftG = 0.045f;
        private const float LegacyBaseWaterLiftB = 0.09f;

        /// <summary>
        /// Deserializes component properties into an IComponent object.
        /// </summary>
        /// <param name="component">Deserialized component</param>
        /// <param name="properties">Properties to deserialize</param>
        public static void SetComponentProperties(IComponent component, Dictionary<string, string> properties)
        {
            Type componentType = component.GetType();
            bool isOceanSettings = component is OceanSettings;
            // New CloudSettings default to the current profile version; an old save that
            // has no cloudProfileVersion key must still look unmigrated to the load-time
            // migration (which is the only place the profile rewrite may run).
            if (component is CloudSettings legacyClouds &&
                !properties.ContainsKey(nameof(CloudSettings.cloudProfileVersion)))
            {
                legacyClouds.cloudProfileVersion = 0;
            }
            int retiredOceanFields = 0;
            float? legacyWaterOptics = null;
            float4? legacyWaterDeep = null;
            float? legacyFoamFade = null;
            float? legacyFoamDrift = null;
            bool hasOceanOpticsVersion = properties.ContainsKey(nameof(OceanSettings.oceanOpticsVersion));

            // Worlds saved before anti-aliasing became three independent toggles store a
            // single Camera.AntiAliasingMode under "antiAliasing". Map it onto the
            // toggles, but only when the save has no per-system keys of its own.
            bool hasPerSystemAa = properties.ContainsKey("enableFxaa") ||
                                  properties.ContainsKey("enableCtss") ||
                                  properties.ContainsKey("enableSmaa") ||
                                  properties.ContainsKey("enableTaa");

            foreach (var kvp in properties)
            {
                if (isOceanSettings && RetiredOceanSettingsFields.Contains(kvp.Key))
                {
                    retiredOceanFields++;
                    // Retired fields stay ignored as active settings, but preserve the old
                    // optics values for the one-time deep-scatter migration below.
                    if (kvp.Key == "oceanWaterOptics" &&
                        float.TryParse(kvp.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float legacyWeight))
                    {
                        legacyWaterOptics = legacyWeight;
                    }
                    else if (kvp.Key == "oceanWaterDeepColor")
                    {
                        try
                        {
                            if (ParsePropertyValue(kvp.Value, typeof(float4)) is float4 legacyDeep)
                                legacyWaterDeep = legacyDeep;
                        }
                        catch
                        {
                            // Malformed legacy colour: fall back to the regular base-body migration.
                        }
                    }
                    else if (kvp.Key == "oceanFoamStateFadePerS" &&
                        float.TryParse(kvp.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float legacyFade))
                    {
                        legacyFoamFade = legacyFade;
                    }
                    else if (kvp.Key == "oceanFoamStateFlow" &&
                        float.TryParse(kvp.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float legacyFlow))
                    {
                        legacyFoamDrift = legacyFlow;
                    }
                    continue;
                }

                if (!hasPerSystemAa && component is Camera camera && kvp.Key == "antiAliasing")
                {
                    if (Enum.TryParse(kvp.Value, out Camera.AntiAliasingMode mode))
                        camera.antiAliasing = mode;
                    else
                        Debug.Warning($"Failed to parse legacy camera anti-aliasing mode '{kvp.Value}'");
                    continue;
                }

                // Terrain sampling is bilinear-only now. Older worlds may still carry the
                // retired per-component interpolation setting; ignore it so they load cleanly.
                if (component is SDFTerrain && kvp.Key == "interpolation")
                    continue;

                FieldInfo? field = componentType.GetField(kvp.Key,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (field == null)
                {
                    Debug.Warning($"Field {kvp.Key} not found in {componentType.Name}");
                    continue;
                }

                // Skip fields that shouldn't be deserialized
                if (!ShouldDeserializeField(field)) continue;

                try
                {
                    object? value = ParsePropertyValue(kvp.Value, field.FieldType);
                    if (value != null) field.SetValue(component, value);
                }
                catch (Exception ex)
                {
                    Debug.Error($"Failed to set field {kvp.Key}", ex);
                }
            }

            if (retiredOceanFields > 0)
                Debug.Info($"OceanSettings: ignored {retiredOceanFields} retired field(s) from an older world");

            // Persistent foam is now part of the main Crest Foam path. An old world that
            // saved a custom fade/flow for the retired opt-in state keeps those values.
            // Both fields were present in every old OceanSettings, so only overwrite when
            // the key was actually parsed; new saves simply keep the new defaults.
            if (isOceanSettings && component is OceanSettings foamSettings)
            {
                if (legacyFoamFade.HasValue) foamSettings.oceanFoamFadePerS = legacyFoamFade.Value;
                if (legacyFoamDrift.HasValue) foamSettings.oceanFoamDrift = legacyFoamDrift.Value;
            }

            // Beer-Lambert is now the only water body and the old water-optics toggle is
            // gone. Migrate pre-unification saves once: an optics-enabled save keeps its
            // authored scatter colour (oceanWaterDeepColor), a base-body save is lifted into
            // the equivalent light-driven scatter range. New saves carry oceanOpticsVersion=1
            // and are never remapped.
            if (isOceanSettings && component is OceanSettings oceanSettings &&
                (!hasOceanOpticsVersion || oceanSettings.oceanOpticsVersion < 1))
            {
                if (legacyWaterOptics.HasValue && legacyWaterOptics.Value >= 0.5f && legacyWaterDeep.HasValue)
                {
                    oceanSettings.oceanDeepColor = new float4(
                        legacyWaterDeep.Value.x, legacyWaterDeep.Value.y, legacyWaterDeep.Value.z, 1f);
                }
                else
                {
                    float4 old = oceanSettings.oceanDeepColor;
                    oceanSettings.oceanDeepColor = new float4(
                        old.x * LegacyWaterDeepScale,
                        (old.y + LegacyBaseWaterLiftG) * LegacyWaterDeepScale,
                        (old.z + LegacyBaseWaterLiftB) * LegacyWaterDeepScale,
                        1f);
                }
                oceanSettings.oceanOpticsVersion = 1;
                Debug.Info("OceanSettings: migrated legacy water body colour for always-on Beer-Lambert optics");
            }
        }

        /// <summary>
        /// Parses a serialized float with the invariant culture, matching
        /// <see cref="Serialize"/>. Culture-sensitive parsing here would misread saved
        /// vectors on machines whose decimal separator is not '.'.
        /// </summary>
        private static float ParseFloat(string value) =>
            float.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);

        /// <summary>
        /// Splits a saved two-component vector. Accepts both the "(x,y)" form written
        /// by <see cref="Serialize"/> and the type-prefixed "int2(x, y)" form that older
        /// builds produced via <c>ToString()</c> for vector types without a converter.
        /// </summary>
        private static string[]? SplitVectorComponents(string value, int expectedCount)
        {
            int open = value.IndexOf('(');
            int close = value.LastIndexOf(')');
            string trimmed = open >= 0 && close > open ? value[(open + 1)..close] : value;
            string[] parts = trimmed.Split(',');
            return parts.Length == expectedCount ? parts : null;
        }

        /// <summary>
        /// Parses a property value stored for a component type.
        /// </summary>
        /// <param name="value">Serialized property value</param>
        /// <param name="targetType">Target type to deserialize to</param>
        /// <returns>Deserialized object value</returns>
        private static object? ParsePropertyValue(string value, Type targetType)
        {
            if (value == "null") return null;

            // Handle custom types
            if (targetType == typeof(AssetRef) || 
                (targetType.IsGenericType && targetType.GetGenericTypeDefinition() == typeof(AssetRef<>)))
            {
                // Try to parse as new format "AssetRef:guid:type"
                if (value.StartsWith("(AssetRef:"))
                {
                    string[] parts = value[1..(value.Length - 1)].Split(':');
                    if (parts.Length >= 2)
                    {
                        string id = parts[1];
                        if (int.TryParse(parts[2], out int typeValue)) // Safely parse the enum value
                        {
                            AssetType expectedType = (AssetType)typeValue;

                            // Create instance based on type
                            if (targetType.IsGenericType) return Activator.CreateInstance(targetType, id); // For generic AssetRef<T>
                            else return Activator.CreateInstance(targetType, id, expectedType); // For non-generic AssetRef
                        }
                    }

                    // If parsing fails, log warning and return empty
                    Debug.Warning($"Failed to parse AssetRef format: {value}");
                }

                // Try to parse as raw ID (for backward compatibility with old saves)
                if (!string.IsNullOrEmpty(value) && !value.Contains('(') && !value.Contains(','))
                {
                    if (targetType.IsGenericType) return Activator.CreateInstance(targetType, value);
                    else return Activator.CreateInstance(targetType, value, AssetType.None);
                }

                // Return empty AssetRef as fallback
                if (targetType.IsGenericType) return Activator.CreateInstance(targetType, string.Empty);
                else return new AssetRef("", AssetType.None);
            }
            else if (targetType == typeof(float2))
            {
                // Parse format: "(1,2)"
                string trimmed = value.Trim('(', ')');
                string[] parts = trimmed.Split(',');
                if (parts.Length == 2)
                {
                    return new float2(
                        ParseFloat(parts[0]),
                        ParseFloat(parts[1])
                    );
                }
            }
            else if (targetType == typeof(int2))
            {
                string[]? parts = SplitVectorComponents(value, 2);
                if (parts != null)
                {
                    return new int2(
                        int.Parse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture),
                        int.Parse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture));
                }
            }
            else if (targetType == typeof(uint2))
            {
                string[]? parts = SplitVectorComponents(value, 2);
                if (parts != null)
                {
                    return new uint2(
                        uint.Parse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture),
                        uint.Parse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture));
                }
            }
            else if (targetType == typeof(half2))
            {
                string[]? parts = SplitVectorComponents(value, 2);
                if (parts != null)
                {
                    return new half2(
                        ParseFloat(parts[0]),
                        ParseFloat(parts[1]));
                }
            }
            else if (targetType == typeof(double2))
            {
                string[]? parts = SplitVectorComponents(value, 2);
                if (parts != null)
                {
                    return new double2(
                        double.Parse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture),
                        double.Parse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture));
                }
            }
            else if (targetType == typeof(float3))
            {
                // Parse format: "(1,2,3)"
                string trimmed = value.Trim('(', ')');
                string[] parts = trimmed.Split(',');
                if (parts.Length == 3)
                {
                    return new float3(
                        ParseFloat(parts[0]),
                        ParseFloat(parts[1]),
                        ParseFloat(parts[2])
                    );
                }
            }
            else if (targetType == typeof(float4))
            {
                // Parse format: "(1,2,3,4)"
                string trimmed = value.Trim('(', ')');
                string[] parts = trimmed.Split(',');
                if (parts.Length == 4)
                {
                    return new float4(
                        ParseFloat(parts[0]),
                        ParseFloat(parts[1]),
                        ParseFloat(parts[2]),
                        ParseFloat(parts[3])
                    );
                }
            }
            else if (targetType == typeof(float4x4))
            {
                // Parse format: "(1,0,0,0,0,1,0,0,0,0,1,0,0,0,-7,1)"
                string trimmed = value.Trim('(', ')');
                string[] parts = trimmed.Split(',');
                if (parts.Length == 16)
                {
                    return new float4x4(
                        ParseFloat(parts[0]), ParseFloat(parts[1]), ParseFloat(parts[2]), ParseFloat(parts[3]),
                        ParseFloat(parts[4]), ParseFloat(parts[5]), ParseFloat(parts[6]), ParseFloat(parts[7]),
                        ParseFloat(parts[8]), ParseFloat(parts[9]), ParseFloat(parts[10]), ParseFloat(parts[11]),
                        ParseFloat(parts[12]), ParseFloat(parts[13]), ParseFloat(parts[14]), ParseFloat(parts[15])
                    );
                }
            }
            else if (targetType == typeof(Curve))
            {
                // Handles the compact "(Curve:...)" format written by Serialize. Older
                // save files cannot contain curve fields, so a parse failure is just a
                // malformed value; fall back to an empty curve instead of dropping the field.
                if (Curve.TryParse(value, out Curve? curve) && curve != null) return curve;
                Debug.Warning($"Failed to parse curve value: {value}");
                return new Curve();
            }
            else if (targetType == typeof(string))
            {
                // Remove quotes if still present
                if (value.StartsWith('"') && value.EndsWith('"')) return value.Trim('"');
                return value;
            }
            else if (targetType == typeof(bool)) return bool.Parse(value);
            else if (targetType == typeof(float)) return ParseFloat(value);
            else if (targetType == typeof(int)) return int.Parse(value);
            else if (targetType == typeof(uint)) return uint.Parse(value);
            else if (targetType.IsEnum)
            {
                return Enum.Parse(targetType, value);
            }

            Debug.Warning($"Unhandled property parse type: {targetType.Name}");
            return null;
        }

        /// <summary>
        /// Determines if a field should be deserialized.
        /// </summary>
        /// <param name="field">Field to check</param>
        /// <returns>True if the field should be deserialized</returns>
        private static bool ShouldDeserializeField(FieldInfo field)
        {
            if ((field.IsLiteral && !field.IsInitOnly) ||  // skip constants
                field.IsStatic || // skip static
                (field.IsInitOnly && !field.IsLiteral) || // skip readonly fields
                field.GetCustomAttribute<NonSerializedAttribute>() != null || // skip nonserialized
                field.GetCustomAttribute<CompilerGeneratedAttribute>() != null) return false; // skip hide in editor
            return true;
        }
    }
}
