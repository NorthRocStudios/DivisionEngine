//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Scripting;
using DivisionEngine.Serialization;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;

namespace DivisionEngine
{
    /// <summary>
    /// Stores all entities, components, and systems. This is the main ECS API.
    /// </summary>
    public class World
    {
        /// <summary>
        /// The name of this world.
        /// </summary>
        public string Name { get; set; }

        /// <summary>
        /// All entities in the world.
        /// </summary>
        public HashSet<uint> entities;

        /// <summary>
        /// Next ID used to register a new entity.
        /// </summary>
        public uint NextEntityId { get; set; }

        /// <summary>
        /// The project asset file this world is stored in, or null when the world has
        /// never been saved. Editor persistence state, not ECS data.
        /// </summary>
        public WorldFile? File { get; set; }

        /// <summary>
        /// Whether this world participates in simulation and rendering. A disabled world
        /// stays loaded and editable; its systems and content are simply skipped.
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// All componenents in the world organized by component type => entity => component data.
        /// </summary>
        public Dictionary<Type, Dictionary<uint, IComponent>> components;

        /// <summary>
        /// All systems in the world.
        /// </summary>
        public List<SystemBase> systems;

        private readonly List<SystemBase> appStartSystems, awakeSystems, 
            updateSystems, editorUpdateSystems, fixedUpdateSystems,
            unloadSystems, appExitSystems, renderSystems;

        private readonly List<string> systemLoadErrors = [];

        // AppStart is app-lifetime, not world-lifetime. Worlds are recreated on project
        // load and script reload, so track which system types already ran it to avoid
        // duplicate static-event subscriptions. Keyed by Assembly instance (weakly) so a
        // recompiled script assembly gets a fresh AppStart even though deterministic
        // builds can emit the same MVID for identical source.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Assembly, HashSet<string>>
            appStartedSystemTypes = [];
        private static readonly Lock appStartGate = new();

        /// <summary>
        /// Human-readable problems encountered while discovering or instantiating systems.
        /// The editor's Systems window surfaces these instead of leaving a missing system
        /// unexplained.
        /// </summary>
        public IReadOnlyList<string> SystemLoadErrors => systemLoadErrors;

        // Guards the entity set and the component stores. The render thread enumerates them
        // (systems' Render) while the editor thread mutates them, so every access takes this
        // lock and queries hand back snapshots instead of live dictionary views.
        private readonly Lock gate = new();

        /// <summary>
        /// Create a new world.
        /// </summary>
        public World(string name)
        {
            Name = name;
            entities = [];
            components = [];
            systems = [];

            awakeSystems = [];
            appStartSystems = [];
            updateSystems = [];
            editorUpdateSystems = [];
            fixedUpdateSystems = [];
            unloadSystems = [];
            appExitSystems = [];
            renderSystems = [];
            NextEntityId = 0;

            RegisterAllSystems();
        }

        #region entities

        /// <summary>
        /// Check if an entity exists in the world.
        /// </summary>
        /// <param name="id">Entity id to check</param>
        /// <returns>Whether the entity exists in the world</returns>
        public bool EntityExists(uint id)
        {
            lock (gate) return entities.Contains(id);
        }

        /// <summary>
        /// Returns a snapshot of every entity id in the world. The array is safe to
        /// enumerate from the editor UI while systems add or remove entities.
        /// </summary>
        public uint[] GetEntityIds()
        {
            lock (gate) return [.. entities];
        }

        /// <summary>
        /// Returns a snapshot of how many entities own each component type.
        /// </summary>
        public Dictionary<Type, int> GetComponentTypeCounts()
        {
            lock (gate)
            {
                Dictionary<Type, int> counts = [];
                foreach ((Type componentType, Dictionary<uint, IComponent> store) in components)
                    counts[componentType] = store.Count;
                return counts;
            }
        }

        /// <summary>
        /// Creates a new entity in the world.
        /// </summary>
        /// <returns>The new entity id created</returns>
        public uint CreateEntity()
        {
            lock (gate)
            {
                uint id = NextEntityId;
                entities.Add(id);
                NextEntityId++;
                return id;
            }
        }

        /// <summary>
        /// Creates a new entity in the world with a transform component.
        /// </summary>
        /// <returns>The new entity id created</returns>
        public uint CreateTransformEntity()
        {
            uint id = CreateEntity();
            AddComponent(id, new Transform());
            return id;
        }

        /// <summary>
        /// Creates a new entity in the world.
        /// </summary>
        /// <param name="name">The name of the entity</param>
        /// <returns>The new entity id created</returns>
        public uint CreateEntity(string name)
        {
            uint id = CreateEntity();
            AddComponent(id, new Name(name));
            return id;
        }

        /// <summary>
        /// Creates a new entity in the world with a transform component.
        /// </summary>
        /// <param name="name">The name of the entity</param>
        /// <returns>The new entity id created</returns>
        public uint CreateTransformEntity(string name)
        {
            uint id = CreateEntity(name);
            AddComponent(id, new Name(name));
            AddComponent(id, new Transform());
            return id;
        }

        /// <summary>
        /// Creates a new entity with all the components and their values as another source entity.
        /// </summary>
        /// <param name="sourceEntityId">Entity source id to clone from</param>
        /// <returns>The duplicated entity id created</returns>
        public uint DuplicateEntity(uint sourceEntityId)
        {
            if (!EntityExists(sourceEntityId)) return sourceEntityId;
            List<IComponent> components = GetAllComponents(sourceEntityId);
            uint id = CreateEntity();

            for (int i = 0; i < components.Count; i++)
            {
                AddComponent(id, components[i].Clone());
                Debug.Error($"Component: {components[i].GetType()}");
            }
            return id;
        }

