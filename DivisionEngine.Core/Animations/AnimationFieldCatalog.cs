//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components.FieldAttributes;
using DivisionEngine.MathLib;
using DivisionEngine.Projects.Scripting;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.RegularExpressions;
using Math = System.Math;

namespace DivisionEngine.Animations
{
    /// <summary>
    /// One component field the animation system can key, with everything needed to label it
    /// in the editor and to read/write its value on a live component.
    /// </summary>
    /// <remarks>
    /// The catalog resolves the field's shape once and caches it: a property editor and the
    /// animation binder then share one definition of what "Transform.position" means,
    /// including how many channels it owns and what units its rotation channels use.
    /// </remarks>
    public sealed class AnimatableField
    {
        /// <summary>One axis of the field: index, short label and full row label.</summary>
        /// <param name="Index">Component index inside the field.</param>
        /// <param name="Name">Short label such as "X".</param>
        /// <param name="DisplayName">Full dope sheet label such as "Position X".</param>
        public readonly record struct ChannelInfo(int Index, string Name, string DisplayName);

        internal AnimatableField(FieldInfo field, AnimationValueKind kind,
            IReadOnlyList<ChannelInfo> channels, string? enumTypeName, bool degrees, bool showAlpha)
        {
            Field = field;
            ComponentType = field.DeclaringType ?? typeof(IComponent);
            ComponentDisplayName = AnimationFieldCatalog.GetComponentDisplayName(ComponentType);
            DisplayName = AnimationFieldCatalog.GetFieldDisplayName(field);
            Kind = kind;
            Channels = channels;
            EnumTypeName = enumTypeName;
            Degrees = degrees;
            ShowAlpha = showAlpha;
        }

        /// <summary>Reflected field this definition describes.</summary>
        public FieldInfo Field { get; }

        /// <summary>Component type that declares the field.</summary>
        public Type ComponentType { get; }

        /// <summary>Human-readable component name, e.g. "SDF Material".</summary>
        public string ComponentDisplayName { get; }

        /// <summary>Field name as declared in code.</summary>
        public string FieldName => Field.Name;

        /// <summary>Human-readable field name, honouring [DisplayName].</summary>
        public string DisplayName { get; }

        /// <summary>Value shape, which decides how channels are combined on apply.</summary>
        public AnimationValueKind Kind { get; }

        /// <summary>Channels this field exposes, in axis order.</summary>
        public IReadOnlyList<ChannelInfo> Channels { get; }

        /// <summary>Full enum type name for enum fields, otherwise null.</summary>
        public string? EnumTypeName { get; }

        /// <summary>True when rotation channels are stored in degrees.</summary>
        public bool Degrees { get; }

        /// <summary>True when a colour field animates alpha as well as RGB.</summary>
        public bool ShowAlpha { get; }

        /// <summary>Full type name used as the property's component key in sequences.</summary>
        public string ComponentTypeName => ComponentType.FullName ?? ComponentType.Name;

        /// <summary>Reads the field from a component.</summary>
        /// <param name="component">Component instance to read.</param>
        public object? GetValue(IComponent component) => Field.GetValue(component);

        /// <summary>Writes the field on a component.</summary>
        /// <param name="component">Component instance to write.</param>
        /// <param name="value">New field value.</param>
        public void SetValue(IComponent component, object? value) => Field.SetValue(component, value);

