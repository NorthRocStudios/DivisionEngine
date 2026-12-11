//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System.Reflection;
using System.Runtime.Loader;

namespace DivisionEngine.Projects.Scripting
{
    /// <summary>
    /// Answers which assemblies may provide live script types.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Compiled project scripts live in a collectible <see cref="ScriptLoadContext"/>.
    /// A recompile unloads that context and replaces it with a new one, but the runtime
    /// only finalizes an unloaded context once every reference to it is gone. Until then
    /// the old assemblies are still returned by <see cref="AppDomain.CurrentDomain"/> and
    /// are indistinguishable from live assemblies unless their load context is checked.
    /// </para>
    /// <para>
    /// Treating those stale copies as live causes two visible bugs:
    /// a type deleted with its script still resolves and keeps its component instances
    /// alive, and an old copy of a type shadows the freshly compiled one when the editor
    /// scans for component types. Everything that resolves script types should go
    /// through this class instead of walking the AppDomain directly.
    /// </para>
    /// </remarks>
    public static class ScriptAssemblyScope
    {
        /// <summary>
        /// True when <paramref name="assembly"/> belongs to a collectible context that
        /// has already been replaced by a newer compile. Such an assembly must not be
        /// treated as a source of live types.
        /// </summary>
        public static bool IsStaleCollectible(Assembly assembly)
        {
            if (assembly.IsDynamic) return false;

            try
            {
                AssemblyLoadContext? context = AssemblyLoadContext.GetLoadContext(assembly);
                return context is { IsCollectible: true } &&
                       !ReferenceEquals(context, ScriptCompilationPipeline.CurrentLoadContext);
            }
            catch
            {
                // Reflection-only or otherwise unusual assemblies cannot report a
                // context; leave them to the normal resolution path.
                return false;
            }
        }

        /// <summary>
        /// True when <paramref name="assembly"/> was loaded by the current project's
        /// script load context.
        /// </summary>
        public static bool IsCurrentScriptAssembly(Assembly assembly)
        {
            ScriptLoadContext? context = ScriptCompilationPipeline.CurrentLoadContext;
            if (context == null) return false;

            foreach (Assembly candidate in context.LoadedAssemblies)
                if (ReferenceEquals(candidate, assembly))
                    return true;

            return false;
        }

