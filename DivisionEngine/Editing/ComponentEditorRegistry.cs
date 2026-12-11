//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Projects.Scripting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace DivisionEngine.Editor.Editing
{
    /// <summary>
    /// Discovers and caches <see cref="IComponentEditor"/> implementations from engine
    /// assemblies and the current project's compiled editor scripts.
    /// </summary>
    /// <remarks>
    /// A custom editor is refreshed with the script pipeline, so editing an inspector
    /// script in an <c>Editor</c> folder hot-reloads the panel on the next compile.
    /// Entries are matched by exact type first and full type name second, which keeps
    /// an old script component instance usable after a reload.
    /// </remarks>
    public static class ComponentEditorRegistry
    {
        private static readonly object Gate = new();

        private static Dictionary<Type, IComponentEditor> editorsByType = [];
        private static Dictionary<string, IComponentEditor> editorsByName = new(StringComparer.Ordinal);
        private static List<string> diagnostics = [];
        private static bool initialized;
        private static bool subscribed;

        /// <summary>
        /// Raised after the registry is rebuilt. May be raised on a background thread;
        /// UI subscribers must marshal.
        /// </summary>
        public static event Action? Changed;

        /// <summary>
        /// Validation messages from the last scan (a malformed editor class, for example).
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
        /// Scans once on first use.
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
        /// Rescans loaded assemblies for custom component editors.
        /// </summary>
        public static void Refresh()
        {
            lock (Gate) initialized = true;

            SubscribeToScriptPipeline();

            var byType = new Dictionary<Type, IComponentEditor>();
            var byName = new Dictionary<string, IComponentEditor>(StringComparer.Ordinal);
            var diagnostics = new List<string>();

            HashSet<Assembly> currentScriptAssemblies = [];
            if (ScriptCompilationPipeline.CurrentLoadContext is { } loadContext)
            {
                foreach (Assembly assembly in loadContext.LoadedAssemblies)
                    currentScriptAssemblies.Add(assembly);
            }

            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.IsDynamic) continue;

                // An editor class from a superseded script assembly must not be
                // registered: its component type is stale too, and keeping the editor
                // alive would pin that assembly for the rest of the session.
                if (ScriptAssemblyScope.IsStaleCollectible(assembly)) continue;

                string assemblyName = assembly.GetName().Name ?? string.Empty;
                bool isScriptAssembly = currentScriptAssemblies.Contains(assembly);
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
                    diagnostics.Add($"Could not scan '{assemblyName}': {ex.Message}");
                    continue;
                }

                foreach (Type type in types)
                {
                    if (type.IsAbstract || type.IsInterface || type.IsGenericTypeDefinition) continue;

                    CustomComponentEditorAttribute? attribute;
                    try
                    {
                        attribute = type.GetCustomAttribute<CustomComponentEditorAttribute>(inherit: false);
                    }
                    catch (Exception ex)
                    {
                        diagnostics.Add($"Could not read editor attributes on '{type.FullName}': {ex.Message}");
                        continue;
                    }

                    if (attribute is null) continue;

                    if (!typeof(IComponentEditor).IsAssignableFrom(type))
                    {
                        diagnostics.Add(
                            $"Custom editor '{type.FullName}' must implement IComponentEditor.");
                        continue;
                    }

                    if (type.GetConstructor(Type.EmptyTypes) is null)
                    {
                        diagnostics.Add(
                            $"Custom editor '{type.FullName}' must have a public parameterless constructor.");
                        continue;
                    }

                    IComponentEditor editor;
                    try
                    {
                        editor = (IComponentEditor)Activator.CreateInstance(type)!;
                    }
                    catch (Exception ex)
                    {
                        diagnostics.Add($"Could not create editor '{type.FullName}': {ex.Message}");
                        continue;
                    }

                    // Current script assemblies win over an older collectible copy.
                    bool replace = !byType.ContainsKey(attribute.ComponentType) ||
                                   (isScriptAssembly &&
                                    byType[attribute.ComponentType].GetType().Assembly != assembly);

                    if (replace) byType[attribute.ComponentType] = editor;

                    string? name = attribute.ComponentType.FullName;
                    if (name is not null)
                    {
                        bool replaceByName = !byName.ContainsKey(name) ||
                                             (isScriptAssembly &&
                                              byName[name].GetType().Assembly != assembly);
                        if (replaceByName) byName[name] = editor;
                    }
                }
            }

            lock (Gate)
            {
                editorsByType = byType;
                editorsByName = byName;
                ComponentEditorRegistry.diagnostics = diagnostics;
            }

            foreach (string diagnostic in diagnostics)
                Debug.Warning($"Component editor registry: {diagnostic}");

            try
            {
                Changed?.Invoke();
            }
            catch (Exception ex)
            {
                Debug.Warning("Component editor registry: a Changed subscriber threw", ex);
            }
        }

        /// <summary>
        /// Finds the custom editor for a component type. Falls back to a full-name match
        /// so an instance of a previous script assembly still finds the new editor.
        /// </summary>
        public static bool TryGet(Type componentType, out IComponentEditor? editor)
        {
            ArgumentNullException.ThrowIfNull(componentType);
            EnsureInitialized();

            lock (Gate)
            {
                if (editorsByType.TryGetValue(componentType, out editor))
                    return true;

                string? name = componentType.FullName;
                if (name is not null && editorsByName.TryGetValue(name, out editor))
                    return true;

                editor = null;
                return false;
            }
        }

        /// <summary>
        /// True when a custom editor is registered for the component type.
        /// </summary>
        public static bool HasEditor(Type componentType) => TryGet(componentType, out _);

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
    }
}
