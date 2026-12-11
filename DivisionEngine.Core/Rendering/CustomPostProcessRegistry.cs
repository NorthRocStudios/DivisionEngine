//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Projects.Scripting;
using System.Reflection;

namespace DivisionEngine.Rendering
{
    /// <summary>
    /// Metadata for a <c>[Shader]</c> struct marked with
    /// <see cref="CustomPostProcessAttribute"/>.
    /// </summary>
    public sealed class CustomPostProcessShaderInfo
    {
        internal CustomPostProcessShaderInfo(
            Type shaderType, CustomPostProcessAttribute attribute, bool isScriptAssembly)
        {
            ShaderType = shaderType;
            Attribute = attribute;
            IsScriptAssembly = isScriptAssembly;
            ShaderTypeName = shaderType.FullName ?? shaderType.Name;
            DisplayName = CustomPostProcessRegistry.FormatDisplayName(
                shaderType, attribute.DisplayName, stripShaderSuffix: true);
        }

        /// <summary>The shader struct type from the currently loaded script assembly.</summary>
        public Type ShaderType { get; }

        /// <summary>The full type name, used as the stable cross-reload key.</summary>
        public string ShaderTypeName { get; }

        /// <summary>The display name shown in the inspector and menus.</summary>
        public string DisplayName { get; }

        /// <summary>The marker attribute instance.</summary>
        public CustomPostProcessAttribute Attribute { get; }

        /// <summary>True when the shader lives in a compiled project script assembly.</summary>
        public bool IsScriptAssembly { get; }

        /// <inheritdoc/>
        public override string ToString() => $"{DisplayName} ({ShaderTypeName})";
    }

    /// <summary>
    /// Metadata for an ECS component marked with
    /// <see cref="CustomPostProcessAttribute"/> and linked to a shader.
    /// </summary>
    public sealed class CustomPostProcessEffectInfo
    {
        internal CustomPostProcessEffectInfo(
            Type componentType,
            Type shaderType,
            CustomPostProcessAttribute attribute,
            bool isScriptAssembly)
        {
            ComponentType = componentType;
            ShaderType = shaderType;
            Attribute = attribute;
            IsScriptAssembly = isScriptAssembly;
            ComponentTypeName = componentType.FullName ?? componentType.Name;
            ShaderTypeName = shaderType.FullName ?? shaderType.Name;
            DisplayName = CustomPostProcessRegistry.FormatDisplayName(
                componentType, attribute.DisplayName, stripShaderSuffix: false);
        }

        /// <summary>The component type from the currently loaded script assembly.</summary>
        public Type ComponentType { get; }

        /// <summary>The full component type name, used as the stable cross-reload key.</summary>
        public string ComponentTypeName { get; }

        /// <summary>The shader struct this component drives.</summary>
        public Type ShaderType { get; }

        /// <summary>The shader's full type name.</summary>
        public string ShaderTypeName { get; }

        /// <summary>The display name shown in the inspector and Add Effect menu.</summary>
        public string DisplayName { get; }

        /// <summary>Optional description from the attribute.</summary>
        public string? Description => Attribute.Description;

        /// <summary>Optional ordering hint from the attribute.</summary>
        public int Order => Attribute.Order;

        /// <summary>The component-side marker attribute instance.</summary>
        public CustomPostProcessAttribute Attribute { get; }

        /// <summary>True when the component lives in a compiled project script assembly.</summary>
        public bool IsScriptAssembly { get; }

        /// <inheritdoc/>
        public override string ToString() => $"{DisplayName} ({ComponentTypeName})";
    }

