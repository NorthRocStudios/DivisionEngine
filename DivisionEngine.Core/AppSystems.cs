//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Projects.Scripting;
using System.Reflection;

namespace DivisionEngine
{
    /// <summary>
    /// Owns the systems that exist once for the whole application instead of once per
    /// world: editor tooling, project services and engine-wide drivers. World-scoped
    /// systems are created by <see cref="World"/> and only receive callbacks from their
    /// own world.
    /// </summary>
    public static class AppSystems
    {
        private static readonly Lock gate = new();

        private static readonly List<SystemBase> all = [];
        private static readonly List<SystemBase> appStartSystems = [];
        private static readonly List<SystemBase> awakeSystems = [];
        private static readonly List<SystemBase> updateSystems = [];
        private static readonly List<SystemBase> editorUpdateSystems = [];
        private static readonly List<SystemBase> fixedUpdateSystems = [];
        private static readonly List<SystemBase> unloadSystems = [];
        private static readonly List<SystemBase> appExitSystems = [];
        private static readonly List<SystemBase> renderSystems = [];
        private static readonly List<string> loadErrors = [];

        private static bool initialized;

        /// <summary>All app systems, in registration order.</summary>
        public static IReadOnlyList<SystemBase> All
        {
            get
            {
                EnsureInitialized();
                return all;
            }
        }

        /// <summary>Problems encountered while discovering or instantiating app systems.</summary>
        public static IReadOnlyList<string> SystemLoadErrors => loadErrors;

        /// <summary>
        /// Discovers and starts the application systems. Safe to call repeatedly.
        /// </summary>
        public static void EnsureInitialized()
        {
            bool startNow;
            lock (gate)
            {
                if (initialized) return;
                initialized = true;
                startNow = true;
                DiscoverLocked();
            }

            if (startNow)
            {
                CallAppStart();
                CallAwake();
            }
        }

        /// <summary>Get an app system by concrete type.</summary>
        public static T? Get<T>() where T : SystemBase
        {
            EnsureInitialized();
            foreach (SystemBase system in all)
                if (system is T typed) return typed;
            return null;
        }

        /// <summary>Runs AppStart on every app system once.</summary>
        public static void CallAppStart()
        {
            EnsureInitialized();
            Execute(appStartSystems, static system => system.AppStart());
        }

        /// <summary>Runs Awake on every app system once.</summary>
        public static void CallAwake()
        {
            EnsureInitialized();
            Execute(awakeSystems, static system => system.Awake());
        }

        /// <summary>Runs the editor-frame callbacks once for the application.</summary>
        public static void CallEditorUpdate()
        {
            EnsureInitialized();
            Execute(editorUpdateSystems, static system => system.EditorUpdate());
        }

        /// <summary>Runs the simulation update callbacks once for the application.</summary>
        public static void CallUpdate()
        {
            EnsureInitialized();
            Execute(updateSystems, static system => system.Update());
        }

        /// <summary>Runs the fixed-update callbacks once for the application.</summary>
        public static void CallFixedUpdate()
        {
            EnsureInitialized();
            Execute(fixedUpdateSystems, static system => system.FixedUpdate());
        }

        /// <summary>Runs the render callbacks once for the application.</summary>
        public static void CallRender()
        {
            EnsureInitialized();
            Execute(renderSystems, static system => system.Render());
        }

        /// <summary>Runs Unload once when the application shuts down.</summary>
        public static void CallUnload()
        {
            if (!initialized) return;
            Execute(unloadSystems, static system => system.Unload());
        }

        /// <summary>Runs AppExit once when the application shuts down.</summary>
        public static void CallAppExit()
        {
            if (!initialized) return;
            Execute(appExitSystems, static system => system.AppExit());
        }

        /// <summary>Unloads and exits every app system, then forgets them.</summary>
        public static void Shutdown()
        {
            CallUnload();
            CallAppExit();

            lock (gate)
            {
                all.Clear();
                appStartSystems.Clear();
                awakeSystems.Clear();
                updateSystems.Clear();
                editorUpdateSystems.Clear();
                fixedUpdateSystems.Clear();
                unloadSystems.Clear();
                appExitSystems.Clear();
                renderSystems.Clear();
                loadErrors.Clear();
                initialized = false;
            }
        }