        /// <summary>
        /// Destroy an entity in the world.
        /// </summary>
        /// <param name="entityId">Entity to destroy</param>
        /// <returns>Whether entity of <paramref name="entityId"/> was destroyed.</returns>
        public bool DestroyEntity(uint entityId)
        {
            lock (gate)
            {
                if (!entities.Remove(entityId)) return false;

                foreach (Type t in components.Keys) components[t].Remove(entityId);
                return true;
            }
        }
        
        /// <summary>
        /// Attempts to get the entity's name from name component.
        /// </summary>
        /// <param name="entityId">Entity to find name for</param>
        /// <returns>Entity name if exists, otherwise empty string</returns>
        public string TryGetEntityName(uint entityId)
        {
            if (HasComponent<Name>(entityId))
            {
                Name nameComp = GetComponent<Name>(entityId)!;
                return nameComp.name!;
            }
            return string.Empty;
        }

        public bool AddEntityWithId(uint id, string? name = null)
        {
            lock (gate)
            {
                if (entities.Contains(id)) return false;
                entities.Add(id);
                if (id >= NextEntityId) NextEntityId = id + 1;
            }

            if (!string.IsNullOrEmpty(name))
                AddComponent(id, new Name(name));
            return true;
        }

        #endregion
        #region systems

        /// <summary>
        /// Searches every assembly the current application can see for classes that
        /// inherit from <see cref="SystemBase"/> and registers them. Script assemblies
        /// from the current load context are searched first; stale collectible script
        /// assemblies left over from an earlier compile are ignored, so a recompiled
        /// system never resolves to the previous assembly's type. Types are deduplicated
        /// by fully-qualified name.
        /// </summary>
        public void RegisterAllSystems()
        {
            systems.Clear();
            appStartSystems.Clear();
            awakeSystems.Clear();
            updateSystems.Clear();
            editorUpdateSystems.Clear();
            fixedUpdateSystems.Clear();
            unloadSystems.Clear();
            appExitSystems.Clear();
            renderSystems.Clear();
            systemLoadErrors.Clear();

            HashSet<string> seenNames = new(StringComparer.Ordinal);

            foreach (Assembly assembly in EnumerateSystemAssemblies())
            {
                foreach (Type type in GetLoadableTypes(assembly))
                {
                    if (!typeof(SystemBase).IsAssignableFrom(type)) continue;
                    if (type.IsAbstract || type.IsInterface) continue;

                    string? fullName = type.FullName;
                    if (fullName == null || !seenNames.Add(fullName)) continue;

                    try
                    {
                        if (Activator.CreateInstance(type) is SystemBase system)
                        {
                            // App systems are created once by AppSystems; a world must not
                            // own a second copy of the editor services.
                            if (system.Scope == SystemScope.App) continue;
                            RegisterSystem(system);
                        }
                        else
                            AddSystemLoadError($"Could not instantiate system '{fullName}'.");
                    }
                    catch (Exception ex)
                    {
                        AddSystemLoadError($"Could not instantiate system '{fullName}': {ex.Message}");
                    }
                }
            }
        }

        /// <summary>
        /// Registers any SystemBase types that are loaded in the current AppDomain
        /// but not already present in this world. Engine systems keep their existing
        /// instances; systems from a previous script assembly are removed and replaced
        /// by the recompiled types so edited code actually runs even when the world is
        /// not reloaded.
        /// </summary>
        public void RegisterNewSystems()
        {
            HashSet<string> currentScriptTypes = GetCurrentScriptSystemTypeNames();

            // Drop systems that came from a previous script assembly. With world reload
            // disabled (or when the old types outlive their collectible context), keeping
            // them would mean edited system code never runs again.
            List<SystemBase> stale = [];
            foreach (SystemBase system in systems)
            {
                Type type = system.GetType();
                AssemblyLoadContext? context = AssemblyLoadContext.GetLoadContext(type.Assembly);
                bool collectible = context is { IsCollectible: true };
                if (!collectible) continue;

                if (!ReferenceEquals(context, ScriptCompilationPipeline.CurrentLoadContext) ||
                    !currentScriptTypes.Contains(type.FullName ?? type.Name))
                {
                    stale.Add(system);
                }
            }

            foreach (SystemBase system in stale)
            {
                Debug.Info($"World: removing stale system '{DescribeSystem(system)}'");
                Execute([system], SystemCallback.Unload, static candidate => candidate.Unload());
                RemoveSystem(system);
            }

            // Match by fully-qualified name, not Type reference.
            Dictionary<string, SystemBase> existingByName = new(StringComparer.Ordinal);
            foreach (SystemBase system in systems)
            {
                string? name = system.GetType().FullName;
                if (name != null) existingByName[name] = system;
            }

            List<SystemBase> newSystems = [];
            foreach (Assembly assembly in EnumerateSystemAssemblies())
            {
                foreach (Type type in GetLoadableTypes(assembly))
                {
                    if (!typeof(SystemBase).IsAssignableFrom(type)) continue;
                    if (type.IsAbstract || type.IsInterface) continue;

                    string? fullName = type.FullName;
                    if (fullName == null) continue;

                    if (existingByName.TryGetValue(fullName, out SystemBase? existing))
                    {
                        // Same class name but a new assembly: this is a recompiled
                        // script. Replace the instance so the new code actually runs.
                        if (ReferenceEquals(existing.GetType().Assembly, type.Assembly)) continue;

                        Debug.Info($"World: replacing recompiled system '{fullName}'");
                        Execute([existing], SystemCallback.Unload, static candidate => candidate.Unload());
                        RemoveSystem(existing);
                        existingByName.Remove(fullName);

                        if (TryCreateSystem(type, fullName, out SystemBase? replacement))
                        {
                            RegisterSystem(replacement!);
                            newSystems.Add(replacement!);
                            existingByName[fullName] = replacement!;
                        }
                        continue;
                    }

                    if (TryCreateSystem(type, fullName, out SystemBase? system))
                    {
                        RegisterSystem(system!);
                        newSystems.Add(system!);
                        existingByName[fullName] = system!;
                    }
                }
            }

            if (newSystems.Count == 0) return;

            Execute(newSystems, SystemCallback.Awake, static system => system.Awake());

            // AppStart is app-lifetime. Only call it for system types that have never
            // started in this process, so replacing the world does not duplicate every
            // static event subscription.
            List<SystemBase> pendingAppStart = [];
            foreach (SystemBase system in newSystems)
                if (TryClaimAppStart(system)) pendingAppStart.Add(system);
            Execute(pendingAppStart, SystemCallback.AppStart, static system => system.AppStart());

            Debug.Info($"World: registered {newSystems.Count} new system(s)");
        }

