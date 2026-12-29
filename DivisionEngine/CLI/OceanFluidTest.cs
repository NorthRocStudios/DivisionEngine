//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using DivisionEngine.Components;
using DivisionEngine.Components.Lights;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Components.SDFs.Primitives;
using DivisionEngine.MathUtilities;
using DivisionEngine.Rendering;
using DivisionEngine.Rendering.Ocean;
using DivisionEngine.Serialization;
using Environment = DivisionEngine.Components.Environment;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// <c>--cli oceanfluidtest</c>: fast, render-free Ocean Fluid authoring and CLI checks.
    /// Section 1 covers OceanSettings/OceanFluidTarget defaults and Clone, enum save/load
    /// round-trips, old-save defaults and the quality/debug token tables. Section 2 builds
    /// the <c>--ocean-fluid-scene wake</c> world and checks the boat, camera, sky and ocean
    /// settings. Section 3 exercises the strict <c>--ocean-fluid*</c> parser, clamping and
    /// echo in process, plus the --ocean allowlist exemption through ApplyTestRenderOptions.
    /// Section 4 is the opt-in <c>--pipeline</c> extension point that calls the
    /// RenderPipeline Ocean Fluid readback APIs (memory stats, probe, residual); GPU
    /// capture/determinism readbacks are added there once the pipeline is ready.
    /// </summary>
    internal static class OceanFluidTest
    {
        private static string _outDir = Path.Combine(
            System.Environment.CurrentDirectory, "artifacts", "ocean-fluid", "oceanfluidtest");
        private static int _passed;
        private static int _failed;

        public static bool Run(string[] args)
        {
            _outDir = GetString(args, "--out-dir", _outDir);
            _passed = 0;
            _failed = 0;
            Directory.CreateDirectory(_outDir);
            Console.WriteLine($"oceanfluidtest: out={_outDir} (fast authoring/CLI checks; --pipeline adds GPU readbacks)");
            bool ok = true;
            try
            {
                ok &= AuthoringDefaultsCloneAndSerialization();
                ok &= SceneWakeChecks();
                ok &= CliStrictParsingAndEcho();
                if (HasFlag(args, "--pipeline"))
                    ok &= PipelineReadbackChecks();
            }
            finally
            {
                // Never leak the per-invocation diagnostics static out of the test command.
                RenderPipeline.OceanFluidDiagnostics = false;
            }
            Console.WriteLine($"oceanfluidtest: {_passed} passed, {_failed} failed -> {(ok && _failed == 0 ? "PASS" : "FAIL")}");
            DivisionCLI.SetExitCode(ok && _failed == 0 ? 0 : 1);
            return true;
        }

        // ---------------------------------------------------------------- authoring data

        private static bool AuthoringDefaultsCloneAndSerialization()
        {
            Console.WriteLine("== authoring: defaults / clone / serialization ==");
            bool ok = true;

            OceanSettings defaults = new();
            bool defaultsOk = !defaults.oceanFluidEnabled &&
                defaults.oceanFluidQuality == OceanFluidQuality.Medium &&
                defaults.oceanFluidCoupling &&
                defaults.oceanFluidFoam &&
                Same(defaults.oceanFluidAnchor, new float3(0f, 0f, 0f)) &&
                defaults.oceanFluidDebug == OceanFluidDebugView.None &&
                !defaults.oceanFluidPaused &&
                defaults.oceanFluidSeed == 1 &&
                defaults.oceanFluidResetToken == 0 &&
                defaults.oceanFluidStateVersion == 0;
            Check("OceanSettings defaults: Off, Medium, coupling/foam on, anchor 0, None, unpaused, seed 1", defaultsOk);
            ok &= defaultsOk;

            OceanSettings defaultsClone = (OceanSettings)defaults.Clone();
            bool defaultsCloneOk = PublicFieldsEqual(defaults, defaultsClone) &&
                OceanFluidFieldsEqual(defaults, defaultsClone) &&
                !ReferenceEquals(defaults, defaultsClone);
            Check("OceanSettings.Clone of the defaults is a full, independent copy", defaultsCloneOk);
            ok &= defaultsCloneOk;

            OceanSettings mutated = new()
            {
                oceanEnabled = true,
                oceanLevel = 2.5f,
                oceanFluidEnabled = true,
                oceanFluidQuality = OceanFluidQuality.High,
                oceanFluidCoupling = false,
                oceanFluidFoam = false,
                oceanFluidAnchor = new float3(3.5f, 1.25f, -7.75f),
                oceanFluidDebug = OceanFluidDebugView.Pressure,
                oceanFluidPaused = true,
                oceanFluidSeed = 4242,
                oceanFluidResetToken = 7,
                oceanFluidStateVersion = 9,
            };
            OceanSettings clone = (OceanSettings)mutated.Clone();
            bool newFieldsCopied = OceanFluidFieldsEqual(mutated, clone);
            bool allFieldsCopied = PublicFieldsEqual(mutated, clone);
            Check("OceanSettings.Clone copies every new Ocean Fluid field", newFieldsCopied);
            Check("OceanSettings.Clone copies every public field", allFieldsCopied);
            ok &= newFieldsCopied && allFieldsCopied;

            clone.oceanFluidEnabled = false;
            clone.oceanFluidQuality = OceanFluidQuality.Low;
            clone.oceanFluidAnchor = new float3(9f, 9f, 9f);
            clone.oceanFluidDebug = OceanFluidDebugView.None;
            clone.oceanFluidSeed = 1;
            bool independent = mutated.oceanFluidEnabled &&
                mutated.oceanFluidQuality == OceanFluidQuality.High &&
                Same(mutated.oceanFluidAnchor, new float3(3.5f, 1.25f, -7.75f)) &&
                mutated.oceanFluidDebug == OceanFluidDebugView.Pressure &&
                mutated.oceanFluidSeed == 4242;
            Check("OceanSettings.Clone is independent of the original", independent);
            ok &= independent;

            bool enumsCopy = true;
            foreach (OceanFluidQuality quality in (OceanFluidQuality[])Enum.GetValues(typeof(OceanFluidQuality)))
            {
                OceanSettings source = new() { oceanFluidQuality = quality };
                enumsCopy &= ((OceanSettings)source.Clone()).oceanFluidQuality == quality;
            }
            foreach (OceanFluidDebugView view in (OceanFluidDebugView[])Enum.GetValues(typeof(OceanFluidDebugView)))
            {
                OceanSettings source = new() { oceanFluidDebug = view };
                enumsCopy &= ((OceanSettings)source.Clone()).oceanFluidDebug == view;
            }
            Check("OceanSettings.Clone preserves every quality and debug enum value", enumsCopy);
            ok &= enumsCopy;

            OceanFluidTarget targetDefaults = new();
            bool targetDefaultsOk = !targetDefaults.autoSail &&
                targetDefaults.autoSailSpeed == 1.5f &&
                Same(targetDefaults.autoSailDirection, new float3(1f, 0f, 0f)) &&
                targetDefaults.cageAnchor &&
                Same(targetDefaults.colliderRadii, new float3(2.2f, 0.55f, 0.85f)) &&
                Same(targetDefaults.colliderOffset, new float3(0f, 0.15f, 0f));
            Check("OceanFluidTarget defaults: autoSail off, 1.5 m/s, +X, cage anchor, hull collider", targetDefaultsOk);
            ok &= targetDefaultsOk;

            OceanFluidTarget target = new()
            {
                autoSail = true,
                autoSailSpeed = 1.25f,
                autoSailDirection = new float3(0f, 0f, 1f),
                cageAnchor = false,
                colliderRadii = new float3(2.3f, 0.55f, 0.85f),
                colliderOffset = new float3(0f, 0.25f, 0f),
            };
            OceanFluidTarget targetClone = (OceanFluidTarget)target.Clone();
            bool targetCloneOk = PublicFieldsEqual(target, targetClone) && !ReferenceEquals(target, targetClone);
            Check("OceanFluidTarget.Clone copies every field", targetCloneOk);
            ok &= targetCloneOk;

            targetClone.autoSail = false;
            targetClone.cageAnchor = true;
            targetClone.colliderRadii = new float3(0f, 0f, 0f);
            bool targetIndependent = target.autoSail && !target.cageAnchor &&
                Same(target.colliderRadii, new float3(2.3f, 0.55f, 0.85f));
            Check("OceanFluidTarget.Clone is independent of the original", targetIndependent);
            ok &= targetIndependent;

            // World save/load round-trip. Binary-exact values keep the serialized vector text
            // predictable so the property checks can assert the exact saved representation.
            World world = new("oceanfluid-serialization");
            WorldTemplates.AddStarterScene(world);
            OceanSettings? settings = FindOceanSettings(world);
            bool setupOk = settings != null;
            if (settings != null)
            {
                settings.oceanEnabled = true;
                settings.oceanLevel = 1.5f;
                settings.oceanFluidEnabled = true;
                settings.oceanFluidQuality = OceanFluidQuality.High;
                settings.oceanFluidCoupling = false;
                settings.oceanFluidFoam = false;
                settings.oceanFluidAnchor = new float3(1.5f, -2.25f, 3.75f);
                settings.oceanFluidDebug = OceanFluidDebugView.FlipOnly;
                settings.oceanFluidPaused = true;
                settings.oceanFluidSeed = 4242;
                settings.oceanFluidResetToken = 7;
                settings.oceanFluidStateVersion = 5;
            }
            uint targetEntity = world.CreateEntity("Test Ocean Fluid Target");
            world.AddComponent(targetEntity, new Transform { position = new float3(1f, 2f, 3f) });
            OceanFluidTarget serializedTarget = new()
            {
                autoSail = true,
                autoSailSpeed = 1.25f,
                autoSailDirection = new float3(1f, 0f, 0f),
                cageAnchor = true,
                colliderRadii = new float3(2.25f, 0.5f, 0.875f),
                colliderOffset = new float3(0f, 0.25f, 0f),
            };
            world.AddComponent(targetEntity, serializedTarget);

            WorldData saved = new(world);
            string serialized = Serialize.Default(saved);
            bool tokens = serialized.Contains("OceanSettings", StringComparison.Ordinal) &&
                serialized.Contains("oceanFluidEnabled", StringComparison.Ordinal) &&
                serialized.Contains("oceanFluidQuality", StringComparison.Ordinal) &&
                serialized.Contains("oceanFluidCoupling", StringComparison.Ordinal) &&
                serialized.Contains("oceanFluidFoam", StringComparison.Ordinal) &&
                serialized.Contains("oceanFluidAnchor", StringComparison.Ordinal) &&
                serialized.Contains("oceanFluidDebug", StringComparison.Ordinal) &&
                serialized.Contains("oceanFluidPaused", StringComparison.Ordinal) &&
                serialized.Contains("oceanFluidSeed", StringComparison.Ordinal) &&
                serialized.Contains("oceanFluidResetToken", StringComparison.Ordinal) &&
                serialized.Contains("oceanFluidStateVersion", StringComparison.Ordinal) &&
                serialized.Contains("OceanFluidTarget", StringComparison.Ordinal) &&
                serialized.Contains("autoSailSpeed", StringComparison.Ordinal) &&
                serialized.Contains("autoSailDirection", StringComparison.Ordinal) &&
                serialized.Contains("cageAnchor", StringComparison.Ordinal) &&
                serialized.Contains("colliderRadii", StringComparison.Ordinal) &&
                serialized.Contains("colliderOffset", StringComparison.Ordinal) &&
                serialized.Contains("\"High\"", StringComparison.Ordinal) &&
                serialized.Contains("\"FlipOnly\"", StringComparison.Ordinal);
            Check("saved world contains every Ocean Fluid/OceanFluidTarget field and enum token", tokens);
            ok &= tokens && setupOk;

            WorldData? roundTrip = Deserialize.Default<WorldData>(serialized);
            ComponentData? savedSettings = FindComponent(roundTrip, typeof(OceanSettings));
            ComponentData? savedTarget = FindComponent(roundTrip, typeof(OceanFluidTarget));
            bool roundTripOk = roundTrip != null &&
                roundTrip.Entities.Count == saved.Entities.Count &&
                savedSettings != null && savedTarget != null;
            Check("OceanSettings + OceanFluidTarget survive serialize -> deserialize", roundTripOk);
            ok &= roundTripOk;

            bool savedPropertiesOk = savedSettings != null &&
                savedSettings.Properties.GetValueOrDefault("oceanFluidEnabled") == "True" &&
                savedSettings.Properties.GetValueOrDefault("oceanFluidQuality") == "High" &&
                savedSettings.Properties.GetValueOrDefault("oceanFluidCoupling") == "False" &&
                savedSettings.Properties.GetValueOrDefault("oceanFluidFoam") == "False" &&
                savedSettings.Properties.GetValueOrDefault("oceanFluidAnchor") == "(1.5,-2.25,3.75)" &&
                savedSettings.Properties.GetValueOrDefault("oceanFluidDebug") == "FlipOnly" &&
                savedSettings.Properties.GetValueOrDefault("oceanFluidPaused") == "True" &&
                savedSettings.Properties.GetValueOrDefault("oceanFluidSeed") == "4242" &&
                savedSettings.Properties.GetValueOrDefault("oceanFluidResetToken") == "7" &&
                savedSettings.Properties.GetValueOrDefault("oceanFluidStateVersion") == "5";
            Check("saved enum tokens and values round-trip through WorldData", savedPropertiesOk);
            ok &= savedPropertiesOk;

            OceanSettings loadedSettings = new();
            if (savedSettings != null) Deserialize.SetComponentProperties(loadedSettings, savedSettings.Properties);
            bool loadedSettingsOk = settings != null &&
                OceanFluidFieldsEqual(settings, loadedSettings) &&
                loadedSettings.oceanEnabled && loadedSettings.oceanLevel == 1.5f;
            Check("OceanSettings new fields deserialize into a fresh component (enums + anchor)", loadedSettingsOk);
            ok &= loadedSettingsOk;

            OceanFluidTarget loadedTarget = new();
            if (savedTarget != null) Deserialize.SetComponentProperties(loadedTarget, savedTarget.Properties);
            bool loadedTargetOk = PublicFieldsEqual(serializedTarget, loadedTarget);
            Check("OceanFluidTarget deserializes into a fresh component", loadedTargetOk);
            ok &= loadedTargetOk;

            // Old saves predate the Ocean Fluid fields: missing keys must keep the off defaults.
            OceanSettings legacyLoaded = new();
            if (savedSettings != null)
            {
                Dictionary<string, string> legacy = new(savedSettings.Properties);
                foreach (string key in new List<string>(legacy.Keys))
                    if (key.StartsWith("oceanFluid", StringComparison.Ordinal)) legacy.Remove(key);
                Deserialize.SetComponentProperties(legacyLoaded, legacy);
            }
            bool legacyOk = savedSettings != null &&
                !legacyLoaded.oceanFluidEnabled &&
                legacyLoaded.oceanFluidQuality == OceanFluidQuality.Medium &&
                legacyLoaded.oceanFluidCoupling &&
                legacyLoaded.oceanFluidFoam &&
                Same(legacyLoaded.oceanFluidAnchor, new float3(0f, 0f, 0f)) &&
                legacyLoaded.oceanFluidDebug == OceanFluidDebugView.None &&
                !legacyLoaded.oceanFluidPaused &&
                legacyLoaded.oceanFluidSeed == 1 &&
                legacyLoaded.oceanFluidResetToken == 0 &&
                legacyLoaded.oceanFluidStateVersion == 0 &&
                legacyLoaded.oceanEnabled;
            Check("old saves without oceanFluid* keys load the off defaults", legacyOk);
            ok &= legacyOk;

            File.WriteAllText(Path.Combine(_outDir, "oceanfluid-serialization.txt"), serialized);
            return ok;
        }

        // ---------------------------------------------------------------- wake scene

        private static bool SceneWakeChecks()
        {
            Console.WriteLine("== scene: --ocean-fluid-scene wake ==");
            bool ok = true;

            Check("OceanFluidScenes.Names contains wake and nothing else",
                OceanFluidScenes.Names.Length == 1 && OceanFluidScenes.Names[0] == "wake");
            Check("ActiveName is none without the flag", OceanFluidScenes.ActiveName([]) == "none");
            bool forms = OceanFluidScenes.ActiveName(["--ocean-fluid-scene", "wake"]) == "wake" &&
                OceanFluidScenes.ActiveName(["--ocean-fluid-scene=WAKE"]) == "wake";
            Check("ActiveName accepts the space and = forms case-insensitively", forms);
            ok &= forms;
            string? missingScene = ArgumentError(() => OceanFluidScenes.ActiveName(["--ocean-fluid-scene"]));
            Check("ActiveName rejects a missing scene value", missingScene != null && missingScene.Contains("requires a value"));
            string? unknownScene = ArgumentError(() => OceanFluidScenes.ActiveName(["--ocean-fluid-scene", "bogus"]));
            Check("ActiveName rejects an unknown scene", unknownScene != null && unknownScene.Contains("Unknown ocean fluid scene"));
            ok &= forms && missingScene != null && unknownScene != null;

            World world = NewStarterWorld("oceanfluid-wake");
            uint demo = world.CreateEntity("Demo Sphere");
            world.AddComponent(demo, new Transform());
            world.AddComponent(demo, new SDFSphere { radius = 1f });
            world.AddComponent(demo, new SDFMaterial());

            OceanFluidScenes.Apply(world, ["--ocean-fluid-scene", "wake"]);

            OceanSettings? ocean = FindOceanSettings(world);
            bool oceanOk = ocean != null &&
                ocean.oceanEnabled &&
                ocean.oceanLevel == 0f &&
                ocean.oceanFluidEnabled &&
                ocean.oceanFluidQuality == OceanFluidQuality.Medium &&
                ocean.oceanFluidCoupling &&
                ocean.oceanFluidFoam &&
                ocean.oceanFluidDebug == OceanFluidDebugView.None &&
                !ocean.oceanFluidPaused &&
                ocean.oceanFluidSeed == 1 &&
                ocean.oceanFluidResetToken == 1;
            Check("scene enables the ocean + Ocean Fluid (Medium, coupling/foam, datum 0, reset token 1)", oceanOk);
            ok &= oceanOk;

            bool stripped = !world.EntityExists(demo);
            foreach ((uint _, SDFTerrain terrain) in world.QueryData<SDFTerrain>()) stripped = false;
            foreach ((uint _, SDFSphere sphere) in world.QueryData<SDFSphere>()) stripped = false;
            Check("scene strips the demo primitives and terrain (open ocean only)", stripped);
            ok &= stripped;

            uint hullId = FindEntityByName(world, OceanFluidScenes.HullName);
            uint cabinId = FindEntityByName(world, OceanFluidScenes.CabinName);
            Transform? hullTransform = world.GetComponent<Transform>(hullId);
            Transform? cabinTransform = world.GetComponent<Transform>(cabinId);
            SDFEllipsoid? hullShape = world.GetComponent<SDFEllipsoid>(hullId);
            SDFRoundedBox? cabinShape = world.GetComponent<SDFRoundedBox>(cabinId);
            SDFMaterial? hullMaterial = world.GetComponent<SDFMaterial>(hullId);
            SDFMaterial? cabinMaterial = world.GetComponent<SDFMaterial>(cabinId);
            OceanFluidTarget? hullTarget = world.GetComponent<OceanFluidTarget>(hullId);
            OceanFluidTarget? cabinTarget = world.GetComponent<OceanFluidTarget>(cabinId);
            bool componentsPresent = hullId != uint.MaxValue && cabinId != uint.MaxValue &&
                hullTransform != null && cabinTransform != null && hullShape != null &&
                cabinShape != null && hullMaterial != null && cabinMaterial != null;
            Check("scene builds the hull and cabin entities with transform, shape, material and shadows", componentsPresent);
            ok &= componentsPresent;

            bool hullOk = hullTransform != null && hullShape != null && hullMaterial != null &&
                Near(hullTransform.position, new float3(-6f, -0.35f, -1f)) &&
                Near(hullTransform.position, OceanFluidScenes.WakeHullStart) &&
                Same(hullShape.radii, new float3(2.3f, 0.55f, 0.85f)) &&
                OceanFluidScenes.WakeHullSpeed == 2.2f &&
                Same(OceanFluidScenes.WakeHullDirection, new float3(1f, 0f, 0f)) &&
                Luminance(hullMaterial.albedoColor) > 0.5f;
            Check("hull: off-white/teal ellipsoid (2.3,0.55,0.85) at (-6,-0.35,-1), sails +X at 2.2 m/s", hullOk);
            ok &= hullOk;

            bool cabinOk = cabinTransform != null && cabinShape != null && cabinMaterial != null &&
                Near(cabinTransform.position, new float3(-6.5f, 0.60f, -1f)) &&
                Same(cabinShape.size, new float3(0.85f, 0.4f, 0.5f)) &&
                Luminance(cabinMaterial.albedoColor) < 0.2f;
            Check("cabin: dark rounded box half extents (0.85,0.4,0.5) at hull.x-0.5, y=0.60", cabinOk);
            ok &= cabinOk;

            bool hullTargetOk = hullTarget != null &&
                hullTarget.autoSail &&
                hullTarget.autoSailSpeed == OceanFluidScenes.WakeHullSpeed &&
                Same(hullTarget.autoSailDirection, OceanFluidScenes.WakeHullDirection) &&
                hullTarget.cageAnchor &&
                Same(hullTarget.colliderRadii, new float3(2.3f, 0.55f, 0.85f)) &&
                Same(hullTarget.colliderOffset, new float3(0f, 0.15f, 0f));
            Check("hull OceanFluidTarget: autoSail, cageAnchor, colliderRadii (2.3,0.55,0.85), offset (0,0.15,0)", hullTargetOk);
            ok &= hullTargetOk;

            bool cabinTargetOk = cabinTarget != null &&
                cabinTarget.autoSail &&
                cabinTarget.autoSailSpeed == OceanFluidScenes.WakeHullSpeed &&
                Same(cabinTarget.autoSailDirection, OceanFluidScenes.WakeHullDirection) &&
                !cabinTarget.cageAnchor &&
                Same(cabinTarget.colliderRadii, new float3(0f, 0f, 0f));
            Check("cabin OceanFluidTarget: autoSail follow-only, not the anchor, zero collider radii", cabinTargetOk);
            ok &= cabinTargetOk;

            int targets = 0, autoSails = 0, anchors = 0;
            uint anchorEntity = uint.MaxValue;
            foreach ((uint id, OceanFluidTarget target) in world.QueryData<OceanFluidTarget>())
            {
                if (!world.IsEntityEnabled(id)) continue;
                targets++;
                if (target.autoSail) autoSails++;
                if (target.cageAnchor)
                {
                    anchors++;
                    anchorEntity = id;
                }
            }
            bool targetCountsOk = targets == 2 && autoSails == 2 && anchors == 1 && anchorEntity == hullId;
            Check("exactly two auto-sail targets and one cage anchor (the hull)", targetCountsOk);
            ok &= targetCountsOk;

            Transform? camera = FindCameraTransform(world);
            float3 lookDelta = new(
                OceanFluidScenes.WakeCameraLook.x - OceanFluidScenes.WakeCameraPosition.x,
                OceanFluidScenes.WakeCameraLook.y - OceanFluidScenes.WakeCameraPosition.y,
                OceanFluidScenes.WakeCameraLook.z - OceanFluidScenes.WakeCameraPosition.z);
            float3 expectedForward = lookDelta.Normalize();
            bool cameraOk = camera != null &&
                Near(camera.position, new float3(5f, 3.5f, 11.5f)) &&
                Near(camera.Forward, expectedForward, 1e-3f);
            Check("static hero camera at (5,3.5,11.5) looks at (5,0.35,-3) and keeps the 10 s run in frame", cameraOk);
            ok &= cameraOk;

            bool skyProcedural = false, hasSun = false;
            foreach ((uint id, Environment env) in world.QueryData<Environment>())
            {
                if (!world.IsEntityEnabled(id)) continue;
                skyProcedural = env.skyType == Environment.SkyType.Procedural;
                break;
            }
            foreach ((uint _, DirectionalLight sun) in world.QueryData<DirectionalLight>()) hasSun = true;
            CloudSettings? clouds = FindCloudSettings(world);
            bool skyOk = skyProcedural && hasSun && clouds != null && !clouds.cloudsEnabled;
            Check("scene uses clear-midday procedural sky + sun with the cloud deck off", skyOk);
            ok &= skyOk;

            // --pos/--look suppress the scene framing; RunShot applies the override afterwards.
            World overrideWorld = NewStarterWorld("oceanfluid-wake-override");
            Transform? overrideCamera = FindCameraTransform(overrideWorld);
            float3 beforePos = overrideCamera != null ? overrideCamera.position : new float3(0f, 0f, 0f);
            float4 beforeRot = overrideCamera != null ? overrideCamera.rotation : new float4(0f, 0f, 0f, 1f);
            OceanFluidScenes.Apply(overrideWorld, ["--ocean-fluid-scene", "wake", "--pos", "1,2,3", "--look", "0,0,-1"]);
            bool overrideOk = overrideCamera != null &&
                Same(overrideCamera.position, beforePos) && Same(overrideCamera.rotation, beforeRot) &&
                FindEntityByName(overrideWorld, OceanFluidScenes.HullName) != uint.MaxValue;
            Check("--pos/--look suppress scene framing while the boat is still built", overrideOk);
            ok &= overrideOk;

            World eqWorld = NewStarterWorld("oceanfluid-wake-eq");
            OceanFluidScenes.Apply(eqWorld, ["--ocean-fluid-scene=wake"]);
            bool eqSceneOk = FindEntityByName(eqWorld, OceanFluidScenes.HullName) != uint.MaxValue &&
                FindEntityByName(eqWorld, OceanFluidScenes.CabinName) != uint.MaxValue;
            Check("--ocean-fluid-scene=wake (inline form) builds the same scene", eqSceneOk);
            ok &= eqSceneOk;

            return ok;
        }

        // ---------------------------------------------------------------- strict CLI / echo

        private static bool CliStrictParsingAndEcho()
        {
            Console.WriteLine("== CLI: strict --ocean-fluid* parsing, clamping and echo ==");
            bool ok = true;

            // No flag: nothing changes and no ocean-fluid: line is printed (baseline stdout untouched).
            World quietWorld = NewStarterWorld("oceanfluid-cli-quiet");
            string quietEmpty = CaptureStdout(() => OceanFluidCli.Apply(quietWorld, []));
            string quietOcean = CaptureStdout(() => OceanFluidCli.Apply(quietWorld, ["--ocean", "on"]));
            bool quietOk = quietEmpty.Length == 0 && quietOcean.Length == 0 &&
                !FindOceanSettings(quietWorld)!.oceanFluidEnabled;
            Check("no --ocean-fluid* flag: no echo and no Ocean Fluid mutation", quietOk);
            ok &= quietOk;

            // Wake scene echo: one line, exact effective state.
            var wake = RunCliOnFreshWorld(["--ocean-fluid-scene", "wake"]);
            string expectedWakeEcho =
                "ocean-fluid: enabled=on ocean=on active=on quality=medium grid=48 particles=140000 " +
                "coupling=on foam=on anchor=0.00,0.00,0.00 debug=none paused=off seed=1 resetToken=1 " +
                "scene=wake diagnostics=off";
            bool wakeEchoOk = wake.Echo.Trim() == expectedWakeEcho &&
                wake.Echo.TrimEnd('\r', '\n').Split('\n').Length == 1;
            Check("wake scene echo is one exact ocean-fluid: line with the effective settings", wakeEchoOk);
            ok &= wakeEchoOk;

            // --ocean-fluid on does not silently enable the ocean; active stays off.
            var gate = RunCliOnFreshWorld(["--ocean-fluid", "on"]);
            string expectedGateEcho =
                "ocean-fluid: enabled=on ocean=off active=off quality=medium grid=48 particles=140000 " +
                "coupling=on foam=on anchor=0.00,0.00,0.00 debug=none paused=off seed=1 resetToken=0 " +
                "scene=none diagnostics=off";
            bool gateOk = gate.Settings.oceanFluidEnabled && !gate.Settings.oceanEnabled &&
                gate.Echo.Trim() == expectedGateEcho;
            Check("--ocean-fluid on requires the ocean pass (echo shows enabled=on ocean=off active=off)", gateOk);
            ok &= gateOk;

            // Full flag set, space-separated form.
            string[] fullArgs =
            [
                "--ocean-fluid", "on",
                "--ocean-fluid-quality", "high",
                "--ocean-fluid-coupling", "off",
                "--ocean-fluid-foam", "off",
                "--ocean-fluid-anchor", "1.5,-2.25,3.75",
                "--ocean-fluid-debug", "particles",
                "--ocean-fluid-paused", "on",
                "--ocean-fluid-seed", "42",
                "--ocean-fluid-reset",
                "--ocean-fluid-diagnostics",
            ];
            var full = RunCliOnFreshWorld(fullArgs, oceanOn: true);
            bool fullSettingsOk = full.Settings.oceanFluidEnabled &&
                full.Settings.oceanFluidQuality == OceanFluidQuality.High &&
                !full.Settings.oceanFluidCoupling &&
                !full.Settings.oceanFluidFoam &&
                Same(full.Settings.oceanFluidAnchor, new float3(1.5f, -2.25f, 3.75f)) &&
                full.Settings.oceanFluidDebug == OceanFluidDebugView.Particles &&
                full.Settings.oceanFluidPaused &&
                full.Settings.oceanFluidSeed == 42 &&
                full.Settings.oceanFluidResetToken == 1;
            Check("space-form flags apply every Ocean Fluid field", fullSettingsOk);
            ok &= fullSettingsOk;
            string expectedFullEcho =
                "ocean-fluid: enabled=on ocean=on active=on quality=high grid=64 particles=300000 " +
                "coupling=off foam=off anchor=1.50,-2.25,3.75 debug=particles paused=on seed=42 " +
                "resetToken=1 scene=none diagnostics=on";
            bool fullEchoOk = full.Echo.Trim() == expectedFullEcho;
            Check("space-form flags echo the effective values and diagnostics=on", fullEchoOk);
            ok &= fullEchoOk;
            bool diagnosticsSet = RenderPipeline.OceanFluidDiagnostics;
            Check("--ocean-fluid-diagnostics sets RenderPipeline.OceanFluidDiagnostics", diagnosticsSet);
            ok &= diagnosticsSet;
            RenderPipeline.OceanFluidDiagnostics = false;

            // Inline --flag=value form for every flag.
            string[] inlineArgs =
            [
                "--ocean-fluid=on",
                "--ocean-fluid-quality=low",
                "--ocean-fluid-coupling=off",
                "--ocean-fluid-foam=off",
                "--ocean-fluid-anchor=10,20,30",
                "--ocean-fluid-debug=feedback",
                "--ocean-fluid-paused=off",
                "--ocean-fluid-seed=7",
                "--ocean-fluid-reset",
                "--ocean-fluid-diagnostics=on",
            ];
            var inline = RunCliOnFreshWorld(inlineArgs);
            bool inlineSettingsOk = inline.Settings.oceanFluidEnabled &&
                inline.Settings.oceanFluidQuality == OceanFluidQuality.Low &&
                !inline.Settings.oceanFluidCoupling &&
                !inline.Settings.oceanFluidFoam &&
                Same(inline.Settings.oceanFluidAnchor, new float3(10f, 20f, 30f)) &&
                inline.Settings.oceanFluidDebug == OceanFluidDebugView.Feedback &&
                !inline.Settings.oceanFluidPaused &&
                inline.Settings.oceanFluidSeed == 7 &&
                inline.Settings.oceanFluidResetToken == 1;
            Check("--flag=value form applies every Ocean Fluid field", inlineSettingsOk);
            ok &= inlineSettingsOk;
            string expectedInlineEcho =
                "ocean-fluid: enabled=on ocean=off active=off quality=low grid=40 particles=80000 " +
                "coupling=off foam=off anchor=10.00,20.00,30.00 debug=feedback paused=off seed=7 " +
                "resetToken=1 scene=none diagnostics=on";
            bool inlineEchoOk = inline.Echo.Trim() == expectedInlineEcho;
            Check("--flag=value form echoes the effective values", inlineEchoOk);
            ok &= inlineEchoOk;
            RenderPipeline.OceanFluidDiagnostics = false;

            // Negative aliases win regardless of order.
            var negatives = RunCliOnFreshWorld(
            [
                "--ocean-fluid", "on", "--no-ocean-fluid",
                "--ocean-fluid-coupling", "on", "--no-ocean-fluid-coupling",
                "--ocean-fluid-foam", "on", "--no-ocean-fluid-foam",
            ]);
            bool negativesOk = !negatives.Settings.oceanFluidEnabled &&
                !negatives.Settings.oceanFluidCoupling &&
                !negatives.Settings.oceanFluidFoam &&
                negatives.Echo.Contains("enabled=off ocean=off active=off", StringComparison.Ordinal) &&
                negatives.Echo.Contains("coupling=off foam=off", StringComparison.Ordinal);
            Check("--no-ocean-fluid* aliases win over the positive forms and echo off", negativesOk);
            ok &= negativesOk;

            // Wake scene as a clean off control: the boat and ocean stay, the fluid is off.
            var offScene = RunCliOnFreshWorld(["--ocean-fluid-scene", "wake", "--no-ocean-fluid"]);
            bool offSceneOk = offScene.Settings.oceanEnabled &&
                !offScene.Settings.oceanFluidEnabled &&
                FindEntityByName(offScene.World, OceanFluidScenes.HullName) != uint.MaxValue &&
                offScene.Echo.Contains("enabled=off ocean=on active=off", StringComparison.Ordinal) &&
                offScene.Echo.Contains("scene=wake", StringComparison.Ordinal);
            Check("wake scene + --no-ocean-fluid keeps the boat/ocean as an off control", offSceneOk);
            ok &= offSceneOk;

            // Explicit --ocean-fluid* flags override the wake scene defaults.
            var overridden = RunCliOnFreshWorld(
                ["--ocean-fluid-scene", "wake", "--ocean-fluid-quality", "low", "--no-ocean-fluid-foam"]);
            bool overriddenOk = overridden.Settings.oceanFluidEnabled &&
                overridden.Settings.oceanFluidQuality == OceanFluidQuality.Low &&
                overridden.Settings.oceanFluidCoupling &&
                !overridden.Settings.oceanFluidFoam &&
                overridden.Echo.Contains("quality=low grid=40 particles=80000 coupling=on foam=off", StringComparison.Ordinal) &&
                overridden.Echo.Contains("scene=wake", StringComparison.Ordinal);
            Check("explicit flags override the wake scene defaults", overriddenOk);
            ok &= overriddenOk;

            // Toggle synonyms accepted; invalid toggles are rejected in the error table below.
            var toggleOff = RunCliOnFreshWorld(["--ocean-fluid", "off"]);
            var toggleWords = RunCliOnFreshWorld(["--ocean-fluid", "true", "--ocean-fluid-paused", "yes"]);
            bool toggleOk = !toggleOff.Settings.oceanFluidEnabled &&
                toggleWords.Settings.oceanFluidEnabled && toggleWords.Settings.oceanFluidPaused;
            Check("on/off/true/yes toggle tokens parse (off disables)", toggleOk);
            ok &= toggleOk;

            // Debug token table, including aliases and numeric ids, with canonical echo.
            (string Arg, OceanFluidDebugView View, string EchoToken)[] debugCases =
            [
                ("none", OceanFluidDebugView.None, "none"),
                ("0", OceanFluidDebugView.None, "none"),
                ("ocean-only", OceanFluidDebugView.OceanOnly, "ocean-only"),
                ("ocean", OceanFluidDebugView.OceanOnly, "ocean-only"),
                ("flip-only", OceanFluidDebugView.FlipOnly, "flip-only"),
                ("flip", OceanFluidDebugView.FlipOnly, "flip-only"),
                ("mask", OceanFluidDebugView.Mask, "mask"),
                ("feedback", OceanFluidDebugView.Feedback, "feedback"),
                ("pressure", OceanFluidDebugView.Pressure, "pressure"),
                ("particles", OceanFluidDebugView.Particles, "particles"),
                ("6", OceanFluidDebugView.Particles, "particles"),
            ];
            bool debugTokensOk = true;
            foreach ((string arg, OceanFluidDebugView view, string echoToken) in debugCases)
            {
                World debugWorld = NewStarterWorld("oceanfluid-cli-debug");
                OceanSettings debugSettings = FindOceanSettings(debugWorld)!;
                string debugEcho = CaptureStdout(() => OceanFluidCli.Apply(debugWorld, ["--ocean-fluid-debug", arg]));
                if (debugSettings.oceanFluidDebug != view ||
                    !debugEcho.Contains($"debug={echoToken} paused=", StringComparison.Ordinal))
                {
                    Console.WriteLine($"        debug token '{arg}': expected {view}/{echoToken}, got {debugSettings.oceanFluidDebug}");
                    debugTokensOk = false;
                }
            }
            Check("every --ocean-fluid-debug token maps to its enum and echoes canonically", debugTokensOk);
            ok &= debugTokensOk;

            // Quality token table with tier table in the echo.
            (string Arg, OceanFluidQuality Quality, string EchoToken, int Grid, int Particles)[] qualityCases =
            [
                ("low", OceanFluidQuality.Low, "low", 40, 80000),
                ("medium", OceanFluidQuality.Medium, "medium", 48, 140000),
                ("med", OceanFluidQuality.Medium, "medium", 48, 140000),
                ("high", OceanFluidQuality.High, "high", 64, 300000),
            ];
            bool qualityTokensOk = true;
            foreach ((string arg, OceanFluidQuality quality, string echoToken, int grid, int particles) in qualityCases)
            {
                World qualityWorld = NewStarterWorld("oceanfluid-cli-quality");
                OceanSettings qualitySettings = FindOceanSettings(qualityWorld)!;
                string qualityEcho = CaptureStdout(() => OceanFluidCli.Apply(qualityWorld, ["--ocean-fluid-quality", arg]));
                if (qualitySettings.oceanFluidQuality != quality ||
                    !qualityEcho.Contains($"quality={echoToken} grid={grid} particles={particles} ", StringComparison.Ordinal))
                {
                    Console.WriteLine($"        quality token '{arg}': expected {quality}, got {qualitySettings.oceanFluidQuality}");
                    qualityTokensOk = false;
                }
            }
            Check("quality tokens map to Low/Medium/High and the tier grid/particle counts", qualityTokensOk);
            ok &= qualityTokensOk;

            // Anchor parse + clamp.
            var anchorClamp = RunCliOnFreshWorld(["--ocean-fluid-anchor", "20000,-20000,3.5"]);
            bool anchorClampOk = Same(anchorClamp.Settings.oceanFluidAnchor, new float3(10000f, -10000f, 3.5f)) &&
                anchorClamp.Echo.Contains("anchor=10000.00,-10000.00,3.50 debug=", StringComparison.Ordinal);
            Check("--ocean-fluid-anchor clamps each axis to -10000..10000", anchorClampOk);
            ok &= anchorClampOk;

            // Seed clamp.
            var seedHigh = RunCliOnFreshWorld(["--ocean-fluid-seed", "2000000"]);
            var seedLow = RunCliOnFreshWorld(["--ocean-fluid-seed", "-5"]);
            bool seedClampOk = seedHigh.Settings.oceanFluidSeed == 1_000_000 &&
                seedHigh.Echo.Contains("seed=1000000 resetToken=", StringComparison.Ordinal) &&
                seedLow.Settings.oceanFluidSeed == 0 &&
                seedLow.Echo.Contains("seed=0 resetToken=", StringComparison.Ordinal);
            Check("--ocean-fluid-seed clamps to 0..1000000", seedClampOk);
            ok &= seedClampOk;

            // Reset token bumps once per flag and clamps at 1000000.
            World resetWorld = NewStarterWorld("oceanfluid-cli-reset");
            OceanSettings resetSettings = FindOceanSettings(resetWorld)!;
            string resetOne = CaptureStdout(() => OceanFluidCli.Apply(resetWorld, ["--ocean-fluid-reset"]));
            string resetTwo = CaptureStdout(() => OceanFluidCli.Apply(resetWorld, ["--ocean-fluid-reset"]));
            resetSettings.oceanFluidResetToken = 1_000_000;
            string resetMax = CaptureStdout(() => OceanFluidCli.Apply(resetWorld, ["--ocean-fluid-reset"]));
            bool resetOk = resetOne.Contains("resetToken=1 scene=none", StringComparison.Ordinal) &&
                resetTwo.Contains("resetToken=2 scene=none", StringComparison.Ordinal) &&
                resetSettings.oceanFluidResetToken == 1_000_000 &&
                resetMax.Contains("resetToken=1000000 scene=none", StringComparison.Ordinal);
            Check("--ocean-fluid-reset bumps the token once per run and clamps at 1000000", resetOk);
            ok &= resetOk;

            // Missing Environment/OceanSettings: never crash, never invent entities.
            World bare = new("oceanfluid-cli-bare");
            string bareEcho = string.Empty;
            string? bareError = null;
            try
            {
                bareEcho = CaptureStdout(() => OceanFluidCli.Apply(bare, ["--ocean-fluid", "on", "--ocean-fluid-quality", "low"]));
            }
            catch (Exception ex)
            {
                bareError = ex.Message;
            }
            bool bareOk = bareError == null && bare.entities.Count == 0 &&
                bareEcho.Contains("enabled=off ocean=off active=off quality=medium", StringComparison.Ordinal);
            Check("world without an Environment does not crash or invent entities (echoes off defaults)", bareOk);
            ok &= bareOk;

            World envOnly = new("oceanfluid-cli-env-only");
            uint envEntity = envOnly.CreateEntity("Environment");
            envOnly.AddComponent(envEntity, new Environment());
            string envEcho = CaptureStdout(() => OceanFluidCli.Apply(
                envOnly, ["--ocean-fluid", "on", "--ocean-fluid-quality", "low"]));
            OceanSettings? created = envOnly.GetComponent<OceanSettings>(envEntity);
            bool createdOk = created != null && created.oceanFluidEnabled &&
                created.oceanFluidQuality == OceanFluidQuality.Low &&
                envEcho.Contains("enabled=on ocean=off active=off quality=low grid=40 particles=80000", StringComparison.Ordinal);
            Check("missing OceanSettings is created on the active Environment and receives the flags", createdOk);
            ok &= createdOk;

            // Strict rejection table: unknown flags, missing values, bad domains, value on bare switches.
            (string Name, string[] Args, string Fragment)[] errorCases =
            [
                ("unknown flag", ["--ocean-fluid-qualit", "low"], "Unknown ocean-fluid option '--ocean-fluid-qualit'"),
                ("unknown flag = form", ["--ocean-fluid-scene=wake", "--ocean-fluid-bogus=1"], "Unknown ocean-fluid option '--ocean-fluid-bogus'"),
                ("unknown negative flag", ["--no-ocean-fluid-bogus"], "Unknown ocean-fluid option '--no-ocean-fluid-bogus'"),
                ("missing --ocean-fluid value", ["--ocean-fluid"], "expects a value"),
                ("missing quality value", ["--ocean-fluid-quality"], "expects a value"),
                ("missing quality value before flag", ["--ocean-fluid-quality", "--ocean-fluid", "on"], "expects a value"),
                ("missing anchor value", ["--ocean-fluid-anchor"], "expects a value"),
                ("missing debug value", ["--ocean-fluid-debug"], "expects a value"),
                ("missing paused value", ["--ocean-fluid-paused"], "expects a value"),
                ("missing seed value", ["--ocean-fluid-seed"], "expects a value"),
                ("missing scene value", ["--ocean-fluid-scene"], "requires a value"),
                ("bad toggle", ["--ocean-fluid", "maybe"], "expects on or off"),
                ("bad coupling", ["--ocean-fluid-coupling", "maybe"], "expects on or off"),
                ("bad foam (= form)", ["--ocean-fluid-foam=maybe"], "expects on or off"),
                ("bad paused", ["--ocean-fluid-paused", "maybe"], "expects on or off"),
                ("bad diagnostics", ["--ocean-fluid-diagnostics=maybe"], "expects on or off"),
                ("bad quality", ["--ocean-fluid-quality", "ultra"], "expects low, medium or high"),
                ("empty quality", ["--ocean-fluid-quality="], "expects low, medium or high"),
                ("bad debug", ["--ocean-fluid-debug", "bogus"], "expects none, ocean-only"),
                ("bad scene", ["--ocean-fluid-scene", "wakee"], "Unknown ocean fluid scene"),
                ("bad seed", ["--ocean-fluid-seed", "1.5"], "expects an integer"),
                ("bad seed text", ["--ocean-fluid-seed", "abc"], "expects an integer"),
                ("anchor arity", ["--ocean-fluid-anchor", "1,2"], "expects x,y,z"),
                ("anchor number", ["--ocean-fluid-anchor", "1,x,3"], "expects x,y,z"),
                ("anchor NaN", ["--ocean-fluid-anchor", "NaN,0,0"], "expects x,y,z"),
                ("negative flag with value", ["--no-ocean-fluid=on"], "does not take a value"),
                ("negative coupling with value", ["--no-ocean-fluid-coupling=off"], "does not take a value"),
                ("reset with value", ["--ocean-fluid-reset=2"], "does not take a value"),
                ("empty toggle", ["--ocean-fluid="], "expects on or off"),
                ("empty scene", ["--ocean-fluid-scene="], "requires a value"),
                ("empty diagnostics", ["--ocean-fluid-diagnostics="], "expects on or off"),
            ];
            bool errorsOk = true;
            foreach ((string name, string[] badArgs, string fragment) in errorCases)
            {
                string? message = CliError(NewStarterWorld("oceanfluid-cli-error"), badArgs);
                if (message is null || !message.Contains(fragment, StringComparison.Ordinal))
                {
                    Console.WriteLine($"        {name}: expected '{fragment}', got {(message is null ? "<no exception>" : "'" + message + "'")}");
                    errorsOk = false;
                }
            }
            Check("strict parsing rejects unknown, missing, malformed and out-of-domain arguments", errorsOk);
            ok &= errorsOk;

            // Render-command integration: ApplyTestRenderOptions must accept --ocean-fluid*
            // without tripping ApplyOceanOptions' strict ocean allowlist or breaking --ocean*.
            WorldManager.CreateDefaultWorld(makeCurrent: true);
            World integratedWorld = WorldManager.CurrentWorld!;
            OceanSettings integratedSettings = FindOceanSettings(integratedWorld)!;
            string integratedEcho = string.Empty;
            string? integratedError = null;
            try
            {
                integratedEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                [
                    "--ocean", "on", "--ocean-level", "3",
                    "--ocean-fluid", "on", "--ocean-fluid-quality", "low", "--no-ocean-fluid-foam",
                ]));
            }
            catch (Exception ex)
            {
                integratedError = ex.Message;
            }
            bool integratedOk = integratedError == null &&
                integratedSettings.oceanEnabled &&
                integratedSettings.oceanLevel == 3f &&
                integratedSettings.oceanFluidEnabled &&
                integratedSettings.oceanFluidQuality == OceanFluidQuality.Low &&
                integratedSettings.oceanFluidCoupling &&
                !integratedSettings.oceanFluidFoam &&
                integratedEcho.Contains(
                    "ocean-fluid: enabled=on ocean=on active=on quality=low grid=40 particles=80000 coupling=on foam=off",
                    StringComparison.Ordinal);
            Check("ApplyTestRenderOptions accepts --ocean-fluid* alongside --ocean* and applies both", integratedOk);
            ok &= integratedOk;

            string? deferredError = ArgumentError(() => DivisionCLI.ApplyTestRenderOptions(["--ocean-fluid-qualit", "low"]));
            bool deferredOk = deferredError != null &&
                deferredError.Contains("Unknown ocean-fluid option '--ocean-fluid-qualit'", StringComparison.Ordinal) &&
                !deferredError.Contains("Unknown ocean flag", StringComparison.Ordinal);
            Check("ApplyOceanOptions defers --ocean-fluid* to OceanFluidCli's strict allowlist", deferredOk);
            ok &= deferredOk;

            string offEcho = string.Empty;
            string? offError = null;
            try
            {
                offEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                    ["--ocean", "on", "--no-ocean", "--ocean-fluid", "on"]));
            }
            catch (Exception ex)
            {
                offError = ex.Message;
            }
            bool offGateOk = offError == null &&
                !FindOceanSettings(integratedWorld)!.oceanEnabled &&
                offEcho.Contains("ocean-fluid: enabled=on ocean=off active=off", StringComparison.Ordinal);
            Check("existing --ocean/--no-ocean parsing still wins; echo reports active=off", offGateOk);
            ok &= offGateOk;

            RenderPipeline.OceanFluidDiagnostics = false;
            return ok;
        }

        // ---------------------------------------------------------------- pipeline readback (opt-in)

        /// <summary>
        /// Section 2 extension point: the RenderPipeline Ocean Fluid APIs. The checks below
        /// are render-free (a fresh pipeline has no GPU allocations, so the Memory snapshot and
        /// probe are the documented defaults). GPU capture checks are added here once the
        /// wake render is final: bind a wake world, render fixed frames, assert
        /// GetOceanFluidMemoryStats() is Active with per-tier grid/particle/SDF counts and
        /// TotalBytes == sum of the byte buckets, ReadOceanFluidProbe() has zero NaNs and
        /// finite bounds, pause/reset/seed determinism, and off-state identity.
        /// </summary>
        private static bool PipelineReadbackChecks()
        {
            Console.WriteLine("== pipeline API (opt-in) ==");
            bool ok = true;
            using RenderPipeline pipeline = new();

            OceanFluidMemoryStats stats = pipeline.GetOceanFluidMemoryStats();
            bool inactive = !stats.Active &&
                stats.GridResolution == 0 &&
                stats.ParticleCapacity == 0 &&
                stats.SdfResolution == 0 &&
                stats.TotalBytes == 0 &&
                stats.GpuBytes == 0 &&
                stats.ParticleBufferBytes == 0 &&
                stats.GridBytes == 0 &&
                stats.SdfBytes == 0 &&
                stats.CouplingBytes == 0 &&
                stats.RenderTargetBytes == 0;
            Check("fresh RenderPipeline reports inactive Ocean Fluid memory stats", inactive);
            ok &= inactive;

            OceanFluidProbeStats probe = pipeline.ReadOceanFluidProbe();
            bool probeOk = probe.Particles == 0 && probe.NanParticles == 0 &&
                probe.MaxSpeed == 0f && probe.MeanSpeed == 0f &&
                probe.PressureIterations == 0 && probe.TimeSeconds == 0f;
            Check("fresh RenderPipeline Ocean Fluid probe is empty and finite", probeOk);
            ok &= probeOk;

            float residual = pipeline.ReadOceanFluidResidual();
            bool residualOk = residual == 0f && float.IsFinite(residual);
            Check("fresh RenderPipeline Ocean Fluid residual is zero", residualOk);
            ok &= residualOk;

            return ok;
        }

        // ---------------------------------------------------------------- helpers

        private static World NewStarterWorld(string name)
        {
            World world = new(name);
            WorldTemplates.AddStarterScene(world);
            return world;
        }

        private static (World World, OceanSettings Settings, string Echo) RunCliOnFreshWorld(
            string[] args, bool oceanOn = false)
        {
            World world = NewStarterWorld("oceanfluid-cli");
            OceanSettings settings = FindOceanSettings(world)!;
            if (oceanOn) settings.oceanEnabled = true;
            if (OceanFluidScenes.ActiveName(args) != "none") OceanFluidScenes.Apply(world, args);
            string echo = CaptureStdout(() => OceanFluidCli.Apply(world, args));
            return (world, settings, echo);
        }

        private static string CaptureStdout(Action action)
        {
            TextWriter original = Console.Out;
            using StringWriter writer = new(CultureInfo.InvariantCulture);
            Console.SetOut(writer);
            try
            {
                action();
            }
            finally
            {
                Console.SetOut(original);
            }
            return writer.ToString();
        }

        private static string? CliError(World world, string[] args)
        {
            try
            {
                OceanFluidCli.Apply(world, args);
                return null;
            }
            catch (ArgumentException ex)
            {
                return ex.Message;
            }
        }

        private static string? ArgumentError(Action action)
        {
            try
            {
                action();
                return null;
            }
            catch (ArgumentException ex)
            {
                return ex.Message;
            }
        }

        private static OceanSettings? FindOceanSettings(World world)
        {
            foreach ((uint id, OceanSettings settings) in world.QueryData<OceanSettings>())
                if (world.IsEntityEnabled(id)) return settings;
            return null;
        }

        private static CloudSettings? FindCloudSettings(World world)
        {
            foreach ((uint id, CloudSettings clouds) in world.QueryData<CloudSettings>())
                if (world.IsEntityEnabled(id)) return clouds;
            return null;
        }

        private static Transform? FindCameraTransform(World world)
        {
            foreach ((uint id, Transform transform) in world.QueryData<Transform>())
                if (world.HasComponent<Camera>(id)) return transform;
            return null;
        }

        private static uint FindEntityByName(World world, string name)
        {
            foreach (uint id in world.entities)
                if (world.TryGetEntityName(id) == name) return id;
            return uint.MaxValue;
        }

        private static ComponentData? FindComponent(WorldData? data, Type type)
        {
            if (data?.Entities is null) return null;
            string fullName = type.FullName ?? type.Name;
            foreach (EntityData entity in data.Entities)
            {
                foreach (ComponentData component in entity.Components)
                {
                    if (component.TypeName == fullName) return component;
                }
            }
            return null;
        }

        private static bool PublicFieldsEqual(object a, object b)
        {
            FieldInfo[] fields = a.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance);
            foreach (FieldInfo field in fields)
                if (!Equals(field.GetValue(a), field.GetValue(b))) return false;
            return true;
        }

        private static bool OceanFluidFieldsEqual(OceanSettings a, OceanSettings b) =>
            a.oceanFluidEnabled == b.oceanFluidEnabled &&
            a.oceanFluidQuality == b.oceanFluidQuality &&
            a.oceanFluidCoupling == b.oceanFluidCoupling &&
            a.oceanFluidFoam == b.oceanFluidFoam &&
            Same(a.oceanFluidAnchor, b.oceanFluidAnchor) &&
            a.oceanFluidDebug == b.oceanFluidDebug &&
            a.oceanFluidPaused == b.oceanFluidPaused &&
            a.oceanFluidSeed == b.oceanFluidSeed &&
            a.oceanFluidResetToken == b.oceanFluidResetToken &&
            a.oceanFluidStateVersion == b.oceanFluidStateVersion;

        private static bool Same(float3 a, float3 b) => a.x == b.x && a.y == b.y && a.z == b.z;

        private static bool Same(float4 a, float4 b) =>
            a.x == b.x && a.y == b.y && a.z == b.z && a.w == b.w;

        private static bool Near(float3 a, float3 b, float epsilon = 1e-4f) =>
            MathF.Abs(a.x - b.x) <= epsilon &&
            MathF.Abs(a.y - b.y) <= epsilon &&
            MathF.Abs(a.z - b.z) <= epsilon;

        private static float Luminance(float4 color) => (color.x + color.y + color.z) / 3f;

        private static void Check(string name, bool passed)
        {
            if (passed) _passed++; else _failed++;
            Console.WriteLine(passed ? $"  PASS  {name}" : $"  FAIL  {name}");
        }

        private static string GetString(string[] args, string name, string fallback)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
        }

        private static bool HasFlag(string[] args, string name) => Array.IndexOf(args, name) >= 0;
    }
}