        /// <summary>
        /// Reads one channel of the field as a float. Rotation channels are returned in the
        /// unit described by <see cref="Degrees"/>.
        /// </summary>
        /// <param name="component">Component instance to read.</param>
        /// <param name="index">Channel index.</param>
        /// <returns>The channel value, or zero when the field is missing.</returns>
        public float GetChannelValue(IComponent component, int index)
        {
            object? value = Field.GetValue(component);
            if (value == null) return 0f;

            switch (Kind)
            {
                case AnimationValueKind.Float:
                    return (float)value;
                case AnimationValueKind.Integer:
                    return (int)value;
                case AnimationValueKind.Boolean:
                    return (bool)value ? 1f : 0f;
                case AnimationValueKind.Enum:
                    return Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
                case AnimationValueKind.Vector2:
                    if (value is float2 v2) return index switch { 0 => v2.x, _ => v2.y };
                    return 0f;
                case AnimationValueKind.Vector3:
                    if (value is float3 v3) return index switch { 0 => v3.x, 1 => v3.y, _ => v3.z };
                    return 0f;
                case AnimationValueKind.Vector4:
                    if (value is float4 v4) return index switch { 0 => v4.x, 1 => v4.y, 2 => v4.z, _ => v4.w };
                    return 0f;
                case AnimationValueKind.Color:
                    if (value is float4 color) return index switch { 0 => color.x, 1 => color.y, 2 => color.z, _ => color.w };
                    return 0f;
                case AnimationValueKind.EulerRotation:
                    if (value is float4 quaternion)
                    {
                        float3 euler = DivisionEngine.MathUtilities.Math.QuaternionToEuler(quaternion);
                        if (Degrees)
                            euler = new float3(euler.x * math.Rad2Deg, euler.y * math.Rad2Deg, euler.z * math.Rad2Deg);
                        return index switch { 0 => euler.x, 1 => euler.y, _ => euler.z };
                    }
                    return 0f;
                default:
                    return 0f;
            }
        }

        /// <summary>
        /// Rebuilds the field value from channel samples and writes it to the component.
        /// Channels with no sample keep the field's current value on that axis.
        /// </summary>
        /// <param name="component">Component to write.</param>
        /// <param name="values">Per-channel values, or null to keep the current value.</param>
        /// <returns>The value written to the field.</returns>
        public object? SetChannelValues(IComponent component, float?[] values)
        {
            object? current = Field.GetValue(component);
            object? result;

            switch (Kind)
            {
                case AnimationValueKind.Float:
                    result = values[0] ?? (current is float currentFloat ? currentFloat : 0f);
                    break;

                case AnimationValueKind.Integer:
                    result = values[0] is { } f ? (int)MathF.Round(f) : (current is int currentInt ? currentInt : 0);
                    break;

                case AnimationValueKind.Boolean:
                    result = values[0] is { } b ? b >= 0.5f : (current is bool currentBool && currentBool);
                    break;

                case AnimationValueKind.Enum:
                    int enumCurrent = current != null
                        ? Convert.ToInt32(current, System.Globalization.CultureInfo.InvariantCulture)
                        : 0;
                    int enumValue = values[0] is { } e ? (int)MathF.Round(e) : enumCurrent;
                    result = Enum.ToObject(Field.FieldType, ClampEnumValue(Field.FieldType, enumValue));
                    break;

                case AnimationValueKind.Vector2:
                {
                    float2 vector = current is float2 cv2 ? cv2 : new float2(0f, 0f);
                    if (values[0] is { } x) vector.x = x;
                    if (values[1] is { } y) vector.y = y;
                    result = vector;
                    break;
                }

                case AnimationValueKind.Vector3:
                {
                    float3 vector = current is float3 cv3 ? cv3 : new float3(0f, 0f, 0f);
                    if (values[0] is { } x) vector.x = x;
                    if (values[1] is { } y) vector.y = y;
                    if (values[2] is { } z) vector.z = z;
                    result = vector;
                    break;
                }

                case AnimationValueKind.Vector4:
                {
                    float4 vector = current is float4 cv4 ? cv4 : new float4(0f, 0f, 0f, 0f);
                    ApplyAxis(values, 0, ref vector.x);
                    ApplyAxis(values, 1, ref vector.y);
                    ApplyAxis(values, 2, ref vector.z);
                    ApplyAxis(values, 3, ref vector.w);
                    result = vector;
                    break;
                }

                case AnimationValueKind.Color:
                {
                    float4 color = current is float4 cc ? cc : new float4(1f, 1f, 1f, 1f);
                    ApplyAxis(values, 0, ref color.x);
                    ApplyAxis(values, 1, ref color.y);
                    ApplyAxis(values, 2, ref color.z);
                    ApplyAxis(values, 3, ref color.w);
                    result = color;
                    break;
                }

                case AnimationValueKind.EulerRotation:
                {
                    // Channel curves store the unit the inspector displays: degrees for
                    // [Rotation(true)], radians for [Rotation(false)]. Read the current value
                    // in that same unit, overwrite the sampled axes, then convert to radians
                    // for the quaternion constructor.
                    float3 euler = current is float4 quaternion
                        ? DivisionEngine.MathUtilities.Math.QuaternionToEuler(quaternion)
                        : new float3(0f, 0f, 0f);
                    if (Degrees)
                        euler = new float3(euler.x * math.Rad2Deg, euler.y * math.Rad2Deg, euler.z * math.Rad2Deg);
                    ApplyAxis(values, 0, ref euler.x);
                    ApplyAxis(values, 1, ref euler.y);
                    ApplyAxis(values, 2, ref euler.z);
                    if (Degrees)
                        euler = new float3(euler.x * math.Deg2Rad, euler.y * math.Deg2Rad, euler.z * math.Deg2Rad);
                    result = DivisionEngine.MathUtilities.Math.EulerToQuaternion(euler);
                    break;
                }

                default:
                    return current;
            }