        private static void DiscoverLocked()
        {
            HashSet<string> seenNames = new(StringComparer.Ordinal);

            foreach (Assembly assembly in ScriptAssemblyScope.EnumerateLiveAssemblies())
            {
                foreach (Type type in GetLoadableTypes(assembly))
                {
                    if (!typeof(SystemBase).IsAssignableFrom(type)) continue;
                    if (type.IsAbstract || type.IsInterface) continue;

                    string? fullName = type.FullName;
                    if (fullName == null || !seenNames.Add(fullName)) continue;

                    try
                    {
                        if (Activator.CreateInstance(type) is not SystemBase system)
                        {
                            AddLoadError($"Could not instantiate app system '{fullName}'.");
                            continue;
                        }

                        // World systems are created by every World; ignore them here.
                        if (system.Scope != SystemScope.App) continue;

                        RegisterLocked(system);
                    }
                    catch (Exception ex)
                    {
                        AddLoadError($"Could not instantiate app system '{fullName}': {ex.Message}");
                    }
                }
            }
        }

        private static void RegisterLocked(SystemBase system)
        {
            all.Add(system);
            int priority = system.Priority;
            Type sysType = system.GetType();

            if (HasCallback(sysType, "AppStart"))
                AddWithPriority(appStartSystems, system, priority);
            if (HasCallback(sysType, "Awake"))
                AddWithPriority(awakeSystems, system, priority);
            if (HasCallback(sysType, "Update"))
                AddWithPriority(updateSystems, system, priority);
            if (HasCallback(sysType, "EditorUpdate"))
                AddWithPriority(editorUpdateSystems, system, priority);
            if (HasCallback(sysType, "FixedUpdate"))
                AddWithPriority(fixedUpdateSystems, system, priority);
            if (HasCallback(sysType, "Unload"))
                AddWithPriority(unloadSystems, system, priority);
            if (HasCallback(sysType, "AppExit"))
                AddWithPriority(appExitSystems, system, priority);
            if (HasCallback(sysType, "Render"))
                AddWithPriority(renderSystems, system, priority);
        }

        private static bool HasCallback(Type systemType, string name) =>
            systemType.GetMethod(name,
                BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null) is { } method &&
            method.DeclaringType != typeof(SystemBase);

        private static void Execute(List<SystemBase> systems, Action<SystemBase> invoke)
        {
            // App systems operate on the active world. Entering a scope also lets W see
            // that world on this thread; app systems that need no world simply ignore it.
            World? active = WorldManager.CurrentWorld;
            using WorldContext.Scope context = WorldContext.Enter(active);

            for (int i = 0; i < systems.Count; i++)
            {
                SystemBase system = systems[i];
                system.World = active;
                try
                {
                    invoke(system);
                }
                catch (Exception ex)
                {
                    Debug.Error(
                        $"App system '{system.GetType().FullName}' threw. " +
                        "The engine continued with the remaining app systems.", ex);
                }
            }
        }

        private static void AddWithPriority(List<SystemBase> list, SystemBase system, int priority)
        {
            int index = 0;
            while (index < list.Count && list[index].Priority < priority) index++;
            if (index < list.Count && list[index].Priority == priority)
            {
                while (index < list.Count && list[index].Priority == priority) index++;
            }
            list.Insert(index, system);
        }

        private static void AddLoadError(string message)
        {
            if (loadErrors.Count < 50) loadErrors.Add(message);
            Debug.Warning($"AppSystems: {message}");
        }

        private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                Debug.Warning($"AppSystems: partial type load from {assembly.GetName().Name}");
                return ex.Types.Where(type => type != null).Cast<Type>();
            }
            catch (Exception ex)
            {
                Debug.Warning($"AppSystems: skipping assembly {assembly.GetName().Name}", ex);
                return [];
            }
        }
    }
}
