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
using DivisionEngine.Components.FieldAttributes;
using DivisionEngine.Components.Lights;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Primitives;
using DivisionEngine.MathUtilities;
using DivisionEngine.Rendering;
using DivisionEngine.Rendering.Ocean;
using DivisionEngine.Serialization;
using Environment = DivisionEngine.Components.Environment;
using static DivisionEngine.Editor.CliArgs;
using static DivisionEngine.Editor.CliChecks;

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

        public static bool Run(string[] args)
        {
            CliArgs.Validate(args, new[] { "--out", "--out-dir", "--pipeline" });
            CliChecks.Reset();
            _outDir = GetOutputPath(args, _outDir);
            Directory.CreateDirectory(_outDir);
            Console.WriteLine($"oceanfluidtest: out={_outDir} (fast authoring/CLI checks; --pipeline adds GPU readbacks)");
            bool ok = true;
            try
            {
                ok &= AuthoringDefaultsCloneAndSerialization();
                ok &= WaveScaleCurvesChecks();
                ok &= RetiredFieldsAndSeaStateChecks();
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
            Console.WriteLine($"oceanfluidtest: {CliChecks.Passed} passed, {CliChecks.Failed} failed -> {(ok && CliChecks.Failed == 0 ? "PASS" : "FAIL")}");
            DivisionCLI.SetExitCode(ok && CliChecks.Failed == 0 ? 0 : 1);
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
                oceanRefractionEnabled = false,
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
            clone.oceanRefractionEnabled = true;
            bool independent = mutated.oceanFluidEnabled &&
                mutated.oceanFluidQuality == OceanFluidQuality.High &&
                Same(mutated.oceanFluidAnchor, new float3(3.5f, 1.25f, -7.75f)) &&
                mutated.oceanFluidDebug == OceanFluidDebugView.Pressure &&
                mutated.oceanFluidSeed == 4242 && !mutated.oceanRefractionEnabled;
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
                settings.oceanRefractionEnabled = false;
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
                serialized.Contains("oceanRefractionEnabled", StringComparison.Ordinal) &&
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
                savedSettings.Properties.GetValueOrDefault("oceanRefractionEnabled") == "False" &&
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
                loadedSettings.oceanEnabled && loadedSettings.oceanLevel == 1.5f &&
                !loadedSettings.oceanRefractionEnabled;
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

        // ---------------------------------------------------------------- retired fields + sea state

        // ---------------------------------------------------------------- wave horizontal scales + curves

        private static bool WaveScaleCurvesChecks()
        {
            Console.WriteLine("== authoring: wave horizontal scales / curves ==");
            bool ok = true;

            Curve emptyCurve = new();
            Curve clearedCurve = Curve.Constant(0f, 1f, 2f);
            clearedCurve.ClearKeys();
            Curve ampRamp = Curve.Linear(0f, 1.5f, 1f, 0.5f);
            Curve wlRamp = Curve.Linear(0f, 1f, 1f, 0.5f);
            Curve coverageRamp = Curve.Linear(0f, 0f, 1f, 0.5f);
            Curve coastRamp = Curve.Linear(0f, 0.25f, 1f, 0.9f);
            bool helperOk = OceanCurves.EvaluateFactor(emptyCurve, 0.5f) == 1f &&
                OceanCurves.EvaluateFactor(null, 0.5f) == 1f &&
                OceanCurves.EvaluateFactor(clearedCurve, 0.5f) == 1f &&
                OceanCurves.IsIdentity(emptyCurve) &&
                OceanCurves.IsIdentity(null) &&
                OceanCurves.IsIdentity(clearedCurve) &&
                OceanCurves.IsIdentity(OceanCurves.DefaultMultiplierCurve()) &&
                !OceanCurves.IsIdentity(ampRamp) &&
                MathF.Abs(OceanCurves.EvaluateFactor(ampRamp, 0f) - 1.5f) < 1e-5f &&
                MathF.Abs(OceanCurves.EvaluateFactor(ampRamp, 1f) - 0.5f) < 1e-5f;
            Check("OceanCurves: null/empty/cleared = 1.0; ramps evaluate and are non-identity", helperOk);
            ok &= helperOk;
            bool coverageHelperOk = OceanCurves.EvaluateCoverage(emptyCurve, 0.35f) == 0.35f &&
                OceanCurves.EvaluateCoverage(null, 0.35f) == 0.35f &&
                OceanCurves.EvaluateCoverage(clearedCurve, 0.35f) == 0.35f &&
                OceanCurves.IsCoverageIdentity(emptyCurve) &&
                OceanCurves.IsCoverageIdentity(null) &&
                OceanCurves.IsCoverageIdentity(clearedCurve) &&
                !OceanCurves.IsCoverageIdentity(OceanCurves.DefaultCoverageCurve()) &&
                MathF.Abs(OceanCurves.EvaluateCoverage(OceanCurves.DefaultCoverageCurve(), 0.75f) - 0.84f) < 1e-5f &&
                MathF.Abs(OceanCurves.EvaluateCoverage(OceanCurves.DefaultCoverageCurve(), 0.5f) - 0.5275f) < 1e-5f &&
                !OceanCurves.IsCoverageIdentity(coverageRamp) &&
                MathF.Abs(OceanCurves.EvaluateCoverage(coverageRamp, 0.5f) - 0.25f) < 1e-5f &&
                OceanCurves.EvaluateCoverage(coverageRamp, 2f) == 0.5f &&
                OceanCurves.EvaluateCoverage(coverageRamp, -1f) == 0f;
            Check("OceanCurves: coverage remap null/empty/cleared = identity y=x; ramps clamp 0..1", coverageHelperOk);
            ok &= coverageHelperOk;
            Curve coastFlat = Curve.Constant(0f, 1f, 1.5f);
            bool coastHelperOk = OceanCurves.EvaluateCoastWaveFactor(emptyCurve, 0.5f) == 1f &&
                OceanCurves.EvaluateCoastWaveFactor(null, 0.5f) == 1f &&
                OceanCurves.EvaluateCoastWaveFactor(clearedCurve, 0.5f) == 1f &&
                OceanCurves.IsCoastWaveIdentity(emptyCurve) &&
                OceanCurves.IsCoastWaveIdentity(null) &&
                OceanCurves.IsCoastWaveIdentity(clearedCurve) &&
                !OceanCurves.IsCoastWaveIdentity(OceanCurves.DefaultCoastWaveCurve()) &&
                MathF.Abs(OceanCurves.EvaluateCoastWaveFactor(OceanCurves.DefaultCoastWaveCurve(), 0f) - 0.18f) < 1e-4f &&
                MathF.Abs(OceanCurves.EvaluateCoastWaveFactor(OceanCurves.DefaultCoastWaveCurve(), 0.5f) - 0.59f) < 0.01f &&
                MathF.Abs(OceanCurves.EvaluateCoastWaveFactor(OceanCurves.DefaultCoastWaveCurve(), 1f) - 1f) < 1e-4f &&
                MathF.Abs(OceanCurves.EvaluateCoastWaveFactor(coastRamp, 0.5f) - 0.575f) < 1e-5f &&
                OceanCurves.EvaluateCoastWaveFactor(coastRamp, 2f) == 0.9f &&
                OceanCurves.EvaluateCoastWaveFactor(coastRamp, -1f) == 0.25f &&
                OceanCurves.EvaluateCoastWaveFactor(coastFlat, 0.5f) == 1f;
            Check("OceanCurves: coast curve null/empty/cleared = 1.0; default floor/endpoints; outputs clamp 0..1", coastHelperOk);
            ok &= coastHelperOk;

            OceanSettings defaults = new();
            bool defaultsOk = MathF.Abs(defaults.oceanSpectrumHorizontalScale - 0.769802f) < 1e-4f &&
                MathF.Abs(defaults.oceanSpectrumWidthScale0 - 0.75f) < 1e-4f &&
                defaults.oceanSpectrumWavelengthScale0 == 1f &&
                defaults.oceanSpectrumWavelengthScale5 == 1f &&
                defaults.oceanSpectrumWidthScale5 == 1f &&
                MathF.Abs(defaults.oceanWaveHeight - 1.173913f) < 1e-4f &&
                defaults.oceanSpectrumModel == OceanSpectrumModel.Jonswap &&
                MathF.Abs(defaults.oceanSwellDirectionDeg - 139.09091f) < 1e-3f &&
                MathF.Abs(defaults.oceanSwellSpreadDeg - 58.333332f) < 1e-3f &&
                OceanCurves.IsIdentity(defaults.oceanSpectrumAmplitudeCurve) &&
                OceanCurves.IsIdentity(defaults.oceanSpectrumWavelengthCurve) &&
                MathF.Abs(OceanCurves.EvaluateCoverage(defaults.oceanFoamCoverageCurve, 0.584375024f) - 0.813846231f) < 1e-4f &&
                // Final keep/remove defaults: TestWater9 motion/foam (gains 3.344/1.447/.5614, Sea State
                // Off, foam master 1 + TestWater9 coverage curve, gust .127, shallows 1) on top of the
                // golden pre-F1 look (legacy deepColor body 0.12/0.30/0.55, absorption .30/.07/.02,
                // scattering .01/.014/.018, max path 200 m, reflection roughness .35, legacy SSS tint
                // 0.10 with physical SSS opt-in only, F5 opt-in only). The deep-scatter anchor maps
                // the golden IOP defaults to 0.12/0.30/0.55.
                defaults.oceanEnabled && defaults.oceanQuality == OceanSettings.OceanQuality.High &&
                MathF.Abs(defaults.oceanSpectrumGainSwell - 3.3442624f) < 1e-5f &&
                MathF.Abs(defaults.oceanSpectrumGainWind - 1.4468085f) < 1e-5f &&
                MathF.Abs(defaults.oceanSpectrumGainRipple - 0.5614035f) < 1e-5f &&
                MathF.Abs(defaults.oceanShallowsMaxDepthM - 1f) < 1e-5f &&
                MathF.Abs(defaults.oceanCoastWaveStrength - 1f) < 1e-5f &&
                MathF.Abs(defaults.oceanCoastWaveReachM - 12f) < 1e-5f &&
                !OceanCurves.IsCoastWaveIdentity(defaults.oceanCoastWaveCurve) &&
                MathF.Abs(OceanCurves.EvaluateCoastWaveFactor(defaults.oceanCoastWaveCurve, 0f) - 0.18f) < 1e-4f &&
                MathF.Abs(OceanCurves.EvaluateCoastWaveFactor(defaults.oceanCoastWaveCurve, 0.5f) - 0.59f) < 0.01f &&
                defaults.oceanSeaState == OceanSeaStateMode.Off &&
                MathF.Abs(defaults.oceanGustRate - 0.12717392f) < 1e-5f &&
                MathF.Abs(defaults.oceanFoamCoverage - -1f) < 1e-5f &&
                !defaults.oceanDeepColorFromIops &&
                MathF.Abs(defaults.oceanDeepColor.x - 0.12f) < 1e-5f &&
                MathF.Abs(defaults.oceanDeepColor.y - 0.30f) < 1e-5f &&
                MathF.Abs(defaults.oceanDeepColor.z - 0.55f) < 1e-5f &&
                MathF.Abs(OceanGenera.OceanDeepScatterFromIops(defaults.oceanWaterAbsorption, defaults.oceanWaterScattering).x - 0.12f) < 1e-5f &&
                MathF.Abs(OceanGenera.OceanDeepScatterFromIops(defaults.oceanWaterAbsorption, defaults.oceanWaterScattering).y - 0.30f) < 1e-5f &&
                MathF.Abs(OceanGenera.OceanDeepScatterFromIops(defaults.oceanWaterAbsorption, defaults.oceanWaterScattering).z - 0.55f) < 1e-5f &&
                MathF.Abs(defaults.oceanWaterAbsorption.x - 0.30f) < 1e-5f &&
                MathF.Abs(defaults.oceanWaterAbsorption.y - 0.070f) < 1e-5f &&
                MathF.Abs(defaults.oceanWaterAbsorption.z - 0.020f) < 1e-5f &&
                MathF.Abs(defaults.oceanWaterScattering.x - 0.010f) < 1e-5f &&
                MathF.Abs(defaults.oceanWaterScattering.y - 0.014f) < 1e-5f &&
                MathF.Abs(defaults.oceanWaterScattering.z - 0.018f) < 1e-5f &&
                MathF.Abs(defaults.oceanWaterMaxPathM - 200f) < 1e-5f &&
                // SSS: legacy golden Jacobian tint 0.10 is the default; physical F4/F4b is opt-in only.
                MathF.Abs(defaults.oceanSssStrength - 0.10f) < 1e-5f &&
                !defaults.oceanSssPhysical &&
                MathF.Abs(defaults.oceanSssPhysicalStrength - 1f) < 1e-5f &&
                MathF.Abs(defaults.oceanSssTint.x - 0.08850684f) < 1e-5f &&
                MathF.Abs(defaults.oceanSssTint.y - 0.497f) < 1e-5f &&
                MathF.Abs(defaults.oceanSssTint.z - 0.45615074f) < 1e-5f &&
                MathF.Abs(defaults.oceanSssBase - 0f) < 1e-5f &&
                MathF.Abs(defaults.oceanSssSun - 1.7f) < 1e-5f &&
                MathF.Abs(defaults.oceanSssSunFallOff - 5f) < 1e-5f &&
                MathF.Abs(defaults.oceanSpectrumNormalGain - 1f) < 1e-5f &&
                MathF.Abs(defaults.oceanReflectionGain - 1f) < 1e-5f &&
                MathF.Abs(defaults.oceanFresnelCap - 1f) < 1e-5f &&
                MathF.Abs(defaults.oceanReflectionRoughness - 0.35f) < 1e-5f &&
                defaults.oceanSsrEnabled &&
                MathF.Abs(defaults.oceanSsrStrength - 1f) < 1e-5f &&
                MathF.Abs(defaults.oceanSsrMaxDistanceM - 1000f) < 1e-5f &&
                defaults.oceanRefractionEnabled &&
                defaults.oceanWaveShadowsEnabled &&
                MathF.Abs(defaults.oceanFoam - 1f) < 1e-5f &&
                MathF.Abs(defaults.oceanFoamPatchScaleM - 16f) < 1e-5f &&
                MathF.Abs(defaults.oceanFoamCapScaleM - 2.2f) < 1e-5f &&
                MathF.Abs(defaults.oceanFoamResidual - 0f) < 1e-5f &&
                // Unified Crest Foam persistence controls (Crest reference fade/drift).
                MathF.Abs(defaults.oceanFoamFadePerS - 0.8f) < 1e-5f &&
                MathF.Abs(defaults.oceanFoamDrift - 1f) < 1e-5f &&
                defaults.oceanOpticsVersion == 1 &&
                defaults.oceanSunGlitterEnabled &&
                MathF.Abs(defaults.oceanSunGlitterStrength - 1f) < 1e-5f &&
                MathF.Abs(defaults.oceanSunGlitterClamp - 46f) < 1e-5f &&
                // Wet band: above-water swash film only, subtle darkening + weak Fresnel sheen.
                defaults.oceanWetBandEnabled &&
                MathF.Abs(defaults.oceanWetBandStrength - 0.70f) < 1e-5f &&
                MathF.Abs(defaults.oceanWetBandDarkening - 0.22f) < 1e-5f &&
                MathF.Abs(defaults.oceanWetBandReflection - 0.35f) < 1e-5f &&
                MathF.Abs(defaults.oceanWetBandWidth - 0.75f) < 1e-5f;
            Check("OceanSettings defaults: golden body/reflection/SSS + TestWater9 motion/foam (F5 & physical SSS opt-in only; deepColor anchor)", defaultsOk);
            ok &= defaultsOk;

            // SDF-depth SSR controls: defaults + CLI parse/clamp/echo + --no-ocean-ssr alias.
            WorldManager.CreateDefaultWorld(makeCurrent: true);
            OceanSettings ssrSettings = FindOceanSettings(WorldManager.CurrentWorld!)!;
            string ssrEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-ssr-strength", "0.6", "--ocean-ssr-max-distance", "320"]));
            bool ssrParseOk = ssrSettings.oceanSsrEnabled &&
                MathF.Abs(ssrSettings.oceanSsrStrength - 0.6f) < 1e-5f &&
                MathF.Abs(ssrSettings.oceanSsrMaxDistanceM - 320f) < 1e-5f &&
                ssrEcho.Contains("ssr=on ssrStrength=0.60 ssrMaxDist=320", StringComparison.Ordinal);
            Check("CLI --ocean-ssr-strength/--ocean-ssr-max-distance parse, clamp and echo; SSR on by default", ssrParseOk);
            ok &= ssrParseOk;
            string ssrOffEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(["--ocean", "on", "--no-ocean-ssr"]));
            bool ssrOffOk = !ssrSettings.oceanSsrEnabled && ssrOffEcho.Contains("ssr=off", StringComparison.Ordinal);
            Check("--no-ocean-ssr disables SSR and echoes ssr=off", ssrOffOk);
            ok &= ssrOffOk;

            // Wet band controls: defaults + CLI parse/clamp/echo + --no-ocean-wet-band alias.
            string wetEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-wet-band-strength", "0.5", "--ocean-wet-band-darkening", "0.3",
                 "--ocean-wet-band-reflection", "0.2", "--ocean-wet-band-width", "1.2"]));
            bool wetParseOk = ssrSettings.oceanWetBandEnabled &&
                MathF.Abs(ssrSettings.oceanWetBandStrength - 0.5f) < 1e-5f &&
                MathF.Abs(ssrSettings.oceanWetBandDarkening - 0.3f) < 1e-5f &&
                MathF.Abs(ssrSettings.oceanWetBandReflection - 0.2f) < 1e-5f &&
                MathF.Abs(ssrSettings.oceanWetBandWidth - 1.2f) < 1e-5f &&
                wetEcho.Contains("wetBand=on wetStrength=0.50 wetDarkening=0.30 wetReflection=0.20 wetWidth=1.20", StringComparison.Ordinal);
            Check("CLI wet-band strength/darkening/reflection/width parse, clamp and echo", wetParseOk);
            ok &= wetParseOk;
            string wetOffEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(["--ocean", "on", "--no-ocean-wet-band"]));
            bool wetOffOk = !ssrSettings.oceanWetBandEnabled && wetOffEcho.Contains("wetBand=off", StringComparison.Ordinal);
            Check("--no-ocean-wet-band disables the wet pass and echoes wetBand=off", wetOffOk);
            ok &= wetOffOk;

            // Screen-space refraction controls: off alias, explicit off/on, echo; defaults on.
            string refrOffEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--no-ocean-refraction"]));
            bool refrOffOk = !ssrSettings.oceanRefractionEnabled &&
                refrOffEcho.Contains("refraction=off", StringComparison.Ordinal);
            Check("--no-ocean-refraction disables refraction tracing and echoes refraction=off", refrOffOk);
            ok &= refrOffOk;
            string refrExplicitOffEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-refraction", "off"]));
            bool refrExplicitOffOk = !ssrSettings.oceanRefractionEnabled &&
                refrExplicitOffEcho.Contains("refraction=off", StringComparison.Ordinal);
            Check("--ocean-refraction off disables refraction tracing and echoes refraction=off", refrExplicitOffOk);
            ok &= refrExplicitOffOk;
            string refrOnEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-refraction", "on"]));
            bool refrOnOk = ssrSettings.oceanRefractionEnabled &&
                refrOnEcho.Contains("refraction=on", StringComparison.Ordinal);
            Check("--ocean-refraction on enables refraction tracing and echoes refraction=on", refrOnOk);
            ok &= refrOnOk;

            // F4 crest SSS debug view: 12 is accepted and echoed; 11 (F3 visibility) is preserved;
            // values above 12 clamp to 12.
            string sssDebugEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-debug", "12"]));
            bool sssDebugOk = RenderPipeline.OceanDebugView == 12 &&
                sssDebugEcho.Contains("debug=12", StringComparison.Ordinal);
            Check("--ocean-debug 12 selects the F4 crest SSS optical-depth/chord view", sssDebugOk);
            ok &= sssDebugOk;
            string waveVisEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-debug", "11"]));
            bool waveVisOk = RenderPipeline.OceanDebugView == 11 &&
                waveVisEcho.Contains("debug=11", StringComparison.Ordinal);
            Check("--ocean-debug 11 still selects the F3 wave sun/sky visibility view", waveVisOk);
            ok &= waveVisOk;
            string f5DebugEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-debug", "13"]));
            bool f5DebugOk = RenderPipeline.OceanDebugView == 13 &&
                f5DebugEcho.Contains("debug=13", StringComparison.Ordinal);
            Check("--ocean-debug 13 selects the F5 in-water transport view", f5DebugOk);
            ok &= f5DebugOk;
            string coastDebugEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-debug", "14"]));
            bool coastDebugOk = RenderPipeline.OceanDebugView == 14 &&
                coastDebugEcho.Contains("debug=14", StringComparison.Ordinal);
            Check("--ocean-debug 14 selects the SDF coast wave-response view", coastDebugOk);
            ok &= coastDebugOk;
            string sssClampEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-debug", "99"]));
            bool sssClampOk = RenderPipeline.OceanDebugView == 14 &&
                sssClampEcho.Contains("debug=14", StringComparison.Ordinal);
            Check("--ocean-debug values above 14 clamp to the SDF coast view", sssClampOk);
            ok &= sssClampOk;
            RenderPipeline.OceanDebugView = 0;

            // F5 physical in-water transport helpers (render-free): IOP closures, asymptotic
            // deep, path limits, single global calibration scalar and single-scatter gates.
            float3 f5A = new(0.30f, 0.070f, 0.020f);
            float3 f5B = new(0.010f, 0.014f, 0.018f);
            float3 f5C = OceanWaterOptics.Extinction(f5A, f5B);
            float3 f5BB = OceanWaterOptics.Backscatter(f5B);
            float3 f5Rinf = OceanWaterOptics.DeepReflectance(f5A, f5B);
            float3 f5Kd = OceanWaterOptics.DiffuseKd(f5A, f5B);
            bool f5OpticsOk =
                MathF.Abs(f5C.x - 0.310f) < 1e-5f && MathF.Abs(f5C.y - 0.084f) < 1e-5f &&
                MathF.Abs(f5C.z - 0.038f) < 1e-5f &&
                MathF.Abs(f5BB.x - 0.005f) < 1e-6f && MathF.Abs(f5BB.z - 0.009f) < 1e-6f &&
                MathF.Abs(f5Kd.x - 0.305f) < 1e-5f && MathF.Abs(f5Kd.z - 0.029f) < 1e-5f &&
                MathF.Abs(f5Rinf.x - 0.33f * 0.005f / 0.305f) < 1e-5f &&
                MathF.Abs(f5Rinf.z - 0.33f * 0.009f / 0.029f) < 1e-5f &&
                OceanWaterOptics.DeepReflectance(f5A * 2f, f5B).x < f5Rinf.x &&
                OceanWaterOptics.DeepReflectance(f5A, f5B * 2f).x > f5Rinf.x &&
                OceanWaterOptics.SunRefractedCosine(new float3(0f, 1f, 0f)) == 1f &&
                OceanWaterOptics.SunRefractedCosine(new float3(1f, 0f, 0f)) == 0f &&
                OceanWaterOptics.SunBeamCompression(new float3(0f, 1f, 0f)) == 1f &&
                OceanWaterOptics.SunRefractedCosine(new float3(-0.25f, 0.38f, -1f)) > 0.38f &&
                OceanWaterOptics.SunRefractedCosine(new float3(-0.25f, 0.38f, -1f)) < 1f &&
                OceanWaterOptics.SunBeamCompression(new float3(-0.25f, 0.38f, -1f)) < 1f &&
                OceanWaterOptics.SunBeamCompression(new float3(-0.25f, 0.38f, -1f)) > 0f;
            Check("F5 optics: c=a+b, b_b=0.5b, K_d=a+b_b, R_inf=0.33 b_b/(a+b_b), refracted sun cosine + beam compression", f5OpticsOk);
            ok &= f5OpticsOk;

            float3 f5SunBase = new(8f, 7.6f, 6.8f);
            float3 f5SunDir = new(-0.25f, 0.38f, -1f);
            float3 f5Sky = new(4f, 4f, 4f);
            float3 f5Down = OceanWaterOptics.DownwellingIrradianceAtSurface(f5A, f5B, f5SunBase, f5SunDir, f5Sky, 0.7f, 0.95f);
            float3 f5RawDeep = OceanWaterOptics.DeepRadiance(f5A, f5B, f5Down);
            float3 f5Deep = OceanWaterOptics.PhysicalDeepRadianceAtSurface(f5A, f5B, f5SunBase, f5SunDir, f5Sky, 0.7f, 0.95f);
            float3 f5Bg = new(0.2f, 0.1f, 0.05f);
            float3 f5View = new(0f, -0.8f, 0.6f);
            float3 f5ZeroPath = OceanWaterOptics.WaterPathRadiance(f5A, f5B, f5SunBase, f5SunDir, f5Sky,
                0.7f, 0.95f, 0f, f5View, 0f, f5Bg);
            float3 f5ShortPath = OceanWaterOptics.WaterPathRadiance(f5A, f5B, f5SunBase, f5SunDir, f5Sky,
                0.7f, 0.95f, 0f, f5View, 5f, new float3(0f));
            float3 f5LongPath = OceanWaterOptics.WaterPathRadiance(f5A, f5B, f5SunBase, f5SunDir, f5Sky,
                0.7f, 0.95f, 0f, f5View, 200f, new float3(0f));
            float3 f5NoScatter = OceanWaterOptics.WaterPathRadiance(f5A, new float3(0f), f5SunBase, f5SunDir,
                f5Sky, 0.7f, 0.95f, 0f, f5View, 200f, new float3(0f));
            float3 f5SsNoSun = OceanWaterOptics.SingleScatterSun(f5A, f5B, f5SunBase, new float3(0f, -0.2f, 1f),
                f5View, 0f, 10f, 1f, 0.82f);
            float3 f5SsForward = OceanWaterOptics.SingleScatterSun(f5A, f5B, f5SunBase, f5SunDir,
                new float3(0.25f, 0.38f, -1f), 2f, 10f, 1f, 0.82f);
            bool f5PathOk =
                MathF.Abs(f5Deep.x - OceanWaterOptics.TransportCalibration * f5RawDeep.x) < 1e-6f &&
                MathF.Abs(f5Deep.y - OceanWaterOptics.TransportCalibration * f5RawDeep.y) < 1e-6f &&
                MathF.Abs(f5Deep.z - OceanWaterOptics.TransportCalibration * f5RawDeep.z) < 1e-6f &&
                MathF.Abs(f5ZeroPath.x - f5Bg.x) < 1e-6f && MathF.Abs(f5ZeroPath.z - f5Bg.z) < 1e-6f &&
                f5LongPath.z > f5ShortPath.z && f5LongPath.z >= f5Deep.z * 0.99f &&
                f5NoScatter.x < 1e-7f && f5NoScatter.y < 1e-7f && f5NoScatter.z < 1e-7f &&
                f5SsNoSun.x == 0f && f5SsForward.y > 0f;
            Check("F5 path: d=0 returns background, deep build-up reaches the calibrated asymptotic deep, zero scattering gives no in-scatter, single scatter gated by sun", f5PathOk);
            ok &= f5PathOk;

            // F5 art/legacy fallback: --ocean-deep-color sets an explicit override and turns the
            // physical transport off; the echo still reports the legacy colour + deepColorAuto=false.
            string deepOverrideEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-deep-color", "0.1,0.2,0.3"]));
            bool deepOverrideOk = !ssrSettings.oceanDeepColorFromIops &&
                MathF.Abs(ssrSettings.oceanDeepColor.x - 0.1f) < 1e-5f &&
                MathF.Abs(ssrSettings.oceanDeepColor.y - 0.2f) < 1e-5f &&
                MathF.Abs(ssrSettings.oceanDeepColor.z - 0.3f) < 1e-5f &&
                deepOverrideEcho.Contains("deepColor=0.100,0.200,0.300 deepColorAuto=false", StringComparison.Ordinal);
            Check("--ocean-deep-color selects the legacy/art body override (deepColorAuto=false) and echoes it", deepOverrideOk);
            ok &= deepOverrideOk;
            ssrSettings.oceanDeepColorFromIops = true;
            ssrSettings.oceanDeepColor = new float4(0.12f, 0.30f, 0.55f, 1f);
            RenderPipeline.DenoiseChannelDebug = 0;

            // F3 wave shadows toggle: default on; --no-ocean-wave-shadows / --ocean-wave-shadows on
            // parse and echo. F3 itself only runs at very low grazing sun (< 15 deg).
            string waveShadowsOffEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--no-ocean-wave-shadows"]));
            bool waveShadowsOffOk = !ssrSettings.oceanWaveShadowsEnabled &&
                waveShadowsOffEcho.Contains("waveShadows=off", StringComparison.Ordinal);
            string waveShadowsOnEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-wave-shadows", "on"]));
            bool waveShadowsOnOk = ssrSettings.oceanWaveShadowsEnabled &&
                waveShadowsOnEcho.Contains("waveShadows=on", StringComparison.Ordinal);
            Check("--no-ocean-wave-shadows / --ocean-wave-shadows on toggle and echo the F3 wave-shadow switch", waveShadowsOffOk && waveShadowsOnOk);
            ok &= waveShadowsOffOk && waveShadowsOnOk;

            // Unified Crest Foam persistence controls: fade/drift parse, clamp and echo.
            string foamEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-foam-fade", "1.1", "--ocean-foam-drift", "0.5"]));
            bool foamParseOk = MathF.Abs(ssrSettings.oceanFoamFadePerS - 1.1f) < 1e-5f &&
                MathF.Abs(ssrSettings.oceanFoamDrift - 0.5f) < 1e-5f &&
                foamEcho.Contains("foamFade=1.10 foamDrift=0.50", StringComparison.Ordinal);
            Check("CLI --ocean-foam-fade/--ocean-foam-drift parse and echo", foamParseOk);
            ok &= foamParseOk;
            string foamLowEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-foam-fade=0", "--ocean-foam-drift", "-2"]));
            bool foamLowOk = MathF.Abs(ssrSettings.oceanFoamFadePerS - 0.05f) < 1e-5f &&
                MathF.Abs(ssrSettings.oceanFoamDrift - 0f) < 1e-5f &&
                foamLowEcho.Contains("foamFade=0.05 foamDrift=0.00", StringComparison.Ordinal);
            Check("--ocean-foam-fade/--ocean-foam-drift clamp low to 0.05/0", foamLowOk);
            ok &= foamLowOk;
            string foamHighEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-foam-fade", "9", "--ocean-foam-drift=9"]));
            bool foamHighOk = MathF.Abs(ssrSettings.oceanFoamFadePerS - 4f) < 1e-5f &&
                MathF.Abs(ssrSettings.oceanFoamDrift - 4f) < 1e-5f &&
                foamHighEcho.Contains("foamFade=4.00 foamDrift=4.00", StringComparison.Ordinal);
            Check("--ocean-foam-fade/--ocean-foam-drift clamp high to 4/4", foamHighOk);
            ok &= foamHighOk;
            string coverageRampText = Curve.Linear(0f, 0f, 1f, 0.5f).ToString();
            string coverageCurveEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-foam-coverage", "1", "--ocean-foam-coverage-curve", coverageRampText]));
            bool coverageCurveOk = !OceanCurves.IsCoverageIdentity(ssrSettings.oceanFoamCoverageCurve) &&
                MathF.Abs(OceanCurves.EvaluateCoverage(ssrSettings.oceanFoamCoverageCurve, 1f) - 0.5f) < 1e-5f &&
                coverageCurveEcho.Contains("foamTarget=1.000 foamRemap=0.500", StringComparison.Ordinal);
            Check("CLI --ocean-foam-coverage-curve parses, remaps foamTarget and echoes foamRemap", coverageCurveOk);
            ok &= coverageCurveOk;
            string contactEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-contact-foam", "0.7", "--ocean-contact-reach", "3.5"]));
            bool contactOk = MathF.Abs(ssrSettings.oceanShoreFoam - 0.7f) < 1e-5f &&
                MathF.Abs(ssrSettings.oceanFoamShoreDepthM - 3.5f) < 1e-5f &&
                contactEcho.Contains("shoreFoam=0.70 shoreDepth=3.5", StringComparison.Ordinal);
            string contactLegacyEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-shore-foam", "0.4", "--ocean-foam-shore-depth", "1.5"]));
            bool contactLegacyOk = MathF.Abs(ssrSettings.oceanShoreFoam - 0.4f) < 1e-5f &&
                MathF.Abs(ssrSettings.oceanFoamShoreDepthM - 1.5f) < 1e-5f &&
                contactLegacyEcho.Contains("shoreFoam=0.40 shoreDepth=1.5", StringComparison.Ordinal);
            Check("CLI --ocean-contact-foam/--ocean-contact-reach parse; legacy shore-foam flags alias them",
                contactOk && contactLegacyOk);
            ok &= contactOk && contactLegacyOk;
            string coastCurveText = coastRamp.ToString();
            string coastEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-coast-wave-strength", "0.6", "--ocean-coast-reach", "24",
                 "--ocean-coast-wave-curve", coastCurveText]));
            bool coastParseOk = MathF.Abs(ssrSettings.oceanCoastWaveStrength - 0.6f) < 1e-5f &&
                MathF.Abs(ssrSettings.oceanCoastWaveReachM - 24f) < 1e-5f &&
                MathF.Abs(OceanCurves.EvaluateCoastWaveFactor(ssrSettings.oceanCoastWaveCurve, 0.5f) - 0.575f) < 1e-5f &&
                coastEcho.Contains("ocean-coast: strength=0.60 reach=24.0m curve=(Curve:", StringComparison.Ordinal);
            Check("CLI --ocean-coast-wave-strength/--ocean-coast-reach/--ocean-coast-wave-curve parse and echo", coastParseOk);
            ok &= coastParseOk;
            string coastClampEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-coast-wave-strength", "-3", "--ocean-coast-reach", "0"]));
            bool coastClampOk = ssrSettings.oceanCoastWaveStrength == 0f &&
                MathF.Abs(ssrSettings.oceanCoastWaveReachM - 1f) < 1e-5f &&
                coastClampEcho.Contains("ocean-coast: strength=0.00 reach=1.0m", StringComparison.Ordinal);
            Check("CLI --ocean-coast-wave-strength clamps 0..1; --ocean-coast-reach clamps 1..500", coastClampOk);
            ok &= coastClampOk;
            ssrSettings.oceanCoastWaveStrength = 1f;
            ssrSettings.oceanCoastWaveReachM = 12f;
            ssrSettings.oceanCoastWaveCurve = OceanCurves.DefaultCoastWaveCurve();

            // SSS (keep/remove review): --ocean-sss-strength is the legacy golden crest-tint strength
            // (0..0.5); the old Crest-pinch tint/base/sun/falloff flags now drive the DEFAULT tint.
            // The physical F4/F4b model is opt-in via --ocean-sss-physical with
            // --ocean-sss-physical-strength (0..4). Verify parsing, clamping and echo.
            string lookEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-sss-strength", "0.2", "--ocean-sss-tint", "0.1,0.5,0.45",
                 "--ocean-sss-base", "0.1", "--ocean-sss-sun", "2.0", "--ocean-sss-sun-falloff", "6",
                 "--ocean-foam", "0.7", "--ocean-foam-cap-scale", "4.5"]));
            bool lookParseOk = MathF.Abs(ssrSettings.oceanSssStrength - 0.2f) < 1e-5f &&
                MathF.Abs(ssrSettings.oceanSssTint.x - 0.1f) < 1e-5f &&
                MathF.Abs(ssrSettings.oceanSssTint.y - 0.5f) < 1e-5f &&
                MathF.Abs(ssrSettings.oceanSssTint.z - 0.45f) < 1e-5f &&
                MathF.Abs(ssrSettings.oceanSssBase - 0.1f) < 1e-5f &&
                MathF.Abs(ssrSettings.oceanSssSun - 2.0f) < 1e-5f &&
                MathF.Abs(ssrSettings.oceanSssSunFallOff - 6f) < 1e-5f &&
                MathF.Abs(ssrSettings.oceanFoam - 0.7f) < 1e-5f &&
                MathF.Abs(ssrSettings.oceanFoamCapScaleM - 4.5f) < 1e-5f &&
                lookEcho.Contains("sssTint=0.100,0.500,0.450 sssBase=0.10 sssSun=2.00 sssFalloff=6.00", StringComparison.Ordinal) &&
                lookEcho.Contains("foamCap=4.5", StringComparison.Ordinal);
            Check("CLI --ocean-sss-* and --ocean-foam-cap-scale parse, clamp and echo", lookParseOk);
            ok &= lookParseOk;
            FieldInfo[] sssLegacyFields =
            [
                typeof(OceanSettings).GetField(nameof(OceanSettings.oceanSssTint))!,
                typeof(OceanSettings).GetField(nameof(OceanSettings.oceanSssBase))!,
                typeof(OceanSettings).GetField(nameof(OceanSettings.oceanSssSun))!,
                typeof(OceanSettings).GetField(nameof(OceanSettings.oceanSssSunFallOff))!,
            ];
            bool sssLegacyVisibleOk = true;
            foreach (FieldInfo legacySssField in sssLegacyFields)
                sssLegacyVisibleOk &= legacySssField.GetCustomAttribute<HideInEditorAttribute>() == null;
            sssLegacyVisibleOk &=
                typeof(OceanSettings).GetField(nameof(OceanSettings.oceanSssStrength))?.GetCustomAttribute<HideInEditorAttribute>() == null;
            sssLegacyVisibleOk &=
                typeof(OceanSettings).GetField(nameof(OceanSettings.oceanSssPhysical)) != null &&
                typeof(OceanSettings).GetField(nameof(OceanSettings.oceanSssPhysicalStrength)) != null;
            Check("legacy golden Crest SSS tint/base/sun/falloff are visible again; Physical Crest SSS is opt-in",
                sssLegacyVisibleOk);
            ok &= sssLegacyVisibleOk;
            string sssStrengthClampEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-sss-strength", "9"]));
            bool sssStrengthClampOk = MathF.Abs(ssrSettings.oceanSssStrength - 0.5f) < 1e-5f &&
                sssStrengthClampEcho.Contains("sss=0.50", StringComparison.Ordinal);
            Check("CLI --ocean-sss-strength clamps to the 0..0.5 legacy tint scale", sssStrengthClampOk);
            ok &= sssStrengthClampOk;
            string sssPhysicalEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                ["--ocean", "on", "--ocean-sss-physical", "on", "--ocean-sss-physical-strength", "2.5"]));
            bool sssPhysicalOk = ssrSettings.oceanSssPhysical &&
                MathF.Abs(ssrSettings.oceanSssPhysicalStrength - 2.5f) < 1e-5f &&
                sssPhysicalEcho.Contains("sssPhysical=on sssPhysStrength=2.50", StringComparison.Ordinal);
            Check("CLI --ocean-sss-physical / --ocean-sss-physical-strength parse and echo the opt-in F4/F4b model", sssPhysicalOk);
            ok &= sssPhysicalOk;
            ssrSettings.oceanSssPhysical = false;
            ssrSettings.oceanSssPhysicalStrength = 1f;

            FieldInfo? waveScaleField = typeof(OceanSettings).GetField(nameof(OceanSettings.oceanWaveScale));
            DisplayNameAttribute? waveScaleLabel = waveScaleField?.GetCustomAttribute<DisplayNameAttribute>();
            Check("oceanWaveScale is labelled Wave Amplitude (serialized semantics unchanged)",
                waveScaleLabel?.Name == "Wave Amplitude");
            ok &= waveScaleLabel?.Name == "Wave Amplitude";

            (bool labelsOk, string? labelDetail) = CheckOceanSettingsLabels();
            Check(labelsOk
                    ? "OceanSettings inspector labels are explicit, short and unique per group"
                    : $"OceanSettings inspector labels: {labelDetail}",
                labelsOk);
            ok &= labelsOk;

            OceanSettings curveSettings = new()
            {
                oceanSpectrumHorizontalScale = 2f,
                oceanSpectrumWavelengthScale0 = 1.5f,
                oceanSpectrumWidthScale2 = 0.75f,
                oceanSpectrumAmplitudeCurve = new Curve(ampRamp),
                oceanSpectrumWavelengthCurve = new Curve(wlRamp),
                oceanFoamCoverageCurve = new Curve(coverageRamp),
                oceanCoastWaveCurve = new Curve(coastRamp),
                oceanCoastWaveStrength = 0.7f,
                oceanCoastWaveReachM = 31f,
            };
            OceanSettings curveClone = (OceanSettings)curveSettings.Clone();
            bool cloneOk = PublicFieldsEqual(curveSettings, curveClone) &&
                !ReferenceEquals(curveSettings.oceanSpectrumAmplitudeCurve, curveClone.oceanSpectrumAmplitudeCurve) &&
                !ReferenceEquals(curveSettings.oceanSpectrumWavelengthCurve, curveClone.oceanSpectrumWavelengthCurve) &&
                !ReferenceEquals(curveSettings.oceanFoamCoverageCurve, curveClone.oceanFoamCoverageCurve) &&
                !ReferenceEquals(curveSettings.oceanCoastWaveCurve, curveClone.oceanCoastWaveCurve) &&
                curveClone.oceanSpectrumHorizontalScale == 2f &&
                curveClone.oceanSpectrumWavelengthScale0 == 1.5f &&
                curveClone.oceanSpectrumWidthScale2 == 0.75f &&
                curveClone.oceanCoastWaveStrength == 0.7f &&
                curveClone.oceanCoastWaveReachM == 31f;
            Check("OceanSettings.Clone deep-copies all curves and copies scale/coast fields", cloneOk);
            ok &= cloneOk;

            curveClone.oceanSpectrumAmplitudeCurve.AddKey(0.5f, 9f);
            curveClone.oceanSpectrumWavelengthCurve.AddKey(0.25f, 7f);
            curveClone.oceanFoamCoverageCurve.AddKey(0.75f, 0.9f);
            curveClone.oceanCoastWaveCurve.AddKey(0.5f, 0.01f);
            bool curveIndependent = MathF.Abs(curveSettings.oceanSpectrumAmplitudeCurve.Evaluate(0.5f) - 1f) < 1e-5f &&
                MathF.Abs(curveSettings.oceanSpectrumWavelengthCurve.Evaluate(0.25f) - 0.875f) < 1e-5f &&
                MathF.Abs(curveSettings.oceanFoamCoverageCurve.Evaluate(0.75f) - 0.375f) < 1e-5f &&
                MathF.Abs(curveSettings.oceanCoastWaveCurve.Evaluate(0.5f) - 0.575f) < 1e-5f;
            Check("OceanSettings.Clone curve edits do not leak into the source", curveIndependent);
            ok &= curveIndependent;

            // Preset apply resets the new authoring fields and curves.
            OceanSettings presetSettings = new()
            {
                oceanSpectrumHorizontalScale = 3f,
                oceanSpectrumWavelengthScale0 = 2f,
                oceanSpectrumWavelengthScale5 = 2f,
                oceanSpectrumWidthScale0 = 2f,
                oceanSpectrumWidthScale5 = 2f,
                oceanSpectrumAmplitudeCurve = new Curve(ampRamp),
                oceanSpectrumWavelengthCurve = new Curve(wlRamp),
                oceanFoamCoverageCurve = new Curve(coverageRamp),
                oceanFoamFadePerS = 2.5f,
                oceanFoamDrift = 0.2f,
            };
            OceanWavePresets.Apply(presetSettings, "storm");
            bool presetResetOk = MathF.Abs(presetSettings.oceanSpectrumHorizontalScale - 0.80f) < 1e-5f &&
                presetSettings.oceanSpectrumWavelengthScale0 == 1f &&
                presetSettings.oceanSpectrumWavelengthScale5 == 1f &&
                MathF.Abs(presetSettings.oceanSpectrumWidthScale0 - 0.80f) < 1e-5f &&
                presetSettings.oceanSpectrumWidthScale5 == 1f &&
                OceanCurves.IsIdentity(presetSettings.oceanSpectrumAmplitudeCurve) &&
                OceanCurves.IsIdentity(presetSettings.oceanSpectrumWavelengthCurve) &&
                MathF.Abs(OceanCurves.EvaluateCoverage(presetSettings.oceanFoamCoverageCurve, 0.75f) - 0.84f) < 1e-5f &&
                presetSettings.oceanWaveScale == 1f &&
                MathF.Abs(presetSettings.oceanWaveHeight - 3.0f) < 1e-5f &&
                MathF.Abs(presetSettings.oceanFoam - 0.80f) < 1e-5f &&
                MathF.Abs(presetSettings.oceanFoamCoverage - 0.12f) < 1e-5f &&
                MathF.Abs(presetSettings.oceanFoamResidual - 0f) < 1e-5f &&
                MathF.Abs(presetSettings.oceanFoamCapScaleM - 2.2f) < 1e-5f &&
                MathF.Abs(presetSettings.oceanFoamFadePerS - 0.8f) < 1e-5f &&
                MathF.Abs(presetSettings.oceanFoamDrift - 1f) < 1e-5f &&
                MathF.Abs(presetSettings.oceanSssStrength - 0.10f) < 1e-5f &&
                !presetSettings.oceanSssPhysical &&
                presetSettings.oceanSpectrumModel == OceanSpectrumModel.PiersonMoskowitz;
            Check("OceanWavePresets.Apply sets tuned swell/storm scales, resets curves and keeps calibrated Hs", presetResetOk);
            ok &= presetResetOk;

            // windsea: the opt-in screenshot-led open-sea preset carries its own look fields
            // and keeps the previous presets' default look when switched back.
            OceanSettings windseaSettings = new();
            OceanWavePresets.Apply(windseaSettings, "windsea");
            bool windseaPresetOk = MathF.Abs(windseaSettings.oceanWaveHeight - 1.6f) < 1e-5f &&
                MathF.Abs(windseaSettings.oceanSwellHeightM - 0.55f) < 1e-5f &&
                MathF.Abs(windseaSettings.oceanSwellPeriodS - 8.5f) < 1e-5f &&
                MathF.Abs(windseaSettings.oceanWindSpeed - 8.0f) < 1e-5f &&
                windseaSettings.oceanSpectrumModel == OceanSpectrumModel.Jonswap &&
                MathF.Abs(windseaSettings.oceanSpectrumAlignment - 0.65f) < 1e-5f &&
                MathF.Abs(windseaSettings.oceanSpectrumTurbulence - 0.22f) < 1e-5f &&
                MathF.Abs(windseaSettings.oceanSpectrumChop - 1.10f) < 1e-5f &&
                MathF.Abs(windseaSettings.oceanSpectrumGainDetail - 2.1f) < 1e-5f &&
                MathF.Abs(windseaSettings.oceanSpectrumNormalGain - 1.65f) < 1e-5f &&
                MathF.Abs(windseaSettings.oceanReflectionGain - 0.65f) < 1e-5f &&
                MathF.Abs(windseaSettings.oceanFresnelCap - 0.55f) < 1e-5f &&
                MathF.Abs(windseaSettings.oceanReflectionRoughness - 0.5f) < 1e-5f &&
                MathF.Abs(windseaSettings.oceanSunHighlightStrength - 0.18f) < 1e-5f &&
                MathF.Abs(windseaSettings.oceanSssStrength - 0.0f) < 1e-5f &&
                !windseaSettings.oceanSunGlitterEnabled &&
                !windseaSettings.oceanDeepColorFromIops &&
                MathF.Abs(windseaSettings.oceanFoam - 0f) < 1e-5f &&
                MathF.Abs(windseaSettings.oceanDeepColor.x - 0.045f) < 1e-5f &&
                MathF.Abs(windseaSettings.oceanDeepColor.y - 0.26f) < 1e-5f &&
                MathF.Abs(windseaSettings.oceanDeepColor.z - 1.65f) < 1e-5f;
            Check("OceanWavePresets.Apply windsea sets screenshot-led sea state and look fields", windseaPresetOk);
            ok &= windseaPresetOk;

            OceanWavePresets.Apply(windseaSettings, "swell");
            bool windseaResetOk = MathF.Abs(windseaSettings.oceanSpectrumNormalGain - 1f) < 1e-5f &&
                MathF.Abs(windseaSettings.oceanReflectionGain - 1f) < 1e-5f &&
                MathF.Abs(windseaSettings.oceanFresnelCap - 1f) < 1e-5f &&
                MathF.Abs(windseaSettings.oceanReflectionRoughness - 0.35f) < 1e-5f &&
                MathF.Abs(windseaSettings.oceanSunHighlightStrength - 1f) < 1e-5f &&
                MathF.Abs(windseaSettings.oceanSssStrength - 0.10f) < 1e-5f &&
                windseaSettings.oceanSunGlitterEnabled &&
                !windseaSettings.oceanDeepColorFromIops;
            Check("OceanWavePresets.Apply restores the golden look (legacy body, tint 0.10, roughness 0.35) when switching away from windsea", windseaResetOk);
            ok &= windseaResetOk;

            // Golden preset rows (calm/breeze/swell/storm) use the golden sky-reflection blur 0.35;
            // windsea is the one explicit art preset (0.5, checked above).
            bool physicalPresetLobeOk = true;
            foreach (string presetName in new[] { "calm", "breeze", "swell", "storm" })
            {
                OceanWavePresets.Apply(windseaSettings, presetName);
                physicalPresetLobeOk &= MathF.Abs(windseaSettings.oceanReflectionRoughness - 0.35f) < 1e-5f;
            }
            Check("OceanWavePresets golden rows use reflection roughness 0.35", physicalPresetLobeOk);
            ok &= physicalPresetLobeOk;

            // CPU setup: identity fast path, amplitude curve targets/seaAmp, wavelength curve +
            // anisotropic scale axes, effective lambda min and detail slope compensation.
            // breeze keeps the neutral 1.0 horizontal/c0-width scales this block measures;
            // swell/storm intentionally set the tuned 0.77/0.75 and 0.80/0.80 scales.
            OceanSettings baseSettings = new();
            OceanWavePresets.Apply(baseSettings, "breeze");
            Environment env = new();
            OceanSeaState baseState = OceanSeaState.Evaluate(baseSettings, env, 0f);
            OceanSpectrumSetup baseSetup = OceanSpectrumSetup.Build(baseSettings, baseState, env, 512);
            bool identitySetupOk = baseSetup.AmplitudeCurveScale == 1f;
            for (int c = 0; c < OceanSpectrumCascades.Count; c++)
            {
                identitySetupOk &= baseSetup.AlongScale[c] == 1f && baseSetup.WidthScale[c] == 1f &&
                    baseSetup.AxisCos[c] == 1f && baseSetup.AxisSin[c] == 0f &&
                    MathF.Abs(baseSetup.EffectiveLambdaMinM(c) - OceanSpectrumCascades.LambdaMinM(c)) < 1e-6f;
            }
            Check("Identity setup: scales 1, world axes, base lambdaMin, amplitude curve factor 1", identitySetupOk);
            ok &= identitySetupOk;

            OceanSettings ampSettings = (OceanSettings)baseSettings.Clone();
            ampSettings.oceanSpectrumAmplitudeCurve = new Curve(ampRamp);
            OceanSeaState ampState = OceanSeaState.Evaluate(ampSettings, env, 0f);
            OceanSpectrumSetup ampSetup = OceanSpectrumSetup.Build(ampSettings, ampState, env, 512);
            float y0 = 1.5f, y3 = 0.9f, y5 = 0.5f;
            float y1 = ampRamp.Evaluate(0.2f), y2 = ampRamp.Evaluate(0.4f);
            bool ampTargetsOk = MathF.Abs(ampSetup.TargetVariance[0] - baseSetup.TargetVariance[0] * y0 * y0) <= 1e-4f * MathF.Max(baseSetup.TargetVariance[0], 1e-6f) &&
                MathF.Abs(ampSetup.TargetVariance[1] - baseSetup.TargetVariance[1] * y1 * y1) <= 1e-4f * MathF.Max(baseSetup.TargetVariance[1], 1e-6f) &&
                MathF.Abs(ampSetup.TargetVariance[3] - baseSetup.TargetVariance[3] * y3 * y3) <= 1e-4f * MathF.Max(baseSetup.TargetVariance[3], 1e-6f) &&
                MathF.Abs(ampSetup.TargetVariance[5] - baseSetup.TargetVariance[5] * y5 * y5) <= 1e-4f * MathF.Max(baseSetup.TargetVariance[5], 1e-6f);
            float geom0 = baseSetup.TargetVariance[0], geom1 = baseSetup.TargetVariance[1], geom2 = baseSetup.TargetVariance[2];
            float expectedAmpScale = MathF.Sqrt((geom0 * y0 * y0 + geom1 * y1 * y1 + geom2 * y2 * y2) / MathF.Max(geom0 + geom1 + geom2, 1e-12f));
            bool ampFactorOk = MathF.Abs(ampSetup.AmplitudeCurveScale - expectedAmpScale) <= 1e-4f;
            Check("Amplitude curve scales cascade targets by y^2 and seaAmp factor by the geometric RMS", ampTargetsOk && ampFactorOk);
            ok &= ampTargetsOk && ampFactorOk;

            OceanSettings scaleSettings = (OceanSettings)baseSettings.Clone();
            scaleSettings.oceanSpectrumHorizontalScale = 1.5f;
            scaleSettings.oceanSpectrumWavelengthScale0 = 1.2f;
            scaleSettings.oceanSpectrumWidthScale0 = 2f;
            scaleSettings.oceanSpectrumWavelengthScale2 = 0.8f;
            scaleSettings.oceanSpectrumWidthScale2 = 0.5f;
            scaleSettings.oceanSpectrumWavelengthScale3 = 1.4f;
            scaleSettings.oceanSpectrumWidthScale3 = 0.75f;
            scaleSettings.oceanSpectrumWavelengthCurve = new Curve(wlRamp);
            OceanSeaState scaleState = OceanSeaState.Evaluate(scaleSettings, env, 0f);
            OceanSpectrumSetup scaleSetup = OceanSpectrumSetup.Build(scaleSettings, scaleState, env, 512);
            float s0 = 1.5f * 1.2f * 1f, w0 = 2f;
            float s2 = 1.5f * 0.8f * 0.8f, w2 = 0.5f;
            float s3 = 1.5f * 1.4f * 0.7f, w3 = 0.75f;
            bool scaleFieldOk = MathF.Abs(scaleSetup.AlongScale[0] - s0) < 1e-5f &&
                MathF.Abs(scaleSetup.WidthScale[0] - w0) < 1e-5f &&
                MathF.Abs(scaleSetup.AlongScale[2] - s2) < 1e-5f &&
                MathF.Abs(scaleSetup.WidthScale[2] - w2) < 1e-5f &&
                MathF.Abs(scaleSetup.AlongScale[3] - s3) < 1e-5f &&
                MathF.Abs(scaleSetup.WidthScale[3] - w3) < 1e-5f;
            bool axisOk = MathF.Abs(scaleSetup.AxisCos[0] - baseSetup.SwellDir.x) < 1e-5f &&
                MathF.Abs(scaleSetup.AxisSin[0] - baseSetup.SwellDir.y) < 1e-5f &&
                MathF.Abs(scaleSetup.AxisCos[1] - baseSetup.WindDir.x) < 1e-5f &&
                MathF.Abs(scaleSetup.AxisSin[1] - baseSetup.WindDir.y) < 1e-5f &&
                MathF.Abs(scaleSetup.AxisCos[3] - baseSetup.WindDir.x) < 1e-5f &&
                MathF.Abs(scaleSetup.AxisSin[3] - baseSetup.WindDir.y) < 1e-5f;
            bool lambdaOk = MathF.Abs(scaleSetup.EffectiveLambdaMinM(0) - 45f) < 1e-4f &&
                MathF.Abs(scaleSetup.EffectiveLambdaMinM(2) - 0.25f) < 1e-4f &&
                MathF.Abs(scaleSetup.EffectiveLambdaMinM(3) - 0.1125f) < 1e-4f;
            float slopeComp3 = 2f * s3 * s3 * w3 * w3 / (s3 * s3 + w3 * w3);
            bool detailCompOk = MathF.Abs(scaleSetup.TargetVariance[3] - baseSetup.TargetVariance[3] * slopeComp3) <=
                1e-4f * MathF.Max(baseSetup.TargetVariance[3], 1e-8f);
            bool sigOk = scaleSetup.Signature != baseSetup.Signature;
            Check("Horizontal scales resolve with master x cascade x wavelength curve; axes/lambdaMin follow",
                scaleFieldOk && axisOk && lambdaOk && sigOk);
            Check("Detail cascades compensate target variance for anisotropic slope scaling", detailCompOk);
            ok &= scaleFieldOk && axisOk && lambdaOk && sigOk && detailCompOk;

            // Single-mode derivative/sampling probe: c1 Low tile 128, mode ix=2, scaleAlong=2
            // gives physical k = (2*2pi/128)/2 = pi/64 (wavelength 128 m). Sampling world X at
            // 0/32/64 m must show the stretched cosine and the world-space normal slope at the
            // quarter point must be +k (using base k would be 2x too large).
            OceanSpectrumCascadeData single = OceanSpectrumCpuReference.GenerateSingleMode(
                128, 1, 0f, 0.6f, 0.18f, 2, 0, 1f, 0f, 0f, 2f, 1f, 1f, 0f);
            // Sample through the data's periodic mapper: c1 Low tile 128 and origin fraction
            // (0.371, 0.643) shift texture coordinates; texture x_l = worldX / 2 - originM.x.
            // Base mode kx = 2*2pi/128 = pi/32, so scaled physical k = pi/64 and a quarter
            // physical wavelength is 16 texels -> 32 world metres.
            float2 origin = OceanSpectrumCascades.TileOriginM(1, 128f);
            OceanSpectrumCascadeSample probe0 = single.Sample(2f * origin.x, origin.y);
            OceanSpectrumCascadeSample probeQuarter = single.Sample(2f * (origin.x + 16f), origin.y);
            OceanSpectrumCascadeSample probeHalf = single.Sample(2f * (origin.x + 32f), origin.y);
            float probeK = 2f * MathF.PI * 2f / (128f * 2f);
            bool singleModeOk = MathF.Abs(probe0.Height - 1f) < 2e-3f &&
                MathF.Abs(probeQuarter.Height) < 2e-3f &&
                MathF.Abs(probeHalf.Height + 1f) < 2e-3f &&
                MathF.Abs(probeQuarter.NormalSlopeX - probeK) < 2e-3f &&
                MathF.Abs(probeQuarter.NormalSlopeZ) < 2e-3f;
            Check("Single-mode scaled probe: physical k (not base k) drives height, sampling and normal slope", singleModeOk);
            ok &= singleModeOk;

            // Save/load round-trip of the new fields and curves, plus old-save defaults.
            World world = new("wave-scale-serialization");
            WorldTemplates.AddStarterScene(world);
            OceanSettings? savedSettings = FindOceanSettings(world);
            if (savedSettings != null)
            {
                savedSettings.oceanSpectrumHorizontalScale = 2.5f;
                savedSettings.oceanSpectrumWavelengthScale2 = 1.75f;
                savedSettings.oceanSpectrumWidthScale4 = 0.5f;
                savedSettings.oceanSpectrumAmplitudeCurve = new Curve(ampRamp);
                savedSettings.oceanSpectrumWavelengthCurve = new Curve(wlRamp);
                savedSettings.oceanFoamCoverageCurve = new Curve(coverageRamp);
                savedSettings.oceanCoastWaveCurve = new Curve(coastRamp);
                savedSettings.oceanCoastWaveStrength = 0.65f;
                savedSettings.oceanCoastWaveReachM = 28f;
            }
            WorldData worldData = new(world);
            string serialized = Serialize.Default(worldData);
            bool tokens = savedSettings != null &&
                serialized.Contains("oceanSpectrumHorizontalScale", StringComparison.Ordinal) &&
                serialized.Contains("oceanSpectrumWavelengthScale2", StringComparison.Ordinal) &&
                serialized.Contains("oceanSpectrumWidthScale4", StringComparison.Ordinal) &&
                serialized.Contains("oceanSpectrumAmplitudeCurve", StringComparison.Ordinal) &&
                serialized.Contains("oceanSpectrumWavelengthCurve", StringComparison.Ordinal) &&
                serialized.Contains("oceanFoamCoverageCurve", StringComparison.Ordinal) &&
                serialized.Contains("oceanCoastWaveCurve", StringComparison.Ordinal) &&
                serialized.Contains("(Curve:", StringComparison.Ordinal);
            WorldData? roundTrip = Deserialize.Default<WorldData>(serialized);
            ComponentData? savedComponent = FindComponent(roundTrip, typeof(OceanSettings));
            OceanSettings loaded = new();
            if (savedComponent != null) Deserialize.SetComponentProperties(loaded, savedComponent.Properties);
            bool roundTripOk = tokens && savedSettings != null &&
                loaded.oceanSpectrumHorizontalScale == 2.5f &&
                loaded.oceanSpectrumWavelengthScale2 == 1.75f &&
                loaded.oceanSpectrumWidthScale4 == 0.5f &&
                loaded.oceanSpectrumAmplitudeCurve.Equals(ampRamp) &&
                loaded.oceanSpectrumWavelengthCurve.Equals(wlRamp) &&
                loaded.oceanFoamCoverageCurve.Equals(coverageRamp) &&
                loaded.oceanCoastWaveCurve.Equals(coastRamp) &&
                loaded.oceanCoastWaveStrength == 0.65f &&
                loaded.oceanCoastWaveReachM == 28f;
            Check("Wave scales, curves and coast fields survive serialize -> deserialize", roundTripOk);
            ok &= roundTripOk;

            OceanSettings oldSave = new();
            if (savedComponent != null)
            {
                Dictionary<string, string> legacy = new(savedComponent.Properties);
                foreach (string key in new List<string>(legacy.Keys))
                {
                    if (key.StartsWith("oceanSpectrumHorizontalScale", StringComparison.Ordinal) ||
                        key.StartsWith("oceanSpectrumWavelengthScale", StringComparison.Ordinal) ||
                        key.StartsWith("oceanSpectrumWidthScale", StringComparison.Ordinal) ||
                        key.StartsWith("oceanSpectrumAmplitudeCurve", StringComparison.Ordinal) ||
                        key.StartsWith("oceanSpectrumWavelengthCurve", StringComparison.Ordinal) ||
                        key.StartsWith("oceanFoamCoverageCurve", StringComparison.Ordinal) ||
                        key.StartsWith("oceanCoastWave", StringComparison.Ordinal))
                        legacy.Remove(key);
                }
                Deserialize.SetComponentProperties(oldSave, legacy);
            }
            bool oldSaveOk = MathF.Abs(oldSave.oceanSpectrumHorizontalScale - 0.769802f) < 1e-4f &&
                MathF.Abs(oldSave.oceanSpectrumWidthScale0 - 0.75f) < 1e-4f &&
                oldSave.oceanSpectrumWavelengthScale2 == 1f &&
                oldSave.oceanSpectrumWidthScale4 == 1f &&
                OceanCurves.IsIdentity(oldSave.oceanSpectrumAmplitudeCurve) &&
                OceanCurves.IsIdentity(oldSave.oceanSpectrumWavelengthCurve) &&
                MathF.Abs(OceanCurves.EvaluateCoverage(oldSave.oceanFoamCoverageCurve, 0.584375024f) - 0.813846231f) < 1e-4f &&
                MathF.Abs(oldSave.oceanCoastWaveStrength - 1f) < 1e-5f &&
                MathF.Abs(oldSave.oceanCoastWaveReachM - 12f) < 1e-5f &&
                MathF.Abs(OceanCurves.EvaluateCoastWaveFactor(oldSave.oceanCoastWaveCurve, 0f) - 0.18f) < 1e-4f &&
                MathF.Abs(OceanCurves.EvaluateCoastWaveFactor(oldSave.oceanCoastWaveCurve, 0.5f) - 0.59f) < 0.01f;
            Check("Old saves without coast keys load the default-on SDF coast response (12 m, 18% floor)", oldSaveOk);
            ok &= oldSaveOk;

            return ok;
        }

        private static bool RetiredFieldsAndSeaStateChecks()
        {
            Console.WriteLine("== authoring: retired fields / Sea State Auto ==");
            bool ok = true;

            // Old worlds contain every retired field. They must load without throwing and keep
            // the kept fields' values; the removed keys are ignored by the Deserialize allowlist.
            Dictionary<string, string> legacy = new()
            {
                ["oceanWaveSource"] = "Seascape",
                ["oceanChop"] = "0.65",
                ["oceanDetailStrength"] = "0", ["oceanDetailScale"] = "1.1551725", ["oceanDetailOctaves"] = "5",
                ["oceanGerstnerEnabled"] = "False",
                ["oceanGerstner0Amplitude"] = "3.030303", ["oceanGerstner0WavelengthM"] = "50.410957",
                ["oceanGerstner0DirectionDeg"] = "52.8", ["oceanGerstner0Steepness"] = "0.65",
                ["oceanGerstner0CenterX"] = "0", ["oceanGerstner0CenterZ"] = "0",
                ["oceanGerstner0RadiusM"] = "0", ["oceanGerstner0FeatherM"] = "0",
                ["oceanGerstner1Amplitude"] = "0.55", ["oceanGerstner1WavelengthM"] = "38",
                ["oceanGerstner1DirectionDeg"] = "37", ["oceanGerstner1Steepness"] = "0.85",
                ["oceanGerstner1CenterX"] = "-140", ["oceanGerstner1CenterZ"] = "-90",
                ["oceanGerstner1RadiusM"] = "80", ["oceanGerstner1FeatherM"] = "50",
                ["oceanGerstner2Amplitude"] = "0", ["oceanGerstner2WavelengthM"] = "170",
                ["oceanGerstner2DirectionDeg"] = "67", ["oceanGerstner2Steepness"] = "0.6",
                ["oceanGerstner2CenterX"] = "0", ["oceanGerstner2CenterZ"] = "0",
                ["oceanGerstner2RadiusM"] = "1200", ["oceanGerstner2FeatherM"] = "500",
                ["oceanFoamAdvectEnabled"] = "True", ["oceanFoamDecaySeconds"] = "3",
                ["oceanFoamDiffusion"] = "0.25", ["oceanFoamWindDrift"] = "0.03",
                ["oceanFoamOrbital"] = "0.5", ["oceanFoamDomainM"] = "96", ["oceanFoamInject"] = "1",
                ["oceanSimEnabled"] = "True", ["oceanSimDomainM"] = "128",
                ["oceanSimDepthM"] = "8", ["oceanSimAmplitudeM"] = "0.22",
                ["oceanSpectrumWaveShadow"] = "0.6",
                ["oceanSpectrumWaveAo"] = "0.23",
                ["oceanWaterOptics"] = "0.76811594", ["oceanWaterDeepColor"] = "(0.03,0.07,0.09,1)",
                ["oceanSss"] = "1", ["oceanSssCrestStartM"] = "0.21", ["oceanSssCrestSpanM"] = "0.33",
                ["oceanSssThicknessM"] = "0.8", ["oceanSssViewPower"] = "4", ["oceanSssGain"] = "3",
                ["oceanHorizonBlend"] = "1", ["oceanHorizonBlendStartM"] = "4000", ["oceanHorizonBlendEndM"] = "9000",
                // Retired opt-in foam state + distance cutoff: old fade/flow migrate to the
                // unified Crest Foam controls; state/coverage/strength/cutoff are ignored.
                ["oceanFoamState"] = "True", ["oceanFoamStateCoverage"] = "0.45",
                ["oceanFoamStateFadePerS"] = "1.1", ["oceanFoamStateStrength"] = "1.5",
                ["oceanFoamStateFlow"] = "0.5", ["oceanFoamMaxDistanceM"] = "220",
                // Retired optional shore-depth switch: depth testing is always on now.
                ["oceanShoreDepth"] = "False",
                // Kept fields from the same old save must still apply.
                ["oceanEnabled"] = "True", ["oceanLevel"] = "0", ["oceanWaveHeight"] = "1.2",
                ["oceanWindSpeed"] = "-1", ["oceanWindDirectionDeg"] = "45",
                ["oceanSeaState"] = "Off", ["oceanFoamCoverage"] = "-1",
                ["oceanSpectrumGainSwell"] = "0.55813956",
            };
            OceanSettings retiredLoaded = new();
            Exception? retiredError = null;
            try
            {
                Deserialize.SetComponentProperties(retiredLoaded, legacy);
            }
            catch (Exception ex)
            {
                retiredError = ex;
            }
            bool retiredOk = retiredError == null &&
                retiredLoaded.oceanEnabled &&
                retiredLoaded.oceanLevel == 0f &&
                retiredLoaded.oceanWaveHeight == 1.2f &&
                retiredLoaded.oceanWindSpeed == -1f &&
                retiredLoaded.oceanWindDirectionDeg == 45f &&
                retiredLoaded.oceanSeaState == OceanSeaStateMode.Off &&
                retiredLoaded.oceanFoamCoverage == -1f &&
                MathF.Abs(retiredLoaded.oceanSpectrumGainSwell - 0.55813956f) < 1e-6f &&
                MathF.Abs(retiredLoaded.oceanDeepColor.x - 0.03f) < 1e-5f &&
                MathF.Abs(retiredLoaded.oceanDeepColor.y - 0.07f) < 1e-5f &&
                MathF.Abs(retiredLoaded.oceanDeepColor.z - 0.09f) < 1e-5f &&
                retiredLoaded.oceanOpticsVersion == 1 &&
                retiredLoaded.oceanRefractionEnabled &&
                MathF.Abs(retiredLoaded.oceanFoam - 1f) < 1e-5f &&
                MathF.Abs(retiredLoaded.oceanSssBase - 0f) < 1e-5f &&
                // Keep/remove review: old worlds that never stored oceanSssStrength take the golden
                // legacy tint default 0.10 again; old saves that stored 0.10 match the default look.
                MathF.Abs(retiredLoaded.oceanSssStrength - 0.10f) < 1e-5f &&
                // Old state fade/flow migrate to unified Crest Foam; state/coverage/strength/cutoff are ignored.
                MathF.Abs(retiredLoaded.oceanFoamFadePerS - 1.1f) < 1e-5f &&
                MathF.Abs(retiredLoaded.oceanFoamDrift - 0.5f) < 1e-5f;
            Check("old saves with retired keys load, keep kept fields, migrate optics deep colour and state fade/flow", retiredOk);
            ok &= retiredOk;

            // A base-body (optics off) old save gets lifted into the brighter light-driven
            // scatter range once; a new save carrying oceanOpticsVersion=1 is left alone.
            Dictionary<string, string> baseLegacy = new()
            {
                ["oceanDeepColor"] = "(0.02745098,0.09019608,0.12156863,1)",
                ["oceanWaterOptics"] = "0",
            };
            OceanSettings baseMigrated = new();
            Deserialize.SetComponentProperties(baseMigrated, baseLegacy);
            bool baseMigrationOk = baseMigrated.oceanOpticsVersion == 1 &&
                MathF.Abs(baseMigrated.oceanDeepColor.x - 0.02745098f * 3.5f) < 1e-4f &&
                MathF.Abs(baseMigrated.oceanDeepColor.y - (0.09019608f + 0.045f) * 3.5f) < 1e-4f &&
                MathF.Abs(baseMigrated.oceanDeepColor.z - (0.12156863f + 0.09f) * 3.5f) < 1e-4f;
            Dictionary<string, string> currentSave = new()
            {
                [nameof(OceanSettings.oceanOpticsVersion)] = "1",
                [nameof(OceanSettings.oceanDeepColor)] = "(0.12,0.30,0.55,1)",
            };
            OceanSettings currentLoaded = new() { oceanDeepColor = new float4(9f, 9f, 9f, 1f) };
            Deserialize.SetComponentProperties(currentLoaded, currentSave);
            bool currentMigrationOk = currentLoaded.oceanOpticsVersion == 1 &&
                MathF.Abs(currentLoaded.oceanDeepColor.x - 0.12f) < 1e-5f &&
                MathF.Abs(currentLoaded.oceanDeepColor.y - 0.30f) < 1e-5f &&
                MathF.Abs(currentLoaded.oceanDeepColor.z - 0.55f) < 1e-5f;
            Check("pre-optics base-body saves are lifted once; current saves are left untouched", baseMigrationOk && currentMigrationOk);
            ok &= baseMigrationOk && currentMigrationOk;

            // Off: manual wind speed/heading, no gust, amplitude scale 1, U10 slope variance follows
            // the manual wind, explicit foam coverage only (-1 = no gate).
            Environment env = new() { windStrength = 0.3f, windDirection = new float2(0.5f, 0.5f) };
    // OceanSettings defaults to Off; this case explicitly verifies that value survives migration.
            OceanSettings offManual = new() { oceanSeaState = OceanSeaStateMode.Off };
            OceanSeaState offState = OceanSeaState.Evaluate(offManual, env, 0f);
            bool offOk = offState.U10 == 10f && offState.WindDirDeg == 45f &&
                offState.AmplitudeScale == 1f && offState.Gust == 1f &&
                offState.FoamCoverage == -1f &&
                MathF.Abs(offState.SlopeVariance - 0.0542f) < 1e-4f;
            Check("Sea State Off: windSpeed -1 -> U10 10, heading 45, amp 1, no gust, foam -1, slope 0.0542", offOk);
            ok &= offOk;

            OceanSettings offExplicit = new()
            {
                oceanSeaState = OceanSeaStateMode.Off,
                oceanWindSpeed = 20f,
                oceanWindDirectionDeg = 90f,
                oceanFoamCoverage = 0.75f,
            };
            OceanSeaState offState2 = OceanSeaState.Evaluate(offExplicit, env, 0f);
            bool offExplicitOk = offState2.U10 == 20f && offState2.WindDirDeg == 90f &&
                offState2.AmplitudeScale == 1f && offState2.Gust == 1f &&
                offState2.FoamCoverage == 0.75f &&
                MathF.Abs(offState2.SlopeVariance - 0.1054f) < 1e-4f;
            Check("Sea State Off honors manual windSpeed 20 / heading 90 / foam coverage 0.75 and slope variance", offExplicitOk);
            ok &= offExplicitOk;

            // Auto: base U10 from Environment.windStrength when windSpeed is -1; heading from
            // Environment.windDirection; no FoamPrior (foam -1 unless explicitly set).
            Environment autoEnv = new() { windStrength = 0.5f, windDirection = new float2(0f, 1f) };
            OceanSettings autoFromEnv = new()
            {
                oceanSeaState = OceanSeaStateMode.Auto,
                oceanWindSpeed = -1f,
                oceanGustStrength = 0f,
            };
            OceanSeaState autoState = OceanSeaState.Evaluate(autoFromEnv, autoEnv, 0f);
            bool autoEnvOk = autoState.U10 == 14f && autoState.WindDirDeg == 90f &&
                autoState.Gust == 1f && MathF.Abs(autoState.AmplitudeScale - 1.96f) < 1e-4f &&
                autoState.FoamCoverage == -1f &&
                MathF.Abs(autoState.SlopeVariance - 0.07468f) < 1e-4f;
            Check("Sea State Auto: env windStrength .5 -> U10 14 (4+20*.5), env heading 90, amp 1.96, foam -1", autoEnvOk);
            ok &= autoEnvOk;

            OceanSettings autoExplicit = new()
            {
                oceanSeaState = OceanSeaStateMode.Auto,
                oceanWindSpeed = 6f,
                oceanGustStrength = 0f,
                oceanFoamCoverage = 0.4f,
            };
            OceanSeaState autoState2 = OceanSeaState.Evaluate(autoExplicit, autoEnv, 0f);
            bool autoExplicitOk = autoState2.U10 == 6f && autoState2.WindDirDeg == 90f &&
                MathF.Abs(autoState2.AmplitudeScale - 0.36f) < 1e-4f &&
                autoState2.FoamCoverage == 0.4f &&
                MathF.Abs(autoState2.SlopeVariance - 0.03372f) < 1e-4f;
            Check("Sea State Auto: explicit oceanWindSpeed 6 overrides env wind, explicit foam coverage 0.4", autoExplicitOk);
            ok &= autoExplicitOk;

            // Gust: deterministic from seed/gustRate/gustStrength; U10 = base * gust, amplitude
            // and slope variance derive from the gusted U10; time 0 vs later differs.
            OceanSettings gusty = new()
            {
                oceanSeaState = OceanSeaStateMode.Auto,
                oceanWindSpeed = 10f,
                oceanGustStrength = 0.5f,
                oceanGustRate = 0.1f,
                oceanSeed = 7,
            };
            OceanSeaState gusted = OceanSeaState.Evaluate(gusty, autoEnv, 3f);
            OceanSeaState gustedAgain = OceanSeaState.Evaluate(gusty, autoEnv, 3f);
            OceanSeaState gustOtherTime = OceanSeaState.Evaluate(gusty, autoEnv, 5f);
            bool gustOk = MathF.Abs(gusted.U10 - 10f * gusted.Gust) < 1e-3f &&
                gusted.Gust >= 0.5f && gusted.Gust <= 1.5f &&
                MathF.Abs(gusted.AmplitudeScale - MathF.Pow(gusted.U10 / 10f, 2f)) < 1e-4f &&
                MathF.Abs(gusted.SlopeVariance - (0.003f + 0.00512f * gusted.U10)) < 1e-4f &&
                gusted == gustedAgain && gusted.U10 != gustOtherTime.U10;
            Check("Sea State Auto gust: deterministic, u10 = base*gust, amp/slope derive from u10, varies with time", gustOk);
            ok &= gustOk;

            // CLI: --ocean-wind-speed -1 must arrive as -1 (auto) rather than clamp to 0; Auto
            // with default env windStrength .3 then resolves U10 = 10 with gust 0.
            WorldManager.CreateDefaultWorld(makeCurrent: true);
            OceanSettings cliSettings = FindOceanSettings(WorldManager.CurrentWorld!)!;
            string windEcho = string.Empty;
            string? windError = null;
            try
            {
                windEcho = CaptureStdout(() => DivisionCLI.ApplyTestRenderOptions(
                    ["--ocean", "on", "--ocean-sea-state", "auto", "--ocean-wind-speed", "-1", "--ocean-gust-strength", "0"]));
            }
            catch (Exception ex)
            {
                windError = ex.Message;
            }
            bool windParseOk = windError == null && cliSettings.oceanWindSpeed == -1f &&
                windEcho.Contains("windSpeed=-1.0", StringComparison.Ordinal) &&
                windEcho.Contains("ocean: seastate=auto u10=10.00", StringComparison.Ordinal);
            Check("CLI --ocean-wind-speed -1 is preserved (auto) and Auto resolves env windStrength .3 -> U10 10", windParseOk);
            ok &= windParseOk;

            // Removed ocean flags are rejected by the allowlist as unknown flags.
            string[][] retiredCases =
            [
                ["--ocean-wave-source", "spectrum"],
                ["--ocean-chop", "0.5"],
                ["--no-ocean-detail"],
                ["--ocean-gerstner0-amplitude", "0.5"],
                ["--ocean-sim", "off"],
                ["--ocean-foam-advect", "on"],
                ["--ocean-foam-state", "on"],
                ["--no-ocean-foam-state"],
                ["--ocean-foam-state-coverage", "0.45"],
                ["--ocean-foam-state-fade", "1.1"],
                ["--ocean-foam-state-strength", "1.5"],
                ["--ocean-foam-state-flow=0.5"],
                ["--ocean-foam-max-distance", "220"],
                ["--ocean-shore-depth", "off"],
                ["--no-ocean-shore-depth"],
                ["--ocean-sss", "0"],
                ["--ocean-horizon-blend", "0"],
                ["--ocean-wave-shadow", "0.6"],
                ["--ocean-water-optics", "1"],
                ["--ocean-water-deep-color", "0.1,0.2,0.3"],
            ];
            bool retiredFlagsOk = true;
            foreach (string[] retiredArgs in retiredCases)
            {
                string flagName = retiredArgs[0].Split('=')[0];
                string? message = ArgumentError(() => DivisionCLI.ApplyTestRenderOptions(retiredArgs));
                if (message is null ||
                    !message.Contains("Unknown ocean flag", StringComparison.Ordinal) ||
                    !message.Contains(flagName, StringComparison.Ordinal))
                {
                    Console.WriteLine($"        removed flag {string.Join(' ', retiredArgs)}: got {(message is null ? "<no exception>" : "'" + message + "'")}");
                    retiredFlagsOk = false;
                }
            }
            Check("removed ocean flags are rejected as unknown ocean flags", retiredFlagsOk);
            ok &= retiredFlagsOk;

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
                // New OceanSettings carry the WaterTest3 defaults (ocean enabled), so the
                // created component reports ocean=on active=on.
                envEcho.Contains("enabled=on ocean=on active=on quality=low grid=40 particles=80000", StringComparison.Ordinal);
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
            // OceanSettings now defaults to enabled (WaterTest3); these fluid-gating tests
            // set the ocean state explicitly so the expected echoes stay deterministic.
            settings.oceanEnabled = oceanOn;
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

        /// <summary>
        /// Checks the inspector-facing naming pass without building the UI: every visible
        /// OceanSettings field has an explicit short DisplayName, no label keeps the old
        /// redundant "Ocean ..." prefix, and no two fields in one foldout group share a label.
        /// Serialized field names are untouched, so saves and CLI flags keep working.
        /// </summary>
        private static (bool Ok, string? Detail) CheckOceanSettingsLabels()
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
            FieldInfo[] fields = typeof(OceanSettings).GetFields(flags);
            Array.Sort(fields, (a, b) => a.MetadataToken.CompareTo(b.MetadataToken));

            Dictionary<string, string> expectedLabels = new(StringComparer.Ordinal)
            {
                [nameof(OceanSettings.oceanWaveScale)] = "Wave Amplitude",
                [nameof(OceanSettings.oceanWaveHeight)] = "Wave Height (m)",
                [nameof(OceanSettings.oceanWindSpeed)] = "Wind Speed (m/s)",
                [nameof(OceanSettings.oceanFoam)] = "Foam Strength",
                [nameof(OceanSettings.oceanFoamThreshold)] = "Threshold",
                [nameof(OceanSettings.oceanFoamFadePerS)] = "Fade Rate (/s)",
                [nameof(OceanSettings.oceanFoamDrift)] = "Drift",
                [nameof(OceanSettings.oceanFoamCoverage)] = "Foam Coverage",
                [nameof(OceanSettings.oceanFoamCoverageCurve)] = "Coverage Curve",
                [nameof(OceanSettings.oceanCoastWaveCurve)] = "Coast Wave Curve",
                [nameof(OceanSettings.oceanCoastWaveStrength)] = "Coast Wave Strength",
                [nameof(OceanSettings.oceanCoastWaveReachM)] = "Coast Reach (m)",
                [nameof(OceanSettings.oceanShallowWaveAttenuation)] = "Legacy Depth Damping",
                [nameof(OceanSettings.oceanShallowsMaxDepthM)] = "Legacy Damping Depth (m)",
            };

            List<string> failures = [];
            HashSet<string> groupLabels = new(StringComparer.Ordinal);
            string group = "(no group)";
            foreach (FieldInfo field in fields)
            {
                FoldoutAttribute? foldout = field.GetCustomAttribute<FoldoutAttribute>();
                if (foldout != null)
                {
                    group = string.IsNullOrWhiteSpace(foldout.Title) ? "(unnamed group)" : foldout.Title!;
                    groupLabels.Clear();
                }

                if (field.GetCustomAttribute<HideInEditorAttribute>() == null)
                {
                    DisplayNameAttribute? display = field.GetCustomAttribute<DisplayNameAttribute>();
                    if (display == null || string.IsNullOrWhiteSpace(display.Name))
                    {
                        failures.Add($"{field.Name} has no DisplayName");
                    }
                    else
                    {
                        string label = display.Name;
                        if (label.StartsWith("Ocean ", StringComparison.Ordinal) ||
                            label.Contains("Ocean Foam", StringComparison.Ordinal))
                        {
                            failures.Add($"{field.Name} label '{label}' still repeats Ocean/Foam");
                        }
                        if (!groupLabels.Add(label))
                            failures.Add($"'{group}' repeats label '{label}'");
                        if (expectedLabels.TryGetValue(field.Name, out string? expected) && label != expected)
                            failures.Add($"{field.Name} label is '{label}', expected '{expected}'");
                    }
                }

                if (field.GetCustomAttribute<EndFoldoutAttribute>() != null)
                {
                    group = "(no group)";
                    groupLabels.Clear();
                }
            }

            return (failures.Count == 0, failures.Count == 0 ? null : string.Join("; ", failures));
        }

        private static bool Same(float3 a, float3 b) => a.x == b.x && a.y == b.y && a.z == b.z;

        private static bool Same(float4 a, float4 b) =>
            a.x == b.x && a.y == b.y && a.z == b.z && a.w == b.w;

        private static bool Near(float3 a, float3 b, float epsilon = 1e-4f) =>
            MathF.Abs(a.x - b.x) <= epsilon &&
            MathF.Abs(a.y - b.y) <= epsilon &&
            MathF.Abs(a.z - b.z) <= epsilon;

        private static float Luminance(float4 color) => (color.x + color.y + color.z) / 3f;



    }
}
