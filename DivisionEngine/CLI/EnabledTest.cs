//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DivisionEngine.Audio;
using DivisionEngine.Components;
using DivisionEngine.Components.Audio;
using DivisionEngine.Components.Lights;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Components.SDFs.Primitives;
using DivisionEngine.Editor.Editing;
using DivisionEngine.Editor.Undo;
using DivisionEngine.MathUtilities;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Assets;
using DivisionEngine.Rendering;
using DivisionEngine.Serialization;
using DivisionEngine.Systems;
using Material.Icons;
using Material.Icons.Avalonia;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using EngineEnvironment = DivisionEngine.Components.Environment;
using Environment = System.Environment;
using Math = System.Math;
using Transform = DivisionEngine.Components.Transform;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Headless checks for the <see cref="Enabled"/> component: the renderer, lights, camera,
    /// scene components and terrain stop contributing when an entity is switched off, its audio
    /// goes silent, the editor chrome (world window eye, properties header checkbox) mirrors and
    /// changes the value, and the toggle takes part in undo.
    /// Invoked as <c>DivisionEngine.Editor.exe --cli enabledtest [--ui] [--render]</c>.
    /// </summary>
    internal static class EnabledTest
    {
        private static int passed;
        private static int failed;
        private static int skipped;

        private static bool renderEditorChrome;
        private static bool renderFrame;
        private static string artifactDirectory = string.Empty;

        // Project scaffold used by the audio check: a real (tiny) WAV asset is the only way to
        // exercise the production AudioSystem path, because it plays decoded asset clips.
        private static string testRoot = string.Empty;
        private static string projectDirectory = string.Empty;
        private static string audioAssetId = string.Empty;

        /// <summary>Runs every Enabled-component check. Exits 1 when any check fails.</summary>
        public static bool Run(string[] args)
        {
            Console.WriteLine("divisioncli enabledtest: Enabled component checks");

            passed = 0;
            failed = 0;
            skipped = 0;

            renderEditorChrome = HasFlag(args, "--ui");
            renderFrame = HasFlag(args, "--render");
            artifactDirectory = GetString(args, "--out",
                Path.Combine(Environment.CurrentDirectory, "artifacts", "enabled"));

            Check("Enabled defaults on and clones its value", ComponentDefaults);
            Check("entities without Enabled count as enabled", MissingComponentMeansEnabled);
            Check("disabled state survives a world snapshot", SnapshotKeepsState);
            Check("Enabled round-trips through serialization", SerializationRoundTrip);
            Check("editor toggle records one undoable edit", EditorToggleAndUndo);

            Check("disabled entity leaves the rendered object list", GeometryGating);
            Check("disabled light leaves the light list", LightGating);
            Check("disabled camera contributes no camera data", CameraGating);
            Check("disabled environment, fog and post-process are ignored", SceneComponentGating);
            Check("disabled terrain is dropped by the terrain system", TerrainGating);

            Check("disabled audio source stops and resumes", AudioGating);

            if (renderEditorChrome)
                Check("world window eye and properties checkbox mirror the state", EditorChrome);
            else
                Skip("world window eye and properties checkbox mirror the state",
                    "pass --ui to run the offscreen editor check");

            if (renderFrame)
                Check("disabled object is not drawn by the renderer", RenderGating);
            else
                Skip("disabled object is not drawn by the renderer",
                    "pass --render to run the GPU check");

            Console.WriteLine();
            Console.WriteLine($"{{\"checks\":{passed + failed},\"passed\":{passed},\"failed\":{failed},\"skipped\":{skipped}}}");
            Console.WriteLine(failed == 0 ? "enabledtest: PASS" : "enabledtest: FAIL");

            DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
            return true;
        }

        private static void Check(string name, Func<bool> check)
        {
            try
            {
                if (check())
                {
                    passed++;
                    Console.WriteLine($"  PASS  {name}");
                }
                else
                {
                    failed++;
                    Console.WriteLine($"  FAIL  {name}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  FAIL  {name} ({ex.GetType().Name}: {ex.Message})");
            }
        }

        private static void Skip(string name, string reason)
        {
            skipped++;
            Console.WriteLine($"  SKIP  {name} ({reason})");
        }

        #region component behaviour

        private static bool ComponentDefaults()
        {
            Enabled fresh = new();
            Enabled off = new(false);
            Enabled clone = (Enabled)off.Clone();

            return fresh.isEnabled
                && !off.isEnabled
                && !clone.isEnabled
                && !ReferenceEquals(clone, off);
        }

        private static bool MissingComponentMeansEnabled()
        {
            World world = new("enabled_component");
            uint entity = world.CreateTransformEntity("Thing");

            bool bareIsEnabled = world.IsEntityEnabled(entity);

            world.AddComponent(entity, new Enabled(false));
            bool disabled = !world.IsEntityEnabled(entity);

            world.GetComponent<Enabled>(entity)!.isEnabled = true;
            bool reenabled = world.IsEntityEnabled(entity);

            return bareIsEnabled && disabled && reenabled;
        }

        private static bool SnapshotKeepsState()
        {
            World world = new("enabled_snapshot");
            uint entity = world.CreateTransformEntity("Thing");
            world.AddComponent(entity, new Enabled(false));

            World clone = world.Clone();
            return !clone.IsEntityEnabled(entity) && !world.IsEntityEnabled(entity);
        }

        private static bool SerializationRoundTrip()
        {
            Dictionary<string, string> data = Serialize.Component(new Enabled(false));
            Enabled copy = new();
            Deserialize.SetComponentProperties(copy, data);

            Dictionary<string, string> onData = Serialize.Component(new Enabled(true));
            Enabled onCopy = new(false);
            Deserialize.SetComponentProperties(onCopy, onData);

            return data.Count == 1
                && data.ContainsKey(nameof(Enabled.isEnabled))
                && !copy.isEnabled
                && onCopy.isEnabled;
        }

        private static bool EditorToggleAndUndo()
        {
            World world = new("enabled_undo");
            uint entity = world.CreateTransformEntity("Thing");
            world.AddComponent(entity, new Enabled());

            World? previous = EnterWorld(world);
            try
            {
                UndoManager.Clear();

                bool offered = EnabledToggle.CanToggle(world, entity) && EnabledToggle.IsEnabled(world, entity);
                bool changed = EnabledToggle.Set(entity, false);
                bool off = !world.IsEntityEnabled(entity);
                bool unchangedIsNoOp = !EnabledToggle.Set(entity, false);

                UndoManager.Undo();
                bool restored = world.IsEntityEnabled(entity) && UndoManager.CanRedo;

                UndoManager.Clear();

                // An entity without the component must never be toggled from chrome.
                uint plain = world.CreateTransformEntity("Plain");
                bool notOffered = !EnabledToggle.CanToggle(world, plain) && !EnabledToggle.Set(plain, false);

                return offered && changed && off && unchangedIsNoOp && restored && notOffered;
            }
            finally
            {
                UndoManager.Clear();
                LeaveWorld(previous);
            }
        }

        #endregion
        #region renderer gating

        private static bool GeometryGating()
        {
            World world = new("enabled_geometry");
            uint sphere = world.CreateTransformEntity("Sphere");
            world.AddComponent(sphere, new SDFSphere { radius = 1f });
            world.AddComponent(sphere, new SDFMaterial());

            uint box = world.CreateTransformEntity("Box");
            world.AddComponent(box, new SDFBox());
            world.AddComponent(box, new SDFMaterial());

            World? previous = EnterWorld(world);
            try
            {
                SDFObjectDTO[] both = PrepareObjects();
                bool startsVisible = both.Length == 2
                    && both.Any(o => o.entityID == sphere)
                    && both.Any(o => o.entityID == box);

                SetEnabled(world, sphere, false);
                SDFObjectDTO[] withoutSphere = PrepareObjects();
                bool sphereGone = withoutSphere.Length == 1
                    && withoutSphere[0].entityID == box;

                SetEnabled(world, sphere, true);
                SDFObjectDTO[] restored = PrepareObjects();
                bool back = restored.Length == 2 && restored.Any(o => o.entityID == sphere);

                return startsVisible && sphereGone && back;
            }
            finally
            {
                LeaveWorld(previous);
            }
        }

        private static bool LightGating()
        {
            World world = new("enabled_lights");
            uint sun = world.CreateTransformEntity("Sun");
            world.AddComponent(sun, new DirectionalLight());

            uint point = world.CreateTransformEntity("Point");
            world.AddComponent(point, new PointLight { intensity = 3f });

            World? previous = EnterWorld(world);
            try
            {
                SDFLightDTO[] both = PrepareLights();
                bool startsLit = both.Length == 2
                    && both.Any(l => l.type == 0)
                    && both.Any(l => l.type == 1 && Near(l.intensity, 3f));

                SetEnabled(world, point, false);
                SDFLightDTO[] withoutPoint = PrepareLights();
                // The renderer always publishes at least the fallback sun, so the check is that
                // the switched-off point light's intensity is gone, not that the list is empty.
                bool pointGone = withoutPoint.All(l => l.type != 1 && !Near(l.intensity, 3f))
                    && withoutPoint.Any(l => l.type == 0);

                SetEnabled(world, point, true);
                bool back = PrepareLights().Any(l => l.type == 1 && Near(l.intensity, 3f));

                return startsLit && pointGone && back;
            }
            finally
            {
                LeaveWorld(previous);
            }
        }

        private static bool CameraGating()
        {
            World world = new("enabled_camera");
            uint camera = world.CreateTransformEntity("Camera");
            world.GetComponent<Transform>(camera)!.position = new float3(1f, 2f, 3f);
            world.AddComponent(camera, new Camera { isActive = true, nearClip = 0.5f, farClip = 123f });

            // The editor camera is the viewport's stand-in when no scene camera is on: with the
            // only scene camera disabled the renderer must fall back to it instead of the zero
            // clip planes (a zero screen distance collapses the view).
            world.AddEntityWithId(EditorCamera.EditorCameraId);
            world.AddComponent(EditorCamera.EditorCameraId, new Transform());
            world.AddComponent(EditorCamera.EditorCameraId, new Camera
            {
                isActive = false,
                fieldOfView = 90f,
                nearClip = 0.02f,
                farClip = 500f,
                maxRaySteps = 111,
            });
            world.AddComponent(EditorCamera.EditorCameraId, new EditorCamera());

            World? previous = EnterWorld(world);
            try
            {
                SDFWorldDTO live = PrepareWorld();
                bool cameraUsed = Near(live.cameraOrigin, new float3(1f, 2f, 3f))
                    && Near(live.nearPlane, 0.5f)
                    && Near(live.farPlane, 123f);

                SetEnabled(world, camera, false);
                SDFWorldDTO off = PrepareWorld();
                bool cameraIgnored = Near(off.cameraOrigin, new float3(0f, 0f, 0f))
                    && Near(off.nearPlane, 0.02f)
                    && Near(off.farPlane, 500f)
                    && Near(off.camScreenDist, 1f)
                    && off.maxRaySteps == 111;

                SetEnabled(world, camera, true);
                SDFWorldDTO back = PrepareWorld();
                bool restored = Near(back.cameraOrigin, new float3(1f, 2f, 3f))
                    && Near(back.nearPlane, 0.5f)
                    && Near(back.farPlane, 123f);

                return cameraUsed && cameraIgnored && restored;
            }
            finally
            {
                LeaveWorld(previous);
            }
        }

        private static bool SceneComponentGating()
        {
            World world = new("enabled_scene_components");

            uint environmentEntity = world.CreateEntity("Environment");
            world.AddComponent(environmentEntity, new EngineEnvironment
            {
                skyColor = new float4(0.5f, 0.25f, 0.125f, 1f),
                ambientStrength = 2f,
            });

            uint fogEntity = world.CreateEntity("Fog");
            world.AddComponent(fogEntity, new VolumetricFog { density = 0.75f });

            uint postEntity = world.CreateEntity("Post");
            world.AddComponent(postEntity, new PostProcessing { enableAcesTonemapper = true });

            World? previous = EnterWorld(world);
            try
            {
                SDFWorldDTO live = PrepareWorld();
                bool applied = Near(live.skyColor.x, 0.5f)
                    && Near(live.fogDensity, 0.75f)
                    && live.enableAces == 1;

                SetEnabled(world, environmentEntity, false);
                SetEnabled(world, fogEntity, false);
                SetEnabled(world, postEntity, false);
                SDFWorldDTO off = PrepareWorld();
                bool ignored = Near(off.skyColor.x, 0f)
                    && Near(off.fogDensity, 0f)
                    && off.enableAces == 0;

                SetEnabled(world, environmentEntity, true);
                SetEnabled(world, fogEntity, true);
                SetEnabled(world, postEntity, true);
                SDFWorldDTO back = PrepareWorld();
                bool restored = Near(back.skyColor.x, 0.5f)
                    && Near(back.fogDensity, 0.75f)
                    && back.enableAces == 1;

                return applied && ignored && restored;
            }
            finally
            {
                LeaveWorld(previous);
            }
        }

        private static bool TerrainGating()
        {
            World world = new("enabled_terrain");
            uint terrain = world.CreateTransformEntity("Terrain");
            world.AddComponent(terrain, new SDFTerrain
            {
                size = 8f,
                height = 2f,
                heightmapSize = 32,
            });

            World? previous = EnterWorld(world);
            TerrainSystem? terrainSystem = world.GetSystem<TerrainSystem>();
            try
            {
                // Terrain state is static and keyed by entity id, so start from a clean slate.
                terrainSystem?.Unload();

                world.CallRender();
                bool streamed = TerrainSystem.GetTerrainMetadataIndex(terrain) >= 0;

                SetEnabled(world, terrain, false);
                world.CallRender();
                bool dropped = TerrainSystem.GetTerrainMetadataIndex(terrain) < 0;

                SetEnabled(world, terrain, true);
                world.CallRender();
                bool back = TerrainSystem.GetTerrainMetadataIndex(terrain) >= 0;

                return streamed && dropped && back;
            }
            finally
            {
                terrainSystem?.Unload();
                LeaveWorld(previous);
            }
        }

        private static bool RenderGating()
        {
            DivisionCLI.WarnIfShaderCacheCold();

            World world = new("enabled_render");

            // The witness comes first so the sphere's entity id is not 0: a zeroed ID buffer
            // would otherwise look like the sphere hit.
            uint witness = world.CreateTransformEntity("Witness");
            world.GetComponent<Transform>(witness)!.position = new float3(40f, 0f, 0f);
            world.AddComponent(witness, new SDFBox { size = new float3(1f, 1f, 1f) });
            world.AddComponent(witness, new SDFMaterial());

            uint sphere = world.CreateTransformEntity("Sphere");
            world.AddComponent(sphere, new SDFSphere { radius = 1f });
            world.AddComponent(sphere, new SDFMaterial { albedoColor = ColorPalette.Khaki });
            world.AddComponent(sphere, new Shadows());

            uint camera = world.CreateTransformEntity("Camera");
            world.GetComponent<Transform>(camera)!.position = new float3(0f, 0f, 4f);
            world.AddComponent(camera, new Camera { isActive = true });

            uint sun = world.CreateTransformEntity("Sun");
            world.AddComponent(sun, new DirectionalLight());

            const int size = 96;
            int center = (size / 2) * size + size / 2;

            World? previous = EnterWorld(world);
            RenderPipeline.DeterministicCapture = true;
            MathUtilities.Random.Seed(12345);
            try
            {
                RenderPipeline pipeline = new();
                if (!pipeline.BindCurrentWorld()) return false;

                // The pipeline hands back the same pixel and ID arrays every frame, so every
                // value (and screenshot) has to be captured before the next render.
                float4[]? pixels = pipeline.RenderFixedFrames(size, size, 1, 1.0 / 60.0);
                uint2[]? ids = pipeline.ObjectIDs;
                if (pixels == null || ids == null) return false;

                uint enabledCenter = ids[center].y;
                int enabledPixels = ids.Count(id => id.y == sphere);
                WritePng(pixels, size, size, Path.Combine(artifactDirectory, "render-enabled.png"));

                SetEnabled(world, sphere, false);
                pixels = pipeline.RenderFixedFrames(size, size, 1, 1.0 / 60.0);
                if (pixels == null || ids == null) return false;

                uint disabledCenter = ids[center].y;
                int disabledPixels = ids.Count(id => id.y == sphere);
                WritePng(pixels, size, size, Path.Combine(artifactDirectory, "render-disabled.png"));

                SetEnabled(world, sphere, true);
                pipeline.RenderFixedFrames(size, size, 1, 1.0 / 60.0);
                uint redrawnCenter = ids[center].y;

                bool drawn = enabledCenter == sphere && enabledPixels > 100;
                bool hidden = disabledCenter != sphere && disabledPixels == 0;
                bool redrawn = redrawnCenter == sphere;

                Console.WriteLine($"        center id: enabled={enabledCenter}, disabled={disabledCenter}, " +
                    $"redrawn={redrawnCenter}, sphere={sphere}");
                Console.WriteLine($"        sphere pixels: enabled={enabledPixels}, disabled={disabledPixels}");
                Console.WriteLine($"        screenshots -> {artifactDirectory}");

                return drawn && hidden && redrawn;
            }
            finally
            {
                RenderPipeline.DeterministicCapture = false;
                LeaveWorld(previous);
            }
        }

        #endregion
        #region audio

        private static bool AudioGating()
        {
            if (!SetupAudioProject())
            {
                TeardownAudioProject();
                return Fail("the test project or its WAV asset could not be created");
            }

            World world = new("enabled_audio");
            uint listener = world.CreateTransformEntity("Listener");
            world.AddComponent(listener, new AudioListener());

            uint source = world.CreateTransformEntity("Source");
            world.AddComponent(source, new AudioSource
            {
                clip = new AssetRef<AudioAsset>(audioAssetId),
                playOnAwake = true,
                loop = true,
                spatial = false,
            });
            world.AddComponent(source, new Enabled());

            World? previous = EnterWorld(world);
            AudioSystem system = new();
            try
            {
                // Force the silent backend: the check must not make noise.
                AudioEngine.Initialize(useNullBackend: true);
                system.Awake();

                system.Update();
                bool plays = system.IsPlaying(source);

                SetEnabled(world, source, false);
                system.Update();
                bool stops = !system.IsPlaying(source);

                // A disabled source must also refuse an explicit Play.
                system.Play(source);
                bool refusesManualPlay = !system.IsPlaying(source);

                SetEnabled(world, source, true);
                system.Update();
                bool resumes = system.IsPlaying(source);

                return plays && stops && refusesManualPlay && resumes;
            }
            finally
            {
                system.Unload();
                AudioEngine.Shutdown();
                LeaveWorld(previous);
                TeardownAudioProject();
            }
        }

        private static bool SetupAudioProject()
        {
            try
            {
                testRoot = Path.Combine(Path.GetTempPath(), $"DivisionEngineEnabledTest_{Guid.NewGuid():N}");
                projectDirectory = Path.Combine(testRoot, "EnabledTest");
                string audioDirectory = Path.Combine(projectDirectory, "Assets", "Audio");
                Directory.CreateDirectory(audioDirectory);

                File.WriteAllText(Path.Combine(projectDirectory, "EnabledTest.divp"),
                    "{\n  \"Name\": \"EnabledTest\",\n  \"Version\": \"1.0.0\"\n}\n");
                WriteWav(Path.Combine(audioDirectory, "tone.wav"));

                if (!ProjectManager.LoadProject(projectDirectory))
                {
                    Console.Error.WriteLine($"enabledtest: could not load the test project '{projectDirectory}'.");
                    return false;
                }

                AssetDatabase.StopFileWatcher();

                audioAssetId = AssetDatabase.GetAllAssets()
                    .Where(asset => asset.Type == AssetType.Audio)
                    .Select(asset => asset.ID)
                    .FirstOrDefault() ?? string.Empty;

                if (audioAssetId.Length == 0)
                {
                    Console.Error.WriteLine("enabledtest: the test project did not import its WAV asset.");
                    return false;
                }

                return ProjectManager.AssetManager!
                    .LoadAssetAsync<AudioAsset>(audioAssetId)
                    .GetAwaiter().GetResult() != null;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"enabledtest: audio setup threw: {ex}");
                return false;
            }
        }

        private static void TeardownAudioProject()
        {
            try
            {
                if (ProjectManager.IsCurrentLoaded) ProjectManager.CloseProject();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"enabledtest: project cleanup failed: {ex.Message}");
            }

            if (testRoot.Length == 0) return;

            try
            {
                if (Directory.Exists(testRoot)) Directory.Delete(testRoot, recursive: true);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"enabledtest: could not delete '{testRoot}': {ex.Message}");
            }
        }

        /// <summary>Writes a short 16-bit mono PCM tone; the audio system decodes it through WavDecoder.</summary>
        private static void WriteWav(string path)
        {
            const int sampleRate = 22050;
            const double seconds = 2.0;
            int frames = (int)(sampleRate * seconds);
            int dataBytes = frames * 2;

            using FileStream stream = File.Create(path);
            using BinaryWriter writer = new(stream);
            writer.Write("RIFF"u8.ToArray());
            writer.Write(36 + dataBytes);
            writer.Write("WAVE"u8.ToArray());
            writer.Write("fmt "u8.ToArray());
            writer.Write(16);            // fmt chunk size
            writer.Write((short)1);      // PCM
            writer.Write((short)1);      // mono
            writer.Write(sampleRate);
            writer.Write(sampleRate * 2); // byte rate
            writer.Write((short)2);       // block align
            writer.Write((short)16);      // bits per sample
            writer.Write("data"u8.ToArray());
            writer.Write(dataBytes);
            for (int i = 0; i < frames; i++)
                writer.Write((short)(Math.Sin(2 * Math.PI * 440 * i / sampleRate) * 8000));
        }

        #endregion
        #region editor chrome

        private static bool EditorChrome()
        {
            Window? host = null;
            World? previous = null;
            try
            {
                EditorProgram.BuildAvaloniaApp().SetupWithoutStarting();
                Directory.CreateDirectory(artifactDirectory);

                World world = new("enabled_ui");
                uint toggled = world.CreateTransformEntity("Toggled");
                world.AddComponent(toggled, new Enabled());
                uint plain = world.CreateTransformEntity("Plain");

                previous = EnterWorld(world);

                PropertiesWindow properties = new();
                host = new Window
                {
                    Width = 420,
                    Height = 660,
                    Content = properties,
                    Background = new SolidColorBrush(Color.FromRgb(34, 34, 34)),
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    WindowDecorations = WindowDecorations.None,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Position = new PixelPoint(-20000, -20000),
                };
                host.Show();
                Pump();
                LayOut(properties, 420, 660);

                Button? addComponentButton = FindDescendants<Button>(properties)
                    .FirstOrDefault(button => button.Classes.Contains("props-add-component"));
                if (addComponentButton == null) return Fail("properties window has no Add Component button");
                if (addComponentButton.IsVisible)
                    return Fail("Add Component is visible with the world overview (no selection)");

                Selection.SelectEntity(toggled);
                Pump();
                LayOut(properties, 420, 660);

                if (!addComponentButton.IsVisible)
                    return Fail("Add Component is hidden for a selected entity");

                // Asset inspectors have nothing to add a component to.
                Selection.SelectAsset("missing-asset");
                Pump();
                LayOut(properties, 420, 660);
                if (addComponentButton.IsVisible)
                    return Fail("Add Component is visible for an asset selection");

                Selection.SelectEntity(toggled);
                Pump();
                LayOut(properties, 420, 660);
                if (!addComponentButton.IsVisible)
                    return Fail("Add Component did not come back after selecting an entity");

                CheckBox? headerToggle = FindDescendants<CheckBox>(properties)
                    .FirstOrDefault(box => box.Classes.Contains("props-header-toggle"));
                if (headerToggle == null) return Fail("properties header has no props-header-toggle checkbox");

                bool shownForEnabledEntity = headerToggle.IsVisible && headerToggle.IsChecked == true;
                if (!shownForEnabledEntity)
                    return Fail($"properties header checkbox visible={headerToggle.IsVisible} " +
                        $"checked={headerToggle.IsChecked}, expected visible and checked");

                RenderControl(properties, 420, 660, Path.Combine(artifactDirectory, "properties-enabled-on.png"));
                Console.WriteLine($"        properties screenshot -> {Path.Combine(artifactDirectory, "properties-enabled-on.png")}");

                // Toggling the header checkbox must reach the component, and the Enabled card's
                // own field row has to catch up (its rebuild is posted to the dispatcher).
                headerToggle.IsChecked = false;
                Pump();
                if (world.IsEntityEnabled(toggled))
                    return Fail("properties header checkbox did not disable the entity");

                CheckBox? fieldToggle = FindFieldToggle(properties);
                if (fieldToggle == null || fieldToggle.IsChecked != false)
                    return Fail("the Enabled card's field row did not follow the header checkbox");

                // The other direction: editing the field row updates the header checkbox.
                fieldToggle.IsChecked = true;
                Pump();
                if (!world.IsEntityEnabled(toggled))
                    return Fail("the Enabled field row did not enable the entity");
                if (headerToggle.IsChecked != true)
                    return Fail("the header checkbox did not follow the Enabled field row");

                // Leave it switched off for the screenshots below.
                headerToggle.IsChecked = false;
                Pump();

                // An entity without the component gets no shortcut.
                Selection.SelectEntity(plain);
                Pump();
                LayOut(properties, 420, 660);
                if (headerToggle.IsVisible)
                    return Fail("properties header checkbox is visible for an entity without Enabled");

                // Adding the component makes the shortcut appear, checked, on the next refresh
                // (the editor's Add Component command reloads the panel the same way).
                world.AddComponent(plain, new Enabled());
                Selection.SelectEntity(plain);
                Pump();
                LayOut(properties, 420, 660);
                if (!headerToggle.IsVisible || headerToggle.IsChecked != true)
                    return Fail("properties header checkbox did not appear after Enabled was added");
                world.RemoveComponent<Enabled>(plain);

                // Back to the toggled entity: the checkbox mirrors the stored value.
                Selection.SelectEntity(toggled);
                Pump();
                LayOut(properties, 420, 660);
                if (!headerToggle.IsVisible || headerToggle.IsChecked != false)
                    return Fail($"properties header checkbox did not mirror the disabled value " +
                        $"(visible={headerToggle.IsVisible}, checked={headerToggle.IsChecked})");

                RenderControl(properties, 420, 660, Path.Combine(artifactDirectory, "properties-enabled.png"));
                Console.WriteLine($"        properties screenshot -> {Path.Combine(artifactDirectory, "properties-enabled.png")}");

                // World window: the eye only exists on the row whose entity owns Enabled.
                WorldWindow worldWindow = new();
                host.Content = worldWindow;
                Pump();
                LayOut(worldWindow, 420, 660);
                worldWindow.RefreshEntityList();
                Pump();
                LayOut(worldWindow, 420, 660);

                List<Button> eyes = FindDescendants<Button>(worldWindow)
                    .Where(button => button.Classes.Contains("world-row-toggle"))
                    .ToList();
                if (eyes.Count == 0) return Fail("world window rows have no eye button");
                if (eyes.Count(button => button.IsVisible) != 1)
                    return Fail($"{eyes.Count(button => button.IsVisible)} eye buttons are visible, expected 1");

                Button eye = eyes.First(button => button.IsVisible);
                MaterialIcon? icon = eye.Content as MaterialIcon;
                if (icon?.Kind != MaterialIconKind.EyeOffOutline)
                    return Fail($"world row eye shows {icon?.Kind} for a disabled entity, expected EyeOffOutline");

                RenderControl(worldWindow, 420, 660, Path.Combine(artifactDirectory, "world-enabled.png"));
                Console.WriteLine($"        world screenshot -> {Path.Combine(artifactDirectory, "world-enabled.png")}");

                // Clicking the eye switches the entity on and must not touch the selection.
                Selection.Clear();
                Pump();
                eye.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump();
                if (!world.IsEntityEnabled(toggled))
                    return Fail("world row eye did not enable the entity");
                if (Selection.SelectedType == SelectionType.Entity)
                    return Fail("clicking the world row eye changed the selection");

                worldWindow.RefreshEntityList();
                Pump();
                if (icon.Kind != MaterialIconKind.EyeOutline)
                    return Fail($"world row eye shows {icon.Kind} after enabling, expected EyeOutline");

                LayOut(worldWindow, 420, 660);
                RenderControl(worldWindow, 420, 660, Path.Combine(artifactDirectory, "world-enabled-on.png"));
                Console.WriteLine($"        world screenshot -> {Path.Combine(artifactDirectory, "world-enabled-on.png")}");

                return true;
            }
            catch (Exception ex)
            {
                return Fail($"{ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                host?.Close();
                LeaveWorld(previous);
            }
        }

        /// <summary>The Enabled card's own "Is Enabled" row checkbox (a default bool field editor).</summary>
        private static CheckBox? FindFieldToggle(Control root) =>
            FindDescendants<CheckBox>(root).FirstOrDefault(box => box.Classes.Contains("field-editor"));

        /// <summary>Flushes layout and any work posted to the dispatcher (the card rebuild is one).</summary>
        private static void Pump()
        {
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
            Dispatcher.UIThread.RunJobs();
        }

        private static bool Fail(string detail)
        {
            Console.WriteLine($"        {detail}");
            return false;
        }

        private static void LayOut(Control control, double width, double height)
        {
            control.Measure(new Size(width, height));
            control.Arrange(new Rect(0, 0, width, height));
            Dispatcher.UIThread.RunJobs();
        }

        private static List<T> FindDescendants<T>(Control root) where T : Control
        {
            List<T> found = [];
            void Walk(Control control)
            {
                if (control is T match) found.Add(match);
                foreach (Control child in control.GetVisualChildren().OfType<Control>()) Walk(child);
            }
            Walk(root);
            return found;
        }

        private static void RenderControl(Control control, double width, double height, string path)
        {
            LayOut(control, width, height);

            PixelSize pixelSize = new(
                (int)Math.Ceiling(control.Bounds.Width),
                (int)Math.Ceiling(control.Bounds.Height));
            if (pixelSize.Width <= 0 || pixelSize.Height <= 0)
                throw new InvalidOperationException("editor chrome laid out to an empty size");

            using RenderTargetBitmap bitmap = new(pixelSize, new Avalonia.Vector(96, 96));
            bitmap.Render(control);
            using FileStream stream = File.Create(path);
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        }

        #endregion
        #region helpers

        private static World? EnterWorld(World world)
        {
            World? previous = WorldManager.CurrentWorld;
            WorldManager.SetWorld(world);
            WorldManager.SwitchWorld(world.Name);
            return previous;
        }

        private static void LeaveWorld(World? previous)
        {
            if (previous == null) return;

            WorldManager.SetWorld(previous);
            WorldManager.SwitchWorld(previous.Name);
        }

        private static void SetEnabled(World world, uint entityId, bool isEnabled)
        {
            if (!world.HasComponent<Enabled>(entityId))
                world.AddComponent(entityId, new Enabled(isEnabled));
            else
                world.GetComponent<Enabled>(entityId)!.isEnabled = isEnabled;
        }

        private static SDFObjectDTO[] PrepareObjects() =>
            SDFRenderSystem.GetFullWorldSDFData().Item2;

        private static SDFLightDTO[] PrepareLights() =>
            SDFRenderSystem.GetFullWorldSDFData().Item3;

        private static SDFWorldDTO PrepareWorld() =>
            SDFRenderSystem.GetFullWorldSDFData().Item1;

        private static void WritePng(float4[] pixels, int width, int height, string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

            using SKBitmap bitmap = new(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
            byte[] bytes = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float4 p = pixels[(height - 1 - y) * width + x];
                    int i = (y * width + x) * 4;
                    bytes[i + 0] = (byte)Math.Clamp((int)(p.x * 255f), 0, 255);
                    bytes[i + 1] = (byte)Math.Clamp((int)(p.y * 255f), 0, 255);
                    bytes[i + 2] = (byte)Math.Clamp((int)(p.z * 255f), 0, 255);
                    bytes[i + 3] = 255;
                }
            }
            System.Runtime.InteropServices.Marshal.Copy(bytes, 0, bitmap.GetPixels(), bytes.Length);

            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData data = image.Encode(SKEncodedImageFormat.Png, 90);
            using FileStream stream = File.Create(path);
            data.SaveTo(stream);
        }

        private static bool Near(float a, float b) => Math.Abs(a - b) < 1e-4f;

        private static bool Near(float3 a, float3 b) =>
            Near(a.x, b.x) && Near(a.y, b.y) && Near(a.z, b.z);

        private static string GetString(string[] args, string name, string fallback)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
        }

        private static bool HasFlag(string[] args, string name) => Array.IndexOf(args, name) >= 0;

        #endregion
    }
}