        /// <summary>
        /// Enumerates assemblies that may provide live types: the current script
        /// assemblies first (so a recompiled type beats a stale copy), then every
        /// non-collectible assembly in the AppDomain. Stale collectible script
        /// assemblies are skipped.
        /// </summary>
        public static IEnumerable<Assembly> EnumerateLiveAssemblies()
        {
            HashSet<Assembly> seen = [];
            ScriptLoadContext? current = ScriptCompilationPipeline.CurrentLoadContext;

            if (current != null)
            {
                foreach (Assembly assembly in current.LoadedAssemblies)
                    if (seen.Add(assembly))
                        yield return assembly;
            }

            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.IsDynamic) continue;
                if (!seen.Add(assembly)) continue;
                if (IsStaleCollectible(assembly)) continue;
                yield return assembly;
            }
        }

        /// <summary>
        /// Resolves a type by full name using only live assemblies. Direct
        /// <see cref="Type.GetType(string, bool)"/> resolution is tried first; the
        /// current script context is then searched explicitly because it is invisible
        /// to <see cref="Type.GetType(string, bool)"/>.
        /// </summary>
        /// <param name="typeName">Full or simple type name.</param>
        /// <param name="assemblyName">Optional assembly simple name from serialized data.</param>
        /// <returns>The resolved live type, or null.</returns>
        public static Type? ResolveType(string typeName, string? assemblyName = null)
        {
            if (string.IsNullOrWhiteSpace(typeName)) return null;

            string qualifiedName = string.IsNullOrEmpty(assemblyName)
                ? typeName
                : $"{typeName}, {assemblyName}";

            Type? direct = Type.GetType(qualifiedName, throwOnError: false);
            if (direct != null) return direct;

            ScriptLoadContext? current = ScriptCompilationPipeline.CurrentLoadContext;
            if (current != null)
            {
                foreach (Assembly assembly in current.LoadedAssemblies)
                {
                    Type? found = TryGetType(assembly, typeName);
                    if (found != null) return found;
                }
            }

            foreach (Assembly assembly in EnumerateLiveAssemblies())
            {
                // Already searched above.
                if (IsCurrentScriptAssembly(assembly)) continue;

                Type? found = TryGetType(assembly, typeName);
                if (found != null) return found;
            }

            return null;
        }

        /// <summary>
        /// Resolves a serialized component type, rejecting stale script assemblies.
        /// </summary>
        /// <param name="typeName">Full component type name.</param>
        /// <param name="assemblyName">Optional assembly simple name.</param>
        /// <param name="componentType">The resolved component type, or null.</param>
        /// <returns>True when a live <see cref="IComponent"/> type was resolved.</returns>
        public static bool TryResolveComponentType(
            string typeName, string? assemblyName, out Type? componentType)
        {
            componentType = ResolveType(typeName, assemblyName);
            return componentType != null &&
                   typeof(IComponent).IsAssignableFrom(componentType);
        }

        /// <summary>
        /// Full type names currently provided by the project's script assemblies.
        /// Used to decide whether a component's type still exists after a recompile.
        /// </summary>
        public static HashSet<string> GetCurrentScriptTypeNames()
        {
            HashSet<string> names = new(StringComparer.Ordinal);
            ScriptLoadContext? current = ScriptCompilationPipeline.CurrentLoadContext;
            if (current == null) return names;

            foreach (Assembly assembly in current.LoadedAssemblies)
            {
                foreach (Type type in GetLoadableTypes(assembly))
                {
                    if (type.FullName is { } name) names.Add(name);
                }
            }

            return names;
        }

        /// <summary>
        /// Every instantiable <see cref="IComponent"/> type the editor may offer in the
        /// Add Component menu. Stale script assemblies are skipped and the current
        /// script assembly wins when two assemblies define the same full type name, so
        /// a deleted component disappears immediately and a recompiled one is not
        /// shadowed by its previous version.
        /// </summary>
        public static List<Type> GetComponentTypes()
        {
            List<Type> componentTypes = [];
            Dictionary<string, int> indexByName = new(StringComparer.Ordinal);
            ScriptLoadContext? current = ScriptCompilationPipeline.CurrentLoadContext;

            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.IsDynamic) continue;
                if (IsStaleCollectible(assembly)) continue;

                bool isCurrentScript = false;
                if (current != null)
                {
                    foreach (Assembly candidate in current.LoadedAssemblies)
                    {
                        if (!ReferenceEquals(candidate, assembly)) continue;
                        isCurrentScript = true;
                        break;
                    }
                }

                foreach (Type type in GetLoadableTypes(assembly))
                {
                    if (type == typeof(IComponent) || type.IsAbstract || type.IsInterface) continue;
                    if (!typeof(IComponent).IsAssignableFrom(type)) continue;

                    string? fullName = type.FullName;
                    if (fullName == null) continue;

                    if (indexByName.TryGetValue(fullName, out int index))
                    {
                        // A live script type always replaces a copy from an assembly
                        // that has already been superseded. Engine types are already
                        // unique, so this only matters across recompiles.
                        if (isCurrentScript && !IsCurrentScriptAssembly(componentTypes[index].Assembly))
                            componentTypes[index] = type;
                        continue;
                    }

                    indexByName[fullName] = componentTypes.Count;
                    componentTypes.Add(type);
                }
            }

            return componentTypes;
        }

        /// <summary>
        /// Looks up a type in an assembly by full or simple name. Wrapped in
        /// try/catch because <see cref="Assembly.GetTypes"/> can throw
        /// <see cref="ReflectionTypeLoadException"/> for assemblies with
        /// unresolvable dependencies - a common situation while an old script
        /// assembly is still loaded.
        /// </summary>
        private static Type? TryGetType(Assembly assembly, string name)
        {
            try
            {
                // Cheap path - no need to enumerate all types.
                Type? direct = assembly.GetType(name, throwOnError: false);
                if (direct != null) return direct;

                foreach (Type type in assembly.GetTypes())
                    if (type.Name == name || type.FullName == name) return type;
            }
            catch (ReflectionTypeLoadException ex)
            {
                // Partial load - check whatever types resolved.
                foreach (Type? type in ex.Types)
                    if (type != null && (type.Name == name || type.FullName == name)) return type;
            }
            catch
            {
                // Some assemblies refuse to enumerate at all. Skip them.
            }

            return null;
        }

        private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                return ex.Types.Where(type => type != null).Cast<Type>();
            }
            catch
            {
                return [];
            }
        }
    }
}