    /// <summary>
    /// Discovers and tracks every custom post-process shader and effect component in
    /// the currently loaded assemblies.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Script assemblies are collectible: every script compile produces a new
    /// assembly with new <see cref="Type"/> instances for the same source types. The
    /// registry therefore keys entries by full type name and prefers the types from
    /// <see cref="ScriptCompilationPipeline.CurrentLoadContext"/>, so an effect
    /// component that is still alive in the world (because the world was not
    /// reloaded) can keep driving the freshly compiled shader.
    /// </para>
    /// <para>
    /// The registry refreshes itself when <see cref="ScriptCompilationPipeline.ScriptsLoaded"/>
    /// fires. Rendering only asks for the <see cref="Version"/> and discards its
    /// compiled shaders when it changes; this keeps shader reloads off the render
    /// thread's discovery path.
    /// </para>
    /// </remarks>
    public static class CustomPostProcessRegistry
    {
        private static readonly object Gate = new();

        private static Dictionary<string, CustomPostProcessShaderInfo> shaders =
            new(StringComparer.Ordinal);
        private static Dictionary<string, CustomPostProcessEffectInfo> effects =
            new(StringComparer.Ordinal);
        private static readonly Dictionary<Type, bool> componentTypeCache = [];
        private static readonly Dictionary<string, string> shaderErrors = new(StringComparer.Ordinal);
        private static List<string> diagnostics = [];
        private static int version;

        private static bool initialized;
        private static bool subscribed;

        /// <summary>
        /// Raised after a refresh replaces the registry contents. May be raised on a
        /// background thread; UI subscribers must marshal.
        /// </summary>
        public static event Action? Changed;

        /// <summary>
        /// Raised when a shader error is reported or cleared, so an inspector can show
        /// the diagnostic without waiting for the user to reselect the camera. May be
        /// raised on the render thread; UI subscribers must marshal.
        /// </summary>
        public static event Action? ShaderErrorChanged;

        /// <summary>
        /// A monotonically increasing revision. Rendering compares it against the
        /// revision its compiled shaders were created from.
        /// </summary>
        public static int Version
        {
            get { lock (Gate) return version; }
        }

        /// <summary>Every registered custom post-process shader.</summary>
        public static IReadOnlyList<CustomPostProcessShaderInfo> Shaders
        {
            get
            {
                EnsureInitialized();
                lock (Gate) return [.. shaders.Values];
            }
        }

        /// <summary>Every registered custom post-process effect component.</summary>
        public static IReadOnlyList<CustomPostProcessEffectInfo> Effects
        {
            get
            {
                EnsureInitialized();
                lock (Gate) return [.. effects.Values];
            }
        }

        /// <summary>
        /// Number of registered effect components. The per-frame renderer uses this as a
        /// fast early-out so projects without custom effects pay no discovery cost.
        /// </summary>
        public static int EffectCount
        {
            get
            {
                EnsureInitialized();
                lock (Gate) return effects.Count;
            }
        }

        /// <summary>
        /// Validation messages produced by the last refresh, for example a component
        /// whose shader type is not marked <c>[CustomPostProcess]</c>.
        /// </summary>
        public static IReadOnlyList<string> Diagnostics
        {
            get
            {
                EnsureInitialized();
                lock (Gate) return [.. diagnostics];
            }
        }

        /// <summary>
        /// Scans once on first use. Safe to call from any thread.
        /// </summary>
        public static void EnsureInitialized()
        {
            if (Volatile.Read(ref initialized)) return;

            lock (Gate)
            {
                if (initialized) return;
                initialized = true;
            }

            SubscribeToScriptPipeline();
            Refresh();
        }

        /// <summary>
        /// Rescans every engine and current project script assembly. Called
        /// automatically after a script compile; can also be called manually by tools.
        /// </summary>
        public static void Refresh()
        {
            lock (Gate) initialized = true;

            SubscribeToScriptPipeline();

            (Dictionary<string, CustomPostProcessShaderInfo> newShaders,
             Dictionary<string, CustomPostProcessEffectInfo> newEffects,
             List<string> newDiagnostics) = Scan();

            lock (Gate)
            {
                shaders = newShaders;
                effects = newEffects;
                diagnostics = newDiagnostics;
                componentTypeCache.Clear();
                shaderErrors.Clear();
                version++;
            }

            foreach (string diagnostic in newDiagnostics)
                Debug.Warning($"Custom post-process registry: {diagnostic}");

            RaiseChanged();
        }