        /// <summary>
        /// Removes components whose type came from a script assembly that has been
        /// replaced by a recompile and whose type no longer exists in the current
        /// script assemblies. This is the counterpart of the stale-assembly filter in
        /// <see cref="ResolveComponentType"/> for the case where the world is reloaded
        /// from data: a deleted script must not leave dead component instances attached
        /// to entities.
        /// </summary>
        /// <returns>Number of component instances removed.</returns>
        public int RemoveComponentsFromDeletedScripts()
        {
            if (ScriptCompilationPipeline.CurrentLoadContext == null) return 0;

            HashSet<string> liveTypeNames = ScriptAssemblyScope.GetCurrentScriptTypeNames();
            int removed = 0;

            lock (gate)
            {
                foreach (Type componentType in components.Keys.ToList())
                {
                    if (!ScriptAssemblyScope.IsStaleCollectible(componentType.Assembly)) continue;

                    string? fullName = componentType.FullName;
                    if (fullName == null || liveTypeNames.Contains(fullName)) continue;

                    if (!components.Remove(componentType, out Dictionary<uint, IComponent>? instances))
                        continue;

                    removed += instances.Count;
                    Debug.Info($"World: removed {instances.Count} component(s) of deleted script type '{fullName}'");
                }
            }

            return removed;
        }

        private bool TryCreateSystem(Type type, string fullName, out SystemBase? system)
        {
            system = null;
            try
            {
                if (Activator.CreateInstance(type) is SystemBase created)
                {
                    // App systems belong to AppSystems, not to individual worlds. This is
                    // an expected skip, not a load error.
                    if (created.Scope == SystemScope.App) return false;

                    created.World = this;
                    system = created;
                    return true;
                }

                AddSystemLoadError($"Could not instantiate system '{fullName}'.");
                return false;
            }
            catch (Exception ex)
            {
                AddSystemLoadError($"Could not instantiate system '{fullName}': {ex.Message}");
                return false;
            }
        }

        private HashSet<string> GetCurrentScriptSystemTypeNames()
        {
            HashSet<string> names = new(StringComparer.Ordinal);
            ScriptLoadContext? context = ScriptCompilationPipeline.CurrentLoadContext;
            if (context == null) return names;

            foreach (Assembly assembly in context.LoadedAssemblies)
            {
                foreach (Type type in GetLoadableTypes(assembly))
                {
                    if (!typeof(SystemBase).IsAssignableFrom(type)) continue;
                    if (type.IsAbstract || type.IsInterface) continue;
                    if (type.FullName is { } name) names.Add(name);
                }
            }
            return names;
        }

        private void RemoveSystem(SystemBase system)
        {
            systems.Remove(system);
            appStartSystems.Remove(system);
            awakeSystems.Remove(system);
            updateSystems.Remove(system);
            editorUpdateSystems.Remove(system);
            fixedUpdateSystems.Remove(system);
            unloadSystems.Remove(system);
            appExitSystems.Remove(system);
            renderSystems.Remove(system);
        }

        /// <summary>
        /// Registers a system and adds it to the correct callback loops.
        /// </summary>
        /// <param name="system">System to register</param>
        private void RegisterSystem(SystemBase system)
        {
            system.World = this;
            systems.Add(system);

            try
            {
                int priority = system.Priority;
                Type sysBaseType = typeof(SystemBase), sysType = system.GetType();

                if (FindCallback(sysType, "AppStart") is { } appStartInfo && appStartInfo.DeclaringType != sysBaseType)
                    AddWithPriority(appStartSystems, system, priority);
                if (FindCallback(sysType, "Awake") is { } awakeInfo && awakeInfo.DeclaringType != sysBaseType)
                    AddWithPriority(awakeSystems, system, priority);
                if (FindCallback(sysType, "Update") is { } updateInfo && updateInfo.DeclaringType != sysBaseType)
                    AddWithPriority(updateSystems, system, priority);
                if (FindCallback(sysType, "EditorUpdate") is { } editorUpdateInfo && editorUpdateInfo.DeclaringType != sysBaseType)
                    AddWithPriority(editorUpdateSystems, system, priority);
                if (FindCallback(sysType, "FixedUpdate") is { } fixedUpdateInfo && fixedUpdateInfo.DeclaringType != sysBaseType)
                    AddWithPriority(fixedUpdateSystems, system, priority);
                if (FindCallback(sysType, "Unload") is { } unloadInfo && unloadInfo.DeclaringType != sysBaseType)
                    AddWithPriority(unloadSystems, system, priority);
                if (FindCallback(sysType, "AppExit") is { } appExitInfo && appExitInfo.DeclaringType != sysBaseType)
                    AddWithPriority(appExitSystems, system, priority);
                if (FindCallback(sysType, "Render") is { } renderInfo && renderInfo.DeclaringType != sysBaseType)
                    AddWithPriority(renderSystems, system, priority);
            }
            catch (Exception ex)
            {
                AddSystemLoadError(
                    $"Could not inspect callbacks on system '{system.GetType().FullName}': {ex.Message}");
            }
        }