            Field.SetValue(component, result);
            return result;
        }

        /// <summary>Builds a sequence property for this field with empty channel curves.</summary>
        /// <returns>A property that can be inserted into a clip.</returns>
        public AnimationProperty CreateProperty() => new()
        {
            ComponentType = ComponentTypeName,
            FieldName = FieldName,
            Kind = Kind,
            DisplayName = DisplayName,
            EnumTypeName = EnumTypeName,
            Degrees = Degrees,
            ShowAlpha = ShowAlpha,
            Channels = [.. Channels.Select(channel => new AnimationChannel
            {
                Index = channel.Index,
                Name = channel.Name,
                DisplayName = channel.DisplayName,
            })],
        };

        private static void ApplyAxis(float?[] values, int index, ref float axis)
        {
            if (index < values.Length && values[index] is { } value) axis = value;
        }

        private static int ClampEnumValue(Type enumType, int value)
        {
            int min = int.MaxValue;
            int max = int.MinValue;
            foreach (object item in Enum.GetValuesAsUnderlyingType(enumType))
            {
                int current = Convert.ToInt32(item, System.Globalization.CultureInfo.InvariantCulture);
                if (current < min) min = current;
                if (current > max) max = current;
            }
            if (min == int.MaxValue) return value;
            return Math.Clamp(value, min, max);
        }
    }

    /// <summary>
    /// Finds the component fields the animation window can key: serialized, inspector-visible
    /// scalar/vector/colour/rotation fields. Shared by the editor UI and the binder so both
    /// agree on names, channel layouts and units.
    /// </summary>
    public static class AnimationFieldCatalog
    {
        private static readonly ConcurrentDictionary<Type, IReadOnlyList<AnimatableField>> FieldCache = new();
        private static readonly ConcurrentDictionary<string, Type> TypeCache = new(StringComparer.Ordinal);
        private static readonly Regex WordSplit = new(@"(\p{Ll}|\d)(\p{Lu})", RegexOptions.Compiled);
        private static readonly Regex AcronymSplit = new(@"(\p{Lu}+)(\p{Lu}\p{Ll})", RegexOptions.Compiled);

        static AnimationFieldCatalog()
        {
            // Script types live in a collectible load context that is replaced on every
            // recompile. Cached Type/FieldInfo entries would keep binding to the superseded
            // assembly (and keep it alive); drop both caches whenever new scripts load.
            ScriptCompilationPipeline.ScriptsLoaded += OnScriptsLoaded;
        }

        private static void OnScriptsLoaded(ScriptLoadContext context) => ClearTypeCache();

        /// <summary>
        /// Every animatable field of a component type, in declaration order. Results are
        /// cached per type because the binder asks for the same fields every frame.
        /// </summary>
        /// <param name="componentType">Component type to inspect.</param>
        public static IReadOnlyList<AnimatableField> GetFields(Type componentType) =>
            FieldCache.GetOrAdd(componentType, BuildFields);