        /// <summary>
        /// Gets the registered effect for a component type. Uses the type's full name,
        /// so an instance of a previous script assembly still resolves to the newest
        /// shader after a hot reload.
        /// </summary>
        public static CustomPostProcessEffectInfo? GetEffectInfo(Type componentType)
        {
            ArgumentNullException.ThrowIfNull(componentType);
            EnsureInitialized();

            string? name = componentType.FullName;
            if (name is null) return null;

            lock (Gate) return effects.TryGetValue(name, out CustomPostProcessEffectInfo? info) ? info : null;
        }

        /// <summary>
        /// Gets the registered shader by full type name.
        /// </summary>
        public static CustomPostProcessShaderInfo? GetShaderInfo(string shaderTypeName)
        {
            if (string.IsNullOrEmpty(shaderTypeName)) return null;
            EnsureInitialized();

            lock (Gate) return shaders.TryGetValue(shaderTypeName, out CustomPostProcessShaderInfo? info) ? info : null;
        }

        /// <summary>
        /// True when the type is a valid custom post-process component (derives from
        /// <see cref="CustomPostProcessComponent"/> and carries a shader link). This
        /// deliberately works for types from an unloaded script assembly too.
        /// </summary>
        public static bool IsCustomPostProcessComponent(Type? componentType)
        {
            if (componentType is null) return false;
            EnsureInitialized();

            lock (Gate)
            {
                if (componentTypeCache.TryGetValue(componentType, out bool cached))
                    return cached;
            }

            bool result;
            try
            {
                CustomPostProcessAttribute? attribute =
                    componentType.GetCustomAttribute<CustomPostProcessAttribute>(inherit: false);
                result = attribute?.ShaderType is not null &&
                         typeof(CustomPostProcessComponent).IsAssignableFrom(componentType) &&
                         !componentType.IsAbstract &&
                         !componentType.IsInterface;
            }
            catch
            {
                result = false;
            }

            lock (Gate) componentTypeCache[componentType] = result;
            return result;
        }

        /// <summary>
        /// Records a shader compile/runtime error so the PostProcessing inspector can
        /// show it next to the effect. The message is cleared on the next refresh.
        /// </summary>
        public static void ReportShaderError(string shaderTypeName, string message)
        {
            if (string.IsNullOrEmpty(shaderTypeName)) return;

            bool changed;
            lock (Gate)
            {
                changed = !shaderErrors.TryGetValue(shaderTypeName, out string? existing) ||
                          !string.Equals(existing, message, StringComparison.Ordinal);
                shaderErrors[shaderTypeName] = message;
            }

            if (changed) RaiseShaderErrorChanged();
        }

        /// <summary>Clears the recorded error for a shader after a successful compile.</summary>
        public static void ClearShaderError(string shaderTypeName)
        {
            if (string.IsNullOrEmpty(shaderTypeName)) return;

            bool removed;
            lock (Gate) removed = shaderErrors.Remove(shaderTypeName);
            if (removed) RaiseShaderErrorChanged();
        }

        /// <summary>Gets the last recorded error for a shader, or null.</summary>
        public static string? GetShaderError(string shaderTypeName)
        {
            if (string.IsNullOrEmpty(shaderTypeName)) return null;
            lock (Gate) return shaderErrors.TryGetValue(shaderTypeName, out string? message) ? message : null;
        }

