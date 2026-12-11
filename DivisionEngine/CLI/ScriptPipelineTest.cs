//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.Components.Lights;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Assets;
using DivisionEngine.Projects.Scripting;
using DivisionEngine.Serialization;
using DivisionEngine.Settings;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Environment = System.Environment;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Headless checks for the runtime script compilation pipeline: implicit usings,
    /// player/editor assemblies, component discovery, system registration, automatic
    /// recompilation after files change, failure diagnostics and recovery, and
    /// per-system exception isolation. Invoked as
    /// <c>DivisionEngine.Editor.exe --cli scripttest</c>.
    /// </summary>
    internal static class ScriptPipelineTest
    {
        private const string ProjectName = "ScriptPipelineTest";
        private const string ComponentName = "PipelineTestComponent";
        private const string SystemName = "SunRotationSystem";
        private const string EditorSystemName = "EditorProbeSystem";

        /// <summary>
        /// A second version of <see cref="ComponentName"/> used to verify that a script
        /// recreated under the same type name exposes the new type, not the stale copy
        /// left behind by the previous compile.
        /// </summary>
        private static readonly string RecreatedComponentSource = $$"""
            using DivisionEngine;
            using DivisionEngine.Components.FieldAttributes;

            public class {{ComponentName}} : IComponent
            {
                [Range(0f, 1f)] public float demoValue = 0.5f;
                public int revision = 2;

                public IComponent Clone() => new {{ComponentName}}
                {
                    demoValue = demoValue,
                    revision = revision,
                };
            }
            """;

        private const string ManifestRaceSystemSource = """
            using DivisionEngine;

            public class ManifestRaceSystem : SystemBase
            {
                public static int UpdateCalls;
                public override void Update() => UpdateCalls++;
            }
            """;

        private static int passed;
        private static int failed;

        /// <summary>Runs the script pipeline checks. Exits 1 when any check fails.</summary>
        public static bool Run(string[] args)
        {
            passed = 0;
            failed = 0;

            Console.WriteLine("divisioncli scripttest: runtime script compilation pipeline checks");

            string outputRoot = GetString(args, "--out",
                Path.Combine(Environment.CurrentDirectory, "artifacts", "script-pipeline"));
            string? importedProject = GetOptionalString(args, "--project");

            try
            {
                ScriptCompilationPipeline.SetCompiler(new RoslynScriptCompiler());

                if (!string.IsNullOrWhiteSpace(importedProject))
                {
                    RunImportedProject(importedProject, outputRoot);
                }
                else
                {
                    RunGeneratedProject(outputRoot);
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.Error.WriteLine($"scripttest: FAILED with an exception: {ex}");
            }
            finally
            {
                if (ProjectManager.IsCurrentLoaded) ProjectManager.CloseProject();
            }

            Console.WriteLine($"scripttest: {passed} passed, {failed} failed");
            DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
            return true;
        }

        #region generated project

        private static void RunGeneratedProject(string outputRoot)
        {
            string projectDirectory = Path.Combine(outputRoot, ProjectName);
            PrepareProject(projectDirectory, sunVersion: 1);

            List<ScriptCompilationProgress> progress = [];
            object progressLock = new();
            void OnProgress(ScriptCompilationProgress value)
            {
                lock (progressLock) progress.Add(value);
            }

            ScriptCompilationPipeline.CompilationProgress += OnProgress;
            ScriptCompileResult? firstResult;
            try
            {
                firstResult = LoadProjectAndWait(projectDirectory, out string? loadError);
            }
            finally
            {
                ScriptCompilationPipeline.CompilationProgress -= OnProgress;
            }

            Check("project loads", firstResult != null, "project did not load");
            if (firstResult == null)
                return;

            Check("scripts compile without explicit System usings", firstResult.Success,
                FormatDiagnostics(firstResult));
            Check("implicit usings report progress", CheckProgress(progress, progressLock));
            Check("player assembly is loaded", ScriptCompilationPipeline.CurrentLoadContext != null,
                "no script load context");

            World world = WorldManager.CurrentWorld!;
            Check("world exists after first compile", world != null, "no current world");
            if (world == null) return;

            SystemBase? system = FindSystem(world, SystemName);
            Check("player system registered", system != null, $"{SystemName} missing from world");
            Check("editor system registered", FindSystem(world, EditorSystemName) != null,
                $"{EditorSystemName} missing from world");

            if (system != null)
            {
                Type systemType = system.GetType();
                Check("system came from the current player assembly",
                    IsFromCurrentScriptAssembly(systemType, ".Player"),
                    $"system assembly is {systemType.Assembly.GetName().Name}");

                Check("AppStart ran for the new system", GetStaticInt(systemType, "AppStartCalls") > 0,
                    "AppStartCalls was 0");
                Check("Awake ran for the new system", GetStaticInt(systemType, "AwakeCalls") > 0,
                    "AwakeCalls was 0");
                Check("all SDK implicit usings are available",
                    GetStaticString(systemType, "ImplicitUsingsProbe") is { Length: > 0 } probe &&
                    probe.Contains("System.Threading.Tasks.Task", StringComparison.Ordinal) &&
                    probe.Contains("System.Linq.Enumerable", StringComparison.Ordinal) &&
                    probe.Contains("System.IO.File", StringComparison.Ordinal) &&
                    probe.Contains("System.Net.Http.HttpClient", StringComparison.Ordinal),
                    GetStaticString(systemType, "ImplicitUsingsProbe") ?? "probe was null");

                Check("Update runs and rotates the default sun", CheckSunRotation(world, systemType));
                Check("EditorUpdate runs", CheckCallbackCount(world, systemType,
                    "EditorUpdateCalls", () => world.CallEditorUpdate()));
                Check("FixedUpdate runs", CheckCallbackCount(world, systemType,
                    "FixedUpdateCalls", () => world.CallFixedUpdate()));
                Check("Render runs", CheckCallbackCount(world, systemType,
                    "RenderCalls", () => world.CallRender()));
                Check("runtime stats count Update calls",
                    system.RuntimeStats.GetCallCount(SystemCallback.Update) > 0,
                    "stats did not record Update");
            }

            Check("component script type is loadable", CheckComponent(world, out string? componentError),
                componentError ?? string.Empty);

            ScriptCompileResult? manualResult = WaitForCompile(
                () => _ = ScriptCompilationPipeline.RefreshAndCompileAsync(),
                out string? manualError);
            Check("manual recompile completes", manualResult?.Success == true,
                manualError ?? FormatDiagnostics(manualResult));
            Check("manual recompile reaches 100% progress",
                ScriptCompilationPipeline.LastProgress.ClampedFraction >= 0.99f,
                $"last progress was {ScriptCompilationPipeline.LastProgress}");

            ScriptCompileResult? secondResult = WaitForAutoCompile(
                () => WriteSunSystem(projectDirectory, version: 2), out string? reloadError);
            Check("editing an open script auto-recompiles", secondResult?.Success == true,
                reloadError ?? FormatDiagnostics(secondResult));

            if (secondResult?.Success == true)
            {
                World reloaded = WorldManager.CurrentWorld!;
                SystemBase? updated = FindSystem(reloaded, SystemName);
                Check("recompiled system replaces the previous instance", updated != null,
                    $"{SystemName} missing after reload");

                if (updated != null)
                {
                    Type type = updated.GetType();
                    Check("recompiled system uses the new assembly",
                        IsFromCurrentScriptAssembly(type, ".Player"),
                        $"system assembly is {type.Assembly.GetName().Name}");
                    Check("recompiled system runs the new code", GetStaticInt(type, "Version") == 2,
                        $"Version is {GetStaticInt(type, "Version")}");
                    Check("world has exactly one instance of the system",
                        reloaded.systems.Count(s => s.GetType().Name == SystemName) == 1,
                        "duplicate system instances found");
                }
            }

            ScriptCompileResult? brokenResult = WaitForAutoCompile(
                () => WriteBrokenSunSystem(projectDirectory), out string? brokenError);
            Check("compile error is reported", brokenResult?.Success == false,
                brokenError ?? "broken script unexpectedly compiled");
            Check("compile error points at the script",
                brokenResult?.Diagnostics.Any(d =>
                    d.Severity == ScriptDiagnosticSeverity.Error &&
                    (d.FilePath?.EndsWith("SunRotationSystem.cs", StringComparison.OrdinalIgnoreCase) ?? false)) == true,
                FormatDiagnostics(brokenResult));

            World afterFailure = WorldManager.CurrentWorld!;
            SystemBase? stillRunning = FindSystem(afterFailure, SystemName);
            Check("previous world keeps running after a failed compile",
                stillRunning != null && CheckSunRotation(afterFailure, stillRunning.GetType()),
                "the previous system stopped working");

            ScriptCompileResult? fixedResult = WaitForAutoCompile(
                () => WriteSunSystem(projectDirectory, version: 3), out string? fixError);
            Check("fixing the script recovers", fixedResult?.Success == true,
                fixError ?? FormatDiagnostics(fixedResult));

            if (fixedResult?.Success == true)
            {
                SystemBase? recovered = FindSystem(WorldManager.CurrentWorld!, SystemName);
                Check("recovered system runs version 3",
                    recovered != null && GetStaticInt(recovered.GetType(), "Version") == 3,
                    "recovered system is stale");
            }

            // Some projects turn world reload off to keep scene state while iterating.
            // The system instances must still be replaced, or edited code never runs.
            bool originalReloadSetting = DivisionEngine.Settings.EngineSettings.Instance.ReloadWorldOnRecompile;
            try
            {
                DivisionEngine.Settings.EngineSettings.Instance.ReloadWorldOnRecompile = false;
                World beforeNoReload = WorldManager.CurrentWorld!;
                SystemBase? beforeSystem = FindSystem(beforeNoReload, SystemName);

                ScriptCompileResult? noReloadResult = WaitForAutoCompile(
                    () => WriteSunSystem(projectDirectory, version: 4), out string? noReloadError);
                Check("recompiling with world reload disabled succeeds", noReloadResult?.Success == true,
                    noReloadError ?? FormatDiagnostics(noReloadResult));

                World afterNoReload = WorldManager.CurrentWorld!;
                SystemBase? replaced = FindSystem(afterNoReload, SystemName);
                Check("world is preserved when reload is disabled",
                    ReferenceEquals(beforeNoReload, afterNoReload),
                    "the world instance was replaced");
                Check("edited system code runs with world reload disabled",
                    replaced != null && GetStaticInt(replaced.GetType(), "Version") == 4,
                    "the previous system instance was kept");
                Check("replaced system is a new instance",
                    replaced != null && beforeSystem != null && !ReferenceEquals(replaced, beforeSystem),
                    "the stale system instance was not replaced");
            }
            finally
            {
                DivisionEngine.Settings.EngineSettings.Instance.ReloadWorldOnRecompile = originalReloadSetting;
            }

            ScriptCompileResult? addedResult = WaitForAutoCompile(
                () => WriteAddedLaterSystem(projectDirectory), out string? addError);
            Check("adding a script file auto-recompiles", addedResult?.Success == true,
                addError ?? FormatDiagnostics(addedResult));

            SystemBase? added = FindSystem(WorldManager.CurrentWorld!, "AddedLaterSystem");
            Check("newly added system is registered without reopening the project", added != null,
                "AddedLaterSystem missing");

            ScriptCompileResult? throwingResult = WaitForAutoCompile(
                () => WriteThrowingSystem(projectDirectory), out string? throwingError);
            Check("a system that throws still compiles", throwingResult?.Success == true,
                throwingError ?? FormatDiagnostics(throwingResult));

            Check("one throwing system does not stop the update loop",
                CheckUpdateIsolation(WorldManager.CurrentWorld!));

            Check("system load diagnostics are clean",
                WorldManager.CurrentWorld!.SystemLoadErrors.Count == 0,
                string.Join(" | ", WorldManager.CurrentWorld!.SystemLoadErrors));

            CheckDeletedComponentLifecycle(projectDirectory);
            CheckManifestBuildChangeIsNotLost(projectDirectory);
        }

        /// <summary>
        /// A script file created while the manifest is being built must not be swallowed
        /// by the dirty-flag bookkeeping of the pass that is starting. The manifest has
        /// already scanned the folder at that point, so the change has to earn a
        /// follow-up pass; otherwise the script stays uncompiled until the next asset
        /// change or a project reopen.
        /// </summary>
        private static void CheckManifestBuildChangeIsNotLost(string projectDirectory)
        {
            string path = Path.Combine(projectDirectory, "Assets", "ManifestRaceSystem.cs");
            bool wroteScript = false;

            void OnManifestBuilt(ScriptManifest manifest)
            {
                if (wroteScript) return;
                wroteScript = true;

                File.WriteAllText(path, ManifestRaceSystemSource);

                // Register the file through the same path the assets window uses. The
                // watcher is stopped for this check so the only dirty signal is this
                // one, letting the test prove the compile pass tracks it correctly
                // instead of relying on a delayed watcher event to re-dirty the pass.
                AssetDatabase.RefreshFolder(Path.Combine(projectDirectory, "Assets"));
            }

            // The file watcher would re-dirty the pipeline from a delayed Created
            // event and hide a lost-change bug, so drive the change deterministically.
            AssetDatabase.StopFileWatcher();

            ScriptCompilationPipeline.ManifestBuilt += OnManifestBuilt;
            try
            {
                ScriptCompileResult? firstPass = WaitForCompile(
                    () => _ = ScriptCompilationPipeline.RefreshAndCompileAsync(),
                    out string? firstError);
                Check("manifest-build script change compiles the first pass",
                    firstPass?.Success == true,
                    firstError ?? FormatDiagnostics(firstPass));

                bool registered = WaitUntil(
                    () => WorldManager.CurrentWorld?.systems.Any(
                        system => system.GetType().Name == "ManifestRaceSystem") == true,
                    TimeSpan.FromSeconds(15));

                Check("script created during manifest build earns a follow-up compile",
                    registered,
                    "ManifestRaceSystem was never registered");
            }
            finally
            {
                ScriptCompilationPipeline.ManifestBuilt -= OnManifestBuilt;
                AssetDatabase.StartFileWatcher();
            }
        }

        private static bool WaitUntil(Func<bool> predicate, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (predicate()) return true;
                Thread.Sleep(100);
            }

            return predicate();
        }

        /// <summary>
        /// Deleting a script asset must unload the component types it defined, both
        /// from the live world and from the editor's component discovery. Recreating a
        /// script with the same type name must expose the new type rather than letting
        /// the still-loaded stale copy shadow it. This covers the two failures reported
        /// in issue #339.
        /// </summary>
        private static void CheckDeletedComponentLifecycle(string projectDirectory)
        {
            string assetsDirectory = Path.Combine(projectDirectory, "Assets");
            string componentPath = Path.Combine(assetsDirectory, $"{ComponentName}.cs");

            ScriptLoadContext? originalContext = ScriptCompilationPipeline.CurrentLoadContext;
            Type? staleType = originalContext?
                .GetAssembly($"{ProjectName}.Player")?
                .GetType(ComponentName);
            Check("deletion probe component type is loaded", staleType != null,
                $"{ComponentName} type not found");
            if (staleType == null) return;

            World world = WorldManager.CurrentWorld!;
            uint entityId = world.CreateEntity("DeletedComponentProbe");
            AddComponentFromType(world, entityId, staleType);
            Check("deletion probe component was added", world.HasComponent(entityId, staleType),
                "component was not added to the probe entity");

            ScriptCompileResult? deleteResult = WaitForAutoCompile(() =>
            {
                if (File.Exists(componentPath)) File.Delete(componentPath);
            }, out string? deleteError);
            Check("deleting a component script recompiles", deleteResult?.Success == true,
                deleteError ?? FormatDiagnostics(deleteResult));

            Check("component script assembly became stale after deletion",
                ScriptAssemblyScope.IsStaleCollectible(staleType.Assembly),
                "the old script assembly is still considered current");

            World afterDelete = WorldManager.CurrentWorld!;
            Check("deleted component is removed from the world",
                !afterDelete.components.Keys.Any(type => type.FullName == ComponentName),
                "a component of the deleted script type is still attached");
            Check("deleted component type no longer resolves",
                !ScriptAssemblyScope.TryResolveComponentType(
                    ComponentName, $"{ProjectName}.Player", out _),
                "the stale script assembly still resolves the deleted type");
            Check("deleted component is not offered by Add Component",
                !ScriptAssemblyScope.GetComponentTypes()
                    .Any(type => type.FullName == ComponentName),
                "the stale script type is still in the component list");

            ScriptCompileResult? recreateResult = WaitForAutoCompile(() =>
            {
                File.WriteAllText(componentPath, RecreatedComponentSource);
            }, out string? recreateError);
            Check("recreated component script compiles", recreateResult?.Success == true,
                recreateError ?? FormatDiagnostics(recreateResult));

            Type? currentType = ScriptCompilationPipeline.CurrentLoadContext?
                .GetAssembly($"{ProjectName}.Player")?
                .GetType(ComponentName);
            Check("recreated component type is loaded in the current assembly",
                currentType != null, $"{ComponentName} type not found after recreate");

            if (currentType != null)
            {
                Check("stale component type does not shadow the recreated one",
                    ReferenceEquals(
                        ScriptAssemblyScope.ResolveType(ComponentName, $"{ProjectName}.Player"),
                        currentType),
                    "resolution returned the superseded script type");

                List<Type> offeredTypes = ScriptAssemblyScope.GetComponentTypes();
                Check("Add Component offers the recreated component type",
                    offeredTypes.Any(type => ReferenceEquals(type, currentType)),
                    "the current component type is missing from the list");
                Check("Add Component does not offer the stale component copy",
                    !offeredTypes.Any(type =>
                        type.FullName == ComponentName &&
                        ScriptAssemblyScope.IsStaleCollectible(type.Assembly)),
                    "a superseded script type is still in the component list");

                World afterRecreate = WorldManager.CurrentWorld!;
                uint recreatedEntity = afterRecreate.CreateEntity("RecreatedComponentProbe");
                AddComponentFromType(afterRecreate, recreatedEntity, currentType);
                IComponent? liveComponent = afterRecreate.GetComponent(recreatedEntity, currentType);
                Check("recreated component attaches as the current type",
                    liveComponent != null &&
                    ReferenceEquals(liveComponent.GetType(), currentType),
                    "the component was not created from the recreated type");
            }

            // A project can disable world reload to preserve scene state while
            // iterating. Deleting a script must still remove its components in that
            // mode: the type no longer exists, so keeping the instance would render a
            // dead component forever.
            bool originalReloadSetting = EngineSettings.Instance.ReloadWorldOnRecompile;
            try
            {
                EngineSettings.Instance.ReloadWorldOnRecompile = false;

                World beforeNoReloadDelete = WorldManager.CurrentWorld!;
                ScriptCompileResult? noReloadDelete = WaitForAutoCompile(() =>
                {
                    if (File.Exists(componentPath)) File.Delete(componentPath);
                }, out string? noReloadDeleteError);
                Check("deleting a component script recompiles with world reload disabled",
                    noReloadDelete?.Success == true,
                    noReloadDeleteError ?? FormatDiagnostics(noReloadDelete));

                World afterNoReloadDelete = WorldManager.CurrentWorld!;
                Check("world is preserved when reload is disabled",
                    ReferenceEquals(beforeNoReloadDelete, afterNoReloadDelete),
                    "the world instance was replaced");
                Check("deleted component is pruned even with world reload disabled",
                    !afterNoReloadDelete.components.Keys.Any(
                        type => type.FullName == ComponentName),
                    "the deleted component is still attached to the preserved world");
            }
            finally
            {
                EngineSettings.Instance.ReloadWorldOnRecompile = originalReloadSetting;
            }
        }

        private static void AddComponentFromType(World world, uint entityId, Type componentType)
        {
            if (Activator.CreateInstance(componentType) is not IComponent component) return;
            world.AddComponentFromData(entityId, new ComponentData(component));
        }

        private static void PrepareProject(string projectDirectory, int sunVersion)
        {
            if (Directory.Exists(projectDirectory)) Directory.Delete(projectDirectory, true);
            Directory.CreateDirectory(Path.Combine(projectDirectory, "Assets", "Editor"));
            Directory.CreateDirectory(Path.Combine(projectDirectory, "Assets", "Worlds"));

            // The default world gives the test scripts a real DirectionalLight to rotate.
            WorldManager.CreateDefaultWorld(makeCurrent: true);
            File.WriteAllText(
                Path.Combine(projectDirectory, $"{ProjectName}.divp"),
                Serialize.Default(new DivisionProject(ProjectName)));
            File.WriteAllText(
                Path.Combine(projectDirectory, "Assets", "Worlds", "default.wld"),
                Serialize.Default(WorldData.Current));

            WriteSunSystem(projectDirectory, sunVersion);
            WriteComponent(projectDirectory);
            WriteEditorSystem(projectDirectory);
        }

        private static void WriteSunSystem(string projectDirectory, int version)
        {
            string source = $$"""
                using DivisionEngine;
                using DivisionEngine.Components;
                using DivisionEngine.Components.Lights;
                using DivisionEngine.MathLib;
                using DivisionEngine.MathUtilities;

                // Deliberately does not import System.Collections.Generic: the runtime compiler
                // must inject the same implicit usings as the generated Visual Studio project.
                public class {{SystemName}} : SystemBase
                {
                    public static int Version = {{version}};
                    public static int AppStartCalls;
                    public static int AwakeCalls;
                    public static int UpdateCalls;
                    public static int EditorUpdateCalls;
                    public static int FixedUpdateCalls;
                    public static int RenderCalls;
                    public static int UnloadCalls;
                    public static int AppExitCalls;
                    public static string ImplicitUsingsProbe = ProbeImplicitUsings();

                    private static string ProbeImplicitUsings()
                    {
                        List<string> values =
                        [
                            typeof(Task).FullName ?? string.Empty,
                            typeof(Enumerable).FullName ?? string.Empty,
                            typeof(File).FullName ?? string.Empty,
                            typeof(HttpClient).FullName ?? string.Empty,
                            typeof(DateTime).FullName ?? string.Empty,
                            typeof(System.Threading.Thread).FullName ?? string.Empty,
                        ];
                        return string.Join("|", values);
                    }

                    public override int Priority => -5;

                    public override void AppStart() => AppStartCalls++;
                    public override void Awake() => AwakeCalls++;

                    public override void Update()
                    {
                        UpdateCalls++;
                        IEnumerable<uint> light = W.Query<DirectionalLight>();
                        foreach (var item in light)
                        {
                            Transform? t = W.GetComponent<Transform>(item);
                            if (t == null) return;
                            float3 euler = t.rotation.QuaternionToEuler();
                            euler.x += 0.1f;
                            float4 q = euler.EulerToQuaternion();
                            t.rotation = q;
                            break;
                        }
                    }

                    public override void EditorUpdate() => EditorUpdateCalls++;
                    public override void FixedUpdate() => FixedUpdateCalls++;
                    public override void Render() => RenderCalls++;
                    public override void Unload() => UnloadCalls++;
                    public override void AppExit() => AppExitCalls++;
                }
                """;
            File.WriteAllText(Path.Combine(projectDirectory, "Assets", $"{SystemName}.cs"), source);
        }

        private static void WriteBrokenSunSystem(string projectDirectory)
        {
            string source = $$"""
                using DivisionEngine;

                public class {{SystemName}} : SystemBase
                {
                    public override void Update()
                    {
                        this is intentionally not valid C#
                    }
                }
                """;
            File.WriteAllText(Path.Combine(projectDirectory, "Assets", $"{SystemName}.cs"), source);
        }

        private static void WriteComponent(string projectDirectory)
        {
            string source = $$"""
                using DivisionEngine;
                using DivisionEngine.Components.FieldAttributes;

                public class {{ComponentName}} : IComponent
                {
                    [Range(0f, 1f)] public float demoValue = 0.5f;
                    public int serializedValue = 7;

                    public IComponent Clone() => new {{ComponentName}}
                    {
                        demoValue = demoValue,
                        serializedValue = serializedValue,
                    };
                }
                """;
            File.WriteAllText(Path.Combine(projectDirectory, "Assets", $"{ComponentName}.cs"), source);
        }

        private static void WriteEditorSystem(string projectDirectory)
        {
            string source = $$"""
                using DivisionEngine;

                public class {{EditorSystemName}} : SystemBase
                {
                    public static int UpdateCalls;
                    public override void Update() => UpdateCalls++;
                }
                """;
            File.WriteAllText(
                Path.Combine(projectDirectory, "Assets", "Editor", $"{EditorSystemName}.cs"), source);
        }

        private static void WriteAddedLaterSystem(string projectDirectory)
        {
            string source = """
                using DivisionEngine;

                public class AddedLaterSystem : SystemBase
                {
                    public static int UpdateCalls;
                    public override void Update() => UpdateCalls++;
                }
                """;
            File.WriteAllText(
                Path.Combine(projectDirectory, "Assets", "AddedLaterSystem.cs"), source);
        }

        private static void WriteThrowingSystem(string projectDirectory)
        {
            string source = """
                using DivisionEngine;
                using System;

                public class ThrowingSystem : SystemBase
                {
                    public override void Update() =>
                        throw new InvalidOperationException("deliberate script test failure");
                }
                """;
            File.WriteAllText(
                Path.Combine(projectDirectory, "Assets", "ThrowingSystem.cs"), source);
        }

        #endregion

        #region imported project

        private static void RunImportedProject(string sourceProject, string outputRoot)
        {
            string sourceAssets = Path.Combine(sourceProject, "Assets");
            if (!Directory.Exists(sourceAssets))
            {
                failed++;
                Console.Error.WriteLine($"scripttest: '{sourceProject}' has no Assets folder.");
                return;
            }

            string projectDirectory = Path.Combine(outputRoot, "ImportedProject");
            if (Directory.Exists(projectDirectory)) Directory.Delete(projectDirectory, true);
            Directory.CreateDirectory(Path.Combine(projectDirectory, "Assets"));

            int copied = 0;
            foreach (string source in Directory.EnumerateFiles(sourceAssets, "*.cs", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(sourceAssets, source);
                string destination = Path.Combine(projectDirectory, "Assets", relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(source, destination, overwrite: true);
                copied++;
            }

            Console.WriteLine($"scripttest: imported {copied} script(s) from '{sourceProject}'");

            WorldManager.CreateDefaultWorld(makeCurrent: true);
            Directory.CreateDirectory(Path.Combine(projectDirectory, "Assets", "Worlds"));
            File.WriteAllText(
                Path.Combine(projectDirectory, $"{ProjectName}.divp"),
                Serialize.Default(new DivisionProject(ProjectName)));
            File.WriteAllText(
                Path.Combine(projectDirectory, "Assets", "Worlds", "default.wld"),
                Serialize.Default(WorldData.Current));

            ScriptCompileResult? result = LoadProjectAndWait(projectDirectory, out string? loadError);
            Check("imported project loads", result != null, loadError ?? "project did not load");
            if (result == null) return;

            Check("imported project scripts compile", result.Success, FormatDiagnostics(result));
            if (!result.Success) return;

            ScriptLoadContext? context = ScriptCompilationPipeline.CurrentLoadContext;
            Check("imported project assembly is loaded", context != null, "no script load context");
            if (context == null) return;

            World world = WorldManager.CurrentWorld!;
            Check("imported world exists", world != null, "no current world");
            if (world == null) return;

            List<Type> systemTypes = [];
            List<Type> componentTypes = [];
            foreach (Assembly assembly in context.LoadedAssemblies)
            {
                foreach (Type type in SafeGetTypes(assembly))
                {
                    if (typeof(SystemBase).IsAssignableFrom(type) && !type.IsAbstract)
                        systemTypes.Add(type);
                    if (typeof(IComponent).IsAssignableFrom(type) && !type.IsAbstract)
                        componentTypes.Add(type);
                }
            }

            Check("imported project has script systems", systemTypes.Count > 0,
                "no SystemBase types found");
            Check("imported project has script components", componentTypes.Count > 0,
                "no IComponent types found");

            foreach (Type systemType in systemTypes)
            {
                SystemBase? system = world.systems.FirstOrDefault(
                    candidate => candidate.GetType().FullName == systemType.FullName);
                Check($"system '{systemType.Name}' is registered", system != null,
                    "not present in world");
                if (system != null)
                {
                    Check($"system '{systemType.Name}' comes from the current assembly",
                        ReferenceEquals(system.GetType().Assembly, systemType.Assembly),
                        "stale system instance");
                }
            }

            foreach (Type componentType in componentTypes)
            {
                Check($"component '{componentType.Name}' is constructible and cloneable",
                    TryExerciseComponent(componentType, out string? error), error ?? string.Empty);
            }

            Check("imported project update loop runs without throwing",
                CheckImportedUpdate(world), "a system threw during Update");

            SystemBase? importedNewSystem = world.systems.FirstOrDefault(
                system => system.GetType().Name == "NewSystem");
            if (importedNewSystem != null)
            {
                Check("imported NewSystem rotates the sun",
                    CheckSunRotates(world), "sun rotation did not change");
            }

            Check("imported project load diagnostics are clean",
                world.SystemLoadErrors.Count == 0,
                string.Join(" | ", world.SystemLoadErrors));
        }

        private static bool CheckSunRotates(World world)
        {
            Transform? sun = null;
            foreach ((uint id, Transform transform) in world.QueryData<Transform>())
            {
                if (!world.HasComponent<DirectionalLight>(id)) continue;
                sun = transform;
                break;
            }

            if (sun == null) return false;

            float4 before = sun.rotation;
            try
            {
                world.CallUpdate();
            }
            catch
            {
                return false;
            }

            float4 after = sun.rotation;
            return before.x != after.x || before.y != after.y ||
                   before.z != after.z || before.w != after.w;
        }

        private static bool CheckImportedUpdate(World world)
        {
            try
            {
                world.CallUpdate();
                world.CallEditorUpdate();
                world.CallFixedUpdate();
                world.CallRender();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryExerciseComponent(Type componentType, out string? error)
        {
            error = null;
            try
            {
                if (Activator.CreateInstance(componentType) is not IComponent component)
                {
                    error = "could not instantiate";
                    return false;
                }

                IComponent clone = component.Clone();
                if (clone == null || clone.GetType() != componentType)
                {
                    error = "Clone returned a different type";
                    return false;
                }

                Dictionary<string, string> properties = Serialize.Component(component);
                if (properties == null)
                {
                    error = "component did not serialize";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                error = $"{ex.GetType().Name}: {ex.Message}";
                return false;
            }
        }

        #endregion

        #region checks

        private static bool CheckProgress(
            List<ScriptCompilationProgress> progress, object progressLock)
        {
            ScriptCompilationProgress[] snapshot;
            lock (progressLock) snapshot = [.. progress];

            if (snapshot.Length < 4) return false;

            // A second automatic pass can start while the first is still being observed,
            // which resets the fraction to zero. Validate each pass independently and
            // require at least one complete pass that reported the player stage.
            List<ScriptCompilationProgress> pass = [];
            bool sawCompletePass = false;

            foreach (ScriptCompilationProgress item in snapshot)
            {
                if (pass.Count > 0 && item.ClampedFraction < pass[^1].ClampedFraction)
                {
                    sawCompletePass |= IsCompletePass(pass);
                    pass.Clear();
                }
                pass.Add(item);
            }

            sawCompletePass |= IsCompletePass(pass);
            return sawCompletePass;
        }

        private static bool IsCompletePass(List<ScriptCompilationProgress> pass)
        {
            if (pass.Count < 2) return false;

            float previous = -1f;
            foreach (ScriptCompilationProgress item in pass)
            {
                if (item.ClampedFraction < previous) return false;
                previous = item.ClampedFraction;
            }

            return pass[0].ClampedFraction <= 0.05f &&
                   pass[^1].ClampedFraction >= 0.99f &&
                   pass.Any(item => item.Stage.Contains("player", StringComparison.OrdinalIgnoreCase));
        }

        private static bool CheckSunRotation(World world, Type systemType)
        {
            uint? sunEntity = null;
            Transform? sun = null;
            foreach ((uint id, Transform transform) in world.QueryData<Transform>())
            {
                if (!world.HasComponent<DirectionalLight>(id)) continue;
                sunEntity = id;
                sun = transform;
                break;
            }

            if (sunEntity == null || sun == null) return false;

            float4 before = sun.rotation;
            int beforeCalls = GetStaticInt(systemType, "UpdateCalls");
            world.CallUpdate();
            int afterCalls = GetStaticInt(systemType, "UpdateCalls");
            float4 after = sun.rotation;

            bool changed = before.x != after.x || before.y != after.y ||
                           before.z != after.z || before.w != after.w;
            return afterCalls > beforeCalls && changed;
        }

        private static bool CheckCallbackCount(
            World world, Type systemType, string counterField, Action call)
        {
            int before = GetStaticInt(systemType, counterField);
            call();
            return GetStaticInt(systemType, counterField) > before;
        }

        private static bool CheckUpdateIsolation(World world)
        {
            SystemBase? sun = FindSystem(world, SystemName);
            SystemBase? throwing = FindSystem(world, "ThrowingSystem");
            if (sun == null || throwing == null) return false;

            Type sunType = sun.GetType();
            int before = GetStaticInt(sunType, "UpdateCalls");

            try
            {
                world.CallUpdate();
            }
            catch
            {
                return false;
            }

            int after = GetStaticInt(sunType, "UpdateCalls");
            return after > before &&
                   throwing.RuntimeStats.FailureCount > 0 &&
                   (throwing.RuntimeStats.LastError?.Contains("deliberate", StringComparison.Ordinal) ?? false);
        }

        private static bool CheckComponent(World world, out string? error)
        {
            error = null;
            ScriptLoadContext? context = ScriptCompilationPipeline.CurrentLoadContext;
            if (context == null)
            {
                error = "no script load context";
                return false;
            }

            Assembly? player = context.GetAssembly($"{ProjectName}.Player");
            Type? type = player?.GetType(ComponentName);
            if (type == null)
            {
                error = $"{ComponentName} type not found";
                return false;
            }

            if (!typeof(IComponent).IsAssignableFrom(type))
            {
                error = "type does not implement IComponent";
                return false;
            }

            return TryExerciseComponent(type, out error);
        }

        private static SystemBase? FindSystem(World world, string name) =>
            world.systems.FirstOrDefault(system => system.GetType().Name == name);

        private static bool IsFromCurrentScriptAssembly(Type type, string suffix)
        {
            ScriptLoadContext? context = ScriptCompilationPipeline.CurrentLoadContext;
            if (context == null) return false;
            foreach (Assembly assembly in context.LoadedAssemblies)
                if (ReferenceEquals(assembly, type.Assembly)) return true;
            return type.Assembly.GetName().Name?.EndsWith(suffix, StringComparison.Ordinal) == true;
        }

        private static int GetStaticInt(Type type, string fieldName)
        {
            FieldInfo? field = type.GetField(fieldName,
                BindingFlags.Public | BindingFlags.Static);
            return field?.GetValue(null) is int value ? value : 0;
        }

        private static string? GetStaticString(Type type, string fieldName)
        {
            FieldInfo? field = type.GetField(fieldName,
                BindingFlags.Public | BindingFlags.Static);
            return field?.GetValue(null) as string;
        }

        private static IEnumerable<Type> SafeGetTypes(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                return ex.Types.Where(type => type != null).Cast<Type>();
            }
        }

        #endregion

        #region harness

        private static ScriptCompileResult? LoadProjectAndWait(
            string projectDirectory, out string? error)
        {
            error = null;
            bool loaded = false;

            ScriptCompileResult? result = WaitForCompile(() =>
            {
                loaded = ProjectManager.LoadProject(projectDirectory);
            }, out error);

            if (!loaded)
            {
                error = "ProjectManager.LoadProject returned false";
                return null;
            }

            return result;
        }

        private static ScriptCompileResult? WaitForAutoCompile(
            Action write, out string? error)
        {
            // Drain any compile already queued by the previous write, then let the file
            // watcher's 50 ms refresh and the pipeline's 500 ms debounce settle.
            Thread.Sleep(750);
            return WaitForCompile(write, out error);
        }

        private static ScriptCompileResult? WaitForCompile(Action trigger, out string? error)
        {
            error = null;
            using ManualResetEventSlim finished = new(false);
            ScriptCompileResult? result = null;

            void OnCompleted(ScriptCompileResult completed)
            {
                result = completed;
                finished.Set();
            }

            ScriptCompilationPipeline.CompilationCompleted += OnCompleted;
            try
            {
                trigger();
                if (!finished.Wait(TimeSpan.FromMinutes(2)))
                {
                    error = "timed out waiting for script compilation";
                    return null;
                }
            }
            finally
            {
                ScriptCompilationPipeline.CompilationCompleted -= OnCompleted;
            }

            // A second debounced pass may follow immediately; drain it before the next
            // test writes another version of the script.
            Thread.Sleep(750);
            return result;
        }

        private static string FormatDiagnostics(ScriptCompileResult? result)
        {
            if (result == null) return "no compile result";
            if (result.Diagnostics.Count == 0)
                return result.Success ? "success" : "failed with no diagnostics";

            return string.Join(Environment.NewLine, result.Diagnostics.Select(d => "    " + d));
        }

        private static void Check(string name, bool condition, string message = "")
        {
            if (condition)
            {
                passed++;
                Console.WriteLine($"  PASS  {name}");
            }
            else
            {
                failed++;
                Console.WriteLine($"  FAIL  {name}: {message}");
            }
        }

        private static string GetString(string[] args, string name, string fallback) =>
            GetOptionalString(args, name) ?? fallback;

        private static string? GetOptionalString(string[] args, string name)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }

        #endregion
    }
}