        /// <summary>Finds one animatable field by name.</summary>
        /// <param name="componentType">Component type to inspect.</param>
        /// <param name="fieldName">Declared field name.</param>
        public static AnimatableField? FindField(Type componentType, string fieldName) =>
            GetFields(componentType).FirstOrDefault(field =>
                string.Equals(field.FieldName, fieldName, StringComparison.Ordinal));

        /// <summary>
        /// Every instantiable component type with at least one animatable field, including
        /// project script components. Used by the animation window's "add property" menus.
        /// </summary>
        public static IReadOnlyList<Type> GetComponentTypes()
        {
            List<Type> result = [];
            try
            {
                foreach (Type type in ScriptAssemblyScope.GetComponentTypes())
                {
                    if (GetFields(type).Count > 0) result.Add(type);
                }
            }
            catch (Exception ex)
            {
                Debug.Warning($"Animation field catalog could not enumerate script components: {ex.Message}");
            }

            result.Sort((left, right) => string.CompareOrdinal(left.Name, right.Name));
            return result;
        }

        /// <summary>Resolves a component type from the full name stored in a sequence property.</summary>
        /// <param name="fullName">Full type name.</param>
        /// <returns>The type, or null when no loaded assembly defines it.</returns>
        public static Type? ResolveComponentType(string? fullName)
        {
            if (string.IsNullOrWhiteSpace(fullName)) return null;
            if (TypeCache.TryGetValue(fullName, out Type? cached)) return cached;

            // Resolve through ScriptAssemblyScope rather than walking the AppDomain: stale
            // collectible script assemblies must never shadow the currently loaded types.
            Type? resolved = ScriptAssemblyScope.ResolveType(fullName);

            // Never cache a miss. Scripts can still be compiling when a sequence is opened;
            // caching null would leave that track permanently un-bindable for the session.
            if (resolved != null) TypeCache[fullName] = resolved;
            return resolved;
        }

        /// <summary>Human-readable component name, e.g. "SDF Marching Box".</summary>
        /// <param name="componentType">Component type.</param>
        public static string GetComponentDisplayName(Type componentType) =>
            Humanize(StripArity(componentType.Name));

        /// <summary>Human-readable field name, preferring [DisplayName].</summary>
        /// <param name="field">Field to label.</param>
        public static string GetFieldDisplayName(FieldInfo field) =>
            field.GetCustomAttribute<DisplayNameAttribute>()?.Name ?? Humanize(field.Name);

        /// <summary>Humanizes a code identifier into a title ("moveSpeed" -> "Move Speed").</summary>
        /// <param name="identifier">Identifier to humanize.</param>
        public static string Humanize(string identifier)
        {
            if (string.IsNullOrEmpty(identifier)) return string.Empty;
            string spaced = WordSplit.Replace(identifier, "$1 $2");
            spaced = AcronymSplit.Replace(spaced, "$1 $2");
            return System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(spaced);
        }

        /// <summary>
        /// Clears cached type and field lookups after scripts recompile. Called from
        /// <see cref="ScriptCompilationPipeline.ScriptsLoaded"/>.
        /// </summary>
        public static void ClearTypeCache()
        {
            TypeCache.Clear();
            FieldCache.Clear();
        }