        /// <summary>
        /// Orders two effect components exactly the way the renderer does: per-instance
        /// sort order, then the attribute's group order, then display name.
        /// </summary>
        public static int CompareEffects(CustomPostProcessComponent left, CustomPostProcessComponent right)
        {
            ArgumentNullException.ThrowIfNull(left);
            ArgumentNullException.ThrowIfNull(right);

            int compare = left.sortOrder.CompareTo(right.sortOrder);
            if (compare != 0) return compare;

            CustomPostProcessEffectInfo? leftInfo = GetEffectInfo(left.GetType());
            CustomPostProcessEffectInfo? rightInfo = GetEffectInfo(right.GetType());

            compare = (leftInfo?.Order ?? 0).CompareTo(rightInfo?.Order ?? 0);
            if (compare != 0) return compare;

            return string.Compare(
                leftInfo?.DisplayName ?? left.GetType().Name,
                rightInfo?.DisplayName ?? right.GetType().Name,
                StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Turns a type name into a readable display name. Public so script-side custom
        /// editors can use exactly the same naming as the default inspector.
        /// </summary>
        public static string FormatDisplayName(Type type, string? explicitName, bool stripShaderSuffix)
        {
            if (!string.IsNullOrWhiteSpace(explicitName)) return explicitName!;

            string name = type.Name;
            if (stripShaderSuffix && name.EndsWith("Shader", StringComparison.Ordinal) && name.Length > 6)
                name = name[..^6];

            var builder = new System.Text.StringBuilder(name.Length + 8);
            for (int i = 0; i < name.Length; i++)
            {
                char current = name[i];
                if (i > 0)
                {
                    char previous = name[i - 1];
                    bool lowerToUpper = char.IsLower(previous) && char.IsUpper(current);
                    bool letterToDigit = char.IsLetter(previous) && char.IsDigit(current);
                    bool digitToLetter = char.IsDigit(previous) && char.IsLetter(current);
                    if (lowerToUpper || letterToDigit || digitToLetter) builder.Append(' ');
                }
                builder.Append(current);
            }

            return builder.ToString();
        }

        private static void SubscribeToScriptPipeline()
        {
            if (subscribed) return;

            lock (Gate)
            {
                if (subscribed) return;
                subscribed = true;
            }

            ScriptCompilationPipeline.ScriptsLoaded += _ => Refresh();
        }

        private static void RaiseChanged()
        {
            try
            {
                Changed?.Invoke();
            }
            catch (Exception ex)
            {
                Debug.Warning("Custom post-process registry: a Changed subscriber threw", ex);
            }
        }

        private static void RaiseShaderErrorChanged()
        {
            try
            {
                ShaderErrorChanged?.Invoke();
            }
            catch (Exception ex)
            {
                Debug.Warning("Custom post-process registry: a ShaderErrorChanged subscriber threw", ex);
            }
        }

        private static (Dictionary<string, CustomPostProcessShaderInfo> shaders,
                        Dictionary<string, CustomPostProcessEffectInfo> effects,
                        List<string> diagnostics) Scan()
        {
            var newShaders = new Dictionary<string, CustomPostProcessShaderInfo>(StringComparer.Ordinal);
            var newEffects = new Dictionary<string, CustomPostProcessEffectInfo>(StringComparer.Ordinal);
            var newDiagnostics = new List<string>();

            HashSet<Assembly> currentScriptAssemblies = [];
            if (ScriptCompilationPipeline.CurrentLoadContext is { } loadContext)
            {
                foreach (Assembly assembly in loadContext.LoadedAssemblies)
                    currentScriptAssemblies.Add(assembly);
            }

            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.IsDynamic) continue;

                // A superseded script assembly still shows up in the AppDomain until
                // the collectible load context is finalized. Its effects and shaders
                // are no longer compiled into the project, so never register them.
                if (ScriptAssemblyScope.IsStaleCollectible(assembly)) continue;

                string assemblyName = assembly.GetName().Name ?? string.Empty;
                bool isScriptAssembly = currentScriptAssemblies.Contains(assembly);

                // The engine assemblies plus the current project's script assemblies
                // cover every supported place a custom effect type can live. Scanning
                // the whole AppDomain would walk Avalonia, Skia and the framework for
                // no benefit.
                if (!isScriptAssembly && !assemblyName.StartsWith("DivisionEngine", StringComparison.Ordinal))
                    continue;

                Type[] types;
                try
                {
                    types = assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    types = [.. ex.Types.Where(t => t is not null).Cast<Type>()];
                }
                catch (Exception ex)
                {
                    newDiagnostics.Add($"Could not scan '{assemblyName}': {ex.Message}");
                    continue;
                }

                foreach (Type type in types)
                {
                    if (type.IsGenericTypeDefinition) continue;

                    CustomPostProcessAttribute? attribute;
                    try
                    {
                        attribute = type.GetCustomAttribute<CustomPostProcessAttribute>(inherit: false);
                    }
                    catch (Exception ex)
                    {
                        newDiagnostics.Add($"Could not read attributes on '{type.FullName}': {ex.Message}");
                        continue;
                    }

                    if (attribute is null) continue;

                    if (type.IsValueType)
                    {
                        if (attribute.ShaderType is not null)
                        {
                            newDiagnostics.Add(
                                $"Shader '{type.FullName}' has [CustomPostProcess] with a shader type; " +
                                "the shader marker takes no argument.");
                            continue;
                        }

                        if (type.GetCustomAttribute<ShaderAttribute>(inherit: false) is null)
                        {
                            newDiagnostics.Add(
                                $"'{type.FullName}' is marked [CustomPostProcess] but is not a [Shader] struct.");
                            continue;
                        }

                        string name = type.FullName ?? type.Name;
                        if (newShaders.TryGetValue(name, out CustomPostProcessShaderInfo? existing) &&
                            (existing.IsScriptAssembly || !isScriptAssembly))
                        {
                            continue;
                        }

                        newShaders[name] = new CustomPostProcessShaderInfo(type, attribute, isScriptAssembly);
                        continue;
                    }

                    if (type.IsAbstract || type.IsInterface)
                    {
                        newDiagnostics.Add($"'{type.FullName}' is abstract and cannot be a custom post-process component.");
                        continue;
                    }

                    if (!typeof(IComponent).IsAssignableFrom(type))
                    {
                        newDiagnostics.Add(
                            $"'{type.FullName}' is marked [CustomPostProcess] but does not implement IComponent.");
                        continue;
                    }

                    if (!typeof(CustomPostProcessComponent).IsAssignableFrom(type))
                    {
                        newDiagnostics.Add(
                            $"'{type.FullName}' must derive from CustomPostProcessComponent to be a " +
                            "custom post-process effect component.");
                        continue;
                    }

                    if (attribute.ShaderType is null)
                    {
                        newDiagnostics.Add(
                            $"Custom post-process component '{type.FullName}' must pass its shader type " +
                            "to [CustomPostProcess(typeof(MyShader))].");
                        continue;
                    }

                    if (!attribute.ShaderType.IsValueType ||
                        attribute.ShaderType.GetCustomAttribute<ShaderAttribute>(inherit: false) is null)
                    {
                        newDiagnostics.Add(
                            $"Custom post-process component '{type.FullName}' links to " +
                            $"'{attribute.ShaderType.FullName}', which is not a [Shader] struct.");
                        continue;
                    }

                    string componentName = type.FullName ?? type.Name;
                    if (newEffects.TryGetValue(componentName, out CustomPostProcessEffectInfo? existingEffect) &&
                        (existingEffect.IsScriptAssembly || !isScriptAssembly))
                    {
                        continue;
                    }

                    newEffects[componentName] = new CustomPostProcessEffectInfo(
                        type, attribute.ShaderType, attribute, isScriptAssembly);
                }
            }

            // A component whose shader is not registered in this scan would fail at
            // render time; report it once here so the inspector can explain why.
            foreach (CustomPostProcessEffectInfo effect in newEffects.Values)
            {
                if (!newShaders.ContainsKey(effect.ShaderTypeName))
                    newDiagnostics.Add(
                        $"Effect '{effect.ComponentTypeName}' links to shader '{effect.ShaderTypeName}', " +
                        "which was not found in the loaded assemblies.");
            }

            return (newShaders, newEffects, newDiagnostics);
        }
    }
}