        /// <summary>
        /// Finds an overridable callback by exact name and parameterless signature.
        /// Using the explicit signature avoids AmbiguousMatchException when a system
        /// adds an overload (for example <c>Update(float)</c>).
        /// </summary>
        private static MethodInfo? FindCallback(Type systemType, string name) =>
            systemType.GetMethod(name,
                BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);

        private void AddSystemLoadError(string message)
        {
            if (systemLoadErrors.Count < 50) systemLoadErrors.Add(message);
            Debug.Warning($"World: {message}");
        }

        /// <summary>
        /// Every assembly that may provide live systems. Current script assemblies come
        /// first so a recompiled type always beats a stale copy, and collectible script
        /// assemblies from a previous compile are skipped.
        /// </summary>
        private static IEnumerable<Assembly> EnumerateSystemAssemblies() =>
            ScriptAssemblyScope.EnumerateLiveAssemblies();

        private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                Debug.Warning($"World: partial type load from {assembly.GetName().Name}");
                return ex.Types.Where(type => type != null).Cast<Type>();
            }
            catch (Exception ex)
            {
                Debug.Warning($"World: skipping assembly {assembly.GetName().Name}", ex);
                return [];
            }
        }

        private static void AddWithPriority(List<SystemBase> list, SystemBase system, int priority)
        {
            // Find the correct position to insert based on priority
            int index = 0;
            while (index < list.Count && list[index].Priority < priority) index++;

            if (index < list.Count && list[index].Priority == priority)
            {   // Same priority, add at the end of that priority group
                while (index < list.Count && list[index].Priority == priority) index++;
            }
            list.Insert(index, system);
        }

        /// <summary>
        /// Calls all systems that implement "AppStart". AppStart is application-lifetime:
        /// each system type runs it at most once until <see cref="ResetAppStartTracking"/>
        /// is called (project close).
        /// </summary>
        public void CallAppStart()
        {
            List<SystemBase> pending = [];
            foreach (SystemBase system in appStartSystems)
                if (TryClaimAppStart(system)) pending.Add(system);

            Execute(pending, SystemCallback.AppStart, static system => system.AppStart());
        }

        /// <summary>
        /// Forgets which system types have run AppStart. Called when a project closes so
        /// reopening it starts application-lifetime systems again.
        /// </summary>
        public static void ResetAppStartTracking()
        {
            lock (appStartGate) appStartedSystemTypes.Clear();
        }

        private static bool TryClaimAppStart(SystemBase system)
        {
            Type type = system.GetType();
            lock (appStartGate)
            {
                HashSet<string> started = appStartedSystemTypes.GetOrCreateValue(type.Assembly);
                return started.Add(type.FullName ?? type.Name);
            }
        }

        /// <summary>
        /// Calls all systems that implement "Awake".
        /// </summary>
        public void CallAwake() =>
            Execute(awakeSystems, SystemCallback.Awake, static system => system.Awake());

        /// <summary>
        /// Calls all systems that implement "Update".
        /// </summary>
        public void CallUpdate() =>
            Execute(updateSystems, SystemCallback.Update, static system => system.Update());

        /// <summary>
        /// Calls all systems that implement "EditorUpdate".
        /// </summary>
        public void CallEditorUpdate() =>
            Execute(editorUpdateSystems, SystemCallback.EditorUpdate, static system => system.EditorUpdate());

        /// <summary>
        /// Calls all systems that implement "FixedUpdate".
        /// </summary>
        public void CallFixedUpdate() =>
            Execute(fixedUpdateSystems, SystemCallback.FixedUpdate, static system => system.FixedUpdate());

        /// <summary>
        /// Calls all systems that implement "Unload".
        /// </summary>
        public void CallUnload()
        {
            Execute(unloadSystems, SystemCallback.Unload, static system => system.Unload());

            // Drop any per-world render packet; a closed world must not keep contributing
            // stale geometry if it is still referenced by a render frame.
            Systems.SDFRenderSystem.ForgetWorld(this);
        }

        /// <summary>
        /// Calls all systems that implement "AppExit".
        /// </summary>
        public void CallAppExit() =>
            Execute(appExitSystems, SystemCallback.AppExit, static system => system.AppExit());

        /// <summary>
        /// Calls all systems that implement "Render".
        /// </summary>
        public void CallRender() =>
            Execute(renderSystems, SystemCallback.Render, static system => system.Render());

        /// <summary>
        /// Invokes one callback on every system in <paramref name="systems"/>, timing it
        /// and isolating exceptions. A throwing system is logged and skipped; the rest of
        /// the world keeps running.
        /// </summary>
        private void Execute(
            List<SystemBase> systems, SystemCallback callback, Action<SystemBase> invoke)
        {
            // Every callback runs with its own world as the ambient world. W and any
            // engine helper that resolves a world then address this world, never the
            // editor's currently active one.
            using WorldContext.Scope context = WorldContext.Enter(this);

            for (int i = 0; i < systems.Count; i++)
            {
                SystemBase system = systems[i];
                long start = Stopwatch.GetTimestamp();

                try
                {
                    invoke(system);
                    system.RuntimeStats.RecordSuccess(callback, start);
                }
                catch (Exception ex)
                {
                    bool shouldLog = system.RuntimeStats.RecordFailure(callback, start, ex);
                    if (shouldLog)
                    {
                        Debug.Error(
                            $"System '{DescribeSystem(system)}' threw in {callback}. " +
                            "The engine continued with the remaining systems.", ex);
                    }
                }
            }
        }

        private static string DescribeSystem(SystemBase system)
        {
            Type type = system.GetType();
            return type.FullName ?? type.Name;
        }

        /// <summary>
        /// Gets a system of the specified type from the world.
        /// </summary>
        /// <typeparam name="T">Type of system to retrieve</typeparam>
        /// <returns>The system instance, or null if not found</returns>
        public T? GetSystem<T>() where T : SystemBase
        {
            for (int i = 0; i < systems.Count; i++)
                if (systems[i] is T system)
                    return system;
            return null;
        }

        /// <summary>
        /// Gets a system of the specified type from the world.
        /// </summary>
        /// <param name="systemType">Type of system to retrieve</param>
        /// <returns>The system instance, or null if not found</returns>
        public SystemBase? GetSystem(Type systemType)
        {
            for (int i = 0; i < systems.Count; i++)
                if (systems[i].GetType() == systemType)
                    return systems[i];
            return null;
        }

        /// <summary>
        /// Checks if a system of the specified type exists in the world.
        /// </summary>
        /// <typeparam name="T">Type of system to check</typeparam>
        /// <returns>True if the system exists</returns>
        public bool HasSystem<T>() where T : SystemBase => GetSystem<T>() != null;

        /// <summary>
        /// Checks if a system of the specified type exists in the world.
        /// </summary>
        /// <param name="systemType">Type of system to check</param>
        /// <returns>True if the system exists</returns>
        public bool HasSystem(Type systemType) => GetSystem(systemType) != null;

        #endregion
        #region components

        /// <summary>
        /// Adds a component onto an entity in the world.
        /// </summary>
        /// <typeparam name="T">Component type to add</typeparam>
        /// <param name="entityId">Entity to add component to</param>
        /// <param name="component">Component data to add</param>
        /// <returns>True if the component was added</returns>
        public bool AddComponent<T>(uint entityId, T component) where T : IComponent
        {
            lock (gate)
            {
                if (!entities.Contains(entityId))
                    return false;

                Type type = component.GetType();
                if (components.TryGetValue(type, out Dictionary<uint, IComponent>? store))
                {
                    if (!store.ContainsKey(entityId))
                    {
                        store.Add(entityId, component);
                        return true;
                    }
                    return false;
                }

                components.Add(type, new Dictionary<uint, IComponent>
                {
                    { entityId, component }
                });
                return true;
            }
        }

        /// <summary>
        /// Removes a component from an entity in the world.
        /// </summary>
        /// <typeparam name="T">Component to remove</typeparam>
        /// <param name="entityId">Entity to remove component from</param>
        /// <returns>True if the component was removed</returns>
        public bool RemoveComponent<T>(uint entityId) where T : IComponent
        {
            Type type = typeof(T);
            return RemoveComponent(entityId, type);
        }

        /// <summary>
        /// Removes a component from an entity in the world.
        /// </summary>
        /// <param name="entityId">Entity to remove component from</param>
        /// <param name="type">Type of component to remove</param>
        /// <returns>True if the component was removed</returns>
        public bool RemoveComponent(uint entityId, Type type)
        {
            lock (gate)
            {
                if (!entities.Contains(entityId) || !components.TryGetValue(type, out var value))
                    return false;

                bool removed = value.Remove(entityId);
                if (value.Count < 1)
                    components.Remove(type);
                return removed;
            }
        }

        /// <summary>
        /// Gets a component on an entity.
        /// </summary>
        /// <typeparam name="T">Type of component to get</typeparam>
        /// <param name="entityId">The entity</param>
        /// <returns>The component on the entity</returns>
        public T? GetComponent<T>(uint entityId) where T : IComponent
        {
            Type type = typeof(T);
            lock (gate)
            {
                if (components.TryGetValue(type, out var value) && value.TryGetValue(entityId, out var component))
                    return (T)component;
                return default;
            }
        }

        /// <summary>
        /// Gets a component on an entity.
        /// </summary>
        /// <param name="entityId">The entity</param>
        /// <param name="componentType">Type of component to retrieve (must be IComponent)</param>
        /// <returns>The component on the entity</returns>
        public IComponent? GetComponent(uint entityId, Type componentType)
        {
            lock (gate)
            {
                if (components.TryGetValue(componentType, out var value) && value.TryGetValue(entityId, out var component))
                    return component;
                return default;
            }
        }

        /// <summary>
        /// Gets all components on a specific entity.
        /// </summary>
        /// <param name="entityId">Entity ID to check</param>
        /// <returns>List of all components on entity of <paramref name="entityId"/></returns>
        public List<IComponent> GetAllComponents(uint entityId)
        {
            lock (gate)
            {
                List<IComponent> entityComponents = [];
                foreach (var componentType in components.Values)
                {
                    if (componentType.TryGetValue(entityId, out IComponent? component))
                        entityComponents.Add(component);
                }
                return entityComponents;
            }
        }

        /// <summary>
        /// Appends every component on an entity that is assignable to
        /// <typeparamref name="T"/> to a caller-owned list. Use this instead of
        /// <see cref="GetAllComponents"/> in per-frame code to avoid allocating a list.
        /// </summary>
        /// <typeparam name="T">Base class or interface to match.</typeparam>
        /// <param name="entityId">Entity to inspect.</param>
        /// <param name="results">List to append matches to; the caller clears it.</param>
        public void GetComponentsAssignableTo<T>(uint entityId, List<T> results) where T : class, IComponent
        {
            ArgumentNullException.ThrowIfNull(results);

            lock (gate)
            {
                foreach (Dictionary<uint, IComponent> store in components.Values)
                {
                    if (store.TryGetValue(entityId, out IComponent? component) && component is T typed)
                        results.Add(typed);
                }
            }
        }

        /// <summary>
        /// Checks if an entity has a component of <typeparamref name="T"/>.
        /// </summary>
        /// <typeparam name="T">Type of component to check for</typeparam>
        /// <param name="entityId">Entity ID to check on</param>
        /// <returns>Whether the entity of <paramref name="entityId"/> has a component type <typeparamref name="T"/></returns>
        public bool HasComponent<T>(uint entityId) where T : IComponent => HasComponent(entityId, typeof(T));

        /// <summary>
        /// Checks if an entity has a component of a certain type.
        /// </summary>
        /// <param name="entityId">Entity ID to check on</param>
        /// <param name="type">Component type to check for</param>
        /// <returns>Whether the entity of <paramref name="entityId"/> has a certain component type</returns>
        public bool HasComponent(uint entityId, Type type)
        {
            lock (gate) return components.TryGetValue(type, out var store) && store.ContainsKey(entityId);
        }

        /// <summary>
        /// Whether an entity is switched on. An entity without an <see cref="Enabled"/>
        /// component is enabled, so the component is opt-in and every world authored before
        /// it existed keeps behaving as it did.
        /// </summary>
        /// <param name="entityId">Entity to check</param>
        /// <returns>False only when the entity owns an <see cref="Enabled"/> component whose
        /// <see cref="Enabled.isEnabled"/> is false.</returns>
        public bool IsEntityEnabled(uint entityId)
        {
            // One lock for the whole test: the render thread asks this per entity per frame
            // while the editor thread toggles the value.
            lock (gate)
            {
                return !components.TryGetValue(typeof(Enabled), out Dictionary<uint, IComponent>? store)
                    || !store.TryGetValue(entityId, out IComponent? component)
                    || ((Enabled)component).isEnabled;
            }
        }

        /// <summary>
        /// Adds a component to the world from ComponentData serialized data.
        /// </summary>
        /// <param name="entityId">Entity to add component to</param>
        /// <param name="componentData">ComponentData object to parse and add</param>
        public void AddComponentFromData(uint entityId, ComponentData componentData)
        {
            try
            {
                Type? componentType = ResolveComponentType(componentData);
                if (componentType == null || !typeof(IComponent).IsAssignableFrom(componentType))
                {
                    // Expected after a script asset is deleted: the world snapshot still
                    // mentions the component, but its type no longer exists, so the
                    // component is intentionally dropped instead of being reattached to
                    // a stale copy of the script assembly.
                    Debug.Warning(
                        $"Component type not found: {componentData.TypeName} - the component was dropped.");
                    return;
                }

                if (Activator.CreateInstance(componentType) is not IComponent component)
                {
                    Debug.Error($"Failed to create component: {componentData.TypeName}");
                    return;
                }

                // Worlds saved before clouds became their own component store cloud* fields on
                // Environment. Move those values into a CloudSettings component on load.
                Dictionary<string, string>? legacyCloudProperties = null;
                if (component is Components.Environment)
                {
                    foreach (string key in componentData.Properties.Keys)
                    {
                        if (!key.StartsWith("cloud", StringComparison.Ordinal)) continue;
                        legacyCloudProperties ??= [];
                        legacyCloudProperties[key] = componentData.Properties[key];
                    }
                }

                if (legacyCloudProperties is null)
                {
                    Deserialize.SetComponentProperties(component, componentData.Properties);
                }
                else
                {
                    Dictionary<string, string> environmentProperties = new(componentData.Properties);
                    foreach (string key in legacyCloudProperties.Keys) environmentProperties.Remove(key);
                    Deserialize.SetComponentProperties(component, environmentProperties);
                }

                MethodInfo? addMethod = GetType().GetMethod("AddComponent")!
                    .MakeGenericMethod(componentType);
                addMethod.Invoke(this, [entityId, component]);

                if (legacyCloudProperties is not null && !HasComponent<Components.CloudSettings>(entityId))
                {
                    var migratedClouds = new Components.CloudSettings();
                    // Retired flat Environment cloud fields no longer exist on the component; ignore
                    // them instead of warning for every value in an older world.
                    Dictionary<string, string> retainedProperties = new();
                    foreach ((string key, string value) in legacyCloudProperties)
                    {
                        if (typeof(Components.CloudSettings).GetField(key,
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) is not null)
                            retainedProperties[key] = value;
                    }
                    if (retainedProperties.Count > 0)
                    {
                        Deserialize.SetComponentProperties(migratedClouds, retainedProperties);
                        AddComponent(entityId, migratedClouds);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.Error($"Failed to load component {componentData.TypeName}", ex);
            }
        }

        /// <summary>
        /// Resolves a component type from serialized data. Resolution is limited to
        /// assemblies that are still live: the current script load context is searched
        /// before the general AppDomain scan, and collectible script assemblies left
        /// over from a previous compile are ignored. Without that filter a component
        /// whose script asset was deleted would resolve against the stale assembly and
        /// survive the world reload that follows a recompile.
        /// </summary>
        private static Type? ResolveComponentType(ComponentData componentData) =>
            ScriptAssemblyScope.TryResolveComponentType(
                componentData.TypeName, componentData.AssemblyName, out Type? componentType)
                ? componentType
                : null;

        #endregion
        #region queries

        /// <summary>
        /// Queries the world to find entities with a component.
        /// </summary>
        /// <typeparam name="T">Type of components to find</typeparam>
        /// <returns>All entities with component type <typeparamref name="T"/></returns>
        public IEnumerable<uint> Query<T>() where T : IComponent
        {
            Type type = typeof(T);
            lock (gate)
            {
                // Snapshot rather than a live KeyCollection: the render thread enumerates
                // queries while the editor thread adds/removes entities, and a live view would
                // throw "Collection was modified" mid-frame.
                if (components.TryGetValue(type, out Dictionary<uint, IComponent>? value))
                    return [.. value.Keys];
                return [];
            }
        }

        /// <summary>
        /// Queries the world to find entities with certain component types.
        /// </summary>
        /// <param name="componentTypes">Component types to discover</param>
        /// <returns>List of entities with component types</returns>
        public IEnumerable<uint> Query(params Type[] componentTypes)
        {
            if (componentTypes.Length == 0) return [];

            lock (gate)
            {
                if (!components.TryGetValue(componentTypes[0], out Dictionary<uint, IComponent>? first))
                    return [];

                List<uint> result = [.. first.Keys];
                for (int i = 1; i < componentTypes.Length; i++)
                {
                    if (!components.TryGetValue(componentTypes[i], out Dictionary<uint, IComponent>? other))
                        return [];

                    HashSet<uint> set = [.. other.Keys];
                    result.RemoveAll(id => !set.Contains(id));
                }
                return result;
            }
        }

        /// <summary>
        /// Queries the world to find entities with component types and returns the component data.
        /// </summary>
        /// <typeparam name="T">Type of component to search for</typeparam>
        /// <returns>Tuple of (entityID, T component)</returns>
        public IEnumerable<(uint, T)> QueryData<T>() where T : IComponent
        {
            List<(uint, T)> results = [];
            lock (gate)
            {
                if (components.TryGetValue(typeof(T), out Dictionary<uint, IComponent>? store))
                {
                    foreach (KeyValuePair<uint, IComponent> kvp in store)
                        results.Add((kvp.Key, (T)kvp.Value));
                }
            }
            return results;
        }

        /// <summary>
        /// Queries the world to find entities with component types and returns the component data.
        /// </summary>
        /// <typeparam name="T1">First type of component to search for</typeparam>
        /// <typeparam name="T2">Second type of component to search for</typeparam>
        /// <returns>Tuple of (entityID, T1 component, T2 component)</returns>
        public IEnumerable<(uint, T1, T2)> QueryData<T1, T2>()
            where T1 : IComponent where T2 : IComponent
        {
            List<(uint, T1, T2)> results = [];
            lock (gate)
            {
                if (components.TryGetValue(typeof(T1), out Dictionary<uint, IComponent>? store1) &&
                    components.TryGetValue(typeof(T2), out Dictionary<uint, IComponent>? store2))
                {
                    foreach (KeyValuePair<uint, IComponent> kvp in store1)
                    {
                        if (!store2.TryGetValue(kvp.Key, out IComponent? second)) continue;
                        results.Add((kvp.Key, (T1)kvp.Value, (T2)second));
                    }
                }
            }
            return results;
        }

        /// <summary>
        /// Queries all entities that have components of the specified types and returns their identifiers along with
        /// the associated component instances.
        /// </summary>
        /// <remarks>The returned sequence includes only entities that have all three specified component
        /// types. The order of the results is not guaranteed.</remarks>
        /// <typeparam name="T1">The type of the first component to query. Must implement <see cref="IComponent"/>.</typeparam>
        /// <typeparam name="T2">The type of the second component to query. Must implement <see cref="IComponent"/>.</typeparam>
        /// <typeparam name="T3">The type of the third component to query. Must implement <see cref="IComponent"/>.</typeparam>
        /// <returns>An enumerable collection of tuples, each containing the entity identifier and the corresponding instances of
        /// <typeparamref name="T1"/>, <typeparamref name="T2"/>, and <typeparamref name="T3"/> for entities that
        /// possess all specified components.</returns>
        public IEnumerable<(uint, T1, T2, T3)> QueryData<T1, T2, T3>()
            where T1 : IComponent where T2 : IComponent where T3 : IComponent
        {
            List<(uint, T1, T2, T3)> results = [];
            lock (gate)
            {
                if (components.TryGetValue(typeof(T1), out Dictionary<uint, IComponent>? store1) &&
                    components.TryGetValue(typeof(T2), out Dictionary<uint, IComponent>? store2) &&
                    components.TryGetValue(typeof(T3), out Dictionary<uint, IComponent>? store3))
                {
                    foreach (KeyValuePair<uint, IComponent> kvp in store1)
                    {
                        if (!store2.TryGetValue(kvp.Key, out IComponent? second)) continue;
                        if (!store3.TryGetValue(kvp.Key, out IComponent? third)) continue;
                        results.Add((kvp.Key, (T1)kvp.Value, (T2)second, (T3)third));
                    }
                }
            }
            return results;
        }

        /// <summary>
        /// Returns an enumerable collection of entity IDs and their associated components matching the specified
        /// component types.
        /// </summary>
        /// <remarks>The order of components in the returned array matches the order of the specified
        /// component types. This method performs a query for entities that have all the requested component types and
        /// yields their IDs along with the corresponding components.</remarks>
        /// <param name="componentTypes">An array of component types to query for. Each entity in the result will have all of these component types
        /// present. Cannot be null or contain null elements.</param>
        /// <returns>An enumerable sequence of tuples, each containing the entity ID and an array of components corresponding to
        /// the specified types. The sequence is empty if no entities match the query.</returns>
        public IEnumerable<(uint, IComponent[])> QueryData(params Type[] componentTypes)
        {
            if (componentTypes.Length == 0) return [];

            lock (gate)
            {
                if (!components.TryGetValue(componentTypes[0], out Dictionary<uint, IComponent>? first))
                    return [];

                List<(uint, IComponent[])> results = [];
                foreach (KeyValuePair<uint, IComponent> kvp in first)
                {
                    IComponent[] row = new IComponent[componentTypes.Length];
                    row[0] = kvp.Value;

                    bool complete = true;
                    for (int i = 1; i < componentTypes.Length; i++)
                    {
                        if (!components.TryGetValue(componentTypes[i], out Dictionary<uint, IComponent>? store) ||
                            !store.TryGetValue(kvp.Key, out IComponent? component))
                        {
                            complete = false;
                            break;
                        }
                        row[i] = component;
                    }

                    if (complete) results.Add((kvp.Key, row));
                }
                return results;
            }
        }

        #endregion
        #region cloning

        /// <summary>
        /// Creates a deep copy of this world.
        /// </summary>
        /// <returns>A new world with cloned entities and components</returns>
        public World Clone()
        {
            // The editor camera belongs to the editor, not to the world snapshot. Skip it
            // instead of destroying it in the live world - Clone() must not mutate this world.
            World newWorld = new World($"{Name}_Copy")
            {
                NextEntityId = NextEntityId,
                File = File?.Clone(),
                Enabled = Enabled,
            };

            // Copy all entities, keeping their original IDs. Restoring a snapshot then cannot
            // permute IDs (which used to invalidate undo history, selection and per-entity caches).
            foreach (uint oldEntityId in entities)
            {
                if (oldEntityId == EditorCamera.EditorCameraId) continue;

                uint newEntityId = oldEntityId;
                newWorld.AddEntityWithId(newEntityId);
                
                if (HasComponent<Name>(oldEntityId)) // Copy name component if it exists
                {
                    Name oldName = GetComponent<Name>(oldEntityId)!;
                    newWorld.AddComponent(newEntityId, new Name(oldName.name ?? string.Empty));
                }
            }

            // Copy all components (except Name, already handled)
            foreach (var componentType in components.Keys)
            {
                if (componentType == typeof(Name)) continue;

                foreach (var kvp in components[componentType])
                {
                    uint oldEntityId = kvp.Key;
                    if (oldEntityId == EditorCamera.EditorCameraId) continue;

                    IComponent oldComponent = kvp.Value;
                    IComponent clonedComponent = oldComponent.Clone();
                    newWorld.AddComponent(oldEntityId, clonedComponent);
                }
            }

            // Note: systems are automatically registered and do not need to be cloned
            return newWorld;
        }

        /// <summary>
        /// Restores this world's state from another world (preserving entity IDs).
        /// </summary>
        /// <param name="sourceWorld">The source world to restore from</param>
        public void RestoreFrom(World sourceWorld)
        {
            // The editor camera is editor state, not saved world state: preserve it (and its
            // transform) across the restore instead of deleting it.
            Dictionary<Type, IComponent>? editorCameraComponents = null;
            if (EntityExists(EditorCamera.EditorCameraId))
                editorCameraComponents = GetClonedComponents(EditorCamera.EditorCameraId);

            // Clear current world state
            entities.Clear();
            components.Clear();
            NextEntityId = sourceWorld.NextEntityId;

            // Copy all entities
            foreach (uint entityId in sourceWorld.entities)
            {
                if (entityId == EditorCamera.EditorCameraId) continue;

                entities.Add(entityId);

                // Copy name component if it exists
                if (sourceWorld.HasComponent<Name>(entityId))
                {
                    Name sourceName = sourceWorld.GetComponent<Name>(entityId)!;
                    AddComponent(entityId, new Name(sourceName.name ?? string.Empty));
                }
            }

            // Copy all other components
            foreach (Type componentType in sourceWorld.components.Keys)
            {
                if (componentType == typeof(Name)) continue;

                foreach (var kvp in sourceWorld.components[componentType])
                {
                    uint entityId = kvp.Key;
                    if (entityId == EditorCamera.EditorCameraId) continue;

                    IComponent sourceComponent = kvp.Value;
                    IComponent clonedComponent = sourceComponent.Clone();
                    AddComponent(entityId, clonedComponent);
                }
            }

            // Re-attach the editor camera that was preserved above
            if (editorCameraComponents != null)
            {
                entities.Add(EditorCamera.EditorCameraId);
                foreach (var kv in editorCameraComponents)
                    AddComponent(EditorCamera.EditorCameraId, kv.Value);
            }
        }

        /// <summary>
        /// Gets a dictionary of components cloned from an entity, organized by type.
        /// </summary>
        /// <param name="entityId">Entity to clone components</param>
        /// <returns>Ordered dictionary of cloned components</returns>
        public Dictionary<Type, IComponent> GetClonedComponents(uint entityId)
        {
            Dictionary<Type, IComponent> dict = [];
            foreach (var kv in components)
                if (kv.Value.TryGetValue(entityId, out var comp))
                    dict[kv.Key] = comp.Clone();
            return dict;
        }

        #endregion
    }
}