        private static IReadOnlyList<AnimatableField> BuildFields(Type componentType)
        {
            List<AnimatableField> fields = [];
            if (!typeof(IComponent).IsAssignableFrom(componentType)) return fields;

            foreach (FieldInfo field in componentType.GetFields(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (!IsAnimatableField(componentType, field)) continue;
                if (TryDescribe(field, out AnimatableField? description) && description != null)
                    fields.Add(description);
            }
            return fields;
        }

        private static bool IsAnimatableField(Type componentType, FieldInfo field)
        {
            if (field.IsStatic || field.IsLiteral || field.IsInitOnly) return false;
            if (field.GetCustomAttribute<NonSerializedAttribute>() != null) return false;
            if (field.GetCustomAttribute<System.Runtime.CompilerServices.CompilerGeneratedAttribute>() != null) return false;
            if (field.GetCustomAttribute<HideInEditorAttribute>() != null) return false;
            if (!field.IsPublic && !HasEditorAttribute(field)) return false;
            return IsSupportedType(field.FieldType);
        }

        /// <summary>
        /// Mirrors the Properties window's rule: a private field is shown only when it
        /// carries one of the inspector attributes that gave it a custom editor.
        /// </summary>
        private static bool HasEditorAttribute(FieldInfo field) =>
            field.GetCustomAttribute<RangeAttribute>() != null ||
            field.GetCustomAttribute<MinAttribute>() != null ||
            field.GetCustomAttribute<MaxAttribute>() != null ||
            field.GetCustomAttribute<ColorAttribute>() != null ||
            field.GetCustomAttribute<RotationAttribute>() != null ||
            field.GetCustomAttribute<TooltipAttribute>() != null ||
            field.GetCustomAttribute<HeaderAttribute>() != null ||
            field.GetCustomAttribute<FoldoutAttribute>() != null ||
            field.GetCustomAttribute<EndFoldoutAttribute>() != null ||
            field.GetCustomAttribute<SpaceAttribute>() != null ||
            field.GetCustomAttribute<MultilineAttribute>() != null;

        private static bool IsSupportedType(Type type) =>
            type == typeof(float) || type == typeof(int) || type == typeof(bool) ||
            type == typeof(float2) || type == typeof(float3) || type == typeof(float4) ||
            (type.IsEnum && type != typeof(bool));

        private static bool TryDescribe(FieldInfo field, out AnimatableField? description)
        {
            description = null;
            Type type = field.FieldType;
            RotationAttribute? rotation = field.GetCustomAttribute<RotationAttribute>();
            ColorAttribute? color = field.GetCustomAttribute<ColorAttribute>();
            string displayName = GetFieldDisplayName(field);

            if (type == typeof(float))
            {
                description = new AnimatableField(field, AnimationValueKind.Float,
                    [new(0, string.Empty, displayName)], null, false, false);
                return true;
            }
            if (type == typeof(int))
            {
                description = new AnimatableField(field, AnimationValueKind.Integer,
                    [new(0, string.Empty, displayName)], null, false, false);
                return true;
            }
            if (type == typeof(bool))
            {
                description = new AnimatableField(field, AnimationValueKind.Boolean,
                    [new(0, string.Empty, displayName)], null, false, false);
                return true;
            }
            if (type.IsEnum)
            {
                description = new AnimatableField(field, AnimationValueKind.Enum,
                    [new(0, string.Empty, displayName)], type.FullName, false, false);
                return true;
            }
            if (type == typeof(float2))
            {
                description = new AnimatableField(field, AnimationValueKind.Vector2,
                    AxisChannels(displayName, "XY"), null, false, false);
                return true;
            }
            if (type == typeof(float3) && rotation == null)
            {
                description = new AnimatableField(field, AnimationValueKind.Vector3,
                    AxisChannels(displayName, "XYZ"), null, false, false);
                return true;
            }
            if (type == typeof(float4) && rotation != null)
            {
                description = new AnimatableField(field, AnimationValueKind.EulerRotation,
                    AxisChannels(displayName, "XYZ"), null, rotation.Degrees, false);
                return true;
            }
            if (type == typeof(float4) && color != null)
            {
                string axes = color.ShowAlpha ? "RGBA" : "RGB";
                description = new AnimatableField(field, AnimationValueKind.Color,
                    AxisChannels(displayName, axes), null, false, color.ShowAlpha);
                return true;
            }
            if (type == typeof(float4))
            {
                description = new AnimatableField(field, AnimationValueKind.Vector4,
                    AxisChannels(displayName, "XYZW"), null, false, false);
                return true;
            }
            return false;
        }

        private static AnimatableField.ChannelInfo[] AxisChannels(string displayName, string axes)
        {
            AnimatableField.ChannelInfo[] channels = new AnimatableField.ChannelInfo[axes.Length];
            for (int i = 0; i < axes.Length; i++)
                channels[i] = new AnimatableField.ChannelInfo(i, axes[i].ToString(), $"{displayName} {axes[i]}");
            return channels;
        }

        private static string StripArity(string name)
        {
            int tick = name.IndexOf('`');
            return tick >= 0 ? name[..tick] : name;
        }

    }
}
